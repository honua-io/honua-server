#!/usr/bin/env python3
"""Normalize OGC API EDR 1.0 ETS TestNG output as digest-bound diagnostics."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from dataclasses import asdict, dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path


PIN_FILE = Path(__file__).with_name("ets_pin.json")
SHA = re.compile(r"^[0-9a-f]{40}$")
DIGEST = re.compile(r"^sha256:[0-9a-f]{64}$")
REFERENCE_DIGEST = re.compile(r"(?:^|@)(sha256:[0-9a-f]{64})$")
FUTURE_SKEW_TOLERANCE = timedelta(seconds=300)

SUITE_PRECONDITIONS_CLASS = "org.opengis.cite.ogcapiedr10.SuitePreconditions"
LANDING_PAGE_CLASS = "org.opengis.cite.ogcapiedr10.landingpage.LandingPage"
CONFORMANCE_CLASS = "org.opengis.cite.ogcapiedr10.conformance.Conformance"
API_DEFINITION_CLASS = "org.opengis.cite.ogcapiedr10.conformance.ApiDefinition"
COLLECTIONS_CLASS = "org.opengis.cite.ogcapiedr10.corecollections.Collections"
COLLECTIONS_RESPONSE_CLASS = (
    "org.opengis.cite.ogcapiedr10.corecollections.CollectionsResponse"
)
ABSTRACT_FEATURES_CLASS = (
    "org.opengis.cite.ogcapiedr10.collections.AbstractFeatures"
)
POSITION_CLASS = "org.opengis.cite.ogcapiedr10.collections.PositionCollections"
CUBE_CLASS = "org.opengis.cite.ogcapiedr10.collections.CubeCollections"
AREA_CLASS = "org.opengis.cite.ogcapiedr10.collections.AreaCollections"
TRAJECTORY_CLASS = "org.opengis.cite.ogcapiedr10.collections.TrajectoryCollections"
CORRIDOR_CLASS = "org.opengis.cite.ogcapiedr10.collections.CorridorCollections"
LOCATIONS_CLASS = "org.opengis.cite.ogcapiedr10.collections.LocationsCollections"
QUERY_COLLECTIONS_CLASS = "org.opengis.cite.ogcapiedr10.queries.QueryCollections"
JSON_ENCODING_CLASS = "org.opengis.cite.ogcapiedr10.encodings.json.JSONEncoding"
GEOJSON_ENCODING_CLASS = (
    "org.opengis.cite.ogcapiedr10.encodings.geojson.GeoJSONEncoding"
)
EDR_GEOJSON_ENCODING_CLASS = (
    "org.opengis.cite.ogcapiedr10.encodings.edrgeojson.EDRGeoJSONEncoding"
)

CLASS_MAPPINGS = {
    SUITE_PRECONDITIONS_CLASS: "suite-preconditions",
    LANDING_PAGE_CLASS: "landing-page",
    CONFORMANCE_CLASS: "conformance-declaration",
    API_DEFINITION_CLASS: "api-definition",
    COLLECTIONS_CLASS: "collections-metadata",
    COLLECTIONS_RESPONSE_CLASS: "collections-response",
    ABSTRACT_FEATURES_CLASS: "collections-fixture",
    POSITION_CLASS: "position-query",
    CUBE_CLASS: "cube-query",
    AREA_CLASS: "area-query",
    TRAJECTORY_CLASS: "trajectory-query",
    CORRIDOR_CLASS: "corridor-query",
    LOCATIONS_CLASS: "locations-query",
    QUERY_COLLECTIONS_CLASS: "query-execution",
    JSON_ENCODING_CLASS: "encoding-json",
    GEOJSON_ENCODING_CLASS: "encoding-geojson",
    EDR_GEOJSON_ENCODING_CLASS: "encoding-edr-geojson",
}

METHOD_SCENARIO_FACETS = {
    (LANDING_PAGE_CLASS, "edrLandingPageValidation"): ("positive", "media-schema"),
    (CONFORMANCE_CLASS, "http"): ("positive", "negative", "media-schema"),
    (CONFORMANCE_CLASS, "validateConformanceOperationAndResponse"): (
        "positive",
        "media-schema",
    ),
    (API_DEFINITION_CLASS, "openapiDocumentRetrieval"): ("positive",),
    (API_DEFINITION_CLASS, "apiDefinitionValidation"): ("positive", "media-schema"),
    (COLLECTIONS_CLASS, "validateCollectionsMetadataOperation"): ("positive",),
    (COLLECTIONS_CLASS, "validateCollectionMetadata_Links"): (
        "positive",
        "media-schema",
    ),
    (COLLECTIONS_CLASS, "validateCollectionsMetadata_Links"): (
        "positive",
        "media-schema",
    ),
    (COLLECTIONS_RESPONSE_CLASS, "validateRetrievalOfCollections"): ("positive",),
    (
        COLLECTIONS_RESPONSE_CLASS,
        "validateRetrievalOfEnvironmentalDataCollections",
    ): ("positive", "media-schema"),
    (COLLECTIONS_RESPONSE_CLASS, "collectionsCRS84"): ("positive", "crs-axis"),
    (COLLECTIONS_RESPONSE_CLASS, "collectionsParameters"): (
        "positive",
        "media-schema",
    ),
    (COLLECTIONS_RESPONSE_CLASS, "verifyCollectionsMetadata"): (
        "positive",
        "media-schema",
    ),
    (POSITION_CLASS, "positionCoordsParameterDefinition"): (
        "positive",
        "crs-axis",
        "media-schema",
    ),
    (POSITION_CLASS, "positionDateTimeParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (POSITION_CLASS, "positionParameternameParameterDefinition"): (
        "positive",
        "media-schema",
    ),
    (POSITION_CLASS, "positionCrsParameterDefinition"): (
        "positive",
        "crs-axis",
        "media-schema",
    ),
    (POSITION_CLASS, "positionFParameterDefinition"): ("positive", "media-schema"),
    (POSITION_CLASS, "positionZParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeBboxParameterDefinition"): (
        "positive",
        "crs-axis",
        "boundary",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeDateTimeParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeParameternameParameterDefinition"): (
        "positive",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeCrsParameterDefinition"): (
        "positive",
        "crs-axis",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeFParameterDefinition"): ("positive", "media-schema"),
    (CUBE_CLASS, "cubeZParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (AREA_CLASS, "areaCoordsParameterDefinition"): ("positive", "crs-axis"),
    (AREA_CLASS, "areaDateTimeParameterDefinition"): ("positive", "boundary"),
    (AREA_CLASS, "areaParameternameParameterDefinition"): ("positive",),
    (AREA_CLASS, "areaCrsParameterDefinition"): ("positive", "crs-axis"),
    (AREA_CLASS, "areaFParameterDefinition"): ("positive", "media-schema"),
    (AREA_CLASS, "areaZParameterDefinition"): ("positive", "boundary"),
    (TRAJECTORY_CLASS, "trajectoryCoordsParameterDefinition"): ("positive", "crs-axis"),
    (TRAJECTORY_CLASS, "trajectoryDateTimeParameterDefinition"): (
        "positive",
        "boundary",
    ),
    (TRAJECTORY_CLASS, "trajectoryParameternameParameterDefinition"): ("positive",),
    (TRAJECTORY_CLASS, "trajectoryCrsParameterDefinition"): ("positive", "crs-axis"),
    (TRAJECTORY_CLASS, "trajectoryFParameterDefinition"): ("positive", "media-schema"),
    (TRAJECTORY_CLASS, "trajectoryZParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorCoordsParameterDefinition"): ("positive", "crs-axis"),
    (CORRIDOR_CLASS, "corridorDateTimeParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorParameternameParameterDefinition"): ("positive",),
    (CORRIDOR_CLASS, "corridorCrsParameterDefinition"): ("positive", "crs-axis"),
    (CORRIDOR_CLASS, "corridorFParameterDefinition"): ("positive", "media-schema"),
    (CORRIDOR_CLASS, "corridorZParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorWithinParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorWithinUnitsParameterDefinition"): ("positive",),
    (CORRIDOR_CLASS, "corridorCorridorHeightParameterDefinition"): (
        "positive",
        "boundary",
    ),
    (CORRIDOR_CLASS, "corridorCorridorWidthParameterDefinition"): (
        "positive",
        "boundary",
    ),
    (LOCATIONS_CLASS, "locationsDateTimeParameterDefinition"): ("positive", "boundary"),
    (LOCATIONS_CLASS, "locationsParameternameParameterDefinition"): ("positive",),
    (LOCATIONS_CLASS, "locationsCrsParameterDefinition"): ("positive", "crs-axis"),
    (LOCATIONS_CLASS, "locationsFParameterDefinition"): ("positive", "media-schema"),
    (QUERY_COLLECTIONS_CLASS, "validateNoQueryParameters"): ("positive", "negative"),
    (QUERY_COLLECTIONS_CLASS, "validateCoordsQueryParameters"): (
        "positive",
        "negative",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validatePositionQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validateAreaQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validateTrajectoryQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validateCorridorQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (JSON_ENCODING_CLASS, "validateResponseForJSON"): ("positive", "media-schema"),
    (GEOJSON_ENCODING_CLASS, "validateResponseForGeoJSON"): (
        "positive",
        "media-schema",
    ),
    (EDR_GEOJSON_ENCODING_CLASS, "validateResponseForEDRGeoJSON"): (
        "positive",
        "media-schema",
    ),
}

# Mandatory coverage reflects the EDR resources implemented by EdrEndpoints:
# landing page, conformance, collections, position, and cube.
MANDATORY_ETS_CLASSES = frozenset(
    {
        SUITE_PRECONDITIONS_CLASS,
        LANDING_PAGE_CLASS,
        CONFORMANCE_CLASS,
        COLLECTIONS_CLASS,
        COLLECTIONS_RESPONSE_CLASS,
        POSITION_CLASS,
        CUBE_CLASS,
    }
)
MANDATORY_VERDICT_CLASSES = MANDATORY_ETS_CLASSES - {SUITE_PRECONDITIONS_CLASS}
MANDATORY_VERDICT_METHODS = frozenset(
    key for key in METHOD_SCENARIO_FACETS if key[0] in MANDATORY_VERDICT_CLASSES
)
REQUIRED_CONFIGURATION_METHODS = frozenset(
    {
        (SUITE_PRECONDITIONS_CLASS, "verifyTestSubject"),
        (CONFORMANCE_CLASS, "storeRequirementClassesInTestContext"),
    }
)


def load_pin(path: Path = PIN_FILE) -> dict:
    data = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError(f"ETS pin must be a JSON object: {path}")
    return data


PIN = load_pin()
CAPABILITY_KEY = str(PIN["capabilityKey"])
SURFACE = str(PIN["surface"])
SUITE_NAME = str(PIN["suiteName"])
ETS_SOURCE = str(PIN["sourceRepository"])
ETS_COMMIT = str(PIN["sourceCommit"])
ETS_VERSION = str(PIN["pomVersion"])
FIXTURE_REVISION = str(PIN["fixtureRevision"])
AUTH_POLICY_REVISION = str(PIN["authPolicyRevision"])
DEFAULT_MAX_AGE_SECONDS = int(PIN["maxEvidenceAgeSeconds"])


@dataclass
class Counts:
    total: int = 0
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    canttell: int = 0

    def add(self, result: str) -> None:
        self.total += 1
        if result == "pass":
            self.passed += 1
        elif result == "fail":
            self.failed += 1
        elif result == "skip":
            self.skipped += 1
        else:
            self.canttell += 1


def _find_result(path: Path) -> Path:
    if path.is_file():
        return path
    matches = sorted(path.rglob("testng-results.xml")) if path.is_dir() else []
    if len(matches) != 1:
        raise ValueError(
            f"Expected exactly one testng-results.xml below {path}, found {len(matches)}"
        )
    return matches[0]


def _normalize_status(status: str) -> str:
    normalized = status.upper()
    if normalized in {"PASS", "PASSED", "SUCCESS"}:
        return "pass"
    if normalized in {"FAIL", "FAILED", "FAILURE"}:
        return "fail"
    if normalized in {"SKIP", "SKIPPED", "IGNORED"}:
        return "skip"
    return "canttell"


def _reason(method: ET.Element) -> str | None:
    for pattern in ("./exception/message", ".//reporter-output/line"):
        node = method.find(pattern)
        if node is not None:
            value = " ".join("".join(node.itertext()).split())
            if value:
                return value[:2000]
    return None


def _sha256(path: Path) -> str:
    return f"sha256:{hashlib.sha256(path.read_bytes()).hexdigest()}"


def _parse_timestamp(value: str, label: str) -> datetime:
    if (
        not isinstance(value, str)
        or not value
        or value != value.strip()
        or any(ord(ch) < 32 or ord(ch) == 127 for ch in value)
    ):
        raise ValueError(f"{label} must be a trimmed single-line ISO-8601 timestamp")
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise ValueError(f"{label} is not a valid ISO-8601 timestamp: {value}") from exc
    if parsed.tzinfo is None:
        raise ValueError(f"{label} must include an explicit timezone: {value}")
    return parsed.astimezone(timezone.utc)


def _validate_timestamps(
    started_at: str,
    completed_at: str,
    *,
    now: datetime,
    max_age_seconds: int,
) -> list[str]:
    errors: list[str] = []
    started = None
    completed = None
    try:
        started = _parse_timestamp(started_at, "startedAt")
    except ValueError as exc:
        errors.append(str(exc))
    try:
        completed = _parse_timestamp(completed_at, "completedAt")
    except ValueError as exc:
        errors.append(str(exc))

    if max_age_seconds <= 0:
        errors.append("max_age_seconds must be positive")
        return errors
    if started is not None and completed is not None and completed < started:
        errors.append("completedAt precedes startedAt")
    if completed is not None:
        now_utc = now.astimezone(timezone.utc)
        if completed > now_utc + FUTURE_SKEW_TOLERANCE:
            errors.append("completedAt is in the future beyond clock-skew tolerance")
        age = (now_utc - completed).total_seconds()
        if age > max_age_seconds:
            errors.append(
                f"evidence is stale: age {int(age)}s exceeds max {max_age_seconds}s"
            )
    return errors


def _validate_config(path: Path) -> tuple[str | None, list[str]]:
    errors: list[str] = []
    if not path.is_file():
        return None, ["CITE configuration file is missing"]
    digest = _sha256(path)
    try:
        root = ET.parse(path).getroot()
    except (OSError, ET.ParseError) as exc:
        return digest, [f"Could not parse CITE configuration XML: {exc}"]
    entries = {
        entry.get("key", ""): (entry.text or "").strip()
        for entry in root.findall("./entry")
    }
    iut = entries.get("iut", "")
    if not iut or not iut.rstrip("/").endswith("/edr"):
        errors.append("CITE configuration iut entry must target an /edr endpoint")
    return digest, errors


def _validate_ets_provenance(path: Path | None) -> tuple[str | None, list[str]]:
    if path is None:
        return None, ["ETS provenance file is missing"]
    if not path.is_file():
        return None, ["ETS provenance file does not exist"]
    digest = _sha256(path)
    lines = {
        line.strip()
        for line in path.read_text(encoding="utf-8").splitlines()
        if line.strip()
    }
    errors: list[str] = []
    if f"commit={ETS_COMMIT}" not in lines:
        errors.append(f"ETS provenance commit does not match pinned {ETS_COMMIT}")
    if f"suite={SUITE_NAME}" not in lines:
        errors.append(f"ETS provenance suite does not match {SUITE_NAME}")
    return digest, errors


def _load_provenance(path: Path) -> tuple[dict, list[str]]:
    errors: list[str] = []
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise ValueError(f"Could not read server provenance: {exc}") from exc
    if not isinstance(value, dict):
        raise ValueError("Server provenance must be an object")

    source_sha = value.get("testedHonuaGitSha")
    if not isinstance(source_sha, str) or not SHA.fullmatch(source_sha):
        errors.append("server provenance lacks a full tested Honua git SHA")
    producer_source_sha = value.get("checkedOutHonuaGitSha")
    if not isinstance(producer_source_sha, str) or not SHA.fullmatch(
        producer_source_sha
    ):
        errors.append(
            "server provenance lacks a full checked-out Honua producer git SHA"
        )
    image_id = value.get("serverImageId")
    if not isinstance(image_id, str) or not DIGEST.fullmatch(image_id):
        errors.append("server provenance lacks an immutable server image ID")
    requested = value.get("requestedServerImage")
    if requested is not None and not isinstance(requested, str):
        errors.append("server provenance requested image must be a string or null")
    requested_digest_match = (
        REFERENCE_DIGEST.search(requested) if isinstance(requested, str) else None
    )
    if requested_digest_match:
        requested_digest = requested_digest_match.group(1)
        repo_digests = value.get("serverImageRepoDigests")
        if not isinstance(repo_digests, list) or not all(
            isinstance(reference, str) for reference in repo_digests
        ):
            errors.append("server provenance image repository digests must be strings")
        else:
            inspected_digests = {
                match.group(1)
                for reference in repo_digests
                if (match := REFERENCE_DIGEST.search(reference)) is not None
            }
            if requested_digest not in inspected_digests:
                errors.append(
                    "requested server image digest does not match the inspected image"
                )
    return value, errors


def _candidate_image_digest(provenance: dict) -> str | None:
    requested = provenance.get("requestedServerImage")
    if isinstance(requested, str):
        match = REFERENCE_DIGEST.search(requested)
        if match:
            return match.group(1)
    image_id = provenance.get("serverImageId")
    return (
        image_id if isinstance(image_id, str) and DIGEST.fullmatch(image_id) else None
    )


def parse_results(
    result_path: Path,
    provenance_path: Path,
    config_path: Path,
    *,
    ets_provenance_path: Path | None,
    ets_exit_code: int,
    started_at: str,
    completed_at: str,
    run_url: str,
    max_age_seconds: int = DEFAULT_MAX_AGE_SECONDS,
    now: datetime | None = None,
) -> tuple[dict, int]:
    result_file = _find_result(result_path)
    try:
        root = ET.parse(result_file).getroot()
    except (OSError, ET.ParseError) as exc:
        raise ValueError(f"Could not parse TestNG results: {exc}") from exc
    if root.tag != "testng-results":
        raise ValueError(f"Unexpected TestNG root element {root.tag!r}")

    provenance, infrastructure_errors = _load_provenance(provenance_path)
    config_digest, config_errors = _validate_config(config_path)
    infrastructure_errors.extend(config_errors)
    ets_provenance_digest, ets_errors = _validate_ets_provenance(ets_provenance_path)
    infrastructure_errors.extend(ets_errors)
    infrastructure_errors.extend(
        _validate_timestamps(
            started_at,
            completed_at,
            now=now or datetime.now(timezone.utc),
            max_age_seconds=max_age_seconds,
        )
    )

    evidence_digest = _sha256(result_file)
    source_sha = provenance.get("testedHonuaGitSha")
    producer_source_sha = provenance.get("checkedOutHonuaGitSha")
    image_digest = _candidate_image_digest(provenance)
    observations: list[dict] = []
    totals = Counts()
    class_totals: dict[str, Counts] = defaultdict(Counts)
    seen_ets_classes: set[str] = set()
    seen_ets_methods: set[tuple[str, str]] = set()
    seen_ets_config_methods: set[tuple[str, str]] = set()
    invocation_counts: Counter[tuple[str, str, str]] = Counter()

    for test in root.findall(".//test"):
        test_name = test.get("name", "")
        for class_node in test.findall("./class"):
            class_name = class_node.get("name", "")
            seen_ets_classes.add(class_name)
            class_operation = CLASS_MAPPINGS.get(class_name)
            for method in class_node.findall("./test-method"):
                result = _normalize_status(method.get("status", "UNKNOWN"))
                if method.get("is-config", "false").lower() == "true":
                    seen_ets_config_methods.add((class_name, method.get("name", "")))
                    if result != "pass":
                        infrastructure_errors.append(
                            f"configuration method {class_name}#{method.get('name', '')} was {result}"
                        )
                    continue

                method_name = method.get("name", "")
                seen_ets_methods.add((class_name, method_name))
                if class_operation is None:
                    infrastructure_errors.append(
                        f"unmapped ETS class {class_name or '<missing>'}"
                    )
                    operation = "unmapped"
                    facets: tuple[str, ...] = ("positive",)
                else:
                    operation = class_operation
                    facets = METHOD_SCENARIO_FACETS.get((class_name, method_name), ())
                    if not facets:
                        infrastructure_errors.append(
                            "unmapped ETS method facets "
                            f"{class_name or '<missing>'}#{method_name or '<missing>'}"
                        )
                        facets = ("positive",)

                signature = method.get("signature", "")
                invocation_key = (class_name, method_name, signature)
                invocation_counts[invocation_key] += 1
                invocation = invocation_counts[invocation_key]
                base_test_id = f"{class_name}#{method_name}"
                test_id = (
                    base_test_id if invocation == 1 else f"{base_test_id}[{invocation}]"
                )
                reason = _reason(method)
                observation = {
                    "capabilityKey": CAPABILITY_KEY,
                    "surface": SURFACE,
                    "operation": operation,
                    "canonicalClient": f"OGC TEAM Engine / {SUITE_NAME}",
                    "clientVersion": ETS_VERSION,
                    "deploymentTarget": "local-docker-diagnostic",
                    "result": result,
                    "testId": test_id,
                    "testName": test_name,
                    "className": class_name,
                    "methodName": method_name,
                    "methodSignature": signature or None,
                    "scenarioFacets": list(facets),
                    "sourceSha": source_sha,
                    "producerSourceSha": producer_source_sha,
                    "imageDigest": image_digest,
                    "fixtureRevision": FIXTURE_REVISION,
                    "configRevision": config_digest,
                    "authPolicyRevision": AUTH_POLICY_REVISION,
                    "etsSourceSha": ETS_COMMIT,
                    "etsProvenanceDigest": ets_provenance_digest,
                    "evidenceDigest": evidence_digest,
                    "evidenceUri": run_url or None,
                    "startedAt": started_at,
                    "completedAt": completed_at,
                    "reason": reason,
                }
                observations.append(observation)
                totals.add(result)
                class_totals[class_name].add(result)

    raw_values: dict[str, int] = {}
    for attribute in ("total", "passed", "failed", "skipped", "ignored"):
        try:
            value = int(root.get(attribute, "0"))
        except ValueError:
            infrastructure_errors.append(
                f"TestNG root {attribute} count is not an integer"
            )
            value = -1
        if value < 0:
            infrastructure_errors.append(f"TestNG root {attribute} count is negative")
        raw_values[attribute] = value
    raw_skipped = raw_values["skipped"] + raw_values["ignored"]
    raw_accounted = raw_values["passed"] + raw_values["failed"] + raw_skipped
    if raw_values["total"] != totals.total or raw_accounted != totals.total:
        infrastructure_errors.append(
            "TestNG root totals do not match the exact classified test methods: "
            f"root={raw_values}, observed={asdict(totals)}"
        )
    if ets_exit_code != 0:
        infrastructure_errors.append(
            f"ETS process exited with nonzero code {ets_exit_code}"
        )
    if totals.total == 0:
        infrastructure_errors.append("ETS emitted zero test verdicts")
    if totals.passed + totals.failed == 0:
        infrastructure_errors.append("ETS emitted an all-skip/CantTell run")
    missing_ets_classes = sorted(MANDATORY_ETS_CLASSES - seen_ets_classes)
    if missing_ets_classes:
        infrastructure_errors.append(
            "ETS omitted mandatory classes: " + ", ".join(missing_ets_classes)
        )
    missing_ets_methods = sorted(MANDATORY_VERDICT_METHODS - seen_ets_methods)
    if missing_ets_methods:
        infrastructure_errors.append(
            "ETS omitted pinned mandatory verdict methods: "
            + ", ".join(
                f"{class_name}#{method_name}"
                for class_name, method_name in missing_ets_methods
            )
        )
    missing_config_methods = sorted(
        REQUIRED_CONFIGURATION_METHODS - seen_ets_config_methods
    )
    if missing_config_methods:
        infrastructure_errors.append(
            "ETS omitted pinned configuration methods: "
            + ", ".join(
                f"{class_name}#{method_name}"
                for class_name, method_name in missing_config_methods
            )
        )
    missing_verdict_classes = sorted(MANDATORY_VERDICT_CLASSES - class_totals.keys())
    if missing_verdict_classes:
        infrastructure_errors.append(
            "ETS omitted mandatory verdict classes: "
            + ", ".join(missing_verdict_classes)
        )

    complete = not infrastructure_errors
    green = complete and totals.failed == totals.skipped == totals.canttell == 0
    status = (
        "incomplete"
        if not complete
        else ("diagnostic-green" if green else "diagnostic-red")
    )
    payload = {
        "schema": "honua.cite-diagnostic/v1",
        "capabilityKey": CAPABILITY_KEY,
        "suite": {
            "name": SUITE_NAME,
            "version": ETS_VERSION,
            "source": ETS_SOURCE,
            "sourceCommit": ETS_COMMIT,
            "provenanceDigest": ets_provenance_digest,
        },
        "status": status,
        "candidate": {
            "sourceSha": source_sha,
            "producerSourceSha": producer_source_sha,
            "imageDigest": image_digest,
            "authPolicyRevision": AUTH_POLICY_REVISION,
        },
        "fixture": {
            "revision": FIXTURE_REVISION,
            "configDigest": config_digest,
            "configFile": config_path.name,
        },
        "execution": {
            "startedAt": started_at,
            "completedAt": completed_at,
            "maxAgeSeconds": max_age_seconds,
            "etsExitCode": ets_exit_code,
            "runUrl": run_url or None,
            "resultFile": str(result_file),
            "resultDigest": evidence_digest,
        },
        "totals": asdict(totals),
        "rawTotals": raw_values,
        "classTotals": {
            name: asdict(counts) for name, counts in sorted(class_totals.items())
        },
        "infrastructureErrors": infrastructure_errors,
        "observations": observations,
    }
    canonical_bytes = json.dumps(
        payload, sort_keys=True, separators=(",", ":"), ensure_ascii=False
    ).encode("utf-8")
    payload["payloadDigest"] = f"sha256:{hashlib.sha256(canonical_bytes).hexdigest()}"
    return payload, 0 if complete else 2


def write_outputs(payload: dict, summary_path: Path, json_path: Path) -> None:
    totals = payload["totals"]
    success_rate = (100 * totals["passed"] // totals["total"]) if totals["total"] else 0
    rows = []
    for class_name, counts in payload["classTotals"].items():
        rows.append(
            f"| `{class_name}` | {counts['total']} | {counts['passed']} | "
            f"{counts['failed']} | {counts['skipped']} | {counts['canttell']} |"
        )
    errors = payload["infrastructureErrors"]
    json_path.parent.mkdir(parents=True, exist_ok=True)
    summary_path.parent.mkdir(parents=True, exist_ok=True)
    json_path.write_text(
        json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8"
    )
    summary_path.write_text(
        "# OGC API EDR 1.0 CITE Diagnostic Results\n\n"
        "## Summary\n\n"
        f"- **Status**: {payload['status']}\n"
        f"- **Capability Key**: `{payload['capabilityKey']}`\n"
        f"- **Total Tests**: {totals['total']}\n"
        f"- **Executed Tests**: {totals['passed'] + totals['failed']}\n"
        f"- **Passed**: {totals['passed']}\n"
        f"- **Failed**: {totals['failed']}\n"
        f"- **Skipped**: {totals['skipped']}\n"
        f"- **CantTell**: {totals['canttell']}\n"
        f"- **Success Rate**: {success_rate}%\n\n"
        "This is a nightly diagnostic lane. Conformance failures are retained as findings; "
        "missing output, accounting drift, runner errors, stale evidence, provenance mismatches, "
        "and all-skip runs fail closed.\n\n"
        "## Exact class mapping\n\n"
        "| ETS class | Total | Passed | Failed | Skipped | CantTell |\n"
        "|---|---:|---:|---:|---:|---:|\n"
        + ("\n".join(rows) if rows else "| _none_ | 0 | 0 | 0 | 0 | 0 |")
        + "\n\n## Provenance\n\n"
        f"- ETS source commit: `{payload['suite']['sourceCommit']}`\n"
        f"- ETS provenance digest: `{payload['suite']['provenanceDigest']}`\n"
        f"- Server source SHA: `{payload['candidate']['sourceSha']}`\n"
        f"- Producer source SHA: `{payload['candidate']['producerSourceSha']}`\n"
        f"- Server image digest: `{payload['candidate']['imageDigest']}`\n"
        f"- Auth policy revision: `{payload['candidate']['authPolicyRevision']}`\n"
        f"- Fixture revision: `{payload['fixture']['revision']}`\n"
        f"- Config digest: `{payload['fixture']['configDigest']}`\n"
        f"- Raw result digest: `{payload['execution']['resultDigest']}`\n"
        f"- Payload digest: `{payload['payloadDigest']}`\n\n"
        "## Infrastructure/accounting errors\n\n"
        + ("\n".join(f"- {error}" for error in errors) if errors else "- None")
        + "\n",
        encoding="utf-8",
    )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", required=True, type=Path)
    parser.add_argument("--provenance", required=True, type=Path)
    parser.add_argument("--config", required=True, type=Path)
    parser.add_argument("--ets-provenance", required=True, type=Path)
    parser.add_argument("--summary", required=True, type=Path)
    parser.add_argument("--json", required=True, type=Path)
    parser.add_argument("--ets-exit-code", required=True, type=int)
    parser.add_argument("--started-at", required=True)
    parser.add_argument("--completed-at", required=True)
    parser.add_argument("--run-url", default="")
    parser.add_argument(
        "--max-age-seconds", type=int, default=DEFAULT_MAX_AGE_SECONDS
    )
    args = parser.parse_args(argv)
    try:
        payload, exit_code = parse_results(
            args.input,
            args.provenance,
            args.config,
            ets_provenance_path=args.ets_provenance,
            ets_exit_code=args.ets_exit_code,
            started_at=args.started_at,
            completed_at=args.completed_at,
            run_url=args.run_url,
            max_age_seconds=args.max_age_seconds,
        )
        write_outputs(payload, args.summary, args.json)
        return exit_code
    except ValueError as exc:
        print(f"OGC API EDR CITE parsing failed: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
