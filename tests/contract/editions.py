"""Run the same wire-level contract against either installed server, or switch mid-test."""

import argparse
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[2]


def key():
    return str(uuid4())


class Node:
    def __init__(self, directory):
        self.workspace = directory / "workspace"
        self.workspace.mkdir()
        self.env = {**os.environ, "LLM_HUDDLE_CREDENTIALS_DIR": str(directory / "credentials")}
        self.env["GEMINI_CONFIG_DIR"] = str(directory / "gemini")  # Never change this computer's own Antigravity.
        if os.name == "nt":
            self.env["LOCALAPPDATA"] = str(directory / "local")  # Never start this computer's own Claude.
        self.client = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.port = sock.getsockname()[1]
        self.origin = f"http://127.0.0.1:{self.port}"
        self.process = None

    def command(self, *args):
        program = (
            [sys.executable, "-m", "llm_huddle"]
            if self.edition == "python"
            else ["dotnet", str(ROOT / "src/LlmHuddle.Cli/bin/Release/net10.0/llm-huddle.dll")]
        )
        return [*program, *args, "--workspace", str(self.workspace)]

    def cli(self, *args):
        return subprocess.check_output(self.command(*args), env=self.env, text=True, timeout=30).strip()

    def start(self, edition, *options):
        self.stop()
        self.edition = edition
        self.process = subprocess.Popen(
            self.command("serve", "--port", str(self.port), *options), env=self.env, stdout=subprocess.DEVNULL
        )
        for _ in range(160):
            if self.process.poll() is not None:
                raise RuntimeError(f"{edition} exited during startup")
            try:
                self.request("/api/operator/status")
                return
            except OSError:
                time.sleep(0.075)
        raise TimeoutError(edition)

    def stop(self, keep_terminals=False):
        if self.process is not None:
            self.process.terminate()
            self.process.wait(timeout=20)
            self.process = None
            if keep_terminals:
                return
            if (self.workspace / ".llm-huddle" / "terminal-host.lock").exists():
                self.cli("stop-terminals")  # Terminals outlive the server and would keep the folder in use.

    def request(self, path, body=None, agent=None, expected=200, method=None, extra_headers=None):
        headers = {
            "Origin": self.origin,
            "X-Huddle-Desktop": "1",
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
        }
        if agent:
            headers["X-Huddle-Agent"] = agent
            del headers["X-Huddle-Desktop"]
        headers.update(extra_headers or {})
        req = urllib.request.Request(
            self.origin + path,
            headers=headers,
            method=method,
            data=json.dumps(body).encode() if body is not None else None,
        )
        try:
            resp = self.client.open(req, timeout=15)
        except urllib.error.HTTPError as error:
            resp = error
        with resp:
            raw = resp.read().decode()
            assert resp.status == expected, (path, resp.status, raw[:400])
            if not raw:
                return None
            if resp.headers.get_content_type() == "text/event-stream":
                raw = next(line[6:] for line in raw.splitlines() if line.startswith("data: "))
            return json.loads(raw)

    def tool(self, agent, tool_name, meta=None, denied=False, **args):
        result = self.request(
            "/mcp",
            {
                "jsonrpc": "2.0",
                "id": 1,
                "method": "tools/call",
                "params": {"name": tool_name, "arguments": args, **({"_meta": meta} if meta else {})},
            },
            agent,
        )["result"]
        if denied:
            assert result.get("isError"), tool_name
            return
        assert not result.get("isError"), result
        return json.loads(result["content"][0]["text"])


