"""Agents on other computers, started through the owner's own ssh or kubectl.

Nothing has to be installed there except the tool itself. The remote side needs a POSIX shell."""

from dataclasses import dataclass, field
import hashlib
import json
import os
import re
import secrets
import socket
import subprocess
import threading

from .native import executable
from .storage import Conflict, compact

SSH, KUBERNETES = "ssh", "kubernetes"
HOSTS = ("codex", "claude", "gemini")
LABELS = dict(codex="Codex", claude="Claude Code", gemini="Gemini CLI")
# Lines the remote script writes before the tool starts. Without one, the connection itself failed.
MARK = "huddle-remote:"
# The command line holds only this fixed text. "read" leaves the rest of the input to the tool.
READ_SCRIPT = 'IFS= read -r s; eval "$s"'
# A login shell often misses the folders where these tools install themselves.
FIND_TOOLS = (
    'for d in "$HOME"/.nvm/versions/node/*/bin /opt/homebrew/bin /usr/local/bin "$HOME/.npm-global/bin" "$HOME/bin"'
    ' "$HOME/.local/bin"; do [ -d "$d" ] && PATH="$d:$PATH"; done; export PATH; '
)
SESSIONS = dict(
    codex='"${CODEX_HOME:-$HOME/.codex}/sessions"', claude='"${CLAUDE_CONFIG_DIR:-$HOME/.claude}/projects"',
    gemini='"$HOME/.gemini/tmp"',
)
SCHEMA = """
    CREATE TABLE IF NOT EXISTS computers(name TEXT PRIMARY KEY,value TEXT NOT NULL,removed INTEGER NOT NULL DEFAULT 0);
    CREATE TABLE IF NOT EXISTS remote_agents(agent TEXT PRIMARY KEY,computer TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS remote_folders(project TEXT NOT NULL,agent TEXT NOT NULL,folder TEXT NOT NULL,PRIMARY KEY(project,agent));
"""


def validated(c):
    """Everything here ends up as an argument of ssh or kubectl, so nothing may look like an option."""

    def fits(pattern, value):
        return isinstance(value, str) and re.fullmatch(pattern, value, re.ASCII)

    name, kind, target = c.get("Name"), c.get("Kind"), c.get("Target")
    if not fits(r"[a-z][a-z0-9-]{0,31}", name):
        raise ValueError("Use a name of up to 32 lowercase letters, digits and hyphens that starts with a letter.")
    result = dict(Name=name, Kind=kind, Target=target)
    if kind == SSH:
        if not fits(r"(?:[A-Za-z0-9_][A-Za-z0-9_.+-]{0,63}@)?[A-Za-z0-9_][A-Za-z0-9_.-]{0,252}(?::[0-9]{1,5})?", target):
            raise ValueError("Use an SSH address such as devbox, me@server.example.com or me@server.example.com:2222.")
        return dict(result, Tools=c.get("Tools") is True)
    if kind != KUBERNETES:
        raise ValueError("Choose SSH or Kubernetes.")
    if not fits(r"(?:(?:pod|deploy|deployment|statefulset|sts)/)?[a-z0-9][a-z0-9.-]{0,252}", target):
        raise ValueError("Use a pod name, or deploy/NAME for a deployment.")
    for key in ("Namespace", "Container", "Context"):
        value = c.get(key)
        if value is None or isinstance(value, str) and not value.strip():
            continue
        if not isinstance(value, str) or not fits(r"[A-Za-z0-9][A-Za-z0-9_.:/@-]{0,252}", value.strip()):
            raise ValueError(f"The {key.lower()} contains characters that are not allowed.")
        result[key] = value.strip()
    return dict(result, Tools=False)


def folder_there(value):
    """A folder on the other computer: absolute, or below the home folder as "~/name"."""
    value = value.strip() if isinstance(value, str) else ""
    value = value.rstrip("/") or value[:1]
    if not 1 <= len(value) <= 1024 or any(ord(c) < 32 or 127 <= ord(c) < 160 for c in value) or not (
        value[0] == "/" or value == "~" or value.startswith("~/")
    ):
        raise ValueError("Use the full folder on that computer, such as /home/me/app or ~/app.")
    return value


# Script text. Every value is quoted and every script is a single line.


def quote(value):
    return "'" + value.replace("'", "'\\''") + "'"


