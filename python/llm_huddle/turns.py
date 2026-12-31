"""One turn of an installed command-line tool: its arguments, its run, and the answer and usage it reports."""

from dataclasses import dataclass, replace
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import threading
from uuid import UUID, uuid4

from .native import environment, executable
from .remote import Progress, popen
from .storage import Conflict

REPLY_LIMIT = 8000
TURN_SECONDS = 900
IN_USE = "This chat is open in the Codex app. Close it there, then send the message again."
# Codex sends the definitions of every enabled feature with each request. A chat answer needs none of these.
UNUSED_IN_CHAT = (
    "apps plugins browser_use computer_use image_generation multi_agent goals tool_suggest"
    " skill_mcp_dependency_install workspace_dependencies"
).split()
CLAUDE_TOOLS = ",".join(
    "mcp__llm-huddle__" + tool
    for tool in (
        "huddle_plan_inbox huddle_plan_read huddle_plan_discuss huddle_plan_step huddle_plan_receipt huddle_plan_review"
        " huddle_plan_checkpoint huddle_blackboard_get huddle_blackboard_put"
    ).split()
)


def concrete_model(model):
    """Registrations without a concrete model leave the choice to the tool."""
    return bool(
        model
        and model.lower() not in ("fixture", "unknown", "default")
        and re.fullmatch(r"[A-Za-z0-9\-_.:]{1,128}", model)
    )


def shorten(reply, limit=REPLY_LIMIT):
    """Keep both ends of a long answer: requests to other agents usually come last."""
    if len(reply) <= limit:
        return reply
    mark = "\n\n[… shortened by Huddle …]\n\n"
    head = limit * 3 // 4
    return reply[:head] + mark + reply[len(reply) - (limit - head - len(mark)) :]


@dataclass
class Turn:
    """What to run. Without `through_input` the prompt goes on the command line, which only names the thread."""

    project: str
    huddle: str
    agent: str
    host: str
    folder: str
    prompt: str
    native: str | None = None
    fork: str | None = None
    edits: bool = False
    model: str | None = None
    chat: bool = False
    through_input: bool = True
    rules: str | None = None
    rules_file: str | None = None
    shown_in: str | None = None
    approve_progress: bool = False
    place: object = None  # Where it runs when that is another computer.
    worktree: tuple | None = None  # Its path and branch there.


@dataclass
class Result:
    success: bool
    native: str | None
    detail: str
    reply: str | None = None
    truncated: bool = False
    usage: dict | None = None
    problem: str | None = None
    session_lost: bool = False


def session_file(host, native):
    """The file in which Codex, Claude or Gemini keeps this chat."""
    if host == "gemini":
        root, pattern = Path(os.getenv("GEMINI_CONFIG_DIR") or Path.home() / ".gemini") / "tmp", "session-*.json*"
    elif host == "codex":
        root, pattern = Path(os.getenv("CODEX_HOME") or Path.home() / ".codex") / "sessions", f"*{native}*.jsonl"
    else:
        root, pattern = Path(os.getenv("CLAUDE_CONFIG_DIR") or Path.home() / ".claude") / "projects", f"{native}.jsonl"
    if not root.is_dir():
        return None
    for path in root.rglob(pattern):
        if host != "gemini":
            return path
        try:
            with path.open(encoding="utf-8", errors="replace") as stream:
                if native in stream.read(4096):
                    return path
        except OSError:
            continue
    return None


