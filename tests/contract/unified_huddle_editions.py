"""Cross-edition contract test for 2..8 multi-model huddles, leader election, workspace modes,
worktrees, blackboard artifacts, live owner messages, peer reviews, checkpoints, telemetry, and compact deltas."""

import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
import time

from editions import Node, key


def wait_until(read, check):
    last = None
    for _ in range(160):
        last = read()
        if check(last):
            return last
        time.sleep(0.125)
    raise AssertionError(f"Timed out waiting for condition; last={last!r}")


class CachedFakeProvider(BaseHTTPRequestHandler):
    def do_POST(self):
        req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        assert req["max_completion_tokens"] == 512 and "tools" not in req
        self.server.last_messages = req["messages"]
        self.server.calls += 1
        output = {"action": "propose", "role": "Schema Auditor", "contribution": "Audit SQL migrations"}
        body = json.dumps(
            {
                "choices": [{"message": {"content": json.dumps(output)}, "finish_reason": "stop"}],
                "usage": {
                    "prompt_tokens": 120,
                    "completion_tokens": 30,
                    "prompt_tokens_details": {"cached_tokens": 80},
                },
            }
        ).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


def entry_of(payload):
    if isinstance(payload, dict):
        for k in ("entry", "item"):
            if isinstance(payload.get(k), dict):
                return payload[k]
    return payload


