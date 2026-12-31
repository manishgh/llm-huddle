"""Chats the owner already has with an LLM on this computer, and how they join a project.

It only reads the lists that Codex, Claude Code, Gemini CLI and Antigravity keep, and never writes to them.
Titles come from the tool's own title, or from the first message when there is none. No other message text is returned."""

from collections import Counter
from contextlib import closing
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import sqlite3
import tempfile
import threading
from urllib.parse import unquote
from uuid import UUID

from .native import executable
from .storage import Conflict, compact

PER_HOST, END_BYTES = 200, 131072
LABELS = dict(codex="Codex", claude="Claude Code", gemini="Gemini", antigravity="Antigravity")
SUMMARIZE = (
    "Summarize your earlier chat for the other agents in at most 200 words: the goal, what is done, decisions, open"
    " questions and the files that matter. Leave out secrets."
)


def uuid(value):
    try:
        return str(UUID(value))
    except (ValueError, TypeError, AttributeError):
        return None


def text(data, key):
    value = data.get(key) if isinstance(data, dict) else None
    return value if isinstance(value, str) else None


def place(path):
    path = (path or "").removeprefix("\\\\?\\")
    return os.path.normpath(path) if path.strip() and Path(path).is_absolute() else None


def title_of(*candidates):
    for candidate in candidates:
        words = " ".join((candidate or "").split(None, 60)[:60])
        words = "".join(c for c in words if c.isprintable())
        if words:
            return words if len(words) <= 120 else words[:119] + "…"
    return "Untitled chat"


def recent(root, pattern):
    if not root.is_dir():
        return []
    found = []
    for index, path in enumerate(root.glob(pattern)):
        if index >= 20000:
            break
        try:
            if not path.is_symlink() and path.is_file():
                found.append((path.stat().st_mtime, path))
        except OSError:
            continue
    return sorted(found, reverse=True)[:PER_HOST]


def ends(path):
    """First and last lines of a transcript. The tool can still be writing to it, and it can be very large."""
    try:
        with open(path, "rb") as stream:
            head = stream.read(END_BYTES).decode("utf-8", errors="replace").split("\n")
            size = os.fstat(stream.fileno()).st_size
            if size <= END_BYTES:
                return head, head
            stream.seek(max(END_BYTES, size - END_BYTES))
            return head, stream.read(END_BYTES).decode("utf-8", errors="replace").split("\n")
    except OSError:
        return [], []


def entries(lines):
    for line in lines:
        if line.startswith("{"):
            try:
                yield json.loads(line)
            except ValueError:
                continue  # Cut off by the size limit.


def alive(pid):
    if os.name == "nt":
        import ctypes

        handle = ctypes.windll.kernel32.OpenProcess(0x1000, False, pid)
        if handle:
            ctypes.windll.kernel32.CloseHandle(handle)
        return bool(handle)
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except OSError:
        pass
    return True


def session(host, id, title, directory, active, status="idle", problem=None):
    active = active if isinstance(active, datetime) else datetime.fromtimestamp(active, timezone.utc)
    return dict(
        host=host, sessionId=id, title=title, folder=directory, lastActiveUtc=active.isoformat(), status=status, problem=problem
    )


def home(variable, name):
    return Path(os.environ.get(variable) or Path.home() / name)


def codex():
    root = home("CODEX_HOME", ".codex")
    stores = sorted(root.glob("state_*.sqlite"), key=lambda p: int(p.stem[6:]) if p.stem[6:].isdigit() else 0)
    found = []
    if stores:
        try:
            found = list(codex_database(stores[-1]))
        except (sqlite3.Error, OSError, ValueError):
            pass
    return found or list(codex_files(root))


def read_only(path):
    db = sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True, timeout=1)
    db.row_factory = sqlite3.Row
    return closing(db)


