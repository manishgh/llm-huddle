"""Puts the chosen LLMs into a project in one step, creates projects, and turns requests in threads into plans.

Every part is safe to repeat, so a failed agent can be set up again without touching the others."""

import asyncio
import hashlib
import json
from pathlib import Path
import re
from uuid import UUID

from . import worktrees
from .access import defaults, get_policy, materialize
from .chat_turns import ANTIGRAVITY_MISSING
from .linking import choose, existing_sessions
from .native import can_start, command_of, folder, host_of, public
from .planning import is_chat
from .remote import HOSTS as REMOTE_HOSTS, folder_there
from .storage import Conflict, compact, now

KNOWN = dict(
    codex=("Codex", "CodexGpt"), claude=("Claude", "Claude"), gemini=("Gemini", "Gemini"), antigravity=("Antigravity", "Gemini")
)
NOT_INSTALLED = "Its command-line tool is not installed on this computer."


def step(request, name):
    return str(UUID(bytes_le=hashlib.sha256(f"team:{request}:{name}".encode()).digest()[:16]))


def request_id(body):
    try:
        return str(UUID(body.get("requestId")))
    except (ValueError, TypeError, AttributeError):
        raise ValueError("Use a UUID request ID.") from None


def chosen_agents(body):
    agents = body.get("agents")
    if not isinstance(agents, list) or not 1 <= len(agents) <= 8:
        raise ValueError("Choose between one and eight agents.")
    return agents


def needs_git(work):
    """The folder in which Codex could not edit: it starts with edit permission only inside a Git repository."""
    return next(
        (
            d["WorkspacePath"]
            for d in work
            if d["Host"] == "codex" and Path(d["WorkspacePath"]).is_dir() and not worktrees.repository_root(d["WorkspacePath"])
        ),
        None,
    )


