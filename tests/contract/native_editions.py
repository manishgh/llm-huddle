"""Exercise native host startup and at-most-once work dispatch across a hard server kill."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time

from editions import Node, ROOT, key


def until(read, predicate):
    for _ in range(120):
        value = read()
        if predicate(value):
            return value
        time.sleep(0.15)
    raise AssertionError(f"Native fixture timed out: {value!r}")


def workflow(node, first, second):
    fixture = ROOT / "tests/LlmHuddle.SessionFixture/bin/Release/net10.0"
    bin_dir = node.workspace.parent / "fixture-bin"
    shutil.copytree(fixture, bin_dir)
    suffix = ".exe" if os.name == "nt" else ""
    shutil.copy2(bin_dir / ("LlmHuddle.SessionFixture" + suffix), bin_dir / ("codex" + suffix))
    shutil.copy2(bin_dir / ("LlmHuddle.SessionFixture" + suffix), bin_dir / ("agentapi" + suffix))
    node.env["PATH"] = str(bin_dir) + os.pathsep + str(Path(shutil.which("dotnet")).parent)
    node.env["CODEX_HOME"] = str(node.workspace.parent / "private-codex")
    (node.workspace / ".fixture-host").touch()
    node.edition = first
    agents = ["codex", "neon"]
    node.start(first)
    node.edition = second
    other = subprocess.run(
        node.command("serve", "--port", str(1 + node.port % 65535)),
        env=node.env,
        capture_output=True,
        text=True,
        timeout=12,
    )
    assert other.returncode and "already running" in other.stderr, other.stderr
    node.edition = first
    for a, f in (("codex", "CodexGpt"), ("neon", "Gemini")):
        node.tool(a, "huddle_register", modelFamily=f, modelId="fixture")
    p = node.request("/api/operator/projects", dict(name="Native fixture", requestId=key()))
    project = "/api/operator/projects/" + p["projectId"]
    binding = dict(mode="native", workspacePath=str(node.workspace), requestId=key())
    native = node.request(project + "/host-projects/codex", binding)
    assert native["status"] == "confirmed" and native["defaultThreadId"], native
    starts = node.workspace / "fixture-starts.log"
    hold = node.workspace / "fixture-hold"
    for crash in (False, True):
        plan = node.request(
            project + "/huddles", dict(goal="Review fixture", agentIds=agents, requestId=key())
        )
        hid = plan["huddleId"]
        url = project + "/huddles/" + hid
        node.request(
            url + "/destinations/codex",
            dict(host="codex", mode="new", workspacePath=str(node.workspace), requestId=key()),
        )
        for rev, a in enumerate(agents, 1):
            node.tool(
                a,
                "huddle_plan_role",
                huddleId=hid,
                expectedRevision=rev,
                role=a,
                contribution="Review",
                requestId=key(),
            )
        node.tool("codex", "huddle_plan_accept", huddleId=hid, expectedRevision=3, requestId=key())
        if crash:
            hold.touch()
        node.request(url + "/decision", dict(decision="Approve", expectedRevision=3, requestId=key()))
        until(
            lambda: len(starts.read_text().splitlines()) if starts.exists() else 0,
            lambda n: n == (2 if crash else 1),
        )
        if crash:
            node.process.kill()
            node.process.wait(timeout=10)
            node.process = None
            hold.unlink()
            node.start(second)
            assert (
                node.request(project + "/host-projects/codex", binding)["defaultThreadId"]
                == native["defaultThreadId"]
            )
            time.sleep(4.5)
            assert len(starts.read_text().splitlines()) == 2
            receipts = node.request(url + "/deliveries")["items"]
            assert (
                len(receipts) == 1
                and receipts[0]["status"] in ("claimed", "uncertain")
                and not receipts[0]["replyRecorded"]
            )
            assert [e["kind"] for e in node.request(url + "/work/3")["events"]] == ["work.approved"]
        else:
            work = until(
                lambda: node.request(url + "/work/3"),
                lambda w: any(e["kind"] == "work.native_reply" for e in w["events"]),
            )
            assert [e.get("message") for e in work["events"] if e["kind"] == "work.native_reply"] == [
                "Verified fixture reply"
            ]
            completed_url = url
    assert [r["status"] for r in node.request(completed_url + "/deliveries")["items"]] == ["completed"]
    sidecar_recovery(node, first, second, agents)
    # A standing approval is bound to the exact participants, folder and work permissions.
    node.tool("neon", "huddle_register", modelFamily="codex", modelId="fixture")
    scopes = []
    for agent in agents:
        scope = dict(
            agentId=agent,
            host="codex",
            mode="new",
            workspacePath=str(node.workspace),
            allowWorkspaceEdits=False,
        )
        node.request(
            project + "/work-destinations/" + agent,
            dict(scope, requestId=key(), acknowledgeProjectScope=True),
            method="PUT",
        )
        scopes.append(scope)
    policy = project + "/auto-approval-policy"
    node.request(
        policy,
        dict(
            enabled=True,
            expectedVersion=0,
            participants=scopes,
            acknowledgeAutomaticApproval=True,
            requestId=key(),
        ),
        method="PUT",
    )
    node.start(first)
    assert node.request(policy)["policy"]["version"] == 1
    thread = node.request(
        project + "/huddles", dict(goal="Check standing permission", agentIds=agents, requestId=key())
    )
    url = project + "/huddles/" + thread["huddleId"]
    for revision, agent in enumerate(agents, 1):
        node.tool(
            agent,
            "huddle_plan_role",
            huddleId=thread["huddleId"],
            expectedRevision=revision,
            role=agent,
            contribution="Review",
            requestId=key(),
        )
    node.tool(
        "codex",
        "huddle_plan_accept",
        huddleId=thread["huddleId"],
        expectedRevision=3,
        requestId=key(),
    )
    until(lambda: node.request(url), lambda v: v["huddle"]["workAuthorized"])
    node.start(second)
    moved = node.workspace / "new-work-folder"
    moved.mkdir()
    folder_api = project + "/working-folder"
    saved = node.request(project + "/work-destinations")["items"]
    change = dict(
        workspacePath=str(moved),
        expectedWorkspacePath=node.request(folder_api).get("workspacePath"),
        participants=saved,
        expectedPolicyVersion=1,
        carryAutomaticApproval=False,
    )
    node.request(folder_api + "/change", change, method="PUT")
    assert not node.request(policy)["policy"]["enabled"]
    destinations = node.request(project + "/work-destinations")["items"]
    assert sorted(d["agentId"] for d in destinations) == sorted(agents)
    # Windows may expose the temporary directory under both short and long names.
    for destination in destinations:
        actual = Path(destination["workspacePath"])
        assert actual.is_absolute() and actual.samefile(moved), (destination["agentId"], actual, moved)
    node.request(folder_api + "/change", change, method="PUT", expected=409)
    assert not node.request(url)["huddle"]["workAuthorized"]
    node.tool(
        "codex",
        "huddle_plan_discuss",
        huddleId=thread["huddleId"],
        approvedRevision=3,
        message="Late",
        requestId=key(),
        denied=True,
    )
    assert (
        sum(e["kind"] == "work.native_reply" for e in node.request(completed_url + "/work/3")["events"])
        == 1
    )
    calls = (node.workspace / "fixture-project.log").read_text().splitlines()
    assert calls[:4] == ["initialize", "project/create", "thread/start", "thread/name/set"]
    # The .NET edition gives each piece of approved work a chat of its own in that project. The project is never made twice.
    opened = ["initialize", "thread/start", "thread/name/set"]
    # A stopped server can interrupt one of them. The next server then opens that chat again.
    chats = " ".join(calls[4:]).split("initialize")
    assert chats[0] == "" and all(" ".join(opened).startswith(("initialize" + c).strip()) for c in chats[1:]), calls
    print(
        f"PASS {first} -> {second}: Codex default chat and work receipt, hard-kill recovery, Antigravity chat recovery, policy revocation on folder move and workspace exclusion"
    )


def sidecar_recovery(node, first, second, agents):
    p = node.request("/api/operator/projects", dict(name="Sidecar recovery", requestId=key()))
    project = p["projectId"]
    base = "/api/operator/projects/" + project
    status = base + "/planning-connections"
    node.request(status + "/neon", dict(enabled=True), method="PUT")
    node.request(
        base + "/huddles", dict(goal="Review the scoped event", agentIds=agents, requestId=key())
    )
    runtime = node.workspace.parent / "native-runtime"
    (runtime / "data").mkdir(parents=True)
    (runtime / "events").mkdir()
    env = dict(
        node.env,
        ANTIGRAVITY_EXECUTABLE_DATA_DIR=str(runtime / "data"),
        LLM_HUDDLE_AGENT="neon",
    )

    def bridge(edition):
        node.edition = edition
        return subprocess.Popen(
            node.command("planning-bridge", "--url", node.origin + "/mcp", "--project", project), env=env
        )

    log = node.workspace / "fixture-antigravity.log"
    proc = bridge(second)
    try:
        until(lambda: node.request(status)["items"][0], lambda c: c["status"] == "uncertain")
    finally:
        proc.terminate()
        proc.wait(timeout=10)
    commands = log.read_text().splitlines()
    assert len(commands) == 1
    prompt = json.loads(commands[0])[-1]
    stamp = int(time.time() * 1000)
    chat_id = key()
    event = dict(
        error="",
        timestampMs=stamp,
        commandInvocationTimestampMs=stamp,
        payload=dict(newConversation=dict(prompt=prompt, conversationId=chat_id)),
    )
    (runtime / "events" / "confirmation.json").write_text(json.dumps(event))
    node.start(first)
    proc = bridge(first)
    try:
        until(lambda: node.request(status)["items"][0], lambda c: c.get("nativeId") == chat_id)
        assert log.read_text().splitlines() == commands
    finally:
        proc.terminate()
        proc.wait(timeout=10)
    node.start(second)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for arg in ("first", "second"):
        parser.add_argument(arg, choices=("dotnet", "python"))
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp:
        # The recovery bridge requires canonical runtime and event paths, including on Windows.
        node = Node(Path(tmp).resolve(strict=True))
        try:
            workflow(node, args.first, args.second)
        finally:
            (node.workspace / "fixture-hold").unlink(missing_ok=True)
            node.stop()
