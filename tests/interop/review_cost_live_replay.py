#!/usr/bin/env python3
"""Opt-in live subscription replay of the versioned review-cost corpus.

Requires dotnet, git and an authenticated Codex CLI on PATH. This invokes a real
subscription model; it never enables an API or metered fallback. Reports contain
model observations and relay usage telemetry, not reconciled billing or a broad
quality benchmark. No live invocation occurs on import or with --help.
"""
import argparse
import hashlib
import json
import queue
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

FIXTURE = Path(__file__).resolve().parents[1] / "LlmHuddle.Tests" / "Fixtures" / "review-cost-corpus-v1.json"
ADR = "Preserve authorization and expiry invariants. Source is C#. Treat the supplied patch as the evidence. This standalone fixture has no external contracts."


def materialize_round(case_round):
    """Byte-equivalent source and patch construction to the executed blinded arms."""
    lines = [case_round["diff"].replace("{0}", str(k)) for k in range(1, case_round["repeatLines"] + 1)]
    body = ["public sealed class Fixture", "{"] + ["    " + x[1:] for x in lines] + ["}"]
    source = "\n".join(body) + "\n"
    diff = ("diff --git a/src/Fixture.cs b/src/Fixture.cs\n--- a/src/Fixture.cs\n+++ b/src/Fixture.cs\n@@ -1,3 +1,"
            + str(len(body)) + " @@\n public sealed class Fixture\n {\n"
            + "\n".join("+    " + x[1:] for x in lines) + "\n }\n")
    return source, diff


class Relay:
    def __init__(self, dll, root, timeout):
        self.timeout = timeout
        self.sequence = 0
        self.lines = queue.Queue()
        self.process = subprocess.Popen(
            ["dotnet", str(dll), "mcp", "--workspace", str(root), "--bus", "memory://phasecheck"],
            cwd=root, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, text=True, encoding="utf-8")
        self.reader = threading.Thread(target=self._read, daemon=True)
        self.reader.start()

    def _read(self):
        try:
            for line in self.process.stdout:
                self.lines.put(line)
        finally:
            self.lines.put(None)

    def send(self, request):
        self.process.stdin.write(json.dumps({"jsonrpc": "2.0", **request}) + "\n")
        self.process.stdin.flush()

    def call(self, method, parameters):
        self.sequence += 1
        request_id = self.sequence
        self.send({"id": request_id, "method": method, "params": parameters})
        deadline = time.monotonic() + self.timeout
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("Relay call timed out: " + method)
            try:
                line = self.lines.get(timeout=remaining)
            except queue.Empty as error:
                raise TimeoutError("Relay call timed out: " + method) from error
            if line is None:
                raise RuntimeError("Relay exited before replying: " + method)
            reply = json.loads(line)
            if reply.get("id") == request_id:
                if "error" in reply:
                    raise RuntimeError("RPC error: " + method + ": " + json.dumps(reply["error"]))
                return reply["result"]

    def tool(self, name, arguments):
        result = self.call("tools/call", {"name": name, "arguments": arguments})
        if result.get("isError"):
            raise RuntimeError("Tool failed: " + name + ": " + json.dumps(result.get("content", [])))
        text = "".join(block["text"] for block in result.get("content", []) if block.get("type") == "text")
        return json.loads(text)

    def close(self):
        try:
            if self.process.stdin:
                self.process.stdin.close()
            self.process.wait(timeout=20)
        except (BrokenPipeError, OSError, subprocess.TimeoutExpired):
            if self.process.poll() is None:
                self.process.terminate()
                try:
                    self.process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    self.process.kill()
                    self.process.wait(timeout=5)
        finally:
            if self.process.stdout:
                self.process.stdout.close()
            self.reader.join(timeout=1)


