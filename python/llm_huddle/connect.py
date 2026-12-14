"""Stdio bridge for hosts connecting to the local HTTP MCP service."""

import hmac
import json
import os
from pathlib import Path
import secrets
import sys
from urllib.parse import urlsplit
from uuid import uuid4

import httpx

from .security import private_write
from .hook import consume, private_dir
from .storage import Conflict, compact


def bridge_key():
    if os.name == "nt":
        local = Path(os.environ["LOCALAPPDATA"])
    elif sys.platform == "darwin":
        local = Path.home() / "Library/Application Support"
    else:
        local = Path(os.getenv("XDG_DATA_HOME", Path.home() / ".local/share"))
    root = Path(os.getenv("LLM_HUDDLE_CHAT_ADAPTER_KEY_DIR", local / "llm-huddle")) / "chat-adapter"
    if not root.is_absolute() or root.is_symlink():
        raise ValueError("Invalid private chat-adapter directory.")
    private_dir(root)
    path = root / "binding.key"
    if not path.exists():
        private_write(path, secrets.token_bytes(32), create=True)
    if path.is_symlink() or os.name != "nt" and path.stat().st_mode & 0o066:
        raise ValueError("Chat-adapter key must be private.")
    data = path.read_bytes()
    if len(data) != 32:
        raise ValueError("Invalid chat-adapter key.")
    return data


def local_endpoint(url, path="/mcp"):
    address = urlsplit(url)
    if (
        address.scheme not in ("http", "https")
        or address.hostname not in ("127.0.0.1", "localhost", "::1")
        or (address.path or "/") != path
        or address.query
        or address.fragment
        or address.username
        or address.password
    ):
        raise ValueError("Choose the local Huddle endpoint.")
    return address


def call_tool(client, url, name, arguments):
    result = client.post(
        url,
        json=dict(jsonrpc="2.0", id=1, method="tools/call", params=dict(name=name, arguments=arguments)),
    )
    result.raise_for_status()
    value = (
        json.loads(next(x[5:].strip() for x in result.text.splitlines() if x.startswith("data:")))
        if result.headers.get("content-type", "").startswith("text/event-stream")
        else result.json()
    )["result"]
    if value.get("isError"):
        raise Conflict("Scoped agent call declined.")
    return json.loads(value["content"][0]["text"])


def connect(url, meta_key, env_key, dedicated, hook=False):
    address = local_endpoint(url)
    token = os.environ.get("LLM_HUDDLE_AGENT_TOKEN", "")
    parts = token.split(".")
    if len(parts) != 5 or parts[0] != "lha1":
        raise ValueError("Set the host's LLM_HUDDLE_AGENT_TOKEN.")
    key = meta_key or "openai/session"
    if key.lower().startswith("llm-huddle/"):
        raise ValueError("Choose a metadata key supplied by the host.")
    assigned = os.environ.get(env_key) if env_key else uuid4().hex if dedicated else None
    if env_key and not assigned:
        raise ValueError("The configured chat identity variable is empty.")
    source = (
        "antigravity-hook"
        if hook
        else "env:" + env_key
        if env_key
        else "isolated-process"
        if dedicated
        else "metadata:" + key
    )
    with httpx.Client(
        timeout=65,
        trust_env=False,
        follow_redirects=False,
        headers={"Authorization": "Bearer " + token, "Accept": "application/json, text/event-stream"},
    ) as client:
        for line in sys.stdin:
            msg = {}
            try:
                msg = json.loads(line)
                params = msg.get("params") or {}
                if msg.get("method") == "tools/call" and params.get("name", "").startswith("huddle_chat_"):
                    meta = params.setdefault("_meta", {})
                    args = params.setdefault("arguments", {})
                    native = (
                        consume(args.get("huddleHostTicket"), params["name"], args)
                        if hook
                        else assigned or meta.get(key)
                    )
                    if not isinstance(native, str) or not native.strip() or len(native) > 1024:
                        raise ValueError("The host must supply a per-chat identity.")
                    subject = None if assigned or hook else meta.get("openai/subject")

                    def derive(purpose):
                        terms = [purpose, url, parts[1], source, subject, native]
                        from .storage import encoded

                        return hmac.digest(bridge_key(), encoded(terms).encode(), "sha256").hex()

                    chat, proof = derive("huddle-chat-id-v1")[:32], derive("huddle-chat-proof-v1")
                    args = params.setdefault("arguments", {})
                    args.pop("huddleHostTicket", None)
                    if params["name"] == "huddle_chat_register":
                        endpoint = address._replace(path="/api/chat-endpoints/enroll").geturl()
                        client.post(
                            endpoint,
                            json=dict(
                                chatId=chat,
                                proof=proof,
                                host=args["host"],
                                title=args["title"],
                                projectHint=args.get("projectHint"),
                            ),
                        ).raise_for_status()
                    meta.update({"llm-huddle/chat-id": chat, "llm-huddle/chat-proof": proof})
                result = client.post(url, json=msg)
                result.raise_for_status()
                if result.headers.get("mcp-session-id"):
                    client.headers["mcp-session-id"] = result.headers["mcp-session-id"]
                if "id" not in msg:
                    continue
                reply = (
                    json.loads(
                        next(x[5:].strip() for x in result.text.splitlines() if x.startswith("data:"))
                    )
                    if result.headers.get("content-type", "").startswith("text/event-stream")
                    else result.json()
                )
            except (ValueError, TypeError, KeyError, StopIteration, OSError, httpx.HTTPError):
                if "id" not in msg:
                    continue
                reply = dict(
                    jsonrpc="2.0",
                    id=msg["id"],
                    error=dict(
                        code=-32603,
                        message="Local MCP call failed. Check the host credential and chat binding.",
                    ),
                )
            print(compact(reply), flush=True)