def arguments(t):
    """The tool's options, and the ID a new Claude chat was given."""
    host, instruction = t.host, None if t.through_input else t.prompt
    model = ["--model", t.model] if concrete_model(t.model) else []
    if host == "codex":
        args = ["exec", "--sandbox", "workspace-write" if t.edits else "read-only"]
        # Codex refuses to start outside a Git repository. Reading there is safe; editing still needs a repository.
        if not t.edits:
            args.append("--skip-git-repo-check")
        args += model
        if t.chat:
            for feature in UNUSED_IN_CHAT:
                args += ["-c", f"features.{feature}=false"]
        if t.approve_progress:
            args += ["-c", 'mcp_servers.llm-huddle.tools.huddle_plan_discuss.approval_mode="approve"']
        # Codex keeps these as a developer message, which its app does not show.
        if t.rules:
            args += ["-c", "developer_instructions=" + json.dumps(t.rules)]
        if t.native:
            args += ["resume", t.native]
        elif t.fork:
            args += ["fork", t.fork]
        return [*args, "--json", instruction or "-"], None
    if host == "agy":
        if t.fork and not t.native:
            raise ValueError("Antigravity cannot copy a chat.")
        args = ["--input-format", "stream-json", "--output-format", "stream-json"]
        args += ["--mode", "accept-edits" if t.edits else "plan", *model]
        return args + (["--conversation=" + t.native] if t.native else []), None
    created = None if t.native else str(uuid4())
    if host == "gemini":
        args = [*model, "--approval-mode", "auto_edit" if t.edits else "plan"]
        if t.native:
            args += ["--resume", t.native]
        elif t.fork:
            source = session_file("gemini", t.fork)
            if not source:
                raise ValueError("The linked chat no longer exists.")
            args, created = [*args, "--session-file", str(source)], None
        else:
            args += ["--session-id", created]
        args += ["--output-format", "stream-json"]
        return args + (["--prompt", instruction] if instruction else []), created
    args = ["--permission-mode", "acceptEdits" if t.edits else "plan", "--allowedTools", CLAUDE_TOOLS]
    args += ["--print", "--output-format", "stream-json", "--verbose", *model]
    if t.fork and not t.native:
        args += ["--resume", t.fork, "--fork-session"]
    args += ["--resume", t.native] if t.native else ["--session-id", created]
    # Without "off" Claude repeats the instructions of the chat's first turn.
    if t.rules_file:
        args += ["--append-system-prompt-file", t.rules_file, "--system-prompt-snapshot", "off"]
    # A chat answer needs no MCP servers, and their tool definitions would be sent with every request.
    if t.chat:
        args.append("--strict-mcp-config")
    return args + ([instruction] if instruction else []), created


def tokens(data, key):
    value = data.get(key) if isinstance(data, dict) else None
    return value if type(value) is int and value >= 0 else None


def usage(input, cached, written, output):
    return dict(InputTokens=input, CachedInputTokens=cached, CacheWriteTokens=written, OutputTokens=output)


def codex_usage(data):
    counts = [tokens(data, k) for k in ("input_tokens", "cached_input_tokens", "cache_write_input_tokens", "output_tokens")]
    return None if counts[0] is None or counts[3] is None else usage(counts[0], counts[1] or 0, counts[2] or 0, counts[3])


def codex_total(native):
    """Codex reports the total of a whole chat. The total before a turn is in the chat's file."""
    path, total = session_file("codex", native), None
    if not path:
        return None
    try:
        with path.open(encoding="utf-8", errors="replace") as stream:
            for line in stream:
                if '"token_count"' in line and len(line) < 65536:
                    try:
                        info = json.loads(line)["payload"].get("info") or {}
                        total = codex_usage(info.get("total_token_usage")) or total
                    except (ValueError, KeyError, TypeError, AttributeError):
                        continue
    except OSError:
        return None
    return total


