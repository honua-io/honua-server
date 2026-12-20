#!/usr/bin/env python3
"""Emit and validate attested warehouse live evidence artifacts (#3414).

The emitter reads a vstest TRX produced by `.github/workflows/warehouse-nightly.yml`,
separates real-warehouse live cases from stand-in wire-compatibility cases, enforces
the positive live sentinel and `missing-credential:` skip invariant, and writes a
`honua.warehouse-live-evidence/v1` JSON artifact.

The validator is fail-closed for capability/GA gates: it rejects missing, malformed,
incomplete, `not-configured`, stand-in, stale, expired, zero-execution, and
engine-mismatched artifacts.

Usage:
  warehouse-live-evidence.py emit --provider redshift --trx PATH --output PATH
      --commit SHA [--run-url URL] [--actual-engine ENGINE]
      [--engine-version VER] [--region-or-sku VAL] [--fixture-revision REV]
      [--auth-mode MODE] [--ttl-days 7] [--observed-at ISO]
      [--summary-out PATH] [--github-output PATH]

  warehouse-live-evidence.py validate --artifact PATH
      [--expected-provider PROVIDER] [--expected-engine ENGINE]
      [--expected-commit SHA] [--max-age-days 7] [--now ISO]
      [--format text|json]
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

CONTRACT = "honua.warehouse-live-evidence/v1"
MISSING_CREDENTIAL_MARKER = "missing-credential:"
SHA40_RE = re.compile(r"^[0-9a-f]{40}$")
ALLOWED_OUTCOMES = frozenset(
    {
        "Passed",
        "Failed",
        "NotExecuted",
        "Inconclusive",
        "Timeout",
        "Error",
        "Aborted",
        "Unknown",
    }
)
ALLOWED_STATUSES = frozenset({"real-warehouse", "not-configured"})
ALLOWED_CLASSIFICATIONS = frozenset({"live", "stand-in"})
PLACEHOLDER_VALUES = frozenset(
    {"", "none", "unknown", "n/a", "na", "tbd", "todo", "unset", "null", "placeholder"}
)
COMMON_FORBIDDEN_ENGINE_TOKENS = (
    "postgis",
    "postgres",
    "postgresql",
    "sqlite",
    "duckdb",
    "mock",
    "stand-in",
    "standin",
    "emulator",
    "localstack",
    "none",
)
CLOCK_SKEW_TOLERANCE = timedelta(minutes=5)


@dataclass(frozen=True)
class ProviderSpec:
    """Canonical specification for one warehouse CI test project."""

    provider: str
    project: str
    expected_engine: str
    allowed_engine_prefixes: tuple[str, ...]
    forbidden_engine_tokens: tuple[str, ...]
    credential_vars: tuple[str, ...]
    live_sentinel: str
    live_classes: tuple[str, ...]
    stand_in_classes: tuple[str, ...]
    stand_in_evidence: str


PROVIDERS: dict[str, ProviderSpec] = {
    "snowflake": ProviderSpec(
        provider="snowflake",
        project="Honua.Snowflake.Tests",
        expected_engine="Snowflake",
        allowed_engine_prefixes=("snowflake",),
        forbidden_engine_tokens=COMMON_FORBIDDEN_ENGINE_TOKENS
        + ("redshift", "databricks", "sql server", "sqlserver", "mssql"),
        credential_vars=("HONUA_SNOWFLAKE_TEST_CONNECTION",),
        live_sentinel="Query_OnLiveSnowflakeTable_ReturnsFeaturesWithGeometry",
        live_classes=("SnowflakeFeatureStoreIntegrationTests",),
        stand_in_classes=(),
        stand_in_evidence="none",
    ),
    "redshift": ProviderSpec(
        provider="redshift",
        project="Honua.Redshift.Tests",
        expected_engine="Amazon Redshift",
        allowed_engine_prefixes=("amazon redshift", "redshift"),
        forbidden_engine_tokens=COMMON_FORBIDDEN_ENGINE_TOKENS
        + ("snowflake", "databricks", "sql server", "sqlserver", "mssql"),
        credential_vars=("HONUA_REDSHIFT_TEST_CONNECTION",),
        live_sentinel="SpatialRoundTrip_ExecutesOnAmazonRedshift",
        live_classes=("RedshiftLiveIntegrationTests",),
        stand_in_classes=("RedshiftFeatureDataAccessIntegrationTests",),
        stand_in_evidence="PostGIS wire-compatibility suite (not Redshift evidence)",
    ),
    "databricks": ProviderSpec(
        provider="databricks",
        project="Honua.Databricks.Tests",
        expected_engine="Databricks SQL Warehouse",
        allowed_engine_prefixes=("databricks",),
        forbidden_engine_tokens=COMMON_FORBIDDEN_ENGINE_TOKENS
        + ("snowflake", "redshift", "sql server", "sqlserver", "mssql"),
        credential_vars=(
            "HONUA_TEST_DATABRICKS_HOST",
            "HONUA_TEST_DATABRICKS_WAREHOUSE",
            "HONUA_TEST_DATABRICKS_TOKEN",
            "HONUA_TEST_DATABRICKS_TABLE",
        ),
        live_sentinel="QueryAsync_LiveWarehouse_ReturnsFeatures",
        live_classes=("DatabricksLiveIntegrationTests",),
        stand_in_classes=(),
        stand_in_evidence="none",
    ),
    "sqlserver": ProviderSpec(
        provider="sqlserver",
        project="Honua.SqlServer.Tests",
        expected_engine="Microsoft SQL Server",
        allowed_engine_prefixes=("microsoft sql server", "sql server", "azure sql"),
        forbidden_engine_tokens=COMMON_FORBIDDEN_ENGINE_TOKENS
        + ("snowflake", "redshift", "databricks"),
        credential_vars=("HONUA_SQLSERVER_TEST_CONNECTION",),
        live_sentinel="QueryAsync_NoFilter_ReturnsAllFeatures",
        live_classes=("SqlServerFeatureStoreIntegrationTests",),
        stand_in_classes=(),
        stand_in_evidence="none",
    ),
}

REQUIRED_TOP_LEVEL_FIELDS = (
    "contract",
    "provider",
    "project",
    "evidenceStatus",
    "expectedEngine",
    "actualEngine",
    "engineVersion",
    "regionOrSku",
    "fixtureRevision",
    "authMode",
    "standInEvidence",
    "standInUsed",
    "liveSentinel",
    "missingCredentials",
    "commit",
    "runUrl",
    "observedAt",
    "expiresAt",
    "executedLiveCases",
    "counts",
    "cases",
)

REQUIRED_COUNT_FIELDS = (
    "passed",
    "failed",
    "skipped",
    "total",
    "standInPassed",
    "standInFailed",
    "standInSkipped",
)


class EvidenceError(RuntimeError):
    """Raised when emitting or validating warehouse live evidence fails."""


@dataclass(frozen=True)
class TrxCase:
    """Single UnitTestResult extracted from a vstest TRX file."""

    name: str
    outcome: str
    output_text: str


def _local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def _format_utc(dt: datetime) -> str:
    return dt.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def parse_timestamp(value: Any, field_name: str) -> datetime:
    """Parse an ISO-8601 timestamp string and require explicit timezone info."""
    if not isinstance(value, str) or not value.strip():
        raise ValueError(f"{field_name} must be a non-empty ISO-8601 timestamp string")
    raw = value.strip()
    if raw.endswith("Z"):
        raw = raw[:-1] + "+00:00"
    try:
        parsed = datetime.fromisoformat(raw)
    except ValueError as exc:
        raise ValueError(f"{field_name} is not a valid ISO-8601 timestamp: {value!r}") from exc
    if parsed.tzinfo is None:
        raise ValueError(f"{field_name} must include a timezone offset or Z: {value!r}")
    return parsed.astimezone(timezone.utc)


def _clean_optional_metadata(value: str | None) -> str | None:
    if value is None:
        return None
    stripped = value.strip()
    return stripped if stripped else None


def _is_non_placeholder(value: Any) -> bool:
    return isinstance(value, str) and value.strip().lower() not in PLACEHOLDER_VALUES


def _is_non_negative_int(value: Any) -> bool:
    # bool is a subclass of int in Python; reject booleans explicitly.
    return isinstance(value, int) and not isinstance(value, bool) and value >= 0


def _engine_matches_provider(engine: str, spec: ProviderSpec) -> list[str]:
    errors: list[str] = []
    lowered = engine.strip().lower()
    if not lowered or lowered in PLACEHOLDER_VALUES:
        return [f"actualEngine is missing or a placeholder: {engine!r}"]
    for token in spec.forbidden_engine_tokens:
        if re.search(rf"(?<![a-z0-9]){re.escape(token)}(?![a-z0-9])", lowered):
            errors.append(
                f"actualEngine {engine!r} contains disallowed stand-in or mismatched engine token {token!r} "
                f"for provider {spec.provider!r}"
            )
    if not any(lowered.startswith(prefix) for prefix in spec.allowed_engine_prefixes):
        allowed = ", ".join(repr(p) for p in spec.allowed_engine_prefixes)
        errors.append(
            f"actualEngine {engine!r} does not match expected engine for provider {spec.provider!r} "
            f"(expected prefix in {allowed})"
        )
    return errors


def _classify_case(test_name: str, spec: ProviderSpec) -> str:
    if any(f".{cls}." in test_name or test_name.startswith(f"{cls}.") for cls in spec.stand_in_classes):
        return "stand-in"
    if any(f".{cls}." in test_name or test_name.startswith(f"{cls}.") for cls in spec.live_classes):
        return "live"
    if _matches_sentinel(test_name, spec.live_sentinel):
        return "live"
    return "stand-in" if spec.stand_in_classes else "live"


def _matches_sentinel(test_name: str, sentinel: str) -> bool:
    return test_name == sentinel or test_name.endswith(f".{sentinel}") or f".{sentinel}(" in test_name


def parse_trx(trx_path: Path) -> tuple[list[TrxCase], str]:
    """Return parsed UnitTestResult records and the raw TRX XML text."""
    if not trx_path.is_file():
        raise EvidenceError(f"No TRX exists at {trx_path}; live evidence cannot be classified.")
    raw_text = trx_path.read_text(encoding="utf-8")
    try:
        root = ET.fromstring(raw_text)
    except ET.ParseError as exc:
        raise EvidenceError(f"{trx_path} is not parseable TRX XML: {exc}") from exc

    cases: list[TrxCase] = []
    for node in root.iter():
        if _local_name(node.tag) != "UnitTestResult":
            continue
        name = node.attrib.get("testName", "").strip()
        outcome = node.attrib.get("outcome", "Unknown").strip() or "Unknown"
        if outcome not in ALLOWED_OUTCOMES:
            outcome = "Unknown"
        output_text = " ".join(chunk.strip() for chunk in node.itertext() if chunk.strip())
        cases.append(TrxCase(name=name, outcome=outcome, output_text=output_text))
    return cases, raw_text


def missing_credentials(spec: ProviderSpec, env: dict[str, str] | os._Environ[str]) -> list[str]:
    """Return the provider's required credential env vars that are unset or blank."""
    return [var for var in spec.credential_vars if not env.get(var, "").strip()]


