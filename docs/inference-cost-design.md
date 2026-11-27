# Inference and token-cost design for llm-huddle

**Status.** Phases one and two are implemented for automated reviews. Phase three model selection and its pilot targets remain proposed.

## What to optimize

Minimize the metered cost and elapsed time to finish a task at the required quality. A cheaper first answer can cost more once retries and missed findings are counted. Track subscription usage separately because a zero marginal API bill can still consume quota. Attribute every attempt, including fallbacks and invalid verdicts, to the same logical task.

### Phase 1 measurements

The versioned replay sends four logical reviews through the coordinator. Three reach approval, one retains a seeded major finding, and one of the three approvals requires a second round. The cold run also exercises a rate limit followed by one backend retry. Costs use the fixture’s explicit USD rates per million tokens.

| Replay | Backend calls | Provider-style tokens (uncached / read / write / output) | Avoided tokens (input / output) | Estimated USD | USD per accepted review |
| --- | ---: | --- | --- | ---: | ---: |
| Cold | 6 | 12,850 / 2,700 / 200 / 730 | 0 / 0 | 0.033990 | 0.011330 |
| Warm | 0 | 0 / 0 / 0 / 0 | 15,700 / 730 | 0 | 0 |

The warm run served five review requests from the local response cache. The corpus scripts its provider counters and verdicts to test accounting. It cannot establish model quality, production savings, or invoice accuracy. [Replay command, cases and rates](../tests/LlmHuddle.Tests/Fixtures/README.md)

A separate SQLite-backed MCP check reviewed a synthetic spelling fix with the live `gpt-6.1-sol` Codex subscription. Plain text yielded local estimates of 487 input and 49 output tokens. In a separate cold run, `codex exec --json` reported 15,414 input tokens (12,544 cached) and 51 output tokens. Both reviews were approved. Replaying the JSON-mode review recorded zero backend calls and 15,414 input / 51 output tokens avoided. That cold call took 4.60 seconds end to end, and the replay took about 5 ms. The subscription incurred zero marginal metered API dollars in these checks. The fixture and live sample measure different workloads.

### Phase two compared with phase one

Both phases used the same versioned four-case corpus with five rounds. The sequential replay has three accepted reviews, two seeded major-defect rounds, one scripted rate limit and one fallback. The fixture fixes provider counters and prices, so its cold cost per accepted review stays at **USD 0.011330** in both phases. Each warm replay serves five verdicts with zero backend calls. [Cases, per-round results and replay commands](../tests/LlmHuddle.Tests/Fixtures/README.md)

| Workload and measure | Phase one | Phase two |
| --- | ---: | ---: |
| Original five unique prompts, estimated rendered input | 7,127 tokens | 7,586 tokens |
| Same patches with 30 added historical summaries each, estimated rendered input | 39,853 tokens | 11,278 tokens |
| Two simultaneous equivalent reviews, separate relay processes sharing SQLite, actual reviewer subprocess invocations | 2 | 1 |
| Fixed-price cold replay, total USD across all accepted and unresolved work | 0.033990 | 0.033990 |

The original five prompts were **6.4% larger** with the evidence manifest and prior-verdict context. The phase-one renderer reproduced the baseline estimate from reconstructed requests. With the disclosed history overlay and a 7,000-token budget, phase two cut the estimated input by **71.7%** and retained all five patches. A separate ten-request burst on the five cases produced five backend calls and five reuse hits. Scripted verdicts matched all five labels in both phases. The two-process experiment used a configured CLI reviewer and the preserved phase-one build.

#### Live Sol 6.1 subscription

The blinded replay expanded the same changed lines into valid C# hunks and withheld fixture labels from the model. Both builds used the same pinned constraints, read-only `gpt-6.1-sol` CLI profile, a cold relay cache, and five backend calls. Input includes provider prefix-cache reads and CLI overhead.

| Observed metric | Phase one | Phase two, final review prompt |
| --- | ---: | ---: |
| Expected verdicts matched | 5/5 | 5/5 |
| Changes requested on seeded defect rounds | 2/2 | 2/2 |
| Accepted logical reviews | 3 | 3 |
| Invalid verdicts | 0 | 0 |
| Provider-reported input, including cached reads | 97,648 | 98,294 |
| Of that input, provider-cache reads | 54,656 | 62,720 |
| Provider-reported output | 545 | 473 |
| Marginal metered USD per accepted review | 0 | 0 |

An earlier phase-two run matched four of five labels. It requested changes on the repaired expiry check, approved two logical reviews, and reported 92,463 input and 679 output tokens. The revised prompt asks the reviewer to recheck each prior finding against the new patch and omit resolved findings. The final model response explicitly recognized that the revised comparison rejects expired values. With only one final run per build, normal model variation and provider-prefix reuse can affect the comparison. Paid-provider savings and production quality remain unmeasured.

To reproduce a live arm, build the desired revision and run the following from the checkout with an authenticated Codex CLI. The command creates an isolated temporary workspace and writes per-round findings and telemetry to the chosen JSON file.

```sh
dotnet build src/LlmHuddle.Cli -c Release
python tests/interop/review_cost_live_replay.py --huddle-dll src/LlmHuddle.Cli/bin/Release/net10.0/llm-huddle.dll --label phase2 --report phase2-live.json
```

### Remaining design considerations

