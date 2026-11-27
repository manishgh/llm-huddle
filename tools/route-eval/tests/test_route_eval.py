"""Comprehensive offline unit tests for tools/route-eval/route_eval.py."""

from __future__ import annotations

import ast
import copy
import io
import json
from pathlib import Path
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout

import sys

TOOL_DIR = Path(__file__).resolve().parents[1]
if str(TOOL_DIR) not in sys.path:
    sys.path.insert(0, str(TOOL_DIR))

import route_eval  # noqa: E402


def _make_attempt(
    entry_id: str,
    profile_id: str,
    *,
    review_id: str | None = "rev-1",
    task_id: str = "rev-1",
    invocation_id: str = "inv-1",
    billing: str = "MeteredApi",
    family: str = "Gemini",
    model_id: str = "gemini-2.5-pro",
    outcome: str = "success",
    usage_source: str = "provider_reported",
    deduplicated_hit: bool = False,
    backend_calls: int = 1,
    uncached_in: int = 1000,
    cached_read: int = 500,
    cache_write: int = 0,
    out_tokens: int = 100,
    estimated_cost_usd: float | None | str = 0.005,
    omit_estimated_cost: bool = False,
    latency_ms: float = 500.0,
    started_utc: str | None = "2026-11-22T12:00:00.000Z",
    completed_utc: str | None = "2026-11-22T12:00:00.500Z",
) -> dict:
    record: dict = {
        "entryId": entry_id,
        "threadId": "thread-1",
        "agentOrProfileId": profile_id,
        "family": family,
        "modelId": model_id,
        "billing": billing,
        "uncachedInputTokens": uncached_in,
        "cachedReadTokens": cached_read,
        "cacheWriteTokens": cache_write,
        "outputTokens": out_tokens,
        "deduplicatedHit": deduplicated_hit,
        "actualMeteredCostUsd": 0.0 if omit_estimated_cost or estimated_cost_usd is None else estimated_cost_usd,
        "baselineCostWithoutOptimizationUsd": 0.01,
        "createdAtUtc": started_utc or "2026-11-22T12:00:00.000Z",
        "taskId": task_id,
        "invocationId": invocation_id,
        "operationKind": "code-review",
        "outcome": outcome,
        "usageSource": usage_source,
        "backendCalls": backend_calls,
        "backendLatencyMs": latency_ms,
    }
    if review_id is not None:
        record["reviewId"] = review_id
    if started_utc is not None:
        record["startedAtUtc"] = started_utc
    if completed_utc is not None:
        record["completedAtUtc"] = completed_utc
    if not omit_estimated_cost and estimated_cost_usd is not None:
        record["estimatedMeteredCostUsd"] = estimated_cost_usd
    return record


def _make_review(
    review_id: str,
    state: str,
    rounds: list[dict],
    *,
    diff_artifact_id: str = "diff-sha-1",
    thread_id: str = "thread-1",
    task_id: str | None = None,
) -> dict:
    return {
        "reviewId": review_id,
        "threadId": thread_id,
        "taskId": task_id or review_id,
        "authorAgentId": "claude-author",
        "authorFamily": "Claude",
        "assignedReviewerSelector": "@role:Reviewer&!Claude",
        "diffArtifactId": diff_artifact_id,
        "adrSummary": "ADR",
        "changedFiles": ["src/App.cs"],
        "currentRound": len(rounds),
        "maxRounds": 3,
        "enforceCrossFamily": True,
        "state": state,
        "rounds": rounds,
        "createdAtUtc": "2026-11-22T12:00:00.000Z",
        "updatedAtUtc": "2026-11-22T12:00:05.000Z",
    }


def _make_round(
    round_number: int,
    reviewer_agent_id: str,
    resulting_state: str,
    *,
    family: str = "Gemini",
    findings: list[dict] | None = None,
    created_utc: str = "2026-11-22T12:00:01.000Z",
) -> dict:
    return {
        "roundNumber": round_number,
        "reviewerAgentId": reviewer_agent_id,
        "reviewerFamily": family,
        "resultingState": resulting_state,
        "summary": f"Round {round_number} -> {resulting_state}",
        "findings": findings or [],
        "createdAtUtc": created_utc,
    }