def build_artifact(
    spec: ProviderSpec,
    trx_path: Path,
    *,
    commit: str,
    env: dict[str, str] | os._Environ[str],
    run_url: str | None = None,
    actual_engine: str | None = None,
    engine_version: str | None = None,
    region_or_sku: str | None = None,
    fixture_revision: str | None = None,
    auth_mode: str | None = None,
    observed_at: datetime | None = None,
    ttl_days: int = 7,
) -> dict[str, Any]:
    """Build an attested warehouse live evidence artifact from a TRX and environment."""
    commit_normalized = commit.strip().lower()
    if not SHA40_RE.match(commit_normalized):
        raise EvidenceError(f"commit must be a 40-character hex SHA, got {commit!r}")
    if ttl_days < 1:
        raise EvidenceError(f"ttl-days must be >= 1, got {ttl_days}")

    trx_cases, raw_trx = parse_trx(trx_path)
    missing = missing_credentials(spec, env)

    classified_cases: list[dict[str, str]] = []
    live_cases: list[TrxCase] = []
    stand_in_cases: list[TrxCase] = []

    for case in trx_cases:
        classification = _classify_case(case.name, spec)
        classified_cases.append(
            {
                "name": case.name,
                "outcome": case.outcome,
                "classification": classification,
            }
        )
        if classification == "live":
            live_cases.append(case)
        else:
            stand_in_cases.append(case)

    sentinel_matches = [case for case in live_cases if _matches_sentinel(case.name, spec.live_sentinel)]
    if not sentinel_matches:
        raise EvidenceError(f"Live sentinel {spec.live_sentinel} was not discovered in {trx_path}.")
    if len(sentinel_matches) > 1:
        raise EvidenceError(
            f"Live sentinel {spec.live_sentinel} matched multiple results in {trx_path}: "
            f"{[c.name for c in sentinel_matches]}"
        )
    sentinel = sentinel_matches[0]

    if missing:
        if sentinel.outcome != "NotExecuted":
            raise EvidenceError(
                f"Live sentinel {spec.live_sentinel} ran or passed ({sentinel.outcome}) "
                f"despite missing credentials: {', '.join(missing)}"
            )
        has_marker = (
            MISSING_CREDENTIAL_MARKER in sentinel.output_text
            or (not sentinel.output_text and MISSING_CREDENTIAL_MARKER in raw_trx)
        )
        if not has_marker:
            raise EvidenceError(
                f"Credential-absent skip for {spec.live_sentinel} did not emit the "
                f"{MISSING_CREDENTIAL_MARKER!r} marker."
            )
        evidence_status = "not-configured"
        resolved_engine = "none"
    else:
        if sentinel.outcome != "Passed":
            raise EvidenceError(
                f"Configured live sentinel {spec.live_sentinel} did not pass against "
                f"{spec.expected_engine} (outcome={sentinel.outcome})."
            )
        evidence_status = "real-warehouse"
        resolved_engine = _clean_optional_metadata(actual_engine) or spec.expected_engine

    live_passed = sum(1 for c in live_cases if c.outcome == "Passed")
    live_failed = sum(1 for c in live_cases if c.outcome == "Failed")
    live_skipped = sum(1 for c in live_cases if c.outcome == "NotExecuted")
    executed_live_cases = 0 if missing else sum(
        1 for c in live_cases if c.outcome in ("Passed", "Failed")
    )
    if missing and any(c.outcome in ("Passed", "Failed") for c in live_cases):
        raise EvidenceError(
            f"One or more live cases executed despite missing credentials: {', '.join(missing)}"
        )

    stand_in_passed = sum(1 for c in stand_in_cases if c.outcome == "Passed")
    stand_in_failed = sum(1 for c in stand_in_cases if c.outcome == "Failed")
    stand_in_skipped = sum(1 for c in stand_in_cases if c.outcome == "NotExecuted")

    observed = (observed_at or datetime.now(timezone.utc)).astimezone(timezone.utc)
    expires = observed + timedelta(days=ttl_days)

    return {
        "contract": CONTRACT,
        "provider": spec.provider,
        "project": spec.project,
        "evidenceStatus": evidence_status,
        "expectedEngine": spec.expected_engine,
        "actualEngine": resolved_engine,
        "engineVersion": _clean_optional_metadata(engine_version),
        "regionOrSku": _clean_optional_metadata(region_or_sku),
        "fixtureRevision": _clean_optional_metadata(fixture_revision),
        "authMode": _clean_optional_metadata(auth_mode),
        "standInEvidence": spec.stand_in_evidence,
        "standInUsed": False,
        "liveSentinel": spec.live_sentinel,
        "missingCredentials": missing,
        "commit": commit_normalized,
        "runUrl": _clean_optional_metadata(run_url),
        "observedAt": _format_utc(observed),
        "expiresAt": _format_utc(expires),
        "executedLiveCases": executed_live_cases,
        "counts": {
            "passed": live_passed,
            "failed": live_failed,
            "skipped": live_skipped,
            "total": len(live_cases),
            "standInPassed": stand_in_passed,
            "standInFailed": stand_in_failed,
            "standInSkipped": stand_in_skipped,
        },
        "cases": classified_cases,
    }


