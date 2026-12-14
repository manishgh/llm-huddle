"""Verify a Huddle setup message against Antigravity Desktop's local project index."""

import json
import re
import sqlite3
from contextlib import closing
from pathlib import Path
from urllib.parse import unquote
from uuid import UUID


def project_contains(config, workspace):
    if "sidecar" in config:
        return False
    for resource in config["projectResources"]["resources"]:
        folder = resource.get("gitFolder", resource)
        uri = folder.get("folderUri") if isinstance(folder, dict) else None
        if not isinstance(uri, str) or not uri.startswith("file://"):
            continue
        path = unquote(uri[7:])
        if re.match(r"^/[a-zA-Z]:/", path):
            path = path[1:]
        if Path(path).is_absolute() and Path(path) == Path(workspace):
            return True
    return False


def matching_projects(root, workspace):
    for path in (root / "config/projects").glob("*.json"):
        try:
            config = json.loads(path.read_bytes())
            project = str(UUID(path.stem))
            if project == config["id"] and project_contains(config, workspace):
                yield project, config.get("name")
        except (OSError, ValueError, KeyError, TypeError, AttributeError):
            continue


def existing_project(workspace, name, home=None):
    matches = [pid for pid, title in matching_projects(home or Path.home() / ".gemini", workspace) if title == name]
    if len(matches) > 1:
        raise ValueError("Several Antigravity projects have this name and folder.")
    return matches[0] if matches else None


def desktop_default(binding, home=None):
    root = home or Path.home() / ".gemini"
    marker = "Huddle setup " + binding["BindingId"] + "."
    index = root / "antigravity/conversation_summaries.db"
    if not index.is_file():
        return None
    matches = []
    try:
        with closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True, timeout=1)) as db:
            for project, _ in matching_projects(root, binding["WorkspacePath"]):
                if binding.get("NativeProjectId") and binding["NativeProjectId"] != project:
                    continue
                rows = db.execute("""
                    SELECT DISTINCT s.conversation_id FROM conversation_summaries s
                    JOIN conversations_fts f ON f.conversation_id=s.conversation_id
                    WHERE s.project_id=? AND instr(f.user_body,?)>0
                    LIMIT 2""", (project, marker))
                matches.extend((project, str(UUID(chat))) for chat, in rows)
                if len(matches) > 1:
                    return None
    except (OSError, sqlite3.Error, ValueError):
        return None
    return matches[0] if matches else None