def codex_database(path):
    with read_only(path) as db:
        # Leaves out archived threads, sub-agents, scripted "codex exec" runs and the chats of Huddle's own threads.
        for row in db.execute(
            "SELECT * FROM threads WHERE archived=0 AND source NOT LIKE '{%' AND source<>'exec' ORDER BY updated_at DESC LIMIT ?",
            (PER_HOST,),
        ):
            row = dict(row)
            id, directory = uuid(row.get("id")), place(row.get("cwd"))
            if not id or not directory or row.get("thread_source") not in (None, "", "user") or row.get("originator") == "llm_huddle":
                continue
            at = int(row.get("updated_at") or 0)
            at = at / 1000 if at > 100_000_000_000 else at
            title = title_of(row.get("name"), row.get("title"), row.get("first_user_message"))
            yield session("codex", id, title, directory, at, codex_status(row.get("rollout_path"), at))


def codex_files(root):
    for at, path in recent(root / "sessions", "**/*.jsonl"):
        for entry in entries(ends(path)[0]):
            meta = entry.get("payload")
            if entry.get("type") != "session_meta" or not isinstance(meta, dict):
                continue
            id, directory, source = uuid(meta.get("id")), place(text(meta, "cwd")), meta.get("source")
            if id and directory and not isinstance(source, dict) and source != "exec" and meta.get("originator") != "llm_huddle":
                yield session("codex", id, title_of(text(meta, "thread_name")), directory, at, codex_status(path, at))
            break


def codex_status(rollout, at):
    if not rollout or datetime.now(timezone.utc).timestamp() - at > 1800 or not Path(rollout).is_file():
        return "idle"
    working = False
    for line in ends(rollout)[1]:
        if '"task_started"' in line:
            working = True
        elif '"task_complete"' in line or '"turn_aborted"' in line:
            working = False
    return "working" if working else "idle"


def claude():
    root, running = home("CLAUDE_CONFIG_DIR", ".claude"), {}
    # Claude Code keeps one small record per running process.
    for path in list((root / "sessions").glob("*.json"))[:200]:
        try:
            data = json.loads(path.read_bytes())
            if uuid(text(data, "sessionId")) and alive(int(data["pid"])):
                running[uuid(data["sessionId"])] = "working" if data.get("status") == "busy" else "open"
        except (OSError, ValueError, KeyError, TypeError):
            continue
    for at, path in recent(root / "projects", "**/*.jsonl"):
        # Sub-agent transcripts live in folders below the session and are not named after a session.
        id = uuid(path.stem)
        if not id:
            continue
        directory = title = generated = first = None
        scripted = False
        head, tail = ends(path)
        for data in entries(head + tail):
            directory = place(text(data, "cwd")) or directory
            scripted |= (text(data, "entrypoint") or "").startswith("sdk")
            kind = data.get("type")
            if kind == "custom-title":
                title = text(data, "customTitle") or title
            elif kind == "ai-title":
                generated = text(data, "aiTitle") or generated
            elif kind == "summary":
                generated = generated or text(data, "summary")
            elif kind == "user" and first is None and "isMeta" not in data:
                first = text(data.get("message"), "content")
        if directory and not scripted:
            yield session("claude", id, title_of(title, generated, first), directory, at, running.get(id, "idle"))


def gemini():
    projects = home("GEMINI_CONFIG_DIR", ".gemini") / "tmp"
    for project in projects.iterdir() if projects.is_dir() else ():
        try:
            directory = place((project / ".project_root").read_text(encoding="utf-8").strip())
        except OSError:
            continue
        for at, path in recent(project / "chats", "session-*.json*") if directory else ():
            head, tail = ends(path)
            start = "\n".join(head)
            match = re.search(r'"sessionId"\s*:\s*"([0-9a-fA-F-]{36})"', start)
            if not match or not uuid(match[1]) or re.search(r'"kind": ?"subagent"', start):
                continue
            summaries = [text(e, "summary") for e in entries(head + tail) if text(e, "summary")]
            yield session("gemini", uuid(match[1]), title_of(*summaries[-1:]), directory, at)


def antigravity():
    root = home("GEMINI_CONFIG_DIR", ".gemini")
    for app in ("antigravity", "antigravity-cli"):
        path = root / app / "conversation_summaries.db"
        if path.is_file():
            yield from antigravity_database(path)


