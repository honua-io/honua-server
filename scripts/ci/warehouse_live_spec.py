#!/usr/bin/env python3
"""Shared specifications, constants, and TRX helpers for warehouse live attestations."""

from __future__ import annotations

import os
import re
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

CONTRACT = "honua.warehouse-live-evidence/v1"
MISSING_CREDENTIAL_MARKER = "missing-credential:"
SHA40_RE = re.compile(r"^[0-9a-f]{40}$")
ALLOWED_OUTCOMES = frozenset(
    {"Passed", "Failed", "NotExecuted", "Inconclusive", "Timeout", "Error", "Aborted", "Unknown"}
)
ALLOWED_STATUSES = frozenset({"real-warehouse", "not-configured"})
ALLOWED_CLASSIFICATIONS = frozenset({"live", "stand-in"})
PLACEHOLDER_VALUES = frozenset(
    {"", "none", "unknown", "n/a", "na", "tbd", "todo", "unset", "null", "placeholder"}
)
COMMON_FORBIDDEN_ENGINE_TOKENS = (
    "postgis", "postgres", "postgresql", "sqlite", "duckdb",
    "mock", "stand-in", "standin", "emulator", "localstack", "none",
)
CLOCK_SKEW_TOLERANCE = timedelta(minutes=5)

REQUIRED_TOP_LEVEL_FIELDS = (
    "contract", "provider", "project", "evidenceStatus", "expectedEngine", "actualEngine",
    "engineVersion", "regionOrSku", "fixtureRevision", "authMode", "standInEvidence",
    "standInUsed", "liveSentinel", "missingCredentials", "commit", "runUrl", "observedAt",
    "expiresAt", "executedLiveCases", "counts", "cases",
)
REQUIRED_COUNT_FIELDS = (
    "passed", "failed", "skipped", "total", "standInPassed", "standInFailed", "standInSkipped",
)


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


def format_utc(dt: datetime) -> str:
    return dt.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def parse_timestamp(value: Any, field_name: str) -> datetime:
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


def clean_optional_metadata(value: str | None) -> str | None:
    if value is None:
        return None
    stripped = value.strip()
    return stripped if stripped else None


def is_non_placeholder(value: Any) -> bool:
    return isinstance(value, str) and value.strip().lower() not in PLACEHOLDER_VALUES


def is_non_negative_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool) and value >= 0


def matches_sentinel(test_name: str, sentinel: str) -> bool:
    return test_name == sentinel or test_name.endswith(f".{sentinel}") or f".{sentinel}(" in test_name


def classify_case(test_name: str, spec: ProviderSpec) -> str:
    if any(f".{cls}." in test_name or test_name.startswith(f"{cls}.") for cls in spec.stand_in_classes):
        return "stand-in"
    if any(f".{cls}." in test_name or test_name.startswith(f"{cls}.") for cls in spec.live_classes):
        return "live"
    if matches_sentinel(test_name, spec.live_sentinel):
        return "live"
    return "stand-in" if spec.stand_in_classes else "live"


def engine_matches_provider(engine: str, spec: ProviderSpec) -> list[str]:
    lowered = engine.strip().lower()
    if not lowered or lowered in PLACEHOLDER_VALUES:
        return [f"actualEngine is missing or a placeholder: {engine!r}"]
    errors = [
        f"actualEngine {engine!r} contains disallowed stand-in or mismatched engine token {token!r} "
        f"for provider {spec.provider!r}"
        for token in spec.forbidden_engine_tokens
        if re.search(rf"(?<![a-z0-9]){re.escape(token)}(?![a-z0-9])", lowered)
    ]
    if not any(lowered.startswith(prefix) for prefix in spec.allowed_engine_prefixes):
        allowed = ", ".join(repr(p) for p in spec.allowed_engine_prefixes)
        errors.append(
            f"actualEngine {engine!r} does not match expected engine for provider {spec.provider!r} "
            f"(expected prefix in {allowed})"
        )
    return errors


def parse_trx(trx_path: Path) -> tuple[list[TrxCase], str]:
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
    return [var for var in spec.credential_vars if not env.get(var, "").strip()]
