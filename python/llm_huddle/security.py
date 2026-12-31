"""Which agent speaks, and private files."""

import os
from pathlib import Path
import re
import tempfile

AGENT = re.compile(r"[a-z0-9_-]{1,64}\Z")


def agent_name(value):
    """The name in the address or the header. It can carry a list of tools, such as "codex.work"."""
    parts = (value or "").strip().lower().split(".")
    return parts[0] if len(parts) <= 2 and AGENT.fullmatch(parts[0]) else None


def own_agent(option):
    """The agent of a helper process: the one Huddle started it for, or the one on its command line."""
    value = (os.environ.get("LLM_HUDDLE_AGENT") or option or "").strip().lower()
    name = agent_name(value)
    if not name or name.startswith("api-"):
        raise ValueError("Name the agent with --agent, for example --agent codex.")
    return name


def private_write(path, data, *, create=False):
    if path.is_symlink():
        raise ValueError("Invalid private file")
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
