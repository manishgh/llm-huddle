# Review cost corpus v1

Run from the repository root:

```powershell
dotnet test tests/LlmHuddle.Tests --filter FullyQualifiedName~ReviewCostBaselineTests --logger "console;verbosity=detailed"
```

The JSON is a versioned deterministic accounting fixture. Each round provides a patch, a scripted verdict label, and disjoint provider-style token counters. The long case expands the numbered line template exactly 400 times. Changes to patches, counters, or labels require a new corpus version when comparing baselines.

The test invokes the ordinary cross-model coordinator and review state machine, then reads the persisted telemetry. Four tasks produce five verdicts: clean approval, unresolved seeded major finding, long clean approval, and a major finding followed by an approved second-round fix. Cold replay additionally incurs a scripted 429 attempt with 50 reported input tokens before automatic fallback. Warm replay shares the response cache and explicitly selects the successful profile. Phase two keys the complete effective prompt and semantic prior findings, so generated notification and finding identifiers do not prevent equivalent review reuse.

Fixture rates in USD per million tokens are 2 input, 0.2 cache read, 2.5 cache write, and 10 output; the throttled profile uses 1 input. Expected cold totals are 12,850 uncached input, 2,700 read, 200 write, and 730 output tokens, six backend calls, one fallback retry and one separate fix-round invocation, and USD 0.033990. Three tasks reach approval, so all cohort effort costs USD 0.011330 per accepted review. Warm totals are five served requests, five relay cache hits, zero backend calls, zero newly billed tokens and USD 0. Both phases retain the unresolved major finding. Measured latency varies by machine. Ledger task latency spans the first attempt start through the final attempt completion for each logical task; wall-clock latency additionally includes coordinator work. Both use the nearest-rank percentile method: sort four task durations, then select index ceil(p × 4) - 1 (p50 is the second value and p95 the fourth). Both measurements are printed separately. Avoided token counts are estimates from the relay cache and are printed separately from newly billed counters.

These are fixture accounting measurements, not provider invoices, real model quality scores, or demonstrated production savings. The backend labels its usage `provider_reported` to exercise that ingestion path; every provider request identifier starts with `fixture-`.

## Phase two paired replay

```sh
dotnet test tests/LlmHuddle.Tests --filter "FullyQualifiedName~ReviewCostBaselineTests|FullyQualifiedName~ReviewCostPhaseTwoReplayTests|FullyQualifiedName~ReviewVerdictConcurrencyTests" --logger "console;verbosity=detailed"
```

The unchanged phase-one test was run before implementation on 2026-11-22: cold six calls / USD 0.033990, warm zero calls / five relay hits / USD 0, three accepted tasks, zero scripted false approvals, zero human escalations. Phase two preserves these accounting results on the same corpus. The JSON SHA256 over canonical UTF-8 with LF newlines is `fc3c4abeeead7a8876fcea3a82ba0a040da47a1cb61ce6c726cc93d7431b10fc`; the paired test checks it before replay.

The primary comparison uses the original four cases and five rounds without added history. Phase-two estimates come from the actual compiled prompts supplied to the backend. Phase-one inputs are explicitly reconstructed using the original review instruction, pinned ADR, same expanded diff, original operation footer, and the request-time history including the previous verdict in the fix round. The just-submitted verdict is excluded. An isolated renderer using the preserved genuine phase-one Core binary independently confirmed the reconstructed estimates below (Core DLL SHA256 `682856f106bc40b9169b1fbfca4c221fd361d35f8fb02a9d88d8d207c679d8c2`). This validates rendering, rather than claiming the reconstructed requests were captured during the first baseline run.

| Original case / round | Phase-one rendered estimate | Phase-two actual rendered estimate |
| --- | ---: | ---: |
| clean / CLEAN | 455 | 539 |
| known-major / MAJOR | 455 | 538 |
| long-diff / LONG | 5228 | 5311 |
| second-round-fix / FIX-BEFORE | 457 | 540 |
| second-round-fix / FIX-AFTER | 532 | 658 |
| Five unique rounds | 7127 | 7586 |

