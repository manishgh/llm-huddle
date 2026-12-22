"""Antigravity sidecar binding and native planning/work delivery."""

import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import time
from .connect import call_tool, local_endpoint
from uuid import UUID, uuid4
from contextlib import closing

import httpx

from .native import folder
from .native_planning import Connections, save
from .planning import Plans, addressed_to
from .storage import Conflict, Storage, now


def host_db(store):
    path = store.state / "native-hosts/antigravity.db"
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    db = sqlite3.connect(path)
    db.execute("""CREATE TABLE IF NOT EXISTS antigravity_destination_hosts(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
        workspace TEXT NOT NULL,native_id TEXT NOT NULL,allow_new INTEGER NOT NULL,expires INTEGER NOT NULL,PRIMARY KEY(project,huddle,agent))""")
    if os.name != "nt":
        path.chmod(0o600)
    return db


def host_info(store):
    with closing(host_db(store)) as db:
        count, can_create = db.execute(
            "SELECT COUNT(*),coalesce(max(allow_new),0) FROM antigravity_destination_hosts WHERE expires>?",
            (int(time.time()),),
        ).fetchone()
    return dict(
        host="antigravity",
        label="Antigravity",
        available=bool(count),
        canCreate=bool(can_create),
        canResume=bool(count),
        canRequestWorkspaceEdits=bool(count),
        detail="Approved work goes to the bound chat." if count else "Start the Antigravity work bridge.",
    )


def presence(store, project, huddle, agent):
    with closing(host_db(store)) as db:
        return db.execute(
            """SELECT workspace,native_id,allow_new FROM antigravity_destination_hosts WHERE project=? AND agent=?
            AND (huddle=? OR huddle IN ('','linked')) AND expires>? ORDER BY CASE WHEN huddle=? THEN 0 WHEN huddle='' THEN 1 ELSE 2 END LIMIT 1""",
            (project, agent, huddle, int(time.time()), huddle),
        ).fetchone()


def supports(store, project, hid, agent, mode, native, path):
    row = presence(store, project, hid, agent)
    return bool(
        row
        and folder(row[0]) == path
        and (
            mode == "new"
            and row[2]
            and native is None
            or mode == "existing"
            and native
            and UUID(row[1]) == UUID(native)
        )
    )


def agent_api(workspace):
    for entry in os.get_exec_path():
        base = Path(entry.strip('"'))
        if not base.is_absolute():
            continue
        for name in ("agentapi.exe", "agentapi.bat") if os.name == "nt" else ("agentapi",):
            app = base / name
            if not app.is_file() or app.is_symlink() or app.resolve().is_relative_to(workspace):
                continue
            if name.endswith(".bat"):
                if app.stat().st_size > 4096:
                    continue
                match = re.fullmatch(r'(?i:@echo off)\n"([^"\r\n]+)" agentapi %\*\n?', app.read_text())
                if not match:
                    continue
                target = Path(match[1])
                if (
                    target.is_absolute()
                    and target.name.lower() == "language_server.exe"
                    and not target.is_symlink()
                    and target.is_file()
                    and not target.resolve().is_relative_to(workspace)
                ):
                    return [str(target), "agentapi"]
            elif os.access(app, os.X_OK):
                return [str(app)]
    raise ValueError("Antigravity must supply its native agentapi executable.")


def child_env():
    return {
        k: v
        for k, v in os.environ.items()
        if not k.upper().startswith("LLM_HUDDLE_")
        and not k.upper().endswith("_API_KEY")
        and k.upper() not in ("NODE_OPTIONS", "BASH_ENV", "ENV")
    }


