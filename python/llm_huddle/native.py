"""Native project receipts and Codex app-server project/chat management."""

import asyncio
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
from contextlib import asynccontextmanager, closing
import subprocess
from uuid import UUID, uuid4

from .storage import Conflict, compact, fingerprint, now
from .antigravity_projects import desktop_default, existing_project


def executable(name):
    if os.name == "nt":
        found = shutil.which(name + ".exe")
        if found and Path(found).is_absolute():
            return found
        profile = Path.home()
        local = Path(os.environ.get("LOCALAPPDATA") or (profile / "AppData/Local"))
        candidates = [
            profile / ".local/bin" / f"{name}.exe",
            local / "Microsoft/WinGet/Links" / f"{name}.exe",
        ]
        if name.lower() == "codex":
            candidates.extend(
                [
                    profile / ".codex/plugins/.plugin-appserver/codex.exe",
                    profile / ".codex/.sandbox-bin/codex.exe",
                ]
            )
        if name.lower() == "claude":
            # The Claude app brings its own claude command: claude_ID/claude-code/VERSION/BUILD/claude.exe.
            copies = local.glob("Claude-Data/*/claude-code/*/*/claude.exe")
            candidates.extend(
                sorted(
                    (c for c in copies if re.fullmatch(r"\d+(\.\d+)+", c.parents[1].name)),
                    key=lambda c: tuple(map(int, c.parents[1].name.split("."))),
                    reverse=True,
                )
            )
        for c in candidates:
            if c.is_file():
                return str(c.resolve())
        return None
    result = shutil.which(name)
    return result if result and Path(result).is_absolute() else None


def detect_host_surfaces(host, cmd):
    profile = Path.home()
    cli = bool(executable(cmd) or shutil.which(cmd))
    desktop = False
    if os.name == "nt":
        app_data = Path(os.environ.get("APPDATA") or (profile / "AppData/Roaming"))
        local = Path(os.environ.get("LOCALAPPDATA") or (profile / "AppData/Local"))
        win_apps = local / "Microsoft/WindowsApps"
        packages = local / "Packages"
        for ext in (".cmd", ".exe", ".bat"):
            if (app_data / "npm" / f"{cmd}{ext}").is_file() or (profile / ".local/bin" / f"{cmd}{ext}").is_file():
                cli = True
        if host == "antigravity":
            desktop = (local / "Programs/Antigravity/Antigravity.exe").is_file() or (
                local / "Programs/antigravity/Antigravity.exe"
            ).is_file()
        elif host == "codex":
            desktop = (
                (win_apps / "chatgpt-desktop.exe").is_file()
                or (win_apps / "Codex.exe").is_file()
                or (profile / ".codex/.codex-global-state.sqlite").is_file()
                or (packages.is_dir() and any(packages.glob("OpenAI.*")))
            )
        elif host == "claude":
            desktop = (
                (win_apps / "claude-desktop.exe").is_file()
                or (local / "AnthropicClaude/claude.exe").is_file()
                or (local / "Programs/Claude/Claude.exe").is_file()
                or (packages.is_dir() and any(packages.glob("Claude_*")))
            )
        elif host == "cursor":
            desktop = (local / "Programs/cursor/Cursor.exe").is_file()
            cli = cli or (local / "Programs/cursor/resources/app/bin/cursor.cmd").is_file()
        elif host == "ollama":
            desktop = (local / "Programs/Ollama/ollama app.exe").is_file()
    else:
        for extra_dir in (profile / ".local/bin", profile / ".npm-global/bin"):
            if (extra_dir / cmd).is_file():
                cli = True
        if host == "antigravity":
            desktop = Path("/Applications/Antigravity.app").exists() or Path("/opt/Antigravity/antigravity").is_file()
        elif host == "codex":
            desktop = Path("/Applications/ChatGPT.app").exists() or Path("/Applications/Codex.app").exists()
        elif host == "claude":
            desktop = Path("/Applications/Claude.app").exists()
        elif host == "cursor":
            desktop = Path("/Applications/Cursor.app").exists()
        elif host == "ollama":
            desktop = Path("/Applications/Ollama.app").exists()
    summary = (
        "Desktop & CLI"
        if desktop and cli
        else "Desktop app"
        if desktop
        else "CLI installed"
        if cli
        else "Via MCP"
    )
    return desktop, cli, summary


