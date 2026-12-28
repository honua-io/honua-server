"""Contract schema, provenance validation, and template helpers for 3D scene SLO evidence."""
from __future__ import annotations

import hashlib
import math
import re
from datetime import datetime
from pathlib import Path
from typing import Any

CONTRACT_SCHEMA = "honua.scene-slo-scenarios/v1"
OBSERVATIONS_SCHEMA = "honua.scene-slo-observations/v1"
EVIDENCE_SCHEMA = "honua.scene-slo-evidence/v1"
DEFAULT_CONTRACT = Path("eng/telemetry/scene-slo-scenarios.v1.json")
DEFAULT_METRIC_CONTRACT = Path("eng/telemetry/metric-name-contract.v1.json")

REQUIRED_SCENARIO_IDS = (
    "existing_tileset_import",
    "feature_to_3d_tiles",
    "point_cloud_publish",
    "model_tiling",
    "public_protected_first_render",
    "deep_nested_traversal",
    "quantized_mesh_terrain",
)

# Measurement key, profile budget key, and comparison operator for each SLO dimension.
BUDGET_RULES: tuple[tuple[str, str, str], ...] = (
    ("p50LatencyMs", "maxP50LatencyMs", "<="),
    ("p95LatencyMs", "maxP95LatencyMs", "<="),
    ("p99LatencyMs", "maxP99LatencyMs", "<="),
    ("firstByteMs", "maxFirstByteMs", "<="),
    ("firstRenderMs", "maxFirstRenderMs", "<="),
    ("throughput", "minThroughput", ">="),
    ("peakMemoryBytes", "maxMemoryBytes", "<="),
    ("peakScratchBytes", "maxScratchBytes", "<="),
    ("readAmplificationRatio", "maxReadAmplificationRatio", "<="),
    ("cacheHitRatio", "minCacheHitRatio", ">="),
    ("errorRate", "maxErrorRate", "<="),
    ("teardownSeconds", "maxTeardownSeconds", "<="),
)

HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
SHA256_RE = re.compile(r"^(?:sha256:)?[0-9a-f]{64}$")


def sha256_hex(payload: bytes) -> str:
    return hashlib.sha256(payload).hexdigest()


def parse_utc(value: Any, field: str) -> datetime:
    if not isinstance(value, str) or not value.endswith("Z"):
        raise ValueError(f"{field} must be an ISO-8601 UTC timestamp ending in 'Z'.")
    try:
        return datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise ValueError(f"{field} is not a valid ISO-8601 UTC timestamp: {value!r}") from exc


def is_finite_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def _known_metric_series(metric_contract: dict[str, Any] | None) -> set[str] | None:
    if metric_contract is None:
        return None
    return {
        series
        for entry in metric_contract.get("instruments", [])
        for series in entry.get("series", [])
    }


def _validate_corpus(sid: str, corpus: Any, repo_root: Path | None) -> list[str]:
    if not isinstance(corpus, dict) or not corpus.get("id") or corpus.get("deterministic") is not True:
        return [f"Scenario '{sid}' must declare a deterministic corpus with a non-empty id."]
    fixtures = corpus.get("fixtures")
    if not isinstance(fixtures, list) or not fixtures:
        return [f"Scenario '{sid}' corpus must list at least one checked-in fixture path."]
    if repo_root is None:
        return []
    return [
        f"Scenario '{sid}' fixture path does not exist: {fixture!r}."
        for fixture in fixtures
        if not isinstance(fixture, str) or not (repo_root / fixture).is_file()
    ]


def _validate_profile_budgets(sid: str, profile: str, profile_budgets: Any) -> list[str]:
    if not isinstance(profile_budgets, dict):
        return [f"Scenario '{sid}' is missing budgets for profile '{profile}'."]
    errors: list[str] = []
    for _, budget_key, _ in BUDGET_RULES:
        val = profile_budgets.get(budget_key)
        if not is_finite_number(val) or val < 0:
            errors.append(f"Scenario '{sid}' profile '{profile}' budget '{budget_key}' must be a non-negative finite number.")
        elif budget_key in ("minCacheHitRatio", "maxErrorRate") and val > 1.0:
            errors.append(f"Scenario '{sid}' profile '{profile}' budget '{budget_key}' must be <= 1.0.")
    return errors


def _validate_scenario_definition(
    scenario: dict[str, Any],
    required_profiles: list[str],
    context: tuple[Path | None, set[str] | None],
) -> list[str]:
    repo_root, known_series = context
    sid = scenario["id"]
    errors = _validate_corpus(sid, scenario.get("corpus"), repo_root)

    metrics = scenario.get("metrics")
    if not isinstance(metrics, list) or not metrics:
        errors.append(f"Scenario '{sid}' must reference at least one canonical metric series.")
    elif known_series is not None:
        errors.extend(
            f"Scenario '{sid}' references metric '{series}' absent from metric-name-contract.v1.json."
            for series in metrics
            if series not in known_series
        )

    budgets = scenario.get("budgets")
    if not isinstance(budgets, dict):
        return errors + [f"Scenario '{sid}' is missing 'budgets'."]
    for profile in required_profiles:
        errors.extend(_validate_profile_budgets(sid, profile, budgets.get(profile)))
    return errors