class Capture:
    """Keeps only the final answer of this run, never tool output, reasoning, diagnostics or older messages."""

    def __init__(self, host, expected, fallback):
        self.host, self.expected, self.fallback = host, expected, fallback
        self.observed = self.reply = self.usage = None
        self.failed = self.mismatch = self.completed = self.truncated = False
        self.streamed, self.calls = "", {}

    def identify(self, value):
        try:
            actual = str(UUID(value))
        except (ValueError, TypeError, AttributeError):
            self.mismatch = True
            return
        if self.expected and self.expected.lower() != actual or self.observed and self.observed != actual:
            self.mismatch = True
        self.observed = self.observed or actual

    def answer(self, value):
        if isinstance(value, str) and value.strip():
            self.truncated = len(value) > REPLY_LIMIT
            self.reply = shorten(value)

    def observe(self, e):
        if not isinstance(e, dict) or e.get("parent_tool_use_id") is not None:
            return
        if self.host == "agy":
            return self.antigravity(e)
        key = "thread_id" if self.host == "codex" else "session_id"
        if key in e:
            self.identify(e[key])
        kind = e.get("type")
        if e.get("is_error") is True or kind in ("error", "turn.failed"):
            self.failed = True
        if self.host == "codex":
            item = e.get("item") if isinstance(e.get("item"), dict) else {}
            if kind == "item.completed" and item.get("type") == "agent_message" and item.get("phase") in (None, "final_answer"):
                self.answer(item.get("text"))
            if kind == "turn.completed":
                self.completed = True
                self.usage = codex_usage(e.get("usage"))
        elif self.host == "gemini":
            if kind == "message" and e.get("role") in ("assistant", "model"):
                piece = e.get("content") if isinstance(e.get("content"), str) else e.get("text")
                # Streamed answers arrive in pieces; a tool call between pieces starts a new message.
                if e.get("delta") is True and isinstance(piece, str):
                    self.streamed = (self.streamed + piece)[:262144]
                    self.answer(self.streamed)
                else:
                    self.streamed = ""
                    self.answer(piece)
            elif kind in ("tool_use", "tool_result"):
                self.streamed = ""
            elif kind == "result":
                stats = e.get("stats")
                if tokens(stats, "input_tokens") is not None and tokens(stats, "output_tokens") is not None:
                    self.usage = usage(stats["input_tokens"], tokens(stats, "cached") or 0, 0, stats["output_tokens"])
                if "success" in (e.get("status"), e.get("subtype")) and not self.failed:
                    self.answer(e.get("result"))
                    self.completed = True
                else:
                    self.failed = True
        elif kind == "assistant":
            message = e.get("message") if isinstance(e.get("message"), dict) else {}
            spent = self.claude_usage(message.get("usage"))
            if message.get("id") and spent and (len(self.calls) < 4096 or message["id"] in self.calls):
                self.calls[message["id"]] = spent
        elif kind == "result":
            total = self.claude_usage(e.get("usage"))
            if total:
                # Claude names the input of each call. Its final total can include earlier runs of a resumed chat.
                calls = self.calls.values()
                self.usage = (
                    dict({k: sum(c[k] for c in calls) for k in total}, OutputTokens=total["OutputTokens"]) if calls else total
                )
            if e.get("subtype") == "success" and not self.failed:
                self.answer(e.get("result"))
                self.completed = True
            else:
                self.failed = True

    @staticmethod
    def claude_usage(data):
        fresh, output = tokens(data, "input_tokens"), tokens(data, "output_tokens")
        if fresh is None or output is None:
            return None
        read, written = tokens(data, "cache_read_input_tokens") or 0, tokens(data, "cache_creation_input_tokens") or 0
        return usage(fresh + read + written, read, written, output)

    def antigravity(self, e):
        if e.get("event") == "init" and "conversation_id" in e:
            self.identify(e["conversation_id"])
        result = e.get("result")
        if e.get("event") != "result" or not isinstance(result, dict):
            return
        # A run that never started a chat has an empty ID here.
        if result.get("conversation_id"):
            self.identify(result["conversation_id"])
        used = result.get("usage")
        if tokens(used, "input_tokens") is not None and tokens(used, "output_tokens") is not None:
            self.usage = usage(used["input_tokens"], tokens(used, "cache_read_tokens") or 0, 0, used["output_tokens"])
        if result.get("status") == "SUCCESS" and not self.failed:
            self.answer(result.get("response"))
            self.completed = True
        else:
            self.failed = True

    def complete(self, code):
        success = code == 0 and self.completed and not self.failed and not self.mismatch
        fallback = self.expected if self.fallback else None
        reply = self.reply if success and self.observed else None
        return Result(
            success,
            fallback if self.mismatch else self.observed or fallback,
            "Host completed its turn." if success else "Host did not confirm a completed turn.",
            reply,
            bool(reply and self.truncated),
            None if self.mismatch else self.usage,
        )


def command(t):
    exe = executable(t.host)
    if not exe:
        raise OSError("Native executable unavailable.")
    args, created = arguments(t)
    return [exe, *args], created


def tools_of(t):
    return t.agent + (".chat" if t.chat else ".work")


