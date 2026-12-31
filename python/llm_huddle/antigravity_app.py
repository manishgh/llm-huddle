"""Antigravity through its app, without its command-line tool.

Huddle adds one MCP server and one helper per project to Antigravity's own settings. The helper runs inside the app and
hands Huddle's messages to its chats, and the agent answers with a Huddle tool."""

from contextlib import closing, suppress
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import shlex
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

SERVER, TASK_TOOL, ANSWER_TOOL, HOOK = "huddle", "huddle_task", "huddle_answer", "antigravity-rules-hook"
# agentapi takes the message as an argument, and Windows allows about 32,000 characters for all of them.
DIRECT_LIMIT, START_WAIT, ANSWER_WAIT, PLANNING_WAIT, HOOK_WAIT = 20_000, 90, 900, 150, 45
SCHEMA = """
CREATE TABLE IF NOT EXISTS antigravity_calls(id TEXT PRIMARY KEY,project TEXT NOT NULL,kind TEXT NOT NULL,native_id TEXT,folder TEXT NOT NULL,
    title TEXT NOT NULL,prompt TEXT NOT NULL,task TEXT,status TEXT NOT NULL,reply TEXT,detail TEXT,created INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS antigravity_rules(id TEXT PRIMARY KEY,text TEXT NOT NULL,sent INTEGER);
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

    def queue(self, project, kind, native, folder, title, prompt, rules, task):
        """`prompt` is what the chat shows, `rules` what the agent gets out of sight, and `task` both together, for an agent
        that has to ask for it. Each gets the ID of the call. Without rules the message says it all."""
        id, at = uuid4().hex, int(time.time())
        self.run("DELETE FROM antigravity_calls WHERE created<?", at - 7 * 86400)
        self.run("DELETE FROM antigravity_rules WHERE id NOT IN (SELECT id FROM antigravity_calls)")
        if rules:
            self.run("INSERT INTO antigravity_rules VALUES(?,?,NULL)", id, rules(id))
        self.run(
            "INSERT INTO antigravity_calls VALUES(?,?,?,?,?,?,?,?,'queued',NULL,NULL,?)",
            id, project, kind, native, folder, title, prompt(id), task(id), at,
        )
        return id

    def take_rules(self, id):
        row = self.first("DELETE FROM antigravity_rules WHERE id=? RETURNING text", id)
        return row and row["text"]

    def rules(self, chat, message, folders):
        """The rules for the message that a chat is about to answer. They are given once. Tells Huddle the ID of a new chat too.
        Antigravity does not count messages that Huddle sends to an existing chat, so only a new chat is known by its message."""
        with closing(sqlite3.connect(self.path, timeout=5)) as db:
            db.row_factory = sqlite3.Row
            calls = db.execute(
                """SELECT id,native_id,folder,prompt FROM antigravity_calls WHERE status IN ('sending','sent')
                AND id IN (SELECT id FROM antigravity_rules) ORDER BY created,rowid"""
            ).fetchall()
        for call in calls:
            if call["native_id"]:
                its = call["native_id"].lower() == chat.lower()
            else:
                same = [os.path.normcase(Path(f).resolve()) for f in folders]
                its = call["prompt"].split() == message.split() and os.path.normcase(Path(call["folder"]).resolve()) in same
            if its and (rules := self.take_rules(call["id"])):
                self.run("UPDATE antigravity_calls SET native_id=coalesce(native_id,?) WHERE id=?", chat, call["id"])
                return rules
        return None

    def unasked(self, project):
        """A message whose chat has not asked for its rules for a while. They are then no longer given out of sight."""
        call = self.first(
            """SELECT * FROM antigravity_calls WHERE project=? AND status='sent' AND native_id IS NOT NULL
            AND id IN (SELECT id FROM antigravity_rules WHERE sent<=?) ORDER BY created,rowid LIMIT 1""",
            project, int(time.time()) - HOOK_WAIT,
        )
        return call if call and self.take_rules(call["id"]) else None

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
        self.run("UPDATE antigravity_rules SET sent=? WHERE id=?", int(time.time()), id)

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
        f"When you are done, hand in your complete final answer with the tool {ANSWER_TOOL} of the MCP server"
        f' "{SERVER}", callId "{call}". Only what you hand in reaches the sender. Do it once.'
    )


def pointer(call):
    return f'Read your task with the tool {TASK_TOOL} of the MCP server "{SERVER}", callId "{call}", and do it.'


class AntigravityApp:
    def __init__(self, store, url, log=None):
        self.store, self.url, self.log = store, url, log
        self.calls, self.lock = Calls(store.state / "antigravity-calls.db"), threading.Lock()

    @property
    def installed(self):
        return antigravity_installed()

    def program(self, *arguments):
        return dict(command=sys.executable, args=["-m", "llm_huddle", *arguments, "--workspace", str(self.store.workspace)])

    def hook_command(self):
        """The program and its workspace, for a shell. cmd.exe drops the outer quotes of a line that has several, so there
        a small file holds the line."""
        line = [sys.executable, "-m", "llm_huddle", HOOK, "--workspace", str(self.store.workspace)]
        if os.name != "nt":
            return shlex.join(line)
        file = self.store.state / "antigravity-rules-hook.cmd"
        text = "@chcp 65001 >nul\r\n@" + subprocess.list2cmdline(line).replace("%", "%%") + "\r\n"
        if not file.is_file() or file.read_bytes() != text.encode():
            file.write_bytes(text.encode())
        return f'"{file}"'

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

        # The hook gives an agent Huddle's instructions, so its chat shows only the message itself.
        hook = dict(type="command", command=self.hook_command(), timeout=10)

        def listen(settings):
            own = part(settings, SERVER)
            return own.get("PreInvocation") != [hook] and not own.update(PreInvocation=[hook])

        def enable(settings):
            sidecars = part(settings, "sidecars")
            return id not in sidecars and not sidecars.update({id: dict(enabled=True)})

        with self.lock:
            change(config / "mcp_config.json", connect)
            change(config / "hooks.json", listen)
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

    def ask(self, project, kind, chat, folder, title, text, rules, wait, stopped):
        """One message to a chat in the app, and the answer that its agent hands in. Only the agent reads `rules`."""
        try:
            self.add_project(project, folder)
        except OSError:
            return failed("Huddle could not write Antigravity's settings.")
        except ValueError as problem:
            return failed(str(problem))

        def hidden(call):
            return (rules + "\n\n" + ending(call)).lstrip()

        long = len(text) > DIRECT_LIMIT
        id = self.calls.queue(
            project, kind, chat, str(folder), title,
            pointer if long else lambda call: text,
            None if long else pointer if len(rules) > DIRECT_LIMIT else hidden,
            lambda call: text + "\n\n" + hidden(call),
        )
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
        binding, rules = self.binding(turn.project), turn.rules or ""
        folder = binding["WorkspacePath"] if binding else turn.folder
        if Path(folder).resolve() != Path(turn.folder).resolve():
            rules = f"Work in the folder {turn.folder}.\n\n{rules}"
        steps = self.log and TurnSteps(self.log, turn.project, turn.shown_in or turn.huddle, turn.agent, "agy")
        result = failed("The answer took too long or Huddle stopped. Send the message again.")
        try:
            result = self.ask(turn.project, "chat", turn.native, folder, "Huddle", turn.prompt, rules, ANSWER_WAIT, stopped)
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
        rules = prompt + "\n\nThis is a new question. Hand in the JSON object as your final answer."
        return self.ask(
            project, "planning", self.calls.planning_chat(project), folder, "Huddle planning", "Planning question from LLM Huddle",
            rules, PLANNING_WAIT, stopped,
        )


# The helper runs inside Antigravity, one for each project.


def chat_of(events, message, since):
    """Antigravity records every new chat with its first message. An earlier chat can start with the same words."""
    for file in sorted(Path(events).glob("*.json"), reverse=True)[:50]:
        with suppress(OSError, ValueError, KeyError, TypeError):
            if file.stat().st_mtime < since - 1:
                continue
            created = json.loads(file.read_text(encoding="utf-8"))["payload"]["newConversation"]
            if created["prompt"] == message:
                return str(UUID(created["conversationId"]))
    return None


def hand_over(calls, project, command, events, pause=0.5):
    from .antigravity import child_env, returned_id

    def send(call, text):
        native = call["native_id"]
        arguments = ["send-message", native, text] if native else ["new-conversation", "--title=" + call["title"], text]
        return subprocess.run(
            [*command, *arguments], cwd=call["folder"], env=child_env(), stdin=subprocess.DEVNULL, capture_output=True, timeout=20,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
        )

    calls.beat(project)
    if late := calls.unasked(project):
        # The hook is off or not loaded yet. One short visible message replaces it.
        with suppress(OSError, ValueError, subprocess.SubprocessError):
            send(late, pointer(late["id"]))
    while call := calls.take(project):
        native, taken = call["native_id"], time.time()
        try:
            done = send(call, call["prompt"])
        except (OSError, ValueError, subprocess.SubprocessError):
            calls.fail(call["id"], "Antigravity could not start the chat. Look in Antigravity before you send the message again.")
            continue
        if done.returncode:
            calls.fail(call["id"], "Antigravity did not accept the message. Check that you are signed in there.")
            continue
        chat = native or returned_id(done.stdout)
        for _ in range(20):
            chat = chat or chat_of(events, call["prompt"], taken) or calls.find(call["id"])["native_id"]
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


def run_hook(root, source, output):
    """Antigravity runs this before each call of a model, in every chat. A chat that is about to answer Huddle gets its rules
    here, as a system message that is not part of the visible one. All other chats get nothing."""
    answer = {}
    # If this fails the chat goes on, and the helper notices that nobody asked for the rules.
    with suppress(OSError, ValueError, TypeError, AttributeError, sqlite3.Error):
        asked, file = json.loads(source.read()), root / ".llm-huddle/antigravity-calls.db"
        chat = asked["conversationId"] if "conversationId" in asked else ""
        # A helper of the agent, with a chat of its own, does not answer Huddle. Later calls belong to a message in work.
        if chat and (asked.get("rootConversationId") or chat) == chat and not asked.get("invocationNum") and file.is_file():
            rules = Calls(file).rules(chat, asked.get("lastUserInput") or "", asked.get("workspacePaths") or [])
            if rules:
                step = dict(systemMessage=rules, metadata=dict(source="llm-huddle"))
                answer = dict(injectSteps=[dict(systemMessage=step)])
    output.write(json.dumps(answer) + "\n")
