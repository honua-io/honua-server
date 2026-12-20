#!/usr/bin/env python3
"""Fail-closed validator for attested warehouse live evidence artifacts."""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from typing import Any

from warehouse_live_spec import (
    ALLOWED_CLASSIFICATIONS,
    ALLOWED_OUTCOMES,
    ALLOWED_STATUSES,
    CLOCK_SKEW_TOLERANCE,
    CONTRACT,
    PROVIDERS,
    REQUIRED_COUNT_FIELDS,
    REQUIRED_TOP_LEVEL_FIELDS,
    SHA40_RE,
    ProviderSpec,
    classify_case,
    engine_matches_provider,
    format_utc,
    is_non_negative_int,
    is_non_placeholder,
    matches_sentinel,
    parse_timestamp,
)


def _check_shape_and_status(artifact: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    missing_fields = [field for field in REQUIRED_TOP_LEVEL_FIELDS if field not in artifact]
    if missing_fields:
        errors.append(f"missing required fields: {', '.join(missing_fields)}")
    unknown_fields = sorted(set(artifact.keys()) - set(REQUIRED_TOP_LEVEL_FIELDS))
    if unknown_fields:
        errors.append(f"unexpected fields not allowed by schema: {', '.join(unknown_fields)}")
    if artifact.get("contract") != CONTRACT:
        errors.append(f"contract must be {CONTRACT!r}, got {artifact.get('contract')!r}")
    status = artifact.get("evidenceStatus")
    if status not in ALLOWED_STATUSES:
        errors.append(f"invalid evidenceStatus {status!r}")
    elif status != "real-warehouse":
        errors.append(f"evidenceStatus is {status!r}; capability/GA validation requires 'real-warehouse' live evidence")
    if artifact.get("standInUsed") is not False:
        errors.append(f"standInUsed must be false for live evidence, got {artifact.get('standInUsed')!r}")
    return errors


def _check_header(artifact: dict[str, Any], options: dict[str, Any]) -> tuple[ProviderSpec | None, list[str]]:
    errors = _check_shape_and_status(artifact)
    provider = artifact.get("provider")
    spec = PROVIDERS.get(provider) if isinstance(provider, str) else None
    expected_provider = options.get("expected_provider")
    if spec is None:
        errors.append(f"unknown provider {provider!r}; expected one of {sorted(PROVIDERS)}")
    elif expected_provider is not None and provider != expected_provider:
        errors.append(f"provider {provider!r} does not match expected provider {expected_provider!r}")
    missing_creds = artifact.get("missingCredentials")
    if not isinstance(missing_creds, list):
        errors.append("missingCredentials must be an array of strings")
    elif missing_creds:
        errors.append(
            f"artifact reports missing credentials and cannot count as live proof: {', '.join(map(str, missing_creds))}"
        )
    return spec, errors


def _check_spec_identity(artifact: dict[str, Any], spec: ProviderSpec | None, options: dict[str, Any]) -> list[str]:
    if spec is None:
        return []
    errors: list[str] = []
    for field, expected in (
        ("project", spec.project),
        ("expectedEngine", spec.expected_engine),
        ("liveSentinel", spec.live_sentinel),
    ):
        if artifact.get(field) != expected:
            errors.append(f"{field} {artifact.get(field)!r} does not match {expected!r}")
    actual_engine = artifact.get("actualEngine")
    if not isinstance(actual_engine, str):
        errors.append("actualEngine must be a non-empty string")
    else:
        errors.extend(engine_matches_provider(actual_engine, spec))
        expected_engine = options.get("expected_engine")
        if expected_engine and expected_engine.strip().lower() not in actual_engine.strip().lower():
            errors.append(f"actualEngine {actual_engine!r} does not match expected engine {expected_engine!r}")
    return errors


def _check_metadata(artifact: dict[str, Any], expected_commit: str | None) -> list[str]:
    errors = [
        f"{field} is missing, empty, or a placeholder: {artifact.get(field)!r}"
        for field in ("engineVersion", "regionOrSku", "fixtureRevision", "authMode")
        if not is_non_placeholder(artifact.get(field))
    ]
    stand_in_evidence = artifact.get("standInEvidence")
    if not isinstance(stand_in_evidence, str) or not stand_in_evidence.strip():
        errors.append("standInEvidence must be a non-empty string")
    commit = artifact.get("commit")
    if not isinstance(commit, str) or not SHA40_RE.match(commit):
        errors.append(f"commit must be a 40-character lowercase hex SHA, got {commit!r}")
    elif expected_commit is not None and commit != expected_commit.strip().lower():
        errors.append(f"commit {commit!r} does not match expected commit {expected_commit.strip().lower()!r}")
    run_url = artifact.get("runUrl")
    if run_url is not None and (not isinstance(run_url, str) or not run_url.strip()):
        errors.append(f"runUrl must be a non-empty string or null, got {run_url!r}")
    return errors


def _check_timestamps(artifact: dict[str, Any], max_age_days: int, now: datetime) -> list[str]:
    errors: list[str] = []
    observed_dt: datetime | None = None
    expires_dt: datetime | None = None
    try:
        observed_dt = parse_timestamp(artifact.get("observedAt"), "observedAt")
    except ValueError as exc:
        errors.append(str(exc))
    try:
        expires_dt = parse_timestamp(artifact.get("expiresAt"), "expiresAt")
    except ValueError as exc:
        errors.append(str(exc))
    if observed_dt is not None:
        if observed_dt > now + CLOCK_SKEW_TOLERANCE:
            errors.append(f"observedAt {format_utc(observed_dt)} is in the future relative to {format_utc(now)}")
        age = now - observed_dt
        if age > timedelta(days=max_age_days):
            errors.append(f"artifact is stale: observedAt {format_utc(observed_dt)} is {age.days}d old (max {max_age_days}d)")
    if expires_dt is not None:
        if observed_dt is not None and expires_dt <= observed_dt:
            errors.append(f"expiresAt {format_utc(expires_dt)} must be after observedAt {format_utc(observed_dt)}")
        if now >= expires_dt:
            errors.append(f"artifact is expired: expiresAt {format_utc(expires_dt)} <= now {format_utc(now)}")
    return errors


def _check_counts_object(counts: Any) -> tuple[dict[str, Any] | None, list[str]]:
    if not isinstance(counts, dict):
        return None, ["counts must be an object"]
    errors: list[str] = []
    missing = [f for f in REQUIRED_COUNT_FIELDS if f not in counts]
    unknown = sorted(set(counts.keys()) - set(REQUIRED_COUNT_FIELDS))
    if missing:
        errors.append(f"counts missing fields: {', '.join(missing)}")
    if unknown:
        errors.append(f"counts contains unexpected fields: {', '.join(unknown)}")
    if missing or not all(is_non_negative_int(counts[f]) for f in REQUIRED_COUNT_FIELDS):
        errors.append("all counts fields must be non-negative integers")
        return None, errors
    total_sum = counts["passed"] + counts["failed"] + counts["skipped"]
    if counts["total"] != total_sum:
        errors.append(f"counts.total ({counts['total']}) must equal passed + failed + skipped ({total_sum})")
    if counts["failed"] > 0:
        errors.append(f"counts.failed is {counts['failed']}; failing live cases cannot pass validation")
    if counts["passed"] < 1:
        errors.append("counts.passed is 0; at least one live case must pass")
    return counts, errors


def _check_counts(artifact: dict[str, Any]) -> tuple[dict[str, Any] | None, list[str]]:
    valid_counts, errors = _check_counts_object(artifact.get("counts"))
    executed = artifact.get("executedLiveCases")
    if not is_non_negative_int(executed):
        errors.append(f"executedLiveCases must be a non-negative integer, got {executed!r}")
    elif executed < 1:
        errors.append("executedLiveCases is 0; zero-execution artifacts cannot pass validation")
    elif valid_counts is not None and executed != valid_counts["passed"] + valid_counts["failed"]:
        expected = valid_counts["passed"] + valid_counts["failed"]
        errors.append(f"executedLiveCases ({executed}) must equal counts.passed + counts.failed ({expected})")
    return valid_counts, errors


def _partition_cases(cases: Any, spec: ProviderSpec | None) -> tuple[tuple[list[dict], list[dict]] | None, list[str]]:
    if not isinstance(cases, list):
        return None, ["cases must be an array"]
    errors: list[str] = []
    live_entries: list[dict] = []
    stand_in_entries: list[dict] = []
    for idx, entry in enumerate(cases):
        if not isinstance(entry, dict):
            errors.append(f"cases[{idx}] must be an object")
            continue
        name, outcome, classification = entry.get("name"), entry.get("outcome"), entry.get("classification")
        if not isinstance(name, str) or not name.strip():
            errors.append(f"cases[{idx}].name must be a non-empty string")
            continue
        if outcome not in ALLOWED_OUTCOMES:
            errors.append(f"cases[{idx}].outcome {outcome!r} is invalid")
        if classification not in ALLOWED_CLASSIFICATIONS:
            errors.append(f"cases[{idx}].classification {classification!r} is invalid")
            continue
        if spec is not None:
            canonical = classify_case(name, spec)
            if classification != canonical:
                errors.append(
                    f"{canonical} case {name!r} cannot be classified as {classification!r} "
                    f"evidence for provider {spec.provider!r}"
                )
        (live_entries if classification == "live" else stand_in_entries).append(entry)
    return (live_entries, stand_in_entries), errors


def _check_case_totals(entries: tuple[list[dict], list[dict]], counts: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    live_entries, stand_in_entries = entries
    lp = sum(1 for e in live_entries if e.get("outcome") == "Passed")
    lf = sum(1 for e in live_entries if e.get("outcome") == "Failed")
    ls = sum(1 for e in live_entries if e.get("outcome") == "NotExecuted")
    if (lp, lf, ls, len(live_entries)) != (counts["passed"], counts["failed"], counts["skipped"], counts["total"]):
        errors.append(
            f"counts do not match live entries in cases "
            f"(counts={counts['passed']}/{counts['failed']}/{counts['skipped']}/{counts['total']}, "
            f"cases={lp}/{lf}/{ls}/{len(live_entries)})"
        )
    sp = sum(1 for e in stand_in_entries if e.get("outcome") == "Passed")
    sf = sum(1 for e in stand_in_entries if e.get("outcome") == "Failed")
    ss = sum(1 for e in stand_in_entries if e.get("outcome") == "NotExecuted")
    if (sp, sf, ss) != (counts["standInPassed"], counts["standInFailed"], counts["standInSkipped"]):
        errors.append(
            f"stand-in counts do not match stand-in entries in cases "
            f"(counts={counts['standInPassed']}/{counts['standInFailed']}/{counts['standInSkipped']}, "
            f"cases={sp}/{sf}/{ss})"
        )
    return errors


def _check_cases(
    artifact: dict[str, Any],
    spec: ProviderSpec | None,
    valid_counts: dict[str, Any] | None,
) -> list[str]:
    entries, errors = _partition_cases(artifact.get("cases"), spec)
    if entries is None:
        return errors
    live_entries, _ = entries
    if not live_entries:
        errors.append("cases contains no live test cases")
    if valid_counts is not None:
        errors.extend(_check_case_totals(entries, valid_counts))
    if spec is not None:
        sentinel_entries = [e for e in live_entries if matches_sentinel(str(e.get("name", "")), spec.live_sentinel)]
        if not sentinel_entries:
            errors.append(f"live sentinel {spec.live_sentinel!r} is missing from live cases")
        elif any(e.get("outcome") != "Passed" for e in sentinel_entries):
            errors.append(
                f"live sentinel {spec.live_sentinel!r} did not pass "
                f"(outcomes={[e.get('outcome') for e in sentinel_entries]})"
            )
    return errors


def validate_artifact(artifact: Any, options: dict[str, Any] | None = None) -> list[str]:
    """Validate an artifact as fail-closed live warehouse evidence."""
    opts = options or {}
    if not isinstance(artifact, dict):
        return ["artifact root must be a JSON object"]
    max_age_days = int(opts.get("max_age_days", 7))
    if max_age_days < 0:
        return [f"max-age-days must be >= 0, got {max_age_days}"]
    now = (opts.get("now") or datetime.now(timezone.utc)).astimezone(timezone.utc)
    spec, errors = _check_header(artifact, opts)
    errors.extend(_check_spec_identity(artifact, spec, opts))
    errors.extend(_check_metadata(artifact, opts.get("expected_commit")))
    errors.extend(_check_timestamps(artifact, max_age_days, now))
    valid_counts, count_errors = _check_counts(artifact)
    errors.extend(count_errors)
    errors.extend(_check_cases(artifact, spec, valid_counts))
    return errors
