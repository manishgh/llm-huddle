"""One Git worktree per agent and thread, so agents that edit the same project do not overwrite each other."""

import os
from pathlib import Path
import subprocess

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
    exe = executable("git")
    if not exe:
        return False, "Git executable is unavailable."

    def git(*args):
        return subprocess.run(
            [exe, "-c", "safe.directory=*", *args],
            cwd=str(folder),
            env=environment(),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=60,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
        )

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
