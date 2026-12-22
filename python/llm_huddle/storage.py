"""SQLite records and request fingerprints used by both Huddle editions."""

from contextlib import closing, contextmanager
from datetime import datetime, timedelta, timezone
from decimal import Decimal
import getpass
import hashlib
import json
from pathlib import Path
import re
import sqlite3
from uuid import uuid4

OWNER = getpass.getuser()
SCHEMAS = {
    "huddle": """CREATE TABLE IF NOT EXISTS agents(agent_id TEXT PRIMARY KEY COLLATE NOCASE,
        payload_json TEXT NOT NULL,updated_at_utc TEXT NOT NULL);""",
    "collaboration": """
        CREATE TABLE IF NOT EXISTS collaboration_invitations(invitation_id TEXT PRIMARY KEY,project_id TEXT NOT NULL,payload_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS collaboration_grants(grant_id TEXT PRIMARY KEY,payload_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS collaboration_events(sequence INTEGER PRIMARY KEY AUTOINCREMENT,invitation_id TEXT NOT NULL,payload_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS collaboration_projects(project_id TEXT PRIMARY KEY,payload_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS collaboration_commands(request_id TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,result_json TEXT NOT NULL);
    """,
    "planning": """
        CREATE TABLE IF NOT EXISTS planning_huddles(huddle_id TEXT PRIMARY KEY,project_id TEXT NOT NULL,payload_json TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS planning_project_huddles ON planning_huddles(project_id);
        CREATE TABLE IF NOT EXISTS planning_huddle_events(sequence INTEGER PRIMARY KEY AUTOINCREMENT,huddle_id TEXT NOT NULL,payload_json TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS planning_huddle_event_order ON planning_huddle_events(huddle_id,sequence);
        CREATE TABLE IF NOT EXISTS planning_huddle_requests(request_id TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,huddle_id TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS planning_blackboard(
            huddle_id TEXT NOT NULL,
            entry_key TEXT NOT NULL,
            version INTEGER NOT NULL,
            author_id TEXT NOT NULL,
            title TEXT NOT NULL,
            content_type TEXT NOT NULL,
            content TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL,
            PRIMARY KEY(huddle_id, entry_key)
        );
        CREATE TABLE IF NOT EXISTS workspace_trash(project TEXT NOT NULL,thread TEXT NOT NULL,title TEXT NOT NULL,owner TEXT NOT NULL,
            deleted TEXT NOT NULL,active INTEGER NOT NULL,PRIMARY KEY(project,thread));
        CREATE VIEW IF NOT EXISTS visible_huddles AS SELECT h.* FROM planning_huddles h WHERE NOT EXISTS
            (SELECT 1 FROM workspace_trash t WHERE t.project=h.project_id AND t.thread IN ('',h.huddle_id) AND t.active=1);
    """,
}


class Conflict(ValueError):
    pass


def now(hours=0):
    return (datetime.now(timezone.utc) + timedelta(hours=hours)).isoformat()


def bounded(value, size):
    if not isinstance(value, str) or not value.strip() or len(value.encode("utf-16-le")) // 2 > size:
        raise ValueError(f"Supply a nonempty value of at most {size} characters.")
    return value


def compact(data):
    return json.dumps(data, ensure_ascii=True, separators=(",", ":"), allow_nan=False)


def encoded(data, *, include_null=False):
    # System.Text.Json's default encoder escapes HTML-sensitive characters and uses uppercase hex.
    def encode(v):
        if isinstance(v, Decimal):
            return format(v, "f")
        if isinstance(v, dict):
            return (
                "{"
                + ",".join(
                    encode(k) + ":" + encode(i) for k, i in v.items() if include_null or i is not None
                )
                + "}"
            )
        if isinstance(v, list):
            return "[" + ",".join(map(encode, v)) + "]"
        if isinstance(v, str):
            escapes = {
                '"': r"\u0022",
                "'": r"\u0027",
                "+": r"\u002B",
                "&": r"\u0026",
                "<": r"\u003C",
                ">": r"\u003E",
                chr(96): r"\u0060",
            }
            parts = (
                escapes[c]
                if c in escapes
                else re.sub(r"\\u([0-9a-f]{4})", lambda m: m[0].upper().replace("U", "u"), compact(c)[1:-1])
                for c in v
            )
            return '"' + "".join(parts) + '"'
        return compact(v)

    return encode(data)


def fingerprint(data, *, include_null=False):
    return hashlib.sha256(encoded(data, include_null=include_null).encode()).hexdigest()


