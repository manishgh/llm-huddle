"""What agents are doing right now, for the owner's Live tab. Kept in memory only and limited per thread."""

import threading
from uuid import uuid4

from .storage import now

PER_THREAD, THREADS = 400, 64
TEXT_LIMIT, COMMAND_LIMIT = 4000, 400


class ActivityLog:
    def __init__(self):
        self.lock = threading.Lock()
        self.threads = {}  # (project, huddle) -> dict of (agent, id) -> (version, entry), in order
        self.used = {}
        self.version = 0

    def set(self, project, huddle, entry):
        key = (project, huddle)
        with self.lock:
            self.version += 1
            if key not in self.threads:
                if len(self.threads) >= THREADS:
                    oldest = min(self.used, key=self.used.get)
                    del self.threads[oldest], self.used[oldest]
                self.threads[key] = {}
            thread, own = self.threads[key], (entry["agentId"], entry["id"])
            self.used[key] = self.version
            if own in thread:
                entry = dict(entry, atUtc=thread[own][1]["atUtc"])
            thread[own] = (self.version, entry)
            if len(thread) > PER_THREAD:
                del thread[next(iter(thread))]

    def read(self, project, huddle, after):
        with self.lock:
            thread = self.threads.get((project, huddle), {})
            return [e for version, e in thread.values() if version > after], self.version


def start_of(value, limit):
    value = value or ""
    return value if len(value) <= limit else value[:limit] + " …"


def end_of(value, limit):
    return value if len(value) <= limit else "… " + value[-limit:]


def text_of(data, *keys):
    if isinstance(data, dict):
        for key in keys:
            if isinstance(data.get(key), str):
                return data[key]
    return None


