import asyncio
from contextlib import suppress
from datetime import datetime
import json
from pathlib import Path
import re
from uuid import uuid4

from .storage import OWNER, Conflict, bounded, compact, fingerprint, now

# Automatic turns one agent may take on peer messages before the owner speaks again.
AUTOMATIC_TURN_LIMIT = 6
WORKSPACE_MODES = ("auto", "worktree", "shared-leases", "sequential")
NEGOTIATING = ("Planning", "ChangesRequested")
WORK_THREAD_KINDS = (
    "work.approved",
    "work.progress",
    "work.native_reply",
    "owner.message",
    "work.review",
    "work.checkpoint_requested",
    "work.checkpoint_resolved",
    "blackboard.published",
)
REPO_MAP_SKIP = {
    ".git",
    ".llm-huddle",
    "node_modules",
    ".venv",
    "venv",
    "__pycache__",
    "bin",
    "obj",
    ".vs",
    ".idea",
    "dist",
    "build",
    "target",
    "coverage",
}


class PlanSignal:
    def __init__(self):
        self.version = 0
        self._waiters = set()

    def pulse(self):
        self.version += 1
        for loop, ev in list(self._waiters):
            try:
                loop.call_soon_threadsafe(ev.set)
            except RuntimeError:
                self._waiters.discard((loop, ev))

    async def wait(self, seen_version, timeout):
        if self.version != seen_version or timeout <= 0:
            return self.version
        loop = asyncio.get_running_loop()
        ev = asyncio.Event()
        entry = (loop, ev)
        self._waiters.add(entry)
        try:
            if self.version != seen_version:
                return self.version
            with suppress(TimeoutError):
                await asyncio.wait_for(ev.wait(), timeout)
            return self.version
        finally:
            self._waiters.discard(entry)


def ensure_blackboard(db):
    db.execute(
        """CREATE TABLE IF NOT EXISTS planning_blackboard(
            huddle_id TEXT NOT NULL,
            entry_key TEXT NOT NULL,
            version INTEGER NOT NULL,
            author_id TEXT NOT NULL,
            title TEXT NOT NULL,
            content_type TEXT NOT NULL,
            content TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            PRIMARY KEY(huddle_id, entry_key)
        )"""
    )


def ensure_planning_calls(db):
    db.execute(
        """CREATE TABLE IF NOT EXISTS planning_calls(
            huddle TEXT NOT NULL,
            agent TEXT NOT NULL,
            turn TEXT NOT NULL,
            micros INTEGER NOT NULL,
            status TEXT NOT NULL,
            usage_micros INTEGER,
            uncached_tokens INTEGER NOT NULL DEFAULT 0,
            cached_tokens INTEGER NOT NULL DEFAULT 0,
            cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(huddle,agent,turn)
        )"""
    )
    cols = {r[1] for r in db.execute("PRAGMA table_info(planning_calls)")}
    for col in ("uncached_tokens", "cached_tokens", "cache_write_tokens", "output_tokens"):
        if col not in cols:
            db.execute(f"ALTER TABLE planning_calls ADD COLUMN {col} INTEGER NOT NULL DEFAULT 0")


def build_repo_map(store, project_id, max_bytes=2000):
    with store.transaction("native-destinations") as db:
        row = db.execute(
            "SELECT workspace_path FROM project_working_folders WHERE project=?", (project_id,)
        ).fetchone()
    if not row or not row[0]:
        return None
    try:
        root = Path(row[0])
        if not root.is_absolute() or root.is_symlink() or not root.is_dir():
            return None
        root = root.resolve()
    except OSError:
        return None
    lines = []
    try:
        entries = sorted(root.iterdir(), key=lambda p: (not p.is_dir(), p.name.lower()))
    except OSError:
        return None
    for entry in entries[:40]:
        if entry.name in REPO_MAP_SKIP or entry.is_symlink():
            continue
        if entry.is_dir():
            children = []
            try:
                sub_entries = sorted(entry.iterdir(), key=lambda p: (not p.is_dir(), p.name.lower()))
                for sub in sub_entries:
                    if sub.name in REPO_MAP_SKIP or sub.is_symlink():
                        continue
                    children.append(sub.name + ("/" if sub.is_dir() else ""))
                    if len(children) >= 6:
                        break
            except OSError:
                pass
            if children:
                lines.append(f"{entry.name}/ ({', '.join(children)})")
            else:
                lines.append(f"{entry.name}/")
        elif entry.is_file():
            lines.append(entry.name)
    if not lines:
        return None
    out = []
    used = 0
    for line in lines:
        encoded_len = len(line.encode("utf-8")) + (1 if out else 0)
        if used + encoded_len > max_bytes:
            break
        out.append(line)
        used += encoded_len
    return "\n".join(out) if out else None


def elect_leader(agents, profiles=None):
    bindings = {k.lower(): str(v) for k, v in (profiles or {}).items()}

    def score(agent_id):
        aid = agent_id.lower()
        pts = 0 if aid.startswith("api-") else 100
        haystack = f"{aid} {bindings.get(aid, '')}".lower()
        if any(k in haystack for k in ("opus", "carbon", "pro", "o3")):
            pts += 40
        elif any(k in haystack for k in ("astra", "gpt-5", "sonnet", "claude")):
            pts += 30
        elif any(k in haystack for k in ("neon", "codex", "gemini")):
            pts += 20
        else:
            pts += 10
        return (-pts, aid)

    return min(agents, key=score)


def validate_blackboard_key(raw_key):
    entry_key = bounded(raw_key, 128).strip()
    if (
        ".." in entry_key
        or entry_key.startswith("/")
        or entry_key.endswith("/")
        or not re.fullmatch(r"[a-zA-Z0-9._/-]{1,128}", entry_key)
    ):
        raise ValueError("Invalid blackboard key.")
    return entry_key


def normalize_leases(path_leases, participant_ids):
    if path_leases is None:
        return None
    if not isinstance(path_leases, dict):
        raise ValueError("Path leases must map participant IDs to glob lists.")
    valid = set(participant_ids)
    result = {}
    for raw_agent_id, patterns in path_leases.items():
        if not isinstance(raw_agent_id, str) or not raw_agent_id.strip():
            raise ValueError("Path lease keys must be huddle participants.")
        agent_id = raw_agent_id.strip().lower()
        if agent_id not in valid:
            raise ValueError("Path lease keys must be huddle participants.")
        if not isinstance(patterns, list) or len(patterns) > 64:
            raise ValueError("Path leases require a bounded pattern list.")
        result[agent_id] = [bounded(p, 256).strip() for p in patterns]
    return dict(sorted(result.items()))


