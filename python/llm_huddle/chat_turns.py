"""Answers in chat threads. Each message starts one read-only turn for every agent it addresses."""

import asyncio
from datetime import datetime
import json
from pathlib import Path
from uuid import uuid4

from .context import take_goal, take_notes
from .native import can_start, command_of, folder, host_of, public
from .planning import AUTOMATIC_TURN_LIMIT, chat_turn_held, next_chat_turn
from .storage import compact, fingerprint, now
from .turn_delivery import HIDES_RULES, asked_by_owner, chat_prompt, chat_rules, deliver
from .turns import Turn

ANTIGRAVITY_MISSING = "Antigravity is not installed on this computer, or was never opened."
# How long an agent's message waits for other agents that are still answering. One turn for all their messages costs less.
COMBINE_REPLIES = 60
MAX_RUNNING = 8


class ChatTurns:
    def __init__(self, deliveries):
        self.deliveries, self.store, self.plans = deliveries, deliveries.store, deliveries.plans
        self.context, self.projects, self.log = deliveries.context, deliveries.projects, deliveries.log
        self.tasks, self.settled, self.recovered = {}, {}, False
        self.team = None  # Set by the server: suggestions of agents become plans there.

    def saved(self, project, agent):
        from .access import defaults

        with self.store.transaction("native-destinations") as db:
            return next(iter(defaults(db, project, now(), [agent])), None)

    def stored(self, project, hid):
        with self.store.transaction("native-destinations") as db:
            rows = db.execute("SELECT agent,value FROM native_destinations WHERE project=? AND huddle=?", (project, hid))
            return {a: json.loads(v) for a, v in rows}

    def claimed(self, project, hid, agent, revision):
        with self.store.transaction("native-destinations") as db:
            return db.execute(
                """SELECT coalesce(max(target_sequence),0) FROM native_followup_dispatches
                WHERE project=? AND huddle=? AND agent=? AND revision=?""",
                (project, hid, agent, revision),
            ).fetchone()[0]

    def propose(self, project, hid, agent, agents):
        """Uses the owner's saved choice for this agent, else the installed tool of its family, in the project folder."""
        saved = self.saved(project, agent) or {}
        host = saved.get("Host")
        if host in (None, "antigravity"):
            host = command_of(host_of(agent, agents.get(agent, {}).get("family")))
        if not host:
            return None
        if saved.get("ForkFrom"):
            return dict(saved, Status="ready", Detail="Ready.", AllowWorkspaceEdits=False)
        with self.store.transaction("native-destinations") as db:
            row = db.execute("SELECT workspace_path FROM project_working_folders WHERE project=?", (project,)).fetchone()
        place = self.context.folders(project).get(agent) or (row[0] if row else None) or saved.get("WorkspacePath") or ""
        d = dict(
            AgentId=agent, Host=host, Mode="new", NativeId=None, WorkspacePath=place, Status="ready", Detail="Ready.",
            OpenUrl=None, DispatchedRevision=None, AllowWorkspaceEdits=False,
        )
        fork = self.context.thread_chat(project, hid, agent)
        return dict(d, ForkFrom=fork) if fork else d

    def blocker(self, project, d, agents):
        host, place, there = d["Host"], d.get("RunFolder") or d["WorkspacePath"], self.deliveries.remote.place(project, d["AgentId"])
        if there and there.problem:
            return there.problem
        if host == "antigravity" or not there and not can_start(host):
            return (
                ANTIGRAVITY_MISSING
                if host in ("agy", "antigravity")
                else "Its command-line tool is not installed on this computer."
            )
        if not self.deliveries.registered(d["AgentId"], host):
            return "Add this agent to the workspace again."
        if not d["WorkspacePath"]:
            return "Choose the project folder first."
        return None if there or Path(place).is_absolute() and Path(place).is_dir() else "The project folder is not available."

    def status(self, conversation):
        """One status per participant, including agents that have not answered yet."""
        h, agents = conversation["huddle"], {a["agentId"]: a for a in self.store.agents()}
        project, hid = h["projectId"], h["huddleId"]
        stored = self.stored(project, hid)
        with self.store.transaction("native-destinations") as db:
            last = {}
            for agent, value in db.execute(
                "SELECT agent,value FROM native_followup_dispatches WHERE project=? AND huddle=? ORDER BY target_sequence",
                (project, hid),
            ):
                last[agent] = json.loads(value)

        def one(agent):
            d = stored.get(agent) or self.propose(project, hid, agent, agents)
            if d is None:
                return dict(
                    AgentId=agent, Host="unknown", Mode="new", NativeId=None, WorkspacePath="", Status="waiting-for-host",
                    Detail="Add this agent to the workspace again.", AllowWorkspaceEdits=False,
                )
            if d["Status"] == "dispatching":
                return d
            if problem := self.blocker(project, d, agents):
                return dict(d, Status="waiting-for-host", Detail=problem)
            if last.get(agent, {}).get("Status") == "failed":
                return dict(d, Status="failed", Detail=last[agent]["Detail"])
            if chat_turn_held(conversation, agent, self.claimed(project, hid, agent, h["revision"])):
                return dict(
                    d,
                    Detail=f"Paused after {AUTOMATIC_TURN_LIMIT} automatic replies to other agents. Send a message to continue.",
                )
            return d

        found = [public(one(p["agentId"])) for p in h["participants"]]
        for d in found:
            if there := self.deliveries.remote.place(project, d["agentId"]):
                d["place"] = there.label
        return found

    def recover(self):
        """Ends chat turns that a previous run of the server left open."""
        with self.store.transaction("native-destinations") as db, self.store.transaction("planning") as plan:
            chats = {
                r[0] for r in plan.execute("SELECT huddle_id FROM planning_huddles WHERE json_extract(payload_json,'$.kind')='chat'")
            }
            rows = db.execute(
                "SELECT rowid,huddle,agent,value FROM native_followup_dispatches WHERE json_extract(value,'$.CompletedAtUtc') IS NULL"
            ).fetchall()
            for row, hid, agent, value in rows:
                if hid not in chats:
                    continue
                detail = "Huddle stopped before this answer arrived. Send the message again."
                r = dict(json.loads(value), Status="failed", Detail=detail, CompletedAtUtc=now())
                db.execute("UPDATE native_followup_dispatches SET status='failed',value=? WHERE rowid=?", (compact(r), row))
                db.execute(
                    """UPDATE native_destinations SET value=json_set(value,'$.Status','completed','$.Detail',?)
                    WHERE project=? AND huddle=? AND agent=? AND json_extract(value,'$.Status')='dispatching'""",
                    (detail, r["ProjectId"], hid, agent),
                )

    def run_once(self):
        if not self.recovered:
            self.recovered = True
            self.recover()
        self.tasks = {k: t for k, t in self.tasks.items() if not t.done()}
        chats = [h for h in self.plans.list() if h.get("kind") == "chat" and h["state"] == "Open"]
        agents = {a["agentId"]: a for a in self.store.agents()} if chats else {}
        self.deliveries.prompts.send(self, agents)
        for h in chats:
            project, hid = h["projectId"], h["huddleId"]
            last = h.get("lastEventSequence", 0)
            if self.settled.get(hid) == last:
                continue
            # A turn ends before its reply is in the thread. Read in this order, so that a finished agent has its reply there.
            stored, waiting = self.stored(project, hid), False
            self.deliveries.flush()
            conversation = self.plans.conversation(hid, project)
            for agent in [p["agentId"] for p in conversation["huddle"]["participants"]]:
                current = stored.get(agent)
                claimed = self.claimed(project, hid, agent, h["revision"])
                turn = next_chat_turn(conversation, agent, claimed, (current or {}).get("DispatchedSequence") or 0)
                if not turn:
                    continue
                waiting = True
                if current and current["Status"] == "dispatching":
                    continue
                trigger = next(e for e in conversation["events"] if e["sequence"] == turn["target"])
                age = datetime.fromisoformat(now()) - datetime.fromisoformat(trigger["createdAtUtc"])
                others = any(a != agent and d["Status"] == "dispatching" for a, d in stored.items())
                if others and trigger["actorKind"] == "Agent" and age.total_seconds() < COMBINE_REPLIES:
                    continue
                d = current or self.propose(project, hid, agent, agents)
                if d is None or self.blocker(project, d, agents) or (hid, agent) in self.tasks or len(self.tasks) >= MAX_RUNNING:
                    continue
                work = asyncio.to_thread(self.answer, conversation, d, turn, agents[agent].get("modelId"))
                self.tasks[hid, agent] = asyncio.create_task(work)
            if not waiting:
                self.settled[hid] = last

    def claim(self, h, proposed, target):
        """Claims one turn at most once. A failed or interrupted chat turn does not block the next message."""
        project, hid, agent, revision = h["projectId"], h["huddleId"], proposed["AgentId"], h["revision"]
        with self.store.transaction("native-destinations") as db:
            row = db.execute(
                "SELECT generation,value FROM native_destinations WHERE project=? AND huddle=? AND agent=?", (project, hid, agent)
            ).fetchone()
            gen, d = (row[0], json.loads(row[1])) if row else (uuid4().hex, proposed)
            busy = d.get("NativeId") and db.execute(
                """SELECT 1 FROM native_destinations WHERE json_extract(value,'$.Status')='dispatching'
                AND json_extract(value,'$.Host')=? AND json_extract(value,'$.NativeId')=?""",
                (d["Host"], d["NativeId"]),
            ).fetchone()
            claimed = db.execute(
                """SELECT coalesce(max(target_sequence),0) FROM native_followup_dispatches
                WHERE project=? AND huddle=? AND agent=? AND revision=?""",
                (project, hid, agent, revision),
            ).fetchone()[0]
            if d["Status"] == "dispatching" or busy or claimed >= target:
                return None
            terms = dict(project=project, huddle=hid, agent=agent, revision=revision, targetSequence=target, generation=gen)
            receipt = dict(
                ProjectId=project, HuddleId=hid, AgentId=agent, Host=d["Host"], Revision=revision, Status="claimed",
                Detail="Working on an answer.", NativeId=d.get("NativeId"), ClaimedAtUtc=now(), CompletedAtUtc=None,
                ReplyRecorded=False, Reply=None, ReplyTruncated=False, ReceiptId=fingerprint(terms), TargetSequence=target,
            )
            db.execute(
                """INSERT INTO native_followup_dispatches(project,huddle,agent,revision,target_sequence,generation,status,value)
                VALUES(?,?,?,?,?,?,'claimed',?)""",
                (project, hid, agent, revision, target, gen, compact(receipt)),
            )
            d = dict(d, Status="dispatching", Detail=receipt["Detail"], DispatchedRevision=revision)
            db.execute(
                "INSERT OR REPLACE INTO native_destinations(project,huddle,agent,value,generation) VALUES(?,?,?,?,?)",
                (project, hid, agent, compact(d), gen),
            )
            return gen, d, receipt

    def answer(self, conversation, proposed, turn, model):
        """Runs in a thread of its own until the tool has answered."""
        h = conversation["huddle"]
        project, hid = h["projectId"], h["huddleId"]
        claim = self.claim(h, proposed, turn["target"])
        if not claim:
            return
        gen, d, receipt = claim
        agent, host, native = d["AgentId"], d["Host"], d.get("NativeId")

        def finish(status, detail, result=None, reply=None):
            if result:
                receipt["Usage"] = result.usage
                receipt["ReplyTruncated"] = result.truncated
            self.deliveries.finish(d, receipt, gen, status, detail, (result and result.native) or native, reply)

        try:
            if self.plans.conversation(hid, project)["huddle"]["state"] != "Open":
                return finish("cancelled", "The thread was closed.")
            there = self.deliveries.remote.place(project, agent)
            hidden, messages, new = host in HIDES_RULES and not there, turn["messages"], native is None
            # An earlier chat that the tool's app hides is replaced once. The new one reads the whole thread.
            everything = turn if new else next_chat_turn(conversation, agent, turn["target"] - 1, 0)
            starting = self.projects.prepare(h, d, True) if everything and not there else None
            if starting:
                new, messages = True, everything["messages"]
            rules, found = chat_rules(h, d), self.deliveries.recall(project, hid, turn["messages"])

            def ask(messages, new, chat):
                option, prompt = deliver(
                    self.context, self.projects, h, d, rules if new else None, rules,
                    chat_prompt(h, d, messages, hidden, new), starting, found, bool(there),
                )
                place = str(folder(d.get("RunFolder") or d["WorkspacePath"]))
                work = Turn(
                    project, hid, agent, host, place, prompt, chat, d.get("ForkFrom"), model=model, chat=True, rules=option,
                    place=there,
                )
                return self.deliveries.execute(work, h, d, bool(starting))

            result = ask(messages, new, starting or native)
            if result.session_lost and everything:
                # A rebuilt pod or workspace forgot the session. A new one reads the whole thread, as when an agent joins.
                native, d["NativeId"] = None, None
                result = ask(everything["messages"], True, None)
            if result.success and result.native:
                reply, notes = take_notes(result.reply)
                self.context.keep(project, agent, notes)
                reply, goal, approval = take_goal(reply)
                finish("completed", "Answered." if (reply or "").strip() else "Finished without an answer.", result, reply)
                with self.store.transaction("native-destinations") as db:
                    db.execute(
                        """UPDATE native_destinations SET value=json_set(value,'$.DispatchedSequence',?)
                        WHERE project=? AND huddle=? AND agent=? AND generation=?""",
                        (turn["through"], project, hid, agent, gen),
                    )
                # Only a request of the owner leads to a plan, never what another agent wrote.
                request = asked_by_owner(turn["messages"], agent)
                if goal and self.team and request:
                    self.deliveries.flush()
                    self.team.start_asked_plan(h, agent, goal, approval, request)
            else:
                problem = "The command-line tool returned no answer. Check that it is signed in, then send the message again."
                finish("failed", result.problem or problem, result)
        except TimeoutError:
            finish("failed", "The answer took too long or Huddle stopped. Send the message again.")
        except (OSError, ValueError, LookupError):
            finish("failed", "The command-line tool could not start.")
        finally:
            self.deliveries.flush()
            self.plans.signal.pulse()
