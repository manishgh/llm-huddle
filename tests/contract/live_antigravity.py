"""Live Desktop test. Run in an Antigravity App agent shell with both Huddle test workspaces."""

import argparse
from contextlib import closing
from ipaddress import ip_address
import json
import os
from pathlib import Path
import sqlite3
import sys
import time
from urllib.parse import urlsplit
from uuid import UUID

import httpx

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "python"))
from llm_huddle.antigravity_projects import desktop_default, existing_project


def target(workspace):
    state = workspace.resolve() / ".llm-huddle"
    database = state / "native-destinations.db"
    with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as db:
        rows = [json.loads(row[0]) for row in db.execute(
            "SELECT value FROM host_project_bindings WHERE host='antigravity'")]
    if len(rows) != 1 or rows[0]["Kind"] != "native":
        raise ValueError(f"Expected one native Antigravity binding in {workspace}")
    binding = rows[0]
    folder = Path(binding["WorkspacePath"])
    with closing(sqlite3.connect((state / "collaboration.db").as_uri() + "?mode=ro", uri=True)) as db:
        row = db.execute("SELECT payload_json FROM collaboration_projects WHERE project_id=?",
                         (binding["ProjectId"],)).fetchone()
    if not row:
        raise ValueError(f"Missing Huddle project for {folder}")
    name = json.loads(row[0])["name"]
    parent = existing_project(folder, name)
    if not parent or binding.get("NativeProjectId") not in (None, parent):
        raise ValueError(f"Cannot identify the original Desktop project for {folder}")
    return {**binding, "NativeProjectId": parent, "ProjectName": name}


def desktop_chat(binding, tag):
    index = Path.home() / ".gemini/antigravity/conversation_summaries.db"
    if tag == "default":
        match = desktop_default(binding)
        return match[1] if match else None
    with closing(sqlite3.connect(index.as_uri() + "?mode=ro", uri=True)) as db:
        ids = db.execute("""
            SELECT DISTINCT s.conversation_id FROM conversation_summaries s
            JOIN conversations_fts f ON f.conversation_id=s.conversation_id
            WHERE s.project_id=? AND instr(f.user_body,?)>0 LIMIT 2""",
            (binding["NativeProjectId"], marker(binding, tag))).fetchall()
    if len(ids) > 1:
        raise ValueError("Multiple desktop chats matched test 2")
    return ids[0][0] if ids else None


def marker(binding, phase):
    prefix = "Huddle setup " if phase == "default" else "Huddle second chat "
    return prefix + binding["BindingId"] + "."


def ensure(client, binding, phase):
    parent = binding["NativeProjectId"]
    label = binding["ProjectName"]
    tag = "huddle-" + phase + "-" + binding["BindingId"]
    def call(method, body):
        response = client.post(method, json=body)
        response.raise_for_status()
        return response.json()

    chats = call("ListConversations", dict(projectId=parent, tags=[tag], includeArchived=True, pageSize=2))
    matches = chats.get("conversations", [])
    known = desktop_chat(binding, phase)
    if len(matches) > 1 or chats.get("nextPageToken"):
        raise ValueError(f"Ambiguous {phase} chat for {label}")
    if known and matches and matches[0].get("id") != known:
        raise ValueError(f"Desktop index and API disagree for {label}")
    if known:
        chat = call("GetConversation", {"conversationId": known})
        chat = chat.get("conversation", chat)
    elif matches:
        chat = matches[0]
    else:
        # A failed response can follow a successful creation. Inspect by tag on the next run.
        chat = call("CreateConversation", dict(
            projectId=parent, title=f"{label} · {phase} chat", tags=[tag],
            prompt=[{"text": marker(binding, phase) + " Reply Ready and wait for an approved assignment."}]
        ))["conversation"]
    chat_id = str(UUID(chat["id"]))
    if chat["metadata"].get("projectId") != parent or (known and known != chat_id):
        raise ValueError(f"Antigravity returned a different project or chat for {label}")
    deadline = time.monotonic() + 60
    while desktop_chat(binding, phase) != chat_id:
        if time.monotonic() >= deadline:
            raise RuntimeError(f"Desktop has not indexed {label} · {phase} chat ({chat_id})")
        time.sleep(1)
    print(f"{label} · {phase} chat verified in {parent}: {chat_id}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("workspaces", type=Path, nargs="+")
    parser.add_argument("--check", action="store_true", help="Only inspect the desktop index")
    args = parser.parse_args()
    bindings = []
    errors = []
    for workspace in args.workspaces:
        try:
            bindings.append(target(workspace))
        except (ValueError, sqlite3.Error) as exc:
            errors.append(str(exc))
    if errors:
        parser.exit(1, "\n".join(errors) + "\n")
    if args.check:
        default_ids = [desktop_chat(b, "default") for b in bindings]
        for b, chat in zip(bindings, default_ids):
            print(Path(b["WorkspacePath"]).name, "default:", chat or "missing",
                  "second:", desktop_chat(b, "second") or "missing")
        return 0 if all(default_ids) else 1
    address = urlsplit("http://" + os.getenv("ANTIGRAVITY_LS_ADDRESS", ""))
    token = os.getenv("ANTIGRAVITY_CSRF_TOKEN")
    if not token or not address.hostname or not address.port:
        parser.exit(2, "Run this command from an Antigravity Desktop agent shell.\n")
    if (address.username or address.password or address.path or address.query or address.fragment or
            (address.hostname != "localhost" and not ip_address(address.hostname).is_loopback)):
        raise ValueError("Expected a loopback Antigravity Desktop address")
    with httpx.Client(base_url=address.geturl()+"/product.v1.ConversationService/",
                      headers={"Connect-Protocol-Version":"1", "x-antigravity-csrf-token":token},
                      trust_env=False, follow_redirects=False, timeout=30) as client:
        for phase in ("default", "second"):
            for binding in bindings:
                ensure(client, binding, phase)
    return 0


if __name__ == "__main__":
    sys.exit(main())