def parse_mentions(h, message=None, explicit=None):
    valid = {p["agentId"] for p in h["participants"]}
    valid_lower = {a.lower(): a for a in valid}
    raw_tokens = set()
    if explicit is not None:
        if not isinstance(explicit, list) or any(not isinstance(x, str) for x in explicit):
            raise ValueError("Mentions must be a list of agent IDs.")
        for item in explicit:
            token = item.strip().lstrip("@").lower()
            if token:
                raw_tokens.add(token)
    if isinstance(message, str) and message:
        for match in re.findall(r"(?<![a-zA-Z0-9_.-])@([a-zA-Z0-9_-]+)(?![a-zA-Z0-9_/-])", message):
            raw_tokens.add(match.lower())
    resolved = set()
    for token in raw_tokens:
        if token == "all":
            resolved.update(valid)
        elif token == "leader":
            leader = h.get("leaderAgentId")
            if leader and leader in valid:
                resolved.add(leader)
        elif token in valid_lower:
            resolved.add(valid_lower[token])
    return sorted(resolved)


def is_chat(h):
    """A chat thread has no roles or approval. The owner writes and the addressed agents answer."""
    return h.get("kind") == "chat"


def addressed_to(events, agent):
    """Leaves out owner messages addressed to other agents, and the answers to them."""
    addressed = True
    for e in events:
        if e["kind"] in ("owner.message", "planning.discussion"):
            try:
                data = json.loads(e.get("dataJson") or "{}")
            except ValueError:
                data = {}
            named = (data.get("mentions") if isinstance(data, dict) else None) or []
            if e["kind"] == "owner.message":
                addressed = not named or agent in named
            if not (agent in named if named else addressed):
                continue
        elif e["actorKind"] == "Owner":
            addressed = True
        yield e


def mentions_of(e):
    try:
        data = json.loads(e.get("dataJson") or "{}")
    except ValueError:
        return []
    return (data.get("mentions") if isinstance(data, dict) else None) or []


def handoff(db, h, agent, terms):
    """The message that a receipt of this agent answers."""
    stages = ("received", "acknowledged", "answered")
    if terms["status"] not in stages:
        raise ValueError("Unknown receipt status.")
    if terms["status"] == "answered":
        bounded(terms.get("answer"), 8000)
    elif terms.get("answer") is not None:
        raise ValueError("Only an answered receipt accepts a message.")
    rows = db.execute(
        "SELECT payload_json FROM planning_huddle_events WHERE huddle_id=? ORDER BY sequence", (h["huddleId"],)
    ).fetchall()
    events = [json.loads(r[0]) for r in rows]
    target = next((e for e in events if e["eventId"] == terms["eventId"] and e["revision"] == h["revision"]), None)
    kinds = "work.review work.progress planning.discussion owner.message work.checkpoint_resolved work.native_reply".split()
    data = json.loads((target or {}).get("dataJson") or "{}")
    addressed = agent in (data.get("mentions") or []) or data.get("targetAgentId") == agent
    if not target or target["kind"] not in kinds or wrote(target, agent) or not addressed:
        raise ValueError("Choose a message addressed to you in this revision.")
    for e in events:
        if wrote(e, agent) and e["sequence"] > target["sequence"]:
            said = json.loads(e.get("dataJson") or "{}")
            if said.get("replyToEventId") == target["eventId"] and stages.index(said["receipt"]) >= stages.index(terms["status"]):
                raise Conflict("This handoff already reached that stage or later.")
    return target


def from_plan(e):
    """True for an event in a chat thread that belongs to one of its plans."""
    return "planId" in (e.get("dataJson") or "") and "planId" in json.loads(e["dataJson"])


def wrote(e, agent):
    return e["actorKind"] == "Agent" and e["actorId"] == agent


def chat_message(e):
    return e["kind"] in ("owner.message", "planning.discussion", "work.native_reply", "plan.started") and bool(
        e.get("message")
    )


def chat_target(conversation, agent, claimed):
    h = conversation["huddle"]
    if not is_chat(h) or h["state"] != "Open" or all(p["agentId"] != agent for p in h["participants"]):
        return None
    return next(
        (
            e
            for e in reversed(conversation["events"])
            if e["sequence"] > claimed and chat_message(e) and not wrote(e, agent) and agent in mentions_of(e)
        ),
        None,
    )


def chat_turn_held(conversation, agent, claimed):
    """True when a peer's message waits because the agent reached its limit of automatic turns."""
    target = chat_target(conversation, agent, claimed)
    if not target:
        return False
    spoke = max((e["sequence"] for e in conversation["events"] if e["actorKind"] == "Owner"), default=0)
    replies = sum(
        wrote(e, agent) and e["kind"] == "work.native_reply" and not from_plan(e) and e["sequence"] > spoke
        for e in conversation["events"]
    )
    return target["sequence"] > spoke and replies > AUTOMATIC_TURN_LIMIT


def next_chat_turn(conversation, agent, claimed, read):
    """What one agent has not read yet. A failed turn's messages are sent again with the next one."""
    target = chat_target(conversation, agent, claimed)
    if not target or chat_turn_held(conversation, agent, claimed):
        return None
    events = conversation["events"]
    return dict(
        target=target["sequence"],
        through=events[-1]["sequence"],
        messages=[
            e
            for e in events
            if e["sequence"] > read and chat_message(e) and (not wrote(e, agent) or from_plan(e))
        ],
    )


def chat_agents(agents):
    if not isinstance(agents, list) or any(not isinstance(a, str) or not a.strip() for a in agents):
        raise ValueError("Choose between one and eight installed agents.")
    agents = sorted({a.strip().lower() for a in agents})
    if not 1 <= len(agents) <= 8 or any(a.startswith("api-") for a in agents):
        raise ValueError("Choose between one and eight installed agents.")
    return agents


def newcomer(agent):
    return dict(agentId=agent, discussionCount=0, proposalCount=0)