def antigravity_database(path):
    with read_only(path) as db:
        for row in db.execute(
            """SELECT conversation_id,title,preview,last_modified_time,workspace_uris,status,not_fully_idle FROM conversation_summaries
            WHERE nesting_depth=0 AND parent_conversation_id='' AND killed=0 ORDER BY last_modified_time DESC LIMIT ?""",
            (PER_HOST,),
        ):
            uris = json.loads(row["workspace_uris"] or "[]")
            uri = uris[0] if isinstance(uris, list) and uris else ""
            directory = unquote(uri[7:]) if str(uri).startswith("file://") else ""
            directory = place(directory[1:] if re.match(r"/[A-Za-z]:", directory) else directory)
            try:
                at = datetime.fromisoformat(str(row["last_modified_time"]))
            except ValueError:
                continue
            if not uuid(row["conversation_id"]) or not directory:
                continue
            at = at if at.tzinfo else at.replace(tzinfo=timezone.utc)
            working = str(row["not_fully_idle"]) in ("1", "true") or (row["status"] or "").endswith("_RUNNING")
            yield session(
                "antigravity", uuid(row["conversation_id"]), title_of(row["title"], row["preview"]), directory, at,
                "working" if working else "idle",
                "Antigravity has no command that copies a chat. Ask for a summary there and paste it into the project.",
            )


def existing_sessions():
    own, found = os.path.join(tempfile.gettempdir(), "llm-huddle-").lower(), {}
    for source in (codex, claude, gemini, antigravity):
        try:
            items = list(source())
        except (OSError, ValueError, KeyError, TypeError, sqlite3.Error):
            continue  # One unreadable store must not hide the others.
        for s in items:
            key = s["host"], s["sessionId"]
            if s["folder"].lower().startswith(own) or key in found and found[key]["lastActiveUtc"] >= s["lastActiveUtc"]:
                continue
            if not s["problem"] and not executable(s["host"]):
                s["problem"] = f"Install the {LABELS[s['host']]} command-line tool and sign in to it first."
            elif not s["problem"] and not Path(s["folder"]).is_dir():
                s["problem"] = "Its folder no longer exists."
            found[key] = s
    return sorted(found.values(), key=lambda s: s["lastActiveUtc"], reverse=True)


def choose(known, host, id):
    chat = next((s for s in known if s["host"] == host and s["sessionId"].lower() == str(id).lower()), None)
    if not chat:
        raise ValueError("A selected chat was not found on this computer. Refresh the list.")
    if chat["problem"]:
        raise Conflict(f'"{chat["title"]}" cannot be linked. {chat["problem"]}')
    return chat


class WaitingPrompts:
    """Prompts that are sent once every linked agent has summarized its earlier chat."""

    def __init__(self, store, plans):
        self.store, self.plans = store, plans

    def save(self, prompt):
        with self.store.transaction("native-destinations") as db:
            db.execute("INSERT OR IGNORE INTO waiting_prompts VALUES(?,?)", (prompt["RequestId"], compact(prompt)))

    def send(self, chats, agents):
        with self.store.transaction("native-destinations") as db:
            waiting = [json.loads(r[0]) for r in db.execute("SELECT value FROM waiting_prompts WHERE value IS NOT NULL LIMIT 100")]
        for prompt in waiting:
            project, hid = prompt["ProjectId"], prompt["HuddleId"]
            with self.store.transaction("native-destinations") as db:
                turns = [
                    json.loads(r[0])
                    for r in db.execute("SELECT value FROM native_followup_dispatches WHERE project=? AND huddle=?", (project, hid))
                ]
            chats.deliveries.flush()
            try:
                h = self.plans.conversation(hid, project)["huddle"]
            except LookupError:
                h = {"state": "gone"}
            if h["state"] == "Open":
                stored, members = chats.stored(project, hid), {p["agentId"] for p in h["participants"]}

                def pending(agent):
                    """An agent that failed or cannot start does not hold the prompt back."""
                    done = any(
                        t["AgentId"] == agent and (t.get("TargetSequence") or 0) >= prompt["After"] and t.get("CompletedAtUtc")
                        for t in turns
                    )
                    if agent not in members or done:
                        return False
                    d = stored.get(agent) or chats.propose(project, hid, agent, agents)
                    return bool(d) and not chats.blocker(project, d, agents)

                if any(pending(a) for a in prompt["Agents"]):
                    continue
                self.plans.act(
                    "owner.message", prompt["RequestId"], dict(projectId=project, huddleId=hid, message=prompt["Prompt"])
                )
            with self.store.transaction("native-destinations") as db:
                db.execute("UPDATE waiting_prompts SET value=NULL WHERE request=?", (prompt["RequestId"],))


