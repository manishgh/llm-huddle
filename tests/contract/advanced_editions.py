"""Check metered planning against a fake HTTP provider and PTY metadata across server editions."""

import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import sys
import tempfile
import threading
import time
import urllib.request

from editions import Node, key


def wait(read, check):
    for _ in range(160):
        result = read()
        if check(result):
            return result
        time.sleep(0.125)
    raise AssertionError(f"Timed out: {result!r}")


class FakeProvider(BaseHTTPRequestHandler):
    def do_POST(self):
        assert self.headers["Authorization"] == "Bearer fixture-only"
        req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        assert req["max_completion_tokens"] == 512 and "tools" not in req
        self.server.calls += 1
        output = {"action": "propose", "role": "Auditor", "contribution": "Review the evidence"}
        data = json.dumps(
            dict(
                choices=[dict(message=dict(content=json.dumps(output)), finish_reason="stop")],
                usage=dict(prompt_tokens=20, completion_tokens=10),
            )
        ).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass


def workflow(n, first, second, provider):
    n.edition = first
    n.cli("init")
    config_file = n.workspace / ".llm-huddle/config.json"
    cfg = json.loads(config_file.read_text(encoding="utf-8-sig"))
    cfg.update(
        planningApiProfiles={"api-fixture": "fixture"},
        profiles={
            "fixture": dict(
                profileId="fixture",
                cacheRevision="1",
                kind="openai-compatible",
                modelId="fixture",
                billing="MeteredApi",
                apiKeyEnvVar="HUDDLE_FIXTURE_KEY",
                inputUsdPerMillion=1,
                outputUsdPerMillion=1,
                endpointUrl=f"http://127.0.0.1:{provider.server_port}/v1/chat/completions",
            )
        },
    )
    cfg["managedCliProviders"] = [
        dict(
            providerId="fixture",
            displayName="Terminal fixture",
            command=sys.executable,
            arguments=[
                "-u",
                "-c",
                "print('fixture ready',flush=True); value=input(); print('received '+value,flush=True); input()",
            ],
        )
    ]
    config_file.write_text(json.dumps(cfg))
    n.env["HUDDLE_FIXTURE_KEY"] = "fixture-only"
    n.start(first)
    n.tool("neon", "huddle_register", modelFamily="Gemini", modelId="fixture")
    p = n.request("/api/operator/projects", dict(name="Metered fixture", requestId=key()))
    base = "/api/operator/projects/" + p["projectId"] + "/huddles"
    h = n.request(
        base,
        dict(
            goal="Review the fixture",
            agentIds=["api-fixture", "neon"],
            requestId=key(),
            planningBudgetUsd=1,
        ),
    )
    url = base + "/" + h["huddleId"]
    before = wait(lambda: n.request(url), lambda v: any(p.get("role") for p in v["huddle"]["participants"]))
    assert before["budget"]["calls"] == 1 and before["budget"]["reservedUsd"] > 0
    start = dict(providerId="fixture", name="Contract terminal", requestId=key())
    info = n.request("/api/operator/sessions", start, expected=201)
    session = "/api/operator/sessions/" + info["sessionId"]
    wait(lambda: n.request(session + "/output"), lambda v: "fixture ready" in v["text"])
    # The terminal stays open while the server restarts.
    n.stop(keep_terminals=True)
    n.start(first)
    assert "fixture ready" in n.request(session + "/output")["text"]
    # The page reads it from one open response.
    live = urllib.request.Request(
        n.origin + "/api/operator/live?terminals=" + info["sessionId"] + ":0", headers={"X-Huddle-Desktop": "1"}
    )
    with n.client.open(live, timeout=15) as lines:
        assert json.loads(lines.readline())["type"] == "start"
        shown = json.loads(lines.readline())
    assert shown["type"] == "terminal" and shown["sessionId"] == info["sessionId"] and shown["text"], shown
    n.request(session + "/input", dict(input="hello\r", requestId=key()))
    wait(lambda: n.request(session + "/output"), lambda v: "received hello" in v["text"])
    n.request(session + "/resize", dict(columns=96, rows=26))
    n.request(session + "/stop", dict(requestId=key()))
    n.start(second)
    reloaded = n.request("/api/operator/sessions", start, expected=201)
    assert reloaded["sessionId"] == info["sessionId"] and reloaded["state"] in ("Stopped", "Exited")
    assert n.request(session + "/output")["text"] == ""
    # Change the revision on the replacement server and confirm it recognizes the original price/model binding.
    n.tool(
        "neon",
        "huddle_plan_role",
        huddleId=h["huddleId"],
        expectedRevision=2,
        role="Reviewer",
        contribution="Review",
        requestId=key(),
    )
    after = wait(
        lambda: n.request(url),
        lambda v: v["budget"]["calls"] >= 2 and v["budget"]["attempts"][-1]["status"] == "Role proposed",
    )
    assert after["budget"]["calls"] == 2
    assert provider.calls == 2
    print(
        f"PASS {first} -> {second}: native terminal input/output, bounded provider calls and model binding"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("first", choices=["python", "dotnet"])
    parser.add_argument("second", choices=["python", "dotnet"])
    args = parser.parse_args()
    with (
        tempfile.TemporaryDirectory() as tmp,
        ThreadingHTTPServer(("127.0.0.1", 0), FakeProvider) as provider,
    ):
        provider.calls = 0
        threading.Thread(target=provider.serve_forever, daemon=True).start()
        n = Node(Path(tmp))
        try:
            workflow(n, args.first, args.second, provider)
        finally:
            n.stop()
            provider.shutdown()
