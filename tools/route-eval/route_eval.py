#!/usr/bin/env python3
"""Offline, read-only route evaluator for llm-huddle exported cost/trace reports.

Reads one or more exported `huddle_cost_report` JSON files (`includeTrace: true`)
and optional human-labeled expected outcomes, then computes per-profile call,
retry, usage-coverage, latency, and cost-per-accepted-review metrics alongside
separate mixed-profile review attribution and paired quality comparisons.

Uses only the Python 3 standard library and performs no network or subprocess calls.
"""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from dataclasses import dataclass
from datetime import datetime
from decimal import Decimal, InvalidOperation, ROUND_HALF_UP
import json
import math
from pathlib import Path
import sys
from typing import Any, Iterable
import unittest

EVALUATOR_VERSION = "llm-huddle-route-eval-v1"

SEVERITY_RANK: dict[str, int] = {
    "nit": 0,
    "minor": 1,
    "major": 2,
    "blocking": 3,
}

NON_SUCCESS_OUTCOMES: frozenset[str] = frozenset(
    {"rate_limited", "failed", "exception", "cancelled", "invalid_verdict"}
)

VERDICT_PRODUCING_OUTCOMES: frozenset[str] = frozenset(
    {"success", "cache_hit", "invalid_verdict"}
)

NON_METERED_BILLING_MODES: frozenset[str] = frozenset(
    {"SubscriptionCli", "SubscriptionInteractive", "LocalFree"}
)

SUBSCRIPTION_BILLING_MODES: frozenset[str] = frozenset(
    {"SubscriptionCli", "SubscriptionInteractive"}
)


def _ci_get(mapping: dict[str, Any], *names: str, default: Any = None) -> Any:
    """Case-insensitive dictionary lookup supporting camelCase and PascalCase."""
    for name in names:
        if name in mapping:
            return mapping[name]
    lowered = {k.lower(): v for k, v in mapping.items()}
    for name in names:
        key = name.lower()
        if key in lowered:
            return lowered[key]
    return default


def _has_non_null_key(mapping: dict[str, Any], *names: str) -> tuple[bool, Any]:
    for name in names:
        if name in mapping and mapping[name] is not None:
            return True, mapping[name]
    lowered = {k.lower(): v for k, v in mapping.items()}
    for name in names:
        key = name.lower()
        if key in lowered and lowered[key] is not None:
            return True, lowered[key]
    return False, None


def _parse_decimal(value: Any) -> Decimal | None:
    if value is None or isinstance(value, bool):
        return None
    try:
        return Decimal(str(value))
    except (InvalidOperation, ValueError):
        return None


def _format_usd(value: Decimal | None) -> str | None:
    if value is None:
        return None
    quantized = value.quantize(Decimal("0.000001"), rounding=ROUND_HALF_UP)
    return f"{quantized:.6f}"


def _usd_to_float(value: Decimal | None) -> float | None:
    if value is None:
        return None
    return float(value.quantize(Decimal("0.000001"), rounding=ROUND_HALF_UP))


def _parse_iso_utc(raw: Any) -> datetime | None:
    if not raw or not isinstance(raw, str):
        return None
    text = raw.strip()
    if not text:
        return None
    if text.endswith("Z") or text.endswith("z"):
        text = text[:-1] + "+00:00"
    # Python's fromisoformat handles variable fractional seconds in 3.11+,
    # but normalize >6 fractional digits from .NET's 7-digit "O" format safely for 3.9/3.10 too.
    dot_idx = text.find(".")
    if dot_idx != -1:
        tz_pos = -1
        for sep in ("+", "-"):
            idx = text.find(sep, dot_idx + 1)
            if idx != -1:
                tz_pos = idx
                break
        frac_end = tz_pos if tz_pos != -1 else len(text)
        frac = text[dot_idx + 1 : frac_end]
        if len(frac) > 6 and frac.isdigit():
            text = text[: dot_idx + 1] + frac[:6] + text[frac_end:]
    try:
        return datetime.fromisoformat(text)
    except ValueError:
        return None


def nearest_rank_percentile(values: list[float], p: float) -> float | None:
    """Matches llm-huddle's nearest-rank percentile: sorted[max(0, ceil(p * n) - 1)]."""
    if not values:
        return None
    ordered = sorted(values)
    index = max(0, math.ceil(p * len(ordered)) - 1)
    return round(ordered[index], 3)


def _normalize_billing(raw: Any) -> str:
    if not raw or not isinstance(raw, str):
        return "Unknown"
    mapping = {
        "meteredapi": "MeteredApi",
        "subscriptioncli": "SubscriptionCli",
        "subscriptioninteractive": "SubscriptionInteractive",
        "localfree": "LocalFree",
    }
    return mapping.get(raw.strip().lower(), raw.strip())


def _normalize_state(raw: Any) -> str:
    if not raw or not isinstance(raw, str):
        return "Unknown"
    mapping = {
        "draft": "Draft",
        "preflightfailed": "PreflightFailed",
        "awaitingreview": "AwaitingReview",
        "changesrequested": "ChangesRequested",
        "approved": "Approved",
        "escalatedtohuman": "EscalatedToHuman",
    }
    return mapping.get(raw.strip().lower(), raw.strip())


@dataclass(frozen=True)
class AttemptRecord:
    order_index: int
    entry_id: str
    thread_id: str | None
    task_id: str
    invocation_id: str
    review_id: str | None
    profile_id: str
    family: str
    model_id: str
    billing: str
    operation_kind: str
    outcome: str
    usage_source: str
    deduplicated_hit: bool
    backend_calls: int
    uncached_input_tokens: int
    cached_read_tokens: int
    cache_write_tokens: int
    output_tokens: int
    avoided_input_tokens: int
    avoided_output_tokens: int
    call_latency_ms: float | None
    started_at: datetime | None
    completed_at: datetime | None
    created_at: datetime | None
    known_metered_cost_usd: Decimal | None
    evidence_hash: str | None


@dataclass(frozen=True)
class FindingRecord:
    severity: str
    category: str
    file_path: str | None
    start_line: int | None
    end_line: int | None
    description: str


@dataclass(frozen=True)
class RoundRecord:
    round_number: int
    reviewer_agent_id: str
    reviewer_family: str
    resulting_state: str
    summary: str
    findings: tuple[FindingRecord, ...]
    created_at: datetime | None


@dataclass(frozen=True)
class ReviewRecord:
    review_id: str
    raw_review_id: str
    thread_id: str
    raw_thread_id: str
    task_id: str | None
    raw_task_id: str | None
    diff_artifact_id: str
    evidence_base_revision: str | None
    evidence_head_revision: str | None
    state: str
    current_round: int
    max_rounds: int
    updated_at: datetime | None
    rounds: tuple[RoundRecord, ...]


@dataclass(frozen=True)
class ExpectedFindingRule:
    min_severity: str | None
    file_path: str | None
    category: str | None
    line: int | None


@dataclass(frozen=True)
class LabeledCase:
    case_id: str
    round_number: int | None
    expected_state: str
    description: str | None
    review_ids: frozenset[str]
    reviews_by_profile: dict[str, str]
    diff_artifact_id: str | None
    evidence_hash: str | None
    evidence_head_revision: str | None
    task_ids: frozenset[str]
    thread_ids: frozenset[str]
    expected_finding: ExpectedFindingRule | None

    @property
    def label_key(self) -> str:
        if self.round_number is not None:
            return f"{self.case_id}#r{self.round_number}"
        return self.case_id


def unwrap_cost_report_payload(payload: Any) -> dict[str, Any]:
    """Unwraps direct CostTelemetryReport JSON, MCP tool envelopes, or replay wrappers."""
    if not isinstance(payload, dict):
        raise ValueError("Cost report JSON root must be an object.")

    # MCP CallToolResult wrapper: {"content": [{"type": "text", "text": "..."}]}
    content = _ci_get(payload, "content")
    if isinstance(content, list) and content and "attempts" not in payload:
        text_chunks = [
            block.get("text", "")
            for block in content
            if isinstance(block, dict) and block.get("type") == "text"
        ]
        if text_chunks:
            inner = json.loads("".join(text_chunks))
            return unwrap_cost_report_payload(inner)

    # Live replay wrapper: {"costReport": {...}}
    nested = _ci_get(payload, "costReport")
    if isinstance(nested, dict):
        return nested

    return payload


def classify_attempt_metered_cost(
    raw_attempt: dict[str, Any],
    billing: str,
    usage_source: str,
    deduplicated_hit: bool,
) -> Decimal | None:
    """Determines known marginal metered API cost in USD, keeping missing/unverified costs None.

    Mirrors llm-huddle's ledger provenance rules:
    - MeteredApi non-cache calls require usageSource == 'provider_reported' AND an explicit
      non-null estimatedMeteredCostUsd. Partial, estimated, legacy, or missing usage stays None.
    - Relay cache hits require usageSource == 'relay_cache' and an explicit estimatedMeteredCostUsd (0).
    - SubscriptionCli / SubscriptionInteractive / LocalFree require an explicit non-null
      estimatedMeteredCostUsd (0 marginal API dollars); legacy rows missing that field stay None.
    """
    has_est, raw_est_val = _has_non_null_key(raw_attempt, "estimatedMeteredCostUsd")
    est_usd = _parse_decimal(raw_est_val) if has_est else None

    if est_usd is None or est_usd < Decimal("0"):
        return None

    if deduplicated_hit:
        if usage_source == "relay_cache":
            return est_usd
        return None

    if billing == "MeteredApi":
        if usage_source == "provider_reported":
            return est_usd
        return None

    if billing in NON_METERED_BILLING_MODES:
        return est_usd

    return None


