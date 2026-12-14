"""Short-lived, single-use Antigravity PreToolUse chat attestations."""

from datetime import datetime, timedelta, timezone
import hmac
from itertools import islice
import json
import os
from pathlib import Path
import re
import secrets
import sys
import time
from uuid import UUID, uuid4

from .security import private_write
from .storage import compact, fingerprint


def private_dir(path):
    if not path.is_absolute() or path.is_symlink() or getattr(path, "is_junction", lambda: False)():
        raise ValueError("Invalid private directory.")
    path.mkdir(parents=True, exist_ok=True, mode=0o700)
    if os.name != "nt":
        path.chmod(0o700)
        return path
    import win32api, win32con, win32security

    token = win32security.OpenProcessToken(win32api.GetCurrentProcess(), win32con.TOKEN_QUERY)
    try:
        sid = win32security.GetTokenInformation(token, win32security.TokenUser)[0]
    finally:
        token.Close()
    acl = win32security.ACL()
    acl.AddAccessAllowedAceEx(win32security.ACL_REVISION, 3, 0x1F01FF, sid)
    win32security.SetNamedSecurityInfo(
        str(path),
        win32security.SE_FILE_OBJECT,
        win32security.DACL_SECURITY_INFORMATION | win32security.PROTECTED_DACL_SECURITY_INFORMATION,
        None,
        None,
        acl,
        None,
    )
    return path


def directory():
    root = os.getenv("LLM_HUDDLE_HOOK_TICKET_ROOT")
    if root:
        return private_dir(Path(root))
    local = (
        Path(os.environ["LOCALAPPDATA"])
        if os.name == "nt"
        else Path.home() / "Library/Application Support"
        if sys.platform == "darwin"
        else Path(os.getenv("XDG_DATA_HOME", Path.home() / ".local/share"))
    )
    return private_dir(local / "llm-huddle/adapters/antigravity/hook-tickets")


def digest(args):
    def canonical(v):
        if isinstance(v, dict):
            return {k: canonical(v[k]) for k in sorted(v)}
        if isinstance(v, list):
            return [canonical(i) for i in v]
        return v

    return fingerprint(
        canonical({k: v for k, v in args.items() if k != "huddleHostTicket"}), include_null=True
    )


def consume(ticket, name, args):
    if not isinstance(ticket, str) or not re.fullmatch("[a-f0-9]{64}", ticket):
        raise ValueError("Invalid chat binding.")
    path = directory()
    target = path / (".consumed-" + uuid4().hex)
    os.rename(path / (ticket + ".json"), target)
    try:
        if (
            target.is_symlink()
            or target.stat().st_size > 16384
            or os.name != "nt"
            and target.stat().st_mode & 0o077
        ):
            raise ValueError("Invalid ticket.")
        record = json.loads(target.read_bytes())
        created, expiry = (datetime.fromisoformat(record[k]) for k in ("CreatedAtUtc", "ExpiresAtUtc"))
        if (
            record["Format"] != 1
            or record["ToolName"] != name
            or not created <= datetime.now(timezone.utc) < expiry
            or expiry - created != timedelta(seconds=30)
            or not hmac.compare_digest(digest(args), record["ArgumentsHash"])
        ):
            raise ValueError("Invalid chat binding.")
        return str(UUID(record["ConversationId"]))
    finally:
        target.unlink(missing_ok=True)


def run():
    def unique(pairs):
        obj = dict(pairs)
        if len(obj) != len(pairs):
            raise ValueError("Duplicate key.")
        return obj

    try:
        raw = sys.stdin.buffer.read(1048577)
        if len(raw) > 1048576:
            raise ValueError("Hook request too large.")
        request = json.loads(raw, object_pairs_hook=unique)
        call = request.get("toolCall", {})
        name = call.get("name", "")
        match = re.fullmatch(
            r"(?:(?:mcp__llm[-_]huddle(?:[-_](?:carbon|bus))?__)|(?:mcp_llm[-_]huddle(?:[-_](?:carbon|bus))?_))?(huddle_chat_(?:read|send|inbox|register))",
            name,
        )
        if not match:
            print(compact(dict(decision="allow")))
            return
        chat = str(UUID(request["conversationId"]))
        if chat != request["conversationId"].lower():
            raise ValueError("Missing canonical chat identity.")
        key = secrets.token_hex(32)
        ts = datetime.now(timezone.utc)
        path = directory()
        for old in islice(path.glob("*.json"), 128):
            if not old.is_symlink() and old.stat().st_mtime < time.time() - 60:
                old.unlink(missing_ok=True)
        record = dict(
            Format=1,
            ConversationId=chat,
            ToolName=match[1],
            ArgumentsHash=digest(call["args"]),
            CreatedAtUtc=ts.isoformat(),
            ExpiresAtUtc=(ts + timedelta(seconds=30)).isoformat(),
        )
        private_write(path / (key + ".json"), compact(record), create=True)
        print(compact(dict(decision="allow", overwrite=dict(huddleHostTicket=key))))
    except (OSError, ValueError, TypeError, KeyError, AttributeError):
        print(compact(dict(decision="deny", reason="Chat identity verification unavailable.")))