def visible_ids(db, project=None):
    """A plan is in Trash together with its thread."""
    return [
        r[0]
        for r in db.execute(
            """SELECT huddle_id FROM visible_huddles WHERE (?1 IS NULL OR project_id=?1)
            AND (json_extract(payload_json,'$.parentId') IS NULL
                 OR json_extract(payload_json,'$.parentId') IN (SELECT huddle_id FROM visible_huddles))""",
            (project,),
        )
    ]


def plan_ids(db, project, thread):
    return [
        r[0]
        for r in db.execute(
            """SELECT huddle_id FROM visible_huddles WHERE project_id=? AND json_extract(payload_json,'$.parentId')=?
            ORDER BY json_extract(payload_json,'$.createdAtUtc')""",
            (project, thread),
        )
    ]


def snapshot(h):
    fields = ("agentId", "role", "contribution")
    terms = dict(
        revision=h["revision"],
        goal=h["goal"],
        roles=[{k: p[k] for k in fields if k in p} for p in h["participants"]],
    )
    if "ownerFeedback" in h:
        terms["ownerFeedback"] = h["ownerFeedback"]
    return terms


def flags(h):
    people = h["participants"]
    for p in people:
        p["remainingContributions"] = max(0, 20 - p["proposalCount"] - p["discussionCount"])
    h["allRolesProposed"] = all(p.get("role") and p.get("contribution") for p in people)
    h["allAccepted"] = h["allRolesProposed"] and all(
        p.get("acceptedRevision") == h["revision"] for p in people
    )
    h["workAuthorized"] = h["state"] == "Approved"
    h.setdefault("leaderAgentId", None)
    h.setdefault("workspaceMode", "auto")
    h.setdefault("pathLeases", None)


def append(db, h, actor, identity, kind, message=None, data=None, revision=None):
    entry = dict(
        sequence=0,
        eventId=uuid4().hex,
        huddleId=h["huddleId"],
        revision=revision or h["revision"],
        actorKind=actor,
        actorId=identity,
        kind=kind,
        createdAtUtc=now(),
    )
    if message is not None:
        entry["message"] = message
    if data is not None:
        entry["dataJson"] = compact(data)
    h["updatedAtUtc"] = entry["createdAtUtc"]
    h["lastEventSequence"] = db.execute(
        "INSERT INTO planning_huddle_events(huddle_id,payload_json) VALUES(?,?)",
        (h["huddleId"], compact(entry)),
    ).lastrowid
    flags(h)
    db.execute(
        "INSERT INTO planning_huddles VALUES(?,?,?) ON CONFLICT(huddle_id) DO UPDATE SET payload_json=excluded.payload_json",
        (h["huddleId"], h["projectId"], compact(h)),
    )


def lookup(db, hid):
    row = db.execute("SELECT payload_json FROM visible_huddles WHERE huddle_id=?", (hid,)).fetchone()
    if not row:
        raise LookupError("Huddle unavailable.")
    h = json.loads(row[0])
    if (
        h.get("parentId")
        and not db.execute("SELECT 1 FROM visible_huddles WHERE huddle_id=?", (h["parentId"],)).fetchone()
    ):
        raise LookupError("Huddle unavailable.")
    h.setdefault("leaderAgentId", None)
    h.setdefault("workspaceMode", "auto")
    h.setdefault("pathLeases", None)
    if h["state"] in ("Planning", "ChangesRequested") and datetime.fromisoformat(
        h["planningExpiresAtUtc"]
    ) <= datetime.fromisoformat(now()):
        h["state"] = "Expired"
        append(db, h, "System", "planning-timeout", "planning.expired")
    return h


def revise(h):
    h["revision"] += 1
    for p in h["participants"]:
        p.pop("acceptedRevision", None)