def _extract_call_latency_ms(
    raw_attempt: dict[str, Any],
    deduplicated_hit: bool,
    started_at: datetime | None,
    completed_at: datetime | None,
) -> float | None:
    if deduplicated_hit:
        return None

    has_lat, raw_lat = _has_non_null_key(raw_attempt, "backendLatencyMs")
    lat_val: float | None = None
    if has_lat and not isinstance(raw_lat, bool):
        try:
            lat_val = float(raw_lat)
        except (TypeError, ValueError):
            lat_val = None

    if lat_val is not None and lat_val > 0.0:
        return lat_val

    if started_at is not None and completed_at is not None:
        span_ms = max(0.0, (completed_at - started_at).total_seconds() * 1000.0)
        return span_ms

    return None


def parse_cost_reports(
    report_payloads: list[dict[str, Any]],
) -> tuple[list[AttemptRecord], list[ReviewRecord]]:
    """Parses one or more exported huddle_cost_report (includeTrace: true) payloads."""
    if not report_payloads:
        raise ValueError("At least one cost report payload is required.")

    multi_report = len(report_payloads) > 1
    all_attempts: list[AttemptRecord] = []
    reviews_by_id: dict[str, ReviewRecord] = {}
    order_counter = 0

    for report_idx, raw_payload in enumerate(report_payloads):
        report = unwrap_cost_report_payload(raw_payload)
        ns_prefix = f"r{report_idx + 1}:" if multi_report else ""

        raw_attempts = _ci_get(report, "attempts")
        raw_reviews = _ci_get(report, "reviewOutcomes")
        total_invocations = int(_ci_get(report, "totalInvocations", default=0) or 0)
        accepted_count = int(_ci_get(report, "acceptedAutomatedReviews", default=0) or 0)

        if raw_attempts is None:
            raise ValueError(
                "Cost report is missing 'attempts'. Export huddle_cost_report with includeTrace: true."
            )
        if not isinstance(raw_attempts, list):
            raise ValueError("'attempts' in cost report must be a JSON array.")
        if total_invocations > 0 and len(raw_attempts) == 0:
            raise ValueError(
                f"Report declares totalInvocations={total_invocations} but attempts=[]. "
                "Re-export huddle_cost_report with includeTrace: true."
            )
        if raw_reviews is not None and not isinstance(raw_reviews, list):
            raise ValueError("'reviewOutcomes' in cost report must be a JSON array.")
        if accepted_count > 0 and not raw_reviews:
            raise ValueError(
                f"Report declares acceptedAutomatedReviews={accepted_count} but reviewOutcomes=[]. "
                "Re-export huddle_cost_report with includeTrace: true."
            )

        for item in raw_attempts:
            if not isinstance(item, dict):
                raise ValueError("Each entry in 'attempts' must be a JSON object.")
            order_counter += 1
            profile_id = str(_ci_get(item, "agentOrProfileId", default="") or "").strip()
            if not profile_id:
                profile_id = "unknown-profile"

            billing = _normalize_billing(_ci_get(item, "billing", default="Unknown"))
            usage_source = (
                str(_ci_get(item, "usageSource", default="legacy_estimate") or "legacy_estimate")
                .strip()
                .lower()
            )
            dedup_hit = bool(_ci_get(item, "deduplicatedHit", default=False))

            # Historical cache hits before BackendCalls tracking had deduplicatedHit=true and default BackendCalls=1;
            # llm-huddle treats all deduplicatedHit rows as 0 backend calls.
            raw_backend_calls = _ci_get(item, "backendCalls")
            if dedup_hit:
                backend_calls = 0
            elif raw_backend_calls is None:
                backend_calls = 1
            else:
                backend_calls = max(0, int(raw_backend_calls))

            started_at = _parse_iso_utc(_ci_get(item, "startedAtUtc"))
            completed_at = _parse_iso_utc(_ci_get(item, "completedAtUtc"))
            created_at = _parse_iso_utc(_ci_get(item, "createdAtUtc"))

            known_cost = classify_attempt_metered_cost(item, billing, usage_source, dedup_hit)
            call_latency = _extract_call_latency_ms(item, dedup_hit, started_at, completed_at)

            raw_task_id = str(_ci_get(item, "taskId", default="") or "").strip()
            raw_inv_id = str(_ci_get(item, "invocationId", default="") or "").strip()
            raw_rev_id = _ci_get(item, "reviewId")
            rev_id_str = str(raw_rev_id).strip() if raw_rev_id is not None and str(raw_rev_id).strip() else None

            all_attempts.append(
                AttemptRecord(
                    order_index=order_counter,
                    entry_id=ns_prefix + str(_ci_get(item, "entryId", default=f"entry-{order_counter}")),
                    thread_id=(ns_prefix + str(_ci_get(item, "threadId"))) if _ci_get(item, "threadId") else None,
                    task_id=(ns_prefix + raw_task_id) if raw_task_id else "",
                    invocation_id=(ns_prefix + raw_inv_id) if raw_inv_id else "",
                    review_id=(ns_prefix + rev_id_str) if rev_id_str else None,
                    profile_id=profile_id,
                    family=str(_ci_get(item, "family", default="Unknown") or "Unknown").strip(),
                    model_id=str(_ci_get(item, "modelId", default="unknown") or "unknown").strip(),
                    billing=billing,
                    operation_kind=str(_ci_get(item, "operationKind", default="unknown") or "unknown").strip(),
                    outcome=str(_ci_get(item, "outcome", default="unknown") or "unknown").strip().lower(),
                    usage_source=usage_source,
                    deduplicated_hit=dedup_hit,
                    backend_calls=backend_calls,
                    uncached_input_tokens=int(_ci_get(item, "uncachedInputTokens", default=0) or 0),
                    cached_read_tokens=int(_ci_get(item, "cachedReadTokens", default=0) or 0),
                    cache_write_tokens=int(_ci_get(item, "cacheWriteTokens", default=0) or 0),
                    output_tokens=int(_ci_get(item, "outputTokens", default=0) or 0),
                    avoided_input_tokens=int(_ci_get(item, "avoidedInputTokens", default=0) or 0),
                    avoided_output_tokens=int(_ci_get(item, "avoidedOutputTokens", default=0) or 0),
                    call_latency_ms=call_latency,
                    started_at=started_at,
                    completed_at=completed_at,
                    created_at=created_at,
                    known_metered_cost_usd=known_cost,
                    evidence_hash=(
                        str(_ci_get(item, "evidenceHash")).strip().lower()
                        if _ci_get(item, "evidenceHash")
                        else None
                    ),
                )
            )

        for rev_item in raw_reviews or []:
            if not isinstance(rev_item, dict):
                raise ValueError("Each entry in 'reviewOutcomes' must be a JSON object.")
            raw_rev_id = str(_ci_get(rev_item, "reviewId", default="") or "").strip()
            if not raw_rev_id:
                continue
            scoped_rev_id = ns_prefix + raw_rev_id

            raw_rounds = _ci_get(rev_item, "rounds", default=[]) or []
            parsed_rounds: list[RoundRecord] = []
            for rnd in raw_rounds:
                if not isinstance(rnd, dict):
                    continue
                raw_findings = _ci_get(rnd, "findings", default=[]) or []
                findings: list[FindingRecord] = []
                for fnd in raw_findings:
                    if not isinstance(fnd, dict):
                        continue
                    findings.append(
                        FindingRecord(
                            severity=str(_ci_get(fnd, "severity", default="Minor") or "Minor").strip(),
                            category=str(_ci_get(fnd, "category", default="general") or "general").strip(),
                            file_path=(
                                str(_ci_get(fnd, "filePath")).replace("\\", "/").strip()
                                if _ci_get(fnd, "filePath")
                                else None
                            ),
                            start_line=(
                                int(_ci_get(fnd, "startLine"))
                                if _ci_get(fnd, "startLine") is not None
                                else None
                            ),
                            end_line=(
                                int(_ci_get(fnd, "endLine"))
                                if _ci_get(fnd, "endLine") is not None
                                else None
                            ),
                            description=str(_ci_get(fnd, "description", default="") or ""),
                        )
                    )
                parsed_rounds.append(
                    RoundRecord(
                        round_number=int(_ci_get(rnd, "roundNumber", default=len(parsed_rounds) + 1) or (len(parsed_rounds) + 1)),
                        reviewer_agent_id=str(_ci_get(rnd, "reviewerAgentId", default="") or "").strip(),
                        reviewer_family=str(_ci_get(rnd, "reviewerFamily", default="Unknown") or "Unknown").strip(),
                        resulting_state=_normalize_state(_ci_get(rnd, "resultingState", default="Unknown")),
                        summary=str(_ci_get(rnd, "summary", default="") or ""),
                        findings=tuple(findings),
                        created_at=_parse_iso_utc(_ci_get(rnd, "createdAtUtc")),
                    )
                )

            parsed_rounds.sort(key=lambda r: r.round_number)
            updated_at = _parse_iso_utc(_ci_get(rev_item, "updatedAtUtc"))
            raw_thread = str(_ci_get(rev_item, "threadId", default="") or "").strip()
            raw_task_val = _ci_get(rev_item, "taskId")
            raw_task_str = str(raw_task_val).strip() if raw_task_val else None
            record = ReviewRecord(
                review_id=scoped_rev_id,
                raw_review_id=raw_rev_id,
                thread_id=ns_prefix + raw_thread,
                raw_thread_id=raw_thread,
                task_id=(ns_prefix + raw_task_str) if raw_task_str else None,
                raw_task_id=raw_task_str,
                diff_artifact_id=str(_ci_get(rev_item, "diffArtifactId", default="") or "").strip().lower(),
                evidence_base_revision=(
                    str(_ci_get(rev_item, "evidenceBaseRevision")).strip()
                    if _ci_get(rev_item, "evidenceBaseRevision")
                    else None
                ),
                evidence_head_revision=(
                    str(_ci_get(rev_item, "evidenceHeadRevision")).strip()
                    if _ci_get(rev_item, "evidenceHeadRevision")
                    else None
                ),
                state=_normalize_state(_ci_get(rev_item, "state", default="Unknown")),
                current_round=int(_ci_get(rev_item, "currentRound", default=len(parsed_rounds)) or 0),
                max_rounds=int(_ci_get(rev_item, "maxRounds", default=3) or 3),
                updated_at=updated_at,
                rounds=tuple(parsed_rounds),
            )

            prior = reviews_by_id.get(scoped_rev_id.lower())
            if prior is None or (
                record.updated_at is not None
                and (prior.updated_at is None or record.updated_at >= prior.updated_at)
            ):
                reviews_by_id[scoped_rev_id.lower()] = record

    return all_attempts, list(reviews_by_id.values())


