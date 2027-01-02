#!/usr/bin/env python3
"""Aggregate capability evidence into docs/gis/data/capability-matrix.v1.json.

Builds on the shared canonical capability projection
(``docs/gis/data/capability-projection.v1.json``) and attaches live verification
evidence from:
  * ``docs/gis/data/feature-catalog.json`` (route counts, proving & security tests, maturity)
  * ``docs/cite-status.md`` (OGC CITE suite pass rates)
  * ``docs/gis/data/geoservices-rest-parity.json`` (GeoServices parity statuses)
  * ``docs/gis/data/capability-keys.v1.json`` (crosswalks for assess/interop/geobench)
  * ``docs/gis/data/capability-no-surface-allowlist.v1.json`` (no-surface annotations)
  * ``docs/gis/data/compatibility-matrix.v1.json`` (client-interop lane freshness)

Evaluates per-capability GA certification across all governed axes and fails
closed under ``--validate-release`` whenever any required GA evidence cell is
missing, unknown, stale, or failing.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import re
import sys
from pathlib import Path
from typing import NamedTuple

REPO_ROOT = Path(__file__).resolve().parents[2]
EXPECTED_PAIRS_PATH = REPO_ROOT / "tests" / "baselines" / "client-compat" / "expected-pairs.json"
COMPATIBILITY_MATRIX = REPO_ROOT / "docs" / "gis" / "data" / "compatibility-matrix.v1.json"
CAPABILITY_PROJECTION = REPO_ROOT / "docs" / "gis" / "data" / "capability-projection.v1.json"
FRESHNESS_MAX_AGE_DAYS = 14
SCHEMA_VERSION = "1.3.0"
MIN_PROVING_TESTS = 5
MIN_SECURITY_TESTS = 1

SOURCE_ARTIFACTS = [
    "docs/gis/data/capability-projection.v1.json",
    "docs/gis/data/feature-catalog.json",
    "docs/cite-status.md",
    "docs/gis/data/geoservices-rest-parity.json",
    "docs/gis/data/capability-keys.v1.json",
    "docs/gis/data/capability-no-surface-allowlist.v1.json",
    "docs/gis/data/compatibility-matrix.v1.json",
]

NON_GA_STATUSES = frozenset({"internal", "planned", "deferred", "experimental", "preview", "partial"})
SUPPORTED_RELEASE_MATURITIES = frozenset({"ga", "live"})
INFRASTRUCTURE_OWNED_REASON_CODE = "infra-owned"
VALID_FRESHNESS_STATES = frozenset({"fresh", "stale", "unknown"})
VALID_GA_PARITY_VALUES = frozenset({"complete", "partial"})
FAILURE_STATUS_ORDER = ("missing", "unknown", "failing", "stale")

CAPABILITY_TO_CITE_SUITES: dict[str, list[str]] = {
    "serve.wms": ["WMS 1.3"],
    "serve.wmts": ["WMTS 1.0"],
    "serve.wcs": ["WCS 2.0"],
    "serve.wfs": ["WFS 1.0", "WFS 1.1", "WFS 2.0"],
    "serve.wps": ["WPS 2.0"],
    "serve.ogc-api-features": ["OGC API Features 1.0"],
    "serve.ogc-api-tiles": ["OGC API Tiles 1.0"],
    "serve.sensorthings": ["SensorThings API 1.0"],
}


class MatrixSources(NamedTuple):
    feature_catalog: dict
    cite_suites: dict[str, dict]
    parity: dict
    capability_keys: dict
    no_surface: dict
    interop_evidence: tuple[dict[tuple[str, str], dict], dt.datetime | None]
    projection: dict


class _BuildContext(NamedTuple):
    per_capability: dict[str, dict]
    parity_by_service: dict[str, dict]
    crosswalks: dict[str, dict]
    no_surface_by_capability: dict[str, dict]
    cite_suites: dict[str, dict]
    projection_by_key: dict[str, dict]


def load_json(path: Path) -> dict:
    with path.open(encoding="utf-8") as handle:
        return json.load(handle)


def parse_cite_status(path: Path) -> dict[str, dict]:
    text = path.read_text(encoding="utf-8")
    row_pattern = re.compile(
        r"^\|\s*([^|]+?)\s*\|\s*`?([^|`]+?)`?\s*\|\s*(\d+)\s*/\s*(\d+)\s*\|\s*([\d.]+)%\s*\|",
        re.MULTILINE,
    )
    suites: dict[str, dict] = {}
    for match in row_pattern.finditer(text):
        suite, profile, passed, total, pass_rate = match.groups()
        if suite in {"Suite", "---"}:
            continue
        suites[suite] = {
            "profile": profile.strip(),
            "passed": int(passed),
            "total": int(total),
            "passRate": float(pass_rate),
        }
    return suites


def load_interop_evidence(matrix_path: Path) -> tuple[dict[tuple[str, str], dict], dt.datetime | None]:
    if not matrix_path.exists():
        return {}, None
    matrix = load_json(matrix_path)
    cells: dict[tuple[str, str], dict] = {}
    sorted_cells = sorted(
        (cell for row in matrix["rows"] for cell in row["cells"].values()),
        key=lambda cell: not cell.get("cases"),
    )
    for cell in sorted_cells:
        for protocol in cell["protocols"]:
            cells[(cell["clientLane"], protocol)] = cell
    anchor = dt.datetime.fromisoformat(matrix["asOf"].replace("Z", "+00:00"))
    return cells, anchor


def interop_freshness(cell: dict | None, anchor: dt.datetime | None) -> dict:
    if cell is None or anchor is None:
        return {"state": "unknown", "ageDays": None, "runDate": None}
    run_date = dt.datetime.fromisoformat(cell["runDate"].replace("Z", "+00:00"))
    # The anchor is the newest run in whole seconds, so that run itself can carry a later fraction.
    age_days = (anchor - run_date.replace(microsecond=0)).days
    is_fresh = cell["state"] == "proven" and 0 <= age_days <= FRESHNESS_MAX_AGE_DAYS
    return {
        "state": "fresh" if is_fresh else "stale",
        "ageDays": age_days,
        "runDate": cell["runDate"],
    }


def _is_ga_certification_required(record: dict) -> bool:
    return (
        record["noSurface"] is None
        and record["releaseMaturity"] == "ga"
        and int(record["maturity"].get("implemented") or 0) > 0
    )


def _index_feature_catalog(feature_catalog: dict) -> dict[str, dict]:
    per_capability: dict[str, dict] = {}
    for entry in feature_catalog["entries"]:
        capability = entry.get("capability", "")
        if not capability:
            continue
        bucket = per_capability.setdefault(
            capability,
            {"entryCount": 0, "provingTestCount": 0, "securityTests": set(), "maturity": {}},
        )
        bucket["entryCount"] += 1
        bucket["provingTestCount"] += len(entry.get("proving_tests", []))
        bucket["securityTests"].update(entry.get("security_tests", []))
        maturity = entry.get("maturity", "unknown")
        bucket["maturity"][maturity] = bucket["maturity"].get(maturity, 0) + 1
    return per_capability


def _required_interop_by_key(projection: dict) -> dict[str, set[str]]:
    return {
        cap["key"]: set((cap.get("certificationPolicy") or {}).get("requiredInteropPairs") or [])
        for cap in projection.get("capabilities", [])
    }


def _index_crosswalks(capability_keys: dict, sources: MatrixSources) -> dict[str, dict]:
    crosswalks = capability_keys.get("crosswalks", {})
    parity_services: dict[str, list[str]] = {}
    for row in crosswalks.get("geoservicesCompatMatrix", []):
        parity_services.setdefault(row["capability"], []).append(row["serviceId"])
    assess_keys: dict[str, list[str]] = {}
    for row in crosswalks.get("geoservicesAssess", []):
        assess_keys.setdefault(row["capability"], []).append(row["assessKey"])
    interop_cells, anchor = sources.interop_evidence
    required_by_key = _required_interop_by_key(sources.projection)
    interop_rows: dict[str, list[dict]] = {}
    for row in crosswalks.get("interop", []):
        pair = (row["clientLane"], row["protocol"])
        pair_id = f"{pair[0]}/{pair[1]}"
        interop_rows.setdefault(row["capability"], []).append(
            {
                "clientLane": row["clientLane"],
                "protocol": row["protocol"],
                "required": pair_id in required_by_key.get(row["capability"], set()),
                "freshness": interop_freshness(interop_cells.get(pair), anchor),
            }
        )
    geobench: dict[str, list[str]] = {}
    for row in crosswalks.get("geobench", []):
        geobench.setdefault(row["capability"], []).append(row["scenario"])
    return {"parity": parity_services, "assess": assess_keys, "interop": interop_rows, "geobench": geobench}


def _cite_suite_passes(entry: dict) -> bool:
    return entry["total"] > 0 and entry["passRate"] >= 100.0 and entry["passed"] == entry["total"]


def _evaluate_cite_axis(record: dict, expected_suites: list[str]) -> tuple[dict, list[str]]:
    if not expected_suites:
        return {"required": False, "status": "not-required", "expectedSuites": [], "missingSuites": [], "passingSuites": 0}, []
    by_suite = {entry["suite"]: entry for entry in record["cite"]}
    missing = [suite for suite in expected_suites if suite not in by_suite]
    passing = sum(1 for suite in expected_suites if suite in by_suite and _cite_suite_passes(by_suite[suite]))
    ga_required = _is_ga_certification_required(record)
    gaps: list[str] = []
    if not ga_required:
        status = "not-required"
    elif missing:
        status = "missing"
        gaps = [f"cite:{suite}:missing" for suite in missing]
    elif passing < len(expected_suites):
        status = "failing"
        gaps = [f"cite:{suite}:failing" for suite in expected_suites if suite in by_suite and not _cite_suite_passes(by_suite[suite])]
    else:
        status = "verified"
    return {
        "required": ga_required,
        "status": status,
        "expectedSuites": expected_suites,
        "missingSuites": missing,
        "passingSuites": passing,
    }, gaps


def _evaluate_parity_axis(record: dict, expected_ids: list[str]) -> tuple[dict, list[str]]:
    if not expected_ids:
        return {"required": False, "status": "not-required", "expectedServices": [], "missingServices": []}, []
    by_id = {entry["serviceId"]: entry for entry in record["parity"]}
    missing = [sid for sid in expected_ids if sid not in by_id]
    invalid = [sid for sid in expected_ids if sid in by_id and by_id[sid].get("parity") not in VALID_GA_PARITY_VALUES]
    ga_required = _is_ga_certification_required(record)
    gaps: list[str] = []
    if not ga_required:
        status = "not-required"
    elif missing:
        status = "missing"
        gaps = [f"parity:{sid}:missing" for sid in missing]
    elif invalid:
        status = "unknown"
        gaps = [f"parity:{sid}:unknown" for sid in invalid]
    else:
        status = "verified"
    return {"required": ga_required, "status": status, "expectedServices": expected_ids, "missingServices": missing}, gaps


def _evaluate_interop_axis(record: dict) -> tuple[dict, list[str]]:
    required_rows = [row for row in record["interop"] if row.get("required")]
    fresh = sum(1 for row in required_rows if row["freshness"]["state"] == "fresh")
    stale = sum(1 for row in required_rows if row["freshness"]["state"] == "stale")
    unknown = sum(1 for row in required_rows if row["freshness"]["state"] not in {"fresh", "stale"})
    ga_required = _is_ga_certification_required(record)
    if not required_rows or not ga_required:
        return {
            "required": False,
            "status": "not-required",
            "requiredCount": len(required_rows),
            "freshRequiredCount": fresh,
            "staleRequiredCount": stale,
            "unknownRequiredCount": unknown,
        }, []
    gaps = [
        f"interop:{row['clientLane']}/{row['protocol']}:{row['freshness']['state']}"
        for row in required_rows
        if row["freshness"]["state"] != "fresh"
    ]
    status = "unknown" if unknown else ("stale" if stale else "verified")
    return {
        "required": True,
        "status": status,
        "requiredCount": len(required_rows),
        "freshRequiredCount": fresh,
        "staleRequiredCount": stale,
        "unknownRequiredCount": unknown,
    }, gaps


def _overall_certification_status(axes: dict[str, dict], record: dict) -> str:
    if not _is_ga_certification_required(record):
        return "not-required"
    statuses = [axis["status"] for axis in axes.values()]
    for candidate in FAILURE_STATUS_ORDER:
        if candidate in statuses:
            return candidate
    return "verified"


def _build_certification(record: dict, policy: dict) -> dict:
    ga_required = _is_ga_certification_required(record)
    min_proving = int(policy.get("minProvingTests") or MIN_PROVING_TESTS) if ga_required else MIN_PROVING_TESTS
    min_security = int(policy.get("minSecurityTests") or MIN_SECURITY_TESTS) if ga_required else MIN_SECURITY_TESTS
    proving_ok = record["provingTestCount"] >= min_proving
    security_ok = record["securityTestCount"] >= min_security
    cite_axis, cite_gaps = _evaluate_cite_axis(record, list(policy.get("expectedCiteSuites") or []))
    parity_axis, parity_gaps = _evaluate_parity_axis(record, list(policy.get("expectedParityServices") or []))
    interop_axis, interop_gaps = _evaluate_interop_axis(record)
    axes = {
        "provingTests": {
            "required": ga_required,
            "status": ("verified" if proving_ok else "missing") if ga_required else "not-required",
            "count": record["provingTestCount"],
            "minimum": min_proving,
        },
        "securityTests": {
            "required": ga_required,
            "status": ("verified" if security_ok else "missing") if ga_required else "not-required",
            "count": record["securityTestCount"],
            "minimum": min_security,
        },
        "cite": cite_axis,
        "parity": parity_axis,
        "interop": interop_axis,
    }
    gaps: list[str] = []
    if ga_required and not proving_ok:
        gaps.append("provingTests:below-floor")
    if ga_required and not security_ok:
        gaps.append("securityTests:missing")
    gaps.extend(cite_gaps + parity_gaps + interop_gaps)
    return {
        "required": ga_required,
        "status": _overall_certification_status(axes, record),
        "missingCells": gaps,
        "axes": axes,
    }


def _enrich_manifest_projection(projection: dict, capabilities_by_key: dict[str, dict]) -> list[dict]:
    enriched: list[dict] = []
    for entry in projection.get("manifestProjection", []):
        cap_key = entry.get("capabilityKey")
        linked = capabilities_by_key.get(cap_key) if cap_key else None
        cert = linked["certification"] if linked else None
        enriched.append(
            {
                "manifestId": entry["manifestId"],
                "capabilityKey": cap_key,
                "resolution": entry["resolution"],
                "category": entry["category"],
                "kind": entry["kind"],
                "registryMaturity": entry["registryMaturity"],
                "releaseMaturity": linked["releaseMaturity"] if linked else entry["releaseMaturity"],
                "optInRequired": entry["optInRequired"],
                "implementationStatus": entry["implementationStatus"],
                "certification": {
                    "required": cert["required"] if cert else False,
                    "status": cert["status"] if cert else "not-required",
                    "provingTestCount": linked["provingTestCount"] if linked else 0,
                    "securityTestCount": linked["securityTestCount"] if linked else 0,
                    "missingCells": list(cert["missingCells"]) if cert else [],
                },
            }
        )
    return enriched


def _collect_capability_evidence(key: str, policy: dict, ctx: _BuildContext) -> tuple[list[dict], list[dict]]:
    expected_suites = list(policy.get("expectedCiteSuites") or CAPABILITY_TO_CITE_SUITES.get(key, []))
    cite_entries = [
        {"suite": suite, **ctx.cite_suites[suite]}
        for suite in expected_suites
        if suite in ctx.cite_suites
    ]
    expected_parity_ids = list(policy.get("expectedParityServices") or ctx.crosswalks["parity"].get(key, []))
    parity_entries = [
        {
            "serviceId": sid,
            "displayName": ctx.parity_by_service[sid].get("displayName", ""),
            "parity": ctx.parity_by_service[sid].get("parity", ""),
        }
        for sid in expected_parity_ids
        if sid in ctx.parity_by_service
    ]
    return cite_entries, parity_entries


def _build_capability_record(capability: dict, ctx: _BuildContext) -> dict:
    key = capability["key"]
    projected = ctx.projection_by_key.get(key)
    if projected is None:
        raise RuntimeError(f"Capability {key!r} is missing from capability-projection.v1.json")
    counts = ctx.per_capability.get(key, {"entryCount": 0, "provingTestCount": 0, "securityTests": set(), "maturity": {}})
    no_surface = ctx.no_surface_by_capability.get(key)
    policy = projected.get("certificationPolicy") or {}
    cite_entries, parity_entries = _collect_capability_evidence(key, policy, ctx)
    record = {
        "key": key,
        "displayName": capability["displayName"],
        "category": capability["category"],
        "edition": capability["edition"],
        "status": capability.get("status"),
        "releaseMaturity": projected["releaseMaturity"],
        "entryCount": counts["entryCount"],
        "provingTestCount": counts["provingTestCount"] + len((no_surface or {}).get("provingTests", [])),
        "securityTestCount": len(counts["securityTests"]),
        "maturity": counts["maturity"],
        "noSurface": no_surface,
        "manifestBindings": list(projected.get("manifestBindings") or []),
        "cite": cite_entries,
        "parity": parity_entries,
        "geoservicesAssess": ctx.crosswalks["assess"].get(key, []),
        "interop": ctx.crosswalks["interop"].get(key, []),
        "geobench": ctx.crosswalks["geobench"].get(key, []),
    }
    record["certification"] = _build_certification(record, policy)
    return record


def build_matrix(sources: MatrixSources) -> dict:
    ctx = _BuildContext(
        per_capability=_index_feature_catalog(sources.feature_catalog),
        parity_by_service={service["id"]: service for service in sources.parity.get("services", [])},
        crosswalks=_index_crosswalks(sources.capability_keys, sources),
        no_surface_by_capability={row["capability"]: row for row in sources.no_surface.get("noSurfaceCapabilities", [])},
        cite_suites=sources.cite_suites,
        projection_by_key={cap["key"]: cap for cap in sources.projection.get("capabilities", [])},
    )
    capabilities_out = [
        _build_capability_record(capability, ctx)
        for capability in sorted(sources.capability_keys["capabilities"], key=lambda item: item["key"])
    ]
    capabilities_by_key = {row["key"]: row for row in capabilities_out}
    manifest_projection = _enrich_manifest_projection(sources.projection, capabilities_by_key)
    joined_suites = {suite for suites in CAPABILITY_TO_CITE_SUITES.values() for suite in suites}
    _, freshness_anchor = sources.interop_evidence
    return {
        "unjoinedCiteSuites": sorted(set(sources.cite_suites) - joined_suites),
        "schemaVersion": SCHEMA_VERSION,
        "generator": "scripts/ci/generate-capability-matrix.py",
        "trackingIssue": "#2893",
        "sourceArtifacts": list(SOURCE_ARTIFACTS),
        "evidenceFreshness": {
            "anchor": freshness_anchor.isoformat().replace("+00:00", "Z") if freshness_anchor is not None else None,
            "maxAgeDays": FRESHNESS_MAX_AGE_DAYS,
            "basis": (
                "asOf of docs/gis/data/compatibility-matrix.v1.json: the newest client-lane run it "
                "was built from, so the drift gate stays byte-stable."
            ),
        },
        "capabilities": capabilities_out,
        "manifestProjection": manifest_projection,
    }


def _validate_ga_definition_and_maturity(capability: dict) -> list[str]:
    key = capability.get("key") or "<missing-key>"
    errors = [
        f"{key}: missing required definition field {field!r}"
        for field in ("key", "displayName", "category", "edition")
        if not isinstance(capability.get(field), str) or not capability[field].strip()
    ]
    status = capability.get("status")
    if isinstance(status, str) and status.lower() in NON_GA_STATUSES:
        errors.append(f"{key}: non-GA status {status!r} cannot be advertised as GA")
    if capability.get("releaseMaturity") != "ga":
        errors.append(f"{key}: GA capability has releaseMaturity={capability.get('releaseMaturity')!r}, expected 'ga'")
    if int(capability.get("entryCount") or 0) <= 0:
        errors.append(f"{key}: GA capability must have entryCount > 0")
    if int((capability.get("maturity") or {}).get("implemented") or 0) <= 0:
        errors.append(f"{key}: GA capability must have maturity.implemented > 0")
    for binding in capability.get("manifestBindings") or []:
        if binding.get("implementationStatus") == "known-gap":
            errors.append(f"{key}: GA capability has known-gap manifest binding {binding.get('manifestId')!r}")
        if binding.get("resolution") == "direct" and (
            binding.get("optInRequired") or binding.get("registryMaturity") != "implemented"
        ):
            errors.append(f"{key}: direct manifest binding {binding.get('manifestId')!r} is not default-on GA")
    return errors


def _validate_ga_cite_and_parity(capability: dict) -> list[str]:
    key = capability["key"]
    errors: list[str] = []
    cite_by_suite = {row.get("suite"): row for row in capability.get("cite") or [] if isinstance(row, dict)}
    for suite in CAPABILITY_TO_CITE_SUITES.get(key, []):
        row = cite_by_suite.get(suite)
        if row is None:
            errors.append(f"{key}: required CITE suite {suite!r} is missing")
        elif int(row.get("total") or 0) <= 0 or float(row.get("passRate") or 0) < 100.0 or int(row.get("passed") or 0) < int(row.get("total") or 0):
            errors.append(f"{key}: required CITE suite {suite!r} is not 100% passing")
    axes = (capability.get("certification") or {}).get("axes") or {}
    errors.extend(f"{key}: certification reports missing CITE suite {suite!r}" for suite in (axes.get("cite") or {}).get("missingSuites") or [])
    parity_axis = axes.get("parity") or {}
    errors.extend(f"{key}: required GeoServices parity service {sid!r} is missing" for sid in parity_axis.get("missingServices") or [])
    parity_rows = capability.get("parity") or []
    if parity_axis.get("required") and not parity_rows:
        errors.append(f"{key}: required GeoServices parity evidence is empty")
    errors.extend(
        f"{key}: parity service {row.get('serviceId')!r} has invalid parity {row.get('parity')!r}"
        for row in parity_rows
        if row.get("parity") not in VALID_GA_PARITY_VALUES
    )
    return errors


def _is_valid_fresh_interop(freshness: dict | None, max_age: int) -> bool:
    if not isinstance(freshness, dict) or freshness.get("state") != "fresh" or not freshness.get("runDate"):
        return False
    age = freshness.get("ageDays")
    return isinstance(age, int) and not isinstance(age, bool) and 0 <= age <= max_age


def _validate_interop(capability: dict, freshness_meta: dict) -> list[str]:
    key = capability["key"]
    errors: list[str] = []
    max_age = freshness_meta.get("maxAgeDays", FRESHNESS_MAX_AGE_DAYS)
    has_required = False
    for row in capability.get("interop") or []:
        freshness = row.get("freshness") if isinstance(row, dict) else None
        state = freshness.get("state") if isinstance(freshness, dict) else None
        pair = f"{row.get('clientLane')}/{row.get('protocol')}"
        if state not in VALID_FRESHNESS_STATES:
            errors.append(f"{key}: interop cell {pair} has invalid freshness state {state!r}")
        if row.get("required"):
            has_required = True
            if not _is_valid_fresh_interop(freshness, max_age):
                age_days = freshness.get("ageDays") if isinstance(freshness, dict) else None
                errors.append(f"{key}: required interop cell {pair} is {state!r} (ageDays={age_days!r})")
    if has_required and not freshness_meta.get("anchor"):
        errors.append(f"{key}: required interop evidence has no evidenceFreshness.anchor")
    return errors


def _validate_required_interop_coverage(capabilities: list) -> list[str]:
    """Every pair the client lanes must prove has to reach the matrix as a required cell."""
    gated = {
        (cell.get("clientLane"), cell.get("protocol"))
        for capability in capabilities
        if isinstance(capability, dict)
        for cell in capability.get("interop") or []
        if cell.get("required")
    }
    expected = {
        (row["client_lane"], row["protocol"])
        for row in load_json(EXPECTED_PAIRS_PATH)["expected_pairs"]
        if not row.get("nightly_only")
    }
    if not expected:
        return [f"{EXPECTED_PAIRS_PATH.name} names no required interop pair"]
    return [
        f"required interop pair {lane}/{protocol} is not a required cell of any capability"
        for lane, protocol in sorted(expected - gated)
    ]


def _validate_ga_certification_summary(capability: dict) -> list[str]:
    key = capability["key"]
    errors: list[str] = []
    proving = capability.get("provingTestCount")
    if not isinstance(proving, int) or isinstance(proving, bool) or proving < MIN_PROVING_TESTS:
        errors.append(f"{key}: provingTestCount={proving!r} below floor {MIN_PROVING_TESTS}")
    security = capability.get("securityTestCount")
    if not isinstance(security, int) or isinstance(security, bool) or security < MIN_SECURITY_TESTS:
        errors.append(f"{key}: securityTestCount={security!r} below floor {MIN_SECURITY_TESTS}")
    cert = capability.get("certification")
    if not isinstance(cert, dict):
        return errors + [f"{key}: missing certification projection"]
    if cert.get("required") is not True:
        errors.append(f"{key}: GA capability must declare certification.required=true")
    if cert.get("status") != "verified":
        errors.append(f"{key}: GA capability certification.status={cert.get('status')!r}, expected 'verified'")
    if cert.get("missingCells"):
        errors.append(f"{key}: GA capability has unresolved missingCells={cert['missingCells']!r}")
    return errors


def _validate_manifest_projection(matrix: dict, capabilities_by_key: dict[str, dict]) -> list[str]:
    projection = matrix.get("manifestProjection")
    if not isinstance(projection, list) or not projection:
        return ["matrix missing non-empty manifestProjection"]
    errors: list[str] = []
    seen: set[str] = set()
    for entry in projection:
        mid = entry.get("manifestId")
        if not isinstance(mid, str) or not mid or mid in seen:
            errors.append(f"manifestProjection: invalid or duplicate manifestId {mid!r}")
            continue
        seen.add(mid)
        cap_key = entry.get("capabilityKey")
        if cap_key is None:
            continue
        cap = capabilities_by_key.get(cap_key)
        if cap is None:
            errors.append(f"manifestProjection[{mid}]: unknown capabilityKey {cap_key!r}")
            continue
        if entry.get("releaseMaturity") != cap.get("releaseMaturity"):
            errors.append(f"manifestProjection[{mid}]: releaseMaturity drift against {cap_key}")
        if (entry.get("certification") or {}).get("status") != (cap.get("certification") or {}).get("status"):
            errors.append(f"manifestProjection[{mid}]: certification.status drift against {cap_key}")
    return errors


def _validate_supported_without_route(capability: dict) -> list[str]:
    no_surface = capability.get("noSurface")
    if (
        not no_surface
        or no_surface.get("reasonCode") == INFRASTRUCTURE_OWNED_REASON_CODE
        or capability.get("releaseMaturity") not in SUPPORTED_RELEASE_MATURITIES
        or int(capability.get("provingTestCount") or 0) > 0
    ):
        return []
    return [f"{capability['key']}: supported capability without a catalogued route names no proving tests"]


def validate_release_evidence(matrix: dict) -> list[str]:
    capabilities = matrix.get("capabilities")
    if not isinstance(capabilities, list) or not capabilities:
        return ["capability matrix must contain a non-empty capabilities list"]
    freshness_meta = matrix.get("evidenceFreshness") or {}
    capabilities_by_key = {row["key"]: row for row in capabilities if isinstance(row, dict) and row.get("key")}
    errors = _validate_manifest_projection(matrix, capabilities_by_key)
    errors.extend(_validate_required_interop_coverage(capabilities))
    # A required client must work whatever the maturity of the capability it is mapped to.
    for capability in capabilities_by_key.values():
        errors.extend(_validate_interop(capability, freshness_meta))
        errors.extend(_validate_supported_without_route(capability))
    ga_caps = [
        row for row in capabilities
        if isinstance(row, dict)
        and not row.get("noSurface")
        and (int((row.get("maturity") or {}).get("implemented") or 0) > 0 or row.get("releaseMaturity") == "ga")
    ]
    if not ga_caps:
        return errors + ["capability matrix declares zero advertised GA capabilities"]
    for capability in ga_caps:
        errors.extend(_validate_ga_definition_and_maturity(capability))
        errors.extend(_validate_ga_certification_summary(capability))
        errors.extend(_validate_ga_cite_and_parity(capability))
    return errors


def load_live_sources() -> MatrixSources:
    return MatrixSources(
        feature_catalog=load_json(REPO_ROOT / "docs" / "gis" / "data" / "feature-catalog.json"),
        cite_suites=parse_cite_status(REPO_ROOT / "docs" / "cite-status.md"),
        parity=load_json(REPO_ROOT / "docs" / "gis" / "data" / "geoservices-rest-parity.json"),
        capability_keys=load_json(REPO_ROOT / "docs" / "gis" / "data" / "capability-keys.v1.json"),
        no_surface=load_json(REPO_ROOT / "docs" / "gis" / "data" / "capability-no-surface-allowlist.v1.json"),
        interop_evidence=load_interop_evidence(COMPATIBILITY_MATRIX),
        projection=load_json(CAPABILITY_PROJECTION),
    )


def _run_validate_release(matrix_path: Path | None) -> int:
    matrix = load_json(matrix_path) if matrix_path is not None else build_matrix(load_live_sources())
    errors = validate_release_evidence(matrix)
    if errors:
        for error in errors:
            print(f"::error::{error}", file=sys.stderr)
        return 1
    ga_count = sum(1 for row in matrix["capabilities"] if (row.get("certification") or {}).get("required"))
    print(f"Release capability evidence valid: {ga_count} GA capability(ies) verified across all governed axes.")
    return 0


def _parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--output",
        type=Path,
        default=REPO_ROOT / "docs" / "gis" / "data" / "capability-matrix.v1.json",
        help="Output path for capability-matrix.v1.json",
    )
    parser.add_argument("--check", action="store_true", help="Exit non-zero if --output differs from generated bytes.")
    parser.add_argument(
        "--validate-release",
        action="store_true",
        help="Fail closed if a GA capability lacks required evidence, or a required client pair is not proven and fresh.",
    )
    parser.add_argument(
        "--matrix",
        type=Path,
        default=None,
        help="Validate an existing capability-matrix.v1.json file (used with --validate-release).",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    if args.validate_release:
        return _run_validate_release(args.matrix)

    matrix = build_matrix(load_live_sources())
    rendered = json.dumps(matrix, indent=2) + "\n"
    if args.check:
        if not args.output.exists() or args.output.read_text(encoding="utf-8") != rendered:
            print(
                f"::error::{args.output} is stale. Run "
                "`python3 scripts/ci/generate-capability-matrix.py` and commit the result.",
                file=sys.stderr,
            )
            return 1
        print(f"{args.output} is up to date.")
        return 0

    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(rendered, encoding="utf-8")
    print(f"Wrote {args.output} ({len(matrix['capabilities'])} capabilities, {len(matrix['manifestProjection'])} manifest entries).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