def path_there(folder):
    if folder == "~":
        return '"$HOME"'
    return '"$HOME"/' + quote(folder[2:]) if folder.startswith("~/") else quote(folder)


def one_line(script):
    if any(c in script for c in "\n\r\0"):
        raise ValueError("Values for another computer cannot contain line breaks.")
    return script


def marked(code, _):
    return f"{{ printf '%s\\n' {MARK}{code}; exit 90; }}"


def shown(_, message):
    return f"{{ printf '%s\\n' {quote(message)}; exit 90; }}"


@dataclass
class Command:
    """What to start there. Without a folder it runs in a new empty one that is deleted afterwards."""

    tool: str
    arguments: list
    folder: str | None = None
    session: str | None = None  # The session to continue. A rebuilt pod or workspace no longer has it.
    worktree: tuple | None = None  # Path and branch.
    files: dict = field(default_factory=dict)

    def setup(self, stop):
        tool, script = self.tool, FIND_TOOLS
        if self.folder is None:
            script += 't=$(mktemp -d) && cd "$t" || ' + stop("no-folder", "No temporary folder could be made.") + "; "
        else:
            missing = stop("no-folder", f"The folder {self.folder} does not exist.")
            script += f"cd {path_there(self.folder)} 2>/dev/null || {missing}; "
        script += f"command -v {quote(tool)} >/dev/null 2>&1 || {stop('no-tool', tool + ' is not installed.')}; "
        if self.session:
            name = quote("*" + (self.session[:8] if tool == "gemini" else self.session) + "*")
            lost = stop("no-session", "The session no longer exists.")
            script += f'[ -n "$(find {SESSIONS[tool]} -name {name} 2>/dev/null | head -n 1)" ] || {lost}; '
        if self.worktree:
            # The same place and branch as a worktree on this computer. The folder stays shared when it is not a Git repository.
            path, branch = self.worktree
            script += (
                f"if git rev-parse --git-dir >/dev/null 2>&1; then w={quote(path)}; b={quote(branch)}; "
                'if [ ! -e "$w/.git" ]; then { mkdir -p "$(dirname "$w")" && '
                "{ [ -e .llm-huddle/.gitignore ] || echo '*' > .llm-huddle/.gitignore; } && "
                'if git show-ref --verify --quiet "refs/heads/$b"; then git worktree add "$w" "$b"; '
                'else git worktree add -b "$b" "$w"; fi; } >/dev/null 2>&1 || '
                + stop("no-worktree", "Git could not create a worktree.")
                + '; fi; p=$(git rev-parse --show-prefix); cd "$w"; if [ -n "$p" ] && [ -d "$p" ]; then cd "$p"; fi; fi; '
            )
        for name, text in self.files.items():
            script += f"printf %s {quote(text)} > {quote(name)}; "
        return script

    def run(self):
        line = " ".join(quote(a) for a in (self.tool, *self.arguments))
        return "exec " + line if self.folder is not None else line + '; r=$?; cd /; rm -rf "$t"; exit $r'


class Progress:
    """Reads the marks in front of the tool's own output."""

    def __init__(self, computer, tool, folder):
        self.computer, self.tool, self.folder, self.state = computer, tool, folder, None

    def observe(self, line):
        if not line.startswith(MARK.encode()):
            return False
        if self.state != "started":
            self.state = line[len(MARK) :].decode(errors="replace").strip()
        return True

    @property
    def problem(self):
        """None when the tool was started."""
        if self.state == "started":
            return None
        return {
            "no-folder": f'The folder {self.folder} does not exist on "{self.computer}".',
            "no-tool": f'{self.tool} is not installed on "{self.computer}".',
            "no-session": f'The agent\'s session no longer exists on "{self.computer}".',
            "no-worktree": f'Git could not create this agent\'s worktree on "{self.computer}".',
        }.get(self.state, f'Huddle could not connect to "{self.computer}".')


@dataclass
class Place:
    """Where one agent of one project runs when that is not this computer."""

    agent: str
    name: str
    computer: dict | None
    folder: str | None

    @property
    def problem(self):
        """Why the agent cannot start. It then waits; it is never started on this computer instead."""
        if not self.computer:
            return f'The computer "{self.name}" was removed from Huddle.'
        return None if self.folder else f'Add this agent to the project with its folder on "{self.name}".'

    @property
    def label(self):
        return f"{self.name}:{self.folder or ''}"


