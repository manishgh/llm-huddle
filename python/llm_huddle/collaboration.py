"""Two-party invitations, revision-bound acceptances and owner consent grants."""

import json
from urllib.parse import urlsplit
from uuid import uuid4

from .storage import Conflict, OWNER, bounded, compact, fingerprint, now

TERMINAL = {"Denied", "Revoked", "Completed", "Declined"}
SCOPES = ["Once", "Project", "PairAlways"]


def party(i, a):
    return a.lower() in (i["inviterAgentId"].lower(), i["inviteeAgentId"].lower())


def pair(i):
    return fingerprint(sorted([i["inviterAgentId"].upper(), i["inviteeAgentId"].upper()]))


def read(db, table, column, key):
    row = db.execute(f"SELECT payload_json FROM {table} WHERE {column}=?", (key,)).fetchone()
    if not row:
        raise LookupError("Record unavailable.")
    return json.loads(row[0])


def invitations(db):
    return [json.loads(r[0]) for r in db.execute("SELECT payload_json FROM visible_invitations")]


def save(db, i):
    db.execute(
        "INSERT OR REPLACE INTO collaboration_invitations VALUES(?,?,?)",
        (i["invitationId"], i["projectId"], compact(i)),
    )


def log(db, i, kind, actor, identity, message=None, data=None, chat=None):
    e = dict(
        sequence=0,
        eventId=uuid4().hex,
        projectId=i["projectId"],
        invitationId=i["invitationId"],
        kind=kind,
        actorKind=actor,
        actorId=identity,
        revision=i["revision"],
        createdAtUtc=now(),
    )
    if message:
        e["message"] = message
    if data:
        e["dataJson"] = compact(data)
    if chat:
        e["hostChat"] = chat
    db.execute(
        "INSERT INTO collaboration_events(invitation_id,payload_json) VALUES(?,?)",
        (i["invitationId"], compact(e)),
    )


def grants(db, i):
    values = (json.loads(r[0]) for r in db.execute("SELECT payload_json FROM collaboration_grants"))
    matching = [
        g
        for g in values
        if g["active"]
        and g["userId"] == i["requestedByUserId"]
        and g["pairKey"] == pair(i)
        and (
            g["scope"] == "PairAlways"
            or g["scope"] == "Project"
            and g["projectId"] == i["projectId"]
            or g["scope"] == "Once"
            and g["invitationId"] == i["invitationId"]
            and g["revision"] == i["revision"]
            and g["termsHash"] == fingerprint(i["terms"])
        )
    ]
    return sorted(matching, key=lambda g: SCOPES.index(g["scope"]))


def refresh(db, i):
    if i["state"] in TERMINAL:
        return i
    matches = grants(db, i)
    if matches:
        i.update(consentGrantId=matches[0]["grantId"], consentScope=matches[0]["scope"])
    else:
        i.pop("consentGrantId", None)
        i.pop("consentScope", None)
    if i["state"] == "Started":
        if not matches:
            i["state"] = "Revoked"
    else:
        i["state"] = "Ready" if matches and i["inviterAccepted"] and i["inviteeAccepted"] else "Pending"
    return i


def validate_terms(terms):
    for k in ("inviterRole", "inviteeRole", "work"):
        bounded(terms[k], 100000)
    return {k: v for k, v in terms.items() if v is not None}


def validate_chat(chat):
    if chat is not None:
        bounded(chat["host"], 256)
        bounded(chat["chatId"], 512)
        if chat.get("url") and urlsplit(chat["url"]).scheme not in ("https", "http"):
            raise ValueError("Invalid chat URL.")
    return chat