def parse_expected_outcomes(payload: Any) -> list[LabeledCase]:
    """Parses optional human-labeled expected outcomes JSON."""
    if isinstance(payload, list):
        raw_cases = payload
    elif isinstance(payload, dict):
        raw_cases = _ci_get(payload, "cases", "labels", "expectedOutcomes")
        if not isinstance(raw_cases, list):
            raise ValueError("Labels JSON object must contain a 'cases' array.")
    else:
        raise ValueError("Labels JSON root must be an object or array.")

    cases: list[LabeledCase] = []
    seen_keys: set[str] = set()

    for idx, item in enumerate(raw_cases):
        if not isinstance(item, dict):
            raise ValueError(f"Label entry #{idx + 1} must be a JSON object.")

        case_id = str(_ci_get(item, "caseId", "id", default="") or "").strip()
        if not case_id:
            raise ValueError(f"Label entry #{idx + 1} is missing 'caseId'.")

        expected_state = _normalize_state(_ci_get(item, "expectedState", "expectedOutcome", "expected"))
        if expected_state not in {"Approved", "ChangesRequested", "EscalatedToHuman"}:
            raise ValueError(
                f"Label '{case_id}' has unsupported expectedState '{expected_state}'. "
                "Expected Approved, ChangesRequested, or EscalatedToHuman."
            )

        raw_round = _ci_get(item, "roundNumber", "round")
        round_number = int(raw_round) if raw_round is not None else None

        match_block = _ci_get(item, "match")
        match_dict = match_block if isinstance(match_block, dict) else {}

        def collect_strings(*field_names: str) -> frozenset[str]:
            vals: set[str] = set()
            for source in (item, match_dict):
                val = _ci_get(source, *field_names)
                if isinstance(val, str) and val.strip():
                    vals.add(val.strip().lower())
                elif isinstance(val, list):
                    for entry in val:
                        if isinstance(entry, str) and entry.strip():
                            vals.add(entry.strip().lower())
            return frozenset(vals)

        review_ids = set(collect_strings("reviewIds", "reviewId"))
        raw_by_profile = _ci_get(item, "reviewsByProfile") or _ci_get(match_dict, "reviewsByProfile")
        reviews_by_profile: dict[str, str] = {}
        if isinstance(raw_by_profile, dict):
            for prof, r_id in raw_by_profile.items():
                if isinstance(prof, str) and isinstance(r_id, str) and r_id.strip():
                    reviews_by_profile[prof.strip().lower()] = r_id.strip().lower()
                    review_ids.add(r_id.strip().lower())

        diff_art = _ci_get(item, "diffArtifactId") or _ci_get(match_dict, "diffArtifactId")
        ev_hash = _ci_get(item, "evidenceHash", "evidenceSha256") or _ci_get(
            match_dict, "evidenceHash", "evidenceSha256"
        )
        ev_head = _ci_get(item, "evidenceHeadRevision") or _ci_get(match_dict, "evidenceHeadRevision")

        raw_ef = _ci_get(item, "expectedFinding")
        expected_finding: ExpectedFindingRule | None = None
        if isinstance(raw_ef, dict):
            expected_finding = ExpectedFindingRule(
                min_severity=(
                    str(_ci_get(raw_ef, "minSeverity", "severity")).strip()
                    if _ci_get(raw_ef, "minSeverity", "severity")
                    else None
                ),
                file_path=(
                    str(_ci_get(raw_ef, "filePath")).replace("\\", "/").strip()
                    if _ci_get(raw_ef, "filePath")
                    else None
                ),
                category=(
                    str(_ci_get(raw_ef, "category")).strip().lower()
                    if _ci_get(raw_ef, "category")
                    else None
                ),
                line=(
                    int(_ci_get(raw_ef, "line", "startLine"))
                    if _ci_get(raw_ef, "line", "startLine") is not None
                    else None
                ),
            )

        parsed = LabeledCase(
            case_id=case_id,
            round_number=round_number,
            expected_state=expected_state,
            description=str(_ci_get(item, "description")) if _ci_get(item, "description") else None,
            review_ids=frozenset(review_ids),
            reviews_by_profile=reviews_by_profile,
            diff_artifact_id=str(diff_art).strip().lower() if diff_art else None,
            evidence_hash=str(ev_hash).strip().lower() if ev_hash else None,
            evidence_head_revision=str(ev_head).strip() if ev_head else None,
            task_ids=collect_strings("taskIds", "taskId"),
            thread_ids=collect_strings("threadIds", "threadId"),
            expected_finding=expected_finding,
        )
        if parsed.label_key.lower() in seen_keys:
            raise ValueError(f"Duplicate label key '{parsed.label_key}'.")
        seen_keys.add(parsed.label_key.lower())
        cases.append(parsed)

    return cases


def _attempt_sort_key(attempt: AttemptRecord) -> tuple[float, int]:
    ts = attempt.started_at or attempt.created_at or attempt.completed_at
    epoch = ts.timestamp() if ts is not None else float("inf")
    return (epoch, attempt.order_index)


@dataclass(frozen=True)
class ResolvedRoundAttribution:
    round_record: RoundRecord
    profile_or_actor: str | None
    is_backend_profile: bool
    matched_attempt: AttemptRecord | None


@dataclass(frozen=True)
class ReviewAttribution:
    review_id: str
    review: ReviewRecord | None
    attempts: tuple[AttemptRecord, ...]
    resolved_rounds: tuple[ResolvedRoundAttribution, ...]
    participants_ordered: tuple[str, ...]
    verdict_profiles_ordered: tuple[str, ...]
    failed_only_profiles: tuple[str, ...]
    category: str  # "single_profile" | "mixed_profile" | "unattributed"
    owner_profile: str | None


