"""Credential and session formats shared with LocalDashboardPassword and CollaborationActor."""

import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import sqlite3
import sys
import tempfile
import threading
import time
from contextlib import closing

AGENT = re.compile(r"[a-z0-9_-]{1,64}\Z")
COOKIE = "llm_huddle_dashboard"


def credential_dir(workspace):
    override = os.getenv("LLM_HUDDLE_CREDENTIALS_DIR")
    if override:
        path = Path(override)
    else:
        root = str(workspace)
        if os.name == "nt":
            root = root.upper()
            local = Path(os.environ["LOCALAPPDATA"])
        elif sys.platform == "darwin":
            local = Path.home() / "Library/Application Support"
        else:
            local = Path(os.environ.get("XDG_DATA_HOME", Path.home() / ".local/share"))
        path = local / "llm-huddle/nodes" / hashlib.sha256(root.encode()).hexdigest()
    if not path.is_absolute() or path.is_symlink():
        raise ValueError("Choose a private, absolute credential directory.")
    path.mkdir(mode=0o700, parents=True, exist_ok=True)
    return path


def private_write(path, data, *, create=False):
    if path.is_symlink():
        raise ValueError("Invalid credential file")
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as file:
        tmp = Path(file.name)
        try:
            file.write(data.encode() if isinstance(data, str) else data)
            file.flush()
            os.fsync(file.fileno())
        except BaseException:
            file.close()
            tmp.unlink(missing_ok=True)
            raise
    try:
        if create:
            try:
                os.link(tmp, path)
            except FileExistsError:
                pass
        else:
            os.replace(tmp, path)
    finally:
        tmp.unlink(missing_ok=True)


class Credentials:
    def __init__(self, workspace):
        self.directory = credential_dir(workspace)
        self.password = self.directory / "dashboard-password.json"
        key_file = self.directory / "operator.key"
        if not key_file.exists():
            private_write(key_file, secrets.token_hex(32), create=True)
        if key_file.is_symlink() or self.password.is_symlink():
            raise ValueError("Invalid credential file")
        self.key = key_file.read_text().strip().encode()
        if len(self.key) < 32:
            raise ValueError("Invalid operator key")
        self.lock = threading.Lock()
        self.failures = []

    def issue(self, agent, seconds=30 * 86400):
        agent = agent.strip().lower()
        if not AGENT.fullmatch(agent):
            raise ValueError("Invalid agent ID")
        payload = f"lha1.{agent}.{int(time.time()) + seconds}.{secrets.token_hex(16).upper()}"
        return payload + "." + hmac.digest(self.key, payload.encode(), "sha256").hex().upper()

    def launch_env(self, host, agent, seconds=30 * 86400):
        """Credential for a CLI this node starts for one agent. The CLI's own MCP settings read it."""
        token = self.issue(agent, seconds)
        # The documented Claude and Codex settings name either the host or the agent.
        return {
            "LLM_HUDDLE_" + name.replace("-", "_").upper() + "_TOKEN": token for name in ("AGENT", host, agent)
        }

    def verify_agent(self, token):
        if len(token) > 256 or not token.isascii():
            return None
        parts = token.split(".")
        if len(parts) != 5:
            return None
        version, agent, expiry, nonce, signature = parts
        if (
            version != "lha1"
            or not AGENT.fullmatch(agent)
            or not expiry.isdecimal()
            or int(expiry) <= time.time()
            or len(nonce) != 32
        ):
            return None
        expected = hmac.digest(self.key, token.rsplit(".", 1)[0].encode(), "sha256").hex()
        return agent if hmac.compare_digest(signature.lower(), expected) else None

    def sessions(self):
        path = self.directory / "dashboard-sessions.db"
        if path.is_symlink():
            raise ValueError("Invalid session store")
        db = sqlite3.connect(path)
        if os.name != "nt":
            path.chmod(0o600)
        db.execute(
            "CREATE TABLE IF NOT EXISTS dashboard_sessions(token_hash TEXT PRIMARY KEY,password_version TEXT NOT NULL,expires_at INTEGER NOT NULL)"
        )
        return db

    def set_password(self, value, generated=False, first=False):
        if not 12 <= len(value) <= 256:
            raise ValueError("Use a password of 12 to 256 characters")
        salt = secrets.token_bytes(32)
        digest = hashlib.pbkdf2_hmac("sha256", value.encode(), salt, 600000)
        record = dict(
            Format=1,
            Iterations=600000,
            Salt=base64.b64encode(salt).decode(),
            Hash=base64.b64encode(digest).decode(),
            Version=secrets.token_hex(32),
        )
        generated_file = self.directory / "dashboard-generated-password.txt"
        with closing(self.sessions()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            if first and self.password.exists():
                raise FileExistsError("Dashboard already configured.")
            private_write(self.password, json.dumps(record))
            if generated:
                private_write(generated_file, value)
            else:
                generated_file.unlink(missing_ok=True)
            db.execute("DELETE FROM dashboard_sessions")
        return generated_file

    def login(self, value, remember=False):
        with self.lock:
            now = int(time.time())
            self.failures = [t for t in self.failures if now - t < 60]
            if len(self.failures) >= 5:
                raise TimeoutError("Try again in one minute")
            if not self.password.exists() or not isinstance(value, str) or not 12 <= len(value) <= 256:
                return None
            record = json.loads(self.password.read_text())
            if record["Format"] != 1 or not 600000 <= record["Iterations"] <= 2000000:
                return None
            digest = hashlib.pbkdf2_hmac(
                "sha256", value.encode(), base64.b64decode(record["Salt"]), record["Iterations"]
            )
            if not hmac.compare_digest(digest, base64.b64decode(record["Hash"])):
                self.failures.append(now)
                return None
            self.failures.clear()
            token = secrets.token_hex(32)
            expiry = now + (30 * 86400 if remember else 8 * 3600)
            with closing(self.sessions()) as db, db:
                db.execute("DELETE FROM dashboard_sessions WHERE expires_at<=?", (now,))
                db.execute(
                    "INSERT INTO dashboard_sessions VALUES(?,?,?)",
                    (hashlib.sha256(token.encode()).hexdigest(), record["Version"], expiry),
                )
            return token, expiry

    def session(self, token, revoke=False):
        if not token or len(token) != 64 or not self.password.exists():
            return None
        version = json.loads(self.password.read_text())["Version"]
        hashed = hashlib.sha256(token.encode()).hexdigest()
        with closing(self.sessions()) as db, db:
            row = db.execute(
                "SELECT expires_at FROM dashboard_sessions WHERE token_hash=? AND password_version=? AND expires_at>?",
                (hashed, version, int(time.time())),
            ).fetchone()
            if revoke:
                db.execute("DELETE FROM dashboard_sessions WHERE token_hash=?", (hashed,))
        return row[0] if row and json.loads(self.password.read_text())["Version"] == version else None