def owner_environment():
    """ssh and kubectl belong to the owner and need the owner's settings, but nothing of Huddle."""
    return {k: v for k, v in os.environ.items() if not k.upper().startswith("LLM_HUDDLE_")}


def popen(argv, **options):
    flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
    return subprocess.Popen(
        argv, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=owner_environment(),
        creationflags=flags, **options,
    )


def agent_port(state):
    """Open terminals on other computers keep using this port after a restart, so it stays the same while it is free."""
    file = state / "agent-port"
    try:
        known = int(file.read_text())
        known = known if 1023 < known < 65536 else 0
    except (OSError, ValueError):
        known = 0
    for candidate in (known, 0):
        with socket.socket() as probe:
            try:
                probe.bind(("127.0.0.1", candidate))
            except OSError:
                continue
            free = probe.getsockname()[1]
        if free != known:
            file.write_text(str(free))
        return free
    raise OSError("No local port is free.")


class Remote:
    """`port` is the local address that serves nothing but /mcp. SSH connections lead agents there."""

    def __init__(self, store, port=None):
        self.store, self.port = store, port
        # Codex reports the total of a session. Its session files are on the other computer, so the last total is kept here.
        self.totals, self.lock = {}, threading.Lock()
        with store.transaction("native-destinations") as db:
            for statement in filter(str.strip, SCHEMA.split(";")):
                db.execute(statement)

    # The owner's list

    def computers(self):
        with self.store.transaction("native-destinations") as db:
            return [json.loads(r[0]) for r in db.execute("SELECT value FROM computers WHERE removed=0 ORDER BY name")]

    def list(self):
        with self.store.transaction("native-destinations") as db:
            agents = db.execute("SELECT agent,computer FROM remote_agents ORDER BY agent").fetchall()
        keys = ("Name", "Kind", "Target", "Namespace", "Container", "Context", "Tools")
        return dict(
            items=[
                {k.lower(): c.get(k) for k in keys} | dict(agents=[a for a, name in agents if name == c["Name"]])
                for c in self.computers()
            ]
        )

    def save(self, computer):
        """Adds a computer or records what a check found. A name never moves to another address while agents use it."""
        computer = validated(computer)
        with self.store.transaction("native-destinations") as db:
            known = db.execute(
                "SELECT value FROM computers WHERE name=? AND EXISTS(SELECT 1 FROM remote_agents WHERE computer=computers.name)",
                (computer["Name"],),
            ).fetchone()
            if known and dict(validated(json.loads(known[0])), Tools=False) != dict(computer, Tools=False):
                raise Conflict("Agents already use this name for another address. Choose another name.")
            db.execute(
                """INSERT INTO computers(name,value,removed) VALUES(?,?,0)
                ON CONFLICT(name) DO UPDATE SET value=excluded.value,removed=0""",
                (computer["Name"], compact(computer)),
            )

    def add(self, body):
        text = {k: v.strip() if isinstance(v, str) else v for k, v in body.items()}
        computer = validated({k: text.get(k.lower()) for k in ("Name", "Kind", "Target", "Namespace", "Container", "Context")})
        check = self.check(computer)
        if not check["connected"]:
            raise Conflict(check["detail"])
        self.save(dict(computer, Tools=check["tools"]))
        return dict(name=computer["Name"], detail=check["detail"], found=check["found"], tools=check["tools"])

    def named(self, name):
        found = next((c for c in self.computers() if c["Name"] == name), None)
        if not found:
            raise LookupError("This computer is not in Huddle.")
        return found

    def recheck(self, name):
        computer = self.named(name)
        check = self.check(computer)
        self.learn(computer, check)
        return check

    def learn(self, computer, check):
        # A computer that is switched off keeps what was found out before.
        if check["connected"] and check["tools"] != computer["Tools"]:
            self.save(dict(computer, Tools=check["tools"]))

    def remove(self, name):
        """Its agents stay in their threads and wait until the same computer is added again."""
        with self.store.transaction("native-destinations") as db:
            if not db.execute("UPDATE computers SET removed=1 WHERE name=? AND removed=0", (name,)).rowcount:
                raise LookupError("This computer is not in Huddle.")
        return self.list()

    # Where agents run

    def place(self, project, agent, db=None):
        """None for an agent that runs on this computer. `db` is an open transaction, when there is one."""
        if db is None:
            with self.store.transaction("native-destinations") as db:
                return self.place(project, agent, db)
        row = db.execute(
            """SELECT a.computer,c.value,f.folder FROM remote_agents a LEFT JOIN computers c ON c.name=a.computer AND c.removed=0
            LEFT JOIN remote_folders f ON f.agent=a.agent AND f.project=? WHERE a.agent=?""",
            (project, agent),
        ).fetchone()
        return Place(agent, row[0], json.loads(row[1]) if row[1] else None, row[2]) if row else None

    def put(self, project, agent, computer, folder):
        """Fixes the computer of an agent and its folder in one project. Its sessions belong there, so neither changes later."""
        with self.store.transaction("native-destinations") as db:
            db.execute("INSERT OR IGNORE INTO remote_agents(agent,computer) VALUES(?,?)", (agent, computer))
            db.execute("INSERT OR IGNORE INTO remote_folders(project,agent,folder) VALUES(?,?,?)", (project, agent, folder))
            place = self.place(project, agent, db)
            if (place.name, place.folder) != (computer, folder):
                raise Conflict("This agent already works in another place.")

    def agents_on(self, computer):
        with self.store.transaction("native-destinations") as db:
            return {r[0] for r in db.execute("SELECT agent FROM remote_agents WHERE computer=?", (computer,))}

    # Connections

    def has_tools(self, place, host):
        """Whether a turn there can use Huddle's tools. They travel back through the SSH connection, which kubectl cannot do,
        and Gemini CLI has no option that names an MCP server."""
        c = place.computer
        return bool(self.port and c and c["Kind"] == SSH and c["Tools"] and host in ("codex", "claude"))

    @staticmethod
    def new_port():
        """Random, because other users of that computer could wait on a known one."""
        return 20_000 + secrets.randbelow(40_000)

    @staticmethod
    def tool_arguments(host, port, agent):
        url = f"http://127.0.0.1:{port}/mcp?agent={agent}"
        if host == "codex":
            return ["-c", f'mcp_servers.llm-huddle.url="{url}"']
        return ["--mcp-config", compact(dict(mcpServers={"llm-huddle": dict(type="http", url=url)}))]

    def argv(self, computer, shell, terminal=False, tools_port=None):
        c = validated(computer)
        program = "kubectl" if c["Kind"] == KUBERNETES else "ssh"
        exe = executable(program)
        if not exe:
            raise Conflict(f"{program} is not installed on this computer.")
        if program == "kubectl":
            args = [f"--{k.lower()}={c[k]}" for k in ("Context", "Namespace") if c.get(k)]
            args += ["exec", "-it" if terminal else "-i", c["Target"]]
            args += ["--container=" + c["Container"]] if c.get("Container") else []
            return [exe, *args, "--", "sh", "-lc", shell]
        # Never ask here: an unknown computer or a missing key must end with an error the owner can read.
        options = (
            "BatchMode=yes ConnectTimeout=15 ServerAliveInterval=15 ServerAliveCountMax=4 ForwardAgent=no ForwardX11=no"
            " RemoteCommand=none"
        ).split()
        back = []
        if tools_port and self.port:
            # Without the forwarding the agent would talk to whoever listens there.
            options += ["ExitOnForwardFailure=yes", "ControlPath=none"]
            back = ["-R", f"127.0.0.1:{tools_port}:127.0.0.1:{self.port}"]
        else:
            options.append("ClearAllForwardings=yes")
        address, _, port = c["Target"].partition(":")
        args = ["-tt" if terminal else "-T", *(part for option in options for part in ("-o", option)), *back]
        return [exe, *args, *(["-p", port] if port else []), "--", address, f"sh -lc '{shell}'"]

    def start(self, computer, command, tools_port=None):
        """The program to run, and the first line of its input. The tool reads what follows."""
        script = command.setup(marked) + f"printf '%s\\n' {MARK}started; " + command.run()
        return self.argv(computer, READ_SCRIPT, tools_port=tools_port), (one_line(script) + "\n").encode()

    def start_turn(self, place, turn, arguments):
        """Like `start`, for a turn of an agent, with Huddle's tools where they can travel back."""
        port = self.new_port() if not turn.chat and self.has_tools(place, turn.host) else None
        tools = self.tool_arguments(turn.host, port, turn.agent + ".work") if port else []
        command = Command(turn.host, [*tools, *arguments], place.folder, turn.native, turn.worktree)
        return self.start(place.computer, command, port)

    def turn_usage(self, continued, session, total):
        with self.lock:
            before = self.totals.get(continued.lower()) if continued else {k: 0 for k in total or {}}
            if not total or not session:
                return None
            self.totals[session.lower()] = total
        return before and {k: max(0, total[k] - before[k]) for k in total} if continued else total

    def check(self, computer, folder=None):
        """Connects once and reports what is there. For SSH it also finds out whether Huddle's tools can travel back."""
        name, script = computer["Name"], FIND_TOOLS
        script += f'for t in {" ".join(HOSTS)}; do command -v "$t" >/dev/null 2>&1 && printf \'%s\\n\' "{MARK}has $t"; done; '
        if folder is not None:
            script += f"cd {path_there(folder_there(folder))} 2>/dev/null || {marked('no-folder', '')}; "
        text = (one_line(script + f"printf '%s\\n' {MARK}started") + "\n").encode()
        tools = computer["Kind"] == SSH and bool(self.port)
        lines, problem = self.ask(self.argv(computer, READ_SCRIPT, tools_port=self.new_port() if tools else None), text)
        if tools and not lines:
            tools = False
            lines, problem = self.ask(self.argv(computer, READ_SCRIPT), text)
        found = [line[4:] for line in lines if line.startswith("has ") and line[4:] in HOSTS]
        if not lines:
            hint = (
                "Check that ssh connects from a terminal without asking anything."
                if computer["Kind"] == SSH
                else "Check that kubectl exec works from a terminal."
            )
            reason = f" {problem.rstrip('.')}." if problem else ""
            detail = f'Huddle could not connect to "{name}".{reason} {hint}'
            return dict(connected=False, detail=detail, found=[], tools=False)
        if "no-folder" in lines:
            return dict(connected=False, detail=f'The folder {folder} does not exist on "{name}".', found=found, tools=tools)
        detail = "Connected." if found else (
            "Connected. No agent tool was found there. Install Codex, Claude Code or Gemini CLI."
        )
        return dict(connected=True, detail=detail, found=found, tools=tools)

    @staticmethod
    def ask(argv, text):
        """Runs a short script there. Returns its marks, and the last line that says why ssh or kubectl gave up."""
        with popen(argv) as process:
            try:
                out, err = process.communicate(text, timeout=30)
            except subprocess.TimeoutExpired:
                process.kill()
                process.communicate()
                return [], "It did not answer in time."
        lines = [line[len(MARK) :].strip() for line in out.decode(errors="replace").splitlines() if line.startswith(MARK)]
        said = [line.strip() for line in err.decode(errors="replace").splitlines() if line.strip()]
        return lines[:32], "".join(c for c in said[-1] if c.isprintable())[:300] if said else ""

    def terminal(self, place, host, request, agent):
        """Prepares an interactive terminal. A terminal shows its input, so the script goes ahead through a separate
        connection into a private file, which the terminal reads and deletes. The same request gives the same command."""
        if place.problem:
            raise Conflict(place.problem)
        if host not in HOSTS:
            raise Conflict("This tool cannot run on another computer.")
        digest = hashlib.sha256(request.encode()).digest()
        file = "~/.llm-huddle/start-" + digest.hex()[:32]
        port = 20_000 + int.from_bytes(digest[30:], "little") % 40_000 if self.has_tools(place, host) else None
        command = Command(host, self.tool_arguments(host, port, agent) if port else [], folder_there(place.folder))
        script = one_line(f"rm -f {file}; " + command.setup(shown) + command.run())
        save = (
            'umask 077; mkdir -p "$HOME/.llm-huddle" && { find "$HOME/.llm-huddle" -name \'start-*\' -mmin +10 -exec rm -f {} \\; ; '
            f"cat > {file}; }} && printf '%s\\n' {MARK}started"
        )
        lines, problem = self.ask(self.argv(place.computer, READ_SCRIPT), (one_line(save) + "\n" + script + "\n").encode())
        if "started" not in lines:
            raise Conflict(f'Huddle could not connect to "{place.name}". {problem}'.strip())
        return dict(displayName=LABELS[host], command=self.argv(place.computer, f". {file}", True, port))
