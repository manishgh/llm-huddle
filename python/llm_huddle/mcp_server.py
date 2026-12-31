"""MCP tools bound to the identity verified by the HTTP transport."""

from contextvars import ContextVar
import hashlib
import json
import re
import time
from typing_extensions import TypedDict
from uuid import uuid4

from mcp.server.fastmcp import FastMCP

from .planning import lookup
from .storage import Conflict, bounded, compact as compact_json, now

principal = ContextVar("huddle_agent")
tool_set = ContextVar("huddle_tools", default="all")
REMINDER = "Propose your own role and accept the current revision. Work needs owner approval."


class PlannedRole(TypedDict):
    agentId: str
    role: str
    contribution: str


class WakeReceipts:
    def __init__(self, storage):
        self.store = storage
        with storage.transaction("planning") as db:
            db.execute("""CREATE TABLE IF NOT EXISTS planning_wake_receipts(huddle TEXT NOT NULL,agent TEXT NOT NULL,
                request TEXT NOT NULL,revision INTEGER NOT NULL,mode TEXT NOT NULL,lease TEXT NOT NULL,payload TEXT NOT NULL,
                PRIMARY KEY(huddle,agent,request))""")

    @staticmethod
    def unpack(payload):
        return {k[0].lower() + k[1:]: v for k, v in json.loads(payload).items()}

    def history(self, huddle):
        with self.store.transaction("planning") as db:
            return [
                self.unpack(r[0])
                for r in db.execute(
                    "SELECT payload FROM planning_wake_receipts WHERE huddle=? ORDER BY rowid DESC LIMIT 128",
                    (huddle,),
                )
            ]

    def record(self, agent, huddle, revision, request, mode, status, lease):
        bounded(request, 256)
        if mode not in ("text", "antigravity", "antigravity-approved") or status not in (
            "attempted",
            "accepted",
            "failed",
            "uncertain",
        ):
            raise ValueError("Invalid delivery mode or status.")
        key = (huddle, agent, request)
        with self.store.transaction("planning") as db:
            h = lookup(db, huddle)
            if not any(p["agentId"] == agent for p in h["participants"]):
                raise PermissionError("Participant identity required.")
            prior = db.execute(
                "SELECT revision,mode,lease,payload FROM planning_wake_receipts WHERE huddle=? AND agent=? AND request=?",
                key,
            ).fetchone()
            if status == "attempted":
                authorized = (
                    h["workAuthorized"]
                    if mode == "antigravity-approved"
                    else h["state"] in ("Planning", "ChangesRequested")
                )
                if not authorized or h["revision"] != revision:
                    raise Conflict("Delivery requires the current authorized revision.")
                if prior:
                    if prior[:2] != (revision, mode):
                        raise Conflict("Delivery terms changed.")
                    return dict(receipt=self.unpack(prior[3]), lease="", acquired=False)
                if (
                    db.execute(
                        "SELECT count(*) FROM planning_wake_receipts WHERE huddle=? AND agent=?", key[:2]
                    ).fetchone()[0]
                    >= 128
                ):
                    raise Conflict("Delivery limit reached.")
                # On-disk wake receipts use the .NET record's PascalCase property names.
                receipt = dict(
                    HuddleId=huddle,
                    AgentId=agent,
                    Revision=revision,
                    RequestId=request,
                    Mode=mode,
                    Status=status,
                    UpdatedAtUtc=now(),
                )
                lease = uuid4().hex
                db.execute(
                    "INSERT INTO planning_wake_receipts VALUES(?,?,?,?,?,?,?)",
                    (*key, revision, mode, lease, compact_json(receipt)),
                )
                return dict(receipt=self.unpack(compact_json(receipt)), lease=lease, acquired=True)
            if not prior or prior[:3] != (revision, mode, lease):
                raise PermissionError("Invalid delivery lease.")
            receipt = json.loads(prior[3])
            if receipt["Status"] == "attempted":
                receipt.update(Status=status, UpdatedAtUtc=now())
                db.execute(
                    "UPDATE planning_wake_receipts SET payload=? WHERE huddle=? AND agent=? AND request=?",
                    (compact_json(receipt), *key),
                )
            elif receipt["Status"] != status:
                raise Conflict("Delivery already recorded.")
            return self.unpack(compact_json(receipt))