def workflow(node, first, second, provider):
    node.edition = first
    node.cli("init")
    config_file = node.workspace / ".llm-huddle/config.json"
    cfg = json.loads(config_file.read_text(encoding="utf-8-sig"))
    cfg.update(
        planningApiProfiles={"api-cached": "cached-fixture"},
        profiles={
            "cached-fixture": {
                "profileId": "cached-fixture",
                "cacheRevision": "1",
                "kind": "openai-compatible",
                "modelId": "gpt-5-fixture",
                "billing": "MeteredApi",
                "apiKeyEnvVar": "HUDDLE_CACHED_FIXTURE_KEY",
                "inputUsdPerMillion": 2.0,
                "cachedInputUsdPerMillion": 0.5,
                "cacheWriteUsdPerMillion": 2.0,
                "outputUsdPerMillion": 8.0,
                "endpointUrl": f"http://127.0.0.1:{provider.server_port}/v1/chat/completions",
            }
        },
    )
    config_file.write_text(json.dumps(cfg))
    node.env["HUDDLE_CACHED_FIXTURE_KEY"] = "cached-fixture-secret"

    password = Path(node.cli("set-dashboard-password", "--generate")).read_text().strip()
    roster = [
        ("carbon", "Claude"),
        ("astra", "CodexGpt"),
        ("neon", "Gemini"),
        ("codex", "CodexGpt"),
        ("claude", "Claude"),
    ]
    extra_agents = [f"peer{i}" for i in range(1, 6)]
    tokens = {a: node.cli("agent-token", "--agent", a) for a, _ in roster}
    for extra in extra_agents:
        tokens[extra] = node.cli("agent-token", "--agent", extra)

    node.start(first, "--require-dashboard-password")
    node.request("/api/dashboard/login", {"password": password})

    for agent, family in roster:
        node.tool(tokens[agent], "huddle_register", modelFamily=family, modelId="fixture")
    for extra in extra_agents:
        node.tool(tokens[extra], "huddle_register", modelFamily="CodexGpt", modelId="fixture")

    project = node.request(
        "/api/operator/projects",
        {"name": "Unified Huddle Suite", "description": "Multi-model cross-edition parity", "requestId": key()},
    )
    pid = project["projectId"]
    pbase = f"/api/operator/projects/{pid}"
    hbase = f"{pbase}/huddles"

    # 1. Roster bounds: < 2 rejected, > 8 rejected.
    node.request(hbase, {"goal": "Too few", "agentIds": ["neon"], "requestId": key()}, expected=400)
    nine_agents = [a for a, _ in roster] + extra_agents[:4]
    assert len(nine_agents) == 9
    node.request(hbase, {"goal": "Too many", "agentIds": nine_agents, "requestId": key()}, expected=400)

    # 2. Deterministic 0-token Leader Auto-Election checks.
    tie_huddle = node.request(
        hbase, {"goal": "Tie-break check", "agentIds": ["neon", "codex"], "requestId": key()}
    )
    assert tie_huddle["leaderAgentId"] == "codex", tie_huddle
    assert tie_huddle["workspaceMode"] == "auto", tie_huddle

    tier_huddle = node.request(
        hbase, {"goal": "Tier check", "agentIds": ["neon", "codex", "astra"], "requestId": key()}
    )
    assert tier_huddle["leaderAgentId"] == "astra", tier_huddle

    # Main 5-agent huddle (omitting optional fields to verify backwards-compatible request fingerprint).
    five_ids = [a for a, _ in roster]
    create_req = {"goal": "Build unified schema and API endpoints", "agentIds": five_ids, "requestId": key()}
    huddle = node.request(hbase, create_req)
    hid = huddle["huddleId"]
    hurl = f"{hbase}/{hid}"
    assert huddle["leaderAgentId"] == "carbon", huddle
    assert huddle["workspaceMode"] == "auto", huddle
    assert len(huddle["participants"]) == 5

    # 3. 1-click crown leader override, worktree provisioning, and workspace mode + path leases.
    node.request(
        f"{hurl}/leader",
        {"leaderAgentId": "outsider", "requestId": key()},
        method="PUT",
        expected=400,
    )
    leader_req_id = key()
    crowned = node.request(
        f"{hurl}/leader",
        {"leaderAgentId": "astra", "requestId": leader_req_id},
        method="PUT",
    )
    assert crowned["leaderAgentId"] == "astra" and crowned["revision"] == 1
    assert (
        node.request(
            f"{hurl}/leader",
            {"leaderAgentId": "astra", "requestId": leader_req_id},
            method="PUT",
        )["leaderAgentId"]
        == "astra"
    )

    # 4. Worktree provisioning: 400 when no working folder, unchanged workspaceMode when non-git, updated to "worktree" when git repo.
    node.request(f"{hurl}/worktrees", {"requestId": key()}, expected=400)

    non_git = node.workspace.parent / "plain-folder"
    non_git.mkdir()
    node.request(f"{pbase}/working-folder", {"workspacePath": str(non_git)}, method="PUT")
    fallback_wt = node.request(f"{hurl}/worktrees", {"requestId": key()})
    assert fallback_wt["workspaceMode"] == "auto"
    assert len(fallback_wt["items"]) == 5 and all(not i["provisioned"] for i in fallback_wt["items"])
    assert node.request(hurl)["huddle"]["workspaceMode"] == "auto"

    git_exe = shutil.which("git")
    if git_exe:
        git_repo = node.workspace.parent / "git-repo"
        (git_repo / "src" / "Data").mkdir(parents=True)
        (git_repo / "src" / "Api").mkdir(parents=True)
        subprocess.run([git_exe, "init"], cwd=git_repo, check=True, capture_output=True)
        subprocess.run([git_exe, "config", "user.email", "test@example.com"], cwd=git_repo, check=True)
        subprocess.run([git_exe, "config", "user.name", "Huddle Fixture"], cwd=git_repo, check=True)
        (git_repo / "README.md").write_text("# Fixture Repo\n")
        subprocess.run([git_exe, "add", "README.md"], cwd=git_repo, check=True)
        subprocess.run([git_exe, "commit", "-m", "initial"], cwd=git_repo, check=True, capture_output=True)

        node.request(f"{pbase}/working-folder", {"workspacePath": str(git_repo)}, method="PUT")
        provisioned_wt = node.request(f"{hurl}/worktrees", {"requestId": key()})
        assert provisioned_wt["workspaceMode"] == "worktree"
        assert len(provisioned_wt["items"]) == 5
        for item in provisioned_wt["items"]:
            assert item["provisioned"], item
            assert item["branch"] == f"huddle/{hid[:8]}/{item['agentId']}"
            assert (Path(item["path"]) / ".git").exists()
        assert node.request(hurl)["huddle"]["workspaceMode"] == "worktree"

    node.request(
        f"{hurl}/workspace-mode",
        {"workspaceMode": "bogus", "requestId": key()},
        method="PUT",
        expected=400,
    )
    node.request(
        f"{hurl}/workspace-mode",
        {"workspaceMode": "shared-leases", "pathLeases": {"outsider": ["src/**"]}, "requestId": key()},
        method="PUT",
        expected=400,
    )
    leases = {"astra": ["src/Api/**"], "neon": ["src/Data/**"]}
    ws_updated = node.request(
        f"{hurl}/workspace-mode",
        {"workspaceMode": "shared-leases", "pathLeases": leases, "requestId": key()},
        method="PUT",
    )
    assert ws_updated["workspaceMode"] == "shared-leases"
    assert ws_updated["pathLeases"] == leases
    assert ws_updated["revision"] == 1

    # 5. Metered API huddle verifying Repo Map injection + cached token telemetry.
    metered_huddle = node.request(
        hbase,
        {
            "goal": "Audit repository schema layout",
            "agentIds": ["api-cached", "neon"],
            "planningBudgetUsd": 1,
            "requestId": key(),
        },
    )
    assert metered_huddle["leaderAgentId"] == "neon"  # Native agent (+100) beats metered api-* (0)
    murl = f"{hbase}/{metered_huddle['huddleId']}"
    node.request(
        f"{murl}/leader",
        {"leaderAgentId": "api-cached", "requestId": key()},
        method="PUT",
        expected=400,
    )
    metered_snap = wait_until(
        lambda: node.request(murl),
        # The tokens are saved a moment after the role.
        lambda s: s["telemetry"]["outputTokens"] > 0 and any(p.get("role") for p in s["huddle"]["participants"]),
    )
    tel = metered_snap["telemetry"]
    assert tel["cachedReadTokens"] == 80, tel
    assert tel["uncachedInputTokens"] == 40, tel
    assert tel["outputTokens"] == 30, tel
    assert 0.66 <= tel["cacheHitRatio"] <= 0.67, tel

    # 6. Blackboard Put/Get, versioning, key validation, and idempotency.
    node.tool(
        tokens["neon"],
        "huddle_blackboard_put",
        huddleId=hid,
        key="bad..key",
        title="Invalid traversal key",
        content="blocked",
        requestId=key(),
        denied=True,
    )
    node.request(f"{hurl}/blackboard/bad..key", expected=400)
    bb_req1 = key()
    bb1 = node.tool(
        tokens["neon"],
        "huddle_blackboard_put",
        huddleId=hid,
        key="db-schema.sql",
        title="Users Table Schema",
        content="CREATE TABLE users (id TEXT PRIMARY KEY, email TEXT NOT NULL);",
        requestId=bb_req1,
    )
    assert entry_of(bb1)["version"] == 1
    assert (
        entry_of(
            node.tool(
                tokens["neon"],
                "huddle_blackboard_put",
                huddleId=hid,
                key="db-schema.sql",
                title="Users Table Schema",
                content="CREATE TABLE users (id TEXT PRIMARY KEY, email TEXT NOT NULL);",
                requestId=bb_req1,
            )
        )["version"]
        == 1
    )
    node.tool(
        tokens["neon"],
        "huddle_blackboard_put",
        huddleId=hid,
        key="db-schema.sql",
        title="Users Table Schema",
        content="DIFFERENT CONTENT WITH REUSED REQUEST ID",
        requestId=bb_req1,
        denied=True,
    )

    v2_sql = "CREATE TABLE users (id TEXT PRIMARY KEY, email TEXT UNIQUE NOT NULL);"
    bb2 = node.tool(
        tokens["astra"],
        "huddle_blackboard_put",
        huddleId=hid,
        key="db-schema.sql",
        title="Users Table Schema v2",
        content=v2_sql,
        contentType="application/sql",
        requestId=key(),
    )
    assert entry_of(bb2)["version"] == 2

    bb_list_mcp = node.tool(tokens["carbon"], "huddle_blackboard_get", huddleId=hid)
    assert len(bb_list_mcp["items"]) == 1 and bb_list_mcp["items"][0]["version"] == 2
    bb_item_mcp = entry_of(
        node.tool(tokens["carbon"], "huddle_blackboard_get", huddleId=hid, key="db-schema.sql")
    )
    assert bb_item_mcp["content"] == v2_sql and bb_item_mcp["authorId"] == "astra"

    assert node.request(f"{hurl}/blackboard")["items"][0]["version"] == 2
    assert node.request(f"{hurl}/blackboard/db-schema.sql")["content"] == v2_sql

    # 7. Token-optimized compact=True role proposals, @mentions, delta reads, and acceptance.
    sorted_agents = sorted(five_ids)
    for idx, agent_id in enumerate(sorted_agents, start=1):
        receipt = node.tool(
            tokens[agent_id],
            "huddle_plan_role",
            huddleId=hid,
            expectedRevision=idx,
            role=f"{agent_id}-specialist",
            contribution=f"Own {agent_id} module cleanly",
            requestId=key(),
            compact=True,
        )
        assert receipt["ok"] is True
        assert receipt["revision"] == idx + 1
        assert receipt["leaderAgentId"] == "astra"
        assert "huddle" not in receipt and "reminder" not in receipt

    seq_before_discuss = receipt["lastEventSequence"]
    discuss_receipt = node.tool(
        tokens["carbon"],
        "huddle_plan_discuss",
        huddleId=hid,
        expectedRevision=6,
        message="Please verify db-schema.sql @neon and @leader!",
        requestId=key(),
        compact=True,
    )
    assert discuss_receipt["ok"] is True and discuss_receipt["lastEventSequence"] > seq_before_discuss

    delta_mcp = node.tool(
        tokens["neon"],
        "huddle_plan_read",
        huddleId=hid,
        afterSequence=seq_before_discuss,
        compact=True,
    )
    assert "reminder" not in delta_mcp
    assert delta_mcp["deltaFromSequence"] == seq_before_discuss
    assert len(delta_mcp["conversation"]["events"]) == 1
    ev_discuss = delta_mcp["conversation"]["events"][0]
    assert ev_discuss["kind"] == "planning.discussion"
    assert json.loads(ev_discuss["dataJson"])["mentions"] == ["astra", "neon"]
    assert len(delta_mcp["blackboard"]) == 1

    delta_http = node.request(f"{hurl}/events?afterSequence={seq_before_discuss}")
    assert len(delta_http["events"]) == 1 and delta_http["events"][0]["eventId"] == ev_discuss["eventId"]

    for agent_id in sorted_agents[:-1]:
        acc = node.tool(
            tokens[agent_id],
            "huddle_plan_accept",
            huddleId=hid,
            expectedRevision=6,
            requestId=key(),
            compact=True,
        )
        assert acc["ok"] is True

    # 8. Switch server edition mid-test (first -> second) and verify full SQLite state & idempotency!
    node.start(second, "--require-dashboard-password")
    node.request("/api/dashboard/login", {"password": password})

    assert node.request(hbase, create_req)["huddleId"] == hid
    snap_second = node.request(hurl)
    assert snap_second["huddle"]["leaderAgentId"] == "astra"
    assert snap_second["huddle"]["workspaceMode"] == "shared-leases"
    assert snap_second["huddle"]["pathLeases"] == leases
    assert snap_second["huddle"]["allAccepted"] is True
    assert snap_second["blackboard"][0]["key"] == "db-schema.sql"
    assert snap_second["telemetry"]["blackboardEntries"] == 1
    assert snap_second["telemetry"]["totalEvents"] == len(snap_second["events"])

    metered_second = node.request(murl)
    assert metered_second["telemetry"]["cachedReadTokens"] == 80

    approved = node.request(
        f"{hurl}/decision",
        {"decision": "Approve", "expectedRevision": 6, "requestId": key()},
    )
    assert approved["workAuthorized"] is True and approved["state"] == "Approved"

    # 9. Live Owner message, peer review, checkpoint resolution, and blackboard publish during Approved state!
    after_approve_seq = approved["lastEventSequence"]
    owner_msg = node.request(
        f"{hurl}/messages",
        {"message": "Great plan @all — @neon prioritize unique email constraint", "requestId": key()},
    )
    assert owner_msg["workAuthorized"] is True and owner_msg["revision"] == 6 and owner_msg["state"] == "Approved"

    node.tool(
        tokens["neon"],
        "huddle_plan_review",
        huddleId=hid,
        approvedRevision=6,
        targetAgentId="neon",
        verdict="approved",
        summary="Self approval attempt",
        requestId=key(),
        denied=True,
    )

    review_receipt = node.tool(
        tokens["astra"],
        "huddle_plan_review",
        huddleId=hid,
        approvedRevision=6,
        targetAgentId="neon",
        verdict="changes_requested",
        summary="Add case-insensitive collation on email index",
        artifactRef="db-schema.sql",
        requestId=key(),
        compact=True,
    )
    assert review_receipt["ok"] is True and review_receipt["workAuthorized"] is True

    cp_receipt = node.tool(
        tokens["neon"],
        "huddle_plan_checkpoint",
        huddleId=hid,
        approvedRevision=6,
        question="Approve adding NOCASE unique index on users.email?",
        proposedAction="CREATE UNIQUE INDEX idx_users_email ON users(email COLLATE NOCASE);",
        requestId=key(),
        compact=True,
    )
    assert cp_receipt["ok"] is True and cp_receipt["workAuthorized"] is True

    recent_events = node.request(f"{hurl}/events?afterSequence={after_approve_seq}")["events"]
    cp_event = next(e for e in recent_events if e["kind"] == "work.checkpoint_requested")
    owner_ev = next(e for e in recent_events if e["kind"] == "owner.message")
    assert json.loads(owner_ev["dataJson"])["mentions"] == sorted_agents

    resolved = node.request(
        f"{hurl}/checkpoints/{cp_event['eventId']}/resolve",
        {"decision": "approve", "note": "Approved NOCASE unique index", "requestId": key()},
    )
    assert resolved["workAuthorized"] is True and resolved["revision"] == 6 and resolved["state"] == "Approved"
    node.request(
        f"{hurl}/checkpoints/{cp_event['eventId']}/resolve",
        {"decision": "reject", "note": "Duplicate resolution attempt", "requestId": key()},
        expected=409,
    )

    node.tool(
        tokens["astra"],
        "huddle_blackboard_put",
        huddleId=hid,
        key="api-contract.md",
        title="Users API Contract",
        content="POST /users -> 201 Created",
        requestId=key(),
    )

    node.tool(
        tokens["neon"],
        "huddle_plan_discuss",
        huddleId=hid,
        approvedRevision=6,
        message="NOCASE unique index applied @astra",
        requestId=key(),
        compact=True,
    )

    # 10. Switch back (second -> first) and verify work thread, progressCount, and multi-peer huddle_plan_invite!
    node.start(first, "--require-dashboard-password")
    node.request("/api/dashboard/login", {"password": password})

    work = node.request(f"{hurl}/work/6")
    work_kinds = [e["kind"] for e in work["events"]]
    assert work_kinds == [
        "work.approved",
        "owner.message",
        "work.review",
        "work.checkpoint_requested",
        "work.checkpoint_resolved",
        "blackboard.published",
        "work.progress",
    ], work_kinds
    assert work["workAuthorized"] is True

    final_snap = node.request(hurl)
    assert final_snap["workThreads"][0]["progressCount"] == 1
    assert final_snap["telemetry"]["blackboardEntries"] == 2
    assert final_snap["telemetry"]["totalEvents"] == len(final_snap["events"])

    invited = node.tool(
        tokens["carbon"],
        "huddle_plan_invite",
        projectId=pid,
        peerAgentIds=["astra", "neon", "codex"],
        goal="Run 4-agent verification pass",
        requestId=key(),
    )["huddle"]
    assert [p["agentId"] for p in invited["participants"]] == ["astra", "carbon", "codex", "neon"]
    assert invited["leaderAgentId"] == "carbon"

    print(
        f"PASS {first} -> {second} -> {first}: 5-agent roster, 0-token leader election, workspace modes, "
        "worktrees, blackboard, telemetry, compact deltas, live owner messages, peer reviews, and checkpoints"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("first", choices=["dotnet", "python"])
    parser.add_argument("second", choices=["dotnet", "python"], nargs="?")
    args = parser.parse_args()
    with (
        tempfile.TemporaryDirectory() as tmp,
        ThreadingHTTPServer(("127.0.0.1", 0), CachedFakeProvider) as provider,
    ):
        provider.calls = 0
        provider.last_messages = None
        threading.Thread(target=provider.serve_forever, daemon=True).start()
        node = Node(Path(tmp))
        try:
            workflow(node, args.first, args.second or args.first, provider)
        finally:
            node.stop()
            provider.shutdown()
