import argparse
from contextlib import closing
import os
from pathlib import Path
import sqlite3
import sys

from .storage import Storage


def main():
    parser = argparse.ArgumentParser(prog="llm-huddle-py")
    sub = parser.add_subparsers(dest="command", required=True)
    for name in (
        "init",
        "serve",
        "connect",
        "status",
        "listen",
        "huddles",
        "chats",
        "chat-connections",
        "sessions",
        "planning-bridge",
        "work-bridge",
        "wake-chat",
        "antigravity-chat-hook",
        "antigravity-rules-hook",
        "antigravity-helper",
        "terminal-host",
        "stop-terminals",
    ):
        cmd = sub.add_parser(name)
        cmd.add_argument("--workspace", type=Path, default=Path.cwd())
        if name in ("huddles", "chats", "chat-connections", "sessions"):
            cmd.add_argument("--url", default="http://127.0.0.1:5180")
        if name == "listen":
            cmd.add_argument("--model-config", required=True, type=Path)
            cmd.add_argument("--project")
            cmd.add_argument("--url", default="http://127.0.0.1:5180/mcp")
        if name in ("planning-bridge", "work-bridge", "wake-chat"):
            cmd.add_argument("--url", default="http://127.0.0.1:5180/mcp")
            cmd.add_argument("--project", required=name == "wake-chat")
            cmd.add_argument("--huddle")
            cmd.add_argument("--conversation", required=name == "wake-chat")
            cmd.add_argument("--native-workspace")
            cmd.add_argument("--allow-new-chats", action="store_true")
            cmd.add_argument("--wake-on-approval", action="store_true")
        if name in ("connect", "listen", "planning-bridge", "work-bridge", "wake-chat"):
            cmd.add_argument("--agent", help="the agent that speaks, for example codex")
        if name == "antigravity-helper":
            cmd.add_argument("--project")
        if name == "connect":
            cmd.add_argument("--url", default="http://127.0.0.1:5180/mcp")
            group = cmd.add_mutually_exclusive_group()
            group.add_argument("--chat-meta-key", default=os.environ.get("LLM_HUDDLE_CHAT_META_KEY"))
            group.add_argument("--chat-env")
            group.add_argument("--dedicated-chat", action="store_true")
            group.add_argument(
                "--antigravity-hook",
                action="store_true",
                default=os.environ.get("LLM_HUDDLE_CHAT_HOOK") == "antigravity",
            )
        if name == "serve":
            cmd.add_argument("--port", type=int, default=5180)
            cmd.add_argument("--bind", default="127.0.0.1")
            cmd.add_argument("--url")
            cmd.add_argument("--tls-cert")
            cmd.add_argument("--tls-key")
    args = parser.parse_args()
    root = args.workspace.resolve()
    if args.command == "listen":
        from .listener import listen

        listen(root, args)
        return
    if args.command in ("huddles", "chats", "chat-connections", "sessions"):
        from .owner_cli import shell

        shell(args.command, args.url)
        return
    if args.command == "terminal-host":
        import asyncio

        from .terminals import host

        asyncio.run(host(Storage(root)))
        return
    if args.command == "stop-terminals":
        from .terminals import stop_all

        if not (root / ".llm-huddle").is_dir():
            parser.error("This folder is not a Huddle workspace. Use --workspace.")
        print(f"Stopped {stop_all(root / '.llm-huddle')} agent terminal(s).")
        return
    if args.command == "antigravity-helper":
        from .antigravity_app import run_helper

        run_helper(root, args.project)
        return
    if args.command == "antigravity-rules-hook":
        import io

        from .antigravity_app import run_hook

        run_hook(root, io.TextIOWrapper(sys.stdin.buffer, encoding="utf-8"), sys.stdout)
        return
    if args.command == "antigravity-chat-hook":
        from .hook import run

        run()
        return
    if args.command in ("planning-bridge", "work-bridge", "wake-chat"):
        from .antigravity import run_bridge

        run_bridge(root, args)
        return
    if args.command == "connect":
        from .connect import connect

        connect(args.url, args.agent, args.chat_meta_key, args.chat_env, args.dedicated_chat, args.antigravity_hook)
        return
    if args.command == "init":
        store = Storage(root)
        config = store.state / "config.json"
        if not config.exists():
            from shutil import copyfile

            copyfile(Path(__file__).with_name("default_config.json"), config)
        print(root / ".llm-huddle")
        return
    if args.command == "status":
        store = Storage(root)
        print(f"Workspace: {root}")
        for agent in store.agents():
            print(f"{agent['agentId']} [{agent['family']} / {agent['modelId']}]")
    else:
        from urllib.parse import urlsplit
        from ipaddress import ip_address

        bind = args.bind
        scheme = "https" if args.tls_cert else "http"
        if args.url:
            endpoint = urlsplit(args.url)
            if (
                endpoint.scheme not in ("http", "https")
                or not endpoint.hostname
                or endpoint.path not in ("", "/")
                or endpoint.username
                or endpoint.password
                or endpoint.query
                or endpoint.fragment
            ):
                parser.error("Choose one explicit listener origin.")
            bind, scheme = endpoint.hostname, endpoint.scheme
            args.port = endpoint.port if endpoint.port is not None else (443 if scheme == "https" else 80)
        ip = ip_address("127.0.0.1" if bind == "localhost" else bind)
        if (
            ip.is_unspecified
            or not ip.is_loopback
            and scheme != "https"
            or (scheme == "https") != bool(args.tls_cert and args.tls_key)
            or bool(args.tls_cert) != bool(args.tls_key)
        ):
            parser.error(
                "Bind an explicit interface. HTTPS requires --tls-cert and --tls-key and is required outside loopback."
            )
        if not 1 <= args.port <= 65535:
            parser.error("Choose a port between 1 and 65535.")
        from .remote import agent_port
        from .server import create_app
        import uvicorn

        state = root / ".llm-huddle"
        state.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(state / "server-lock.db", timeout=1)) as lock:
            try:
                lock.execute("BEGIN IMMEDIATE")
            except sqlite3.OperationalError as exc:
                if exc.sqlite_errorcode not in (sqlite3.SQLITE_BUSY, sqlite3.SQLITE_LOCKED):
                    raise
                parser.exit(1, "A Huddle server is already running in this workspace.\n")
            uvicorn.run(
                create_app(root, args.port, bind, scheme, agent_port(state)),
                host=str(ip),
                port=args.port,
                ssl_certfile=args.tls_cert,
                ssl_keyfile=args.tls_key,
                proxy_headers=False,
                access_log=False,
                log_level="warning",
            )


if __name__ == "__main__":
    main()