def validate_artifact(
    artifact: Any,
    *,
    expected_provider: str | None = None,
    expected_engine: str | None = None,
    expected_commit: str | None = None,
    max_age_days: int = 7,
    now: datetime | None = None,
) -> list[str]:
    """Validate an artifact as fail-closed live warehouse evidence.

    Returns an empty list when the artifact is valid real-warehouse proof, or a
    non-empty list of human-readable rejection reasons.
    """
    errors: list[str] = []
    if not isinstance(artifact, dict):
        return ["artifact root must be a JSON object"]

    if max_age_days < 0:
        return [f"max-age-days must be >= 0, got {max_age_days}"]

    missing_fields = [field for field in REQUIRED_TOP_LEVEL_FIELDS if field not in artifact]
    if missing_fields:
        errors.append(f"missing required fields: {', '.join(missing_fields)}")

    unknown_fields = sorted(set(artifact.keys()) - set(REQUIRED_TOP_LEVEL_FIELDS))
    if unknown_fields:
        errors.append(f"unexpected fields not allowed by schema: {', '.join(unknown_fields)}")

    if artifact.get("contract") != CONTRACT:
        errors.append(f"contract must be {CONTRACT!r}, got {artifact.get('contract')!r}")

    provider = artifact.get("provider")
    spec = PROVIDERS.get(provider) if isinstance(provider, str) else None
    if spec is None:
        errors.append(f"unknown provider {provider!r}; expected one of {sorted(PROVIDERS)}")
    elif expected_provider is not None and provider != expected_provider:
        errors.append(f"provider {provider!r} does not match expected provider {expected_provider!r}")

    status = artifact.get("evidenceStatus")
    if status not in ALLOWED_STATUSES:
        errors.append(f"invalid evidenceStatus {status!r}")
    elif status != "real-warehouse":
        errors.append(
            f"evidenceStatus is {status!r}; capability/GA validation requires 'real-warehouse' live evidence"
        )

    if artifact.get("standInUsed") is not False:
        errors.append(f"standInUsed must be false for live evidence, got {artifact.get('standInUsed')!r}")

    missing_creds = artifact.get("missingCredentials")
    if not isinstance(missing_creds, list):
        errors.append("missingCredentials must be an array of strings")
    elif missing_creds:
        errors.append(
            f"artifact reports missing credentials and cannot count as live proof: {', '.join(map(str, missing_creds))}"
        )

    if spec is not None:
        if artifact.get("project") != spec.project:
            errors.append(f"project {artifact.get('project')!r} does not match {spec.project!r}")
        if artifact.get("expectedEngine") != spec.expected_engine:
            errors.append(
                f"expectedEngine {artifact.get('expectedEngine')!r} does not match {spec.expected_engine!r}"
            )
        if artifact.get("liveSentinel") != spec.live_sentinel:
            errors.append(
                f"liveSentinel {artifact.get('liveSentinel')!r} does not match canonical sentinel {spec.live_sentinel!r}"
            )
        actual_engine = artifact.get("actualEngine")
        if not isinstance(actual_engine, str):
            errors.append("actualEngine must be a non-empty string")
        else:
            errors.extend(_engine_matches_provider(actual_engine, spec))
            if expected_engine and expected_engine.strip().lower() not in actual_engine.strip().lower():
                errors.append(
                    f"actualEngine {actual_engine!r} does not match expected engine {expected_engine!r}"
                )

    for meta_field in ("engineVersion", "regionOrSku", "fixtureRevision", "authMode"):
        value = artifact.get(meta_field)
        if not _is_non_placeholder(value):
            errors.append(f"{meta_field} is missing, empty, or a placeholder: {value!r}")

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

    current_time = (now or datetime.now(timezone.utc)).astimezone(timezone.utc)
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
        if observed_dt > current_time + CLOCK_SKEW_TOLERANCE:
            errors.append(
                f"observedAt {_format_utc(observed_dt)} is in the future relative to {_format_utc(current_time)}"
            )
        age = current_time - observed_dt
        if age > timedelta(days=max_age_days):
            errors.append(
                f"artifact is stale: observedAt {_format_utc(observed_dt)} is {age.days}d old "
                f"(max {max_age_days}d)"
            )
    if expires_dt is not None:
        if observed_dt is not None and expires_dt <= observed_dt:
            errors.append(
                f"expiresAt {_format_utc(expires_dt)} must be after observedAt {_format_utc(observed_dt)}"
            )
        if current_time >= expires_dt:
            errors.append(
                f"artifact is expired: expiresAt {_format_utc(expires_dt)} <= now {_format_utc(current_time)}"
            )

    counts = artifact.get("counts")
    counts_valid = False
    if not isinstance(counts, dict):
        errors.append("counts must be an object")
    else:
        missing_count_fields = [field for field in REQUIRED_COUNT_FIELDS if field not in counts]
        unknown_count_fields = sorted(set(counts.keys()) - set(REQUIRED_COUNT_FIELDS))
        if missing_count_fields:
            errors.append(f"counts missing fields: {', '.join(missing_count_fields)}")
        if unknown_count_fields:
            errors.append(f"counts contains unexpected fields: {', '.join(unknown_count_fields)}")
        if not missing_count_fields and all(_is_non_negative_int(counts[f]) for f in REQUIRED_COUNT_FIELDS):
            counts_valid = True
            if counts["total"] != counts["passed"] + counts["failed"] + counts["skipped"]:
                errors.append(
                    f"counts.total ({counts['total']}) must equal passed + failed + skipped "
                    f"({counts['passed'] + counts['failed'] + counts['skipped']})"
                )
            if counts["failed"] > 0:
                errors.append(f"counts.failed is {counts['failed']}; failing live cases cannot pass validation")
            if counts["passed"] < 1:
                errors.append("counts.passed is 0; at least one live case must pass")
        else:
            errors.append("all counts fields must be non-negative integers")

    executed_live = artifact.get("executedLiveCases")
    if not _is_non_negative_int(executed_live):
        errors.append(f"executedLiveCases must be a non-negative integer, got {executed_live!r}")
    else:
        if executed_live < 1:
            errors.append("executedLiveCases is 0; zero-execution artifacts cannot pass validation")
        if counts_valid and executed_live != counts["passed"] + counts["failed"]:
            errors.append(
                f"executedLiveCases ({executed_live}) must equal counts.passed + counts.failed "
                f"({counts['passed'] + counts['failed']})"
            )

    cases = artifact.get("cases")
    if not isinstance(cases, list):
        errors.append("cases must be an array")
    else:
        live_case_entries: list[dict[str, Any]] = []
        stand_in_case_entries: list[dict[str, Any]] = []
        for idx, entry in enumerate(cases):
            if not isinstance(entry, dict):
                errors.append(f"cases[{idx}] must be an object")
                continue
            name = entry.get("name")
            outcome = entry.get("outcome")
            classification = entry.get("classification")
            if not isinstance(name, str) or not name.strip():
                errors.append(f"cases[{idx}].name must be a non-empty string")
                continue
            if outcome not in ALLOWED_OUTCOMES:
                errors.append(f"cases[{idx}].outcome {outcome!r} is invalid")
            if classification not in ALLOWED_CLASSIFICATIONS:
                errors.append(f"cases[{idx}].classification {classification!r} is invalid")
                continue
            if spec is not None:
                expected_class = _classify_case(name, spec)
                if classification == "live" and expected_class == "stand-in":
                    errors.append(
                        f"stand-in case {name!r} cannot be classified as live evidence for provider {spec.provider!r}"
                    )
            if classification == "live":
                live_case_entries.append(entry)
            else:
                stand_in_case_entries.append(entry)

        if not live_case_entries:
            errors.append("cases contains no live test cases")

        if counts_valid:
            live_passed = sum(1 for e in live_case_entries if e.get("outcome") == "Passed")
            live_failed = sum(1 for e in live_case_entries if e.get("outcome") == "Failed")
            live_skipped = sum(1 for e in live_case_entries if e.get("outcome") == "NotExecuted")
            if (
                live_passed != counts["passed"]
                or live_failed != counts["failed"]
                or live_skipped != counts["skipped"]
                or len(live_case_entries) != counts["total"]
            ):
                errors.append(
                    "counts do not match live entries in cases "
                    f"(counts={counts['passed']}/{counts['failed']}/{counts['skipped']}/{counts['total']}, "
                    f"cases={live_passed}/{live_failed}/{live_skipped}/{len(live_case_entries)})"
                )
            si_passed = sum(1 for e in stand_in_case_entries if e.get("outcome") == "Passed")
            si_failed = sum(1 for e in stand_in_case_entries if e.get("outcome") == "Failed")
            si_skipped = sum(1 for e in stand_in_case_entries if e.get("outcome") == "NotExecuted")
            if (
                si_passed != counts["standInPassed"]
                or si_failed != counts["standInFailed"]
                or si_skipped != counts["standInSkipped"]
            ):
                errors.append(
                    "stand-in counts do not match stand-in entries in cases "
                    f"(counts={counts['standInPassed']}/{counts['standInFailed']}/{counts['standInSkipped']}, "
                    f"cases={si_passed}/{si_failed}/{si_skipped})"
                )

        if spec is not None:
            sentinel_entries = [
                e for e in live_case_entries if _matches_sentinel(str(e.get("name", "")), spec.live_sentinel)
            ]
            if not sentinel_entries:
                errors.append(f"live sentinel {spec.live_sentinel!r} is missing from live cases")
            elif any(e.get("outcome") != "Passed" for e in sentinel_entries):
                errors.append(
                    f"live sentinel {spec.live_sentinel!r} did not pass "
                    f"(outcomes={[e.get('outcome') for e in sentinel_entries]})"
                )

    return errors