def antigravity_home():
    return Path(os.environ.get("GEMINI_CONFIG_DIR") or Path.home() / ".gemini")


def antigravity_installed():
    """The app is there and was opened at least once."""
    return antigravity_home().is_dir() and detect_host_surfaces("antigravity", "agy")[0]


def can_start(host):
    """Whether Huddle can give this tool a task: through its command, or through the app for Antigravity."""
    return bool(executable(host)) or host == "agy" and antigravity_installed()


def environment():
    keys = "PATH SYSTEMROOT WINDIR COMSPEC PATHEXT TEMP TMP TMPDIR HOME USERPROFILE APPDATA LOCALAPPDATA XDG_CONFIG_HOME XDG_DATA_HOME XDG_CACHE_HOME LANG LC_ALL LC_CTYPE USER LOGNAME CODEX_HOME CLAUDE_CONFIG_DIR GEMINI_CLI_HOME GEMINI_CONFIG_DIR".split()
    return {k: v for k, v in os.environ.items() if k.upper() in keys}


def public(record):
    return {k[0].lower() + k[1:]: v for k, v in record.items()}


def folder(value):
    if (
        not isinstance(value, str)
        or not value
        or len(value) > 4096
        or any(ord(c) < 32 for c in value)
        or value.startswith(("//", "\\\\"))
    ):
        raise ValueError("Choose an absolute local folder.")
    path = Path(value)
    if not path.is_absolute():
        raise ValueError("Choose an absolute local folder.")
    return path.resolve()


def desktop_members(workspace):
    home = Path(os.environ.get("CODEX_HOME") or Path.home()/".codex").resolve()
    uri = (home/".codex-global-state.sqlite").as_uri()+"?mode=ro"
    sql = """SELECT root.value,a.key,mapping.value
             FROM settings projects, json_each(projects.value) p, json_each(p.value,'$.rootPaths') root,
                  settings assignments, json_each(assignments.value) a,
                  settings mappings, json_each(mappings.value) host, json_each(host.value) mapping
             WHERE projects.scope='global' AND projects.key='local-projects'
               AND assignments.scope='global' AND assignments.key='thread-project-assignments'
               AND mappings.scope='global' AND mappings.key='app-server-project-id-by-legacy-project-id-by-host'
               AND host.key=? AND mapping.key=p.key
               AND json_extract(a.value,'$.projectKind')='local' AND json_extract(a.value,'$.projectId')=p.key"""
    try:
        with closing(sqlite3.connect(uri, uri=True)) as db:
            return {chat:project for root,chat,project in db.execute(sql,("local:"+str(home),))
                    if Path(root)==Path(workspace)}
    except sqlite3.Error as exc:
        raise Conflict("Could not read the Codex Desktop project index.") from exc


def host_of(agent, family):
    """The tool of an agent. Gemini CLI and Antigravity use the same models, so only the name tells them apart."""
    if family == "Gemini":
        return "gemini" if agent == "gemini" or agent.startswith("gemini-") else "antigravity"
    return {"CodexGpt": "codex", "Claude": "claude"}.get(family)


def command_of(host):
    """The name of the command that answers for this tool."""
    return "agy" if host == "antigravity" else host


@asynccontextmanager
async def codex_connection(directory):
    """Codex's own interface for projects and chats. Nothing here starts a model turn, so it uses no tokens."""
    process = await asyncio.create_subprocess_exec(
        executable("codex"),
        "app-server",
        "--stdio",
        cwd=directory,
        stdin=asyncio.subprocess.PIPE,
        stdout=asyncio.subprocess.PIPE,
        stderr=asyncio.subprocess.DEVNULL,
        limit=1024 * 1024,
        env=environment(),
        creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
    )
    seq = 0

    async def write(obj):
        process.stdin.write((compact(obj) + "\n").encode())
        await process.stdin.drain()

    async def call(method, **params):
        nonlocal seq
        seq += 1
        await write(dict(id=seq, method=method, params=params))
        while line := await process.stdout.readline():
            reply = json.loads(line)
            if reply.get("id") == seq:
                if "error" in reply:
                    raise Conflict(f"Codex rejected {method}.")
                return reply["result"]
        raise OSError("Codex closed the connection.")

    try:
        await call(
            "initialize",
            clientInfo=dict(name="llm_huddle", version="1"),
            capabilities=dict(experimentalApi=True),
        )
        await write(dict(method="initialized"))
        yield call
    finally:
        process.stdin.close()
        if process.returncode is None:
            try:
                await asyncio.wait_for(process.wait(), 1)
            except TimeoutError:
                process.kill()
                await process.wait()