- The ledger distinguishes provider-reported counters, CLI estimates, unknown or partial usage, historical estimates, and relay hits. Only complete provider-reported usage contributes to the provider prefix-cache ratio.
- The phase-two cache key includes the effective prompt and selected evidence, workspace scope, model/profile identity, policy, schema and output cap. A backend can supply its own cache fingerprint. Operators should bump the profile revision when an external model alias or CLI default changes.
- The router orders profiles by billing class, tier and input price. It has no per-operation evidence of success rate, retries, output cost or elapsed time. The verified Codex CLI can supply a live quality and latency baseline now. Positive direct API credentials are still needed for provider-billing measurements.

## Request path

1. **Run configured preflight and classify the operation.** Distinguish read-only review, consultation, and worktree execution at the tool entry point. A failing configured build ends the review before inference. Each claimed worktree task still invokes its backend so filesystem effects occur.
2. **Compile the smallest complete context.** Keep the rubric and approved ADR stable. Include the changed hunks, relevant contracts, unresolved findings and failing checks. On a second round include the fix and the previous finding. Keep an immutable manifest of the base and head revisions and content hashes. If a required hunk or dependency will not fit, fetch it on demand, partition the review and combine findings, or escalate. Record coverage before permitting approval. Give headless and direct API reviewers the contents they need when they cannot resolve relay artifact pointers themselves.
3. **Choose an eligible model with a budget for the whole task.** Filter first by role, available credentials, required reviewer family, context capacity, and permitted billing mode. Honor an explicit profile selection. For automatic selection, rank eligible profiles using measured cost per accepted result for that operation and complexity. Start with a small model only on task classes where it meets the quality target. Reserve input and capped output costs atomically before dispatch, reconcile reported usage after the attempt, and bound retries and paid fallback by the remaining task budget. Keep a separate subscription quota measure. High-risk reviews can go directly to the qualified reviewer.
4. **Reuse a read-only result only when its inputs match.** The versioned key preserves effective prompt content and block boundaries. It includes the schema, selected evidence, workspace scope, profile, output cap and optional backend fingerprint. The relay ignores older keys. A renewable store reservation coalesces identical calls, and a conditional review-session update protects a newer patch from a late verdict. Worktree execution bypasses response reuse.
5. **Bound output and validate the result.** Request a short verdict and findings with file, line, severity and evidence. Give the reviewer room to report every material finding. Truncation, missing coverage or malformed output escalates for human review. Preserve the existing maximum review rounds and the immediate escalation on invalid automated replies.

## Measure billed work and avoided work separately

The attempt ledger links task, invocation, and review IDs to the operation, profile/model, prompt and evidence hashes, outcome, timing and rate-card snapshot. Connectors retain raw usage and provider request identifiers when available. Records written before provenance tracking are classified as legacy estimates. Task latency spans the first recorded attempt through the last completion. Backend latency times the individual call. End-to-end tool latency is measured separately in the replay.

| Event | Ledger treatment |
| --- | --- |
| Direct provider call | Store provider-reported usage and its charge estimate at the recorded rates. Record missing usage as unknown. Reconcile totals against provider billing before calling them actual spend. |
| Subscription CLI | Record a backend call and elapsed time. Mark local counts estimated unless the CLI supplies usage. Cache eligibility alone gives no evidence of a provider cache hit. |
| Relay response-cache hit | Record one served request, zero backend calls and zero newly billed tokens. Save estimated avoided tokens in separate fields. |
| Failed or retried call | Link every attempt to the original task. Include observed tokens and elapsed time even if no valid verdict was produced. |

For metered calls, estimate dollars as `(uncached input × input rate + cache writes × write rate + cache reads × read rate + output × output rate) / 1,000,000`, using mutually exclusive token categories. When provider totals include cache reads, subtract that portion before applying the ordinary input rate. Store the provider’s raw counters for reconciliation. For example, reusing an identical validated review that originally used 8,000 input and 400 output tokens produces zero newly billed tokens on the second request. Those 8,400 tokens are an avoided-work estimate and must stay out of the provider prefix-hit numerator. [Anthropic cache usage accounting](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)

## Rollout and acceptance

| Milestone | Deliverable | Decision |
| --- | --- | --- |
| 1. Baseline (implemented) | Coordinator and connector instrumentation, per-review cost reporting, and a versioned cold/warm corpus. | Reconciled fixture usage, verified real subscription counters, and traced retries to the originating review. Direct provider invoice reconciliation remains open. |
| 2. Fewer tokens and calls (implemented) | Bounded optional review history, mandatory evidence manifest, output limits, versioned cache identity and coordinated read-only requests. | The paired measurements above distinguish sequential cold calls, concurrent duplicates and live subscription usage. Cache and store tests cover changes to effective inputs, competing owners and repeated worktree execution. |
| 3. Model selection | Score alternative routes in shadow mode, then enable a small canary for eligible low-risk reviews. Keep the old policy as a rollback option. | Proposed pilot targets are at least 20% lower metered cost per accepted review, no new false approvals on the labeled corpus, and p95 time to a valid verdict within 10% of baseline. Compare on paired tasks and report uncertainty. |

Report input and output tokens per accepted task, backend calls, retries, p50/p95 task latency, invalid verdicts, false approvals and human escalations alongside metered dollars. Report unverified savings as estimates until a positive metered-provider run and a billing comparison are available.