class Storage:
    def __init__(self, workspace):
        self.workspace = workspace
        self.state = workspace / ".llm-huddle"
        self.state.mkdir(parents=True, exist_ok=True)
        schemas = dict(SCHEMAS)
        for name, source in (
            ("chat-connections", "chats"),
            ("native-destinations", "destinations"),
            ("planning", "policies"),
            ("project-planning", "connections"),
        ):
            schemas[name] = (
                schemas.get(name, "") + (Path(__file__).parent / "schema" / (source + ".sql")).read_text()
            )
        for name, schema in schemas.items():
            with closing(sqlite3.connect(self.state / (name + ".db"))) as db:
                db.execute("PRAGMA journal_mode=WAL")
                db.executescript(schema)

    @contextmanager
    def transaction(self, name):
        with closing(sqlite3.connect(self.state / (name + ".db"), timeout=10)) as db, db:
            if name == "collaboration":
                db.execute("ATTACH DATABASE ? AS planning", (str(self.state / "planning.db"),))
                db.execute("""CREATE TEMP VIEW visible_projects AS SELECT p.* FROM collaboration_projects p WHERE NOT EXISTS
                              (SELECT 1 FROM planning.workspace_trash t WHERE t.project=p.project_id AND t.thread='' AND t.active=1)""")
                db.execute("""CREATE TEMP VIEW visible_invitations AS SELECT i.invitation_id,i.project_id,CASE WHEN t.deleted IS NOT NULL
                           AND julianday(json_extract(i.payload_json,'$.createdAtUtc'))<=julianday(t.deleted)
                           AND json_extract(i.payload_json,'$.state') IN ('Ready','Started','Pending')
                           THEN json_remove(json_set(i.payload_json,'$.state','Revoked'),'$.consentGrantId','$.consentScope')
                           ELSE i.payload_json END AS payload_json FROM collaboration_invitations i LEFT JOIN planning.workspace_trash t
                           ON i.project_id=t.project AND t.thread='' WHERE coalesce(t.active,0)=0""")
            db.execute("BEGIN IMMEDIATE")
            yield db

    def projects(self):
        with self.transaction("planning") as plan:
            hidden = {
                r[0]
                for r in plan.execute("SELECT project FROM workspace_trash WHERE thread='' AND active=1")
            }
        with self.transaction("collaboration") as db:
            return [
                json.loads(row[1])
                for row in db.execute("SELECT project_id,payload_json FROM collaboration_projects")
                if row[0] not in hidden
            ]

    def project(self, project_id):
        project = next((p for p in self.projects() if p["projectId"] == project_id), None)
        if project is None:
            raise LookupError("Project unavailable.")
        if project["requestedByUserId"] != OWNER:
            raise PermissionError("Only the requesting owner may manage this project.")
        return project

    def create_project(
        self,
        name,
        request_id,
        description=None,
        kind="Implementation",
        branch=None,
        owner=OWNER,
        creator="llm-huddle",
    ):
        bounded(name, 20000)
        bounded(request_id, 256)
        if kind not in ("Implementation", "Research", "Branch"):
            raise ValueError("Invalid project kind.")
        if kind == "Branch":
            bounded(branch, 20000)
        description = description or "Project created by the local owner."
        terms = dict(
            name=name,
            kind=kind,
            description=description,
            requestedByUserId=bounded(owner, 256),
            requestId=request_id,
            creatorAgentId=creator,
        )
        if branch is not None:
            terms["branch"] = branch
        digest = fingerprint(dict(operation="project.create", input=terms))
        with self.transaction("collaboration") as db:
            row = db.execute(
                "SELECT fingerprint,result_json FROM collaboration_commands WHERE request_id=?",
                (request_id,),
            ).fetchone()
            if row:
                if row[0] != digest:
                    raise Conflict("Request ID already used with different terms.")
                previous = db.execute(
                    "SELECT payload_json FROM visible_projects WHERE project_id=?",
                    (json.loads(row[1])["projectId"],),
                ).fetchone()
                if not previous:
                    raise LookupError("Project unavailable.")
                return json.loads(previous[0])
            project = {k: v for k, v in terms.items() if k != "requestId"}
            project.update(projectId=uuid4().hex, createdAtUtc=now())
            db.execute(
                "INSERT INTO collaboration_projects VALUES(?,?)", (project["projectId"], compact(project))
            )
            db.execute(
                "INSERT INTO collaboration_commands VALUES(?,?,?)", (request_id, digest, compact(project))
            )
            return project

    def agents(self):
        with self.transaction("huddle") as db:
            return [
                json.loads(r[0]) for r in db.execute("SELECT payload_json FROM agents ORDER BY agent_id")
            ]

    def remote_agents(self):
        """Agents that the .NET edition runs on another computer. This edition must not start them here."""
        with self.transaction("native-destinations") as db:
            known = db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='remote_agents'")
            return {r[0] for r in db.execute("SELECT agent FROM remote_agents")} if known.fetchone() else set()

    def register(self, identity, model_family, model_id, billing, display_name):
        families = ("Claude", "CodexGpt", "Gemini", "DeepSeek", "OpenRouter", "OllamaLocal", "Custom")
        modes = ("SubscriptionInteractive", "SubscriptionCli", "MeteredApi", "LocalFree")
        aliases = {
            "codex": "CodexGpt",
            "gpt": "CodexGpt",
            "openai": "CodexGpt",
            "anthropic": "Claude",
            "google": "Gemini",
            "local": "OllamaLocal",
            "ollama": "OllamaLocal",
        }
        model_family = aliases.get(model_family.strip().lower(), model_family)
        ts = now()
        record = dict(
            agentId=identity,
            displayName=(display_name or identity).strip(),
            family=next((v for v in families if v.lower() == model_family.lower()), "Custom"),
            modelId=bounded(model_id, 1024).strip(),
            billing=next((v for v in modes if v.lower() == billing.lower()), modes[0]),
            workspaceRoot=str(self.workspace),
            registeredAtUtc=ts,
            lastHeartbeatUtc=ts,
        )
        with self.transaction("huddle") as db:
            db.execute("INSERT OR REPLACE INTO agents VALUES(?,?,?)", (identity, compact(record), ts))
        return record