def resolve_review_attributions(
    attempts: list[AttemptRecord],
    reviews: list[ReviewRecord],
    known_profile_ids_ci: dict[str, str],
) -> list[ReviewAttribution]:
    """Resolves every review session and review-linked attempt into single-profile, mixed-profile, or unattributed."""
    attempts_by_rev: dict[str, list[AttemptRecord]] = defaultdict(list)
    for att in attempts:
        if att.review_id:
            attempts_by_rev[att.review_id.lower()].append(att)

    reviews_by_key: dict[str, ReviewRecord] = {r.review_id.lower(): r for r in reviews}
    all_rev_keys = sorted(set(reviews_by_key.keys()) | set(attempts_by_rev.keys()))

    attributions: list[ReviewAttribution] = []
    for rev_key in all_rev_keys:
        rev = reviews_by_key.get(rev_key)
        rev_attempts = sorted(attempts_by_rev.get(rev_key, []), key=_attempt_sort_key)

        verdict_attempts = [
            a for a in rev_attempts if a.outcome in VERDICT_PRODUCING_OUTCOMES
        ]
        used_attempt_indices: set[int] = set()
        resolved_rounds: list[ResolvedRoundAttribution] = []

        if rev is not None:
            for rnd in rev.rounds:
                actor_raw = rnd.reviewer_agent_id.strip()
                resolved_profile: str | None = None
                is_backend = False
                matched_att: AttemptRecord | None = None

                if actor_raw.lower().startswith("auto:"):
                    suffix = actor_raw[5:].strip()
                    if suffix.lower() == "context-policy" or not suffix:
                        resolved_profile = None
                        is_backend = False
                    else:
                        canonical = known_profile_ids_ci.get(suffix.lower(), suffix)
                        resolved_profile = canonical
                        is_backend = True
                        for idx, cand in enumerate(verdict_attempts):
                            if idx not in used_attempt_indices and cand.profile_id.lower() == canonical.lower():
                                used_attempt_indices.add(idx)
                                matched_att = cand
                                break
                elif actor_raw.lower() in known_profile_ids_ci:
                    canonical = known_profile_ids_ci[actor_raw.lower()]
                    resolved_profile = canonical
                    is_backend = True
                    for idx, cand in enumerate(verdict_attempts):
                        if idx not in used_attempt_indices and cand.profile_id.lower() == canonical.lower():
                            used_attempt_indices.add(idx)
                            matched_att = cand
                            break
                else:
                    # RelayAutonomousWorker submits reviewerAgentId = workerAgentId immediately after
                    # recording a verdict-producing TokenUsageEntry for the same reviewId.
                    for idx, cand in enumerate(verdict_attempts):
                        if idx in used_attempt_indices:
                            continue
                        if (
                            cand.completed_at is not None
                            and rnd.created_at is not None
                            and (rnd.created_at - cand.completed_at).total_seconds() < -5.0
                        ):
                            continue
                        used_attempt_indices.add(idx)
                        matched_att = cand
                        resolved_profile = cand.profile_id
                        is_backend = True
                        break

                    if resolved_profile is None and actor_raw:
                        resolved_profile = f"peer:{actor_raw}"
                        is_backend = False

                resolved_rounds.append(
                    ResolvedRoundAttribution(
                        round_record=rnd,
                        profile_or_actor=resolved_profile,
                        is_backend_profile=is_backend,
                        matched_attempt=matched_att,
                    )
                )

        # Build chronological unique participant sequence across BOTH attempts and rounds.
        # This ensures both (1) failed attempt + cross-profile fallback AND (2) multi-round cross-profile
        # reviews are classified as mixed_profile so one approval NEVER credits two profiles.
        events: list[tuple[tuple[float, int], str]] = []
        for att in rev_attempts:
            events.append((_attempt_sort_key(att), att.profile_id))
        for rr_idx, rr in enumerate(resolved_rounds):
            if rr.profile_or_actor is not None:
                ts = rr.round_record.created_at
                epoch = ts.timestamp() if ts is not None else float("inf")
                events.append(((epoch, 1_000_000 + rr_idx), rr.profile_or_actor))
        events.sort(key=lambda pair: pair[0])

        participants_ordered: list[str] = []
        seen_ci: set[str] = set()
        for _, p_name in events:
            if p_name.lower() not in seen_ci:
                seen_ci.add(p_name.lower())
                participants_ordered.append(p_name)

        verdict_profiles_ordered: list[str] = []
        seen_verdict_ci: set[str] = set()
        for rr in resolved_rounds:
            if rr.is_backend_profile and rr.profile_or_actor:
                low = rr.profile_or_actor.lower()
                if low not in seen_verdict_ci:
                    seen_verdict_ci.add(low)
                    verdict_profiles_ordered.append(rr.profile_or_actor)

        failed_only_profiles = [
            p for p in participants_ordered if p.lower() not in seen_verdict_ci
        ]

        display_rev_id = rev.review_id if rev is not None else rev_attempts[0].review_id or rev_key

        if len(participants_ordered) == 0:
            category = "unattributed"
            owner = None
        elif len(participants_ordered) == 1 and not participants_ordered[0].startswith("peer:"):
            category = "single_profile"
            owner = participants_ordered[0]
        elif len(participants_ordered) == 1 and participants_ordered[0].startswith("peer:"):
            category = "unattributed"
            owner = None
        else:
            category = "mixed_profile"
            owner = None

        attributions.append(
            ReviewAttribution(
                review_id=display_rev_id,
                review=rev,
                attempts=tuple(rev_attempts),
                resolved_rounds=tuple(resolved_rounds),
                participants_ordered=tuple(participants_ordered),
                verdict_profiles_ordered=tuple(verdict_profiles_ordered),
                failed_only_profiles=tuple(failed_only_profiles),
                category=category,
                owner_profile=owner,
            )
        )

    return attributions


def _compute_task_latencies_ms(attempts: Iterable[AttemptRecord]) -> tuple[list[float], int]:
    by_task: dict[str, list[AttemptRecord]] = defaultdict(list)
    for att in attempts:
        if att.task_id:
            by_task[att.task_id].append(att)

    durations: list[float] = []
    incomplete = 0
    for task_attempts in by_task.values():
        if all(a.started_at is not None and a.completed_at is not None for a in task_attempts):
            earliest = min(a.started_at for a in task_attempts if a.started_at is not None)
            latest = max(a.completed_at for a in task_attempts if a.completed_at is not None)
            durations.append(max(0.0, (latest - earliest).total_seconds() * 1000.0))
        else:
            incomplete += 1
    durations.sort()
    return durations, incomplete


def _finding_matches_rule(finding: FindingRecord, rule: ExpectedFindingRule) -> bool:
    if rule.min_severity is not None:
        min_rank = SEVERITY_RANK.get(rule.min_severity.lower(), 2)
        obs_rank = SEVERITY_RANK.get(finding.severity.lower(), 0)
        if obs_rank < min_rank:
            return False
    if rule.file_path is not None:
        if not finding.file_path or finding.file_path.lower() != rule.file_path.lower():
            return False
    if rule.category is not None:
        if finding.category.lower() != rule.category.lower():
            return False
    if rule.line is not None:
        if finding.start_line is None:
            return False
        end = finding.end_line if finding.end_line is not None else finding.start_line
        if not (finding.start_line <= rule.line <= end):
            return False
    return True


def _match_review_round_to_label(
    attr: ReviewAttribution,
    rr: ResolvedRoundAttribution,
    label: LabeledCase,
) -> bool:
    rev = attr.review
    if rev is None:
        return False

    # Round check: if label specifies an explicit roundNumber, require exact match;
    # otherwise match the final round of the review session.
    if label.round_number is not None:
        if rr.round_record.round_number != label.round_number:
            return False
    else:
        if rev.rounds and rr.round_record.round_number != rev.rounds[-1].round_number:
            return False

    if rr.profile_or_actor and rr.profile_or_actor.lower() in label.reviews_by_profile:
        target_rev_id = label.reviews_by_profile[rr.profile_or_actor.lower()]
        if rev.raw_review_id.lower() == target_rev_id or rev.review_id.lower() == target_rev_id:
            return True

    if rev.raw_review_id.lower() in label.review_ids or rev.review_id.lower() in label.review_ids:
        return True

    if label.diff_artifact_id and rev.diff_artifact_id and rev.diff_artifact_id == label.diff_artifact_id:
        return True

    if (
        label.evidence_head_revision
        and rev.evidence_head_revision
        and rev.evidence_head_revision == label.evidence_head_revision
    ):
        return True

    if rr.matched_attempt and label.evidence_hash and rr.matched_attempt.evidence_hash == label.evidence_hash:
        return True

    if any(a.evidence_hash and a.evidence_hash == label.evidence_hash for a in attr.attempts if label.evidence_hash):
        return True

    raw_task_candidates: set[str] = set()
    for t_val in (rev.raw_task_id, rev.task_id):
        if t_val:
            raw_task_candidates.add(t_val.lower())
            raw_task_candidates.add(t_val.rsplit(":", 1)[-1].lower())
    if raw_task_candidates & label.task_ids:
        return True

    raw_thread_candidates: set[str] = set()
    for th_val in (rev.raw_thread_id, rev.thread_id):
        if th_val:
            raw_thread_candidates.add(th_val.lower())
            raw_thread_candidates.add(th_val.rsplit(":", 1)[-1].lower())
    if raw_thread_candidates & label.thread_ids:
        return True

    return False


