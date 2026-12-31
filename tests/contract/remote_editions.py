"""Agents on another computer. A stand-in for ssh runs the real scripts in a real shell, with another folder as that computer."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import urllib.request

from editions import Node, ROOT, key
from native_editions import until

SESSION = "11111111-1111-4111-8111-111111111111"
RECORD = """#!/bin/sh
case "$*" in *exec*) input=$(cat);; esac  # A terminal has no end of input.
{ echo "cwd=$(pwd)"; for a in "$@"; do echo "arg=$a"; done; echo "input=$input"; } >> "$HOME/calls.log"
"""
CODEX = f"""mkdir -p "$HOME/.codex/sessions"; : > "$HOME/.codex/sessions/rollout-{SESSION}.jsonl"
echo '{{"type":"thread.started","thread_id":"{SESSION}"}}'
echo '{{"type":"item.completed","item":{{"type":"agent_message","text":"Codex over there"}}}}'
echo '{{"type":"turn.completed","usage":{{"input_tokens":100,"cached_input_tokens":40,"output_tokens":10}}}}'
"""


def shell():
    if os.name != "nt":
        return "/bin/sh"
    git = Path(shutil.which("git")).resolve()
    return str(next(p / "bin/sh.exe" for p in git.parents if (p / "bin/sh.exe").exists()))


def git(folder, *args):
    argv = ["git", "-c", "user.name=t", "-c", "user.email=t@example.com", *args]
    return subprocess.run(argv, cwd=folder, check=True, capture_output=True, text=True).stdout


def workflow(node, first, second):
    tools = node.workspace.parent / "tools"
    shutil.copytree(ROOT / "tests/LlmHuddle.SessionFixture/bin/Release/net10.0", tools)
    suffix = ".exe" if os.name == "nt" else ""
    shutil.copy2(tools / ("LlmHuddle.SessionFixture" + suffix), tools / ("ssh" + suffix))
    (tools / "shell").write_text(shell())
    home, app = tools / "remote-home", tools / "remote-home/my app"
    app.mkdir(parents=True)
    git(app, "init", "-q")
    git(app, "commit", "-q", "--allow-empty", "-m", "first")
    (home / ".local/bin").mkdir(parents=True)
    codex = home / ".local/bin/codex"
    codex.write_text(RECORD + CODEX, newline="\n")
    codex.chmod(0o755)
    # No agent tool is installed on this computer, so nothing can fall back to it.
    node.env["PATH"] = os.pathsep.join([str(tools), str(Path(shutil.which("dotnet")).parent), str(Path(shutil.which("git")).parent), *(["/bin"] if os.name != "nt" else [])])
    for name in ("CODEX_HOME", "CLAUDE_CONFIG_DIR"):
        node.env[name] = str(node.workspace.parent / name.lower())

    def calls():
        log = home / "calls.log"
        text = log.read_text(encoding="utf-8") if log.exists() else ""
        log.unlink(missing_ok=True)
        return text

    git(node.workspace, "init", "-q")
    node.start(first)
    offline, computers = tools / "offline", "/api/operator/computers"
    devbox = dict(name="devbox", kind="ssh", target="me@devbox.example.com:2222")
    offline.touch()
    assert "Connection refused" in str(node.request(computers, devbox, expected=409))
    offline.unlink()
    node.request(computers, dict(devbox, target="-oProxyCommand=calc"), expected=400)
    added = node.request(computers, devbox)
    assert added["found"] == ["codex"] and added["tools"] is True, added

    p = node.request("/api/operator/projects", dict(name="Remote fixture", requestId=key()))
    project = "/api/operator/projects/" + p["projectId"]

    def join(host, folder):
        choice = dict(host=host, computer="devbox", folder=folder)
        return node.request(project + "/team", dict(agents=[choice], requestId=key(), allowWorkspaceEdits=True, useWorktrees=True))

    wrong = join("codex", "~/missing")["agents"][0]
    assert wrong["status"] == "failed" and wrong["detail"] == 'The folder ~/missing does not exist on "devbox".', wrong
    assert "not installed" in join("gemini", "~/my app")["agents"][0]["detail"]
    team = join("codex", "~/my app")
    agent = team["agents"][0]
    assert (agent["agentId"], agent["status"], agent["place"]) == ("codex-devbox", "ready", "devbox:~/my app"), team
    assert node.request(computers)["items"][0]["agents"] == ["codex-devbox"]

    url = project + "/huddles/" + team["defaultThreadId"]

    def replies(count):
        until(lambda: [e for e in node.request(url)["events"] if e["kind"] == "work.native_reply"], lambda r: len(r) == count)
        return calls()

    node.request(url + "/messages", dict(message="Where are 'you'?", requestId=key()))
    call = replies(1)
    assert "remote-home/my app\n" in call and "Where are 'you'?" in call and "mcp_servers" not in call, call

    node.start(second)
    node.request(url + "/messages", dict(message="And now?", requestId=key()))
    assert f"arg=resume\narg={SESSION}" in replies(2)
    # A rebuilt workspace forgot the session. A new one reads the whole thread.
    shutil.rmtree(home / ".codex")
    node.request(url + "/messages", dict(message="Still there?", requestId=key()))
    call = replies(3)
    assert "arg=resume" not in call and "And now?" in call and "Still there?" in call, call

    # Approved work runs in a worktree there and reaches Huddle's tools through the connection.
    node.tool("neon", "huddle_register", modelFamily="Gemini", modelId="fixture")
    people = ["codex-devbox", "neon"]
    goal = dict(goal="Build a form", agentIds=people, workspaceMode="worktree", requestId=key())
    plan = node.request(project + "/huddles", goal)
    plan_url, revision = project + "/huddles/" + plan["huddleId"], lambda: node.request(plan_url)["huddle"]["revision"]
    for name in people:
        node.tool(
            name, "huddle_plan_role", huddleId=plan["huddleId"], expectedRevision=revision(), role=name,
            contribution="Do a part", requestId=key(),
        )
    for name in people:
        node.tool(name, "huddle_plan_accept", huddleId=plan["huddleId"], expectedRevision=revision(), requestId=key())
    calls()
    node.request(plan_url + "/decision", dict(decision="Approve", expectedRevision=revision(), requestId=key()))
    until(
        lambda: node.request(plan_url + "/deliveries")["items"],
        lambda items: any(i["agentId"] == "codex-devbox" and i["status"] == "completed" for i in items),
    )
    call = calls()
    assert re.search(r'arg=mcp_servers\.llm-huddle\.url="http://127\.0\.0\.1:\d+/mcp\?agent=codex-devbox\.work"', call), call
    assert "huddle_plan_read" in call and "arg=workspace-write" in call, call
    branch = f"huddle/{plan['huddleId'][:8]}/codex-devbox"
    assert f"my app/.llm-huddle/worktrees/{plan['huddleId'][:8]}/codex-devbox\n" in call and branch in git(app, "branch"), call

    # The address for those tools serves nothing else, whatever port the other computer uses for it.
    port = (node.workspace / ".llm-huddle/agent-port").read_text().strip()

    def ask(path, **headers):
        body = json.dumps(dict(jsonrpc="2.0", id=1, method="tools/list")).encode()
        headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream", **headers}
        try:
            with node.client.open(urllib.request.Request(f"http://127.0.0.1:{port}{path}", body, headers), timeout=20) as answer:
                return answer.status
        except urllib.error.HTTPError as refused:
            return refused.code

    assert ask("/mcp?agent=codex-devbox.work", Host="127.0.0.1:23456") == 200
    assert ask("/mcp?agent=codex-devbox.work", Origin="http://127.0.0.1:23456") == 403
    assert ask("/api/operator/status") == 404

    terminal = dict(providerId="codex", name="There", agentId="codex-devbox", projectId=p["projectId"], requestId=key())
    session = node.request("/api/operator/sessions", terminal, expected=201)
    assert session["projectId"] == p["projectId"] and session["agentId"] == "codex-devbox", session
    log = home / "calls.log"
    until(lambda: log.exists() and log.read_text(encoding="utf-8"), lambda text: text and "remote-home/my app" in text)
    node.request("/api/operator/sessions/" + session["sessionId"] + "/stop", dict(requestId=key()))

    # Without the computer the agent waits, and it has no folder in other projects.
    node.request(computers + "/devbox", method="DELETE")
    assert node.request(project + "/team")["agents"][0]["status"] == "waiting-for-host"
    other = node.request("/api/operator/projects", dict(name="Other", requestId=key()))["projectId"]
    chat = dict(title="x", agentIds=["codex-devbox"], requestId=key())
    node.request(f"/api/operator/projects/{other}/chats", chat, expected=400)
    print(f"PASS {first} -> {second}: an agent on another computer answers, works in its worktree and keeps its place")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("first", choices=["python", "dotnet"])
    parser.add_argument("second", choices=["python", "dotnet"])
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
        node = Node(Path(directory))
        try:
            workflow(node, args.first, args.second)
        finally:
            node.stop()