class Team:
    step = staticmethod(step)

    def __init__(self, store, plans, deliveries, connections, native):
        self.store, self.plans, self.deliveries = store, plans, deliveries
        self.connections, self.native, self.context = connections, native, deliveries.context
        self.remote = deliveries.remote
        deliveries.chats.team = self

    def destinations(self, project, agents=None):
        with self.store.transaction("native-destinations") as db:
            return defaults(db, project, now(), agents)

    def working_folder(self, project):
        return self.native.working_folder(project)["workspacePath"]

    def set_working_folder(self, project, path):
        return self.native.working_folder(project, dict(workspacePath=str(path)))["workspacePath"]

    def workspace_mode(self, project, value=None):
        with self.store.transaction("native-destinations") as db:
            if value:
                db.execute("INSERT OR REPLACE INTO project_workspace_modes VALUES(?,?)", (project, value))
            row = db.execute("SELECT mode FROM project_workspace_modes WHERE project=?", (project,)).fetchone()
        return row[0] if row else "auto"

    def set_destination(self, project, agent, host, path, request, edits, mode="new", native=None, fork=None):
        self.deliveries.access.update_destination(
            project, agent,
            dict(
                requestId=request, host=host, mode=mode, nativeId=native, workspacePath=str(path), allowWorkspaceEdits=edits,
                acknowledgeProjectScope=True, forkFrom=fork,
            ),
        )

    def local(self, agent):
        return Path(agent["workspaceRoot"]).resolve() == self.store.workspace

    def register(self, host, agent=None):
        if host not in KNOWN:
            raise ValueError("Huddle cannot start this tool. Connect it through MCP and let it register itself.")
        (name, family), id, agents = KNOWN[host], agent or host, self.store.agents()
        existing = next((a for a in agents if a["agentId"] == id), None)
        if not existing and not agent:
            away = self.store.remote_agents()
            same = [
                a
                for a in agents
                if host_of(a["agentId"], a["family"]) == host and self.local(a) and a["agentId"] not in away
            ]
            existing = same[0] if len(same) == 1 else None
        if existing:
            if existing["family"] != family or not self.local(existing):
                raise Conflict("Another agent already uses this name.")
            return existing
        number = re.fullmatch(re.escape(host) + r"-(\d{1,2})", id)
        if id != host and not (number and int(number[1]) > 1):
            raise ValueError("This agent is not registered.")
        return self.store.register(id, family, "default", "SubscriptionCli", name + (f" {int(number[1])}" if number else ""))

    def register_there(self, project, choice):
        """Adds an agent that runs on another computer. It gets its own name, because an agent never changes its computer.
        The connection, the folder and the tool are checked first."""
        host, place = choice["host"], folder_there(choice.get("folder"))
        if host not in REMOTE_HOSTS:
            raise ValueError("This tool cannot run on another computer.")
        computer = next((c for c in self.remote.computers() if c["Name"] == choice["computer"]), None)
        if not computer:
            raise ValueError("Add this computer first.")
        (label, family), name = KNOWN[host], computer["Name"]
        check = self.remote.check(computer, place)
        if not check["connected"]:
            raise Conflict(check["detail"])
        if host not in check["found"]:
            raise Conflict(f'{label} is not installed on "{name}".')
        self.remote.learn(computer, check)
        agents, there = self.store.agents(), self.remote.agents_on(name)
        same = {}
        for a in agents:
            if a["agentId"] in there and a["family"] == family:
                same.setdefault(self.remote.place(project, a["agentId"]).folder, a)
        agent = same.get(place) or same.get(None)
        id, shown, n = f"{host}-{name}", label, 2
        if agent:
            id, shown = agent["agentId"], agent["displayName"]
        else:
            taken = {a["agentId"] for a in agents} | self.store.remote_agents()
            while id in taken:
                id, shown, n = f"{host}-{name}-{n}", f"{label} {n}", n + 1
            shown = f"{shown} ({name})"
        # The place comes first: an agent that is known without its place would start on this computer.
        self.remote.put(project, id, name, place)
        return agent or self.store.register(id, family, "default", "SubscriptionCli", shown)

    def register_installed(self, project, agents):
        """Lets the owner add an installed tool as an agent. The tool does not have to register itself first."""
        if not isinstance(agents, list) or any(not isinstance(a, str) for a in agents):
            raise ValueError("Choose between one and eight installed agents.")
        for agent in agents:
            place = self.remote.place(project, agent)
            if place and place.problem:
                raise ValueError(place.problem)
        known = {a["agentId"] for a in self.store.agents()}
        for agent in dict.fromkeys(agents):
            if agent not in known:
                self.register(agent, agent)
        return agents

    def join(self, project, host, taken):
        """Adds one more agent of this tool under a free name, such as "codex" and then "codex-2"."""
        id, n = self.register(host)["agentId"], 2
        while id in taken:
            id, n = f"{host}-{n}", n + 1
        self.register(host, id)
        self.connect(project, id, host)
        return id

    def connect(self, project, agent, host):
        # Without its command, Antigravity can still take part through a helper of the app.
        planning = "agy" if host == "antigravity" and can_start("agy") else host
        self.connections.set(project, agent, True, True, planning)

    def ensure_members(self, project, agents, request):
        general = self.plans.ensure_default_thread(project, agents)
        everyone = [p["agentId"] for p in general["participants"]]
        everyone = (everyone + [a for a in agents if a not in everyone])[:8]
        if len(everyone) > len(general["participants"]):
            general = self.plans.set_chat_participants(project, general["huddleId"], everyone, request)
        return general

    def set_up(self, project, body):
        request, agents = request_id(body), chosen_agents(body)
        shared = self.working_folder(project) or self.set_working_folder(project, self.store.workspace)
        warning = None
        if body.get("useWorktrees") and not worktrees.repository_root(shared):
            warning = (
                "This folder is not a Git repository, so all agents share it. Run git init and make a first commit to use"
                " worktrees."
            )
        self.workspace_mode(project, "worktree" if body.get("useWorktrees") and not warning else "auto")
        failures, members = {}, []
        for choice in agents:
            host, computer = choice["host"], choice.get("computer")
            id = name = (choice.get("agentId") or host) + (f"-{computer}" if computer else "")

            def fail(status, detail):
                failures[id] = dict(agentId=id, displayName=name, host=host, status=status, detail=detail, place=None)

            try:
                agent = self.register_there(project, choice) if computer else self.register(host, choice.get("agentId"))
                id, name = agent["agentId"], agent["displayName"]
                if id in members:
                    continue
                own = shared if computer else choice.get("folder") or shared
                if not computer and choice.get("folder"):
                    self.context.set_folder(project, id, folder(own))
                place = self.remote.place(project, id)
                if place and place.problem:
                    raise Conflict(place.problem)
                tool = command_of(host)
                ready = bool(place) or can_start(tool)
                if not ready:
                    fail("waiting-for-host", ANTIGRAVITY_MISSING if host == "antigravity" else NOT_INSTALLED)
                    if host != "antigravity":
                        continue
                self.connect(project, id, host)
                if ready and not self.destinations(project, [id]):
                    self.set_destination(project, id, tool, own, step(request, id), body.get("allowWorkspaceEdits") is True)
                members.append(id)
            except ValueError as problem:
                fail("failed", str(problem))
        if members:
            self.ensure_members(project, members, step(request, "general"))
        state = self.read(project)
        kept = [a for a in state["agents"] if a["agentId"] not in failures]
        return dict(state, warning=warning, agents=kept + list(failures.values()))

    def read(self, project):
        general = self.plans.default_thread(project)
        names = {a["agentId"]: a["displayName"] for a in self.store.agents()}
        items = self.deliveries.list(project, general["huddleId"]) if general else []
        return dict(
            workspacePath=self.working_folder(project),
            workspaceMode=self.workspace_mode(project),
            defaultThreadId=general["huddleId"] if general else None,
            agents=[
                dict(
                    agentId=d["agentId"], displayName=names.get(d["agentId"], d["agentId"]),
                    host="antigravity" if d["host"] == "agy" else d["host"], status=d["status"], detail=d["detail"],
                    place=d.get("place"),
                )
                for d in items
            ],
            warning=None,
        )

    # Plans in chat threads

    def can_work(self, project, agent):
        """Whether this agent's tool can be started here."""
        registered = next((a for a in self.store.agents() if a["agentId"] == agent), None)
        if not registered or agent.startswith("api-"):
            return False
        if place := self.remote.place(project, agent):
            return not place.problem
        saved = self.destinations(project, [agent])
        host = saved[0]["Host"] if saved else command_of(host_of(agent, registered["family"]))
        return bool(host and host != "antigravity" and can_start(host))

    def prepare(self, project, agents, request):
        """Gives each agent a way to be asked for its part, and a place to work. What the owner chose before is kept."""
        known = {a["agentId"]: a["family"] for a in self.store.agents()}
        edits, folders = any(d["AllowWorkspaceEdits"] for d in self.destinations(project)), self.context.folders(project)
        for agent in agents:
            host = host_of(agent, known.get(agent))
            if not host:
                raise Conflict(f"Add {agent} to the workspace again.")
            there = self.remote.place(project, agent)
            if there and there.problem:
                raise Conflict(there.problem)
            self.connect(project, agent, host)
            if not self.destinations(project, [agent]):
                place = folders.get(agent) or self.working_folder(project) or self.set_working_folder(project, self.store.workspace)
                self.set_destination(project, agent, command_of(host), place, step(request, "work:" + agent), edits)

    def scopes(self, project, agents):
        keys = ("AgentId", "Host", "WorkspacePath", "Mode", "NativeId", "AllowWorkspaceEdits")
        return [{k: d.get(k) for k in keys} for d in self.destinations(project, agents)]

    def policy(self, project):
        with self.store.transaction("planning") as db:
            return get_policy(db, project)

    def start_plan(self, project, thread, body, suggested_by=None):
        chat = self.plans.conversation(thread, project)["huddle"]
        if not is_chat(chat):
            raise LookupError("Thread not found.")
        request, people = request_id(body), [p["agentId"] for p in chat["participants"]]
        members = body.get("agentIds") or [a for a in people if self.can_work(project, a)]
        if not isinstance(members, list) or any(a not in people for a in members):
            raise ValueError("Choose agents of this thread.")
        if not members:
            raise Conflict("No agent of this thread can work now. Its command-line tool is not installed.")
        self.prepare(project, members, request)
        self.deliveries.access.extend_policy(project, self.scopes(project, members))
        manager = self.context.manager(project)
        return self.plans.create(
            project, body["goal"], members, request, manual=body.get("needsApproval") is True, initiator=suggested_by,
            leader=manager if manager in members else None, workspace_mode=self.workspace_mode(project), parent=thread,
        )

    def start_asked_plan(self, chat, agent, goal, needs_approval, request):
        """An agent answered that a request of the owner needs a plan. When several agents say so, the first one counts."""
        project, thread = chat["projectId"], chat["huddleId"]

        def already_asked():
            known = [p["huddle"] for p in self.plans.plans_of(project, thread) if p["huddle"]["createdAtUtc"] > request["createdAtUtc"]]
            # One agent that wants the owner's approval is enough, also when another agent's plan came first.
            if known and needs_approval:
                self.plans.hold(project, known[-1]["huddleId"], step(request["eventId"], "hold:" + agent))
            return bool(known)

        if already_asked():
            return
        members = [p["agentId"] for p in chat["participants"] if self.can_work(project, p["agentId"])]
        body = dict(goal=goal, requestId=step(request["eventId"], "asked-plan"), agentIds=members, needsApproval=needs_approval)
        try:
            self.start_plan(project, thread, body, agent if agent in members else None)
        except (ValueError, LookupError):
            already_asked()  # Another agent was faster, or a plan is still open. The owner can press "Make a plan".

    def approve_plan(self, project, plan, body):
        request, revision = request_id(body), body["expectedRevision"]
        allow, h = body.get("allowEdits") is True, self.plans.conversation(plan, project)["huddle"]
        if h["revision"] == revision and h["allAccepted"]:
            with self.store.transaction("native-destinations") as db:
                materialize(db, h)
                if h["state"] in ("Planning", "ChangesRequested"):
                    # The owner's choice on the plan card. It never changes a plan whose work already began.
                    for agent, raw in db.execute(
                        "SELECT agent,value FROM native_destinations WHERE project=? AND huddle=?", (project, plan)
                    ).fetchall():
                        d = json.loads(raw)
                        if d.get("DispatchedRevision") is None and d["AllowWorkspaceEdits"] != allow:
                            d.update(AllowWorkspaceEdits=allow, Status="pending", Detail="Waiting for owner approval of an accepted current revision.")
                            db.execute(
                                "UPDATE native_destinations SET value=? WHERE project=? AND huddle=? AND agent=?",
                                (compact(d), project, plan, agent),
                            )
        return self.plans.act("owner.approve", request, dict(projectId=project, huddleId=plan, expectedRevision=revision))

    def work_mode(self, project):
        work, policy = self.destinations(project), self.policy(project)
        policy = policy if policy and policy["Enabled"] else None
        return dict(
            approval="auto" if policy else "ask",
            allowEdits=any(d["AllowWorkspaceEdits"] for d in work),
            folder=self.working_folder(project),
            agentIds=[d["AgentId"] for d in work],
            since=policy["EffectiveFromUtc"] if policy else None,
            needsGit=needs_git([d for d in work if d["AgentId"] not in self.store.remote_agents()]),
        )

    def set_work_mode(self, project, body):
        """The switch at the top of a project. It applies to plans made from now on."""
        request, approval, edits = request_id(body), body.get("approval"), body.get("allowEdits") is True
        if approval not in ("ask", "auto"):
            raise ValueError("Choose ask or auto.")
        policy, access = self.policy(project), self.deliveries.access
        # Withdraw the permission first. It must work even when an agent's tool cannot be reached.
        if approval == "ask" and policy and policy["Enabled"]:
            access.set_policy(project, dict(expectedVersion=policy["Version"], enabled=False, requestId=request))
        general = self.plans.default_thread(project)
        members = [d["AgentId"] for d in self.destinations(project)]
        members += [
            p["agentId"]
            for p in (general["participants"] if general else [])
            if p["agentId"] not in members and self.can_work(project, p["agentId"])
        ]
        members = members[:8]
        if not members:
            if approval == "ask" and not edits:
                return self.work_mode(project)
            raise Conflict("Add an agent to the project first.")
        self.prepare(project, members, request)
        for d in self.destinations(project, members):
            if d["AllowWorkspaceEdits"] != edits:
                self.set_destination(
                    project, d["AgentId"], d["Host"], d["WorkspacePath"], step(request, "edits:" + d["AgentId"]), edits,
                    d["Mode"], d.get("NativeId"), d.get("ForkFrom"),
                )
        if approval == "auto":
            scopes, policy = self.scopes(project, members), self.policy(project)
            same = policy and policy["Enabled"] and policy.get("WholeProject") and policy["Participants"] == scopes
            if not same:
                access.set_policy(
                    project,
                    dict(
                        expectedVersion=policy["Version"] if policy else 0, enabled=True, participants=policy_scopes(scopes),
                        requestId=request, acknowledgeAutomaticApproval=True, wholeProject=True,
                    ),
                )
        return self.work_mode(project)

    def describe_plans(self, h):
        """The newest plans of a chat thread with everything their cards show."""
        if not is_chat(h):
            return []
        project, result = h["projectId"], []
        connected = {c["agentId"] for c in self.connections.list(project) if c["enabled"]}
        for plan in self.plans.plans_of(project, h["huddleId"])[-20:]:
            p = plan["huddle"]
            people = [a["agentId"] for a in p["participants"]]
            work = self.deliveries.list(project, p["huddleId"])
            with self.store.transaction("native-destinations") as db:
                inherited = defaults(db, project, p["createdAtUtc"], people)
            work += [public(d) for d in inherited if all(w["agentId"] != d["AgentId"] for w in work)]
            raw = [dict(Host=w["host"], WorkspacePath=w["workspacePath"]) for w in work if not w.get("place")]
            result.append(
                dict(
                    huddle=p,
                    events=[
                        e
                        for e in plan["events"]
                        if e["kind"] != "huddle.created" and e.get("message") or e["kind"] == "work.approved"
                    ][-40:],
                    work=[
                        dict(
                            agentId=w["agentId"], status=w["status"], detail=w["detail"], workspacePath=w["workspacePath"],
                            allowWorkspaceEdits=w["allowWorkspaceEdits"], place=w.get("place"),
                            started=w.get("dispatchedRevision") == p["revision"],
                            everStarted=w.get("dispatchedRevision") is not None,
                        )
                        for w in work
                    ],
                    needsGit=None if p["workAuthorized"] else needs_git(raw),
                    notConnected=[a for a in people if a not in connected],
                )
            )
        return result

    # A project from one request

    async def start_project(self, body):
        """Everything that "Create project" does. Every step has a fixed ID, so repeating the request repeats nothing."""
        request, name = request_id(body), body.get("name")
        if not isinstance(name, str) or not name.strip():
            raise ValueError("Enter a project name.")
        if body.get("approval", "auto") not in ("ask", "auto"):
            raise ValueError("Choose ask or auto.")
        agents, message = chosen_agents(body), body.get("message") or ""
        if len(message) > 8000:
            raise ValueError("Shorten the request to 8000 characters.")
        place, edits, hosts = body.get("workspacePath"), body.get("allowEdits", True) is True, [a["host"] for a in agents]
        separate = any(a.get("folder") and not a.get("computer") for a in agents)
        if separate and (any(a.get("computer") or not (a.get("folder") or "").strip() for a in agents) or len(set(hosts)) != len(hosts)):
            raise ValueError("Choose a different agent and a folder or Git address for each project.")
        threads = body.get("threads") or []
        if len(threads) > 20:
            raise ValueError("Pair at most 20 threads at a time.")
        known = await asyncio.to_thread(existing_sessions) if threads else []
        for pair in threads:
            if not (pair.get("title") or "").strip() or not pair.get("chats"):
                raise ValueError("Choose at least one chat for each thread.")
            for host, id in pair["chats"].items():
                if host not in hosts:
                    raise ValueError("Choose chats of the chosen agents.")
                chat, own = choose(known, host, id), next(a for a in agents if a["host"] == host).get("folder") or place or ""
                # A copy starts only in the folder of its original.
                if Path(chat["folder"]).resolve() != Path(own).resolve():
                    raise ValueError(f'"{chat["title"]}" belongs to another folder.')
        # The folders are checked before anything is created.
        if separate:
            addresses = [a for a in agents if worktrees.is_address(a["folder"].strip())]
            if addresses and (not place or not Path(place).is_absolute() or place.startswith("\\\\")):
                raise ValueError("Choose a folder on this computer for the Git copy.")
            places = []
            for a in agents:
                own = a["folder"].strip()
                own = await asyncio.to_thread(worktrees.clone, own, place) if a in addresses else own
                if not folder(own).is_dir():
                    raise ValueError("Choose an existing folder.")
                places.append(dict(a, folder=str(folder(own))))
            agents = places
        wanted = agents[0]["folder"] if separate else place
        if not wanted:
            raise ValueError("Choose a project folder.")
        path = folder(wanted)
        new = not path.is_dir()
        if new and body.get("createFolder") is not True:
            raise ValueError("Choose an existing folder.")
        path.mkdir(exist_ok=True)

        project = self.store.create_project(name.strip(), request, (body.get("description") or "").strip() or None)
        id = project["projectId"]
        self.set_working_folder(id, path)
        if new:
            await asyncio.to_thread(worktrees.init, path)
        can = {c["host"]: c for c in self.native.capabilities()}
        problems = []

        async def bind(agent):
            host = agent["host"]
            # Claude keeps chats by folder, so its earlier chats already have their project there.
            native = can[host]["canCreateNativeProject"] and not (threads and host == "claude")
            choice = dict(
                mode="native" if native else "folder", workspacePath=agent.get("folder") or str(path),
                requestId=step(request, "start:host:" + host),
            )
            try:
                bound = await self.native.bind(project, host, choice)
                if bound["status"] in ("requested", "failed", "uncertain") or native and bound["status"] == "folder-bound":
                    problems.append(f"{can[host]['label']}: {bound['detail']}")
            except ValueError as problem:  # The agents can work in the folder without a project of their own tool.
                problems.append(f"{can[host]['label']}: {problem}")

        here = {a["host"]: a for a in agents if a["host"] in can and not a.get("computer")}
        await asyncio.gather(*(bind(a) for a in here.values()))
        state = await asyncio.to_thread(
            self.set_up,
            id,
            dict(
                agents=agents, requestId=step(request, "start:team"), useWorktrees=body.get("useWorktrees") is True,
                allowWorkspaceEdits=edits,
            ),
        )
        problems += [f"{a['displayName']}: {a['detail']}" for a in state["agents"] if a["status"] in ("failed", "waiting-for-host")]
        problems += [state["warning"]] if state["warning"] else []
        thread = state["defaultThreadId"]
        if not thread:
            return dict(projectId=id, threadId=None, problems=problems)
        try:
            mode = dict(approval=body.get("approval", "auto"), allowEdits=edits, requestId=step(request, "start:mode"))
            self.set_work_mode(id, mode)
        except ValueError as problem:
            problems.append(f"Plans wait for your approval: {problem}")
        names = {a["host"]: a["agentId"] for a in reversed(state["agents"])}
        if roles := body.get("roles"):
            try:
                chosen = {names[h]: r for h, r in (roles.get("roles") or {}).items() if h in names}
                self.context.set_roles(id, roles.get("mode"), chosen)
            except ValueError as problem:
                problems.append(f"No roles were set: {problem}")
        members = [p["agentId"] for p in self.plans.default_thread(id)["participants"]]
        for i, pair in reversed(list(enumerate(threads))):
            thread = self.plans.create_chat(id, pair["title"].strip(), members, step(request, f"start:thread:{i}"))["huddleId"]
            for host, chat in pair["chats"].items():
                if host in names:
                    self.context.set_thread_chat(id, thread, names[host], chat)
        if message.strip():
            self.plans.act(
                "owner.message", step(request, "start:message"), dict(projectId=id, huddleId=thread, message=message.strip())
            )
        return dict(projectId=id, threadId=thread, problems=problems)


def policy_scopes(scopes):
    return [public(s) for s in scopes]
