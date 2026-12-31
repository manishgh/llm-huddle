import asyncio
from collections import Counter
from contextlib import asynccontextmanager, contextmanager
import hashlib
import json
import secrets
from pathlib import Path
from uuid import UUID

from starlette.applications import Starlette
from starlette.requests import Request
from starlette.responses import FileResponse, JSONResponse, Response, StreamingResponse
from starlette.routing import Route, Mount
from starlette.staticfiles import StaticFiles
import uvicorn

from .mcp_server import WakeReceipts, build_mcp, principal, tool_set
from .models import ModelPlanning
from .native_planning import Connections
from .chats import Chats, chat_headers, chat_tools
from .collaboration import Collaboration
from .collaboration_tools import collaboration_tools
from .delivery import Deliveries, known_chats
from .access import defaults, get_policy, materialize, policy_json
from .antigravity import host_info, presence
from .antigravity_app import AntigravityApp
from .chat_turns import ANTIGRAVITY_MISSING
from .erase import delete_forever
from .linking import SessionLinks, existing_sessions
from .memory import ProjectMemory
from .native import NativeProjects, can_start, command_of, detect_host_surfaces, folder, host_of, public
from .planning import Plans, ensure_planning_calls, work_thread
from .security import agent_name
from .remote import Remote
from .plugins import Links, Plugins, Unavailable
from .sessions import view
from .team import Team
from .terminals import terminals
from .usage import thread_usage
from . import worktrees
from .storage import Conflict, OWNER, Storage, bounded, compact


class AgentAddress(uvicorn.Server):
    @contextmanager
    def capture_signals(self):
        yield  # The main server handles them and then stops this one.


def error(message, status):
    return JSONResponse({"error": message}, status_code=status)


async def json_body(req):
    if req.headers.get("content-type", "").split(";")[0] != "application/json":
        raise ValueError("JSON request required.")
    data = bytearray()
    async for chunk in req.stream():
        data.extend(chunk)
        if len(data) > 65536:
            raise ValueError("Request body exceeds limit.")
    obj = json.loads(data)
    if not isinstance(obj, dict):
        raise ValueError("JSON object required.")
    return obj


def page(items, req):
    offset = max(0, int(req.query_params.get("offset", 0)))
    limit = min(100, max(1, int(req.query_params.get("limit", 30))))
    return dict(
        items=items[offset : offset + limit],
        offset=offset,
        nextOffset=offset + limit if len(items) > offset + limit else None,
    )


