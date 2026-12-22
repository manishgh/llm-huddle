"""Run the same wire-level contract against either installed server, or switch mid-test."""

import argparse
import http.cookiejar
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
        self.client = urllib.request.build_opener(
            urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar())
        )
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
                self.request("/api/dashboard/status")
                return
            except OSError:
                time.sleep(0.075)
        raise TimeoutError(edition)

    def stop(self):
        if self.process is not None:
            self.process.terminate()
            self.process.wait(timeout=20)
            self.process = None
            if self.edition == "dotnet" and (self.workspace / ".llm-huddle" / "terminal-host.lock").exists():
                self.cli("stop-terminals")  # .NET terminals outlive the server and would keep the folder in use.

    def request(self, path, body=None, token=None, expected=200, method=None, extra_headers=None):
        headers = {
            "Origin": self.origin,
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
        }
        if token:
            headers["Authorization"] = "Bearer " + token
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

    def tool(self, token, tool_name, meta=None, denied=False, **args):
        result = self.request(
            "/mcp",
            {
                "jsonrpc": "2.0",
                "id": 1,
                "method": "tools/call",
                "params": {"name": tool_name, "arguments": args, **({"_meta": meta} if meta else {})},
            },
            token,
        )["result"]
        if denied:
            assert result.get("isError"), tool_name
            return
        assert not result.get("isError"), result
        return json.loads(result["content"][0]["text"])


def workflow(node, first, second):
    node.edition = first
    desktop = {"X-Huddle-Desktop": "1"}
    node.start(first)
    assert node.request("/api/dashboard/status", extra_headers=desktop)["localDesktop"]
    node.request("/api/operator/projects", extra_headers=desktop)
    node.request("/api/operator/projects", extra_headers={**desktop, "Forwarded": "for=192.0.2.1"}, expected=401)
    node.request("/api/operator/projects", extra_headers={**desktop, "Origin": "http://example.invalid"}, expected=403)
    node.request("/mcp", {}, extra_headers=desktop, expected=401)
    node.stop()
    password = Path(node.cli("set-dashboard-password", "--generate")).read_text().strip()
    tokens = {a: node.cli("agent-token", "--agent", a) for a in ["codex", "neon"]}
    node.start(first, "--require-dashboard-password")
    node.request("/api/operator/projects", extra_headers=desktop, expected=401)
    node.request("/api/operator/projects", expected=401)
    node.request("/api/dashboard/login", {"password": password})
    for agent, family in [("codex", "CodexGpt"), ("neon", "Gemini")]:
        node.tool(tokens[agent], "huddle_register", modelFamily=family, modelId="fixture")
    project_body = {"name": "Fixture", "description": "Review R&D, C++ and Grüße.", "requestId": key()}
    project = node.request("/api/operator/projects", project_body)
    owner = project["requestedByUserId"]
    legacy = node.tool(
        tokens["codex"],
        "huddle_collab_create_project",
        agentId="codex",
        name="Review",
        kind="Research",
        description="Compare results",
        requestedByUserId=owner,
        requestId=key(),
    )
    invitation = node.tool(
        tokens["codex"],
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
    for agent, token in tokens.items():
        node.tool(
            token,
            "huddle_collab_accept",
            invitationId=iid,
            agentId=agent,
            expectedRevision=1,
            requestId=key(),
        )
    enrolled = {}
    for agent, token in tokens.items():
        chat, proof = uuid4().hex, uuid4().hex + uuid4().hex
        node.request(
            "/api/chat-endpoints/enroll", dict(chatId=chat, proof=proof, host=agent, title="Fixture"), token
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
    for rev, agent in enumerate(tokens, 1):
        node.tool(
            tokens[agent],
            "huddle_plan_role",
            huddleId=hid,
            expectedRevision=rev,
            role=agent,
            contribution="Review retry behavior",
            requestId=key(),
        )
    node.tool(tokens["codex"], "huddle_plan_accept", huddleId=hid, expectedRevision=3, requestId=key())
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
        tokens["neon"],
        "huddle_collab_start",
        invitationId=iid,
        agentId="neon",
        expectedRevision=1,
        requestId=key(),
    )["workAuthorized"]
    node.tool(
        tokens["codex"],
        "huddle_chat_send",
        meta=enrolled["codex"],
        connectionId=connection,
        message="Ready for review",
    )
    node.tool(
        tokens["neon"], "huddle_chat_read", meta=enrolled["codex"], connectionId=connection, denied=True
    )
    assert node.request("/api/operator/projects", project_body)["projectId"] == project["projectId"]
    assert node.request(base, create)["huddleId"] == hid
    node.request(
        url + "/decision", {"decision": "Approve", "expectedRevision": 3, "requestId": key()}, expected=409
    )
    for token in tokens.values():
        node.tool(token, "huddle_plan_accept", huddleId=hid, expectedRevision=4, requestId=key())
    approval = node.request(
        url + "/decision", {"decision": "Approve", "expectedRevision": 4, "requestId": key()}
    )
    assert approval["workAuthorized"]
    wake = dict(huddleId=hid, expectedRevision=4, requestId=key(), mode="antigravity-approved")
    claim = node.tool(tokens["neon"], "huddle_plan_delivery", **wake, status="attempted")
    assert claim["acquired"] and claim["lease"]
    progress = dict(huddleId=hid, approvedRevision=4, message="Fixture verified", requestId=key())
    node.tool(tokens["neon"], "huddle_plan_discuss", **progress)
    node.start(first)
    transcript = node.tool(
        tokens["neon"], "huddle_chat_read", meta=enrolled["neon"], connectionId=connection
    )
    assert [m["message"] for m in transcript["messages"]] == ["Ready for review"]
    node.request(chats + "/" + connection + "/revoke", {})
    node.tool(
        tokens["neon"], "huddle_chat_read", meta=enrolled["neon"], connectionId=connection, denied=True
    )
    node.request(
        "/api/operator/conversations/" + iid + "/decision",
        dict(decision="Revoke", scope="Once", expectedRevision=1, requestId=key()),
    )
    node.tool(
        tokens["neon"],
        "huddle_collab_start",
        invitationId=iid,
        agentId="neon",
        expectedRevision=1,
        requestId=key(),
        denied=True,
    )
    replay = node.tool(tokens["neon"], "huddle_plan_delivery", **wake, status="attempted")
    assert not replay["acquired"] and not replay["lease"]
    outcome = node.tool(
        tokens["neon"], "huddle_plan_delivery", **wake, status="uncertain", lease=claim["lease"]
    )
    assert outcome["status"] == "uncertain"
    node.tool(tokens["neon"], "huddle_plan_discuss", **progress)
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
        f"PASS {first} -> {second} -> {first}: session, tokens, approvals, delivery lease, retries and work history"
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