def render_step_summary(artifact: dict[str, Any]) -> str:
    """Render concise GitHub step-summary markdown for an emitted artifact."""
    counts = artifact["counts"]
    lines = [
        f"### {artifact['project']}",
        f"- Passed (live): {counts['passed']}",
        f"- Failed (live): {counts['failed']}",
        f"- Skipped (live): {counts['skipped']}",
    ]
    if counts["standInPassed"] or counts["standInFailed"] or counts["standInSkipped"]:
        lines.append(
            f"- Stand-in (non-live): {counts['standInPassed']} passed, "
            f"{counts['standInFailed']} failed, {counts['standInSkipped']} skipped"
        )
    if counts["skipped"] > 0 and artifact["missingCredentials"]:
        lines.append(
            "- Note: one or more live cases skipped — live credentials for this provider are not configured as repository secrets."
        )
    lines.extend(
        [
            "#### Evidence classification",
            f"- Live status: {artifact['evidenceStatus']}",
            f"- Executed live cases: {artifact['executedLiveCases']}",
            f"- Actual live engine: {artifact['actualEngine']}",
            f"- Engine version: {artifact['engineVersion'] or 'unset'}",
            f"- Region/SKU: {artifact['regionOrSku'] or 'unset'}",
            f"- Fixture revision: {artifact['fixtureRevision'] or 'unset'}",
            f"- Auth mode: {artifact['authMode'] or 'unset'}",
            f"- Stand-in evidence: {artifact['standInEvidence']}",
            f"- Live sentinel: {artifact['liveSentinel']}",
            f"- Observed at: {artifact['observedAt']}",
            f"- Expires at: {artifact['expiresAt']}",
        ]
    )
    return "\n".join(lines) + "\n"


