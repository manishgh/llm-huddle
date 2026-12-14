"""Owner grants for exact chat endpoints, separate from account-level agent tokens."""

from contextvars import ContextVar
import hashlib
import hmac
import re
from uuid import uuid4

from mcp.server.fastmcp import Context

from .storage import Conflict, bounded, compact, now

chat_headers = ContextVar("chat_headers", default=(None, None))
CHAT = "chatId agentId host title projectHint lastActiveUtc".split()
CONNECTION = "connectionId projectId leftChatId rightChatId leftRole rightRole assignment createdAtUtc revokedAtUtc".split()
MESSAGE = "sequence messageId connectionId chatId agentId message createdAtUtc".split()


class Chats:
    def __init__(self, store):
        self.store = store

    def listed(self):
        with self.store.transaction("chat-connections") as db:
            return [
                dict(zip(CHAT, r))
                for r in db.execute(
                    "SELECT chat_id,agent_id,host,title,project_hint,last_active_utc FROM connected_chats ORDER BY last_active_utc DESC,chat_id"
                )
            ]

    def enroll(self, agent, body):
        chat, proof = body["chatId"].lower(), body["proof"].lower()
        if not re.fullmatch("[0-9a-f]{32}", chat) or not re.fullmatch("[0-9a-f]{64}", proof):
            raise ValueError("Invalid endpoint credential.")
        host = bounded(body["host"], 256)
        title = bounded(body["title"], 512)
        hint = body.get("projectHint")
        if hint is not None:
            bounded(hint, 512)
        with self.store.transaction("chat-connections") as db:
            digest = hashlib.sha256((chat + ":" + proof).encode()).digest()
            db.execute(
                "INSERT OR IGNORE INTO connected_chats VALUES(?,?,?,?,?,?,?)",
                (chat, agent, host, title, hint, digest, now()),
            )
            self.authenticate(db, agent, chat, proof)
            row = db.execute(
                "SELECT chat_id,agent_id,host,title,project_hint,last_active_utc FROM connected_chats WHERE chat_id=?",
                (chat,),
            ).fetchone()
            return dict(zip(CHAT, row))

    @staticmethod
    def authenticate(db, agent, chat, proof):
        if not chat or not proof:
            raise PermissionError("An enrolled chat credential is required.")
        row = db.execute(
            "SELECT agent_id,secret_hash FROM connected_chats WHERE chat_id=?", (chat,)
        ).fetchone()
        digest = hashlib.sha256((chat.lower() + ":" + proof.lower()).encode()).digest()
        if not row or row[0].lower() != agent or not hmac.compare_digest(row[1], digest):
            raise PermissionError("Endpoint authentication failed.")
        db.execute("UPDATE connected_chats SET last_active_utc=? WHERE chat_id=?", (now(), chat))

    def owner(self, project, action, body=None, connection=None):
        with self.store.transaction("chat-connections") as db:
            if action == "list":
                return dict(
                    items=[
                        dict(zip(CONNECTION, r))
                        for r in db.execute(
                            "SELECT * FROM chat_connections WHERE project_id=? ORDER BY created_at_utc,connection_id",
                            (project,),
                        )
                    ]
                )
            if action == "grant":
                people = sorted(
                    [
                        (body["leftChatId"], bounded(body["leftRole"], 512)),
                        (body["rightChatId"], bounded(body["rightRole"], 512)),
                    ]
                )
                (left, lrole), (right, rrole) = people
                assignment = bounded(body["assignment"], 100000)
                if (
                    left == right
                    or db.execute(
                        "SELECT COUNT(*) FROM connected_chats WHERE chat_id IN (?,?)", (left, right)
                    ).fetchone()[0]
                    != 2
                ):
                    raise ValueError("Choose two distinct enrolled chats.")
                row = db.execute(
                    "SELECT * FROM chat_connections WHERE project_id=? AND left_chat_id=? AND right_chat_id=? AND revoked_at_utc IS NULL",
                    (project, left, right),
                ).fetchone()
                if row:
                    if row[4:7] != (lrole, rrole, assignment):
                        raise Conflict("Revoke the current assignment before replacing it.")
                    return dict(zip(CONNECTION, row))
                values = (uuid4().hex, project, left, right, lrole, rrole, assignment, now(), None)
                db.execute("INSERT INTO chat_connections VALUES(?,?,?,?,?,?,?,?,?)", values)
                return dict(zip(CONNECTION, values))
            row = db.execute(
                "SELECT * FROM chat_connections WHERE connection_id=? AND project_id=?",
                (connection, project),
            ).fetchone()
            if not row:
                raise LookupError("Connection unavailable.")
            if action == "messages":
                return dict(items=self.messages(db, connection))
            if action == "revoke":
                db.execute(
                    "UPDATE chat_connections SET revoked_at_utc=coalesce(revoked_at_utc,?) WHERE connection_id=?",
                    (now(), connection),
                )
                return dict(
                    zip(
                        CONNECTION,
                        db.execute(
                            "SELECT * FROM chat_connections WHERE connection_id=?", (connection,)
                        ).fetchone(),
                    )
                )
            raise ValueError("Unknown connection action.")

    @staticmethod
    def messages(db, connection):
        return [
            dict(zip(MESSAGE, r))
            for r in db.execute(
                "SELECT * FROM chat_connection_messages WHERE connection_id=? ORDER BY sequence",
                (connection,),
            )
        ]

    def participant(self, ctx, agent, action, connection=None, message=None):
        meta = ctx.request_context.meta
        info = meta.model_dump(by_alias=True) if meta else {}
        chat, proof = chat_headers.get()
        chat = info.get("llm-huddle/chat-id", chat)
        proof = info.get("llm-huddle/chat-proof", proof)
        with self.store.transaction("chat-connections") as db:
            self.authenticate(db, agent, chat, proof)
            if action == "register":
                return compact(dict(chatId=chat))
            rows = db.execute(
                "SELECT * FROM chat_connections WHERE (left_chat_id=? OR right_chat_id=?) AND revoked_at_utc IS NULL ORDER BY created_at_utc",
                (chat, chat),
            ).fetchall()
            if action == "inbox":
                return compact(dict(items=[dict(zip(CONNECTION, r)) for r in rows]))
            row = next((r for r in rows if r[0] == connection), None)
            if not row:
                raise PermissionError("This chat has no active grant.")
            if action == "read":
                return compact(
                    dict(connection=dict(zip(CONNECTION, row)), messages=self.messages(db, connection))
                )
            values = (uuid4().hex, connection, chat, agent, bounded(message, 100000), now())
            seq = db.execute(
                "INSERT INTO chat_connection_messages(message_id,connection_id,chat_id,agent_id,message,created_at_utc) VALUES(?,?,?,?,?,?)",
                values,
            ).lastrowid
            return compact(dict(zip(MESSAGE, (seq, *values))))


def chat_tools(mcp, chats, identity):
    @mcp.tool()
    def huddle_chat_register(
        host: str,
        title: str,
        ctx: Context,
        projectHint: str | None = None,
        huddleHostTicket: str | None = None,
    ) -> str:
        """Confirm an endpoint previously enrolled by the host."""
        return chats.participant(ctx, identity.get(), "register")

    @mcp.tool()
    def huddle_chat_inbox(ctx: Context, huddleHostTicket: str | None = None) -> str:
        """List active assignments for this exact chat."""
        return chats.participant(ctx, identity.get(), "inbox")

    @mcp.tool()
    def huddle_chat_read(connectionId: str, ctx: Context, huddleHostTicket: str | None = None) -> str:
        """Read the assignment and messages shared on this connection."""
        return chats.participant(ctx, identity.get(), "read", connectionId)

    @mcp.tool()
    def huddle_chat_send(
        connectionId: str, message: str, ctx: Context, huddleHostTicket: str | None = None
    ) -> str:
        """Send a message on the approved chat connection."""
        return chats.participant(ctx, identity.get(), "send", connectionId, message)