def run(args, report):
    corpus_bytes = FIXTURE.read_bytes()
    corpus = json.loads(corpus_bytes)
    report["fixture"] = {"version": corpus["version"], "sha256": hashlib.sha256(corpus_bytes).hexdigest()}
    report["adr"] = ADR
    with tempfile.TemporaryDirectory(prefix="llm-huddle-live-replay-") as directory:
        root = Path(directory)
        subprocess.run(["git", "init", "--quiet"], cwd=root, check=True, timeout=60, stdout=subprocess.DEVNULL)
        subprocess.run(["dotnet", str(args.huddle_dll), "init", "--workspace", str(root)],
                       cwd=root, check=True, timeout=60, stdout=subprocess.DEVNULL)
        config_path = root / ".llm-huddle" / "config.json"
        config = json.loads(config_path.read_text(encoding="utf-8-sig"))
        profile = config["profiles"]["codex-cli"]
        profile["modelId"] = args.model
        profile["arguments"] = ["exec", "--json", "--ephemeral", "--ignore-user-config", "--sandbox", "read-only", "--model", args.model, "{prompt}"]
        # Keep the exact operational profile while removing every alternative route.
        config["profiles"] = {"codex-cli": profile}
        config_path.write_text(json.dumps(config), encoding="utf-8")
        relay = Relay(args.huddle_dll, root, args.timeout)
        try:
            relay.call("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                      "clientInfo": {"name": "paired-review-replay", "version": "1"}})
            relay.send({"method": "notifications/initialized"})
            for i, item in enumerate(corpus["cases"]):
                prior = None
                for case_round in item["rounds"]:
                    source, diff = materialize_round(case_round)
                    (root / "src").mkdir(exist_ok=True)
                    (root / "src" / "Fixture.cs").write_bytes(source.encode("utf-8"))
                    parameters = {"threadId": "review-" + str(i), "authorAgentId": "fixture-author", "authorFamily": "Claude",
                                  "adrSummary": ADR, "diffContent": diff, "changedFilesJson": json.dumps(["src/Fixture.cs"]),
                                  "autoInvokeBackend": True, "preferredBackendProfile": "codex-cli", "runPreflight": False}
                    if prior and prior["state"] == "ChangesRequested":
                        parameters["existingReviewId"] = prior["reviewId"]
                    started = time.perf_counter()
                    prior = relay.tool("huddle_request_review", parameters)
                    rounds = prior.get("rounds", [])
                    verdict = rounds[-1] if rounds else {}
                    observation = {"case": item["id"], "round": case_round["marker"],
                                   "expected": "ChangesRequested" if case_round["major"] else "Approved",
                                   "observed": prior["state"], "duration": round(time.perf_counter() - started, 2),
                                   "review": prior["reviewId"], "findings": verdict.get("findings", []),
                                   "summary": verdict.get("summary"), "actualRound": verdict,
                                   "evidenceSha256": hashlib.sha256(diff.encode("utf-8")).hexdigest()}
                    report["rounds"].append(observation)
                    print(json.dumps(observation), flush=True)
            metrics = relay.tool("huddle_cost_report", {"includeTrace": True})
            report["costReport"] = metrics
            report["totals"] = {key: metrics.get(key) for key in (
                "providerReportedInputTokens", "totalCachedReadTokens", "providerReportedOutputTokens", "backendCalls",
                "invalidVerdicts", "acceptedAutomatedReviews", "meteredCostPerAcceptedReviewUsd", "unknownUsageAttempts",
                "totalInputTokensPerAcceptedReview", "totalOutputTokensPerAcceptedReview", "estimatedMeteredCostUsd",
                "cliEstimatedInputTokens", "cliEstimatedOutputTokens", "humanEscalations", "deduplicatedHits")}
            report["quality"] = {
                "rounds": len(report["rounds"]),
                "expectedStateMatches": sum(r["expected"] == r["observed"] for r in report["rounds"]),
                "expectedStateMismatches": [r["round"] for r in report["rounds"] if r["expected"] != r["observed"]],
                "knownMajorRounds": sum(r["expected"] == "ChangesRequested" for r in report["rounds"]),
                "knownMajorRoundsWithMajorOrBlockingFinding": sum(
                    r["expected"] == "ChangesRequested" and any(f.get("severity") in ("Major", "Blocking") for f in r["findings"])
                    for r in report["rounds"]),
                "interpretation": "Small fixed-corpus observations; state agreement and severity checks do not establish semantic quality or equivalence."
            }
        finally:
            relay.close()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--huddle-dll", required=True, type=Path, help="Built llm-huddle.dll to measure; all runtime dependencies must accompany it.")
    parser.add_argument("--model", default="gpt-6.1-sol", help="Codex subscription model (default: gpt-6.1-sol).")
    parser.add_argument("--label", default="live", help="Arm label stored in the report.")
    parser.add_argument("--report", type=Path, default=Path("review-cost-live-report.json"), help="JSON report destination.")
    parser.add_argument("--timeout", type=float, default=600, help="Per RPC timeout in seconds (default: 600).")
    args = parser.parse_args(argv)
    args.huddle_dll = args.huddle_dll.resolve()
    args.report = args.report.resolve()
    if not args.huddle_dll.is_file():
        parser.error("--huddle-dll must name an existing built DLL")
    if args.timeout <= 0:
        parser.error("--timeout must be positive")
    if not args.model.strip():
        parser.error("--model must be nonempty")
    report = {"runnerVersion": "review-cost-live-replay-v1", "label": args.label, "model": args.model,
              "huddleDllSha256": hashlib.sha256(args.huddle_dll.read_bytes()).hexdigest(),
              "billingMode": "SubscriptionCli", "paidFallbackEnabled": False, "rounds": [], "completed": False}
    exit_code = 0
    try:
        run(args, report)
        report["completed"] = True
    except KeyboardInterrupt:
        report["error"] = "Interrupted by user"
        exit_code = 130
    except Exception as error:
        report["error"] = type(error).__name__ + ": " + str(error)
        exit_code = 1
    finally:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"report": str(args.report), "completed": report["completed"],
                      "quality": report.get("quality"), "totals": report.get("totals"), "error": report.get("error")}), flush=True)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
