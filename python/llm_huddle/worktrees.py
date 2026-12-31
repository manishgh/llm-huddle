"""One Git worktree per agent and thread, so agents that edit the same project do not overwrite each other."""

from contextlib import suppress
import os
from pathlib import Path
import re
import subprocess
from urllib.parse import urlsplit

from .native import environment, executable


def branch_for(hid, agent):
    return f"huddle/{hid[:8]}/{agent}"


def path_for(folder, hid, agent):
    return Path(folder) / ".llm-huddle" / "worktrees" / hid[:8] / agent


def exists(path):
    return (Path(path) / ".git").exists()


def repository_root(folder):
    folder = Path(folder).resolve()
    return next((d for d in (folder, *folder.parents) if exists(d)), None)


def run_folder(folder, worktree):
    """The folder that matches `folder` inside the worktree. A project can be a subfolder of its repository."""
    root = repository_root(folder)
    inside = worktree / Path(folder).resolve().relative_to(root) if root else worktree
    return inside if inside.is_dir() else worktree


def provision(folder, hid, agent):
    path, branch = path_for(folder, hid, agent), branch_for(hid, agent)
    if exists(path):
        return True, "Existing git worktree ready."
    if not executable("git"):
        return False, "Git executable is unavailable."

    def git(*args):
        return run_git(folder, *args)

    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        # Reuse a branch that already holds this agent's commits. Never reset it.
        known = git("show-ref", "--verify", "--quiet", "refs/heads/" + branch).returncode == 0
        added = git("worktree", "add", str(path), branch) if known else git("worktree", "add", "-b", branch, str(path))
    except (OSError, subprocess.TimeoutExpired):
        return False, "Git could not create a worktree in this folder."
    if added.returncode == 0:
        return True, "Git worktree provisioned."
    lines = (added.stderr or added.stdout or "").strip().splitlines()
    return False, (lines[-1] if lines else "Git worktree could not be created.")[:240]


def run_git(folder, *args, timeout=60):
    exe = executable("git")
    if not exe:
        raise OSError("Git executable is unavailable.")
    return subprocess.run(
        [exe, "-c", "safe.directory=*", *args],
        cwd=str(folder),
        env=environment() | {"GIT_TERMINAL_PROMPT": "0"},
        stdin=subprocess.DEVNULL,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
        creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
    )


def init(folder):
    """Without Git the project still works. The page says that Codex cannot edit there."""
    if not repository_root(folder):
        with suppress(OSError, subprocess.TimeoutExpired):
            run_git(folder, "init")


def is_address(source):
    return source.lower().startswith(("https://", "ssh://")) or bool(re.fullmatch(r"[\w.-]{2,}@[\w.-]+:[^\s:]+", source))


def clone(address, parent):
    """Gets a repository into a new folder below `parent`. A copy of the same address that is already there is used as it is."""
    address = address.strip()
    if not is_address(address) or any(c.isspace() or not c.isprintable() for c in address):
        raise ValueError("Use a Git address that starts with https:// or ssh://, or looks like git@host:name.")
    user = urlsplit(address).netloc.rpartition("@")[0] if "://" in address else ""
    if ":" in user or user and address.lower().startswith("https://"):
        raise ValueError("Leave passwords and tokens out of the address. Git uses the sign-in it already has on this computer.")
    name = re.split("[/:]", address.rstrip("/"))[-1]
    name = name[:-4] if name.lower().endswith(".git") else name
    if not re.fullmatch(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*", name):
        raise ValueError("The address does not end with a repository name.")
    target = Path(parent) / name
    try:
        Path(parent).mkdir(parents=True, exist_ok=True)
        if target.is_dir() and any(target.iterdir()):
            if exists(target) and run_git(target, "config", "--get", "remote.origin.url").stdout.strip() == address:
                return str(target)
            raise ValueError(
                f"The folder {target} already exists and is not a copy of this address. Choose that folder itself, or another place."
            )
        done = run_git(parent, "clone", "--", address, str(target), timeout=600)
    except (OSError, subprocess.TimeoutExpired):
        raise ValueError(f"Git could not get {name} on this computer.") from None
    if done.returncode:
        lines = done.stderr.strip().splitlines()
        raise ValueError(f"Git could not get {name}. {(lines[-1] if lines else '')[:240]}")
    return str(target)
