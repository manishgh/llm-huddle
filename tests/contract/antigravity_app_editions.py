"""Antigravity answers through its app without its command-line tool, and a deleted project leaves nothing behind."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading

from editions import Node, key
from llm_huddle.antigravity_app import Calls, hand_over
from native_editions import until

CHAT = "6b3f1a52-5f9c-4c39-9a3b-0d7c4b7d9e11"
# Stands in for Antigravity's own agentapi: it accepts the message and names the chat.
API = "import json, sys; print(json.dumps(dict(conversationId=%r)))" % CHAT


def workflow(node, first, second):
    app = Path(node.env["LOCALAPPDATA"]) / "Programs/antigravity/Antigravity.exe"
    app.parent.mkdir(parents=True)
    app.touch()
    home = Path(node.env["GEMINI_CONFIG_DIR"])
    (home / "config").mkdir(parents=True)
    own = dict(mcpServers=dict(other=dict(command="keep")))
    (home / "config/mcp_config.json").write_text(json.dumps(own))
    node.env["PATH"] = str(Path(shutil.which("dotnet")).parent)
    node.edition = first
    node.start(first)
    made = node.request(
        "/api/operator/start-project",
        dict(name="App", workspacePath=str(node.workspace), agents=[dict(host="antigravity")], requestId=key(), message="Hello app"),
    )
    assert not made["problems"], made
    project = "/api/operator/projects/" + made["projectId"]
    url = project + "/huddles/" + made["threadId"]
    settings = json.loads((home / "config/mcp_config.json").read_text())["mcpServers"]
    assert settings["other"] == dict(command="keep") and "huddle_answer" in settings["huddle"]["enabledTools"], settings
    assert len(json.loads((home / "config/config.json").read_text())["sidecars"]) == 1

    calls, stop = Calls(node.workspace / ".llm-huddle/antigravity-calls.db"), threading.Event()

    seen, hook = [], json.loads((home / "config/hooks.json").read_text())["huddle"]["PreInvocation"][0]["command"]

    def ask_hook(chat, text):
        asked = dict(conversationId=chat, rootConversationId=chat, invocationNum=0, lastUserInput=text, workspacePaths=[str(node.workspace)])
        done = subprocess.run(
            hook, shell=True, input=json.dumps(asked), capture_output=True, text=True, encoding="utf-8", timeout=30, env=dict(os.environ, **node.env)
        )
        assert done.returncode == 0, done
        steps = json.loads(done.stdout).get("injectSteps", [])
        return steps and steps[0]["systemMessage"]["systemMessage"]

    def inside_the_app():
        while not stop.wait(0.3):
            hand_over(calls, made["projectId"], [sys.executable, "-c", API], home / "events")
            while row := calls.first("SELECT id,prompt FROM antigravity_calls WHERE status='sent'"):
                # The chat shows the owner's words only. The app asks the hook for the rest.
                seen.append((row["prompt"], ask_hook(CHAT, "Hello app"), ask_hook(CHAT, "Hello app")))
                done = tool_text(node, "huddle_answer", callId=row["id"], answer="Hello from the app")
                assert done == "Delivered.", done

    def replies():
        events = node.request(url)["events"]
        return [e["message"] for e in events if e["kind"] == "work.native_reply"]

    worker = threading.Thread(target=inside_the_app, daemon=True)
    worker.start()
    until(replies, lambda r: r == ["Hello from the app"])
    stop.set()
    worker.join()
    (shown, rules, again), = seen
    assert shown == "Hello app" and not again, seen
    assert 'You are "antigravity"' in rules and "huddle_answer" in rules and "Hello app" not in rules, rules
    assert calls.first("SELECT native_id FROM antigravity_calls")["native_id"] == CHAT

    node.start(second)
    node.request("/api/operator/trash/move/" + made["projectId"], {})
    node.request("/api/operator/trash/delete/" + made["projectId"], {})
    node.request(project, expected=404)
    assert node.request("/api/operator/trash")["items"] == []
    node.stop()
    left = [p.name for p in (node.workspace / ".llm-huddle").rglob("*.db*") if b"Hello from the app" in p.read_bytes()]
    assert not left, left


def tool_text(node, name, **args):
    call = dict(jsonrpc="2.0", id=1, method="tools/call", params=dict(name=name, arguments=args))
    return node.request("/mcp", call, "antigravity")["result"]["content"][0]["text"]


if __name__ == "__main__":
    if os.name != "nt":
        sys.exit("The stand-in for the installed app needs Windows.")
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
        node = Node(Path(directory))
        try:
            workflow(node, *sys.argv[1:3])
        finally:
            node.stop()
    print("PASS Antigravity app and delete forever")