class RouteEvaluatorTests(unittest.TestCase):
    def test_bundled_sample_exercises_fallback_subscription_mixed_and_paired_quality(self) -> None:
        report_path = TOOL_DIR / "samples" / "sample_cost_report.json"
        labels_path = TOOL_DIR / "samples" / "sample_expected_outcomes.json"

        report = json.loads(report_path.read_text(encoding="utf-8-sig"))
        labels = json.loads(labels_path.read_text(encoding="utf-8-sig"))
        res = route_eval.evaluate_routes([report], labels)

        # 1. Exact approval partition: 4 total approved = 2 codex + 1 gemini + 1 mixed (never double-credited)
        self.assertTrue(res["summary"]["approvalAttributionReconciled"])
        self.assertEqual(4, res["summary"]["totalApprovedReviews"])
        self.assertEqual(3, res["summary"]["singleProfileApprovedReviews"])
        self.assertEqual(1, res["summary"]["mixedProfileApprovedReviews"])
        self.assertEqual(1, res["summary"]["totalRetryAttempts"])

        codex = res["profiles"]["codex-cli"]
        gemini = res["profiles"]["gemini-api"]

        # 2. Subscription profile with $0 marginal API dollars & retry triggered
        self.assertTrue(codex["zeroMarginalApiSubscription"])
        self.assertEqual(4, codex["calls"]["observedAttempts"])
        self.assertEqual(3, codex["calls"]["backendCalls"])
        self.assertEqual(1, codex["calls"]["relayCacheHits"])
        self.assertEqual(0, codex["calls"]["retryAttempts"])
        self.assertEqual(1, codex["calls"]["retriesTriggered"])
        self.assertEqual(1, codex["calls"]["failedAttempts"])
        self.assertEqual(2, codex["singleProfileReviews"]["acceptedReviews"])
        self.assertEqual(0.0, codex["cost"]["totalEstimatedMeteredCostUsd"])
        self.assertEqual(0.0, codex["cost"]["costPerAcceptedReviewUsd"])
        self.assertEqual("supported", codex["cost"]["costPerAcceptedReviewStatus"])

        # 3. Metered API profile: fallback retry served, consultation missing cost stays unknown,
        #    while single-profile review cohort cost per accepted review is supported ($0.0042 + $0.0050 = $0.0092)
        self.assertFalse(gemini["zeroMarginalApiSubscription"])
        self.assertEqual(4, gemini["calls"]["observedAttempts"])
        self.assertEqual(4, gemini["calls"]["backendCalls"])
        self.assertEqual(1, gemini["calls"]["retryAttempts"])
        self.assertEqual(0, gemini["calls"]["retriesTriggered"])
        self.assertEqual(1, gemini["usageCoverage"]["unknownCostAttempts"])
        self.assertIsNone(gemini["cost"]["totalEstimatedMeteredCostUsd"])
        self.assertAlmostEqual(0.0092, gemini["cost"]["costPerAcceptedReviewUsd"], places=6)
        self.assertEqual("supported", gemini["cost"]["costPerAcceptedReviewStatus"])

        # 4. Mixed-profile review (codex-cli 429 -> gemini-api fallback) attributed separately
        mixed = res["mixedProfileReviews"]
        self.assertEqual(1, mixed["totalReviews"])
        self.assertEqual(1, mixed["acceptedReviews"])
        self.assertAlmostEqual(0.0033, mixed["estimatedMeteredCostUsd"], places=6)
        self.assertIn("codex-cli -> gemini-api", mixed["byRoute"])

        # 5. Paired quality compares ONLY the 2 labeled cases both profiles actually reviewed
        qual = res["qualityComparison"]
        self.assertTrue(qual["available"])
        pair = qual["pairwiseComparisons"][0]
        self.assertEqual(["codex-cli", "gemini-api"], pair["profiles"])
        self.assertEqual(2, pair["sharedLabeledCasesCount"])
        self.assertEqual(["case-auth-bypass", "case-clean-guard"], sorted(pair["sharedCaseIds"]))
        self.assertEqual(1.0, pair["byProfile"]["codex-cli"]["accuracyRatio"])
        self.assertEqual(1.0, pair["byProfile"]["gemini-api"]["accuracyRatio"])
        self.assertEqual(1, pair["byProfile"]["codex-cli"]["expectedFindingMatches"])
        self.assertEqual(1, pair["byProfile"]["gemini-api"]["expectedFindingMatches"])

        excluded_reasons = {
            ex.get("caseId") or ex.get("reviewId"): ex["reason"]
            for ex in qual["excludedCases"]
        }
        self.assertEqual("reviewed_by_single_profile_only", excluded_reasons["case-quota-fallback"])
        self.assertEqual("unlabeled", excluded_reasons["rev-codex-unlabeled"])

    def test_missing_and_partial_metered_costs_remain_unknown_never_zero(self) -> None:
        for bad_source, omit_cost in [
            ("unknown", False),
            ("provider_partial", False),
            ("local_estimate", False),
            ("legacy_estimate", False),
            ("provider_reported", True),
        ]:
            with self.subTest(usage_source=bad_source, omit_cost=omit_cost):
                report = {
                    "totalInvocations": 1,
                    "acceptedAutomatedReviews": 1,
                    "attempts": [
                        _make_attempt(
                            "e1",
                            "openai-api",
                            review_id="rev-1",
                            billing="MeteredApi",
                            usage_source=bad_source,
                            estimated_cost_usd=0.015,
                            omit_estimated_cost=omit_cost,
                        )
                    ],
                    "reviewOutcomes": [
                        _make_review("rev-1", "Approved", [_make_round(1, "auto:openai-api", "Approved")])
                    ],
                }
                res = route_eval.evaluate_routes([report])
                prof = res["profiles"]["openai-api"]
                self.assertIsNone(prof["cost"]["totalEstimatedMeteredCostUsd"])
                self.assertIsNone(prof["cost"]["costPerAcceptedReviewUsd"])
                self.assertEqual("unknown_missing_attempt_cost", prof["cost"]["costPerAcceptedReviewStatus"])

    def test_zero_accepted_reviews_keeps_unit_cost_unsupported(self) -> None:
        report = {
            "totalInvocations": 1,
            "acceptedAutomatedReviews": 0,
            "attempts": [_make_attempt("e1", "anthropic-api", review_id="rev-rej", estimated_cost_usd=0.02)],
            "reviewOutcomes": [
                _make_review("rev-rej", "ChangesRequested", [_make_round(1, "auto:anthropic-api", "ChangesRequested")])
            ],
        }
        res = route_eval.evaluate_routes([report])
        prof = res["profiles"]["anthropic-api"]
        self.assertAlmostEqual(0.02, prof["cost"]["totalEstimatedMeteredCostUsd"], places=6)
        self.assertIsNone(prof["cost"]["costPerAcceptedReviewUsd"])
        self.assertEqual("unsupported_zero_accepted_reviews", prof["cost"]["costPerAcceptedReviewStatus"])

    def test_multi_round_mixed_profile_review_never_credits_two_profiles(self) -> None:
        # Round 1 reviewed by codex-cli (ChangesRequested), Round 2 reviewed by gemini-api (Approved)
        report = {
            "totalInvocations": 2,
            "acceptedAutomatedReviews": 1,
            "attempts": [
                _make_attempt(
                    "e-r1",
                    "codex-cli",
                    review_id="rev-multi",
                    task_id="rev-multi",
                    invocation_id="inv-r1",
                    billing="SubscriptionCli",
                    family="CodexGpt",
                    estimated_cost_usd=0.0,
                    started_utc="2026-11-22T12:00:00Z",
                    completed_utc="2026-11-22T12:00:02Z",
                ),
                _make_attempt(
                    "e-r2",
                    "gemini-api",
                    review_id="rev-multi",
                    task_id="rev-multi",
                    invocation_id="inv-r2",
                    billing="MeteredApi",
                    family="Gemini",
                    estimated_cost_usd=0.008,
                    started_utc="2026-11-22T12:01:00Z",
                    completed_utc="2026-11-22T12:01:01Z",
                ),
            ],
            "reviewOutcomes": [
                _make_review(
                    "rev-multi",
                    "Approved",
                    [
                        _make_round(1, "auto:codex-cli", "ChangesRequested", family="CodexGpt", created_utc="2026-11-22T12:00:02Z"),
                        _make_round(2, "auto:gemini-api", "Approved", family="Gemini", created_utc="2026-11-22T12:01:01Z"),
                    ],
                )
            ],
        }
        res = route_eval.evaluate_routes([report])
        self.assertEqual(0, res["profiles"]["codex-cli"]["singleProfileReviews"]["acceptedReviews"])
        self.assertEqual(0, res["profiles"]["gemini-api"]["singleProfileReviews"]["acceptedReviews"])
        self.assertEqual(1, res["mixedProfileReviews"]["acceptedReviews"])
        self.assertTrue(res["summary"]["approvalAttributionReconciled"])

    def test_autonomous_worker_agent_id_resolves_to_single_profile(self) -> None:
        # RelayAutonomousWorker writes reviewerAgentId = worker agentId (not 'auto:<profile>')
        report = {
            "totalInvocations": 1,
            "acceptedAutomatedReviews": 1,
            "attempts": [
                _make_attempt("e-wrk", "gemini-cli", review_id="rev-wrk", billing="SubscriptionCli", estimated_cost_usd=0.0)
            ],
            "reviewOutcomes": [
                _make_review("rev-wrk", "Approved", [_make_round(1, "worker-gemini-1", "Approved")])
            ],
        }
        res = route_eval.evaluate_routes([report])
        self.assertEqual(1, res["profiles"]["gemini-cli"]["singleProfileReviews"]["acceptedReviews"])
        self.assertEqual(0, res["mixedProfileReviews"]["totalReviews"])

    def test_quality_comparison_detects_false_approvals_false_rejections_and_excludes_unshared(self) -> None:
        report = {
            "totalInvocations": 5,
            "acceptedAutomatedReviews": 3,
            "attempts": [
                # Case 1 (Seeded defect -> expected ChangesRequested): prof-a approves (false approval!), prof-b rejects
                _make_attempt("a1", "prof-a", review_id="rev-a-c1", invocation_id="i1"),
                _make_attempt("b1", "prof-b", review_id="rev-b-c1", invocation_id="i2"),
                # Case 2 (Clean -> expected Approved): prof-a rejects (false rejection!), prof-b approves
                _make_attempt("a2", "prof-a", review_id="rev-a-c2", invocation_id="i3"),
                _make_attempt("b2", "prof-b", review_id="rev-b-c2", invocation_id="i4"),
                # Case 3 (Labeled, but only prof-b reviewed it): must be excluded from pair comparison
                _make_attempt("b3", "prof-b", review_id="rev-b-c3", invocation_id="i5"),
            ],
            "reviewOutcomes": [
                _make_review("rev-a-c1", "Approved", [_make_round(1, "auto:prof-a", "Approved")], diff_artifact_id="diff-c1"),
                _make_review("rev-b-c1", "ChangesRequested", [_make_round(1, "auto:prof-b", "ChangesRequested")], diff_artifact_id="diff-c1"),
                _make_review("rev-a-c2", "ChangesRequested", [_make_round(1, "auto:prof-a", "ChangesRequested")], diff_artifact_id="diff-c2"),
                _make_review("rev-b-c2", "Approved", [_make_round(1, "auto:prof-b", "Approved")], diff_artifact_id="diff-c2"),
                _make_review("rev-b-c3", "Approved", [_make_round(1, "auto:prof-b", "Approved")], diff_artifact_id="diff-c3"),
            ],
        }
        labels = {
            "cases": [
                {"caseId": "c1-defect", "expectedState": "ChangesRequested", "diffArtifactId": "diff-c1"},
                {"caseId": "c2-clean", "expectedState": "Approved", "diffArtifactId": "diff-c2"},
                {"caseId": "c3-single", "expectedState": "Approved", "diffArtifactId": "diff-c3"},
            ]
        }

        res = route_eval.evaluate_routes([report], labels)
        pair = res["qualityComparison"]["pairwiseComparisons"][0]
        self.assertEqual(2, pair["sharedLabeledCasesCount"])
        self.assertEqual(["c1-defect", "c2-clean"], pair["sharedCaseIds"])
        self.assertEqual(0.0, pair["interProfileStateAgreementRatio"])

        qa = pair["byProfile"]["prof-a"]
        qb = pair["byProfile"]["prof-b"]
        self.assertEqual(0.0, qa["accuracyRatio"])
        self.assertEqual(1, qa["falseApprovals"])
        self.assertEqual(1, qa["falseRejections"])
        self.assertEqual(1.0, qb["accuracyRatio"])
        self.assertEqual(0, qb["falseApprovals"])
        self.assertEqual(0, qb["falseRejections"])

    def test_rejects_summary_only_report_exported_without_include_trace(self) -> None:
        summary_only = {
            "totalInvocations": 4,
            "acceptedAutomatedReviews": 2,
            "attempts": [],
            "reviewOutcomes": [],
        }
        with self.assertRaisesRegex(ValueError, "includeTrace: true"):
            route_eval.evaluate_routes([summary_only])

    def test_cli_protects_input_files_and_supports_json_and_text_modes(self) -> None:
        sample_report = TOOL_DIR / "samples" / "sample_cost_report.json"
        sample_labels = TOOL_DIR / "samples" / "sample_expected_outcomes.json"
        before_report_bytes = sample_report.read_bytes()
        before_labels_bytes = sample_labels.read_bytes()

        # Refuses to overwrite input report
        stderr_buf = io.StringIO()
        with self.assertRaises(SystemExit) as ctx:
            with redirect_stderr(stderr_buf):
                route_eval.main(["--report", str(sample_report), "--output", str(sample_report)])
        self.assertNotEqual(0, ctx.exception.code)

        # Writes JSON output cleanly to a separate temp file
        with tempfile.TemporaryDirectory() as tmp:
            out_path = Path(tmp) / "eval_out.json"
            rc = route_eval.main(
                [
                    "--report",
                    str(sample_report),
                    "--labels",
                    str(sample_labels),
                    "--format",
                    "json",
                    "--output",
                    str(out_path),
                ]
            )
            self.assertEqual(0, rc)
            parsed = json.loads(out_path.read_text(encoding="utf-8"))
            self.assertEqual(route_eval.EVALUATOR_VERSION, parsed["evaluatorVersion"])

        stdout_buf = io.StringIO()
        with redirect_stdout(stdout_buf):
            rc_text = route_eval.main(
                ["--report", str(sample_report), "--labels", str(sample_labels), "--format", "text"]
            )
        self.assertEqual(0, rc_text)
        self.assertIn("llm-huddle Offline Route Evaluation", stdout_buf.getvalue())

        # Input files remain byte-for-byte untouched
        self.assertEqual(before_report_bytes, sample_report.read_bytes())
        self.assertEqual(before_labels_bytes, sample_labels.read_bytes())

    def test_historical_legacy_cache_hit_has_zero_backend_calls_and_unknown_cost(self) -> None:
        legacy_attempt = {
            "entryId": "old",
            "threadId": "t",
            "agentOrProfileId": "legacy-prof",
            "family": "Gemini",
            "modelId": "m",
            "billing": "MeteredApi",
            "uncachedInputTokens": 0,
            "cachedReadTokens": 8000,
            "cacheWriteTokens": 0,
            "outputTokens": 400,
            "deduplicatedHit": True,
            "actualMeteredCostUsd": 0,
            "baselineCostWithoutOptimizationUsd": 1,
            "createdAtUtc": "2026-01-01T00:00:00Z",
        }
        res = route_eval.evaluate_routes([{"totalInvocations": 1, "attempts": [legacy_attempt], "reviewOutcomes": []}])
        prof = res["profiles"]["legacy-prof"]
        self.assertEqual(0, prof["calls"]["backendCalls"])
        self.assertEqual(1, prof["calls"]["relayCacheHits"])
        self.assertEqual(0, prof["usageCoverage"]["providerReportedTokens"]["totalInput"])
        self.assertIsNone(prof["usageCoverage"]["providerPrefixCacheHitRatio"])
        self.assertIsNone(prof["cost"]["totalEstimatedMeteredCostUsd"])

    def test_mcp_tool_envelope_and_multi_report_colliding_ids_evaluate_cleanly(self) -> None:
        arm_a = {
            "content": [
                {
                    "type": "text",
                    "text": json.dumps(
                        {
                            "totalInvocations": 1,
                            "acceptedAutomatedReviews": 1,
                            "attempts": [
                                _make_attempt(
                                    "e1",
                                    "codex-cli",
                                    review_id="rev-local-1",
                                    billing="SubscriptionCli",
                                    family="CodexGpt",
                                    estimated_cost_usd=0.0,
                                )
                            ],
                            "reviewOutcomes": [
                                _make_review(
                                    "rev-local-1",
                                    "Approved",
                                    [_make_round(1, "auto:codex-cli", "Approved", family="CodexGpt")],
                                    diff_artifact_id="shared-diff-sha",
                                )
                            ],
                        }
                    ),
                }
            ]
        }
        arm_b = {
            "costReport": {
                "totalInvocations": 1,
                "acceptedAutomatedReviews": 1,
                "attempts": [
                    _make_attempt(
                        "e1",
                        "gemini-api",
                        review_id="rev-local-1",
                        billing="MeteredApi",
                        family="Gemini",
                        estimated_cost_usd=0.004,
                    )
                ],
                "reviewOutcomes": [
                    _make_review(
                        "rev-local-1",
                        "Approved",
                        [_make_round(1, "auto:gemini-api", "Approved", family="Gemini")],
                        diff_artifact_id="shared-diff-sha",
                    )
                ],
            }
        }
        labels = {"cases": [{"caseId": "paired-patch", "expectedState": "Approved", "diffArtifactId": "shared-diff-sha"}]}
        res = route_eval.evaluate_routes([arm_a, arm_b], labels)

        self.assertEqual(1, res["profiles"]["codex-cli"]["singleProfileReviews"]["acceptedReviews"])
        self.assertEqual(1, res["profiles"]["gemini-api"]["singleProfileReviews"]["acceptedReviews"])
        self.assertEqual(0, res["mixedProfileReviews"]["totalReviews"])
        pair = res["qualityComparison"]["pairwiseComparisons"][0]
        self.assertEqual(["paired-patch"], pair["sharedCaseIds"])
        self.assertEqual(1.0, pair["interProfileStateAgreementRatio"])

    def test_multi_round_labeled_comparison_matches_exact_round_numbers(self) -> None:
        report = {
            "totalInvocations": 4,
            "acceptedAutomatedReviews": 2,
            "attempts": [
                _make_attempt("c1", "codex-cli", review_id="rev-c", invocation_id="ic1", billing="SubscriptionCli", estimated_cost_usd=0.0),
                _make_attempt("c2", "codex-cli", review_id="rev-c", invocation_id="ic2", billing="SubscriptionCli", estimated_cost_usd=0.0),
                _make_attempt("g1", "gemini-api", review_id="rev-g", invocation_id="ig1", estimated_cost_usd=0.003),
                _make_attempt("g2", "gemini-api", review_id="rev-g", invocation_id="ig2", estimated_cost_usd=0.003),
            ],
            "reviewOutcomes": [
                _make_review(
                    "rev-c",
                    "Approved",
                    [
                        _make_round(1, "auto:codex-cli", "ChangesRequested"),
                        _make_round(2, "auto:codex-cli", "Approved"),
                    ],
                    thread_id="codex:fix-case",
                ),
                _make_review(
                    "rev-g",
                    "Approved",
                    [
                        _make_round(1, "auto:gemini-api", "ChangesRequested"),
                        _make_round(2, "auto:gemini-api", "Approved"),
                    ],
                    thread_id="gemini:fix-case",
                ),
            ],
        }
        labels = {
            "cases": [
                {"caseId": "fix-case", "roundNumber": 1, "expectedState": "ChangesRequested", "threadIds": ["fix-case"]},
                {"caseId": "fix-case", "roundNumber": 2, "expectedState": "Approved", "threadIds": ["fix-case"]},
            ]
        }
        res = route_eval.evaluate_routes([report], labels)
        pair = res["qualityComparison"]["pairwiseComparisons"][0]
        self.assertEqual(["fix-case#r1", "fix-case#r2"], pair["sharedCaseIds"])
        self.assertEqual(1.0, pair["byProfile"]["codex-cli"]["accuracyRatio"])
        self.assertEqual(1.0, pair["byProfile"]["gemini-api"]["accuracyRatio"])

    def test_evaluator_has_zero_network_or_subprocess_imports(self) -> None:
        source = (TOOL_DIR / "route_eval.py").read_text(encoding="utf-8")
        tree = ast.parse(source)
        forbidden = {"socket", "urllib", "http", "subprocess", "ftplib", "xmlrpc", "asyncio"}
        imported: set[str] = set()
        for node in ast.walk(tree):
            if isinstance(node, ast.Import):
                for alias in node.names:
                    imported.add(alias.name.split(".")[0])
            elif isinstance(node, ast.ImportFrom) and node.module:
                imported.add(node.module.split(".")[0])
        self.assertTrue(imported.isdisjoint(forbidden), f"Forbidden imports detected: {imported & forbidden}")


if __name__ == "__main__":
    unittest.main()
