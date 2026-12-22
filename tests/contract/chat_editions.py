"""Create a project on every agent in one step, chat in its default thread, and share that thread with the Python edition."""

import json
import os
from pathlib import Path
import shutil
import tempfile

from editions import Node, ROOT, key
from native_editions import until


def workflow(node):
    bin_dir = node.workspace.parent / "fixture-bin"
    shutil.copytree(ROOT / "tests/LlmHuddle.SessionFixture/bin/Release/net10.0", bin_dir)
    suffix = ".exe" if os.name == "nt" else ""
    shutil.copy2(bin_dir / ("LlmHuddle.SessionFixture" + suffix), bin_dir / ("codex" + suffix))
    node.env["PATH"] = str(bin_dir) + os.pathsep + str(Path(shutil.which("dotnet")).parent)
    for name in ("CODEX_HOME", "CLAUDE_CONFIG_DIR", "GEMINI_CONFIG_DIR"):
        node.env[name] = str(node.workspace.parent / name.lower())
    (node.workspace / ".fixture-host").touch()
    node.edition = "dotnet"
    password = Path(node.cli("set-dashboard-password", "--generate")).read_text().strip()
    token = node.cli("agent-token", "--agent", "codex")
    node.start("dotnet")
    node.request("/api/dashboard/login", {"password": password})
    p = node.request("/api/operator/projects", dict(name="Chat fixture", requestId=key()))
    project = "/api/operator/projects/" + p["projectId"]

    # No agent has registered itself: the owner only picks the tools.
    team = node.request(project + "/team", dict(agents=[dict(host="codex")], requestId=key()))
    assert [a["agentId"] for a in team["agents"]] == ["codex"] and team["defaultThreadId"], team
    url = project + "/huddles/" + team["defaultThreadId"]

    def replies():
        return [e for e in node.request(url)["events"] if e["kind"] == "work.native_reply"]

    node.request(url + "/messages", dict(message="Hello everyone", requestId=key()))
    until(replies, lambda r: len(r) == 1)

    node.start("python")
    threads = node.request(project + "/huddles")["items"]
    assert [t["huddleId"] for t in threads] == [team["defaultThreadId"]], threads
    chat = node.request(url)
    assert chat["huddle"]["state"] == "Open" and chat["huddle"]["kind"] == "chat"
    node.request(url + "/deliveries")
    note = dict(huddleId=chat["huddle"]["huddleId"], message="From Python", requestId=key())
    node.tool(token, "huddle_plan_discuss", **note)
    node.request(url + "/messages", dict(message="And to all from Python", requestId=key()))
    decision = dict(decision="RequestChanges", feedback="x", expectedRevision=1, requestId=key())
    node.request(url + "/decision", decision, expected=409)

    # The answer to the message written in the other edition follows as soon as the .NET edition runs.
    node.start("dotnet")
    until(replies, lambda r: len(r) == 2)
    huddle = node.request(url)["huddle"]
    assert huddle["kind"] == "chat" and huddle["isDefault"] and huddle["title"] == "General", huddle
    assert node.request(project + "/team")["agents"][0]["status"] == "completed"

    # A chat that already exists on this computer joins the same project as a second agent.
    source = key()
    sessions = Path(node.env["CODEX_HOME"]) / "sessions"
    sessions.mkdir(parents=True)
    meta = dict(id=source, cwd=str(node.workspace), source="cli", thread_name="Earlier work")
    (sessions / f"rollout-{source}.jsonl").write_text(json.dumps(dict(type="session_meta", payload=meta)) + "\n")
    found = node.request("/api/operator/existing-sessions")["items"]
    assert [(s["sessionId"], s["title"], s["problem"]) for s in found] == [(source, "Earlier work", None)], found
    link = dict(sessions=[dict(host="codex", sessionId=source)], prompt="Work together", requestId=key())
    linked = node.request(project + "/sessions", link)
    assert linked["sessions"][0]["agentId"] == "codex-2" and linked["promptWaiting"], linked
    until(replies, lambda r: len(r) == 5)  # One summary, then both agents answer the common prompt.
    owner = [e["message"] for e in node.request(url)["events"] if e["kind"] == "owner.message"]
    assert owner[-1] == "Work together" and owner[-2].startswith("Summarize your earlier chat"), owner

    node.start("python")
    assert len(node.request(url)["huddle"]["participants"]) == 2


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
        node = Node(Path(directory))
        try:
            workflow(node)
        finally:
            node.stop()
    print("PASS chat threads across editions")