WORK_TOOLS = (
    "huddle_plan_inbox huddle_plan_read huddle_plan_discuss huddle_plan_step huddle_plan_receipt huddle_plan_review"
    " huddle_plan_checkpoint huddle_blackboard_get huddle_blackboard_put"
).split()


def listed(name, tools, identity):
    """Which tools a connection sees. This limits what is listed, not what is allowed."""
    if name in ("huddle_task", "huddle_answer") and identity != "antigravity":
        return False
    if tools == "chat":
        return name in ("huddle_plan_read", "huddle_blackboard_get")
    if tools == "work":
        return name in WORK_TOOLS
    if tools == "threads":
        return name == "huddle_register" or name.startswith(("huddle_plan_", "huddle_blackboard_")) and name != "huddle_plan_delivery"
    return True


class HuddleTools(FastMCP):
    async def list_tools(self):
        return [t for t in await super().list_tools() if listed(t.name, tool_set.get(), principal.get())]


def build_mcp(store, plans, wakes, listeners, hosts, scheme, calls):
    from mcp.server.transport_security import TransportSecuritySettings

    settings = TransportSecuritySettings(
        enable_dns_rebinding_protection=True,
        # The server checks the address first. An agent on another computer uses a port of that computer.
        allowed_hosts=[*sorted(hosts), "127.0.0.1:*"],
        allowed_origins=[scheme + "://" + name for name in hosts],
    )
    server = HuddleTools(
        "llm-huddle",
        stateless_http=True,
        json_response=True,
        streamable_http_path="/mcp",
        transport_security=settings,
    )

    def agent():
        identity = principal.get()
        if identity.startswith("api-"):
            raise PermissionError("Use a native agent.")
        return identity

    def receipt_json(h, is_compact=False):
        if is_compact:
            return compact_json(
                dict(
                    ok=True,
                    huddleId=h["huddleId"],
                    revision=h["revision"],
                    state=h["state"],
                    leaderAgentId=h.get("leaderAgentId"),
                    workAuthorized=h["workAuthorized"],
                    lastEventSequence=h.get("lastEventSequence", 0),
                )
            )
        return compact_json(dict(huddle=h, workAuthorized=h["workAuthorized"], reminder=REMINDER))

    def change(op, huddle, request, is_compact=False, **terms):
        h = plans.act("agent." + op, request, dict(agentId=agent(), huddleId=huddle, **terms))
        return receipt_json(h, is_compact)

    @server.tool()
    def huddle_register(
        modelFamily: str,
        modelId: str,
        agentId: str | None = None,
        billingMode: str = "SubscriptionInteractive",
        displayName: str | None = None,
    ) -> str:
        """Register this host under the agent name of its connection."""
        if agentId is not None and agentId.lower() != principal.get():
            raise PermissionError("Agent identity mismatch.")
        return compact_json(store.register(principal.get(), modelFamily, modelId, billingMode, displayName))

    @server.tool()
    def huddle_plan_inbox() -> str:
        """List planning invitations for this agent."""
        return compact_json(dict(items=plans.list(agent=agent()), reminder=REMINDER))

    @server.tool()
    def huddle_plan_read(
        huddleId: str,
        afterSequence: int | None = None,
        compact: bool = False,
    ) -> str:
        """Read the selected huddle and its progress history, optionally as a compact delta."""
        conv = plans.conversation(huddleId, agent=agent())
        if afterSequence is None and not compact:
            return compact_json(dict(conversation=conv, reminder=REMINDER))
        delta_from = max(0, afterSequence or 0)
        conv["events"] = [e for e in conv["events"] if e["sequence"] > delta_from]
        payload = dict(
            conversation=conv,
            deltaFromSequence=delta_from,
            lastEventSequence=conv["huddle"].get("lastEventSequence", 0),
            blackboard=plans.blackboard_list(huddleId),
        )
        if not compact:
            payload["reminder"] = REMINDER
        return compact_json(payload)

    @server.tool()
    def huddle_plan_role(
        huddleId: str,
        expectedRevision: int,
        role: str,
        contribution: str,
        requestId: str,
        compact: bool = False,
    ) -> str:
        """Propose your own role and accept the resulting revision."""
        return change(
            "propose_role",
            huddleId,
            requestId,
            is_compact=compact,
            expectedRevision=expectedRevision,
            role=role,
            contribution=contribution,
        )

    @server.tool()
    def huddle_plan_draft(huddleId: str, expectedRevision: int, roles: list[PlannedRole], requestId: str, compact: bool = True) -> str:
        """Leader only: propose the whole plan at once, with your own role and one for each participant without a role. It creates
        one new revision and accepts it for you. The others must still accept it or correct it with huddle_plan_role."""
        planned = [dict(r) for r in roles]
        return change("draft_plan", huddleId, requestId, is_compact=compact, expectedRevision=expectedRevision, roles=planned)

    @server.tool()
    def huddle_plan_step(huddleId: str, approvedRevision: int, status: str, summary: str, requestId: str) -> str:
        """Report your own approved assignment as running, blocked or done. Include evidence or the blocker in summary."""
        return change("step", huddleId, requestId, True, approvedRevision=approvedRevision, status=status, summary=summary)

    @server.tool()
    def huddle_plan_receipt(
        huddleId: str, expectedRevision: int, eventId: str, status: str, requestId: str, answer: str | None = None
    ) -> str:
        """For an event addressed to you, report received, acknowledged or answered. Include answer for answered."""
        terms = dict(expectedRevision=expectedRevision, eventId=eventId, status=status, answer=answer)
        return change("handoff", huddleId, requestId, True, **terms)

    def antigravity():
        if agent() != "antigravity":
            raise PermissionError("This connection belongs to another agent.")

    @server.tool()
    def huddle_task(callId: str) -> str:
        """Read the full text of a Huddle message that was too long to send."""
        antigravity()
        return calls.task(callId) or "Huddle no longer waits for this. Stop here."

    @server.tool()
    def huddle_answer(callId: str, answer: str) -> str:
        """Hand in your complete final answer to a Huddle message."""
        antigravity()
        if not answer.strip():
            return "Write the answer first."
        if len(answer) > 100_000:
            return "Shorten the answer to 100000 characters."
        return "Delivered." if calls.answer(callId, answer) else "Huddle no longer waits for this answer. Do not send it again."

    @server.tool()
    def huddle_plan_accept(
        huddleId: str,
        expectedRevision: int,
        requestId: str,
        compact: bool = False,
    ) -> str:
        """Accept the exact combined plan."""
        return change("accept", huddleId, requestId, is_compact=compact, expectedRevision=expectedRevision)

    @server.tool()
    def huddle_plan_suggest(
        huddleId: str,
        expectedRevision: int,
        peerAgentId: str,
        role: str,
        contribution: str,
        requestId: str,
        compact: bool = False,
    ) -> str:
        """Suggest a role to another participant."""
        return change(
            "suggest_role",
            huddleId,
            requestId,
            is_compact=compact,
            expectedRevision=expectedRevision,
            peerAgentId=peerAgentId,
            role=role,
            contribution=contribution,
        )

    @server.tool()
    def huddle_plan_discuss(
        huddleId: str,
        message: str,
        requestId: str,
        expectedRevision: int | None = None,
        approvedRevision: int | None = None,
        mentions: list[str] | None = None,
        compact: bool = False,
    ) -> str:
        """Post planning discussion or progress for an approved revision."""
        extra = dict(mentions=mentions) if mentions is not None else {}
        if approvedRevision is not None:
            if expectedRevision is not None:
                raise ValueError("Choose one revision guard.")
            return change(
                "discuss_approved",
                huddleId,
                requestId,
                is_compact=compact,
                message=message,
                approvedRevision=approvedRevision,
                **extra,
            )
        return change(
            "discuss_planning" if expectedRevision is not None else "discuss",
            huddleId,
            requestId,
            is_compact=compact,
            message=message,
            planningRevision=expectedRevision,
            **extra,
        )

    @server.tool()
    def huddle_plan_review(
        huddleId: str,
        approvedRevision: int,
        targetAgentId: str,
        verdict: str,
        summary: str,
        requestId: str,
        artifactRef: str | None = None,
        compact: bool = False,
    ) -> str:
        """Post a cross-model peer review on another participant's work during an approved revision."""
        extra = dict(artifactRef=artifactRef) if artifactRef is not None else {}
        return change(
            "review",
            huddleId,
            requestId,
            is_compact=compact,
            approvedRevision=approvedRevision,
            targetAgentId=targetAgentId,
            verdict=verdict,
            summary=summary,
            **extra,
        )

    @server.tool()
    def huddle_plan_checkpoint(
        huddleId: str,
        approvedRevision: int,
        question: str,
        proposedAction: str,
        requestId: str,
        compact: bool = False,
    ) -> str:
        """Request a mid-work checkpoint decision from the human owner without revoking approval."""
        return change(
            "checkpoint",
            huddleId,
            requestId,
            is_compact=compact,
            approvedRevision=approvedRevision,
            question=question,
            proposedAction=proposedAction,
        )

    @server.tool()
    def huddle_blackboard_put(
        huddleId: str,
        key: str,
        title: str,
        content: str,
        requestId: str,
        contentType: str = "text/markdown",
    ) -> str:
        """Publish or update a shared artifact on the huddle blackboard."""
        h, summary = plans.blackboard_put(
            huddleId,
            key,
            title,
            content,
            requestId,
            content_type=contentType,
            actor_kind="Agent",
            actor_id=agent(),
        )
        return compact_json(
            dict(
                ok=True,
                huddleId=h["huddleId"],
                **summary,
                entry=summary,
                lastEventSequence=h.get("lastEventSequence", 0),
            )
        )

    @server.tool()
    def huddle_blackboard_get(
        huddleId: str,
        key: str | None = None,
    ) -> str:
        """List blackboard summaries for a huddle or fetch a single blackboard entry by key."""
        identity = agent()
        if key is None or not key.strip():
            return compact_json(dict(huddleId=huddleId, items=plans.blackboard_list(huddleId, agent=identity)))
        return compact_json(plans.blackboard_get(huddleId, key, agent=identity))

    @server.tool()
    def huddle_plan_invite(
        projectId: str,
        goal: str,
        requestId: str,
        peerAgentId: str | None = None,
        peerAgentIds: list[str] | None = None,
    ) -> str:
        """Invite between one and seven registered native peers into a project you already participate in."""
        identity = agent()
        if not plans.list(project=projectId, agent=identity):
            raise PermissionError("Project unavailable to this participant.")
        peers = []
        if peerAgentId is not None and peerAgentId.strip():
            peers.append(peerAgentId.strip())
        if peerAgentIds is not None:
            if not isinstance(peerAgentIds, list) or any(
                not isinstance(p, str) or not p.strip() for p in peerAgentIds
            ):
                raise ValueError("Supply valid peer agent IDs.")
            for p in peerAgentIds:
                item = p.strip()
                if item not in peers:
                    peers.append(item)
        if not 1 <= len(peers) <= 7:
            raise ValueError("Invite between one and seven native peers.")
        h = plans.create(projectId, goal, [identity, *peers], requestId, initiator=identity)
        return compact_json(dict(huddle=h, workAuthorized=h["workAuthorized"], reminder=REMINDER))

    @server.tool()
    async def huddle_plan_wait(
        afterCursor: str | None = None,
        timeoutSeconds: int = 15,
        projectId: str | None = None,
        huddleId: str | None = None,
        listenerMode: str | None = None,
    ) -> str:
        """Wait up to 30 seconds for an invitation or revision change."""
        if (
            huddleId
            and not projectId
            or listenerMode not in (None, "text", "antigravity")
            or afterCursor
            and not re.fullmatch("[a-f0-9]{64}", afterCursor)
        ):
            raise ValueError("Invalid listener binding or cursor.")
        identity = agent()
        key = (identity, projectId, huddleId, listenerMode)
        end = time.monotonic() + max(0, min(30, timeoutSeconds))
        listeners[key] += 1
        try:
            while True:
                seen = plans.signal.version
                items = [
                    h
                    for h in plans.list(project=projectId, agent=identity)
                    if not huddleId or h["huddleId"] == huddleId
                ]
                cursor = hashlib.sha256(compact_json(items).encode()).hexdigest()
                remaining = end - time.monotonic()
                if cursor != afterCursor or remaining <= 0:
                    return compact_json(
                        dict(
                            nextCursor=cursor,
                            changed=cursor != afterCursor,
                            items=items if cursor != afterCursor else [],
                            reminder=REMINDER,
                        )
                    )
                await plans.signal.wait(seen, min(2.0, remaining))
        finally:
            listeners[key] -= 1
            if not listeners[key]:
                del listeners[key]

    @server.tool()
    def huddle_plan_delivery(
        huddleId: str,
        expectedRevision: int,
        requestId: str,
        mode: str,
        status: str,
        lease: str | None = None,
    ) -> str:
        """Claim a native delivery before sending. Save its observed outcome with the returned lease."""
        return compact_json(wakes.record(agent(), huddleId, expectedRevision, requestId, mode, status, lease))

    return server
