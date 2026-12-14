import argparse
from contextlib import closing
import getpass
import os
from pathlib import Path
import secrets
import sqlite3

from .security import Credentials
from .storage import Storage


def main():
    parser = argparse.ArgumentParser(prog="llm-huddle-py")
    sub = parser.add_subparsers(dest="command", required=True)
    for name in (
        "init",
        "set-dashboard-password",
        "agent-token",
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
        if name == "set-dashboard-password":
            cmd.add_argument("--generate", action="store_true")
        if name == "agent-token":
            cmd.add_argument("--agent", required=True)
            cmd.add_argument("--out", type=Path)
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
            cmd.add_argument("--require-dashboard-password", action="store_true")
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

        connect(args.url, args.chat_meta_key, args.chat_env, args.dedicated_chat, args.antigravity_hook)
        return
    if args.command == "init":
        store = Storage(root)
        Credentials(root)
        config = store.state / "config.json"
        if not config.exists():
            from shutil import copyfile

            copyfile(Path(__file__).with_name("default_config.json"), config)
        print(root / ".llm-huddle")
        return
    credentials = Credentials(root)
    if args.command == "status":
        store = Storage(root)
        print(f"Workspace: {root}")
        print(f"Dashboard password configured: {credentials.password.exists()}")
        for agent in store.agents():
            print(f"{agent['agentId']} [{agent['family']} / {agent['modelId']}]")
    elif args.command == "set-dashboard-password":
        password = secrets.token_urlsafe(32) if args.generate else getpass.getpass("Dashboard password: ")
        if not args.generate and password != getpass.getpass("Confirm password: "):
            parser.error("Passwords differ.")
        path = credentials.set_password(password, args.generate)
        print(path if args.generate else "Dashboard password saved.")
    elif args.command == "agent-token":
        token = credentials.issue(args.agent)
        if args.out:
            with os.fdopen(os.open(args.out, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w") as f:
                f.write(token)
        else:
            print(token)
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
                create_app(root, credentials, args.port, bind, scheme, require_dashboard_password=args.require_dashboard_password),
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
