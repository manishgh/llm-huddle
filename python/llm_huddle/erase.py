"""Erases a project or thread that is in Trash from every Huddle database. This cannot be undone.

Working folders, the chats in the original tools and the list of agent terminals are not touched."""

from contextlib import closing, suppress
import json
import sqlite3

from .storage import OWNER, fingerprint

THREAD = "huddle IN (SELECT id FROM gone)"
OF_THREAD, OF_ID = "huddle_id IN (SELECT id FROM gone)", "project=:p"
BINDINGS = "binding IN (SELECT id FROM host_project_bindings WHERE project=:p)"
CONNECTIONS = "connection IN (SELECT id FROM project_planning_connections WHERE project=:p)"
INVITATIONS = "(SELECT invitation_id FROM collaboration_invitations WHERE project_id=:p)"
PAIRS = "connection_id IN (SELECT connection_id FROM chat_connections WHERE project_id=:p)"
# What each database keeps about a thread and about a project. Rows that others depend on go last.
KEPT = {
    "native-destinations": (
        ("native_destinations", THREAD, OF_ID),
        ("native_dispatches", THREAD, OF_ID),
        ("native_delivery_receipts", THREAD, OF_ID),
        ("native_followup_dispatches", THREAD, OF_ID),
        ("waiting_prompts", "json_extract(value,'$.HuddleId') IN (SELECT id FROM gone)", "json_extract(value,'$.ProjectId')=:p"),
        ("native_project_destination_versions", None, OF_ID),
        ("project_working_folders", None, OF_ID),
        ("project_workspace_modes", None, OF_ID),
        ("codex_progress_permissions", None, OF_ID),
        ("remote_folders", None, OF_ID),
        ("host_project_requests", None, BINDINGS),
        ("host_project_bindings", None, OF_ID),
    ),
    "native-hosts/antigravity": (("antigravity_destination_hosts", THREAD, OF_ID),),
    "antigravity-calls": (
        ("antigravity_calls", "project=:p AND status NOT IN ('queued','sending','sent')", OF_ID),
        ("antigravity_helpers", None, OF_ID),
    ),
    "project-planning": (
        ("project_planning_turns", THREAD, CONNECTIONS),
        ("project_planning_native_chats", None, CONNECTIONS),
        ("project_planning_creation_prompts", None, CONNECTIONS),
        ("project_planning_connections", None, OF_ID),
    ),
    "chat-connections": (("chat_connection_messages", None, PAIRS), ("chat_connections", None, "project_id=:p")),
    "collaboration": (
        ("collaboration_events", None, "invitation_id IN " + INVITATIONS),
        (
            "collaboration_grants", None,
            "json_extract(payload_json,'$.projectId')=:p OR json_extract(payload_json,'$.invitationId') IN " + INVITATIONS,
        ),
        ("collaboration_commands", None, "instr(result_json,:p)>0"),
        ("collaboration_invitations", None, "project_id=:p"),
        ("collaboration_projects", None, "project_id=:p"),
    ),
    "planning": (
        ("planning_huddle_events", OF_THREAD, None),
        ("planning_huddle_requests", OF_THREAD, None),
        ("planning_blackboard", OF_THREAD, None),
        ("planning_calls", THREAD, None),
        ("planning_wake_receipts", THREAD, None),
        ("project_automatic_approvals", THREAD, None),
        (
            "project_approval_policy_versions", None,
            "policy IN (SELECT json_extract(value,'$.PolicyId') FROM project_approval_policies WHERE project=:p)",
        ),
        ("project_approval_policy_requests", None, OF_ID),
        ("project_approval_policies", None, OF_ID),
        ("project_brief_proposals", None, OF_ID),
        ("project_briefs", None, OF_ID),
        ("project_links", None, "a=:p OR b=:p"),
        ("project_roles", None, OF_ID),
        ("project_agent_folders", None, OF_ID),
        ("project_context_seen", "thread IN (SELECT id FROM gone)", OF_ID),
        ("project_thread_chats", "thread IN (SELECT id FROM gone)", OF_ID),
        ("planning_huddles", OF_THREAD, None),
        ("workspace_trash", "thread IN (SELECT id FROM gone)", OF_ID),
    ),
}


def erase(db, tables, project, threads, everything):
    # Overwrite the deleted text on disk instead of only marking the space as free.
    db.execute("PRAGMA secure_delete=ON")
    db.execute("CREATE TEMP TABLE gone(id TEXT PRIMARY KEY)")
    db.executemany("INSERT INTO gone VALUES(?)", [(t,) for t in threads])
    known = {r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}
    for table, of_thread, of_project in tables:
        where = " OR ".join(filter(None, (of_thread, everything and of_project)))
        if where and table in known:
            db.execute(f"DELETE FROM {table} WHERE {where}", dict(p=project) if ":p" in where else ())


def forget_requests(db, project, threads):
    """The remembered save requests name the project only through their fingerprint."""
    for request, digest, value in db.execute("SELECT request,fingerprint,value FROM native_destination_requests").fetchall():
        saved = json.loads(value)
        terms = {k: saved.get(k) for k in ("AgentId", "Host", "Mode", "NativeId", "WorkspacePath", "AllowWorkspaceEdits")}
        marks = (
            fingerprint(dict(p=project, h=h, **terms, **more), include_null=True)
            for h in threads
            for more in ({}, dict(useForFutureHuddles=True))
        )
        if digest in marks:
            db.execute("DELETE FROM native_destination_requests WHERE request=?", (request,))


def compact_file(path):
    """Rewrites the database without its free space and empties its log. Skipped while another process uses it."""
    with suppress(sqlite3.Error), closing(sqlite3.connect(path, timeout=1, isolation_level=None)) as db:
        db.execute("VACUUM")
        db.execute("PRAGMA wal_checkpoint(TRUNCATE)")


def delete_forever(store, project, thread=""):
    paths = {name: store.state / (name + ".db") for name in KEPT}
    others = [name for name in KEPT if name != "planning" and paths[name].is_file()]
    with store.transaction("planning") as plan:
        gone = "SELECT 1 FROM workspace_trash WHERE project=? AND thread=? AND active=1"
        if thread and plan.execute(gone, (project, "")).fetchone():
            raise LookupError("Project is in Trash.")
        if not plan.execute(gone + " AND owner=?", (project, thread, OWNER)).fetchone():
            raise LookupError("Item unavailable.")
        threads = [
            r[0]
            for r in plan.execute(
                """SELECT huddle_id FROM planning_huddles WHERE project_id=:p
                AND (:t='' OR huddle_id=:t OR json_extract(payload_json,'$.parentId')=:t)""",
                dict(p=project, t=thread),
            )
        ]
        # The Trash entry goes last. If anything fails before that, the item can be deleted again.
        for name in others:
            with closing(sqlite3.connect(paths[name], timeout=5)) as db, db:
                db.execute("BEGIN IMMEDIATE")
                if name == "native-destinations":
                    forget_requests(db, project, threads if thread else [*threads, ""])
                erase(db, KEPT[name], project, threads, not thread)
        erase(plan, KEPT["planning"], project, threads, not thread)
    for name in (*others, "planning"):
        compact_file(paths[name])
    return dict(deleted=True)
