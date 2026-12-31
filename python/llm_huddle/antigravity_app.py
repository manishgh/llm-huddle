"""Antigravity through its app, without its command-line tool.

Huddle adds one MCP server and one helper per project to Antigravity's own settings. The helper runs inside the app and
hands Huddle's messages to its chats, and the agent answers with a Huddle tool."""

from contextlib import closing, suppress
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import sys
import threading
import time
from uuid import UUID, uuid4

from .activity import TurnSteps
from .native import antigravity_home, antigravity_installed
from .storage import compact, now
from .turns import Result

SERVER, TASK_TOOL, ANSWER_TOOL = "huddle", "huddle_task", "huddle_answer"
# agentapi takes the message as an argument, and Windows allows about 32,000 characters for all of them.
DIRECT_LIMIT, START_WAIT, ANSWER_WAIT, PLANNING_WAIT = 20_000, 90, 900, 150
SCHEMA = """
CREATE TABLE IF NOT EXISTS antigravity_calls(id TEXT PRIMARY KEY,project TEXT NOT NULL,kind TEXT NOT NULL,native_id TEXT,folder TEXT NOT NULL,
    title TEXT NOT NULL,prompt TEXT NOT NULL,task TEXT,status TEXT NOT NULL,reply TEXT,detail TEXT,created INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS antigravity_helpers(project TEXT PRIMARY KEY,seen INTEGER NOT NULL);
"""


class Calls:
    """Messages for Antigravity. Each is handed over at most once."""

    def __init__(self, path):
        self.path = Path(path)
        with closing(sqlite3.connect(self.path)) as db:
            db.executescript(SCHEMA)
        if os.name != "nt":
            self.path.chmod(0o600)

    def run(self, sql, *values):
        with closing(sqlite3.connect(self.path, timeout=5)) as db, db:
            return db.execute(sql, values).rowcount

    def first(self, sql, *values):
        with closing(sqlite3.connect(self.path, timeout=5)) as db, db:
            db.row_factory = sqlite3.Row
            row = db.execute(sql, values).fetchall()
            return dict(row[0]) if row else None

    def queue(self, project, kind, native, folder, title, prompt, task):
        """`prompt` and `task` get the ID of the call, because the agent needs it to answer."""
        id, at = uuid4().hex, int(time.time())
        self.run("DELETE FROM antigravity_calls WHERE created<?", at - 7 * 86400)
        self.run(
            "INSERT INTO antigravity_calls VALUES(?,?,?,?,?,?,?,?,'queued',NULL,NULL,?)",
            id, project, kind, native, folder, title, prompt(id), task and task(id), at,
        )
        return id

    def task(self, id):
        row = self.first("SELECT task FROM antigravity_calls WHERE id=? AND status IN ('sending','sent')", id)
        return row and row["task"]

    def beat(self, project):
        self.run("INSERT OR REPLACE INTO antigravity_helpers VALUES(?,?)", project, int(time.time()))

    def helper_runs(self, project):
        row = self.first("SELECT seen FROM antigravity_helpers WHERE project=?", project)
        return bool(row) and time.time() - row["seen"] <= 20

    def take(self, project):
        return self.first(
            """UPDATE antigravity_calls SET status='sending' WHERE status='queued' AND id=(SELECT id FROM antigravity_calls
            WHERE project=? AND status='queued' ORDER BY created,rowid LIMIT 1) RETURNING *""",
            project,
        )

    def find(self, id):
        return self.first("SELECT * FROM antigravity_calls WHERE id=?", id)

    def sent(self, id, native):
        """The chat may answer before its ID is known, so an answer that is there stays."""
        self.run(
            """UPDATE antigravity_calls SET native_id=coalesce(?,native_id),
            status=CASE status WHEN 'sending' THEN 'sent' ELSE status END WHERE id=?""",
            native, id,
        )

    def fail(self, id, detail):
        self.run("UPDATE antigravity_calls SET status='failed',detail=? WHERE id=? AND status IN ('sending','sent')", detail, id)

    def answer(self, id, text):
        """False: nobody waits for this answer any more."""
        done = "UPDATE antigravity_calls SET status='answered',reply=? WHERE id=? AND status IN ('sending','sent')"
        return self.run(done, text, id) == 1

    def withdraw(self, id):
        """Stops waiting. True: the message was never handed over."""
        if self.run("UPDATE antigravity_calls SET status='withdrawn' WHERE id=? AND status='queued'", id):
            return True
        self.run("UPDATE antigravity_calls SET status='expired' WHERE id=? AND status IN ('sending','sent')", id)
        return False

    def planning_chat(self, project):
        row = self.first(
            """SELECT native_id FROM antigravity_calls WHERE project=? AND kind='planning' AND status='answered'
            AND native_id IS NOT NULL ORDER BY created DESC,rowid DESC LIMIT 1""",
            project,
        )
        return row and row["native_id"]