class Running:
    """A started process. `stop` may be called from another thread."""

    def __init__(self, turn, log=None, remote=None):
        self.turn, self.stopped, self.rules_file = turn, False, None
        self.remote, self.progress, self.first = remote, None, b""
        if turn.host == "claude" and turn.rules and not turn.rules_file:
            # Other processes can read a command line, so the rules go into a private file. mkstemp makes it 0600.
            handle, self.rules_file = tempfile.mkstemp(prefix="llm-huddle-", suffix=".txt")
            with os.fdopen(handle, "w", encoding="utf-8", newline="") as stream:
                stream.write(turn.rules)
            self.turn = turn = replace(turn, rules_file=self.rules_file)
        try:
            if turn.place:
                return self.connect(log)
            argv, self.created = command(turn)
            source = turn.native or turn.fork
            self.before = (codex_total(source) if source else usage(0, 0, 0, 0)) if turn.host == "codex" else None
            self.process = subprocess.Popen(
                argv,
                cwd=turn.folder,
                env=environment() | {"LLM_HUDDLE_AGENT": tools_of(turn)},
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
            )
        except BaseException:
            self.clean()
            raise
        self.steps = self.show(log)

    def connect(self, log):
        """The same turn on the agent's own computer. Nothing falls back to this one."""
        turn, place = self.turn, self.turn.place
        if place.problem:
            raise Conflict(place.problem)
        options, self.created = arguments(turn)
        argv, self.first = self.remote.start_turn(place, turn, options)
        self.progress, self.before = Progress(place.name, turn.host, place.folder), None
        self.process = popen(argv)
        self.steps = self.show(log)

    def show(self, log):
        from .activity import TurnSteps

        t = self.turn
        return TurnSteps(log, t.project, t.shown_in or t.huddle, t.agent, t.host) if log is not None else None

    def clean(self):
        if self.rules_file:
            Path(self.rules_file).unlink(missing_ok=True)
            self.rules_file = None

    def stop(self):
        self.stopped = True
        if self.process.poll() is None:
            self.process.kill()

    def send(self):
        text = self.turn.prompt if self.turn.through_input else ""
        if self.turn.host == "agy":
            text = json.dumps(dict(event="user", message=dict(content=self.turn.prompt))) + "\n"
        try:
            self.process.stdin.write(self.first + text.encode("utf-8", errors="replace"))
            self.process.stdin.close()
        except OSError:
            pass  # The process ended early; its exit code decides.

    def errors(self):
        # Errors may contain private text, so only the one Huddle can act on is recognized and nothing is kept.
        end = b""
        while piece := self.process.stderr.read1(4096):
            end = end[-64:] + piece
            self.in_use |= self.turn.host == "codex" and b"already has an active writer" in end
        self.process.stderr.close()

    def wait(self):
        """Blocks until the turn ends. Raises TimeoutError when it was stopped."""
        t, self.in_use = self.turn, False
        capture = Capture(t.host, t.native or self.created, fallback=t.native is not None)
        timer = threading.Timer(TURN_SECONDS, self.stop)
        timer.daemon = True
        timer.start()
        helpers = [threading.Thread(target=f, daemon=True) for f in (self.send, self.errors)]
        for helper in helpers:
            helper.start()
        result = None
        try:
            with self.process.stdout as output:
                while line := output.readline(262145):
                    if len(line) > 262144:
                        while line and not line.endswith(b"\n"):
                            line = output.readline(262145)
                        continue
                    if self.progress and self.progress.observe(line):
                        continue
                    try:
                        event = json.loads(line)
                    except ValueError:
                        continue
                    capture.observe(event)
                    if self.steps:
                        self.steps.observe(event)
            code = self.process.wait()
            for helper in helpers:
                helper.join(5)
            if self.stopped:
                raise TimeoutError
            result = capture.complete(code)
            if self.progress:
                if problem := self.progress.problem:
                    result = Result(False, t.native, problem, problem=problem, session_lost=self.progress.state == "no-session")
                elif t.host == "codex":
                    result.usage = self.remote.turn_usage(t.native, result.native, result.usage)
            elif t.host == "codex" and result.usage:
                used, before = result.usage, self.before
                result.usage = before and {k: max(0, used[k] - before[k]) for k in used}
            if self.in_use and not result.success:
                result.problem = IN_USE
            # Without a copy, the next turn would write into the owner's original chat.
            if not t.native and t.fork and t.fork.lower() == (result.native or "").lower():
                result = Result(False, None, "The tool did not copy the linked chat.", usage=result.usage)
            return result
        finally:
            timer.cancel()
            self.clean()
            if self.steps:
                done = bool(result and result.success)
                self.steps.end(done, "Finished" if done else "Ended without an answer" if result else "Stopped")