def evaluate_quality_with_labels(
    profile_ids: list[str],
    attributions: list[ReviewAttribution],
    labels: list[LabeledCase] | None,
) -> dict[str, Any]:
    if labels is None:
        return {
            "available": False,
            "reason": "no_labels_provided",
            "pairwiseComparisons": [],
            "excludedCases": [],
        }

    # Map each label_key -> {profile_id -> ResolvedRoundAttribution} for profiles that ACTUALLY reviewed it
    observations_by_label: dict[str, dict[str, tuple[ReviewAttribution, ResolvedRoundAttribution]]] = {
        lbl.label_key: {} for lbl in labels
    }
    failed_attempts_by_label: dict[str, set[str]] = {lbl.label_key: set() for lbl in labels}
    matched_review_rounds: set[tuple[str, int]] = set()

    for lbl in labels:
        for attr in attributions:
            if attr.review is None:
                continue
            review_matched_any_round = False
            for rr in attr.resolved_rounds:
                if _match_review_round_to_label(attr, rr, lbl):
                    review_matched_any_round = True
                    matched_review_rounds.add((attr.review.review_id.lower(), rr.round_record.round_number))
                    if rr.is_backend_profile and rr.profile_or_actor:
                        observations_by_label[lbl.label_key][rr.profile_or_actor] = (attr, rr)
            if review_matched_any_round:
                for failed_prof in attr.failed_only_profiles:
                    if not failed_prof.startswith("peer:"):
                        failed_attempts_by_label[lbl.label_key].add(failed_prof)

    excluded_cases: list[dict[str, Any]] = []
    for attr in attributions:
        if attr.review is None:
            continue
        if not attr.review.rounds:
            excluded_cases.append(
                {
                    "reviewId": attr.review.review_id,
                    "reason": "no_completed_review_rounds",
                    "state": attr.review.state,
                }
            )
            continue
        for rr in attr.resolved_rounds:
            key = (attr.review.review_id.lower(), rr.round_record.round_number)
            if key not in matched_review_rounds:
                excluded_cases.append(
                    {
                        "reviewId": attr.review.review_id,
                        "roundNumber": rr.round_record.round_number,
                        "reviewerProfile": rr.profile_or_actor,
                        "reason": "unlabeled",
                    }
                )

    for lbl in labels:
        reviewed_profiles = sorted(observations_by_label[lbl.label_key].keys())
        if len(reviewed_profiles) == 0:
            excluded_cases.append(
                {
                    "caseId": lbl.label_key,
                    "expectedState": lbl.expected_state,
                    "reviewedByProfiles": [],
                    "failedBeforeVerdictProfiles": sorted(failed_attempts_by_label[lbl.label_key]),
                    "reason": "no_profile_reviewed",
                }
            )
        elif len(reviewed_profiles) == 1:
            excluded_cases.append(
                {
                    "caseId": lbl.label_key,
                    "expectedState": lbl.expected_state,
                    "reviewedByProfiles": reviewed_profiles,
                    "failedBeforeVerdictProfiles": sorted(failed_attempts_by_label[lbl.label_key]),
                    "reason": "reviewed_by_single_profile_only",
                }
            )

    pairwise: list[dict[str, Any]] = []
    sorted_profiles = sorted(profile_ids)
    for i in range(len(sorted_profiles)):
        for j in range(i + 1, len(sorted_profiles)):
            prof_a = sorted_profiles[i]
            prof_b = sorted_profiles[j]

            shared_labels = [
                lbl
                for lbl in labels
                if prof_a in observations_by_label[lbl.label_key]
                and prof_b in observations_by_label[lbl.label_key]
            ]

            def summarize_for_profile(prof: str) -> dict[str, Any]:
                n = len(shared_labels)
                matches = 0
                false_approvals = 0
                false_rejections = 0
                unexpected_escalations = 0
                invalid_verdicts = 0
                finding_checks = 0
                finding_matches = 0

                for lbl in shared_labels:
                    _, rr = observations_by_label[lbl.label_key][prof]
                    obs_state = rr.round_record.resulting_state
                    exp_state = lbl.expected_state

                    if obs_state == exp_state:
                        matches += 1
                    if exp_state == "ChangesRequested" and obs_state == "Approved":
                        false_approvals += 1
                    if exp_state == "Approved" and obs_state == "ChangesRequested":
                        false_rejections += 1
                    if exp_state != "EscalatedToHuman" and obs_state == "EscalatedToHuman":
                        unexpected_escalations += 1
                    if rr.matched_attempt and rr.matched_attempt.outcome == "invalid_verdict":
                        invalid_verdicts += 1

                    if lbl.expected_finding is not None:
                        finding_checks += 1
                        if any(
                            _finding_matches_rule(f, lbl.expected_finding)
                            for f in rr.round_record.findings
                        ):
                            finding_matches += 1

                return {
                    "evaluatedCases": n,
                    "expectedStateMatches": matches,
                    "accuracyRatio": round(matches / n, 4) if n > 0 else None,
                    "falseApprovals": false_approvals,
                    "falseRejections": false_rejections,
                    "unexpectedEscalations": unexpected_escalations,
                    "invalidVerdicts": invalid_verdicts,
                    "expectedFindingChecks": finding_checks,
                    "expectedFindingMatches": finding_matches,
                }

            agreements = 0
            case_details: list[dict[str, Any]] = []
            for lbl in shared_labels:
                attr_a, rr_a = observations_by_label[lbl.label_key][prof_a]
                attr_b, rr_b = observations_by_label[lbl.label_key][prof_b]
                st_a = rr_a.round_record.resulting_state
                st_b = rr_b.round_record.resulting_state
                if st_a == st_b:
                    agreements += 1
                case_details.append(
                    {
                        "caseId": lbl.label_key,
                        "expectedState": lbl.expected_state,
                        "outcomes": {
                            prof_a: {
                                "reviewId": attr_a.review_id,
                                "observedState": st_a,
                                "matchedExpected": st_a == lbl.expected_state,
                                "findingsCount": len(rr_a.round_record.findings),
                            },
                            prof_b: {
                                "reviewId": attr_b.review_id,
                                "observedState": st_b,
                                "matchedExpected": st_b == lbl.expected_state,
                                "findingsCount": len(rr_b.round_record.findings),
                            },
                        },
                    }
                )

            n_shared = len(shared_labels)
            pairwise.append(
                {
                    "profiles": [prof_a, prof_b],
                    "sharedLabeledCasesCount": n_shared,
                    "sharedCaseIds": [lbl.label_key for lbl in shared_labels],
                    "interProfileStateAgreementCount": agreements,
                    "interProfileStateAgreementRatio": (
                        round(agreements / n_shared, 4) if n_shared > 0 else None
                    ),
                    "byProfile": {
                        prof_a: summarize_for_profile(prof_a),
                        prof_b: summarize_for_profile(prof_b),
                    },
                    "cases": case_details,
                }
            )

    return {
        "available": True,
        "totalLabeledCasesSupplied": len(labels),
        "pairwiseComparisons": pairwise,
        "excludedCases": excluded_cases,
    }


