"""Versioned project destinations and owner standing approval policies."""

from datetime import datetime, timezone
from contextlib import nullcontext
import json
from uuid import UUID, uuid4

from .native import folder, public
from .planning import append, lookup, revise, snapshot, visible_ids
from .storage import Conflict, OWNER, compact, fingerprint, now


def ticks(stamp):
    delta = datetime.fromisoformat(stamp).astimezone(timezone.utc) - datetime(1, 1, 1, tzinfo=timezone.utc)
    return ((delta.days * 86400 + delta.seconds) * 1000000 + delta.microseconds) * 10


def defaults(db, project, stamp, agents=None):
    rows = db.execute(
        """SELECT agent,value FROM (SELECT agent,value,row_number() OVER
        (PARTITION BY agent ORDER BY created_ticks DESC,sequence DESC) AS position
        FROM native_project_destination_versions WHERE project=? AND created_ticks<=?) WHERE position=1 AND value IS NOT NULL ORDER BY agent""",
        (project, ticks(stamp)),
    )
    return [json.loads(v) for a, v in rows if agents is None or a in agents]


def materialize(db, h):
    people = [p["agentId"] for p in h["participants"]]
    for value in defaults(db, h["projectId"], h["createdAtUtc"], people):
        value.update(
            Status="pending",
            DispatchedRevision=None,
            Detail="Reusable project destination selected for this approved huddle.",
        )
        db.execute(
            "INSERT OR IGNORE INTO native_destinations VALUES(?,?,?,?,?)",
            (h["projectId"], h["huddleId"], value["AgentId"], compact(value), uuid4().hex),
        )


def matches(scope, route):
    return (
        all(scope.get(k) == route.get(k) for k in ("AgentId", "Host", "Mode"))
        and folder(scope["WorkspacePath"]) == folder(route["WorkspacePath"])
        and (scope["Mode"] == "new" or scope.get("NativeId") == route.get("NativeId"))
        and (scope["AllowWorkspaceEdits"] or not route["AllowWorkspaceEdits"])
    )


def revoke_grants(plan, project, agent=None, route=None):
    rows = plan.execute(
        """SELECT h.payload_json FROM visible_huddles h JOIN project_automatic_approvals a
        ON a.huddle=h.huddle_id AND a.revision=json_extract(h.payload_json,'$.revision')
        WHERE h.project_id=? AND json_extract(h.payload_json,'$.state')='Approved'""",
        (project,),
    ).fetchall()
    for (raw,) in rows:
        h = json.loads(raw)
        # A finished plan in a thread stays as it is. Planning it again would only cost turns.
        if h.get("parentId") and everyone_reported(plan, h):
            continue
        if agent:
            if all(p["agentId"] != agent for p in h["participants"]):
                continue
            policy = get_policy(plan, project)
            if route and policy and any(matches(s, route) for s in policy["Participants"]):
                continue
        revise(h)
        reason = "The standing approval changed. Fresh manual approval is required."
        h.update(
            state="ChangesRequested",
            requiresFreshApproval=True,
            ownerFeedback=reason,
            planningExpiresAtUtc=now(24),
        )
        append(plan, h, "Owner", OWNER, "policy.approval_revoked", reason)


def get_policy(db, project):
    row = db.execute("SELECT value FROM project_approval_policies WHERE project=?", (project,)).fetchone()
    return json.loads(row[0]) if row else None


def policy_json(p):
    if not p:
        return None
    return dict(public(p), participants=[public(s) for s in p["Participants"]])


def scopes_for(h, p):
    """A plan in a chat thread may need only some of the approved agents. A work thread needs exactly the approved team."""
    people = {a["agentId"] for a in h["participants"]}
    return [s for s in p["Participants"] if not h.get("parentId") or s["AgentId"] in people]


def everyone_reported(plan, h):
    done = {
        r[0]
        for r in plan.execute(
            """SELECT json_extract(payload_json,'$.actorId') FROM planning_huddle_events WHERE huddle_id=?
            AND json_extract(payload_json,'$.kind')='work.native_reply' AND json_extract(payload_json,'$.revision')=?""",
            (h["huddleId"], h["revision"]),
        )
    }
    return all(p["agentId"] in done for p in h["participants"])


