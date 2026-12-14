import asyncio
from collections import Counter
from contextlib import asynccontextmanager
from datetime import datetime, timezone
import hashlib
import hmac
import json
import secrets
import webbrowser
from pathlib import Path
import time
from uuid import UUID

from starlette.applications import Starlette
from starlette.requests import Request
from starlette.responses import FileResponse, JSONResponse
from starlette.routing import Route, Mount
from starlette.staticfiles import StaticFiles

from .mcp_server import WakeReceipts, build_mcp, principal
from .models import ModelPlanning
from .native_planning import Connections
from .chats import Chats, chat_headers, chat_tools
from .collaboration import Collaboration
from .collaboration_tools import collaboration_tools
from .delivery import Deliveries, known_chats
from .access import defaults, get_policy, materialize, policy_json
from .antigravity import host_info, presence
from .native import NativeProjects, environment, executable, folder, public
from .planning import Plans, ensure_planning_calls, work_thread
from .security import COOKIE
from .sessions import Sessions, view
from .storage import Conflict, OWNER, Storage, bounded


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


def create_app(workspace, credentials, port, bind="127.0.0.1", scheme="http", *, require_dashboard_password=False):
    from ipaddress import ip_address

    loopback = bind == "localhost" or ip_address(bind).is_loopback
    authority = f"[{bind}]" if ":" in bind else bind
    names = {authority, "localhost", "127.0.0.1", "[::1]"} if loopback else {authority}
    hosts = {f"{name}:{port}" for name in names}
    if port == (443 if scheme == "https" else 80):
        hosts.update(names)

    def local_desktop(req):
        if (not loopback or require_dashboard_password or not req.client
                or req.headers.get("x-huddle-desktop") != "1" or "authorization" in req.headers
                or any(k == "forwarded" or k.startswith("x-forwarded-") for k in req.headers)):
            return False
        try:
            peer = ip_address(req.client.host)
            return (getattr(peer, "ipv4_mapped", None) or peer).is_loopback
        except ValueError:
            return False
    store = Storage(workspace)
    plans = Plans(store)
    models = ModelPlanning(store, plans)
    connections = Connections(store, plans)
    wakes = WakeReceipts(store)
    sessions = Sessions(store)
    native = NativeProjects(store, sessions)
    deliveries = Deliveries(store, plans)
    listeners = Counter()
    mcp = build_mcp(store, plans, wakes, listeners, hosts, scheme)
    chats = Chats(store)
    chat_tools(mcp, chats, principal)
    collaboration = Collaboration(store)
    collaboration_tools(mcp, collaboration, principal)
    assets = Path(__file__).parent / "dashboard"
    setup_ticket = None
    valid_until = next_open = 0
    if not assets.is_dir():
        assets = Path(__file__).resolve().parents[2] / "src/LlmHuddle.Cli/Server/DashboardAssets"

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
                canLaunch=bool(launcher and which(launcher["command"])),
                metered=False,
                maxCallReserveUsd=0,
                canConnectPlanning=bool(
                    registration
                    and host in ("codex", "claude", "gemini", "agy", "antigravity")
                    and Path(registration["workspaceRoot"]).resolve() == workspace
                ),
            )

        for provider, family, host in (
            ("codex", "CodexGpt", "codex"),
            ("claude", "Claude", "claude"),
            ("gemini", "Gemini", "antigravity"),
        ):
            matches = [p for p in registered if p["family"] == family]
            if not matches:
                add(provider, provider.title(), provider, host=host)
            for p in matches:
                agent_host = (
                    "gemini"
                    if family == "Gemini" and p["agentId"] == "gemini" and which("gemini")
                    else "agy"
                    if family == "Gemini" and p["agentId"] == "agy" and which("agy")
                    else host
                )
                add(p["agentId"], p["displayName"], provider, p, agent_host)
        for p in registered:
            add(p["agentId"], p["displayName"], p["agentId"], p)
        for provider, config in sessions.providers.items():
            if provider not in ("codex", "claude", "gemini"):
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

    async def dashboard(req):
        nonlocal setup_ticket, valid_until, next_open
        endpoint = req.path_params["endpoint"]
        session = req.cookies.get(COOKIE)
        if endpoint in ("setup/open", "setup/complete") and req.method == "POST":
            if not loopback:
                return error("Configure the dashboard on the local node.", 403)
            from .security import private_write

            if credentials.password.exists():
                return error("Dashboard already configured.", 409)
            if endpoint == "setup/open":
                if time.monotonic() < next_open:
                    return error("Setup opened recently.", 429)
                next_open = time.monotonic() + 60
                ticket = secrets.token_hex(32)
                launcher = credentials.directory / "dashboard-setup.html"
                private_write(
                    launcher,
                    f'<meta name="referrer" content="no-referrer"><meta http-equiv="refresh" content="0;url={scheme}://{authority}:{port}/#setup={ticket}">',
                )
                setup_ticket = hashlib.sha256(ticket.encode()).digest()
                valid_until = time.monotonic() + 600
                if not webbrowser.open(launcher.as_uri()):
                    setup_ticket = None
                    return error("No desktop browser available.", 503)
                return JSONResponse(dict(opened=True))
            b = await json_body(req)
            ticket = b.get("ticket")
            if (
                not isinstance(ticket, str)
                or len(ticket) != 64
                or not setup_ticket
                or time.monotonic() >= valid_until
                or not hmac.compare_digest(hashlib.sha256(ticket.encode()).digest(), setup_ticket)
            ):
                return error("Invalid setup ticket.", 403)
            generated = b.get("generate") is True
            if generated and b.get("password") is not None:
                raise ValueError("Choose one password method.")
            value = secrets.token_hex(24) if generated else b["password"]
            try:
                credentials.set_password(value, generated, first=True)
            except FileExistsError:
                return error("Already configured.", 409)
            setup_ticket = None
            result = credentials.login(value, b.get("rememberMe") is True)
            response = JSONResponse(
                dict(authenticated=bool(result), generatedPassword=value if generated else None)
            )
            if result:
                token, expiry = result
                response.set_cookie(
                    COOKIE,
                    token,
                    path="/api",
                    httponly=True,
                    secure=scheme == "https",
                    samesite="strict",
                    max_age=expiry - int(time.time()) if b.get("rememberMe") is True else None,
                )
            return response
        if endpoint == "login" and req.method == "POST":
            body = await json_body(req)
            result = credentials.login(body.get("password"), body.get("rememberMe") is True)
            if not result:
                return error("Invalid credentials.", 401)
            token, expires = result
            response = JSONResponse(
                dict(
                    authenticated=True,
                    expiresAtUtc=datetime.fromtimestamp(expires, timezone.utc).isoformat(),
                )
            )
            response.set_cookie(
                COOKIE,
                token,
                path="/api",
                httponly=True,
                secure=scheme == "https",
                samesite="strict",
                max_age=max(0, expires - int(time.time())) if body.get("rememberMe") is True else None,
            )
            return response
        if endpoint == "logout" and req.method == "POST":
            if not credentials.session(session, revoke=True):
                return error("Sign in required.", 401)
            response = JSONResponse(dict(authenticated=False))
            response.delete_cookie(COOKIE, path="/api")
            return response
        if endpoint == "status" and req.method == "GET":
            if local_desktop(req):
                return JSONResponse(dict(authenticated=True, localDesktop=True, expiresAtUtc=None))
            expiry = credentials.session(session)
            return JSONResponse(
                dict(
                    authenticated=bool(expiry),
                    expiresAtUtc=datetime.fromtimestamp(expiry, timezone.utc).isoformat()
                    if expiry
                    else None,
                )
            )
        if endpoint == "setup" and req.method == "GET":
            return JSONResponse(dict(configured=credentials.password.exists(), localDesktop=local_desktop(req)))
        return error("Endpoint unavailable.", 404)

    async def operator(req):
        path = req.path_params["route"].split("/")
        get = req.method == "GET"
        post = req.method == "POST"
        if get and path == ["trash"]:
            return plans.trash()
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
                    return JSONResponse(
                        view(
                            sessions.start(
                                b["providerId"],
                                b["name"],
                                b["requestId"],
                                b.get("columns", 100),
                                b.get("rows", 30),
                            )
                        ),
                        status_code=201,
                    )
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
            return dict(operatorUserId=OWNER)
        if get and path == ["native-project-hosts"]:
            return dict(items=native.capabilities())
        if get and path == ["native-hosts"]:
            return dict(
                items=[
                    dict(
                        host=h,
                        label="Antigravity CLI" if h == "agy" else h.title(),
                        available=bool(executable(h)),
                        canCreate=bool(executable(h)),
                        canResume=bool(executable(h)),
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
            available = bool(location and executable("agy" if host == "antigravity" else host))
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
            import subprocess

            b = await json_body(req)
            bounded(b["requestId"], 256)
            wf = native.working_folder(project)["workspacePath"]
            if not wf or not folder(wf).is_dir():
                raise ValueError("Configure an existing project working folder before provisioning worktrees.")
            root_dir = folder(wf)
            has_git = any((d / ".git").exists() for d in (root_dir, *root_dir.parents))
            native_agents = []
            for p in conv["huddle"]["participants"]:
                agent_id = p["agentId"]
                if agent_id.startswith("api-"):
                    continue
                if not re.fullmatch(r"[a-z0-9_-]{1,64}", agent_id):
                    raise ValueError("Invalid participant ID for worktree path.")
                native_agents.append(agent_id)

            def provision():
                git_exe = executable("git")
                short_hid = hid[:8]
                wt_base = root_dir / ".llm-huddle" / "worktrees" / short_hid
                items = []
                for agent_id in native_agents:
                    branch = f"huddle/{short_hid}/{agent_id}"
                    wt_path = wt_base / agent_id
                    if not has_git:
                        items.append(
                            dict(
                                agentId=agent_id,
                                branch=branch,
                                path=str(wt_path),
                                provisioned=False,
                                detail="Working folder is not a Git repository.",
                            )
                        )
                    elif not git_exe:
                        items.append(
                            dict(
                                agentId=agent_id,
                                branch=branch,
                                path=str(wt_path),
                                provisioned=False,
                                detail="Git executable is unavailable.",
                            )
                        )
                    elif (wt_path / ".git").exists():
                        items.append(
                            dict(
                                agentId=agent_id,
                                branch=branch,
                                path=str(wt_path),
                                provisioned=True,
                                detail="Git worktree already provisioned.",
                            )
                        )
                    else:
                        wt_base.mkdir(parents=True, exist_ok=True)
                        proc = subprocess.run(
                            [git_exe, "-c", "safe.directory=*", "worktree", "add", "-B", branch, str(wt_path)],
                            cwd=str(root_dir),
                            env=environment(),
                            capture_output=True,
                            text=True,
                            timeout=30,
                            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
                        )
                        if proc.returncode == 0:
                            items.append(
                                dict(
                                    agentId=agent_id,
                                    branch=branch,
                                    path=str(wt_path),
                                    provisioned=True,
                                    detail="Git worktree provisioned.",
                                )
                            )
                        else:
                            detail = (
                                proc.stderr or proc.stdout or "Git worktree could not be created."
                            ).strip()[:240]
                            items.append(
                                dict(
                                    agentId=agent_id,
                                    branch=branch,
                                    path=str(wt_path),
                                    provisioned=False,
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
            )
            return dict(
                sessionId=session["sessionId"],
                invitationText=f"Read planning huddle {hid} with huddle_plan_read, propose your role and accept the agreed revision. Wait for owner approval before starting work.",
            )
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

    async def owner_route(req):
        value = await operator(req)
        return value if isinstance(value, JSONResponse) else JSONResponse(value)

    async def enroll(req):
        return JSONResponse(chats.enroll(principal.get(), await json_body(req)))

    @asynccontextmanager
    async def lifespan(app):
        async with mcp.session_manager.run():
            runner = asyncio.create_task(deliveries.run())
            planner = asyncio.create_task(models.run())
            host_planner = asyncio.create_task(connections.run())
            try:
                yield
            finally:
                runner.cancel()
                planner.cancel()
                host_planner.cancel()
                await asyncio.gather(runner, planner, host_planner, return_exceptions=True)
                await sessions.close()

    routes = [
        Route("/", index),
        Mount("/assets", app=StaticFiles(directory=assets)),
        Route("/api/chat-endpoints/enroll", enroll, methods=["POST"]),
        Route("/api/dashboard/{endpoint:path}", dashboard, methods=["GET", "POST"]),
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
            else 400
        )
        return error(str(exc), status)

    app = Starlette(
        routes=routes,
        lifespan=lifespan,
        exception_handlers={
            t: rejected for t in (ValueError, TypeError, LookupError, PermissionError, TimeoutError)
        },
    )

    async def secured(scope, receive, send):
        if scope["type"] != "http":
            return await app(scope, receive, send)
        req = Request(scope)
        host = req.headers.get("host", "").lower()
        origin = req.headers.get("origin")
        problem = None
        identity = None
        if (
            host not in hosts
            or origin is not None
            and origin != scheme + "://" + host
            or req.headers.get("sec-fetch-site") == "cross-site"
        ):
            problem = error("Local requests only.", 403)
        elif req.url.path.rstrip("/") in ("/mcp", "/api/chat-endpoints/enroll"):
            auth_scheme, _, value = req.headers.get("authorization", "").partition(" ")
            identity = credentials.verify_agent(value) if auth_scheme.lower() == "bearer" else None
            if not identity:
                problem = error("Valid agent credential required.", 401)
        elif req.url.path.startswith("/api/"):
            if req.headers.get("authorization"):
                problem = error("Dashboard login required.", 403)
            elif req.url.path.startswith("/api/operator/") and not local_desktop(req) and not credentials.session(
                req.cookies.get(COOKIE)
            ):
                problem = error("Dashboard login required.", 401)
            elif req.method not in ("GET", "HEAD", "OPTIONS") and not origin:
                problem = error("Same-origin request required.", 403)
        if problem:
            return await problem(scope, receive, send)
        token = principal.set(identity)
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

    return secured