class Collaboration:
    def __init__(self, store):
        self.store = store

    def change(self, op, request, terms, apply):
        bounded(request, 256)
        digest = fingerprint(dict(operation=op, input=terms))
        with self.store.transaction("collaboration") as db:
            prior = db.execute(
                "SELECT fingerprint,result_json FROM collaboration_commands WHERE request_id=?", (request,)
            ).fetchone()
            if prior:
                if prior[0] != digest:
                    raise Conflict("Request ID already used with different terms.")
                return refresh(
                    db,
                    read(db, "visible_invitations", "invitation_id", json.loads(prior[1])["invitationId"]),
                )
            i = apply(db)
            save(db, i)
            db.execute("INSERT INTO collaboration_commands VALUES(?,?,?)", (request, digest, compact(i)))
            return i

    def projects(self, agent):
        with self.store.transaction("collaboration") as db:
            ids = {i["projectId"] for i in invitations(db) if party(i, agent)}
            return [
                p
                for (r,) in db.execute("SELECT payload_json FROM visible_projects")
                if (p := json.loads(r))["creatorAgentId"].lower() == agent.lower() or p["projectId"] in ids
            ]

    def invite(self, project, owner, agent, peer, terms, request, chat=None):
        bounded(peer, 256)
        if peer.strip() != peer or agent.lower() == peer.lower():
            raise ValueError("Choose a distinct agent.")
        terms = validate_terms(terms)
        validate_chat(chat)
        data = dict(
            projectId=project,
            requestedByUserId=owner,
            inviterAgentId=agent,
            inviteeAgentId=peer,
            terms=terms,
            requestId=request,
            hostChat=chat,
        )

        def apply(db):
            p = read(db, "visible_projects", "project_id", project)
            if (
                p["requestedByUserId"] != owner
                or p["creatorAgentId"].lower() != agent
                and not any(i["projectId"] == project and party(i, agent) for i in invitations(db))
            ):
                raise PermissionError("Inviter is outside the project.")
            ts = now()
            i = dict(
                invitationId=uuid4().hex,
                projectId=project,
                requestedByUserId=owner,
                inviterAgentId=agent,
                inviteeAgentId=peer,
                terms=terms,
                revision=1,
                inviterAccepted=False,
                inviteeAccepted=False,
                state="Pending",
                createdAtUtc=ts,
                updatedAtUtc=ts,
            )
            log(db, i, "invitation.created", "Agent", agent, data=terms, chat=chat)
            return refresh(db, i)

        return self.change("invitation.create", request, data, apply)

    def act(self, op, iid, agent, rev, request, payload):
        def apply(db):
            i = refresh(db, read(db, "visible_invitations", "invitation_id", iid))
            if not party(i, agent):
                raise PermissionError("This agent is not a participant.")
            if rev is not None and i["revision"] != rev:
                raise Conflict("Review the current revision.")
            state = i["state"]
            if op in ("terms.accept", "terms.propose", "invitation.decline") and state not in (
                "Pending",
                "Ready",
            ):
                if not (op == "invitation.decline" and state == "Declined"):
                    raise Conflict("Negotiation is closed.")
            kind = None
            if op == "terms.accept":
                field = "inviterAccepted" if i["inviterAgentId"].lower() == agent else "inviteeAccepted"
                if not i[field]:
                    kind = "terms.accepted"
                i[field] = True
            elif op == "terms.propose":
                i.update(
                    terms=validate_terms(payload["terms"]),
                    revision=i["revision"] + 1,
                    inviterAccepted=False,
                    inviteeAccepted=False,
                    state="Pending",
                )
                kind = "terms.proposed"
            elif op == "conversation.comment":
                if state in TERMINAL:
                    raise Conflict("Invitation is closed.")
                bounded(payload["message"], 100000)
                validate_chat(payload.get("hostChat"))
                kind = op
            else:
                required, target = {
                    "collaboration.start": ("Ready", "Started"),
                    "collaboration.complete": ("Started", "Completed"),
                    "invitation.decline": (state, "Declined"),
                }[op]
                if state != target:
                    if state != required:
                        raise Conflict("This action requires current consent and participant agreement.")
                    i["state"] = target
                    kind = op.rsplit(".", 1)[0] + "." + target.lower()
            if kind:
                log(
                    db,
                    i,
                    kind,
                    "Agent",
                    agent,
                    payload.get("message") or payload.get("reason"),
                    payload.get("terms"),
                    payload.get("hostChat"),
                )
            i["updatedAtUtc"] = now()
            return refresh(db, i)

        return self.change(
            op, request, dict(invitationId=iid, agentId=agent, expectedRevision=rev, payload=payload), apply
        )

    def decide(self, iid, b):
        rev, decision, scope = b["expectedRevision"], b["decision"], b["scope"]
        if (
            scope not in SCOPES
            or decision not in ("Approve", "Revoke", "Deny")
            or decision == "Deny"
            and scope != "Once"
        ):
            raise ValueError("Choose a supported decision and consent scope.")
        reason = b.get("reason")

        def apply(db):
            i = read(db, "visible_invitations", "invitation_id", iid)
            if i["requestedByUserId"] != OWNER:
                raise PermissionError("Only the requesting owner may decide.")
            if i["revision"] != rev:
                raise Conflict("Review the latest terms.")
            if decision == "Deny" and i["state"] == "Denied":
                return i
            if decision != "Revoke" and i["state"] in TERMINAL | {"Started"}:
                raise Conflict("This decision is unavailable.")
            if decision == "Approve":
                if not any(g["scope"] == scope for g in grants(db, i)):
                    g = dict(grantId=uuid4().hex, userId=OWNER, pairKey=pair(i), scope=scope, active=True)
                    if scope == "Project":
                        g["projectId"] = i["projectId"]
                    if scope == "Once":
                        g.update(invitationId=iid, revision=rev, termsHash=fingerprint(i["terms"]))
                    db.execute("INSERT INTO collaboration_grants VALUES(?,?)", (g["grantId"], compact(g)))
                    log(
                        db,
                        i,
                        "consent.approved",
                        "Human",
                        OWNER,
                        reason,
                        dict(grantId=g["grantId"], scope=scope),
                    )
                refresh(db, i)
            elif decision == "Deny":
                i["state"] = "Denied"
                log(db, i, "consent.denied", "Human", OWNER, reason)
            else:
                for gid, raw in db.execute(
                    "SELECT grant_id,payload_json FROM collaboration_grants"
                ).fetchall():
                    g = json.loads(raw)
                    if (
                        g["active"]
                        and g["userId"] == OWNER
                        and g["pairKey"] == pair(i)
                        and g["scope"] == scope
                        and (scope != "Project" or g["projectId"] == i["projectId"])
                        and (scope != "Once" or g["invitationId"] == iid)
                    ):
                        g["active"] = False
                        db.execute(
                            "UPDATE collaboration_grants SET payload_json=? WHERE grant_id=?",
                            (compact(g), gid),
                        )
                seen = False
                for other in invitations(db):
                    if (
                        other["state"] in TERMINAL
                        or other["requestedByUserId"] != OWNER
                        or pair(other) != pair(i)
                        or scope == "Project"
                        and other["projectId"] != i["projectId"]
                        or scope == "Once"
                        and other["invitationId"] != iid
                    ):
                        continue
                    other.update(state="Revoked", updatedAtUtc=now())
                    other.pop("consentScope", None)
                    other.pop("consentGrantId", None)
                    save(db, other)
                    log(db, other, "consent.revoked", "Human", OWNER, reason, dict(scope=scope))
                    if other["invitationId"] == iid:
                        i, seen = other, True
                if not seen:
                    log(db, i, "consent.revoked", "Human", OWNER, reason, dict(scope=scope))
            i["updatedAtUtc"] = now()
            return i

        return self.change(
            "operator.decision",
            b["requestId"],
            dict(
                invitationId=iid,
                expectedRevision=rev,
                decision=decision,
                scope=scope,
                authenticatedUserId=OWNER,
                reason=reason,
            ),
            apply,
        )

    def conversation(self, iid, agent=None):
        with self.store.transaction("collaboration") as db:
            i = read(db, "visible_invitations", "invitation_id", iid)
            if agent and not party(i, agent):
                raise PermissionError("This agent is not a participant.")
            return dict(
                project=read(db, "visible_projects", "project_id", i["projectId"]),
                invitation=refresh(db, i),
                events=[
                    dict(json.loads(r), sequence=s)
                    for s, r in db.execute(
                        "SELECT sequence,payload_json FROM collaboration_events WHERE invitation_id=? ORDER BY sequence",
                        (iid,),
                    )
                ],
            )

    def inbox(self, project=None, agent=None):
        with self.store.transaction("collaboration") as db:
            rows = [
                refresh(db, i)
                for i in invitations(db)
                if (not project or project == i["projectId"])
                and (not agent or party(i, agent) and i["state"] not in TERMINAL)
            ]
            return sorted(rows, key=lambda i: i["updatedAtUtc"], reverse=not agent)

    def summary(self, conv):
        i = conv["invitation"]
        both = i["inviterAccepted"] and i["inviteeAccepted"]
        pending = i["state"] not in TERMINAL | {"Started"} and not i.get("consentGrantId")
        return dict(
            project=conv["project"],
            invitation=i,
            eventCount=len(conv["events"]),
            statusLabel=i["state"],
            humanAuthorization=i.get("consentScope") or "No current grant",
            participantAgreement="Both accepted" if both else "Awaiting agreement",
            needsHumanApproval=pending,
            requesterMatchesOperator=i["requestedByUserId"] == OWNER,
            reportedHostChat=next(
                (e["hostChat"] for e in reversed(conv["events"]) if e.get("hostChat")), None
            ),
        )