def valid_policy(h, p, routes, current):
    if (
        not p
        or not p["Enabled"]
        or p["OwnerUserId"] != OWNER
        or h.get("requiresFreshApproval")
        or h.get("requireManualApproval")
    ):
        return False
    scopes = scopes_for(h, p)
    return sorted(s["AgentId"] for s in scopes) == sorted(s["agentId"] for s in h["participants"]) and all(
        any(matches(s, r) for r in routes) and any(matches(s, r) for r in current) for s in scopes
    )


def authorized(plan, db, h, route):
    grant = plan.execute(
        "SELECT policy,version FROM project_automatic_approvals WHERE huddle=? AND revision=?",
        (h["huddleId"], h["revision"]),
    ).fetchone()
    if not grant:
        return True
    p = get_policy(plan, h["projectId"])
    choices = [
        json.loads(r[0])
        for r in db.execute(
            "SELECT value FROM native_destinations WHERE project=? AND huddle=?",
            (h["projectId"], h["huddleId"]),
        )
    ]
    return (
        p
        and grant == (p["PolicyId"], p["Version"])
        and valid_policy(h, p, choices, defaults(db, h["projectId"], now()))
        and any(matches(s, route) for s in p["Participants"])
    )


class Access:
    def __init__(self, store, deliveries):
        self.store = store
        self.deliveries = deliveries

    def destinations(self, project):
        with self.store.transaction("native-destinations") as db:
            items = defaults(db, project, now())
            perms = [
                dict(agentId=a, workspacePath=f, enabled=bool(e))
                for a, f, e in db.execute(
                    "SELECT agent,folder,enabled FROM codex_progress_permissions WHERE project=?",
                    (project,),
                )
            ]
            for d in items:
                if d["Host"] == "codex" and not any(
                    p["agentId"] == d["AgentId"]
                    and folder(p["workspacePath"]) == folder(d["WorkspacePath"])
                    for p in perms
                ):
                    perms.append(
                        dict(agentId=d["AgentId"], workspacePath=d["WorkspacePath"], enabled=False)
                    )
            return dict(items=[public(r) for r in items], progressPermissions=perms)

    def update_destination(self, project, agent, b, remove=False):
        from .delivery import known_chats
        from .native import can_start

        request = b["requestId"]
        UUID(request)
        value = None
        if remove:
            digest = fingerprint(dict(operation="clear-project-default", project=project, agent=agent))
        else:
            if b.get("acknowledgeProjectScope") is not True:
                raise ValueError("Confirm that this applies to future huddles.")
            path = folder(b["workspacePath"])
            host, mode = b["host"], b["mode"]
            native = str(UUID(b["nativeId"])) if mode == "existing" else None
            if mode not in ("new", "existing") or mode == "new" and b.get("nativeId"):
                raise ValueError("Choose a supported destination mode.")
            value = dict(
                AgentId=agent,
                Host=host,
                Mode=mode,
                NativeId=native,
                WorkspacePath=str(path),
                Status="project-default",
                Detail="Reusable work destination for future huddles in this project.",
                OpenUrl=None,
                DispatchedRevision=None,
                AllowWorkspaceEdits=b.get("allowWorkspaceEdits") is True,
            )
            if b.get("forkFrom"):
                value["ForkFrom"] = str(UUID(b["forkFrom"]))
            digest = fingerprint(
                dict(operation="set-project-default", project=project, value=value), include_null=True
            )
        with self.store.transaction("native-destinations") as db:
            prior = db.execute(
                "SELECT fingerprint,value FROM native_project_destination_versions WHERE request=?",
                (request,),
            ).fetchone()
            if prior:
                if prior[0] != digest:
                    raise Conflict("Request ID reused with different destination terms.")
                return public(json.loads(prior[1])) if prior[1] else dict(revoked=True)
            from .antigravity import supports

            valid = not value or (
                supports(self.store, project, "", agent, mode, native, path)
                if host == "antigravity"
                else can_start(host) and (not native or host == "agy" or known_chats(host, path, native))
            )
            if value and (not self.deliveries.registered(agent, host) or not valid or not path.is_dir()):
                raise Conflict("Verify the host, participant, work folder and selected chat.")
            db.execute(
                "INSERT INTO native_project_destination_versions(project,agent,created_ticks,value,request,fingerprint) VALUES(?,?,?,?,?,?)",
                (project, agent, ticks(now()), compact(value) if value else None, request, digest),
            )
            with self.store.transaction("planning") as plan:
                revoke_grants(plan, project, agent, value)
        self.deliveries.plans.signal.pulse()
        return public(value) if value else dict(revoked=True)

    def change_folder(self, project, b):
        from .delivery import known_chats
        from .native import can_start
        from .antigravity import supports

        path = folder(b["workspacePath"]) if b.get("workspacePath") else None
        selected = b["participants"]
        if (
            not isinstance(selected, list)
            or len(selected) > 8
            or len({d["agentId"] for d in selected}) != len(selected)
            or selected
            and not path
            or path
            and not path.is_dir()
        ):
            raise ValueError("Choose an existing folder and up to eight distinct participants.")
        expected = b["expectedPolicyVersion"]
        carry = b.get("carryAutomaticApproval") is True
        with self.store.transaction("native-destinations") as db:
            row = db.execute(
                "SELECT workspace_path FROM project_working_folders WHERE project=?", (project,)
            ).fetchone()
            if (row[0] if row else None) != b.get("expectedWorkspacePath"):
                raise Conflict("The working folder changed. Review it again.")
            saved = {d["AgentId"]: d for d in defaults(db, project, now())}
            moved = set()
            for selection in selected:
                agent = selection["agentId"]
                d = saved.get(agent)
                if not d or any(
                    public(d).get(k) != selection.get(k)
                    for k in ("host", "mode", "workspacePath", "nativeId", "allowWorkspaceEdits")
                ):
                    raise Conflict("The saved work destination changed.")
                if folder(d["WorkspacePath"]) == path:
                    continue
                host, mode, native = d["Host"], d["Mode"], d.get("NativeId")
                valid = (
                    supports(self.store, project, "", agent, mode, native, path)
                    if host == "antigravity"
                    else can_start(host) and (not native or host == "agy" or known_chats(host, path, native))
                )
                if not valid or not self.deliveries.registered(agent, host):
                    raise Conflict("Verify the host and chat in the selected folder.")
                d["WorkspacePath"] = str(path)
                moved.add(agent)
                digest = fingerprint(
                    dict(operation="set-project-default", project=project, value=d), include_null=True
                )
                db.execute(
                    "INSERT INTO native_project_destination_versions(project,agent,created_ticks,value,request,fingerprint) VALUES(?,?,?,?,?,?)",
                    (project, agent, ticks(now()), compact(d), str(uuid4()), digest),
                )
            with self.store.transaction("planning") as plan:
                policy = get_policy(plan, project)
                if selected and (policy["Version"] if policy else 0) != expected:
                    raise Conflict("Review the current approval policy.")
                scopes = policy["Participants"] if policy and policy["Enabled"] else []
                if carry and (
                    not scopes or not {s["AgentId"] for s in scopes} <= {d["agentId"] for d in selected}
                ):
                    raise ValueError("Select every participant in the enabled policy to carry approval.")
                disabled = bool(moved.intersection(s["AgentId"] for s in scopes))
                if disabled:
                    self.set_policy(
                        project,
                        dict(expectedVersion=expected, enabled=False, requestId=str(uuid4())),
                        db,
                        plan,
                    )
            if path:
                db.execute(
                    "INSERT OR REPLACE INTO project_working_folders VALUES(?,?)", (project, str(path))
                )
            else:
                db.execute("DELETE FROM project_working_folders WHERE project=?", (project,))
        if disabled:
            self.deliveries.plans.signal.pulse()
        warning = None
        if disabled and carry:
            new_scopes = [
                dict(
                    public(s),
                    workspacePath=str(path),
                    allowWorkspaceEdits=s["AllowWorkspaceEdits"]
                    and saved[s["AgentId"]]["AllowWorkspaceEdits"],
                )
                for s in scopes
            ]
            try:
                self.set_policy(
                    project,
                    dict(
                        expectedVersion=expected + 1,
                        enabled=True,
                        participants=new_scopes,
                        requestId=str(uuid4()),
                        acknowledgeAutomaticApproval=True,
                    ),
                )
            except ValueError:
                warning = "Folder and saved destinations changed. Review the current approval policy."
        return dict(workspacePath=str(path) if path else None, warning=warning)

    def set_policy(self, project, b, routing=None, planning=None):
        enabled, version, request = b["enabled"], b["expectedVersion"], b["requestId"]
        if type(enabled) != bool or type(version) != int or version < 0:
            raise ValueError("Choose a valid version and approval setting.")
        UUID(request)
        scopes, whole = None, b.get("wholeProject") is True
        with (
            nullcontext(routing) if routing is not None else self.store.transaction("native-destinations")
        ) as db:
            if enabled:
                selected = b["participants"]
                if (
                    b.get("acknowledgeAutomaticApproval") is not True
                    or not (1 if whole else 2) <= len(selected) <= 8
                    or len({s["agentId"] for s in selected}) != len(selected)
                ):
                    raise ValueError("Acknowledge the exact set of native participants.")
                scopes = []
                for s in sorted(selected, key=lambda s: s["agentId"]):
                    d = dict(
                        AgentId=s["agentId"],
                        Host=s["host"],
                        WorkspacePath=str(folder(s["workspacePath"])),
                        Mode=s["mode"],
                        NativeId=s.get("nativeId"),
                        AllowWorkspaceEdits=s.get("allowWorkspaceEdits") is True,
                    )
                    if (
                        not folder(d["WorkspacePath"]).is_dir()
                        or not self.deliveries.registered(d["AgentId"], d["Host"])
                        or not any(matches(d, r) for r in defaults(db, project, now()))
                    ):
                        raise ValueError("Each policy participant needs a matching saved route.")
                    if d["Mode"] == "new" and d["NativeId"]:
                        raise ValueError("New chats cannot name an existing chat.")
                    scopes.append(d)
            terms = dict(
                project=project,
                owner=OWNER,
                expectedVersion=version,
                enabled=enabled,
                scopes=[public(s) for s in scopes] if scopes else None,
            )
            if whole:
                terms["wholeProject"] = True
            digest = fingerprint(terms)
            with (
                nullcontext(planning) if planning is not None else self.store.transaction("planning")
            ) as plan:
                current = get_policy(plan, project)
                replay = plan.execute(
                    "SELECT fingerprint FROM project_approval_policy_requests WHERE request=?", (request,)
                ).fetchone()
                if replay:
                    if replay[0] != digest:
                        raise Conflict("Consent terms changed.")
                    return policy_json(current)
                if (
                    (current["Version"] if current else 0) != version
                    or current
                    and current["OwnerUserId"] != OWNER
                ):
                    raise Conflict("Review the current policy.")
                revoke_grants(plan, project)
                cutoff = plan.execute(
                    "SELECT coalesce(max(sequence),0) FROM planning_huddle_events"
                ).fetchone()[0]
                ts = now()
                p = dict(
                    PolicyId=current["PolicyId"] if current else uuid4().hex,
                    ProjectId=project,
                    Version=version + 1,
                    Enabled=enabled,
                    OwnerUserId=OWNER,
                    EffectiveFromUtc=ts,
                    UpdatedAtUtc=ts,
                    Participants=scopes or (current["Participants"] if current else []),
                    EffectiveAfterSequence=cutoff,
                )
                if whole and enabled:
                    p["WholeProject"] = True
                plan.execute(
                    "INSERT OR REPLACE INTO project_approval_policies VALUES(?,?)", (project, compact(p))
                )
                plan.execute(
                    "INSERT INTO project_approval_policy_versions VALUES(?,?,?)",
                    (p["PolicyId"], p["Version"], compact(p)),
                )
                plan.execute(
                    "INSERT INTO project_approval_policy_requests VALUES(?,?,?)", (request, project, digest)
                )
        if planning is None:
            self.deliveries.plans.signal.pulse()
        return policy_json(p)

    def extend_policy(self, project, added):
        """Adds agents that joined after the owner switched automatic approval on for the whole project."""
        with self.store.transaction("planning") as plan:
            p = get_policy(plan, project)
            if not p or not p["Enabled"] or not p.get("WholeProject") or p["OwnerUserId"] != OWNER:
                return
            known, old = {s["AgentId"] for s in p["Participants"]}, p["Version"]
            missing = [s for s in added if s["AgentId"] not in known]
            if not missing or len(known) + len(missing) > 8:
                return
            p.update(
                Version=old + 1,
                UpdatedAtUtc=now(),
                Participants=sorted(p["Participants"] + missing, key=lambda s: s["AgentId"]),
            )
            plan.execute("UPDATE project_approval_policies SET value=? WHERE project=?", (compact(p), project))
            plan.execute(
                "INSERT INTO project_approval_policy_versions VALUES(?,?,?)", (p["PolicyId"], p["Version"], compact(p))
            )
            plan.execute(
                "UPDATE project_automatic_approvals SET version=? WHERE policy=? AND version=?",
                (p["Version"], p["PolicyId"], old),
            )

    def automatic(self):
        with self.store.transaction("planning") as plan:
            policies = [
                json.loads(r[0])
                for r in plan.execute(
                    "SELECT value FROM project_approval_policies WHERE json_extract(value,'$.Enabled')=1"
                )
            ]
        if not policies:
            return
        owned = {p["projectId"] for p in self.store.projects() if p["requestedByUserId"] == OWNER}
        for p in policies:
            project = p["ProjectId"]
            if project not in owned or any(
                not folder(s["WorkspacePath"]).is_dir()
                or not self.deliveries.registered(s["AgentId"], s["Host"])
                for s in p["Participants"]
            ):
                continue
            approved_any = False
            with (
                self.store.transaction("native-destinations") as db,
                self.store.transaction("planning") as plan,
            ):
                if get_policy(plan, project) != p:
                    continue
                for hid in visible_ids(plan, project):
                    h = lookup(plan, hid)
                    if h["state"] not in ("Planning", "ChangesRequested"):
                        continue
                    if (
                        not h["allAccepted"]
                        or h["state"] == "Expired"
                        or ticks(h["createdAtUtc"]) <= ticks(p["EffectiveFromUtc"])
                    ):
                        continue
                    created = plan.execute(
                        "SELECT min(sequence) FROM planning_huddle_events WHERE huddle_id=?", (hid,)
                    ).fetchone()[0]
                    if created is None or created <= p["EffectiveAfterSequence"]:
                        continue
                    materialize(db, h)
                    routes = [
                        json.loads(r[0])
                        for r in db.execute(
                            "SELECT value FROM native_destinations WHERE project=? AND huddle=?",
                            (project, hid),
                        )
                    ]
                    if not valid_policy(h, p, routes, defaults(db, project, now())):
                        continue
                    h["state"] = "Approved"
                    append(
                        plan,
                        h,
                        "Owner",
                        OWNER,
                        "work.approved",
                        data=dict(
                            snapshot(h),
                            approvalSource="project-standing-policy",
                            policyId=p["PolicyId"],
                            policyVersion=p["Version"],
                        ),
                    )
                    plan.execute(
                        "INSERT INTO project_automatic_approvals VALUES(?,?,?,?)",
                        (hid, h["revision"], p["PolicyId"], p["Version"]),
                    )
                    approved_any = True
            if approved_any:
                self.deliveries.plans.signal.pulse()