class SessionLinks:
    """Brings chats the owner already has into one project. Each becomes an agent that continues from a copy, because the
    tools refuse or hide a second writer in a chat that is open in another window. The original chat stays as it is."""

    def __init__(self, team):
        self.team, self.lock = team, threading.Lock()

    def link(self, project, body):
        team, plans = self.team, self.team.plans
        request, prompt = str(UUID(body["requestId"])), body.get("prompt") or ""
        if len(prompt) > 8000:
            raise ValueError("Use a prompt of at most 8,000 characters.")
        chosen = list(dict.fromkeys((s["host"], s["sessionId"]) for s in body.get("sessions") or []))
        if not 1 <= len(chosen) <= 8:
            raise ValueError("Choose between one and eight chats.")
        with self.lock:  # Two requests must not give the same agent name to different chats.
            known = existing_sessions()
            sessions = [choose(known, host, id) for host, id in chosen]
            saved = team.destinations(project)

            def copy_of(s):
                """Linking the same chat again keeps its agent."""
                return next(
                    (d["AgentId"] for d in saved if d["Host"] == s["host"] and (d.get("ForkFrom") or "").lower() == s["sessionId"]),
                    None,
                )

            general = plans.default_thread(project)
            members = [p["agentId"] for p in general["participants"]] if general else []
            taken = {d["AgentId"] for d in saved} | set(members)
            if len(taken) + sum(not copy_of(s) for s in sessions) > 8:
                raise Conflict("A project can hold at most eight agents.")
            if not team.working_folder(project):
                team.set_working_folder(project, Counter(s["folder"] for s in sessions).most_common(1)[0][0])
            linked = []
            for s in sessions:
                agent = copy_of(s)
                if not agent:
                    agent = team.join(project, s["host"], taken)
                    team.set_destination(
                        project, agent, s["host"], s["folder"], team.step(request, s["host"] + s["sessionId"]),
                        body.get("allowWorkspaceEdits") is True, fork=s["sessionId"],
                    )
                    taken.add(agent)
                linked.append(dict(host=s["host"], sessionId=s["sessionId"], title=s["title"], agentId=agent, folder=s["folder"]))
            agents = [item["agentId"] for item in linked]
            general = team.ensure_members(project, agents, team.step(request, "general"))
            hid, prompt, prompt_id = general["huddleId"], prompt.strip(), team.step(request, "prompt")
            result = dict(defaultThreadId=hid, sessions=linked, promptWaiting=False)
            # A summary is only useful to someone who does not know the chat yet.
            if body.get("shareSummaries", True) is not True or len(general["participants"]) == 1:
                if prompt:
                    plans.act("owner.message", prompt_id, dict(projectId=project, huddleId=hid, message=prompt))
                return result
            message = SUMMARIZE + (" My request to everyone follows after these summaries." if prompt else "")
            asked = plans.act(
                "owner.message", team.step(request, "summaries"),
                dict(projectId=project, huddleId=hid, message=message, mentions=agents),
            )
            if prompt:
                self.team.deliveries.prompts.save(
                    dict(
                        ProjectId=project, HuddleId=hid, Prompt=prompt, After=asked["lastEventSequence"], Agents=agents,
                        RequestId=prompt_id,
                    )
                )
            return dict(result, promptWaiting=bool(prompt))