def workflow(node, first, second):
    node.edition = first
    agents = ["codex", "neon"]
    node.start(first)
    # The owner is whoever uses this computer. There is no sign-in, and nobody else gets in.
    node.request("/api/operator/projects")
    for refused in (
        {"X-Huddle-Desktop": "0"},
        {"Forwarded": "for=192.0.2.1"},
        {"X-Forwarded-For": "192.0.2.1"},
        {"Origin": "http://example.invalid"},
        {"Sec-Fetch-Site": "cross-site"},
    ):
        node.request("/api/operator/projects", extra_headers=refused, expected=403)
    node.request("/mcp", {}, expected=400)
    node.request("/mcp", {}, "codex", expected=403, extra_headers={"Origin": "http://example.invalid"})
    node.request("/mcp", {}, "codex", expected=403, extra_headers={"Sec-Fetch-Site": "same-site"})
    for agent, family in [("codex", "CodexGpt"), ("neon", "Gemini")]:
        node.tool(agent, "huddle_register", modelFamily=family, modelId="fixture")
    project_body = {"name": "Fixture", "description": "Review R&D, C++ and Grüße.", "requestId": key()}
    project = node.request("/api/operator/projects", project_body)
    owner = project["requestedByUserId"]
    legacy = node.tool(
        "codex",
        "huddle_collab_create_project",
        agentId="codex",
        name="Review",
        kind="Research",
        description="Compare results",
        requestedByUserId=owner,
        requestId=key(),
    )
    invitation = node.tool(
        "codex",
        "huddle_collab_invite",
        projectId=legacy["projectId"],
        requestedByUserId=owner,
        inviterAgentId="codex",
        inviteeAgentId="neon",
        inviterRole="Writer",
        inviteeRole="Reviewer",
        work="Check results",
        requestId=key(),
    )["invitation"]
    iid = invitation["invitationId"]
    for agent in agents:
        node.tool(
            agent,
            "huddle_collab_accept",
            invitationId=iid,
            agentId=agent,
            expectedRevision=1,
            requestId=key(),
        )
    enrolled = {}
    for agent in agents:
        chat, proof = uuid4().hex, uuid4().hex + uuid4().hex
        node.request(
            "/api/chat-endpoints/enroll", dict(chatId=chat, proof=proof, host=agent, title="Fixture"), agent
        )
        enrolled[agent] = {"llm-huddle/chat-id": chat, "llm-huddle/chat-proof": proof}
    chats = "/api/operator/projects/" + project["projectId"] + "/chat-connections"
    connection = node.request(
        chats,
        dict(
            leftChatId=enrolled["codex"]["llm-huddle/chat-id"],
            rightChatId=enrolled["neon"]["llm-huddle/chat-id"],
            leftRole="Writer",
            rightRole="Reviewer",
            assignment="Check results",
        ),
    )["connectionId"]
    base = "/api/operator/projects/" + project["projectId"] + "/huddles"
    create = {"goal": "Review notifications", "agentIds": ["codex", "neon"], "requestId": key()}
    hid = node.request(base, create)["huddleId"]
    url = base + "/" + hid
    for rev, agent in enumerate(agents, 1):
        node.tool(
            agent,
            "huddle_plan_role",
            huddleId=hid,
            expectedRevision=rev,
            role=agent,
            contribution="Review retry behavior",
            requestId=key(),
        )
    node.tool("codex", "huddle_plan_accept", huddleId=hid, expectedRevision=3, requestId=key())
    node.request(
        url + "/decision",
        {
            "decision": "RequestChanges",
            "expectedRevision": 3,
            "reason": "Include concurrency",
            "requestId": key(),
        },
    )
    node.start(second)
    node.request(
        "/api/operator/conversations/" + iid + "/decision",
        dict(decision="Approve", scope="Once", expectedRevision=1, requestId=key()),
    )
    assert node.tool(
        "neon",
        "huddle_collab_start",
        invitationId=iid,
        agentId="neon",
        expectedRevision=1,
        requestId=key(),
    )["workAuthorized"]
    node.tool(
        "codex",
        "huddle_chat_send",
        meta=enrolled["codex"],
        connectionId=connection,
        message="Ready for review",
    )
    node.tool(
        "neon", "huddle_chat_read", meta=enrolled["codex"], connectionId=connection, denied=True
    )
    assert node.request("/api/operator/projects", project_body)["projectId"] == project["projectId"]
    assert node.request(base, create)["huddleId"] == hid
    node.request(
        url + "/decision", {"decision": "Approve", "expectedRevision": 3, "requestId": key()}, expected=409
    )
    for agent in agents:
        node.tool(agent, "huddle_plan_accept", huddleId=hid, expectedRevision=4, requestId=key())
    approval = node.request(
        url + "/decision", {"decision": "Approve", "expectedRevision": 4, "requestId": key()}
    )
    assert approval["workAuthorized"]
    wake = dict(huddleId=hid, expectedRevision=4, requestId=key(), mode="antigravity-approved")
    claim = node.tool("neon", "huddle_plan_delivery", **wake, status="attempted")
    assert claim["acquired"] and claim["lease"]
    progress = dict(huddleId=hid, approvedRevision=4, message="Fixture verified", requestId=key())
    node.tool("neon", "huddle_plan_discuss", **progress)
    node.start(first)
    transcript = node.tool(
        "neon", "huddle_chat_read", meta=enrolled["neon"], connectionId=connection
    )
    assert [m["message"] for m in transcript["messages"]] == ["Ready for review"]
    node.request(chats + "/" + connection + "/revoke", {})
    node.tool(
        "neon", "huddle_chat_read", meta=enrolled["neon"], connectionId=connection, denied=True
    )
    node.request(
        "/api/operator/conversations/" + iid + "/decision",
        dict(decision="Revoke", scope="Once", expectedRevision=1, requestId=key()),
    )
    node.tool(
        "neon",
        "huddle_collab_start",
        invitationId=iid,
        agentId="neon",
        expectedRevision=1,
        requestId=key(),
        denied=True,
    )
    replay = node.tool("neon", "huddle_plan_delivery", **wake, status="attempted")
    assert not replay["acquired"] and not replay["lease"]
    outcome = node.tool(
        "neon", "huddle_plan_delivery", **wake, status="uncertain", lease=claim["lease"]
    )
    assert outcome["status"] == "uncertain"
    node.tool("neon", "huddle_plan_discuss", **progress)
    work = node.request(url + "/work/4")
    assert [e["kind"] for e in work["events"]] == ["work.approved", "work.progress"], work
    assert work["participants"][1]["agentId"] == "neon"
    node.request(url + "/title", dict(expectedRevision=4, title="Release review"), method="PUT")
    trash = "/api/operator/trash"
    item = "/" + project["projectId"] + "/" + hid
    node.request(trash + "/move" + item, {})
    assert any(i["title"] == "Release review" for i in node.request(trash)["items"])
    node.start(second)
    node.request(trash + "/restore" + item, {})
    assert node.request(url)["huddle"]["state"] == "Stopped"
    print(
        f"PASS {first} -> {second} -> {first}: session, approvals, delivery lease, retries and work history"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("first", choices=["dotnet", "python"])
    parser.add_argument("second", choices=["dotnet", "python"], nargs="?")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp:
        node = Node(Path(tmp))
        try:
            workflow(node, args.first, args.second or args.first)
        finally:
            node.stop()