def _validate_scenarios(
    scenarios: Any,
    required_profiles: list[str],
    context: tuple[Path | None, set[str] | None],
) -> list[str]:
    if not isinstance(scenarios, list):
        return ["Contract is missing 'scenarios' list."]
    errors: list[str] = []
    seen_ids: list[str] = []
    for scenario in scenarios:
        sid = scenario.get("id")
        if not isinstance(sid, str) or not sid:
            errors.append("Scenario is missing a non-empty string 'id'.")
            continue
        seen_ids.append(sid)
        errors.extend(_validate_scenario_definition(scenario, required_profiles, context))
    if len(seen_ids) != len(set(seen_ids)):
        errors.append("Contract declares duplicate scenario IDs.")
    missing_ids = [sid for sid in REQUIRED_SCENARIO_IDS if sid not in seen_ids]
    if missing_ids:
        errors.append(f"Contract is missing required scenario(s): {missing_ids}.")
    return errors


def validate_contract(
    contract: dict[str, Any],
    repo_root: Path | None = None,
    metric_contract: dict[str, Any] | None = None,
) -> list[str]:
    errors: list[str] = []
    if contract.get("schema") != CONTRACT_SCHEMA:
        errors.append(f"Unexpected contract schema {contract.get('schema')!r}; expected {CONTRACT_SCHEMA!r}.")
    policy = contract.get("evidencePolicy")
    if not isinstance(policy, dict):
        return errors + ["Contract is missing 'evidencePolicy'."]

    required_profiles = policy.get("requiredProfiles", [])
    if set(required_profiles) != {"local", "s3"}:
        errors.append(f"requiredProfiles must be ['local', 's3'], got {required_profiles!r}.")
    profiles = contract.get("profiles", {})
    errors.extend(
        f"Profile '{profile}' is missing from contract.profiles."
        for profile in required_profiles
        if profile not in profiles
    )
    context = (repo_root, _known_metric_series(metric_contract))
    errors.extend(_validate_scenarios(contract.get("scenarios"), required_profiles, context))
    return errors


def validate_provenance(provenance: Any, contract: dict[str, Any]) -> list[str]:
    if not isinstance(provenance, dict):
        return ["Observations must declare a 'provenance' object."]
    policy = contract["evidencePolicy"]
    errors = [
        f"Provenance field '{field}' must be a non-empty string."
        for field in policy["requiredProvenanceFields"]
        if not isinstance(provenance.get(field), str) or not provenance.get(field, "").strip()
    ]
    if isinstance(provenance.get("serverRevision"), str) and not HEX40_RE.fullmatch(provenance["serverRevision"]):
        errors.append("Provenance 'serverRevision' must be a 40-character lowercase git commit SHA.")
    if isinstance(provenance.get("corpusDigest"), str) and not SHA256_RE.fullmatch(provenance["corpusDigest"]):
        errors.append("Provenance 'corpusDigest' must be a 64-character lowercase SHA-256 hex digest.")
    if provenance.get("profile") not in policy["requiredProfiles"]:
        errors.append(f"Provenance 'profile' must be one of {policy['requiredProfiles']}; got {provenance.get('profile')!r}.")
    if provenance.get("topology") not in policy["allowedTopologies"]:
        errors.append(f"Provenance 'topology' must be one of {policy['allowedTopologies']}; got {provenance.get('topology')!r}.")
    try:
        if parse_utc(provenance.get("endedAt"), "provenance.endedAt") <= parse_utc(provenance.get("startedAt"), "provenance.startedAt"):
            errors.append("Provenance 'endedAt' must be strictly after 'startedAt'.")
    except ValueError as exc:
        errors.append(str(exc))
    return errors


def build_template(contract: dict[str, Any], profile: str, topology: str) -> dict[str, Any]:
    if profile not in contract["evidencePolicy"]["requiredProfiles"]:
        raise ValueError(f"Unsupported profile {profile!r}.")
    if topology not in contract["evidencePolicy"]["allowedTopologies"]:
        raise ValueError(f"Unsupported topology {topology!r}.")
    return {
        "schema": OBSERVATIONS_SCHEMA,
        "provenance": {
            "serverRevision": "0000000000000000000000000000000000000000",
            "serverImageDigest": "sha256:replace-with-immutable-digest",
            "clientRevision": "replace-with-client-revision",
            "corpusDigest": "0000000000000000000000000000000000000000000000000000000000000000",
            "profile": profile,
            "topology": topology,
            "startedAt": "2026-01-01T00:00:00Z",
            "endedAt": "2026-01-01T00:10:00Z",
        },
        "scenarios": [
            {
                "id": scenario["id"],
                "corpusId": scenario["corpus"]["id"],
                "measurements": {metric_key: None for metric_key, _, _ in BUDGET_RULES},
            }
            for scenario in contract["scenarios"]
        ],
    }
