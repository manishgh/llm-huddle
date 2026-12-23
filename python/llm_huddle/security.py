"""Credential formats shared with LocalHubCredentials and CollaborationActor."""

import hashlib
import hmac
import os
from pathlib import Path
import re
import secrets
import sys
import tempfile
import time

AGENT = re.compile(r"[a-z0-9_-]{1,64}\Z")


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
        key_file = self.directory / "operator.key"
        if not key_file.exists():
            private_write(key_file, secrets.token_hex(32), create=True)
        if key_file.is_symlink():
            raise ValueError("Invalid credential file")
        self.key = key_file.read_text().strip().encode()
        if len(self.key) < 32:
            raise ValueError("Invalid operator key")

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