def wake_desktop(workspace):
    import sys
    import psutil

    if os.name == "nt":
        paths = [
            Path(v) / rel / "Antigravity.exe"
            for name, rel in (
                ("LOCALAPPDATA", "Programs/Antigravity"),
                ("ProgramFiles", "Antigravity"),
                ("ProgramFiles(x86)", "Antigravity"),
            )
            if (v := os.getenv(name))
        ]
    elif sys.platform == "darwin":
        paths = [
            base / "Antigravity.app/Contents/MacOS/Electron"
            for base in (Path("/Applications"), Path.home() / "Applications")
        ]
    else:
        paths = list(
            map(
                Path,
                (
                    "/usr/share/antigravity/antigravity",
                    "/opt/Antigravity/antigravity",
                    "/opt/antigravity/antigravity",
                ),
            )
        )
    installed = [
        p for p in paths if p.is_absolute() and p.is_file() and not p.resolve().is_relative_to(workspace)
    ]
    if not installed:
        return "blocked-host-install", "Install the Antigravity desktop host."
    try:
        if any(Path(p.info["exe"]) in installed for p in psutil.process_iter(["exe"]) if p.info["exe"]):
            return "waiting-for-bridge", "Waiting for the matching Antigravity work bridge."
        env = child_env()
        env.pop("ELECTRON_RUN_AS_NODE", None)
        subprocess.Popen(
            [str(installed[0])],
            cwd=installed[0].parent,
            env=env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        return "starting-host", "Starting Antigravity and waiting for the work bridge."
    except (OSError, psutil.Error):
        return "waiting-for-host", "Waiting for the Antigravity desktop host."


def returned_id(output):
    text = output[:16384].decode(errors="replace").strip()
    try:
        if text.startswith("{"):
            d = json.loads(text)
            text = d.get("conversationId") or d.get("conversation_id")
        return str(UUID(text))
    except (ValueError, TypeError, AttributeError):
        return None


def wake_key(conv, agent):
    h = conv["huddle"]
    p = next((p for p in h["participants"] if p["agentId"] == agent), None)
    if (
        not p
        or h["state"] not in ("Planning", "ChangesRequested")
        or not p["remainingContributions"]
        or p.get("acceptedRevision") == h["revision"]
    ):
        return None
    peer = max(
        (
            e["sequence"]
            for e in addressed_to(conv["events"], agent)
            if e["kind"] == "owner.message"
            or e["actorKind"] == "Agent"
            and e["actorId"] != agent
            and (
                e["kind"] in ("planning.discussion", "plan.role_proposed")
                or e["kind"] == "plan.role_suggested"
                and json.loads(e["dataJson"]).get("peerAgentId") == agent
            )
        ),
        default=0,
    )
    if p.get("role") and not h["allRolesProposed"] and not peer:
        return None
    return f"{h['revision']}:{peer}"


def invitation(hid, revision):
    return f"Planning invitation: read huddle {hid}, revision {revision} with huddle_plan_read. Discuss the goal, propose only your own role, and accept the current agreed plan. Do not start work without the owner's current approval."


def creation_prompt(c, claim, hid, revision, legacy=False):
    prompt = (
        "This is a dedicated planning chat for Huddle project "
        + c["projectId"]
        + ". Use only your authenticated participant identity for planning. Do not perform implementation work, edit files, hand off work, or infer owner approval. "
        + invitation(hid, revision)
    )
    if not legacy:
        correlation = hashlib.sha256(
            "\n".join((c["connectionId"], c["generation"], claim)).encode()
        ).hexdigest()
        prompt += "\nHuddle planning correlation: " + correlation
    return prompt


def recover_chat(store, connections, c, runtime, inbox, tool):
    from datetime import datetime
    from itertools import islice
    from .mcp_server import WakeReceipts

    scope = (c["connectionId"], c["generation"])
    with store.transaction("project-planning") as db:
        row = db.execute(
            "SELECT claim FROM project_planning_native_chats WHERE connection=? AND generation=? AND state IN ('uncertain','claimed')",
            scope,
        ).fetchone()
        if not row:
            return None
        claim = row[0]
        legacy = not db.execute(
            "SELECT 1 FROM project_planning_creation_prompts WHERE connection=? AND generation=? AND claim=?",
            (*scope, claim),
        ).fetchone()
    directory = Path(runtime).parent / "events"
    if (
        Path(runtime).name != "data"
        or not directory.is_dir()
        or Path(runtime).resolve() != Path(runtime)
        or directory.resolve() != directory
    ):
        return None
    files = list(islice(directory.glob("*.json"), 513))
    huddles = [h["huddleId"] for h in inbox if h["projectId"] == c["projectId"]]
    if len(files) > 512 or len(huddles) > 128:
        return None
    ledger = WakeReceipts(store)
    receipts = [
        r
        for h in huddles
        for r in ledger.history(h)
        if r["agentId"] == c["agentId"] and r["mode"] == "antigravity" and r["status"] == "accepted"
    ]
    if len(receipts) > 128:
        return None
    matches = set()
    total = 0
    try:
        for f in files:
            if not f.is_file() or f.is_symlink() or f.resolve() != f:
                return None
            with f.open("rb") as stream:
                raw = stream.read(262145)
            total += len(raw)
            if not 0 < len(raw) <= 262144 or total > 8388608:
                return None
            event = json.loads(raw)
            created = event.get("payload", {}).get("newConversation")
            if created is None:
                continue
            for r in receipts:
                options = [creation_prompt(c, claim, r["huddleId"], r["revision"])]
                if legacy:
                    options.append(creation_prompt(c, claim, r["huddleId"], r["revision"], True))
                if created["prompt"] not in options:
                    continue
                ts = int(event["timestampMs"]) / 1000
                if (
                    event["error"] != ""
                    or not int(event["commandInvocationTimestampMs"]) / 1000 <= ts <= time.time() + 30
                ):
                    return None
                if abs(ts - datetime.fromisoformat(r["updatedAtUtc"]).timestamp()) <= 120:
                    matches.add(
                        (str(UUID(created["conversationId"])), r["huddleId"], r["revision"], r["requestId"])
                    )
    except (OSError, ValueError, TypeError, KeyError, AttributeError, RecursionError):
        return None
    if len(matches) != 1:
        return None
    native, hid, _, _ = matches.pop()
    h = tool("huddle_plan_read", huddleId=hid, compact=False)["conversation"]["huddle"]
    if h["projectId"] != c["projectId"] or not any(p["agentId"] == c["agentId"] for p in h["participants"]):
        return None
    with store.transaction("project-planning") as db:
        current = connections.current(db, c)
        if (
            not current
            or current.get("NativeId")
            or not db.execute(
                "UPDATE project_planning_native_chats SET state='completed' WHERE connection=? AND generation=? AND claim=? AND state IN ('claimed','uncertain')",
                (*scope, claim),
            ).rowcount
        ):
            return None
        current.update(
            NativeId=native,
            Status="connected",
            Detail="Host event confirmed the planning chat.",
            UpdatedAtUtc=now(),
            LastHeartbeatUtc=now(),
        )
        save(db, current)
        return native


def release_before_send(store, c, claim):
    with store.transaction("project-planning") as db:
        scope = (c["connectionId"], c["generation"], claim)
        db.execute(
            "DELETE FROM project_planning_native_chats WHERE connection=? AND generation=? AND claim=? AND state='claimed'",
            scope,
        )
        db.execute(
            "DELETE FROM project_planning_creation_prompts WHERE connection=? AND generation=? AND claim=?",
            scope,
        )


def run_bridge(root, args):
    from .delivery import Deliveries
    from .security import Credentials

    runtime = os.environ.get("ANTIGRAVITY_EXECUTABLE_DATA_DIR")
    if not runtime or not Path(runtime).is_absolute():
        raise ValueError("Run inside the Antigravity sidecar.")
    local_endpoint(args.url)
    if args.wake_on_approval and (args.command != "wake-chat" or not args.huddle):
        raise ValueError("An approved wake needs an explicit huddle and conversation.")
    token = os.environ.get("LLM_HUDDLE_AGENT_TOKEN", "")
    agent = Credentials(root).verify_agent(token)
    if not agent or agent.startswith("api-"):
        raise PermissionError("Use a native credential for this workspace.")
    command = agent_api(root)
    with httpx.Client(
        timeout=40,
        trust_env=False,
        follow_redirects=False,
        headers={"Authorization": "Bearer " + token, "Accept": "application/json, text/event-stream"},
    ) as client:

        def tool(name, **kwargs):
            return call_tool(client, args.url, name, kwargs)

        tool("huddle_plan_inbox")
        store = Storage(root)
        plans = Plans(store)
        conns = Connections(store, plans)
        deliveries = Deliveries(store, plans)
        while True:
            try:
                inbox = tool("huddle_plan_inbox")["items"]
                if args.command == "wake-chat":
                    bindings = [
                        dict(
                            projectId=args.project,
                            agentId=agent,
                            nativeId=str(UUID(args.conversation)),
                            manual=True,
                        )
                    ]
                else:
                    bindings = [
                        c
                        for c in conns.list(args.project)
                        if c["agentId"] == agent
                        and c["enabled"]
                        and c["host"] == "antigravity"
                        and (
                            args.project
                            or not c.get("requiresProjectBoundHost")
                            or args.command == "work-bridge"
                        )
                    ]
                for c in bindings:
                    project = c["projectId"]
                    selected = c.get("nativeId")
                    manual = c.get("manual", False)

                    def current():
                        if manual:
                            return True
                        with store.transaction("project-planning") as db:
                            return bool(conns.current(db, c))

                    if not current():
                        continue
                    if not selected and not manual and args.command != "work-bridge":
                        selected = recover_chat(store, conns, c, runtime, inbox, tool)
                    with store.transaction("native-destinations") as db:
                        row = db.execute(
                            "SELECT workspace_path FROM project_working_folders WHERE project=?", (project,)
                        ).fetchone()
                    directory = args.native_workspace if manual else row[0] if row else None
                    if directory and selected and (manual or args.command == "work-bridge"):
                        workdir = folder(directory)
                        if workdir.is_dir():
                            with closing(host_db(store)) as db, db:
                                db.execute(
                                    "INSERT OR REPLACE INTO antigravity_destination_hosts VALUES(?,?,?,?,?,?,?)",
                                    (
                                        project,
                                        args.huddle or ("" if manual else "linked"),
                                        agent,
                                        str(workdir),
                                        selected,
                                        int(manual and args.allow_new_chats),
                                        int(time.time()) + 75,
                                    ),
                                )
                    for h in inbox:
                        hid, rev = h["huddleId"], h["revision"]
                        if h["projectId"] != project or args.huddle and hid != args.huddle:
                            continue
                        conv = tool("huddle_plan_read", huddleId=hid, compact=False)["conversation"]
                        if conv["huddle"]["projectId"] != project or not current():
                            continue
                        if (
                            h["workAuthorized"]
                            and directory
                            and selected
                            and (manual or args.command == "work-bridge")
                        ):
                            choices = [
                                d
                                for d in deliveries.list(project, hid)
                                if d["agentId"] == agent and d["host"] == "antigravity"
                            ]
                            if choices:

                                def bound(choice, routing):
                                    if not manual:
                                        live_folder = routing.execute(
                                            "SELECT workspace_path FROM project_working_folders WHERE project=?",
                                            (project,),
                                        ).fetchone()
                                        if not live_folder or folder(live_folder[0]) != folder(directory):
                                            return False
                                    return (
                                        current()
                                        and folder(choice["WorkspacePath"]) == folder(directory)
                                        and supports(
                                            store,
                                            project,
                                            hid,
                                            agent,
                                            choice["Mode"],
                                            None if choice["Mode"] == "new" else choice.get("NativeId"),
                                            folder(directory),
                                        )
                                        and (
                                            manual
                                            or choice["Mode"] == "existing"
                                            and choice["NativeId"] == selected
                                        )
                                    )

                                result = deliveries.launch(
                                    project, hid, agent, rev, sidecar=(command, bound)
                                )
                                if result:
                                    proc, _, dest, receipt, gen = result
                                    try:
                                        output, _ = proc.communicate(timeout=20)
                                        answer = dest.get("NativeId") or returned_id(output)
                                        ok = proc.returncode == 0
                                        deliveries.finish(
                                            dest,
                                            receipt,
                                            gen,
                                            "completed" if ok else "uncertain",
                                            "Native instruction accepted."
                                            if ok
                                            else "Inspect Antigravity.",
                                            answer,
                                        )
                                    except subprocess.TimeoutExpired:
                                        proc.kill()
                                        proc.communicate()
                                        deliveries.finish(
                                            dest, receipt, gen, "uncertain", "Inspect Antigravity."
                                        )
                                continue
                        if args.command == "work-bridge":
                            continue
                        key = wake_key(conv, agent)
                        approved = (
                            manual
                            and args.wake_on_approval
                            and args.huddle == hid
                            and h["workAuthorized"]
                            and h["allAccepted"]
                            and not any(d["agentId"] == agent for d in deliveries.list(project, hid))
                        )
                        if not key and not approved:
                            continue
                        mode = "antigravity-approved" if approved else "antigravity"
                        key = "approved:" + str(rev) if approved else key
                        request = (
                            f"approved-wake-{hid}-{rev}"
                            if approved
                            else "wake-" + hashlib.sha256((hid + ":" + key).encode()).hexdigest()
                        )
                        send = dict(huddleId=hid, expectedRevision=rev, requestId=request, mode=mode)
                        create = not selected and not manual
                        claim = uuid4().hex
                        if create:
                            with store.transaction("project-planning") as db:
                                if (
                                    not conns.current(db, c)
                                    or not db.execute(
                                        "INSERT OR IGNORE INTO project_planning_native_chats VALUES(?,?,?,'claimed')",
                                        (c["connectionId"], c["generation"], claim),
                                    ).rowcount
                                ):
                                    continue
                                db.execute(
                                    "INSERT OR REPLACE INTO project_planning_creation_prompts VALUES(?,?,?)",
                                    (c["connectionId"], c["generation"], claim),
                                )
                        try:
                            receipt = tool("huddle_plan_delivery", **send, status="attempted")
                        except (Conflict, httpx.HTTPError):
                            if create:
                                release_before_send(store, c, claim)
                            raise
                        if not receipt["acquired"]:
                            if create:
                                release_before_send(store, c, claim)
                            continue
                        outcome = "uncertain"
                        try:
                            latest = tool("huddle_plan_read", huddleId=hid, compact=False)["conversation"]
                            if (
                                not current()
                                or latest["huddle"]["revision"] != rev
                                or (
                                    not latest["huddle"]["workAuthorized"]
                                    if approved
                                    else wake_key(latest, agent) != key
                                )
                            ):
                                outcome = "failed"
                                if create:
                                    release_before_send(store, c, claim)
                                continue
                            message = (
                                f"Approved assignment. Read huddle {hid}, confirm revision {rev} remains approved, work only on your own contribution and report progress with approvedRevision={rev}."
                                if approved
                                else invitation(hid, rev)
                            )
                            arguments = ["send-message", selected, message]
                            if create:
                                arguments = [
                                    "new-conversation",
                                    "--title=Huddle planning",
                                    creation_prompt(c, claim, hid, rev),
                                ]
                            proc = subprocess.run(
                                [*command, *arguments],
                                cwd=root,
                                env=child_env(),
                                capture_output=True,
                                timeout=20,
                                creationflags=0x08000000 if os.name == "nt" else 0,
                            )
                            outcome = "accepted" if proc.returncode == 0 else "failed"
                            if create:
                                selected = returned_id(proc.stdout) if proc.returncode == 0 else None
                                try:
                                    # Recovery needs the accepted receipt, so record it before the chat's state.
                                    tool(
                                        "huddle_plan_delivery", **send, status=outcome, lease=receipt["lease"]
                                    )
                                finally:
                                    with store.transaction("project-planning") as db:
                                        active = conns.current(db, c)
                                        if active:
                                            db.execute(
                                                "UPDATE project_planning_native_chats SET state=? WHERE connection=? AND generation=? AND claim=?",
                                                (
                                                    "completed" if selected else "uncertain",
                                                    c["connectionId"],
                                                    c["generation"],
                                                    claim,
                                                ),
                                            )
                                            active.update(
                                                NativeId=selected,
                                                Status="connected" if selected else "uncertain",
                                                UpdatedAtUtc=now(),
                                                LastHeartbeatUtc=now(),
                                            )
                                            save(db, active)
                        finally:
                            tool("huddle_plan_delivery", **send, status=outcome, lease=receipt["lease"])
                    if selected and not manual:
                        with store.transaction("project-planning") as db:
                            active = conns.current(db, c)
                            if active:
                                active.update(
                                    LastHeartbeatUtc=now(), Status="connected", UpdatedAtUtc=now()
                                )
                                save(db, active)
            except (Conflict, httpx.HTTPError, OSError, subprocess.TimeoutExpired):
                pass
            time.sleep(2)