def _write_github_output(path: Path, values: dict[str, str]) -> None:
    with path.open("a", encoding="utf-8") as handle:
        for key, value in values.items():
            handle.write(f"{key}={value}\n")


def _cmd_emit(args: argparse.Namespace) -> int:
    spec = PROVIDERS[args.provider]
    observed_at: datetime | None = None
    if args.observed_at:
        try:
            observed_at = parse_timestamp(args.observed_at, "--observed-at")
        except ValueError as exc:
            print(f"error: {exc}", file=sys.stderr)
            return 2

    try:
        artifact = build_artifact(
            spec,
            Path(args.trx),
            commit=args.commit,
            env=os.environ,
            run_url=args.run_url,
            actual_engine=args.actual_engine,
            engine_version=args.engine_version,
            region_or_sku=args.region_or_sku,
            fixture_revision=args.fixture_revision,
            auth_mode=args.auth_mode,
            observed_at=observed_at,
            ttl_days=args.ttl_days,
        )
    except EvidenceError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    output_path = Path(args.output)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(json.dumps(artifact, indent=2) + "\n", encoding="utf-8")

    summary = render_step_summary(artifact)
    if args.summary_out:
        summary_path = Path(args.summary_out)
        with summary_path.open("a", encoding="utf-8") as handle:
            handle.write(summary)

    if args.github_output:
        _write_github_output(
            Path(args.github_output),
            {
                "evidence_status": artifact["evidenceStatus"],
                "executed_live_cases": str(artifact["executedLiveCases"]),
                "artifact_path": str(output_path),
            },
        )

    print(
        f"{spec.project}: {artifact['evidenceStatus']}, "
        f"executedLiveCases={artifact['executedLiveCases']}, "
        f"actualEngine={artifact['actualEngine']}, artifact={output_path}"
    )
    return 0


