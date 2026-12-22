"""Opt-in planning connections and bounded CLI planning turns (Codex, Claude, Gemini)."""

import asyncio
from datetime import datetime
import json
import os
from pathlib import Path
import tempfile
from uuid import uuid4

from .native import executable, environment, public
from .planning import addressed_to, build_repo_map
from .storage import Conflict, compact, now

# Registrations without a concrete model leave the choice to the CLI.
NO_MODEL = ("fixture", "default", "unknown")

CLI_HOST_FAMILY = {
    "codex": "CodexGpt",
    "claude": "Claude",
    "gemini": "Gemini",
    "agy": "Gemini",
    "antigravity": "Gemini",
}


def save(db, c):
    db.execute(
        "INSERT OR REPLACE INTO project_planning_connections VALUES(?,?,?,?)",
        (c["ConnectionId"], c["ProjectId"], c["AgentId"], compact(c)),
    )


def present(c):
    alive = bool(
        c["Enabled"]
        and c.get("LastHeartbeatUtc")
        and (datetime.fromisoformat(now()) - datetime.fromisoformat(c["LastHeartbeatUtc"])).total_seconds()
        <= 75
    )
    ready = c["Status"] in ("idle", "connected", "running")
    return dict(
        public(c),
        hostAlive=alive,
        ready=alive and ready,
        status="offline" if c["Enabled"] and ready and not alive else c["Status"],
    )


def _extract_action_json(raw_text):
    text = (raw_text or "").strip()
    if not text:
        raise ValueError("Empty planning output.")
    try:
        parsed = json.loads(text)
    except ValueError:
        start, end = text.find("{"), text.rfind("}")
        if start < 0 or end <= start:
            raise
        parsed = json.loads(text[start : end + 1])
    if isinstance(parsed, dict) and "action" not in parsed:
        for key in ("structured_output", "result", "response"):
            sub = parsed.get(key)
            if isinstance(sub, dict) and "action" in sub:
                return sub
            if isinstance(sub, str) and sub.strip():
                return _extract_action_json(sub)
    return parsed