def create_app(workspace, port, bind="127.0.0.1", scheme="http", agent_port=None):
    """`agent_port` opens a second local address that serves nothing but /mcp, for agents on other computers."""
    from ipaddress import ip_address

    loopback = bind == "localhost" or ip_address(bind).is_loopback
    authority = f"[{bind}]" if ":" in bind else bind
    names = {authority, "localhost", "127.0.0.1", "[::1]"} if loopback else {authority}
    hosts = {f"{name}:{port}" for name in names}
    if port == (443 if scheme == "https" else 80):
        hosts.update(names)

    def from_this_computer(req):
        if not req.client or any(k == "forwarded" or k.startswith("x-forwarded-") for k in req.headers):
            return False
        try:
            peer = ip_address(req.client.host)
        except ValueError:
            return False
        peer = getattr(peer, "ipv4_mapped", None) or peer
        return peer.is_loopback or not loopback and peer == ip_address(bind)

    def is_owner(req):
        """There is no sign-in: whoever uses this computer is the owner, and nobody else is."""
        return (
            from_this_computer(req)
            and req.headers.get("x-huddle-desktop") == "1"
            and "authorization" not in req.headers
        )

    store = Storage(workspace)
    plans = Plans(store)
    models = ModelPlanning(store, plans)
    wakes = WakeReceipts(store)
    sessions = terminals(store)
    plugins, accounts = Plugins(), Links()
    native = NativeProjects(store, sessions)
    remote = Remote(store, agent_port)
    deliveries = Deliveries(store, plans, native, remote)
    context, activity = deliveries.context, deliveries.log
    antigravity = AntigravityApp(store, f"{scheme}://{authority}:{port}", activity)
    memory = ProjectMemory(plans, store.state / "memory")
    native.app = deliveries.app = antigravity
    deliveries.memory = memory
    connections = Connections(store, plans, context, activity, antigravity, remote)
    team = Team(store, plans, deliveries, connections, native)
    links = SessionLinks(team)
    listeners = Counter()
    mcp = build_mcp(store, plans, wakes, listeners, hosts, scheme, antigravity.calls)
    chats = Chats(store)
    chat_tools(mcp, chats, principal)
    collaboration = Collaboration(store)
    collaboration_tools(mcp, collaboration, principal)
    assets = Path(__file__).parent / "dashboard"
    if not assets.is_dir():
        assets = Path(__file__).resolve().parents[2] / "src/LlmHuddle.Cli/Server/DashboardAssets"

    def open_terminal(b):
        """Opens the agent's tool in the project folder, on the computer where the agent runs."""
        host, agent, project, options = b["providerId"], b.get("agentId"), b.get("projectId"), {}
        if agent in store.remote_agents():
            if not project:
                raise Conflict("Open this agent's terminal from its project.")
            options["connection"] = remote.terminal(remote.place(project, agent), host, b["requestId"], agent)
        elif project:
            options["workspace"] = native.working_folder(project)["workspacePath"]
        size = b.get("columns", 100), b.get("rows", 30)
        return sessions.start(host, b["name"], b["requestId"], *size, agent=agent, project=project, **options)

    def participants():
        from shutil import which

        registered = store.agents()
        items = {}

        def add(agent, label, provider, registration=None, host=None):
            if agent in items or agent.startswith("api-"):
                return
            launcher = sessions.providers.get(provider)
            items[agent] = dict(
                agentId=agent,
                displayName=label,
                registered=bool(registration),
                nativeHost=host,
                listening=any(k[0] == agent for k in listeners),
                managedProviderId=provider if launcher else None,
                canLaunch=bool(launcher and which(launcher["command"])) or host == "antigravity" and can_start("agy"),
                missing=ANTIGRAVITY_MISSING if host == "antigravity" and unopened else None,
                metered=False,
                maxCallReserveUsd=0,
                canConnectPlanning=bool(
                    registration
                    and host in ("codex", "claude", "gemini", "agy", "antigravity")
                    and Path(registration["workspaceRoot"]).resolve() == workspace
                ),
            )

        unopened = not can_start("agy") and detect_host_surfaces("antigravity", "agy")[0]
        labels = dict(codex="Codex", claude="Claude", antigravity="Antigravity", gemini="Gemini CLI")
        for host, label in labels.items():
            matches = [p for p in registered if host_of(p["agentId"], p["family"]) == host]
            if not matches:
                add(host, label, host, host=host)
            for p in matches:
                add(p["agentId"], label if p["displayName"] == host else p["displayName"], host, p, host)
        for p in registered:
            add(p["agentId"], p["displayName"], p["agentId"], p)
        for provider, config in sessions.providers.items():
            if provider not in (*labels, "agy"):
                add(provider, config["displayName"], provider)
        return items

    def destination_chats(host, project, huddle, agent, path):
        if host == "antigravity":
            binding = presence(store, project, huddle, agent)
            return (
                [dict(nativeId=binding[1], label="Bound Antigravity conversation")]
                if binding and folder(binding[0]) == path
                else []
            )
        return known_chats(host, path)

    async def index(req):
        if not loopback:
            return error("Open the dashboard on the local node.", 401)
        return FileResponse(
            assets / "index.html",
            media_type="text/html",
            headers={
                "Content-Security-Policy": "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
                "Referrer-Policy": "no-referrer",
                "X-Content-Type-Options": "nosniff",
                "Cache-Control": "no-store",
            },
        )

    async def operator(req):
        path = req.path_params["route"].split("/")
        get = req.method == "GET"
        post = req.method == "POST"
        if get and path == ["studio"]:
            owned = [p for p in store.projects() if p["requestedByUserId"] == OWNER]
            return dict(
                projects=[dict(projectId=p["projectId"], name=p["name"]) for p in owned],
                **plans.studio({p["projectId"] for p in owned}),
                plugins=plugins.list(),
            )
        if path[0] == "computers":
            if get and len(path) == 1:
                return remote.list()
            if post and len(path) == 1:
                return await asyncio.to_thread(remote.add, await json_body(req))
            if post and path[2:] == ["check"]:
                return await asyncio.to_thread(remote.recheck, path[1])
            if req.method == "DELETE" and len(path) == 2:
                return remote.remove(path[1])
        if path[0] == "links":
            cookie = req.cookies.get(Links.COOKIE)
            session = cookie and hashlib.sha256(cookie.encode()).hexdigest()
            if get and len(path) == 1:
                return dict(items=accounts.list(session))
            if post and path[2:] == ["connect"]:
                cookie = cookie or secrets.token_urlsafe(32)
                reply = JSONResponse(accounts.connect(hashlib.sha256(cookie.encode()).hexdigest(), path[1]))
                reply.set_cookie(
                    Links.COOKIE, cookie, path="/api/operator/links", httponly=True, samesite="strict", secure=scheme == "https"
                )
                return reply
            if post and path[2:] == ["disconnect"]:
                return accounts.disconnect(session, path[1])
            if post and path[2:] == ["search"]:
                return await accounts.search(session, path[1], (await json_body(req)).get("query"))
        if get and path == ["live"]:
            return live(req)
        if get and path == ["existing-sessions"]:
            return dict(items=await asyncio.to_thread(existing_sessions))
        if post and path == ["start-project"]:
            # A closed page must not leave half a project.
            return await asyncio.shield(asyncio.create_task(team.start_project(await json_body(req))))
        if get and path == ["trash"]:
            return plans.trash()
        if post and path[:2] == ["trash", "delete"] and len(path) in (3, 4):
            done = delete_forever(store, path[2], path[3] if len(path) == 4 else "")
            await asyncio.to_thread(memory.forget, path[2])
            return done
        if post and path[0] == "trash" and len(path) in (3, 4) and path[1] in ("move", "restore"):
            return plans.trash(path[1], path[2], path[3] if len(path) == 4 else "")
        if path[0] == "sessions":
            import shutil

            if path[1:] == ["providers"] and get:
                return dict(
                    items=[
                        dict(
                            providerId=k,
                            displayName=v["displayName"],
                            transport="pty",
                            available=bool(shutil.which(v["command"])),
                        )
                        for k, v in sessions.providers.items()
                    ]
                )
            if len(path) == 1:
                if get:
                    return page(
                        [
                            view(i)
                            for i in sorted(
                                sessions.history.values(), key=lambda i: i["createdAtUtc"], reverse=True
                            )
                        ],
                        req,
                    )
                if post:
                    b = await json_body(req)
                    terminal = await asyncio.to_thread(open_terminal, b)
                    return JSONResponse(view(terminal), status_code=201)
            if len(path) == 2 and get:
                return view(sessions.get(path[1]))
            if len(path) == 3 and path[2] == "output" and get:
                return sessions.read(
                    path[1],
                    max(0, int(req.query_params.get("afterCursor", 0))),
                    min(65536, max(1, int(req.query_params.get("maxCharacters", 32768)))),
                )
            if len(path) == 3 and path[2] in ("stop", "input", "resize") and post:
                return view(await sessions.act(path[1], path[2], await json_body(req)))
        if get and path == ["connected-chats"]:
            return dict(items=chats.listed())
        if get and path == ["approval-inbox"]:
            items = [
                collaboration.summary(collaboration.conversation(i["invitationId"]))
                for i in collaboration.inbox()
            ]
            if req.query_params.get("pendingOnly") == "true":
                items = [i for i in items if i["needsHumanApproval"] and i["requesterMatchesOperator"]]
            return page(items, req)
        if path[0] == "conversations" and len(path) >= 2:
            conv = collaboration.conversation(path[1])
            if len(path) == 2 and get:
                approval = collaboration.summary(conv)
                return dict(
                    project=conv["project"],
                    invitation=conv["invitation"],
                    eventCount=approval["eventCount"],
                    approval=approval,
                )
            if path[2:] == ["events"] and get:
                limit = min(100, max(1, int(req.query_params.get("limit", 40))))
                events = [
                    e
                    for e in conv["events"]
                    if e["sequence"] > int(req.query_params.get("afterSequence", 0))
                ]
                return dict(
                    items=events[:limit],
                    nextAfter=events[limit - 1]["sequence"] if len(events) > limit else None,
                )
            if path[2:] == ["decision"] and post:
                return collaboration.decide(path[1], await json_body(req))
        if get and path == ["status"]:
            return dict(studio=True, operatorUserId=OWNER, projectsFolder=str(store.workspace.parent))
        if get and path == ["native-project-hosts"]:
            return dict(items=native.capabilities())
        if get and path == ["native-hosts"]:
            return dict(
                items=[
                    dict(
                        host=h,
                        label="Antigravity CLI" if h == "agy" else h.title(),
                        available=can_start(h),
                        canCreate=can_start(h),
                        canResume=can_start(h),
                        canRequestWorkspaceEdits=True,
                    )
                    for h in ("codex", "claude", "gemini", "agy")
                ]
                + [host_info(store)]
            )
        if get and path[:1] == ["native-project-hosts"] and len(path) == 3 and path[2] == "mapped-chats":
            from contextlib import suppress

            if path[1] not in ("codex", "antigravity", "claude", "gemini", "agy"):
                raise ValueError("Choose a supported project host.")
            items = {}
            for p in store.projects():
                if p["requestedByUserId"] == OWNER:
                    project = p["projectId"]
                    ids = [
                        b.get("defaultThreadId") or b.get("selectedThreadId")
                        for b in native.bindings(project)
                        if b["host"] == path[1] and b["status"] in ("confirmed", "opened")
                    ]
                    ids.extend(
                        d.get("nativeId")
                        for d in deliveries.access.destinations(project)["items"]
                        if d["host"] == path[1]
                    )
                    ids.extend(
                        c.get("nativeId")
                        for c in connections.list(project)
                        if c["host"] == path[1] and c["enabled"]
                    )
                    for native_id in ids:
                        if native_id:
                            with suppress(ValueError):
                                items.setdefault(str(UUID(native_id)), p["name"])
            return dict(items=[dict(threadId=k, projectName=v) for k, v in items.items()])
        if get and (path == ["local-directories"] or path[2:] == ["working-folder", "directories"]):
            import os

            start = req.query_params.get("path")
            if not start:
                roots = (
                    [f"{c}:/" for c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ" if Path(f"{c}:/").is_dir()]
                    if os.name == "nt"
                    else ["/"]
                )
                return dict(path=None, parent=None, items=roots)
            directory = folder(start)
            return dict(
                path=str(directory),
                parent=str(directory.parent) if directory.parent != directory else None,
                items=sorted(str(p) for p in directory.iterdir() if p.is_dir())[:200],
            )
        if get and path == ["planning-participants"]:
            return dict(
                items=list(participants().values())
                + [
                    dict(
                        agentId=a,
                        displayName=p["modelId"] + " · API",
                        metered=True,
                        registered=False,
                        canLaunch=False,
                        canConnectPlanning=False,
                        maxCallReserveUsd=float(reserve),
                    )
                    for a, (_, reserve, p) in models.routes().items()
                ],
                maxCalls=12,
                outputCap=512,
            )
        if post and path == ["workspace-project"]:
            request = "workspace-" + hashlib.sha256((str(workspace) + "\n" + OWNER).encode()).hexdigest()
            return store.create_project(
                workspace.name or "Local workspace", request, "Collaboration in the local workspace."
            )
        if path == ["projects"]:
            if get:
                return page(sorted(store.projects(), key=lambda p: p["createdAtUtc"], reverse=True), req)
            if post:
                b = await json_body(req)
                UUID(b["requestId"])
                return store.create_project(
                    b["name"],
                    b["requestId"],
                    b.get("description"),
                    b.get("kind", "Implementation"),
                    b.get("branch"),
                )
        if path[0] != "projects" or len(path) < 2:
            raise LookupError("Unknown operator endpoint.")
        project = path[1]
        record = store.project(project)
        if len(path) == 2 and get:
            return record
        if path[2:] == ["conversations"] and get:
            items = [
                collaboration.summary(collaboration.conversation(i["invitationId"]))
                for i in collaboration.inbox(project)
            ]
            needs = req.query_params.get("needsDecision")
            return page(
                [
                    i
                    for i in items
                    if needs is None
                    or (i["needsHumanApproval"] and i["requesterMatchesOperator"]) == (needs == "true")
                ],
                req,
            )
        if path[2:] == ["chat-connections"]:
            if get:
                return chats.owner(project, "list")
            if post:
                return chats.owner(project, "grant", await json_body(req))
        if (
            len(path) == 5
            and path[2] == "chat-connections"
            and ((path[4] == "messages" and get) or (path[4] == "revoke" and post))
        ):
            return chats.owner(project, path[4], connection=path[3])
        if path[2:] == ["working-folder"] and (get or req.method == "PUT"):
            return native.working_folder(project, None if get else await json_body(req))
        if path[2:] == ["working-folder", "change"] and req.method == "PUT":
            return deliveries.access.change_folder(project, await json_body(req))
        if path[2:] == ["host-projects"] and get:
            return dict(items=native.bindings(project))
        if path[2:] == ["host-projects", "codex", "default-thread"] and post:
            return await native.upgrade(record)
        if path[2:3] == ["host-projects"] and len(path) == 4 and post:
            return await native.bind(record, path[3], await json_body(req))
        if path[2:3] == ["host-projects"] and len(path) == 5 and path[4] == "chats":
            host = path[3]
            if host not in ("codex", "antigravity", "claude", "gemini", "agy"):
                raise ValueError("Choose a supported host.")
            binding = next(
                (
                    b
                    for b in native.bindings(project)
                    if b["host"] == host
                ),
                {},
            )
            location = (binding.get("workspacePath") if binding.get("status") in ("confirmed","folder-bound","opened")
                        else None) or native.working_folder(project)["workspacePath"]
            if location and not folder(location).is_dir():
                location = None
            options = known_chats(host, folder(location)) if location else []
            if host == "antigravity" and location:
                for c in connections.list(project):
                    if c["host"] == host and c["enabled"] and c.get("nativeId"):
                        options.extend(destination_chats(host, project, "", c["agentId"], folder(location)))
                        if folder(c["workspacePath"]) == folder(location):
                            options.append(
                                dict(
                                    nativeId=c["nativeId"],
                                    label="Planning chat",
                                    provenance="huddle-project-planning-binding",
                                )
                            )
                options = list({chat["nativeId"]: chat for chat in options}.values())
            if binding.get("defaultThreadId") and all(
                c["nativeId"] != binding["defaultThreadId"] for c in options
            ):
                options.append(dict(nativeId=binding["defaultThreadId"], label="Project chat"))
            available = bool(location and can_start(command_of(host)))
            pending = host == "antigravity" and binding.get("kind") == "native" and not binding.get("defaultThreadId")
            pending_detail = "Finish the default chat in Antigravity, then refresh this project."
            if get:
                return dict(
                    host=host,
                    workspacePath=location,
                    items=options,
                    canStartNew=available and not pending,
                    canOpenExisting=available,
                    detail=pending_detail if pending else "",
                )
            if post:
                if not available:
                    raise Conflict("Choose a local folder and install the host.")
                b = await json_body(req)
                mode, selected = b["mode"], b.get("nativeId")
                if mode == "new" and pending:
                    raise Conflict(pending_detail)
                if b.get("projectDefault"):
                    if host != "codex" or mode != "new" or binding.get("kind") != "native" or selected:
                        raise ValueError("Select the confirmed default Codex chat.")
                    if binding.get("defaultChatSessionId"):
                        return dict(
                            workflow="interactive-chat",
                            sessionId=binding["defaultChatSessionId"],
                            host=host,
                            nativeId=None,
                            status="terminal-recorded",
                        )
                    if binding.get("defaultThreadId"):
                        mode, selected = "existing", binding["defaultThreadId"]
                if (
                    mode not in ("new", "existing")
                    or mode == "new"
                    and selected
                    or mode == "existing"
                    and all(c["nativeId"] != selected for c in options)
                ):
                    raise ValueError("Select a verified native chat.")
                result = sessions.native(
                    host,
                    mode,
                    location,
                    binding.get("nativeProjectId")
                    if mode == "new" and host == "antigravity" and binding.get("status") == "confirmed"
                    else selected,
                    "Codex project chat"
                    if b.get("projectDefault")
                    else host + (" chat " + selected if selected else " new chat"),
                    "host-project-default-" + binding["bindingId"]
                    if b.get("projectDefault")
                    else b["requestId"],
                    agent=b.get("agentId"),
                    project=project,
                )
                if b.get("projectDefault"):
                    with store.transaction("native-destinations") as db:
                        db.execute(
                            "UPDATE host_project_bindings SET value=json_set(value,'$.DefaultChatSessionId',?) WHERE id=? AND json_extract(value,'$.DefaultChatSessionId') IS NULL",
                            (result["sessionId"], binding["bindingId"]),
                        )
                return dict(
                    workflow="interactive-chat",
                    sessionId=result["sessionId"],
                    host=host,
                    nativeId=selected,
                    status="terminal-started" if result["state"] == "Running" else "terminal-recorded",
                )
        if path[2:] == ["team"]:
            if get:
                return team.read(project)
            if post:
                return await asyncio.to_thread(team.set_up, project, await json_body(req))
        if path[2:] == ["work-mode"]:
            if get:
                return team.work_mode(project)
            if req.method == "PUT":
                return team.set_work_mode(project, await json_body(req))
        if path[2:] == ["sessions"] and post:
            return await asyncio.to_thread(links.link, project, await json_body(req))
        if path[2:3] == ["chats"]:
            b = await json_body(req)
            if len(path) == 3 and post:
                return plans.create_chat(project, b["title"], team.register_installed(project, b["agentIds"]), b["requestId"])
            if path[4:] == ["participants"] and req.method == "PUT":
                return plans.set_chat_participants(project, path[3], team.register_installed(project, b["agentIds"]), b["requestId"])
            if path[4:] == ["plans"] and post:
                return team.start_plan(project, path[3], b)
            if len(path) == 7 and path[4] == "plans" and path[6] == "approve" and post:
                return team.approve_plan(project, path[5], b)
        if path[2:] == ["context"] and get:
            return context.describe(project)
        if path[2:3] in (["brief"], ["roles"], ["links"]):
            b = await json_body(req) if req.method != "DELETE" else {}
            if path[2:] == ["brief"] and req.method == "PUT":
                context.save_brief(project, b.get("text"), OWNER, b.get("expectedVersion"))
            elif path[2:] == ["brief", "notes"] and post:
                context.add_note(project, b.get("text"), OWNER)
            elif path[2:4] == ["brief", "proposals"] and len(path) == 5 and post:
                context.decide(project, path[4], b.get("keep"))
            elif path[2:] == ["roles"] and req.method == "PUT":
                context.set_roles(project, b.get("mode"), b.get("roles"))
            elif path[2] == "links" and len(path) == 4 and req.method in ("PUT", "DELETE"):
                context.link(project, store.project(path[3])["projectId"], req.method == "PUT")
            else:
                raise LookupError("Unknown project endpoint.")
            return context.describe(project)
        if path[2:] == ["planning-connections"] and get:
            return dict(items=connections.list(project))
        if path[2:3] == ["planning-connections"] and len(path) == 4 and req.method == "PUT":
            b = await json_body(req)
            return connections.set(
                project, path[3], b["enabled"], b.get("onlyIfMissing", False), b.get("host")
            )
        if path[2:] == ["auto-approval-policy"] and get:
            with store.transaction("planning") as db:
                return dict(policy=policy_json(get_policy(db, project)))
        if path[2:] == ["auto-approval-policy"] and req.method == "PUT":
            return dict(policy=deliveries.access.set_policy(project, await json_body(req)))
        if path[2:] == ["work-destinations"] and get:
            return deliveries.access.destinations(project)
        if path[2:] == ["work-destinations", "chats"] and get:
            host = req.query_params["host"]
            if not deliveries.registered(req.query_params["agentId"], host):
                raise Conflict("Choose a registered participant.")
            return dict(
                items=destination_chats(
                    host,
                    project,
                    "",
                    req.query_params["agentId"],
                    folder(req.query_params["workspacePath"]),
                )
            )
        if path[2:] == ["work-destinations", "progress", "codex"] and req.method == "PUT":
            import os

            b = await json_body(req)
            path_value = folder(b["workspacePath"])
            if type(b["enabled"]) != bool or b["enabled"] and not path_value.is_dir():
                raise ValueError("Choose an existing folder to enable progress.")
            with store.transaction("native-destinations") as db:
                db.execute(
                    "INSERT OR REPLACE INTO codex_progress_permissions VALUES(?,?,?,?,?)",
                    (
                        project,
                        b["agentId"],
                        str(path_value).upper() if os.name == "nt" else str(path_value),
                        str(path_value),
                        b["enabled"],
                    ),
                )
            return dict(agentId=b["agentId"], workspacePath=str(path_value), enabled=b["enabled"])
        if path[2:3] == ["work-destinations"] and len(path) == 4 and req.method in ("PUT", "DELETE"):
            return deliveries.access.update_destination(
                project, path[3], await json_body(req), req.method == "DELETE"
            )
        if path[2:3] != ["huddles"]:
            raise LookupError("Unknown project endpoint.")
        if len(path) == 3:
            if get:
                return dict(items=plans.list(project=project))
            if post:
                b = await json_body(req)
                return plans.create(
                    project,
                    b["goal"],
                    b["agentIds"],
                    b["requestId"],
                    b.get("planningBudgetUsd", 0),
                    b.get("requireManualApproval", False),
                    routes=models.routes(),
                    available=set(participants()),
                    leader=b.get("leaderAgentId"),
                    workspace_mode=b.get("workspaceMode"),
                    path_leases=b.get("pathLeases"),
                )
        hid = path[3]
        if path[4:] == ["title"] and req.method == "PUT":
            b = await json_body(req)
            return plans.rename(project, hid, b["expectedRevision"], b["title"])
        if path[4:] == ["leader"] and req.method == "PUT":
            b = await json_body(req)
            return plans.act(
                "owner.elect_leader",
                b["requestId"],
                dict(projectId=project, huddleId=hid, leaderAgentId=b["leaderAgentId"]),
            )
        if path[4:] == ["workspace-mode"] and req.method == "PUT":
            b = await json_body(req)
            terms = dict(projectId=project, huddleId=hid, workspaceMode=b["workspaceMode"])
            if "pathLeases" in b and b["pathLeases"] is not None:
                terms["pathLeases"] = b["pathLeases"]
            return plans.act("owner.workspace_mode", b["requestId"], terms)
        if path[4:] == ["messages"] and post:
            b = await json_body(req)
            terms = dict(projectId=project, huddleId=hid, message=b["message"])
            if b.get("mentions") is not None:
                terms["mentions"] = b["mentions"]
            if b.get("replyToEventId") is not None:
                terms["replyToEventId"] = b["replyToEventId"]
            return plans.act("owner.message", b["requestId"], terms)
        if len(path) == 7 and path[4] == "checkpoints" and path[6] == "resolve" and post:
            b = await json_body(req)
            terms = dict(
                projectId=project,
                huddleId=hid,
                checkpointEventId=path[5],
                decision=b["decision"],
            )
            if b.get("note") is not None:
                terms["note"] = b["note"]
            return plans.act("owner.resolve_checkpoint", b["requestId"], terms)
        conv = plans.conversation(hid, project=project)
        if path[4:] == ["events"] and get:
            after_seq = max(0, int(req.query_params.get("afterSequence", 0)))
            return dict(
                huddle=conv["huddle"],
                events=[e for e in conv["events"] if e["sequence"] > after_seq],
                lastEventSequence=conv["huddle"].get("lastEventSequence", 0),
            )
        if path[4:] == ["blackboard"] and get:
            return dict(items=plans.blackboard_list(hid, project=project))
        if len(path) >= 6 and path[4] == "blackboard" and get:
            return plans.blackboard_get(hid, "/".join(path[5:]), project=project)
        if path[4:] == ["worktrees"] and post:
            import os
            import re

            b = await json_body(req)
            bounded(b["requestId"], 256)
            wf = native.working_folder(project)["workspacePath"]
            if not wf or not folder(wf).is_dir():
                raise ValueError("Configure an existing project working folder before provisioning worktrees.")
            root_dir = folder(wf)
            has_git = worktrees.repository_root(root_dir) is not None
            native_agents = []
            for p in conv["huddle"]["participants"]:
                agent_id = p["agentId"]
                if agent_id.startswith("api-"):
                    continue
                if not re.fullmatch(r"[a-z0-9_-]{1,64}", agent_id):
                    raise ValueError("Invalid participant ID for worktree path.")
                native_agents.append(agent_id)

            def provision():
                items = []
                for agent_id in native_agents:
                    ready, detail = (
                        worktrees.provision(root_dir, hid, agent_id)
                        if has_git
                        else (False, "Working folder is not a Git repository.")
                    )
                    items.append(
                        dict(
                            agentId=agent_id,
                            branch=worktrees.branch_for(hid, agent_id),
                            path=str(worktrees.path_for(root_dir, hid, agent_id)),
                            provisioned=ready,
                            detail=detail,
                        )
                    )
                return dict(
                    workspaceMode="worktree" if has_git else conv["huddle"].get("workspaceMode", "auto"),
                    items=items,
                )

            result = await asyncio.to_thread(provision)
            if has_git and conv["huddle"]["state"] not in ("Stopped", "Expired"):
                plans.act(
                    "owner.workspace_mode",
                    b["requestId"],
                    dict(projectId=project, huddleId=hid, workspaceMode="worktree"),
                )
            return result
        if len(path) == 7 and path[4] == "participants" and path[6] == "launch" and post:
            agent = path[5]
            if not any(p["agentId"] == agent for p in conv["huddle"]["participants"]):
                raise LookupError("Participant unavailable.")
            p = participants().get(agent, {})
            if conv["huddle"]["state"] not in ("Planning", "ChangesRequested") or not p.get("canLaunch"):
                raise Conflict("An active negotiation and an available CLI are required.")
            b = await json_body(req)
            session = sessions.start(
                p["managedProviderId"],
                f"Huddle {hid[:8]} · {agent}",
                f"plan-{hid[:8]}-{agent}-{UUID(b['requestId']).hex}",
                agent=agent,
                project=project,
            )
            return dict(
                sessionId=session["sessionId"],
                invitationText=f"Read planning huddle {hid} with huddle_plan_read, propose your role and accept the agreed revision. Wait for owner approval before starting work.",
            )
        if len(path) == 6 and path[4] == "plugins" and post:
            b = await json_body(req)
            if b.get("allowRead") is not True:
                raise ValueError("Allow this read first.")
            plans.conversation(hid, project)
            return await plugins.read(path[5], b.get("reference"), native.working_folder(project)["workspacePath"])
        if path[4:] == ["usage"] and get:
            return thread_usage(store, plans, project, hid)
        if path[4:] == ["deliveries"] and get:
            return dict(items=deliveries.list(project, hid, history=True))
        if path[4:] == ["destinations"] and get:
            from .storage import now

            people = [p["agentId"] for p in conv["huddle"]["participants"]]
            choices = deliveries.list(project, hid)
            with store.transaction("native-destinations") as db:
                inherited = defaults(db, project, conv["huddle"]["createdAtUtc"], people)
                current = defaults(db, project, now(), people)
            return dict(
                items=choices
                + [public(d) for d in inherited if all(c["agentId"] != d["AgentId"] for c in choices)],
                projectDefaults=[public(d) for d in current],
            )
        if path[4:5] == ["destinations"] and len(path) == 6 and post:
            return deliveries.select(project, conv["huddle"], path[5], await json_body(req))
        if path[4:5] == ["native-chats"] and len(path) == 6 and get:
            host = req.query_params["host"]
            if not any(
                p["agentId"] == path[5] for p in conv["huddle"]["participants"]
            ) or not deliveries.registered(path[5], host):
                raise Conflict("Choose a registered participant in this huddle.")
            return dict(
                items=destination_chats(
                    host, project, hid, path[5], folder(req.query_params["workspacePath"])
                )
            )
        if len(path) == 4 and get:
            listening = {k[0] for k in listeners if k[1] == project and k[2] in (None, hid)}
            receipts = wakes.history(hid)
            managed = {
                c["agentId"]
                for c in connections.list(project)
                if c["enabled"] and c["ready"] and c["host"] in ("codex", "claude", "gemini", "agy")
            }
            threads = []
            for e in conv["events"]:
                if e["kind"] == "work.approved":
                    t = work_thread(conv, e["revision"])
                    threads.append(
                        dict(
                            threadId=t["threadId"],
                            revision=t["revision"],
                            goal=t["goal"],
                            approvedBy=e["actorId"],
                            approvedAtUtc=e["createdAtUtc"],
                            active=t["workAuthorized"],
                            approvalSource=t["approvalSource"],
                            progressCount=sum(v["kind"] == "work.progress" for v in t["events"]),
                        )
                    )
            blackboard = plans.blackboard_list(hid)
            with store.transaction("planning") as db:
                ensure_planning_calls(db)
                attempts = [
                    dict(
                        agentId=a,
                        status=s,
                        reservedUsd=m / 1000000,
                        estimatedUsageUsd=u / 1000000 if u is not None else None,
                    )
                    for a, s, m, u in db.execute(
                        "SELECT agent,status,micros,usage_micros FROM planning_calls WHERE huddle=? ORDER BY rowid",
                        (hid,),
                    )
                ]
                cached_read, uncached_in, cache_write, out_tokens = db.execute(
                    """SELECT coalesce(sum(cached_tokens),0),
                              coalesce(sum(uncached_tokens),0),
                              coalesce(sum(cache_write_tokens),0),
                              coalesce(sum(output_tokens),0)
                       FROM planning_calls WHERE huddle=?""",
                    (hid,),
                ).fetchone()
            total_in = cached_read + uncached_in + cache_write
            telemetry = dict(
                cachedReadTokens=int(cached_read),
                uncachedInputTokens=int(uncached_in),
                cacheWriteTokens=int(cache_write),
                outputTokens=int(out_tokens),
                cacheHitRatio=round(cached_read / total_in, 4) if total_in > 0 else 0.0,
                blackboardEntries=len(blackboard),
                totalEvents=len(conv["events"]),
            )
            budget = dict(
                limitUsd=conv["huddle"]["planningBudgetUsd"],
                reservedUsd=sum(a["reservedUsd"] for a in attempts),
                calls=len(attempts),
                maxCalls=12,
                outputCap=512,
                attempts=attempts,
                notices=[],
            )
            return dict(
                **conv,
                plans=team.describe_plans(conv["huddle"]),
                blackboard=blackboard,
                telemetry=telemetry,
                budget=budget,
                planningDeliveries=receipts,
                listeningAgentIds=sorted(listening),
                workThreads=threads,
                planningRoutes=[
                    dict(
                        agentId=p["agentId"],
                        projectId=project,
                        huddleId=hid,
                        ready=p["agentId"] in listening or p["agentId"] in managed,
                        lastDelivery=next((r for r in receipts if r["agentId"] == p["agentId"]), None),
                        mode="managed-cli"
                        if p["agentId"] in managed
                        else next(
                            (
                                k[3]
                                for k in listeners
                                if k[:2] == (p["agentId"], project) and k[2] in (None, hid)
                            ),
                            "unknown",
                        ),
                    )
                    for p in conv["huddle"]["participants"]
                ],
            )
        if len(path) == 6 and path[4] == "work" and get:
            return work_thread(conv, int(path[5]))
        if path[4:] == ["decision"] and post:
            b = await json_body(req)
            op = {"Approve": "approve", "RequestChanges": "request_changes", "Stop": "stop"}.get(
                b.get("decision")
            )
            if not op:
                raise ValueError("Unknown decision.")
            terms = dict(projectId=project, huddleId=hid, expectedRevision=b["expectedRevision"])
            if op == "request_changes":
                terms["feedback"] = b.get("reason")
            if op == "stop":
                terms["reason"] = b.get("reason")
            if (
                op == "approve"
                and conv["huddle"]["revision"] == b["expectedRevision"]
                and conv["huddle"]["allAccepted"]
            ):
                with store.transaction("native-destinations") as db:
                    materialize(db, conv["huddle"])
            return plans.act("owner." + op, b["requestId"], terms)
        raise LookupError("Unknown huddle endpoint.")

    def live(req):
        """Steps of agents and terminal output, one JSON object per line, for as long as the page listens."""
        project, hid = req.query_params.get("projectId"), req.query_params.get("huddleId")
        cursors = {}
        for item in filter(None, req.query_params.get("terminals", "").split(",")):
            id, _, cursor = item.rpartition(":")
            if not id or not cursor.isdigit() or len(cursors) >= 32:
                raise ValueError("Name each terminal as ID:CURSOR.")
            cursors[id] = int(cursor)
        if hid:
            plans.conversation(hid, project)

        async def lines():
            yield compact(dict(type="start")) + "\n"
            version, quiet = 0, 0
            while not deliveries.closing:
                found = []
                if hid:
                    entries, version = activity.read(project, hid, version)
                    found += [dict(type="activity", entry=e) for e in entries]
                for id in list(cursors):
                    try:
                        page = sessions.read(id, cursors[id], 65536)
                    except LookupError:
                        del cursors[id]
                        continue
                    if page["text"] or page["state"] != "Running":
                        found.append(dict(type="terminal", sessionId=id, **page))
                        cursors[id] = page["nextCursor"]
                    if page["state"] != "Running" and not page["text"]:
                        del cursors[id]
                quiet = 0 if found else quiet + 1
                if quiet >= 60:
                    found, quiet = [dict(type="alive")], 0
                if found:
                    yield "".join(compact(item) + "\n" for item in found)
                await asyncio.sleep(0.25)

        return StreamingResponse(lines(), media_type="application/x-ndjson")

    async def owner_route(req):
        value = await operator(req)
        return value if isinstance(value, Response) else JSONResponse(value)

    async def enroll(req):
        return JSONResponse(chats.enroll(principal.get(), await json_body(req)))

    @asynccontextmanager
    async def lifespan(app):
        async with mcp.session_manager.run():
            runner = asyncio.create_task(deliveries.run())
            planner = asyncio.create_task(models.run())
            host_planner = asyncio.create_task(connections.run())
            tools = AgentAddress(uvicorn.Config(secured, port=agent_port or 0, lifespan="off", proxy_headers=False, access_log=False, log_level="warning"))
            serving = asyncio.create_task(tools.serve()) if agent_port else None
            try:
                yield
            finally:
                runner.cancel()
                planner.cancel()
                host_planner.cancel()
                await asyncio.gather(runner, planner, host_planner, return_exceptions=True)
                await sessions.close()
                if serving:
                    tools.should_exit = True
                    await serving

    routes = [
        Route("/", index),
        Mount("/assets", app=StaticFiles(directory=assets)),
        Route("/api/chat-endpoints/enroll", enroll, methods=["POST"]),
        Route("/api/operator/{route:path}", owner_route, methods=["GET", "POST", "PUT", "DELETE"]),
        *mcp.streamable_http_app().routes,
    ]

    async def rejected(req, exc):
        if isinstance(exc, KeyError):
            return error("Missing required request field.", 400)
        status = (
            403
            if isinstance(exc, PermissionError)
            else 404
            if isinstance(exc, LookupError)
            else 409
            if isinstance(exc, Conflict)
            else 429
            if isinstance(exc, TimeoutError)
            else 502
            if isinstance(exc, Unavailable)
            else 400
        )
        return error(str(exc), status)

    app = Starlette(
        routes=routes,
        lifespan=lifespan,
        exception_handlers={
            t: rejected for t in (Unavailable, ValueError, TypeError, LookupError, PermissionError, TimeoutError)
        },
    )

    async def secured(scope, receive, send):
        if scope["type"] != "http":
            return await app(scope, receive, send)
        req = Request(scope)
        host = req.headers.get("host", "").lower()
        origin = req.headers.get("origin")
        problem = None
        identity, tools = None, ""
        from_agents = agent_port is not None and scope["server"][1] == agent_port
        if from_agents and req.url.path.rstrip("/") != "/mcp":
            problem = error("Not found.", 404)
        elif from_agents and (host.rpartition(":")[0] not in ("127.0.0.1", "localhost") or origin is not None):
            problem = error("Local requests only.", 403)
        elif not from_agents and (
            host not in hosts
            or origin is not None
            and origin != scheme + "://" + host
            or req.headers.get("sec-fetch-site") == "cross-site"
        ):
            problem = error("Local requests only.", 403)
        elif req.url.path.rstrip("/") in ("/mcp", "/api/chat-endpoints/enroll"):
            # A website in the owner's browser reaches this address too. Only programs of this computer may speak as an agent.
            named = req.headers.get("x-huddle-agent") or req.query_params.get("agent") or ""
            identity = agent_name(named)
            tools = named.strip().lower().partition(".")[2] or req.query_params.get("tools", "").lower()
            if req.headers.get("sec-fetch-site") not in (None, "same-origin") or not from_this_computer(req):
                problem = error("Local requests only.", 403)
            elif not identity:
                problem = error("Add your agent name to the address, such as /mcp?agent=codex.", 400)
        elif req.url.path.startswith("/api/") and not is_owner(req) or req.url.path == "/" and not from_this_computer(req):
            problem = error("Open Huddle on the computer it runs on.", 403)
        elif req.url.path.startswith("/api/") and req.method not in ("GET", "HEAD", "OPTIONS") and not origin:
            problem = error("Same-origin request required.", 403)
        if problem:
            return await problem(scope, receive, send)
        token = principal.set(identity)
        listed_tools = tool_set.set(tools)
        endpoint = chat_headers.set(
            (req.headers.get("x-huddle-chat-id"), req.headers.get("x-huddle-chat-proof"))
        )
        try:

            async def no_cache(message):
                if message["type"] == "http.response.start":
                    message["headers"] = [
                        (k, v)
                        for k, v in message.get("headers", [])
                        if k.lower() not in (b"cache-control", b"x-content-type-options")
                    ]
                    message["headers"].extend(
                        [(b"cache-control", b"no-store"), (b"x-content-type-options", b"nosniff")]
                    )
                await send(message)

            await app(scope, receive, no_cache)
        finally:
            chat_headers.reset(endpoint)
            principal.reset(token)
            tool_set.reset(listed_tools)

    return secured