def evaluate_routes(
    report_payloads: list[dict[str, Any]],
    labels_payload: Any | None = None,
) -> dict[str, Any]:
    """Main pure, deterministic evaluation entrypoint."""
    attempts, reviews = parse_cost_reports(report_payloads)
    labels = parse_expected_outcomes(labels_payload) if labels_payload is not None else None

    # Canonical profile ID map (case-insensitive -> first observed casing)
    known_profiles_ci: dict[str, str] = {}
    for att in attempts:
        known_profiles_ci.setdefault(att.profile_id.lower(), att.profile_id)
    for rev in reviews:
        for rnd in rev.rounds:
            actor = rnd.reviewer_agent_id.strip()
            if actor.lower().startswith("auto:"):
                suffix = actor[5:].strip()
                if suffix and suffix.lower() != "context-policy":
                    known_profiles_ci.setdefault(suffix.lower(), suffix)

    # Retry attribution within each invocationId:
    # Chronologically sort non-dedup attempts sharing a non-empty invocationId.
    retry_calls_by_entry_id: dict[str, int] = defaultdict(int)
    retries_triggered_by_entry_id: dict[str, int] = defaultdict(int)

    inv_groups: dict[str, list[AttemptRecord]] = defaultdict(list)
    for att in attempts:
        if att.invocation_id and not att.deduplicated_hit and att.backend_calls > 0:
            inv_groups[att.invocation_id].append(att)

    for inv_attempts in inv_groups.values():
        ordered = sorted(inv_attempts, key=_attempt_sort_key)
        for idx, att in enumerate(ordered):
            if idx == 0:
                if att.backend_calls > 1:
                    retry_calls_by_entry_id[att.entry_id] += att.backend_calls - 1
            else:
                retry_calls_by_entry_id[att.entry_id] += att.backend_calls

            if idx < len(ordered) - 1 and att.outcome in NON_SUCCESS_OUTCOMES:
                retries_triggered_by_entry_id[att.entry_id] += 1

    # Also account for single-record multi-backend-call retries when invocationId is empty
    for att in attempts:
        if not att.invocation_id and not att.deduplicated_hit and att.backend_calls > 1:
            retry_calls_by_entry_id[att.entry_id] += att.backend_calls - 1

    attributions = resolve_review_attributions(attempts, reviews, known_profiles_ci)

    single_reviews_by_profile: dict[str, list[ReviewAttribution]] = defaultdict(list)
    mixed_reviews: list[ReviewAttribution] = []
    unattributed_reviews: list[ReviewAttribution] = []

    for attr in attributions:
        if attr.category == "single_profile" and attr.owner_profile is not None:
            canonical = known_profiles_ci.get(attr.owner_profile.lower(), attr.owner_profile)
            single_reviews_by_profile[canonical].append(attr)
        elif attr.category == "mixed_profile":
            mixed_reviews.append(attr)
        else:
            unattributed_reviews.append(attr)

    # Identify single-profile vs multi-profile logical tasks for clean task-latency attribution
    attempts_by_task: dict[str, list[AttemptRecord]] = defaultdict(list)
    for att in attempts:
        if att.task_id:
            attempts_by_task[att.task_id].append(att)

    single_profile_task_attempts: dict[str, list[AttemptRecord]] = defaultdict(list)
    for task_atts in attempts_by_task.values():
        distinct_profs = {a.profile_id.lower() for a in task_atts}
        if len(distinct_profs) == 1:
            canonical = known_profiles_ci[next(iter(distinct_profs))]
            single_profile_task_attempts[canonical].extend(task_atts)

    attempts_by_profile: dict[str, list[AttemptRecord]] = defaultdict(list)
    for att in attempts:
        canonical = known_profiles_ci[att.profile_id.lower()]
        attempts_by_profile[canonical].append(att)

    profile_reports: dict[str, Any] = {}
    all_profile_ids = sorted(known_profiles_ci.values(), key=lambda s: s.lower())

    for prof_id in all_profile_ids:
        prof_attempts = attempts_by_profile.get(prof_id, [])
        non_dedup = [a for a in prof_attempts if not a.deduplicated_hit]
        backend_calls = sum(a.backend_calls for a in non_dedup)
        cache_hits = sum(1 for a in prof_attempts if a.deduplicated_hit)
        retry_attempts = sum(retry_calls_by_entry_id.get(a.entry_id, 0) for a in prof_attempts)
        retries_triggered = sum(retries_triggered_by_entry_id.get(a.entry_id, 0) for a in prof_attempts)
        failed_attempts = sum(1 for a in prof_attempts if a.outcome in NON_SUCCESS_OUTCOMES)

        outcomes_counter = Counter(a.outcome for a in prof_attempts)
        usage_counter = Counter(a.usage_source for a in prof_attempts)

        provider_calls = sum(
            a.backend_calls for a in non_dedup if a.usage_source == "provider_reported"
        )
        estimated_calls = sum(
            a.backend_calls
            for a in non_dedup
            if a.usage_source in {"local_estimate", "legacy_estimate"}
        )
        partial_or_unknown_calls = sum(
            a.backend_calls
            for a in non_dedup
            if a.usage_source in {"provider_partial", "unknown"}
        )

        prov_entries = [a for a in non_dedup if a.usage_source == "provider_reported"]
        prov_uncached = sum(a.uncached_input_tokens for a in prov_entries)
        prov_read = sum(a.cached_read_tokens for a in prov_entries)
        prov_write = sum(a.cache_write_tokens for a in prov_entries)
        prov_total_in = prov_uncached + prov_read + prov_write
        prov_out = sum(a.output_tokens for a in prov_entries)

        est_entries = [
            a for a in non_dedup if a.usage_source in {"local_estimate", "legacy_estimate"}
        ]
        est_in = sum(
            a.uncached_input_tokens + a.cached_read_tokens + a.cache_write_tokens
            for a in est_entries
        )
        est_out = sum(a.output_tokens for a in est_entries)

        avoided_in = sum(a.avoided_input_tokens for a in prof_attempts)
        avoided_out = sum(a.avoided_output_tokens for a in prof_attempts)

        known_cost_attempts = sum(1 for a in prof_attempts if a.known_metered_cost_usd is not None)
        unknown_cost_attempts = len(prof_attempts) - known_cost_attempts

        if len(prof_attempts) > 0 and unknown_cost_attempts == 0:
            total_cost_usd: Decimal | None = sum(
                (a.known_metered_cost_usd for a in prof_attempts if a.known_metered_cost_usd is not None),
                Decimal("0"),
            )
        else:
            total_cost_usd = None

        # Call & task latencies
        call_latencies = [a.call_latency_ms for a in non_dedup if a.call_latency_ms is not None]
        missing_call_latencies = len(non_dedup) - len(call_latencies)
        task_latencies, incomplete_tasks = _compute_task_latencies_ms(
            single_profile_task_attempts.get(prof_id, [])
        )

        # Single-profile review attribution & unit cost
        single_attrs = single_reviews_by_profile.get(prof_id, [])
        missing_outcome_reviews = sum(1 for attr in single_attrs if attr.review is None)
        resolved_single_reviews = [attr.review for attr in single_attrs if attr.review is not None]

        accepted_reviews = sum(1 for r in resolved_single_reviews if r.state == "Approved")
        changes_requested = sum(1 for r in resolved_single_reviews if r.state == "ChangesRequested")
        human_escalations = sum(1 for r in resolved_single_reviews if r.state == "EscalatedToHuman")

        single_cohort_attempts = [att for attr in single_attrs for att in attr.attempts]
        single_unknown_costs = sum(
            1 for att in single_cohort_attempts if att.known_metered_cost_usd is None
        )

        if (
            len(single_attrs) > 0
            and missing_outcome_reviews == 0
            and single_unknown_costs == 0
        ):
            single_cohort_cost_usd: Decimal | None = sum(
                (
                    att.known_metered_cost_usd
                    for att in single_cohort_attempts
                    if att.known_metered_cost_usd is not None
                ),
                Decimal("0"),
            )
        else:
            single_cohort_cost_usd = None

        if missing_outcome_reviews > 0:
            unit_cost_usd: Decimal | None = None
            unit_cost_status = "unsupported_missing_review_outcome"
        elif single_unknown_costs > 0:
            unit_cost_usd = None
            unit_cost_status = "unknown_missing_attempt_cost"
        elif accepted_reviews == 0:
            unit_cost_usd = None
            unit_cost_status = "unsupported_zero_accepted_reviews"
        elif single_cohort_cost_usd is None:
            unit_cost_usd = None
            unit_cost_status = "unknown_no_review_data"
        else:
            unit_cost_usd = single_cohort_cost_usd / Decimal(accepted_reviews)
            unit_cost_status = "supported"

        # Tokens per accepted review (only when all non-dedup attempts in cohort have complete provider or local estimates)
        single_tokens_complete = (
            accepted_reviews > 0
            and missing_outcome_reviews == 0
            and all(
                att.deduplicated_hit or att.usage_source in {"provider_reported", "local_estimate"}
                for att in single_cohort_attempts
            )
        )
        if single_tokens_complete:
            cohort_in_tokens = sum(
                att.uncached_input_tokens + att.cached_read_tokens + att.cache_write_tokens
                for att in single_cohort_attempts
                if not att.deduplicated_hit
            )
            cohort_out_tokens = sum(
                att.output_tokens for att in single_cohort_attempts if not att.deduplicated_hit
            )
            in_per_accepted: float | None = round(cohort_in_tokens / accepted_reviews, 3)
            out_per_accepted: float | None = round(cohort_out_tokens / accepted_reviews, 3)
        else:
            in_per_accepted = None
            out_per_accepted = None

        billing_modes = sorted({a.billing for a in prof_attempts})
        is_subscription_zero_marginal = bool(billing_modes) and all(
            b in SUBSCRIPTION_BILLING_MODES for b in billing_modes
        )

        # Count how many mixed-profile reviews this profile participated in (for transparency)
        mixed_participations = sum(
            1
            for mr in mixed_reviews
            if any(p.lower() == prof_id.lower() for p in mr.participants_ordered)
        )

        profile_reports[prof_id] = {
            "profileId": prof_id,
            "families": sorted({a.family for a in prof_attempts}),
            "models": sorted({a.model_id for a in prof_attempts}),
            "billingModes": billing_modes,
            "zeroMarginalApiSubscription": is_subscription_zero_marginal,
            "calls": {
                "observedAttempts": len(prof_attempts),
                "backendCalls": backend_calls,
                "relayCacheHits": cache_hits,
                "retryAttempts": retry_attempts,
                "retriesTriggered": retries_triggered,
                "failedAttempts": failed_attempts,
                "outcomes": dict(sorted(outcomes_counter.items())),
            },
            "usageCoverage": {
                "attemptsByUsageSource": dict(sorted(usage_counter.items())),
                "backendCallsWithProviderUsage": provider_calls,
                "backendCallsWithEstimatedUsage": estimated_calls,
                "backendCallsWithPartialOrUnknownUsage": partial_or_unknown_calls,
                "providerUsageCoverageRatio": (
                    round(provider_calls / backend_calls, 4) if backend_calls > 0 else None
                ),
                "knownOrEstimatedUsageCoverageRatio": (
                    round((provider_calls + estimated_calls) / backend_calls, 4)
                    if backend_calls > 0
                    else None
                ),
                "knownCostAttempts": known_cost_attempts,
                "unknownCostAttempts": unknown_cost_attempts,
                "costCoverageRatio": (
                    round(known_cost_attempts / len(prof_attempts), 4)
                    if len(prof_attempts) > 0
                    else None
                ),
                "providerPrefixCacheHitRatio": (
                    round(prov_read / prov_total_in, 4) if prov_total_in > 0 else None
                ),
                "providerReportedTokens": {
                    "uncachedInput": prov_uncached,
                    "cachedRead": prov_read,
                    "cacheWrite": prov_write,
                    "totalInput": prov_total_in,
                    "output": prov_out,
                },
                "localEstimatedTokens": {
                    "input": est_in,
                    "output": est_out,
                },
                "avoidedCacheTokens": {
                    "input": avoided_in,
                    "output": avoided_out,
                },
            },
            "latencyMs": {
                "backendCall": {
                    "measuredCalls": len(call_latencies),
                    "missingCalls": missing_call_latencies,
                    "p50": nearest_rank_percentile(call_latencies, 0.50),
                    "p95": nearest_rank_percentile(call_latencies, 0.95),
                    "mean": (
                        round(sum(call_latencies) / len(call_latencies), 3)
                        if call_latencies
                        else None
                    ),
                },
                "singleProfileTask": {
                    "measuredTasks": len(task_latencies),
                    "incompleteTasks": incomplete_tasks,
                    "p50": nearest_rank_percentile(task_latencies, 0.50),
                    "p95": nearest_rank_percentile(task_latencies, 0.95),
                    "mean": (
                        round(sum(task_latencies) / len(task_latencies), 3)
                        if task_latencies
                        else None
                    ),
                },
            },
            "singleProfileReviews": {
                "totalReviews": len(resolved_single_reviews),
                "acceptedReviews": accepted_reviews,
                "changesRequestedReviews": changes_requested,
                "humanEscalations": human_escalations,
                "missingOutcomeReviews": missing_outcome_reviews,
                "mixedProfileReviewsParticipated": mixed_participations,
                "totalInputTokensPerAcceptedReview": in_per_accepted,
                "totalOutputTokensPerAcceptedReview": out_per_accepted,
            },
            "cost": {
                "totalEstimatedMeteredCostUsd": _usd_to_float(total_cost_usd),
                "totalEstimatedMeteredCostFormatted": _format_usd(total_cost_usd),
                "singleProfileReviewCostUsd": _usd_to_float(single_cohort_cost_usd),
                "costPerAcceptedReviewUsd": _usd_to_float(unit_cost_usd),
                "costPerAcceptedReviewFormatted": _format_usd(unit_cost_usd),
                "costPerAcceptedReviewStatus": unit_cost_status,
            },
        }

    # Mixed-profile reviews summary (kept strictly separate so no approval credits two profiles)
    mixed_attempts = [att for mr in mixed_reviews for att in mr.attempts]
    mixed_unknown_costs = sum(1 for att in mixed_attempts if att.known_metered_cost_usd is None)
    mixed_missing_outcomes = sum(1 for mr in mixed_reviews if mr.review is None)
    mixed_resolved = [mr.review for mr in mixed_reviews if mr.review is not None]
    mixed_accepted = sum(1 for r in mixed_resolved if r.state == "Approved")
    mixed_changes = sum(1 for r in mixed_resolved if r.state == "ChangesRequested")
    mixed_escalated = sum(1 for r in mixed_resolved if r.state == "EscalatedToHuman")

    if len(mixed_reviews) > 0 and mixed_unknown_costs == 0 and mixed_missing_outcomes == 0:
        mixed_total_cost: Decimal | None = sum(
            (
                att.known_metered_cost_usd
                for att in mixed_attempts
                if att.known_metered_cost_usd is not None
            ),
            Decimal("0"),
        )
    else:
        mixed_total_cost = None

    mixed_unit_cost = (
        mixed_total_cost / Decimal(mixed_accepted)
        if mixed_total_cost is not None and mixed_accepted > 0
        else None
    )
    mixed_task_latencies, mixed_incomplete_tasks = _compute_task_latencies_ms(mixed_attempts)

    routes_breakdown: dict[str, list[ReviewAttribution]] = defaultdict(list)
    for mr in mixed_reviews:
        route_key = " -> ".join(mr.participants_ordered)
        routes_breakdown[route_key].append(mr)

    by_route_summary: dict[str, Any] = {}
    for route_key, route_items in sorted(routes_breakdown.items()):
        r_atts = [att for item in route_items for att in item.attempts]
        r_unknown = sum(1 for att in r_atts if att.known_metered_cost_usd is None)
        r_missing_out = sum(1 for item in route_items if item.review is None)
        r_accepted = sum(
            1 for item in route_items if item.review is not None and item.review.state == "Approved"
        )
        r_cost = (
            sum(
                (a.known_metered_cost_usd for a in r_atts if a.known_metered_cost_usd is not None),
                Decimal("0"),
            )
            if r_unknown == 0 and r_missing_out == 0
            else None
        )
        by_route_summary[route_key] = {
            "reviews": len(route_items),
            "acceptedReviews": r_accepted,
            "backendCalls": sum(a.backend_calls for a in r_atts if not a.deduplicated_hit),
            "estimatedMeteredCostUsd": _usd_to_float(r_cost),
            "costPerAcceptedReviewUsd": (
                _usd_to_float(r_cost / Decimal(r_accepted))
                if r_cost is not None and r_accepted > 0
                else None
            ),
        }

    mixed_details = []
    for mr in mixed_reviews:
        mr_unknown = any(a.known_metered_cost_usd is None for a in mr.attempts)
        mr_cost = (
            None
            if mr_unknown
            else sum(
                (a.known_metered_cost_usd for a in mr.attempts if a.known_metered_cost_usd is not None),
                Decimal("0"),
            )
        )
        mixed_details.append(
            {
                "reviewId": mr.review_id,
                "state": mr.review.state if mr.review is not None else "MissingOutcome",
                "route": list(mr.participants_ordered),
                "verdictProfiles": list(mr.verdict_profiles_ordered),
                "failedFallbackProfiles": list(mr.failed_only_profiles),
                "attempts": len(mr.attempts),
                "estimatedMeteredCostUsd": _usd_to_float(mr_cost),
            }
        )

    unattributed_accepted = sum(
        1
        for u in unattributed_reviews
        if u.review is not None and u.review.state == "Approved"
    )
    total_unique_approved = sum(1 for r in reviews if r.state == "Approved")
    summed_profile_approvals = sum(
        p["singleProfileReviews"]["acceptedReviews"] for p in profile_reports.values()
    )
    approvals_reconciled = (
        summed_profile_approvals + mixed_accepted + unattributed_accepted == total_unique_approved
    )

    quality = evaluate_quality_with_labels(all_profile_ids, attributions, labels)

    return {
        "evaluatorVersion": EVALUATOR_VERSION,
        "notes": [
            "Dollar amounts are estimated marginal metered API costs from recorded rate cards, not reconciled provider invoices.",
            "Zero marginal API cost on subscription profiles does not imply zero subscription quota consumption.",
            "Mixed-profile reviews (including failed attempts followed by cross-profile fallback and multi-round handoffs) are attributed separately so a single approval never credits multiple profiles.",
        ],
        "summary": {
            "profilesEvaluated": len(profile_reports),
            "totalAttemptRecords": len(attempts),
            "totalBackendCalls": sum(a.backend_calls for a in attempts if not a.deduplicated_hit),
            "totalRetryAttempts": sum(retry_calls_by_entry_id.values()),
            "totalRelayCacheHits": sum(1 for a in attempts if a.deduplicated_hit),
            "totalUniqueReviews": len(reviews),
            "totalApprovedReviews": total_unique_approved,
            "singleProfileApprovedReviews": summed_profile_approvals,
            "mixedProfileApprovedReviews": mixed_accepted,
            "unattributedApprovedReviews": unattributed_accepted,
            "approvalAttributionReconciled": approvals_reconciled,
        },
        "profiles": profile_reports,
        "mixedProfileReviews": {
            "totalReviews": len(mixed_reviews),
            "acceptedReviews": mixed_accepted,
            "changesRequestedReviews": mixed_changes,
            "humanEscalations": mixed_escalated,
            "observedAttempts": len(mixed_attempts),
            "backendCalls": sum(a.backend_calls for a in mixed_attempts if not a.deduplicated_hit),
            "unknownCostAttempts": mixed_unknown_costs,
            "estimatedMeteredCostUsd": _usd_to_float(mixed_total_cost),
            "costPerAcceptedReviewUsd": _usd_to_float(mixed_unit_cost),
            "taskLatencyMs": {
                "measuredTasks": len(mixed_task_latencies),
                "incompleteTasks": mixed_incomplete_tasks,
                "p50": nearest_rank_percentile(mixed_task_latencies, 0.50),
                "p95": nearest_rank_percentile(mixed_task_latencies, 0.95),
            },
            "byRoute": by_route_summary,
            "reviews": mixed_details,
        },
        "qualityComparison": quality,
    }