class TurnSteps:
    """Follows one turn of a command-line tool. A later entry with the same ID replaces the earlier one."""

    def __init__(self, log, project, huddle, agent, host, text="Working"):
        self.log, self.project, self.huddle, self.agent, self.host = log, project, huddle, agent, host
        self.turn = uuid4().hex[:12]
        self.open, self.said, self.steps, self.error = {}, "", 0, None
        self.begin = self.entry(self.turn, "turn", text, running=True)
        self.log.set(project, huddle, self.begin)

    def entry(self, id, kind, text, detail=None, running=False):
        return dict(
            agentId=self.agent, id=id, kind=kind, text=text, detail=detail, running=running, atUtc=now(), endedAtUtc=None
        )

    def put(self, entry):
        if entry["running"]:
            self.open[entry["id"]] = entry
        else:
            self.open.pop(entry["id"], None)
        self.log.set(self.project, self.huddle, entry)

    def end(self, success, text):
        for entry in list(self.open.values()):
            self.put(dict(entry, running=False, endedAtUtc=now()))
        self.log.set(
            self.project,
            self.huddle,
            dict(self.begin, running=False, text=text, kind="turn" if success else "error", endedAtUtc=now()),
        )

    def step(self, id=None):
        if id is None:
            self.steps += 1
            id = f"n{self.steps}"
        return f"{self.turn}:{id}"

    def say(self, kind, text, id=None):
        if isinstance(text, str) and text.strip():
            self.put(self.entry(id or self.step(), kind, end_of(text.strip(), TEXT_LIMIT)))

    def observe(self, e):
        if isinstance(e, dict):
            dict(codex=self.codex, agy=self.antigravity, gemini=self.gemini).get(self.host, self.claude)(e)

    def codex(self, e):
        kind = e.get("type")
        if kind in ("error", "turn.failed"):
            # Codex reports the same problem as an error and as the reason why the turn failed.
            text = text_of(e, "message") or text_of(e.get("error"), "message") or "The turn failed."
            if text != self.error:
                self.error = text
                self.say("error", text)
            return
        item = e.get("item")
        if kind not in ("item.started", "item.updated", "item.completed") or not isinstance(item, dict):
            return
        id, running = self.step(text_of(item, "id")), kind != "item.completed"

        def put(kind, text, detail=None):
            self.put(self.entry(id, kind, text, detail, running))

        what = item.get("type")
        if what in ("agent_message", "reasoning"):
            self.say("say" if what == "agent_message" else "think", item.get("text"), id)
        elif what == "error":
            self.say("error", item.get("message"), id)
        elif what == "command_execution":
            output, code = (text_of(item, "aggregated_output") or "").rstrip(), item.get("exit_code") or 0
            detail = end_of(output, TEXT_LIMIT) or None
            if code:
                detail = (detail + "\n" if detail else "") + f"Exit code {code}"
            put("run", start_of(text_of(item, "command"), COMMAND_LIMIT), detail)
        elif what == "file_change":
            changes = item.get("changes")
            paths = [text_of(c, "path") for c in changes[:12]] if isinstance(changes, list) else ["files"]
            put("edit", ", ".join(p for p in paths if p))
        elif what == "web_search":
            put("search", start_of(text_of(item, "query"), COMMAND_LIMIT))
        elif what == "mcp_tool_call":
            put("tool", f"{item.get('server')} · {item.get('tool')}")
        elif what == "todo_list" and isinstance(item.get("items"), list):
            put(
                "plan",
                "\n".join(
                    ("✓ " if t.get("completed") is True else "○ ") + (text_of(t, "text") or "")
                    for t in item["items"][:30]
                    if isinstance(t, dict)
                ),
            )

    def claude(self, e):
        message = e.get("message")
        content = message.get("content") if isinstance(message, dict) else None
        for block in content if isinstance(content, list) else []:
            if not isinstance(block, dict):
                continue
            kind = block.get("type")
            if kind == "text" and e.get("type") == "assistant":
                self.say("say", block.get("text"))
            elif kind == "thinking":
                self.say("think", block.get("thinking"))
            elif kind == "tool_use" and block.get("id"):
                self.tool(block["id"], block.get("name"), block.get("input"))
            elif kind == "tool_result" and block.get("tool_use_id"):
                output = block.get("content")
                if isinstance(output, list):
                    output = "\n".join(t for t in (text_of(b, "text") for b in output) if t is not None)
                self.result(block["tool_use_id"], output, block.get("is_error") is True)

    def gemini(self, e):
        kind = e.get("type")
        if kind == "message" and e.get("role") in ("assistant", "model"):
            partial = e.get("delta") is True
            if not partial or not self.said:
                self.said = ""
                self.steps += 1
            self.said = (self.said + (text_of(e, "content", "text") or ""))[:262144]
            self.say("say", self.said, self.step(f"say{self.steps}"))
            if not partial:
                self.said = ""
        elif kind == "tool_use" and e.get("tool_id"):
            self.said = ""
            self.tool(e["tool_id"], e.get("tool_name"), e.get("parameters"))
        elif kind == "tool_result" and e.get("tool_id"):
            self.said = ""
            self.result(e["tool_id"], e.get("output"), e.get("status") == "error")
        elif kind == "error":
            self.say("error", e.get("message"))

    def antigravity(self, e):
        if e.get("event") == "result":
            self.say("error", text_of(e.get("result"), "error"))
            return
        step = e.get("step_update")
        if e.get("event") != "step_update" or not isinstance(step, dict) or "step_index" not in step:
            return
        id, done = str(step["step_index"]), step.get("state") == "DONE"
        if step.get("step_type") == "agent_response":
            self.said = (self.said + (text_of(step, "text_delta") or ""))[:262144]
            self.say("say", self.said, self.step("say" + id))
            if done:
                self.said = ""
        elif step.get("step_type") == "tool":
            info = step.get("tool_info") if isinstance(step.get("tool_info"), dict) else {}
            if self.step(id) not in self.open:
                self.tool(id, step.get("tool_name"), info.get("parameters"))
            if done:
                failed = isinstance(info.get("error"), dict)
                self.result(id, text_of(info["error"], "message") if failed else text_of(info, "output"), failed)

    def tool(self, id, name, data):
        if name in ("Bash", "PowerShell", "run_shell_command", "run_command"):
            kind, text = "run", text_of(data, "command", "CommandLine")
        elif name in ("Edit", "Write", "MultiEdit", "NotebookEdit", "write_file", "replace"):
            kind, text = "edit", text_of(data, "file_path", "notebook_path", "path")
        elif name in ("WebSearch", "WebFetch", "google_web_search", "web_fetch"):
            kind, text = "search", text_of(data, "query", "url", "prompt")
        else:
            about = text_of(data, "file_path", "path", "absolute_path", "dir_path", "pattern", "description")
            kind, text = "tool", " · ".join(p for p in (name, about) if p)
        self.put(self.entry(self.step(id), kind, start_of(text or name, COMMAND_LIMIT), running=True))

    def result(self, id, output, failed):
        entry = self.open.get(self.step(id))
        if not entry:
            return
        # The content of a file that was only read says little and fills the pane.
        shown = output if (failed or entry["kind"] == "run") and isinstance(output, str) else ""
        detail = ("Failed. " if failed else "") + end_of(shown.rstrip(), TEXT_LIMIT) if shown.strip() else (
            "Failed." if failed else None
        )
        self.put(dict(entry, running=False, detail=detail, endedAtUtc=now()))