def helper_id(project, folder):
    """Antigravity shows this as the name of the project."""
    name = re.sub("[^a-z0-9]", "-", Path(folder).name.lower()).strip("-")[:40].rstrip("-")
    return f"huddle-{name or 'project'}-{project[:8]}"


def read(file):
    text = file.read_text(encoding="utf-8-sig") if file.is_file() else ""
    config = json.loads(text) if text.strip() else {}
    if not isinstance(config, dict):
        raise ValueError(file.name + " of Antigravity has an unknown format.")
    return config


def change(file, apply):
    """Keeps a copy of the file as it was, and gives up when Antigravity changed it in the meantime."""
    before = file.read_bytes() if file.is_file() else None
    try:
        config = read(file)
    except json.JSONDecodeError:
        raise ValueError(f"{file} cannot be read, so Huddle did not change it.") from None
    if not apply(config):
        return
    file.parent.mkdir(parents=True, exist_ok=True)
    if before is not None:
        stamp = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%S-%f")[:-3]
        file.with_name(f"{file.name}.before-huddle-{stamp}.bak").write_bytes(before)
    following = file.with_name(f"{file.name}.{uuid4().hex}.tmp")
    following.write_text(json.dumps(config, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    if (file.read_bytes() if file.is_file() else None) != before:
        following.unlink()
        raise ValueError("Antigravity changed its settings at the same moment. Try again.")
    following.replace(file)


def part(config, name):
    if not isinstance(config.get(name), dict):
        config[name] = {}
    return config[name]


def failed(problem):
    return Result(False, None, problem, None, False, None, problem)


def ending(call):
    return (
        f"\n\nWhen you are done, hand in your complete final answer with the tool {ANSWER_TOOL} of the MCP server"
        f' "{SERVER}", callId "{call}". Only what you hand in reaches the sender. Do it once.'
    )


class AntigravityApp:
    def __init__(self, store, url, log=None):
        self.store, self.url, self.log = store, url, log
        self.calls, self.lock = Calls(store.state / "antigravity-calls.db"), threading.Lock()

    @property
    def installed(self):
        return antigravity_installed()

    def program(self, *arguments):
        return dict(command=sys.executable, args=["-m", "llm_huddle", *arguments, "--workspace", str(self.store.workspace)])

    def add_project(self, project, folder):
        """What Antigravity needs before its agents can answer. What the owner turned off there stays off."""
        id, config = helper_id(project, folder), antigravity_home() / "config"
        entry = dict(
            self.program("connect", "--agent", "antigravity", "--url", self.url + "/mcp"), enabledTools=[TASK_TOOL, ANSWER_TOOL]
        )
        # Reading and answering only. For anything else, such as changing a file, Antigravity asks the owner.
        grants = [f"mcp({SERVER}/{TASK_TOOL})", f"mcp({SERVER}/{ANSWER_TOOL})", f"read_file({Path(folder).as_posix()})"]
        manifest = dict(
            display_name="Huddle: " + Path(folder).name,
            description="Brings messages of this LLM Huddle project into Antigravity chats.",
            **self.program("antigravity-helper", "--project", project),
            restart_policy="always",
            agent_permissions=dict(workspace_uris=[Path(folder).as_uri()], access_grants=grants),
        )

        def connect(settings):
            server = part(part(settings, "mcpServers"), SERVER)
            before = dict(server)
            server.update(entry)
            return server != before

        def enable(settings):
            sidecars = part(settings, "sidecars")
            return id not in sidecars and not sidecars.update({id: dict(enabled=True)})

        with self.lock:
            change(config / "mcp_config.json", connect)
            file = config / "sidecars" / id / "sidecar.json"
            text = json.dumps(manifest, indent=2, ensure_ascii=False)
            if not file.is_file() or file.read_text(encoding="utf-8") != text:
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_text(text, encoding="utf-8")
            change(config / "config.json", enable)

    def project_of(self, project, folder):
        """The project that Antigravity made for this helper."""
        with suppress(OSError, ValueError, AttributeError):
            found = read(antigravity_home() / "config/config.json").get("sidecars", {}).get(helper_id(project, folder), {})
            return found.get("projectId")

    def ask(self, project, kind, chat, folder, title, text, wait, stopped):
        """One message to a chat in the app, and the answer that its agent hands in."""
        try:
            self.add_project(project, folder)
        except OSError:
            return failed("Huddle could not write Antigravity's settings.")
        except ValueError as problem:
            return failed(str(problem))

        def whole(call):
            return text + ending(call)

        def pointer(call):
            return f'Read your task with the tool {TASK_TOOL} of the MCP server "{SERVER}", callId "{call}", and do it.'

        long = len(text) > DIRECT_LIMIT
        id = self.calls.queue(project, kind, chat, str(folder), title, pointer if long else whole, whole if long else None)
        started = time.monotonic()
        while True:
            time.sleep(0.4)
            if stopped():
                self.calls.withdraw(id)
                raise TimeoutError
            call, waited = self.calls.find(id), time.monotonic() - started
            status = call["status"] if call else "failed"
            # The answer can come before the helper knows the ID of a new chat.
            if status == "answered":
                if call["native_id"] or waited > wait:
                    return Result(True, call["native_id"], "Answered in the Antigravity app.", call["reply"], False, None, None)
            elif status == "failed":
                return failed(call["detail"] if call else "The message is no longer there.")
            elif status == "queued" and waited > START_WAIT and not self.calls.helper_runs(project):
                if self.calls.withdraw(id):
                    return failed(
                        "Antigravity did not pick up the message. Open Antigravity, or restart it if it is open, then send the"
                        " message again."
                    )
            elif waited > wait:
                if self.calls.withdraw(id):
                    return failed("Antigravity was busy. Send the message again.")
                return failed(
                    "Antigravity has not answered yet. Open its chat and check whether it waits for your permission, then send"
                    " the message again."
                )

    def binding(self, project):
        with self.store.transaction("native-destinations") as db:
            row = db.execute("SELECT value FROM host_project_bindings WHERE project=? AND host='antigravity'", (project,)).fetchone()
        return json.loads(row[0]) if row else None

    def answer(self, turn, stopped):
        """A turn of an agent, in place of a started command."""
        if not turn.native and turn.fork:
            return failed("Antigravity cannot copy a chat.")
        binding, text = self.binding(turn.project), turn.prompt
        folder = binding["WorkspacePath"] if binding else turn.folder
        if Path(folder).resolve() != Path(turn.folder).resolve():
            text = f"Work in the folder {turn.folder}.\n\n{text}"
        steps = self.log and TurnSteps(self.log, turn.project, turn.shown_in or turn.huddle, turn.agent, "agy")
        result = failed("The answer took too long or Huddle stopped. Send the message again.")
        try:
            result = self.ask(turn.project, "chat", turn.native, folder, "Huddle", text, ANSWER_WAIT, stopped)
        finally:
            if steps:
                steps.end(result.success, "Answered." if result.success else result.detail)
        if result.success and result.native and binding and not binding.get("DefaultThreadId"):
            self.link(binding, folder, result.native)
        return result

    def link(self, binding, folder, chat):
        native = self.project_of(binding["ProjectId"], folder)
        if native:
            binding.update(
                Status="confirmed", NativeProjectId=native, DefaultThreadId=chat, Detail="Antigravity project chat linked.",
                UpdatedAtUtc=now(),
            )
            with self.store.transaction("native-destinations") as db:
                db.execute(
                    "UPDATE host_project_bindings SET value=? WHERE id=? AND json_extract(value,'$.DefaultThreadId') IS NULL",
                    (compact(binding), binding["BindingId"]),
                )

    def plan(self, project, prompt, folder, stopped):
        """Planning questions go to one chat of the project."""
        text = prompt + "\n\nThis is a new question. Hand in the JSON object as your final answer."
        return self.ask(
            project, "planning", self.calls.planning_chat(project), folder, "Huddle planning", text, PLANNING_WAIT, stopped
        )


# The helper runs inside Antigravity, one for each project.


def chat_of(events, call):
    """Antigravity records every new chat with its first message, which holds the ID of the call."""
    for file in sorted(Path(events).glob("*.json"), reverse=True)[:50]:
        with suppress(OSError, ValueError, KeyError, TypeError):
            created = json.loads(file.read_text(encoding="utf-8"))["payload"]["newConversation"]
            if call in created["prompt"]:
                return str(UUID(created["conversationId"]))
    return None


def hand_over(calls, project, command, events, pause=0.5):
    from .antigravity import child_env, returned_id

    calls.beat(project)
    while call := calls.take(project):
        native = call["native_id"]
        arguments = ["send-message", native, call["prompt"]]
        if not native:
            arguments = ["new-conversation", "--title=" + call["title"], call["prompt"]]
        try:
            done = subprocess.run(
                [*command, *arguments], cwd=call["folder"], env=child_env(), stdin=subprocess.DEVNULL, capture_output=True, timeout=20,
                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
            )
        except (OSError, ValueError, subprocess.SubprocessError):
            calls.fail(call["id"], "Antigravity could not start the chat. Look in Antigravity before you send the message again.")
            continue
        if done.returncode:
            calls.fail(call["id"], "Antigravity did not accept the message. Check that you are signed in there.")
            continue
        chat = native or returned_id(done.stdout)
        for _ in range(20):
            chat = chat or chat_of(events, call["id"])
            if chat:
                break
            time.sleep(pause)
        calls.sent(call["id"], chat)
        calls.beat(project)


def run_helper(root, project):
    from .antigravity import agent_api

    data = os.environ.get("ANTIGRAVITY_EXECUTABLE_DATA_DIR")
    try:
        command = agent_api(root)
    except ValueError:
        command = None
    if not project or not data or not command:
        sys.exit("Antigravity starts this command itself, for each Huddle project that uses it.")
    calls = Calls(root / ".llm-huddle/antigravity-calls.db")
    with suppress(KeyboardInterrupt):
        while True:
            hand_over(calls, project, command, Path(data).parent / "events")
            time.sleep(1)