At this revision the default phase-two constraints and evidence manifest increase the local estimate by 459 tokens (6.440%) on this small corpus. The duplicate cold retry is excluded from this five-prompt comparison. No token or dollar reduction is demonstrated on the original sequential corpus. `LLM_HUDDLE_PHASE_ONE_PROMPT_CAPTURE` optionally names a JSON output file for the reconstructed original compiler requests, allowing the preserved original renderer to be rerun independently. Estimates use the repository character-based estimator, not a provider tokenizer.

## Disclosed history stress comparison

The separate compiler stress test overlays 30 historical summaries, each containing 800 repeated characters, on the same immutable labeled payloads. It compares the unbounded compiler with a policy capped at 7000 input / 2048 output tokens and the default four-summary / 1200-history-token selector. This overlay is not the original phase-one corpus workload. It preserves every patch and ADR byte, verifies evidence hashes, and reruns the scripted verdict backend on both compiled prompts.

| Round | Unbounded estimate | Bounded estimate |
| --- | ---: | ---: |
| CLEAN | 7015 | 1300 |
| MAJOR | 7014 | 1299 |
| LONG | 11787 | 6072 |
| FIX-BEFORE | 7016 | 1301 |
| FIX-AFTER | 7021 | 1306 |
| Total | 39853 | 11278 |

This is a 71.701% estimated rendered-token reduction, with 26 historical summaries omitted per prompt. The fixed provider-style usage remains 12800 input / 2700 read / 200 write / 730 output on each side, USD 0.033940 each (the separate compiler experiment has no throttled retry). Actual fixture cost delta is zero. Scripted verdict equality checks deterministic behavior and evidence preservation; it cannot measure live model quality, recall, precision, or actual provider savings.

## Concurrent duplicate and verdict races

The separate duplicate workload submits each of the five expanded corpus payloads twice simultaneously. A disclosed 40ms backend delay enables overlap. Ten requests produce five backend calls and five relay reuse hits; ten uncoalesced calls are the analytical reference, not a measured phase-one stress run. This is not a latency benchmark and does not imply savings for sequential unique requests.

The verdict race tests use independent store instances against the same memory bus or SQLite file. Two automated workers evaluating one pending review persist one round and one verdict message. When the stored diff changes while inference is paused, neither old response approves the revised patch. Direct conditional-write races also reject a stale resubmission snapshot after a verdict wins. The same conditional-write contract runs through a live authenticated HTTP hub and through PostgreSQL when `LLM_HUDDLE_TEST_POSTGRES` is supplied. Built-in stores implement the optional `IReviewSessionCompareExchange` capability; custom store source compatibility and their existing submission behavior are preserved. An older HTTP hub fails conditional writes conservatively. Conditional verdict persistence and the subsequent message are separate operations, so this does not promise crash-atomic notification delivery.

Immediate and background-worker execution use the same effective `code-review` identity; the committed reviewer actor remains separate provenance. The race test combines these two paths and asserts one backend call. A retryable reservation wait timeout remains visible to synchronous callers, while the autonomous worker keeps that review pending and processes other reviews. `ReviewWorkerRetryTests` verifies that behavior without waiting for the full production timeout.

## Optional live subscription replay

After a Release build, this portable Python 3 standard-library runner uses the authenticated Codex CLI on `PATH`:

```sh
dotnet build LlmHuddle.slnx -c Release
python tests/interop/review_cost_live_replay.py --huddle-dll src/LlmHuddle.Cli/bin/Release/net10.0/llm-huddle.dll --label phase2 --report review-cost-live-phase2.json
```

This opts into actual subscription model calls. It requires `dotnet`, `git`, and authenticated `codex`; it retains only the subscription profile and has no paid API fallback. The runner creates and cleans an isolated Git workspace. Optional `--model` defaults to `gpt-6.1-sol`, and `--timeout` defaults to 600 seconds per RPC. Run against a preserved phase-one binary with a different report path and label for a genuine paired live comparison. Reports contain complete findings, review states, expected-case checks, evidence hashes, usage provenance, and cost traces. These five patch verdicts are a small regression cohort, not broad model-quality equivalence. CLI usage without provider counters remains an estimate; zero metered API cost does not imply zero subscription cost.




