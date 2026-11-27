# llm-huddle Offline Route Evaluator (`tools/route-eval`)

Read-only, offline Python 3 standard-library evaluator for exported `huddle_cost_report` traces (`includeTrace: true`) and optional human-labeled expected review outcomes.

## Design Guarantees

- **Strictly offline & read-only**: Uses only the Python 3 standard library (`json`, `decimal`, `datetime`, `argparse`, `unittest`, etc.) with zero network or subprocess calls and never mutates input files.
- **Missing costs stay unknown (`null` / `unknown`)**: `MeteredApi` attempts require `usageSource == "provider_reported"` and a recorded `estimatedMeteredCostUsd`; partial, estimated, historical, or missing usage propagates `null` (`unknown`) rather than inventing `$0`.
- **Zero marginal API subscriptions**: `SubscriptionCli` and `SubscriptionInteractive` profiles report `$0.000000` marginal metered API dollars when recorded while flagging subscription usage explicitly.
- **Separate mixed-profile review attribution**: Reviews touched by more than one profile (such as a failed/rate-limited attempt followed by automatic fallback, or multi-round cross-profile handoffs) are attributed under `mixedProfileReviews` so a single approval never credits two profiles.
- **Paired quality comparison**: Head-to-head quality metrics (`accuracyRatio`, `falseApprovals`, `falseRejections`, `unexpectedEscalations`, `invalidVerdicts`, and optional `expectedFinding` checks) are computed **only** on labeled cases that **both** profiles actually reviewed (produced a committed review round on).

## Quick Verification (Runs Unit Tests + Sample Evaluation)

Cross-platform single command (Windows, Linux, macOS):

```sh
# Linux / macOS (or Windows with python3 on PATH):
python3 tools/route-eval/route_eval.py --check

# Windows py launcher:
py -3 tools/route-eval/route_eval.py --check
```

Run tests or evaluator separately:

```sh
# Unit tests only:
python3 -m unittest discover -s tools/route-eval/tests -p "test_*.py" -v

# Evaluate an exported huddle_cost_report (JSON or human-readable text):
python3 tools/route-eval/route_eval.py \
  --report tools/route-eval/samples/sample_cost_report.json \
  --labels tools/route-eval/samples/sample_expected_outcomes.json \
  --format text
```

## Input Formats

1. **`--report <path>`** *(repeatable)*: JSON exported from the `huddle_cost_report` MCP tool with `{"includeTrace": true}` (accepts direct `CostTelemetryReport` JSON, MCP `CallToolResult` envelopes, or `{"costReport": ...}` replay artifacts).
2. **`--labels <path>`** *(optional)*: Human-labeled expected outcomes JSON matching cases via `diffArtifactId`, `reviewIds`, `reviewsByProfile`, `evidenceHash`, `evidenceHeadRevision`, `taskId`, or `threadId` (with optional `roundNumber` and `expectedFinding` rules). See [sample_expected_outcomes.json](./samples/sample_expected_outcomes.json).