async def codex_project(binding, name):
    async with asyncio.timeout(20), codex_connection(binding["WorkspacePath"]) as call:
        if binding["Kind"] == "desktop":
            chat_id = binding.get("DefaultThreadId")
            members = desktop_members(binding["WorkspacePath"])
            if not chat_id:
                marker = "Huddle setup " + binding["BindingId"] + "."
                for member in members:
                    item = (await call("thread/read",threadId=member,includeTurns=False))["thread"]
                    if not (item.get("preview") or "").startswith(marker):
                        continue
                    if chat_id:
                        raise Conflict("Several chats contain this setup message. Select a unique default chat.")
                    chat_id = member
            if not chat_id:
                raise Conflict("Send the prefilled message in Codex, then link the chat.")
            chat = (await call("thread/read", threadId=chat_id, includeTurns=False))["thread"]
            assigned = members.get(chat_id)
            if chat["id"] != chat_id or not assigned:
                raise Conflict("Move the chat into the project in Codex, then link it again.")
            project = (await call("project/read", projectId=assigned))["project"]
            if project["id"] != assigned or not any(
                folder(root["path"]) == folder(binding["WorkspacePath"]) for root in project["roots"]
            ):
                raise Conflict("The selected Codex project uses a different folder.")
            if chat.get("projectId") != assigned:
                moved = (await call("thread/metadata/update", threadId=chat_id,projectId=assigned))["thread"]
                if moved.get("id") != chat_id or moved.get("projectId") != assigned:
                    raise Conflict("Codex did not confirm the project assignment.")
            if not binding.get("DefaultThreadId"):
                await call("thread/name/set", threadId=chat_id, name=name)
            binding.update(DefaultThreadId=chat_id, NativeProjectId=assigned)
            return
        selected = binding.get("SelectedThreadId")
        if selected:
            chat = (await call("thread/read", threadId=selected, includeTurns=False))["thread"]
            if str(UUID(chat["id"])) != selected:
                raise Conflict("Codex returned a different chat.")
            binding["DefaultThreadId"] = selected
            if binding["Kind"] == "existing":
                return
        project = (
            await call(
                "project/create",
                name=name,
                roots=[dict(path=binding["WorkspacePath"])],
                idempotencyKey=binding["BindingId"],
            )
        )["project"]["id"]
        if not isinstance(project, str) or not project:
            raise Conflict("Codex did not return a project.")
        binding["NativeProjectId"] = project
        if selected:
            chat = (await call("thread/metadata/update", threadId=selected, projectId=project))[
                "thread"
            ]
            if str(UUID(chat["id"])) != selected or chat.get("projectId") != project:
                raise Conflict("Codex did not confirm the requested move.")
        else:
            chat = (
                await call(
                    "thread/start", cwd=binding["WorkspacePath"], projectId=project, ephemeral=False
                )
            )["thread"]
            if chat.get("projectId") != project:
                raise Conflict("Codex did not confirm the chat's project.")
            binding["DefaultThreadId"] = str(UUID(chat["id"]))
            await call("thread/name/set", threadId=binding["DefaultThreadId"], name=name)