class Plans:
    def __init__(self, storage):
        self.store = storage
        self.signal = PlanSignal()

    def rename(self, project, hid, revision, title):
        bounded(title, 120)
        with self.store.transaction("planning") as db:
            h = lookup(db, hid)
            if h["projectId"] != project:
                raise LookupError("Huddle unavailable.")
            if h["revision"] != revision:
                raise Conflict("Read the latest revision.")
            h["title"] = title.strip()
            db.execute("UPDATE planning_huddles SET payload_json=? WHERE huddle_id=?", (compact(h), hid))
        self.signal.pulse()
        return h

    def trash(self, action=None, project=None, thread=""):
        record = self.store.project(project) if action == "move" else None
        mutated = False
        with self.store.transaction("planning") as db:
            if action is None:
                rows = db.execute(
                    """SELECT project,thread,title,deleted FROM workspace_trash t WHERE active=1 AND owner=?
                    AND (thread='' OR NOT EXISTS (SELECT 1 FROM workspace_trash p WHERE p.project=t.project AND p.thread='' AND p.active=1))
                    ORDER BY deleted DESC,project,thread""",
                    (OWNER,),
                )
                return dict(
                    items=[
                        dict(projectId=p, threadId=t or None, title=label, deletedAt=ts)
                        for p, t, label, ts in rows
                    ]
                )
            if (
                thread
                and db.execute(
                    "SELECT 1 FROM workspace_trash WHERE project=? AND thread='' AND active=1", (project,)
                ).fetchone()
            ):
                raise LookupError("Project is in Trash.")
            if action == "restore":
                if not db.execute(
                    "UPDATE workspace_trash SET active=0 WHERE project=? AND thread=? AND owner=? AND active=1",
                    (project, thread, OWNER),
                ).rowcount:
                    raise LookupError("Item unavailable.")
                result = dict(restored=True)
                mutated = True
            else:
                ids = (
                    [thread, *plan_ids(db, project, thread)]
                    if thread
                    else visible_ids(db, project)
                )
                title = record["name"]
                for hid in ids:
                    h = lookup(db, hid)
                    if h["projectId"] != project:
                        raise LookupError("Huddle unavailable.")
                    h["state"] = "Stopped"
                    append(db, h, "Owner", OWNER, "huddle.stopped", "Moved to Trash.")
                    if thread == hid:
                        title = h.get("title") or h["goal"]
                db.execute(
                    "INSERT OR REPLACE INTO workspace_trash VALUES(?,?,?,?,?,1)",
                    (project, thread, title, OWNER, now()),
                )
                result = dict(moved=True)
                mutated = True
        if mutated:
            self.signal.pulse()
        return result

    def change(self, operation, request, terms, apply):
        bounded(request, 256)
        digest = fingerprint(dict(operation=operation, terms=terms))
        applied = False
        with self.store.transaction("planning") as db:
            prior = db.execute(
                "SELECT fingerprint,huddle_id FROM planning_huddle_requests WHERE request_id=?", (request,)
            ).fetchone()
            if prior:
                if prior[0] != digest:
                    raise Conflict("Request ID already used with different planning terms.")
                return lookup(db, prior[1])
            h = apply(db)
            db.execute(
                "INSERT INTO planning_huddle_requests VALUES(?,?,?)", (request, digest, h["huddleId"])
            )
            applied = True
        if applied:
            self.signal.pulse()
        return h

    def create(
        self,
        project,
        goal,
        agents,
        request,
        budget=0,
        manual=False,
        initiator=None,
        routes=None,
        available=None,
        leader=None,
        workspace_mode=None,
        path_leases=None,
        parent=None,
    ):
        bounded(goal, 20000)
        if not isinstance(agents, list) or any(not isinstance(a, str) or not a.strip() for a in agents):
            raise ValueError("Select between two and eight distinct agents.")
        agents = [a.strip().lower() for a in agents]
        if not (1 if parent else 2) <= len(agents) <= 8 or len(set(agents)) != len(agents):
            raise ValueError("Select between two and eight distinct agents.")
        if type(manual) != bool or type(budget) not in (int, float):
            raise ValueError("Invalid manual approval flag or budget.")
        registered_agents = self.store.agents()
        if available is None:
            available = {
                p["agentId"].lower() for p in registered_agents if not p["agentId"].lower().startswith("api-")
            }
        else:
            available = {a.lower() for a in available}
        selected = {a.lower(): r for a, r in sorted((routes or {}).items()) if a.lower() in agents}
        if (
            set(agents) - available - set(selected)
            or not selected
            and budget != 0
            or not 0 <= budget <= 25
            or selected
            and budget < sum(float(r[1]) for r in selected.values())
        ):
            raise ValueError(
                "Choose available participants and a budget covering the first call for each API participant."
            )
        if selected and len(goal.encode()) > 8000:
            raise ValueError("API planning goals must fit in 8,000 UTF-8 bytes.")
        mode = "auto" if workspace_mode is None else workspace_mode
        if mode not in WORKSPACE_MODES:
            raise ValueError("Invalid workspace mode.")
        agents = sorted(agents)
        leases = normalize_leases(path_leases, agents)
        profiles = {a: r[0] for a, r in selected.items()}
        explicit_leader = None
        if leader is not None:
            if not isinstance(leader, str):
                raise ValueError("Invalid leader agent ID.")
            explicit_leader = leader.strip().lower() or None
        if explicit_leader:
            if explicit_leader not in agents:
                raise ValueError("Leader must be one of the selected huddle participants.")
            if explicit_leader.startswith("api-") and any(not a.startswith("api-") for a in agents):
                raise ValueError("Choose a native participant as leader when native agents are present.")
            chosen_leader = explicit_leader
        else:
            chosen_leader = elect_leader(agents, profiles)
        terms = dict(
            projectId=project, goal=goal, agents=agents, planningBudgetUsd=budget, profiles=profiles
        )
        if initiator:
            terms["initiatingAgentId"] = initiator
        if explicit_leader:
            terms["leaderAgentId"] = explicit_leader
        if mode != "auto":
            terms["workspaceMode"] = mode
        if leases is not None:
            terms["pathLeases"] = leases
        if manual:
            terms = dict(creation=terms, requireManualApproval=True)
        if parent:
            terms = dict(creation=terms, parentId=parent)

        def create(db):
            if db.execute(
                "SELECT 1 FROM workspace_trash WHERE project=? AND thread='' AND active=1", (project,)
            ).fetchone():
                raise Conflict("Project is in the trash.")
            existing = [lookup(db, i) for i in visible_ids(db)]
            thread = next((h for h in existing if h["huddleId"] == parent), None)
            if parent:
                if not thread or thread["projectId"] != project:
                    raise LookupError("Thread not found.")
                if not is_chat(thread) or thread["state"] != "Open":
                    raise Conflict("Make the plan in an open chat thread.")
                if not set(agents) <= {p["agentId"] for p in thread["participants"]}:
                    raise ValueError("Choose agents of this thread.")
                if any(h.get("parentId") == parent and h["state"] in NEGOTIATING for h in existing):
                    raise Conflict(
                        "This thread already has an open plan. Approve it, change it or drop it first."
                    )
            # A thread collects many finished plans, so only the open ones count.
            if (
                sum(
                    h["state"] in NEGOTIATING or h["state"] == "Approved" and not h.get("parentId")
                    for h in existing
                )
                >= 128
            ):
                raise Conflict("Active huddle limit reached.")
            ts = now()
            h = dict(
                huddleId=uuid4().hex,
                projectId=project,
                goal=goal,
                revision=1,
                state="Planning",
                participants=[newcomer(a) for a in agents],
                createdAtUtc=ts,
                updatedAtUtc=ts,
                planningExpiresAtUtc=now(24),
                planningBudgetUsd=budget,
                modelProfiles=profiles,
                requiresFreshApproval=False,
                requireManualApproval=manual,
                leaderAgentId=chosen_leader,
                workspaceMode=mode,
                pathLeases=leases,
            )
            if parent:
                h["parentId"] = parent
            append(
                db,
                h,
                "Agent" if initiator else "Owner",
                initiator or OWNER,
                "huddle.created",
                data=snapshot(h),
            )
            if thread:
                append(
                    db,
                    thread,
                    "Agent" if initiator else "Owner",
                    initiator or OWNER,
                    "plan.started",
                    goal,
                    dict(planId=h["huddleId"]),
                )
            return h

        return self.change("agent.create" if initiator else "owner.create", request, terms, create)

    def insert_chat(self, db, project, title, agents, is_default):
        if db.execute(
            "SELECT 1 FROM workspace_trash WHERE project=? AND thread='' AND active=1", (project,)
        ).fetchone():
            raise Conflict("Project is in the trash.")
        ts = now()
        h = dict(
            huddleId=uuid4().hex,
            projectId=project,
            goal=title,
            revision=1,
            state="Open",
            participants=[newcomer(a) for a in agents],
            createdAtUtc=ts,
            updatedAtUtc=ts,
            planningExpiresAtUtc=ts,
            planningBudgetUsd=0,
            modelProfiles={},
            requiresFreshApproval=False,
            title=title,
            requireManualApproval=False,
            kind="chat",
        )
        if is_default:
            h["isDefault"] = True
        append(db, h, "Owner", OWNER, "huddle.created", data=dict(kind="chat", title=title, agents=agents))
        return h

    def create_chat(self, project, title, agents, request):
        bounded(title, 120)
        agents = chat_agents(agents)
        return self.change(
            "owner.create_chat",
            request,
            dict(projectId=project, title=title, agents=agents),
            lambda db: self.insert_chat(db, project, title.strip(), agents, False),
        )

    def default_thread(self, project):
        """The project's "General" thread."""
        with self.store.transaction("planning") as db:
            row = db.execute(
                """SELECT payload_json FROM visible_huddles WHERE project_id=? AND json_extract(payload_json,'$.isDefault')=1
                AND json_extract(payload_json,'$.state')='Open' ORDER BY json_extract(payload_json,'$.createdAtUtc') LIMIT 1""",
                (project,),
            ).fetchone()
            return json.loads(row[0]) if row else None

    def ensure_default_thread(self, project, agents):
        h = self.default_thread(project)
        if not h:
            with self.store.transaction("planning") as db:
                h = self.insert_chat(db, project, "General", chat_agents(agents), True)
            self.signal.pulse()
        return h

    def set_chat_participants(self, project, hid, agents, request):
        agents = chat_agents(agents)

        def apply(db):
            h = lookup(db, hid)
            if h["projectId"] != project:
                raise LookupError("Thread not found.")
            if not is_chat(h) or h["state"] != "Open":
                raise Conflict("Only an open chat thread can change its participants.")
            known = {p["agentId"]: p for p in h["participants"]}
            h["participants"] = [known.get(a) or newcomer(a) for a in agents]
            append(db, h, "Owner", OWNER, "chat.participants_changed", data=dict(agents=agents))
            return h

        return self.change(
            "owner.chat_participants", request, dict(projectId=project, huddleId=hid, agents=agents), apply
        )

    def plans_of(self, project, thread):
        """The plans of a chat thread, oldest first."""
        with self.store.transaction("planning") as db:
            ids = plan_ids(db, project, thread)
        return [self.conversation(i, project) for i in ids]

    def hold(self, project, hid, request):
        """The plan waits for the owner, even when the project approves plans automatically."""

        def apply(db):
            h = lookup(db, hid)
            if h["projectId"] != project:
                raise LookupError("Huddle unavailable.")
            if not h.get("requireManualApproval") and h["state"] in NEGOTIATING:
                h.update(requireManualApproval=True, updatedAtUtc=now())
                db.execute("UPDATE planning_huddles SET payload_json=? WHERE huddle_id=?", (compact(h), hid))
            return h

        return self.change("plan.hold", request, dict(projectId=project, huddleId=hid), apply)

    def studio(self, projects):
        """One snapshot of all threads and plans, without loading every transcript into the dashboard."""
        threads, plans = [], []
        for h in self.list():
            if h["projectId"] not in projects:
                continue
            questions = {}
            if h["workAuthorized"]:
                with self.store.transaction("planning") as db:
                    rows = db.execute(
                        """SELECT payload_json FROM planning_huddle_events WHERE huddle_id=? AND json_extract(payload_json,'$.kind')
                        IN ('work.checkpoint_requested','work.checkpoint_resolved') ORDER BY sequence""",
                        (h["huddleId"],),
                    ).fetchall()
                for e in (json.loads(r[0]) for r in rows):
                    if e["revision"] == h["revision"] and e["kind"] == "work.checkpoint_requested":
                        questions[e["eventId"]] = e
                    elif e["revision"] == h["revision"]:
                        questions.pop(json.loads(e["dataJson"])["checkpointEventId"], None)
            name = (h.get("title") or "").strip() or h["goal"].split("\n")[0]
            parent, negotiating = h.get("parentId"), h["state"] in NEGOTIATING
            item = dict(
                projectId=h["projectId"],
                huddleId=h["huddleId"],
                name=name if len(name) <= 120 else name[:120] + "…",
                revision=h["revision"],
                updatedAtUtc=h["updatedAtUtc"],
                state=h["state"],
                needsApproval=h["allAccepted"] and negotiating,
                questions=list(questions.values()),
                kind=h.get("kind"),
                isDefault=h.get("isDefault", False),
                lastEventSequence=h.get("lastEventSequence", 0),
                agentIds=[p["agentId"] for p in h["participants"]],
                parentId=parent,
                plan=dict(huddleId=h["huddleId"], state=h["state"], allAccepted=h["allAccepted"]) if parent else None,
                created=h["createdAtUtc"],
            )
            (plans if parent else threads).append(item)
        plans.sort(key=lambda p: p["created"])
        for t in threads:
            own = [p for p in plans if p["parentId"] == t["huddleId"]]
            if own:
                # A thread shows what its plans need from the owner.
                t.update(
                    plan=own[-1]["plan"],
                    needsApproval=t["needsApproval"] or any(p["needsApproval"] for p in own),
                    questions=t["questions"] + [q for p in own for q in p["questions"]],
                    lastEventSequence=max(t["lastEventSequence"], *(p["lastEventSequence"] for p in own)),
                    updatedAtUtc=max(t["updatedAtUtc"], *(p["updatedAtUtc"] for p in own)),
                )
        for item in threads + plans:
            del item["created"]
        return dict(
            threads=sorted(threads, key=lambda t: t["updatedAtUtc"], reverse=True),
            plans=sorted(plans, key=lambda t: t["updatedAtUtc"], reverse=True),
        )

    def list(self, project=None, agent=None):
        with self.store.transaction("planning") as db:
            items = [lookup(db, i) for i in visible_ids(db, project)]
            return sorted(
                (
                    h
                    for h in items
                    if not agent
                    or h["state"] != "Stopped"
                    and any(p["agentId"] == agent for p in h["participants"])
                ),
                key=lambda h: (h["createdAtUtc"], h["huddleId"]),
            )

    def conversation(self, hid, project=None, agent=None):
        with self.store.transaction("planning") as db:
            h = lookup(db, hid)
            if project and h["projectId"] != project:
                raise LookupError("Huddle unavailable in this project.")
            if agent and not any(p["agentId"] == agent for p in h["participants"]):
                raise PermissionError("This agent is not a participant.")
            events = [
                dict(json.loads(data), sequence=seq)
                for seq, data in db.execute(
                    "SELECT sequence,payload_json FROM planning_huddle_events WHERE huddle_id=? ORDER BY sequence",
                    (hid,),
                )
            ]
            return dict(huddle=h, events=events)

    def blackboard_list(self, hid, project=None, agent=None):
        with self.store.transaction("planning") as db:
            ensure_blackboard(db)
            h = lookup(db, hid)
            if project and h["projectId"] != project:
                raise LookupError("Huddle unavailable in this project.")
            if agent and not any(p["agentId"] == agent for p in h["participants"]):
                raise PermissionError("This agent is not a participant.")
            rows = db.execute(
                """SELECT entry_key,version,author_id,title,content_type,length(cast(content AS BLOB)),updated_at_utc
                FROM planning_blackboard WHERE huddle_id=? ORDER BY entry_key""",
                (hid,),
            ).fetchall()
            return [
                dict(
                    key=k,
                    version=v,
                    authorId=a,
                    title=t,
                    contentType=ct,
                    byteLength=bl,
                    updatedAtUtc=u,
                )
                for k, v, a, t, ct, bl, u in rows
            ]

    def blackboard_get(self, hid, entry_key, project=None, agent=None):
        entry_key = validate_blackboard_key(entry_key)
        with self.store.transaction("planning") as db:
            ensure_blackboard(db)
            h = lookup(db, hid)
            if project and h["projectId"] != project:
                raise LookupError("Huddle unavailable in this project.")
            if agent and not any(p["agentId"] == agent for p in h["participants"]):
                raise PermissionError("This agent is not a participant.")
            row = db.execute(
                """SELECT entry_key,version,author_id,title,content_type,content,updated_at_utc
                FROM planning_blackboard WHERE huddle_id=? AND entry_key=?""",
                (hid, entry_key),
            ).fetchone()
            if not row:
                raise LookupError("Blackboard entry unavailable.")
            k, v, a, t, ct, c, u = row
            return dict(
                key=k,
                version=v,
                authorId=a,
                title=t,
                contentType=ct,
                content=c,
                byteLength=len(c.encode("utf-8")),
                updatedAtUtc=u,
            )

    def blackboard_put(
        self,
        hid,
        entry_key,
        title,
        content,
        request,
        content_type="text/markdown",
        actor_kind="Agent",
        actor_id=None,
        project=None,
    ):
        bounded(request, 256)
        entry_key = validate_blackboard_key(entry_key)
        title = bounded(title, 256).strip()
        content_type = bounded(content_type or "text/markdown", 128).strip()
        content = bounded(content, 32000)
        actor_id = (actor_id.strip().lower() if actor_kind == "Agent" and actor_id else actor_id) or OWNER
        if actor_kind == "Agent":
            op_name = "agent.blackboard_put"
            terms = dict(
                agentId=actor_id,
                huddleId=hid,
                key=entry_key,
                title=title,
                contentType=content_type,
                content=content,
            )
        else:
            op_name = "owner.blackboard_put"
            terms = dict(
                huddleId=hid,
                actorId=actor_id,
                key=entry_key,
                title=title,
                contentType=content_type,
                content=content,
            )
        digest = fingerprint(dict(operation=op_name, terms=terms))
        applied = False
        with self.store.transaction("planning") as db:
            ensure_blackboard(db)
            prior = db.execute(
                "SELECT fingerprint,huddle_id FROM planning_huddle_requests WHERE request_id=?", (request,)
            ).fetchone()
            if prior:
                if prior[0] != digest:
                    raise Conflict("Request ID already used with different planning terms.")
                h = lookup(db, prior[1])
                row = db.execute(
                    """SELECT entry_key,version,author_id,title,content_type,content,updated_at_utc
                    FROM planning_blackboard WHERE huddle_id=? AND entry_key=?""",
                    (h["huddleId"], entry_key),
                ).fetchone()
                if not row:
                    raise LookupError("Blackboard entry unavailable.")
                k, v, a, t, ct, c, u = row
                return h, dict(
                    key=k,
                    version=v,
                    authorId=a,
                    title=t,
                    contentType=ct,
                    byteLength=len(c.encode("utf-8")),
                    updatedAtUtc=u,
                )
            h = lookup(db, hid)
            if project and h["projectId"] != project:
                raise LookupError("Huddle unavailable in this project.")
            if actor_kind == "Agent" and not any(p["agentId"] == actor_id for p in h["participants"]):
                raise PermissionError("This agent is not a participant.")
            if h["state"] in ("Stopped", "Expired"):
                raise Conflict("Huddle is closed.")
            existing = db.execute(
                "SELECT version FROM planning_blackboard WHERE huddle_id=? AND entry_key=?",
                (hid, entry_key),
            ).fetchone()
            version = (existing[0] + 1) if existing else 1
            ts = now()
            byte_length = len(content.encode("utf-8"))
            db.execute(
                """INSERT INTO planning_blackboard(huddle_id,entry_key,version,author_id,title,content_type,content,updated_at_utc)
                VALUES(?,?,?,?,?,?,?,?)
                ON CONFLICT(huddle_id,entry_key) DO UPDATE SET
                    version=excluded.version,
                    author_id=excluded.author_id,
                    title=excluded.title,
                    content_type=excluded.content_type,
                    content=excluded.content,
                    updated_at_utc=excluded.updated_at_utc""",
                (hid, entry_key, version, actor_id, title, content_type, content, ts),
            )
            summary = dict(
                key=entry_key,
                version=version,
                authorId=actor_id,
                title=title,
                contentType=content_type,
                byteLength=byte_length,
                updatedAtUtc=ts,
            )
            append(
                db,
                h,
                actor_kind,
                actor_id,
                "blackboard.published",
                title,
                dict(
                    key=entry_key,
                    version=version,
                    title=title,
                    contentType=content_type,
                    byteLength=byte_length,
                ),
            )
            db.execute("INSERT INTO planning_huddle_requests VALUES(?,?,?)", (request, digest, hid))
            applied = True
        if applied:
            self.signal.pulse()
        return h, summary

    def act(self, operation, request, terms):
        def apply(db):
            h = lookup(db, terms["huddleId"])
            if "projectId" in terms and h["projectId"] != terms["projectId"]:
                raise LookupError("Huddle unavailable in this project.")
            identity = terms.get("agentId")
            p = next((p for p in h["participants"] if p["agentId"] == identity), None)
            if identity and not p:
                raise PermissionError("This agent is not a participant.")
            expected = next(
                (
                    terms[k]
                    for k in ("expectedRevision", "planningRevision", "approvedRevision")
                    if terms.get(k) is not None
                ),
                None,
            )
            if expected is not None and (type(expected) != int or h["revision"] != expected):
                raise Conflict("Read the latest revision.")
            planning = h["state"] in ("Planning", "ChangesRequested")
            live_open = h["state"] not in ("Stopped", "Expired")
            if (
                operation == "owner.stop"
                and h["state"] == "Stopped"
                or operation == "owner.approve"
                and h["workAuthorized"]
            ):
                return h
            if operation in (
                "owner.message",
                "owner.elect_leader",
                "owner.workspace_mode",
                "owner.resolve_checkpoint",
            ):
                if not live_open:
                    raise Conflict("Huddle is closed.")
            elif not planning and not (
                operation == "owner.stop"
                or operation == "agent.discuss"
                and live_open
                and is_chat(h)
                or h["workAuthorized"]
                and operation
                in (
                    "owner.request_changes",
                    "agent.discuss",
                    "agent.discuss_approved",
                    "agent.review",
                    "agent.checkpoint",
                    "agent.step",
                )
                or operation == "agent.handoff"
                and live_open
            ):
                raise Conflict("This revision is closed for planning.")
            data = message = None
            if (
                operation
                in (
                    "agent.propose_role",
                    "agent.draft_plan",
                    "agent.suggest_role",
                    "agent.review",
                    "agent.checkpoint",
                    "agent.step",
                )
                or operation == "agent.handoff"
                and terms["status"] == "answered"
                or operation.startswith("agent.discuss")
            ):
                if not p["remainingContributions"] and not is_chat(h):
                    raise Conflict("Participant contribution limit reached.")
                p["lastActiveUtc"] = now()
            if operation == "agent.propose_role":
                revise(h)
                p.update(
                    role=bounded(terms["role"], 256),
                    contribution=bounded(terms["contribution"], 8000),
                    acceptedRevision=h["revision"],
                    proposalCount=p["proposalCount"] + 1,
                )
                kind, data = "plan.role_proposed", snapshot(h)
            elif operation == "agent.draft_plan":
                if h.get("leaderAgentId") != identity:
                    raise Conflict("Only the leader drafts the plan for everyone.")
                planned, people = terms["roles"], {a["agentId"]: a for a in h["participants"]}
                if (
                    not isinstance(planned, list)
                    or len({r["agentId"] for r in planned}) != len(planned)
                    or any(r["agentId"] not in people for r in planned)
                ):
                    raise ValueError("Give one role per participant.")
                missing = {a for a, own in people.items() if a == identity or not own.get("role")}
                if missing - {r["agentId"] for r in planned}:
                    raise ValueError("Include your own role and one for each participant without a role.")
                revise(h)
                for r in planned:
                    if r["agentId"] == identity or not people[r["agentId"]].get("role"):
                        people[r["agentId"]].update(
                            role=bounded(r["role"], 256), contribution=bounded(r["contribution"], 8000)
                        )
                p.update(acceptedRevision=h["revision"], proposalCount=p["proposalCount"] + 1)
                kind, message, data = "plan.role_proposed", "Drafted the plan for everyone.", snapshot(h)
            elif operation == "agent.suggest_role":
                peer = terms["peerAgentId"]
                if peer == identity or not any(a["agentId"] == peer for a in h["participants"]):
                    raise ValueError("Choose another participant.")
                p["discussionCount"] += 1
                kind, data = (
                    "plan.role_suggested",
                    dict(
                        peerAgentId=peer,
                        role=bounded(terms["role"], 256),
                        contribution=bounded(terms["contribution"], 8000),
                    ),
                )
            elif operation == "agent.accept":
                if not h["allRolesProposed"]:
                    raise Conflict("Each participant must propose a role.")
                if p.get("acceptedRevision") == h["revision"]:
                    return h
                p.update(acceptedRevision=h["revision"], lastActiveUtc=now())
                kind = "plan.accepted"
            elif operation.startswith("agent.discuss"):
                if operation == "agent.discuss_approved" and not h["workAuthorized"]:
                    raise Conflict("This revision requires approval.")
                p["discussionCount"] += 1
                kind = "work.progress" if h["workAuthorized"] else "planning.discussion"
                message = bounded(terms["message"], 8000)
                mentions = parse_mentions(h, message, terms.get("mentions"))
                if mentions:
                    data = dict(mentions=mentions)
            elif operation == "agent.review":
                if not h["workAuthorized"]:
                    raise Conflict("This revision requires approval.")
                target = bounded(terms["targetAgentId"], 256).strip().lower()
                if target == identity or not any(a["agentId"] == target for a in h["participants"]):
                    raise ValueError("Choose another participant.")
                verdict = terms["verdict"]
                if verdict not in ("approved", "changes_requested", "comment"):
                    raise ValueError("Invalid review verdict.")
                p["discussionCount"] += 1
                kind = "work.review"
                message = bounded(terms["summary"], 8000)
                mentions = parse_mentions(h, message, [target])
                data = dict(targetAgentId=target, verdict=verdict, mentions=mentions)
                if terms.get("artifactRef") is not None and str(terms["artifactRef"]).strip():
                    data["artifactRef"] = bounded(terms["artifactRef"], 512).strip()
            elif operation == "agent.step":
                if not h["workAuthorized"]:
                    raise Conflict("This revision is not approved.")
                if terms["status"] not in ("running", "blocked", "done"):
                    raise ValueError("Choose running, blocked or done.")
                p["discussionCount"] += 1
                kind, message, data = "work.progress", bounded(terms["summary"], 2000), dict(stepStatus=terms["status"])
            elif operation == "agent.handoff":
                target, message = handoff(db, h, identity, terms), terms.get("answer")
                if terms["status"] == "answered":
                    p["discussionCount"] += 1
                # Receipts never trigger another turn.
                kind = "handoff.receipt"
                data = dict(replyToEventId=target["eventId"], receipt=terms["status"], recipient=target["actorId"])
            elif operation == "agent.checkpoint":
                if not h["workAuthorized"]:
                    raise Conflict("This revision requires approval.")
                p["discussionCount"] += 1
                kind = "work.checkpoint_requested"
                message = bounded(terms["question"], 8000)
                proposed = bounded(terms["proposedAction"], 4000)
                data = dict(proposedAction=proposed, status="pending", mentions=["owner"])
            elif operation == "owner.message":
                kind = "owner.message"
                message = bounded(terms["message"], 8000)
                mentions = parse_mentions(h, message, terms.get("mentions"))
                if is_chat(h) and not mentions:
                    mentions = parse_mentions(h, None, ["all"])
                data = dict(mentions=mentions)
                reply_to = terms.get("replyToEventId")
                if reply_to is not None and str(reply_to).strip():
                    data["replyToEventId"] = bounded(reply_to, 128).strip()
            elif operation == "owner.elect_leader":
                new_leader = bounded(terms["leaderAgentId"], 256).strip().lower()
                if not any(a["agentId"] == new_leader for a in h["participants"]):
                    raise ValueError("Leader must be a huddle participant.")
                if new_leader.startswith("api-") and any(
                    not a["agentId"].startswith("api-") for a in h["participants"]
                ):
                    raise ValueError("Choose a native participant as leader when native agents are present.")
                h["leaderAgentId"] = new_leader
                kind = "huddle.leader_elected"
                data = dict(leaderAgentId=new_leader, source="owner-override")
            elif operation == "owner.workspace_mode":
                mode = terms["workspaceMode"]
                if mode not in WORKSPACE_MODES:
                    raise ValueError("Invalid workspace mode.")
                h["workspaceMode"] = mode
                if "pathLeases" in terms:
                    leases = normalize_leases(
                        terms["pathLeases"], [a["agentId"] for a in h["participants"]]
                    )
                    h["pathLeases"] = leases
                kind = "huddle.workspace_mode_updated"
                data = dict(workspaceMode=mode)
                if h.get("pathLeases") is not None:
                    data["pathLeases"] = h["pathLeases"]
            elif operation == "owner.resolve_checkpoint":
                decision = terms["decision"]
                if decision not in ("approve", "reject", "guide"):
                    raise ValueError("Invalid checkpoint decision.")
                checkpoint_id = bounded(terms["checkpointEventId"], 128).strip()
                rows = db.execute(
                    "SELECT payload_json FROM planning_huddle_events WHERE huddle_id=? ORDER BY sequence",
                    (h["huddleId"],),
                ).fetchall()
                target_event = None
                already_resolved = False
                for (raw_ev,) in rows:
                    ev = json.loads(raw_ev)
                    if ev.get("eventId") == checkpoint_id and ev.get("kind") == "work.checkpoint_requested":
                        target_event = ev
                    elif ev.get("kind") == "work.checkpoint_resolved":
                        try:
                            ev_meta = json.loads(ev.get("dataJson") or "{}")
                        except ValueError:
                            ev_meta = {}
                        if ev_meta.get("checkpointEventId") == checkpoint_id:
                            already_resolved = True
                if not target_event:
                    raise LookupError("Checkpoint unavailable.")
                if already_resolved:
                    raise Conflict("Checkpoint already resolved.")
                asking_agent = target_event["actorId"]
                raw_note = terms.get("note")
                if raw_note is not None and str(raw_note).strip():
                    message = bounded(raw_note, 8000)
                else:
                    message = {
                        "approve": "Approved next step",
                        "reject": "Rejected next step",
                        "guide": "Guidance provided",
                    }[decision]
                kind = "work.checkpoint_resolved"
                data = dict(
                    checkpointEventId=checkpoint_id,
                    decision=decision,
                    targetAgentId=asking_agent,
                    mentions=[asking_agent],
                )
            elif operation == "owner.approve":
                if not h["allAccepted"]:
                    raise Conflict("Every participant must accept this revision.")
                h.update(state="Approved", requiresFreshApproval=False)
                kind, data = "work.approved", snapshot(h)
            elif operation == "owner.request_changes":
                revise(h)
                message = bounded(terms["feedback"], 8000)
                h.update(state="ChangesRequested", ownerFeedback=message, planningExpiresAtUtc=now(24))
                kind, data = "plan.changes_requested", snapshot(h)
            elif operation == "owner.stop":
                h["state"] = "Stopped"
                message = terms.get("reason")
                if message is not None:
                    bounded(message, 8000)
                kind = "huddle.stopped"
            else:
                raise ValueError("Unknown planning operation.")
            append(db, h, "Agent" if identity else "Owner", identity or OWNER, kind, message, data)
            return h

        return self.change(operation, request, terms, apply)


def work_thread(conversation, revision):
    h = conversation["huddle"]
    approval = next(
        (e for e in conversation["events"] if e["revision"] == revision and e["kind"] == "work.approved"),
        None,
    )
    if not approval:
        raise LookupError("No approval for this revision.")
    approval_seq = approval.get("sequence", 0)
    events = [
        e
        for e in conversation["events"]
        if e["revision"] == revision
        and e.get("sequence", 0) >= approval_seq
        and e["kind"] in WORK_THREAD_KINDS
    ]
    terms = json.loads(approval["dataJson"])
    active = h["workAuthorized"] and h["revision"] == revision
    return dict(
        threadId=f"{h['huddleId']}:work:{revision}",
        huddleId=h["huddleId"],
        projectId=h["projectId"],
        revision=revision,
        currentRevision=h["revision"],
        approvedAtUtc=approval["createdAtUtc"],
        goal=terms["goal"],
        ownerFeedback=terms.get("ownerFeedback"),
        participants=terms["roles"],
        events=events,
        state=h["state"],
        workAuthorized=active,
        status="active" if active else "stopped" if h["state"] == "Stopped" else "superseded",
        approvalSource=terms.get("approvalSource"),
    )