class Connections:
    def __init__(self, store, plans):
        self.store, self.plans = store, plans

    def list(self, project=None):
        with self.store.transaction("project-planning") as db:
            return [
                present(json.loads(v))
                for (v,) in db.execute(
                    "SELECT value FROM project_planning_connections WHERE (? IS NULL OR project=?) ORDER BY project,agent",
                    (project, project),
                )
            ]

    def set(self, project, agent, enabled, only=False, requested_host=None):
        if type(enabled) != bool or only and not enabled:
            raise ValueError("Choose a valid planning connection setting.")
        with self.store.transaction("project-planning") as db:
            raw = db.execute(
                "SELECT value FROM project_planning_connections WHERE project=? AND agent=?",
                (project, agent),
            ).fetchone()
            old = json.loads(raw[0]) if raw else {}
            registration = next(
                (
                    p
                    for p in self.store.agents()
                    if p["agentId"] == agent and Path(p["workspaceRoot"]).resolve() == self.store.workspace
                ),
                {},
            )
            family = registration.get("family")
            if requested_host is not None:
                if CLI_HOST_FAMILY.get(requested_host) != family:
                    raise ValueError("Requested host does not match registered participant family.")
                host = requested_host
            else:
                host = {
                    "CodexGpt": "codex",
                    "Claude": "claude",
                    "Gemini": "antigravity",
                }.get(family)
            if not enabled and old:
                host = old["Host"]
            if not host or agent.startswith("api-"):
                raise ValueError("Register a native participant in this workspace.")
            if old and (
                host != old["Host"] or Path(old["WorkspacePath"]).resolve() != self.store.workspace
            ):
                raise Conflict("Connection belongs to a different host or workspace.")
            if old and (only or old["Enabled"] == enabled):
                return present(old)
            if (
                enabled
                and db.execute(
                    "SELECT count(*) FROM project_planning_connections WHERE json_extract(value,'$.Enabled')=1"
                ).fetchone()[0]
                >= 128
            ):
                raise Conflict("Connection limit reached.")
            c = dict(
                ConnectionId=old.get("ConnectionId") or uuid4().hex,
                ProjectId=project,
                AgentId=agent,
                Host=host,
                WorkspacePath=str(self.store.workspace),
                Enabled=enabled,
                Generation=uuid4().hex,
                Status=("uncertain" if old.get("Status") == "uncertain" else "waiting")
                if enabled
                else "disconnected",
                Detail="Awaiting the native planning host." if enabled else "Planning disconnected.",
                NativeId=old.get("NativeId"),
                LastHeartbeatUtc=None,
                UpdatedAtUtc=now(),
                RequiresProjectBoundHost=old.get(
                    "RequiresProjectBoundHost", only and host == "antigravity"
                ),
            )
            save(db, c)
            return present(c)

    def current(self, db, c):
        row = db.execute(
            "SELECT value FROM project_planning_connections WHERE id=?", (c["connectionId"],)
        ).fetchone()
        v = json.loads(row[0]) if row else {}
        return v if v.get("Enabled") and v["Generation"] == c["generation"] else None

    async def turn(self, c, h):
        agent, hid, revision, host = c["agentId"], h["huddleId"], h["revision"], c["host"]
        registration = next(
            (a for a in self.store.agents() if a["agentId"] == agent),
            {},
        )
        model_id = registration.get("modelId")
        model_flags = ["--model", model_id] if model_id and model_id.lower() not in NO_MODEL else []

        conversation = self.plans.conversation(hid, project=c["projectId"])
        events = conversation["events"]
        peer = max(
            (
                e["sequence"]
                for e in addressed_to(events, agent)
                if e["actorKind"] != "Agent" or e["actorId"] != agent
            ),
            default=0,
        )
        repo_map = build_repo_map(self.store, c["projectId"])
        blackboard = [
            dict(key=b["key"], version=b["version"], title=b["title"], authorId=b["authorId"])
            for b in self.plans.blackboard_list(hid)
        ][:16]
        recent_events = [
            dict(actor=e["actorId"], kind=e["kind"], message=(e.get("message") or "")[:1200])
            for e in events
            if e["kind"] in ("planning.discussion", "plan.role_suggested", "owner.message")
        ][-8:]

        while True:
            huddle_block = dict(
                HuddleId=hid,
                Goal=h["goal"],
                LeaderAgentId=h.get("leaderAgentId"),
                WorkspaceMode=h.get("workspaceMode", "auto"),
            )
            if repo_map:
                huddle_block["RepoMap"] = repo_map
            huddle_block.update(
                Revision=revision,
                OwnerFeedback=h.get("ownerFeedback"),
                PathLeases=h.get("pathLeases"),
                Blackboard=blackboard,
                participants=[
                    dict(
                        AgentId=p["agentId"],
                        Role=p.get("role"),
                        Contribution=p.get("contribution"),
                        AcceptedRevision=p.get("acceptedRevision"),
                    )
                    for p in h["participants"]
                ],
            )
            data = dict(
                instructions="Use no tools. Coordinate with leaderAgentId and workspaceMode. Discuss the goal and propose only your own role. Accept the exact revision only after reviewing every proposed contribution. Work requires owner approval. Return JSON with action, role, contribution and message.",
                participantAgentId=agent,
                huddle=huddle_block,
                events=recent_events,
            )
            prompt = compact(data).encode("utf-8")
            if len(prompt) <= 24000:
                break
            if recent_events:
                recent_events.pop(0)
            elif blackboard:
                blackboard.pop()
            elif repo_map:
                repo_map = None
            else:
                return

        with self.store.transaction("project-planning") as db:
            current = self.current(db, c)
            if not current:
                return
            cid, gen = c["connectionId"], c["generation"]
            if (
                db.execute(
                    "SELECT count(*) FROM project_planning_turns WHERE connection=? AND huddle=?",
                    (cid, hid),
                ).fetchone()[0]
                >= 12
            ):
                return
            if db.execute(
                "SELECT 1 FROM project_planning_turns WHERE connection=? AND generation=? AND json_extract(value,'$.Status')='running'",
                (cid, gen),
            ).fetchone():
                return
            claim = uuid4().hex
            turn = dict(
                ConnectionId=cid,
                HuddleId=hid,
                Revision=revision,
                EventSequence=peer,
                Claim=claim,
                Status="running",
                Detail="Planning turn claimed.",
                StartedAtUtc=now(),
            )
            if not db.execute(
                "INSERT OR IGNORE INTO project_planning_turns VALUES(?,?,?,?,?,?,?)",
                (cid, gen, hid, revision, peer, claim, compact(turn)),
            ).rowcount:
                return
            current.update(Status="running", UpdatedAtUtc=now(), LastHeartbeatUtc=now())
            save(db, current)
        status = "failed"
        try:
            with tempfile.TemporaryDirectory(prefix="llm-huddle-planning-") as tmp:
                schema_obj = dict(
                    type="object",
                    properties=dict(
                        action=dict(type="string", enum=["propose", "accept", "discuss"]),
                        **{k: dict(type="string") for k in ("role", "contribution", "message")},
                    ),
                    required=["action", "role", "contribution", "message"],
                    additionalProperties=False,
                )
                schema_json = compact(schema_obj)
                schema = Path(tmp) / "reply.schema.json"
                schema.write_text(schema_json)
                with self.store.transaction("project-planning") as db:
                    if not self.current(db, c):
                        return
                    latest = self.plans.conversation(hid, project=c["projectId"])["huddle"]
                    if latest["revision"] != revision or latest["state"] not in (
                        "Planning",
                        "ChangesRequested",
                    ):
                        return

                exe = executable(host)
                if not exe:
                    return
                if host == "codex":
                    flags = [
                        "exec",
                        *model_flags,
                        "--json",
                        "--ephemeral",
                        "--ignore-user-config",
                        "--ignore-rules",
                        "--strict-config",
                        "--skip-git-repo-check",
                        "--sandbox",
                        "read-only",
                    ]
                    for feature in "shell_tool apps plugins hooks browser_use computer_use code_mode code_mode_host multi_agent multi_agent_v2 skill_mcp_dependency_install skill_search workspace_dependencies tool_suggest".split():
                        flags.extend(["--disable", feature])
                    flags.extend(
                        [
                            "-c",
                            "plugins._default.enabled=false",
                            "-c",
                            'web_search="disabled"',
                            "-c",
                            "project_doc_max_bytes=0",
                            "-c",
                            'forced_login_method="chatgpt"',
                            "--output-schema",
                            str(schema),
                            "-",
                        ]
                    )
                elif host == "claude":
                    flags = [
                        *model_flags,
                        "--permission-mode",
                        "plan",
                        "--print",
                        "--output-format",
                        "json",
                        "--json-schema",
                        schema_json,
                    ]
                elif host in ("gemini", "agy"):
                    flags = [
                        *model_flags,
                        "--approval-mode",
                        "plan",
                        "--output-format",
                        "json",
                        "-p",
                        "Return strictly one JSON planning action object matching action, role, contribution, message.",
                    ]
                else:
                    return

                proc = await asyncio.create_subprocess_exec(
                    exe,
                    *flags,
                    env=environment(),
                    cwd=tmp,
                    stdin=asyncio.subprocess.PIPE,
                    stdout=asyncio.subprocess.PIPE,
                    stderr=asyncio.subprocess.DEVNULL,
                    limit=65536,
                    creationflags=0x08000000 if os.name == "nt" else 0,
                )
                final = None
                done = False
                try:
                    async with asyncio.timeout(60):
                        proc.stdin.write(prompt)
                        await proc.stdin.drain()
                        proc.stdin.close()
                        if host == "codex":
                            while line := await proc.stdout.readline():
                                e = json.loads(line)
                                if e.get("type") in ("error", "turn.failed"):
                                    return
                                if e.get("type") == "turn.completed":
                                    done = True
                                if (
                                    e.get("type") == "item.completed"
                                    and e.get("item", {}).get("type") == "agent_message"
                                    and e["item"].get("phase") in (None, "final_answer")
                                ):
                                    final = e["item"].get("text")
                            if await proc.wait() != 0 or not done or not final or len(final) > 8000:
                                return
                            action = json.loads(final)
                        else:
                            raw_out = await proc.stdout.read(65536)
                            if await proc.wait() != 0 or not raw_out or len(raw_out) > 65536:
                                return
                            action = _extract_action_json(raw_out.decode("utf-8", errors="replace"))
                finally:
                    if proc.returncode is None:
                        proc.kill()
                        await proc.wait()
                terms = dict(agentId=agent, huddleId=hid, expectedRevision=revision)
                if action["action"] in ("role", "propose"):
                    op = "agent.propose_role"
                    terms.update(role=action["role"], contribution=action["contribution"])
                elif action["action"] == "accept":
                    op = "agent.accept"
                elif action["action"] == "discuss":
                    op = "agent.discuss_planning"
                    terms = dict(
                        agentId=agent, huddleId=hid, message=action["message"], planningRevision=revision
                    )
                else:
                    return
                with self.store.transaction("project-planning") as db:
                    if self.current(db, c):
                        self.plans.act(op, "native-planner:" + claim, terms)
                        status = "completed"
        except (OSError, ValueError, TypeError, KeyError, LookupError, TimeoutError):
            pass
        finally:
            with self.store.transaction("project-planning") as db:
                turn.update(
                    Status=status,
                    CompletedAtUtc=now(),
                    Detail="Planning action recorded."
                    if status == "completed"
                    else "No planning action confirmed.",
                )
                db.execute(
                    "UPDATE project_planning_turns SET value=? WHERE claim=?", (compact(turn), claim)
                )
                current = self.current(db, c)
                if current:
                    current.update(
                        Status="idle" if status == "completed" else "failed",
                        Detail=turn["Detail"],
                        UpdatedAtUtc=now(),
                        LastHeartbeatUtc=now(),
                    )
                    save(db, current)

    async def run(self):
        while True:
            remote = self.store.remote_agents()
            for c in self.list():
                host = c["host"]
                if (
                    not c["enabled"]
                    or c["agentId"] in remote
                    or host not in ("codex", "claude", "gemini", "agy")
                    or not executable(host)
                ):
                    continue
                expected_family = CLI_HOST_FAMILY[host]
                if not any(
                    a["agentId"] == c["agentId"]
                    and a["family"] == expected_family
                    and Path(a["workspaceRoot"]).resolve() == self.store.workspace
                    for a in self.store.agents()
                ):
                    continue
                with self.store.transaction("project-planning") as db:
                    active = self.current(db, c)
                    if not active:
                        continue
                    active.update(
                        LastHeartbeatUtc=now(),
                        Status=active["Status"]
                        if active["Status"] in ("failed", "uncertain", "running")
                        else "idle",
                    )
                    save(db, active)
                for h in self.plans.list(project=c["projectId"]):
                    if h["state"] not in ("Planning", "ChangesRequested"):
                        continue
                    p = next((p for p in h["participants"] if p["agentId"] == c["agentId"]), {})
                    if (
                        p.get("remainingContributions")
                        and p.get("acceptedRevision") != h["revision"]
                        and (not p.get("role") or h["allRolesProposed"])
                    ):
                        await self.turn(c, h)
            await asyncio.sleep(2)