class NativeProjects:
    def __init__(self, store, sessions):
        self.store = store
        self.sessions = sessions
        self.app = None
        with store.transaction("native-destinations") as db:
            db.execute("""CREATE TABLE IF NOT EXISTS host_project_bindings(id TEXT PRIMARY KEY,project TEXT NOT NULL,host TEXT NOT NULL,
                fingerprint TEXT NOT NULL,claim TEXT NOT NULL,value TEXT NOT NULL,UNIQUE(project,host))""")
            db.execute(
                "CREATE TABLE IF NOT EXISTS host_project_requests(request TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,binding TEXT NOT NULL)"
            )
            db.execute(
                "CREATE TABLE IF NOT EXISTS project_working_folders(project TEXT PRIMARY KEY,workspace_path TEXT NOT NULL)"
            )

    def capabilities(self):
        items = []
        core = [
            ("antigravity", "Antigravity", "agy", "Google"),
            ("gemini", "Gemini CLI", "gemini", "Google"),
            ("codex", "ChatGPT / Codex", "codex", "OpenAI"),
            ("claude", "Claude / Claude CLI", "claude", "Anthropic"),
        ]
        for host, label, cmd, vendor in core:
            desktop, cli, summary = detect_host_surfaces(host, cmd)
            cli_exe = can_start(cmd)
            items.append(
                dict(
                    host=host,
                    label=label,
                    vendor=vendor,
                    available=desktop or cli,
                    desktopInstalled=desktop,
                    cliInstalled=cli,
                    surfaceSummary=summary,
                    desktopChatSetup=host == "codex" and cli_exe,
                    canCreateNativeProject=host in ("codex", "antigravity") and cli_exe,
                    canBindFolder=True,
                    detail="Connect to this project folder.",
                )
            )
        for host, label, cmd, vendor in (
            ("cursor", "Cursor", "cursor", "Cursor"),
            ("ollama", "Ollama", "ollama", "Local"),
        ):
            desktop, cli, summary = detect_host_surfaces(host, cmd)
            if desktop or cli:
                items.append(
                    dict(
                        host=host,
                        label=label,
                        vendor=vendor,
                        available=True,
                        desktopInstalled=desktop,
                        cliInstalled=cli,
                        surfaceSummary=summary,
                        desktopChatSetup=False,
                        canCreateNativeProject=False,
                        canBindFolder=True,
                        detail="Connect to this project folder.",
                    )
                )
        for provider_id, cfg in self.sessions.providers.items():
            if provider_id in ("codex", "claude", "gemini", "antigravity", "agy", "cursor", "ollama"):
                continue
            desktop, cli, summary = detect_host_surfaces(provider_id, cfg["command"])
            items.append(
                dict(
                    host=provider_id,
                    label=cfg["displayName"],
                    vendor="Custom",
                    available=desktop or cli,
                    desktopInstalled=desktop,
                    cliInstalled=cli,
                    surfaceSummary=summary,
                    desktopChatSetup=False,
                    canCreateNativeProject=False,
                    canBindFolder=True,
                    detail="Connect to this project folder.",
                )
            )
        return items

    def working_folder(self, project, body=None):
        with self.store.transaction("native-destinations") as db:
            if body is not None:
                value = body["workspacePath"]
                if not value:
                    db.execute("DELETE FROM project_working_folders WHERE project=?", (project,))
                else:
                    path = folder(value)
                    if body.get("createFolder") is True:
                        path.mkdir(exist_ok=True)
                    if not path.is_dir():
                        raise ValueError("Choose an existing folder.")
                    db.execute(
                        "INSERT OR REPLACE INTO project_working_folders VALUES(?,?)", (project, str(path))
                    )
            row = db.execute(
                "SELECT workspace_path FROM project_working_folders WHERE project=?", (project,)
            ).fetchone()
            return dict(workspacePath=row[0] if row else None)

    def bindings(self, project):
        with self.store.transaction("native-destinations") as db:
            bindings = [
                json.loads(r[0])
                for r in db.execute(
                    "SELECT value FROM host_project_bindings WHERE project=? ORDER BY host", (project,)
                )
            ]
        for b in bindings:
            if (b["Host"], b["Kind"], b["Status"]) != ("antigravity", "native", "opened"):
                continue
            match = desktop_default(b)
            if match:
                b.update(Status="confirmed", NativeProjectId=match[0], DefaultThreadId=match[1],
                         Detail="Antigravity project chat linked.", UpdatedAtUtc=now())
                with self.store.transaction("native-destinations") as db:
                    db.execute("UPDATE host_project_bindings SET value=? WHERE id=? AND json_extract(value,'$.Status')='opened'",
                               (compact(b), b["BindingId"]))
                    b.update(json.loads(db.execute("SELECT value FROM host_project_bindings WHERE id=?",
                                                   (b["BindingId"],)).fetchone()[0]))
        return [public(b) for b in bindings]

    async def upgrade(self, project):
        bound = next((b for b in self.bindings(project["projectId"]) if b["host"] == "codex"), None)
        if bound and (bound["kind"] == "desktop" or
                      (bound["kind"] in ("native","move") and bound.get("defaultThreadId"))):
            probe = dict(Kind="desktop", WorkspacePath=bound["workspacePath"], BindingId=bound["bindingId"],
                         DefaultThreadId=bound.get("defaultThreadId"))
            await codex_project(probe,project["name"])
            with self.store.transaction("native-destinations") as db:
                row = db.execute("SELECT value FROM host_project_bindings WHERE id=?", (bound["bindingId"],)).fetchone()
                current = json.loads(row[0])
                if current.get("DefaultThreadId") not in (None, probe["DefaultThreadId"]):
                    raise Conflict("Another default chat is already linked.")
                current.update(DefaultThreadId=probe["DefaultThreadId"], NativeProjectId=probe["NativeProjectId"],
                               Status="confirmed", Detail="Codex project chat linked.", UpdatedAtUtc=now())
                db.execute("UPDATE host_project_bindings SET value=? WHERE id=?", (compact(current), bound["bindingId"]))
                return public(current)
        with self.store.transaction("native-destinations") as db:
            row = db.execute(
                "SELECT value FROM host_project_bindings WHERE project=? AND host='codex'",
                (project["projectId"],),
            ).fetchone()
            if not row:
                raise Conflict("Bind a Codex folder first.")
            binding = json.loads(row[0])
            if binding.get("DefaultThreadId") or binding["Status"] not in ("opened", "folder-bound"):
                return public(binding)
            if not executable("codex"):
                raise Conflict("Install the Codex host first.")
            claim = uuid4().hex
            binding.update(
                Status="requested", UpdatedAtUtc=now(), Detail="Creating the Codex project and chat."
            )
            db.execute(
                "UPDATE host_project_bindings SET value=?,claim=? WHERE id=?",
                (compact(binding), claim, binding["BindingId"]),
            )
        try:
            await codex_project(binding, project["name"])
            binding.update(Status="confirmed", Detail="Codex project chat ready.")
        except (OSError, ValueError, KeyError, TypeError, RuntimeError, asyncio.IncompleteReadError):
            binding.update(Status="uncertain", Detail="Check the host for the project and chat.")
        binding["UpdatedAtUtc"] = now()
        with self.store.transaction("native-destinations") as db:
            db.execute(
                "UPDATE host_project_bindings SET value=? WHERE id=? AND claim=?",
                (compact(binding), binding["BindingId"], claim),
            )
        return public(binding)

    async def bind(self, project, host, body):
        mode, request = body["mode"], body["requestId"]
        UUID(request)
        allowed_hosts = {"codex", "antigravity", "claude", "gemini", "agy", "cursor", "ollama"} | set(
            self.sessions.providers
        )
        if host not in allowed_hosts or mode not in (
            "existing",
            "move",
            "native",
            "desktop",
            "folder",
        ):
            raise ValueError("Invalid host or mode.")
        if mode == "desktop" and host != "codex":
            raise ValueError("Desktop chat setup requires Codex.")
        selected = str(UUID(body["threadId"])) if mode in ("existing", "move") else None
        if not selected and body.get("threadId"):
            raise ValueError("Select an existing chat to link or move it.")
        project_id = project["projectId"]
        value = body.get("workspacePath") or self.working_folder(project_id)["workspacePath"]
        create = body.get("createFolder") is True
        if not value and mode == "existing":
            value = str(self.store.workspace)
        if not value and create:
            slug = re.sub("[^a-z0-9]", "-", project["name"].lower()).strip("-")[:48] or "project"
            value = str(self.store.workspace / (slug + "-" + project_id[:8]))
        path = folder(value)
        terms = dict(
            project=project_id,
            host=host,
            kind=mode,
            workspace=str(path).upper() if os.name == "nt" else str(path),
        )
        if create:
            terms["createFolder"] = True
        digest = fingerprint(terms) + ("|" + selected if selected else "")
        with self.store.transaction("native-destinations") as db:
            prior = db.execute(
                "SELECT fingerprint FROM host_project_requests WHERE request=?", (request,)
            ).fetchone()
            if prior and prior[0] != digest:
                raise Conflict("Request ID already used with different terms.")
            row = db.execute(
                "SELECT fingerprint,value FROM host_project_bindings WHERE project=? AND host=?",
                (project_id, host),
            ).fetchone()
            if row:
                if row[0] != digest:
                    raise Conflict("The host already has a different project binding.")
                b = json.loads(row[1])
                db.execute(
                    "INSERT OR IGNORE INTO host_project_requests VALUES(?,?,?)",
                    (request, digest, b["BindingId"]),
                )
                return public(b)
            if mode != "folder" and (
                host in ("claude", "gemini", "agy")
                or mode == "move"
                and host != "codex"
                or not can_start(command_of(host))
            ):
                raise Conflict("Native project creation requires an available host adapter.")
            if not path.is_dir() and not (create and path.parent.is_dir()):
                raise ValueError("Choose an existing folder or enable folder creation.")
            ts, claim = now(), uuid4().hex
            b = dict(
                BindingId=uuid4().hex,
                ProjectId=project_id,
                Host=host,
                Kind=mode,
                Status="requested",
                WorkspacePath=str(path),
                SelectedThreadId=selected,
                Detail="Host project creation requested.",
                CreatedAtUtc=ts,
                UpdatedAtUtc=ts,
            )
            db.execute(
                "INSERT INTO host_project_bindings VALUES(?,?,?,?,?,?)",
                (b["BindingId"], project_id, host, digest, claim, compact(b)),
            )
            db.execute("INSERT INTO host_project_requests VALUES(?,?,?)", (request, digest, b["BindingId"]))
        try:
            if create:
                path.mkdir(exist_ok=True)
            if mode == "folder":
                b.update(Status="folder-bound", Detail="Project folder linked.")
            elif mode == "desktop":
                b.update(Status="awaiting-chat", Detail="Open the project in Codex Desktop and send the prefilled first message.")
            elif host == "antigravity" and self.app and self.app.installed:
                self.app.add_project(project_id, str(path))
                if selected:
                    b.update(Status="confirmed", DefaultThreadId=selected, Detail="Antigravity chat linked.")
                else:
                    detail = "Antigravity adds the project by itself. Its chat appears with your first message."
                    b.update(Status="opened", Detail=detail)
            elif host == "antigravity":
                parent = None if selected else existing_project(path, project["name"])
                session = self.sessions.native(
                    host,
                    "existing" if selected else "new" if parent else "project",
                    str(path),
                    selected or parent,
                    ("Antigravity project · " + project["name"])[:100],
                    "host-project-" + b["BindingId"],
                )
                b.update(
                    Status="opened",
                    NativeProjectId=parent,
                    ManagedSessionId=session["sessionId"],
                    Detail=("Open the terminal to continue the selected chat." if selected else
                            "Antigravity CLI opened. Waiting for the default chat in Antigravity Desktop."),
                )
            else:
                await codex_project(b, project["name"])
                b.update(
                    Status="confirmed",
                    Detail="Codex chat linked." if mode == "existing" else "Codex project chat ready.",
                )
        except (OSError, ValueError, KeyError, TypeError, RuntimeError) as exc:
            detail = "Codex setup was interrupted. Check the project and chat in Codex."
            if host != "codex":
                detail = f"Check the host before retrying ({type(exc).__name__})."
            b.update(Status="uncertain", Detail=detail)
        b["UpdatedAtUtc"] = now()
        with self.store.transaction("native-destinations") as db:
            db.execute(
                "UPDATE host_project_bindings SET value=? WHERE id=? AND claim=?",
                (compact(b), b["BindingId"], claim),
            )
        return public(b)