def render_text_report(evaluation: dict[str, Any]) -> str:
    """Formats a concise human-readable table summary from evaluate_routes() output."""
    lines: list[str] = []
    summary = evaluation["summary"]
    lines.append(f"=== llm-huddle Offline Route Evaluation ({evaluation['evaluatorVersion']}) ===")
    lines.append(
        f"Profiles: {summary['profilesEvaluated']} | "
        f"Attempts: {summary['totalAttemptRecords']} | "
        f"Backend Calls: {summary['totalBackendCalls']} | "
        f"Retries: {summary['totalRetryAttempts']} | "
        f"Cache Hits: {summary['totalRelayCacheHits']}"
    )
    lines.append(
        f"Approved Reviews: {summary['totalApprovedReviews']} total "
        f"(single-profile={summary['singleProfileApprovedReviews']}, "
        f"mixed-profile={summary['mixedProfileApprovedReviews']}, "
        f"unattributed={summary['unattributedApprovedReviews']}, "
        f"reconciled={summary['approvalAttributionReconciled']})"
    )
    lines.append("")
    lines.append("--- Per-Profile Operational & Cost Summary ---")

    def fmt_opt_usd(val: float | None, is_sub: bool = False) -> str:
        if val is None:
            return "unknown"
        suffix = " (subscription $0 marginal API)" if is_sub and val == 0.0 else ""
        return f"${val:.6f}{suffix}"

    def fmt_ms(val: float | None) -> str:
        return "unknown" if val is None else f"{val:.1f}ms"

    def fmt_pct(val: float | None) -> str:
        return "n/a" if val is None else f"{val * 100.0:.1f}%"

    for prof_id, p in evaluation["profiles"].items():
        calls = p["calls"]
        cov = p["usageCoverage"]
        lat_call = p["latencyMs"]["backendCall"]
        lat_task = p["latencyMs"]["singleProfileTask"]
        rev = p["singleProfileReviews"]
        cost = p["cost"]
        is_sub = p["zeroMarginalApiSubscription"]

        lines.append(
            f"* {prof_id} ({'/'.join(p['families'])}, models={','.join(p['models'])}, billing={','.join(p['billingModes'])})"
        )
        lines.append(
            f"  Calls & Retries : attempts={calls['observedAttempts']}, backend_calls={calls['backendCalls']}, "
            f"cache_hits={calls['relayCacheHits']}, retries_served={calls['retryAttempts']}, "
            f"retries_triggered={calls['retriesTriggered']}, failed={calls['failedAttempts']}"
        )
        lines.append(
            f"  Usage Coverage  : provider={fmt_pct(cov['providerUsageCoverageRatio'])}, "
            f"known_or_est={fmt_pct(cov['knownOrEstimatedUsageCoverageRatio'])}, "
            f"cost_known={fmt_pct(cov['costCoverageRatio'])} (unknown_cost_attempts={cov['unknownCostAttempts']}), "
            f"provider_prefix_cache_hit={fmt_pct(cov['providerPrefixCacheHitRatio'])}"
        )
        lines.append(
            f"  Latency         : call p50={fmt_ms(lat_call['p50'])} / p95={fmt_ms(lat_call['p95'])} "
            f"(n={lat_call['measuredCalls']}); "
            f"single-profile task p50={fmt_ms(lat_task['p50'])} / p95={fmt_ms(lat_task['p95'])} "
            f"(n={lat_task['measuredTasks']})"
        )
        lines.append(
            f"  Reviews & Cost  : single_accepted={rev['acceptedReviews']}/{rev['totalReviews']} "
            f"(mixed_participations={rev['mixedProfileReviewsParticipated']}), "
            f"total_cost={fmt_opt_usd(cost['totalEstimatedMeteredCostUsd'], is_sub)}, "
            f"cost_per_accepted={fmt_opt_usd(cost['costPerAcceptedReviewUsd'], is_sub)} "
            f"[{cost['costPerAcceptedReviewStatus']}]"
        )

    mixed = evaluation["mixedProfileReviews"]
    lines.append("")
    lines.append("--- Mixed-Profile Reviews (Attributed Separately) ---")
    lines.append(
        f"Total={mixed['totalReviews']}, Accepted={mixed['acceptedReviews']}, "
        f"BackendCalls={mixed['backendCalls']}, "
        f"TotalCost={fmt_opt_usd(mixed['estimatedMeteredCostUsd'])}, "
        f"CostPerAccepted={fmt_opt_usd(mixed['costPerAcceptedReviewUsd'])}"
    )
    for route_name, r_info in mixed["byRoute"].items():
        lines.append(
            f"  Route [{route_name}]: reviews={r_info['reviews']}, accepted={r_info['acceptedReviews']}, "
            f"calls={r_info['backendCalls']}, cost={fmt_opt_usd(r_info['estimatedMeteredCostUsd'])}"
        )

    qual = evaluation["qualityComparison"]
    lines.append("")
    lines.append("--- Paired Quality Comparison (Shared Labeled Cases Only) ---")
    if not qual["available"]:
        lines.append("No human-labeled expected outcomes supplied.")
    else:
        for pair in qual["pairwiseComparisons"]:
            p_a, p_b = pair["profiles"]
            lines.append(
                f"Pair [{p_a} vs {p_b}]: shared_labeled_cases={pair['sharedLabeledCasesCount']} "
                f"({', '.join(pair['sharedCaseIds']) or 'none'}), "
                f"inter_profile_agreement={fmt_pct(pair['interProfileStateAgreementRatio'])}"
            )
            for p_name in (p_a, p_b):
                q = pair["byProfile"][p_name]
                lines.append(
                    f"  - {p_name}: accuracy={fmt_pct(q['accuracyRatio'])} "
                    f"({q['expectedStateMatches']}/{q['evaluatedCases']}), "
                    f"false_approvals={q['falseApprovals']}, "
                    f"false_rejections={q['falseRejections']}, "
                    f"unexpected_escalations={q['unexpectedEscalations']}, "
                    f"invalid_verdicts={q['invalidVerdicts']}"
                )
        if qual["excludedCases"]:
            lines.append(f"Excluded from paired comparison: {len(qual['excludedCases'])} item(s)")
            for ex in qual["excludedCases"]:
                ident = ex.get("caseId") or f"{ex.get('reviewId')}#r{ex.get('roundNumber', '?')}"
                lines.append(f"  - {ident}: {ex['reason']}")

    return "\n".join(lines)


