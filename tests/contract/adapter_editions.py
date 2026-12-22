"""Verify the shipped stdio bridge, host hook and text-only listener against a running edition."""

import argparse
import asyncio
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
from editions import Node, key


async def chat(node, issuer, bridge, conversation):
    node.edition = issuer
    args = dict(host="Antigravity", title="Review chat")
    hook = dict(conversationId=conversation, toolCall=dict(name="huddle_chat_register", args=args))
    result = subprocess.run(
        node.command("antigravity-chat-hook"),
        input=json.dumps(hook),
        text=True,
        capture_output=True,
        env=node.env,
        check=True,
    )
    ticket = json.loads(result.stdout)["overwrite"]["huddleHostTicket"]
    node.edition = bridge
    cmd = node.command("connect", "--url", node.origin + "/mcp", "--antigravity-hook")
    async with stdio_client(StdioServerParameters(command=cmd[0], args=cmd[1:], env=node.env)) as (
        read,
        write,
    ):
        async with ClientSession(read, write) as client:
            await client.initialize()
            response = await client.call_tool("huddle_chat_register", dict(args, huddleHostTicket=ticket))
            assert not response.isError, response.content
            identity = json.loads(response.content[0].text)
            try:
                replay = await client.call_tool("huddle_chat_register", dict(args, huddleHostTicket=ticket))
            except Exception:
                pass  # Some bridges reject before the request reaches the server.
            else:
                assert replay.isError
            return identity


def workflow(n, server, bridge):
    n.edition = server
    n.cli("init")
    password = Path(n.cli("set-dashboard-password", "--generate")).read_text().strip()
    tokens = {a: n.cli("agent-token", "--agent", a) for a in ("neon", "codex")}
    n.env.update(
        LLM_HUDDLE_AGENT_TOKEN=tokens["neon"],
        LLM_HUDDLE_CHAT_ADAPTER_KEY_DIR=str(n.workspace.parent / "keys"),
        LLM_HUDDLE_HOOK_TICKET_ROOT=str(n.workspace.parent / "tickets"),
    )
    n.start(server)
    n.request("/api/dashboard/login", {"password": password})
    for a, t in tokens.items():
        n.tool(t, "huddle_register", modelFamily="google" if a == "neon" else "openai", modelId="fixture")
    conversation = key()
    a = asyncio.run(chat(n, server, bridge, conversation))
    b = asyncio.run(chat(n, bridge, server, conversation))
    assert a["chatId"] == b["chatId"], (a, b)
    p = n.request("/api/operator/projects", dict(name="Adapter fixture", requestId=key()))
    project = p["projectId"]
    base = "/api/operator/projects/" + project + "/huddles"
    h = n.request(base, dict(goal="Review this fixture", agentIds=list(tokens), requestId=key()))
    config = n.workspace.parent / "model.json"
    code = "import json,os,sys; p=json.load(sys.stdin); assert 'LLM_HUDDLE_AGENT_TOKEN' not in os.environ; assert p['participantAgentId']=='neon'; print(json.dumps(dict(action='role',role='Reviewer',contribution='Check the fixture')))"
    config.write_text(
        json.dumps(
            dict(
                command=sys.executable,
                arguments=["-c", code],
                textOnly=True,
                projectId=project,
                maxModelCallsPerRun=1,
            )
        )
    )
    n.edition = bridge
    proc = subprocess.Popen(
        n.command("listen", "--url", n.origin + "/mcp", "--model-config", str(config)), env=n.env
    )
    try:
        for _ in range(120):
            # The listener ends after one call, so look at the process first and then at what it left behind.
            exited = proc.poll() is not None
            read = n.request(base + "/" + h["huddleId"])
            if any(p.get("role") == "Reviewer" for p in read["huddle"]["participants"]) and any(
                r["status"] == "accepted" for r in read["planningDeliveries"]
            ):
                break
            if exited:
                raise AssertionError(("listener exited", proc.returncode, read))
            time.sleep(0.1)
        else:
            raise AssertionError(read)
    finally:
        if proc.poll() is None:
            proc.terminate()
        proc.wait(timeout=10)
    print(
        f"PASS {bridge} adapters on {server}: cross-edition hook, single-use ticket, identical chat ID, authenticated text planning"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for arg in ("server", "bridge"):
        parser.add_argument(arg, choices=("python", "dotnet"))
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp:
        n = Node(Path(tmp))
        try:
            workflow(n, args.server, args.bridge)
        finally:
            n.stop()
