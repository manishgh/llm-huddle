"""Owner-only PTYs with durable metadata and bounded, in-memory terminal output."""

import asyncio
from contextlib import suppress
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import shutil
from uuid import UUID, uuid4

from .native import environment, folder, host_of
from .remote import owner_environment
from .storage import Conflict, OWNER, bounded, compact, fingerprint, now

LIVE = {"Starting", "Running", "Stopping"}
PURPOSES = [
    "CodexChatNew",
    "CodexChatResume",
    "ClaudeChatNew",
    "ClaudeChatResume",
    "AntigravityProjectNew",
    "AntigravityChatNew",
    "AntigravityChatResume",
    "GeminiChatNew",
    "GeminiChatResume",
    "AgyChatNew",
    "AgyChatResume",
]


def dimensions(cols, rows):
    if type(cols) != int or type(rows) != int or not 20 <= cols <= 400 or not 5 <= rows <= 200:
        raise ValueError("Choose 20–400 columns and 5–200 rows.")


def view(info):
    return {
        k: v for k, v in info.items() if k not in ("processId", "ownerUserId", "workspace", "nativeChatId")
    }


class Sessions:
    # Terminal input can arrive per key press. Its request IDs only guard retries to a live process, so they stay in memory.
    REMEMBERED_INPUTS = 4096

    def __init__(self, store, observe=True):
        """`observe` is False while another process owns the terminals."""
        self.store = store
        self.inputs = {}
        config = store.state / "config.json"
        cfg = json.loads(config.read_text(encoding="utf-8-sig")) if config.exists() else {}
        providers = cfg.get(
            "managedCliProviders",
            [
                dict(providerId=h, displayName=("Antigravity CLI" if h == "agy" else h.title() + " CLI"), command=h, arguments=[])
                for h in ("claude", "codex", "gemini", "agy")
            ],
        )
        self.providers = {p["providerId"]: p for p in providers}
        self.live = {}
        self.history = {}
        with store.transaction("managed-sessions") as db:
            db.execute(
                "CREATE TABLE IF NOT EXISTS managed_sessions(session_id TEXT PRIMARY KEY,owner_id TEXT NOT NULL,payload_json TEXT NOT NULL)"
            )
            db.execute(
                "CREATE TABLE IF NOT EXISTS managed_session_events(sequence INTEGER PRIMARY KEY AUTOINCREMENT,session_id TEXT NOT NULL,kind TEXT NOT NULL,at_utc TEXT NOT NULL)"
            )
            db.execute(
                "CREATE TABLE IF NOT EXISTS managed_session_commands(request_key TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,session_id TEXT NOT NULL)"
            )
            for (raw,) in db.execute(
                "SELECT payload_json FROM managed_sessions WHERE owner_id=? AND ?", (OWNER, observe)
            ).fetchall():
                info = json.loads(raw)
                if info["state"] in LIVE:
                    info.update(state="Interrupted", exitedAtUtc=now(), processId=None)
                info["firstCursor"] = info["nextCursor"]
                self.history[info["sessionId"]] = info
                self.save(db, info, "server.observed")
            # Keep every launch record, so an old launch retry can never start a second process.
            # Older versions also stored each input here.
            db.execute(
                """DELETE FROM managed_session_commands WHERE rowid NOT IN
                (SELECT min(rowid) FROM managed_session_commands GROUP BY session_id)
                AND rowid NOT IN (SELECT rowid FROM managed_session_commands ORDER BY rowid DESC LIMIT 2000)"""
            )
        self.output = {}

    @staticmethod
    def save(db, info, kind):
        db.execute(
            "INSERT OR REPLACE INTO managed_sessions VALUES(?,?,?)",
            (info["sessionId"], OWNER, compact(info)),
        )
        db.execute(
            "INSERT INTO managed_session_events(session_id,kind,at_utc) VALUES(?,?,?)",
            (info["sessionId"], kind, now()),
        )

    def get(self, sid):
        if sid not in self.history:
            raise LookupError("Session unavailable.")
        return self.history[sid]

    def command(self, db, op, terms, request, sid=None):
        key = sha256((OWNER + "\n" + bounded(request, 256)).encode()).hexdigest()
        digest = fingerprint(dict(operation=op, terms=terms), include_null=True)
        row = db.execute(
            "SELECT fingerprint,session_id FROM managed_session_commands WHERE request_key=?", (key,)
        ).fetchone()
        if row:
            if row[0] != digest:
                raise Conflict("Request ID reused with different session terms.")
            return self.get(row[1])
        if sid:
            db.execute("INSERT INTO managed_session_commands VALUES(?,?,?)", (key, digest, sid))

    def agent_for(self, host, requested=None):
        """The requested agent, or the only registered agent of that CLI's family."""
        family = dict(codex="CodexGpt", claude="Claude", gemini="Gemini", agy="Gemini", antigravity="Gemini").get(host)
        remote = self.store.remote_agents()
        matches = [a["agentId"] for a in self.store.agents() if a["family"] == family and a["agentId"] not in remote]
        if not requested:
            # Gemini CLI and Antigravity share a family. An agent of the tool itself comes first.
            tool = "antigravity" if host == "agy" else host
            own = [id for id in matches if host_of(id, family) == tool] or matches
            return own[0] if len(own) == 1 else None
        agent = str(requested).strip().lower()
        if agent not in matches:
            raise ValueError("Choose a registered agent that uses this CLI.")
        return agent

    def native(self, host, mode, workspace, native_id, name, request, agent=None, project=None):
        prefix = {
            "codex": "Codex",
            "claude": "Claude",
            "antigravity": "Antigravity",
            "gemini": "Gemini",
            "agy": "Agy",
        }[host]
        purpose = prefix + (
            "ProjectNew" if mode == "project" else "ChatResume" if mode == "existing" else "ChatNew"
        )
        if purpose not in PURPOSES:
            raise ValueError("Unsupported native launch.")
        args = []
        setup = re.fullmatch(r"host-project-([0-9a-f]{32})", request)
        default_prompt = (f"Huddle setup {setup[1]}. " if setup else "") + (
            "This is the default Huddle project chat. Reply Ready and wait for an approved assignment.")
        if mode == "existing":
            native_id = str(UUID(native_id))
            args = (
                ["resume", native_id]
                if host == "codex"
                else ["--resume", native_id]
                if host in ("claude", "gemini")
                else ["--conversation=" + native_id]
            )
        elif mode == "project":
            args = ["--new-project", "--prompt-interactive", default_prompt]
        elif native_id:
            if host != "antigravity" or not re.fullmatch("[a-zA-Z0-9_-]{1,128}", native_id):
                raise ValueError("Invalid native project ID.")
            args = ["--project=" + native_id, "--prompt-interactive",
                    default_prompt if setup else "This is a new Huddle project chat. Reply Ready and wait for an approved assignment."]
        return self.start(host, name, request, native=(purpose, str(folder(workspace)), native_id, args), agent=agent, project=project)

    def start(self, host, name, request, cols=100, rows=30, native=None, agent=None, project=None, workspace=None, connection=None):
        """`connection` is the prepared command of an agent on another computer."""
        bounded(name, 100)
        dimensions(cols, rows)
        terms = dict(providerId=host, name=name, columns=cols, rows=rows)
        path, extra = self.store.workspace, []
        intent = None
        if native:
            purpose, path, intent, extra = native
            terms["nativeTerms"] = dict(purpose=PURPOSES.index(purpose), workspace=path, nativeId=intent)
        elif connection:
            terms["nativeTerms"] = dict(Command=connection["command"][0], Arguments=connection["command"][1:])
        elif workspace:
            path = str(folder(workspace))
            terms["nativeTerms"] = dict(workspace=path)
        provider = self.providers.get(host)
        if connection:
            program, *arguments = connection["command"]
            provider = dict(command=program, displayName=connection["displayName"], arguments=arguments)
        else:
            agent = self.agent_for(host, agent)
        if native and host in ("antigravity", "agy"):
            provider = dict(command="agy", displayName="Antigravity", arguments=[])
        with self.store.transaction("managed-sessions") as db:
            old = self.command(db, "start", terms, request)
            if old:
                if agent and old.get("agentId") not in (None, agent):
                    raise Conflict("Request ID already used for a terminal of another agent.")
                return old
            if not provider:
                raise ValueError("Choose a configured provider.")
            exe = shutil.which(provider["command"])
            if not exe or not Path(path).is_dir() or os.name == "nt" and Path(exe).suffix.lower() != ".exe":
                raise Conflict("The configured native executable or folder is unavailable.")
            if len(self.live) >= 8:
                raise Conflict("Eight terminals are already active.")
            resume = intent if native and purpose.endswith("Resume") else None
            if resume:
                for sid in self.live:
                    item = self.get(sid)
                    if (
                        item.get("nativeChatId") == resume
                        and item["providerId"] == host
                        and folder(item["workspace"]) == folder(str(path))
                    ):
                        self.command(db, "start", terms, request, sid)
                        return item
            sid = uuid4().hex
            info = dict(
                sessionId=sid,
                ownerUserId=OWNER,
                providerId=host,
                providerName=provider["displayName"],
                name=name,
                workspace=str(path),
                state="Starting",
                columns=cols,
                rows=rows,
                createdAtUtc=now(),
                firstCursor=0,
                nextCursor=0,
                nativeChatId=resume,
            )
            if agent:
                info["agentId"] = agent
            if project:
                info["projectId"] = bounded(project, 128)
            self.save(db, info, "session.launch_requested")
            self.command(db, "start", terms, request, sid)
        self.history[sid] = info
        try:
            if os.name == "nt":
                from winpty import PtyProcess as Terminal
            else:
                from ptyprocess import PtyProcessUnicode as Terminal
            allowed = owner_environment() if connection else environment()
            allowed.update(TERM="xterm-256color", COLORTERM="truecolor")
            if agent and not connection:
                allowed["LLM_HUDDLE_AGENT"] = agent
            proc = Terminal.spawn(
                [exe, *provider.get("arguments", []), *extra],
                cwd=str(path),
                env=allowed,
                dimensions=(rows, cols),
            )
            info.update(state="Running", processId=proc.pid)
            self.output[sid] = ""
            self.live[sid] = (proc, asyncio.create_task(self.pump(sid, proc)))
        except Exception:
            info.update(state="Failed", exitedAtUtc=now())
            with self.store.transaction("managed-sessions") as db:
                self.save(db, info, "session.launch_failed")
            raise Conflict("The terminal could not start.")
        with self.store.transaction("managed-sessions") as db:
            self.save(db, info, "session.started")
            for old in sorted(self.history.values(), key=lambda i: i["createdAtUtc"]):
                if len(self.history) <= 100:
                    break
                expired = old["sessionId"]
                if expired in self.live:
                    continue
                self.history.pop(expired)
                self.output.pop(expired, None)
                db.execute("DELETE FROM managed_sessions WHERE session_id=?", (expired,))
                db.execute("DELETE FROM managed_session_events WHERE session_id=?", (expired,))
                db.execute("DELETE FROM managed_session_commands WHERE session_id=?", (expired,))
        return info

    async def pump(self, sid, proc):
        info = self.get(sid)
        try:
            while True:
                data = await asyncio.to_thread(proc.read, 8192)
                if not data:
                    break
                self.output[sid] = (self.output[sid] + data)[-262144:]
                info["nextCursor"] += len(data)
                info["firstCursor"] = info["nextCursor"] - len(self.output[sid])
        except (EOFError, OSError, ValueError):
            pass
        finally:
            with suppress(Exception):
                await asyncio.to_thread(proc.close, True)
            info.update(
                state="Stopped" if info["state"] == "Stopping" else "Exited",
                processId=None,
                exitedAtUtc=now(),
                exitCode=proc.exitstatus,
            )
            with self.store.transaction("managed-sessions") as db:
                self.save(db, info, "session.exited")
            self.live.pop(sid, None)

    def read(self, sid, after, limit):
        i = self.get(sid)
        start = min(i["nextCursor"], max(i["firstCursor"], after))
        value = self.output.get(sid, "")[start - i["firstCursor"] : start - i["firstCursor"] + limit]
        return dict(
            sessionId=sid,
            text=value,
            firstCursor=i["firstCursor"],
            nextCursor=start + len(value),
            truncated=after < i["firstCursor"],
            hasMore=start + len(value) < i["nextCursor"],
            state=i["state"],
        )

    async def act(self, sid, op, b):
        info = self.get(sid)
        proc, task = self.live.get(sid, (None, None))
        if op == "resize":
            cols, rows = b["columns"], b["rows"]
            dimensions(cols, rows)
            if not proc:
                raise Conflict("Terminal is closed.")
            proc.setwinsize(rows, cols)
            info.update(columns=cols, rows=rows)
        else:
            if op == "input":
                data = b["input"]
                if not isinstance(data, str) or not 1 <= len(data) <= 16384:
                    raise ValueError("Invalid terminal input.")
                request = bounded(b["requestId"], 256)
                digest = sha256((sid + "\n" + data).encode()).hexdigest()
                if request in self.inputs:
                    if self.inputs[request] != digest:
                        raise Conflict("Request ID reused with different session terms.")
                    return info
                if not proc:
                    raise Conflict("Terminal is closed.")
                self.inputs[request] = digest
                if len(self.inputs) > self.REMEMBERED_INPUTS:
                    self.inputs.pop(next(iter(self.inputs)))
                proc.write(data)
                return info
            terms = dict(sessionId=sid)
            with self.store.transaction("managed-sessions") as db:
                old = self.command(db, op, terms, b["requestId"])
                if old:
                    return old
                self.command(db, op, terms, b["requestId"], sid)
            if proc:
                info["state"] = "Stopping"
                with suppress(OSError):  # It may have ended a moment ago.
                    await asyncio.to_thread(proc.terminate, True)
                await asyncio.wait_for(asyncio.shield(task), 10)
        with self.store.transaction("managed-sessions") as db:
            self.save(db, info, "session." + op)
        return info

    async def close(self):
        for sid, (proc, task) in list(self.live.items()):
            self.get(sid)["state"] = "Stopping"
            with suppress(Exception):
                await asyncio.to_thread(proc.terminate, True)
            with suppress(TimeoutError):
                await asyncio.wait_for(asyncio.shield(task), 5)