def _run_self_check() -> int:
    base_dir = Path(__file__).resolve().parent
    tests_dir = base_dir / "tests"
    sample_report = base_dir / "samples" / "sample_cost_report.json"
    sample_labels = base_dir / "samples" / "sample_expected_outcomes.json"

    suite = unittest.defaultTestLoader.discover(
        start_dir=str(tests_dir),
        pattern="test_*.py",
        top_level_dir=str(base_dir),
    )
    runner = unittest.TextTestRunner(stream=sys.stderr, verbosity=2)
    result = runner.run(suite)
    if not result.wasSuccessful():
        return 1

    report_data = json.loads(sample_report.read_text(encoding="utf-8-sig"))
    labels_data = json.loads(sample_labels.read_text(encoding="utf-8-sig"))
    evaluation = evaluate_routes([report_data], labels_data)
    print(render_text_report(evaluation))
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Offline, read-only route evaluator for llm-huddle huddle_cost_report traces."
    )
    parser.add_argument(
        "--report",
        action="append",
        type=Path,
        help="Path to an exported huddle_cost_report JSON file (with includeTrace: true). May be specified multiple times.",
    )
    parser.add_argument(
        "--labels",
        type=Path,
        default=None,
        help="Optional path to human-labeled expected outcomes JSON.",
    )
    parser.add_argument(
        "--format",
        choices=("json", "text"),
        default="json",
        help="Output format written to stdout or --output (default: json).",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=None,
        help="Optional output file path (never overwrites --report or --labels).",
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Run the offline unit test suite and evaluate the bundled sample trace.",
    )

    args = parser.parse_args(argv)

    if args.check:
        return _run_self_check()

    if not args.report:
        parser.error("--report is required unless --check is specified.")

    input_paths: set[Path] = set()
    report_payloads: list[dict[str, Any]] = []
    for report_path in args.report:
        resolved = report_path.resolve()
        if not resolved.is_file():
            parser.error(f"Report file not found: {report_path}")
        input_paths.add(resolved)
        report_payloads.append(json.loads(resolved.read_text(encoding="utf-8-sig")))

    labels_payload: Any | None = None
    if args.labels is not None:
        resolved_labels = args.labels.resolve()
        if not resolved_labels.is_file():
            parser.error(f"Labels file not found: {args.labels}")
        input_paths.add(resolved_labels)
        labels_payload = json.loads(resolved_labels.read_text(encoding="utf-8-sig"))

    if args.output is not None and args.output.resolve() in input_paths:
        parser.error("--output must not overwrite any input --report or --labels file.")

    try:
        evaluation = evaluate_routes(report_payloads, labels_payload)
    except ValueError as exc:
        print(f"Error: {exc}", file=sys.stderr)
        return 2

    rendered = (
        json.dumps(evaluation, indent=2)
        if args.format == "json"
        else render_text_report(evaluation)
    )

    if args.output is not None:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(rendered + "\n", encoding="utf-8")
    else:
        print(rendered)

    return 0


if __name__ == "__main__":
    sys.exit(main())