def _cmd_validate(args: argparse.Namespace) -> int:
    artifact_path = Path(args.artifact)
    if not artifact_path.is_file():
        errors = [f"artifact file does not exist: {artifact_path}"]
    else:
        try:
            payload = json.loads(artifact_path.read_text(encoding="utf-8"))
        except json.JSONDecodeError as exc:
            errors = [f"artifact is not valid JSON: {exc}"]
        else:
            now: datetime | None = None
            if args.now:
                try:
                    now = parse_timestamp(args.now, "--now")
                except ValueError as exc:
                    print(f"error: {exc}", file=sys.stderr)
                    return 2
            errors = validate_artifact(
                payload,
                expected_provider=args.expected_provider,
                expected_engine=args.expected_engine,
                expected_commit=args.expected_commit,
                max_age_days=args.max_age_days,
                now=now,
            )

    if args.format == "json":
        print(json.dumps({"valid": not errors, "errors": errors}, indent=2))
    elif errors:
        print(f"INVALID warehouse live evidence: {artifact_path}", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
    else:
        print(f"VALID warehouse live evidence: {artifact_path}")
    return 1 if errors else 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    subparsers = parser.add_subparsers(dest="command", required=True)

    emit_parser = subparsers.add_parser("emit", help="Emit an attested evidence artifact from a TRX")
    emit_parser.add_argument("--provider", choices=sorted(PROVIDERS), required=True)
    emit_parser.add_argument("--trx", required=True)
    emit_parser.add_argument("--output", required=True)
    emit_parser.add_argument("--commit", required=True)
    emit_parser.add_argument("--run-url", default="")
    emit_parser.add_argument("--actual-engine", default="")
    emit_parser.add_argument("--engine-version", default="")
    emit_parser.add_argument("--region-or-sku", default="")
    emit_parser.add_argument("--fixture-revision", default="")
    emit_parser.add_argument("--auth-mode", default="")
    emit_parser.add_argument("--ttl-days", type=int, default=7)
    emit_parser.add_argument("--observed-at", default="")
    emit_parser.add_argument("--summary-out", default="")
    emit_parser.add_argument("--github-output", default="")
    emit_parser.set_defaults(func=_cmd_emit)

    val_parser = subparsers.add_parser("validate", help="Validate an attested live evidence artifact")
    val_parser.add_argument("--artifact", required=True)
    val_parser.add_argument("--expected-provider", choices=sorted(PROVIDERS), default=None)
    val_parser.add_argument("--expected-engine", default=None)
    val_parser.add_argument("--expected-commit", default=None)
    val_parser.add_argument("--max-age-days", type=int, default=7)
    val_parser.add_argument("--now", default="")
    val_parser.add_argument("--format", choices=("text", "json"), default="text")
    val_parser.set_defaults(func=_cmd_validate)

    args = parser.parse_args(argv)
    return int(args.func(args))


if __name__ == "__main__":
    sys.exit(main())
