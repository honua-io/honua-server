#!/usr/bin/env python3
"""Validate the proposed GeoZarr conventions profile and conformance cell.

Pure stdlib offline validator. Does not claim GeoZarr conformance and does not
alter the frozen CNG evidence denominator.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from pathlib import Path

ROOT_MARKER = "Honua.sln"
PROFILE_RELATIVE_PATH = "docs/gis/data/geozarr-conventions-profile.v1.json"
CAPABILITY_MATRIX_RELATIVE_PATH = "docs/gis/data/capability-matrix.v1.json"
SCHEMA_ID = "honua.geozarr-conventions-profile/v1"
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
CHECK_ID_RE = re.compile(r"^GEOZARR-\d{2}$")
VALID_STATUSES = frozenset({"not-implemented", "partial", "implemented"})
REQUIRED_FACETS = frozenset(
    {
        "zarr-core-format",
        "spatial-crs-attributes",
        "multiscales-metadata",
        "tile-matrix-set",
        "discovery-advertising",
        "negative-rejection",
    }
)


def canonical_json_digest(value: object) -> str:
    encoded = json.dumps(
        value, sort_keys=True, separators=(",", ":"), ensure_ascii=False
    ).encode("utf-8")
    return "sha256:" + hashlib.sha256(encoded).hexdigest()


def repository_root(start: Path) -> Path:
    current = start.resolve()
    for candidate in (current, *current.parents):
        if (candidate / ROOT_MARKER).is_file():
            return candidate
    raise SystemExit(f"unable to locate {ROOT_MARKER} above {start}")


def _validate_header(document: dict) -> list[str]:
    problems: list[str] = []
    if document.get("schema") != SCHEMA_ID:
        problems.append(f"schema must be {SCHEMA_ID}")
    if document.get("status") not in {"proposed", "diagnostic"}:
        problems.append("status must be 'proposed' or 'diagnostic'")
    if not str(document.get("trackingIssue", "")).startswith(
        "https://github.com/honua-io/honua-server/issues/"
    ):
        problems.append("trackingIssue must reference a honua-server issue")
    return problems


def _validate_revision(document: dict, profile: dict) -> list[str]:
    expected_revision = canonical_json_digest(profile)
    recorded_revision = document.get("profileRevision", "")
    if not DIGEST_RE.fullmatch(recorded_revision):
        return ["profileRevision must be a sha256:<64 hex> digest"]
    if recorded_revision != expected_revision:
        return [
            f"profileRevision drift: document={recorded_revision} recomputed={expected_revision}"
        ]
    return []


def _validate_boundary(profile: dict, root: Path) -> tuple[bool, list[str]]:
    boundary = profile.get("qualificationBoundary")
    if not isinstance(boundary, dict):
        return False, ["profile.qualificationBoundary must be an object"]
    problems: list[str] = []
    claims = boundary.get("claimsConformance") is True
    if boundary.get("includedInFrozenCngDenominator") is not False:
        problems.append("qualificationBoundary.includedInFrozenCngDenominator must be false")
    cap_key = boundary.get("capabilityKey", "")
    matrix_path = root / CAPABILITY_MATRIX_RELATIVE_PATH
    if not matrix_path.is_file():
        problems.append(f"missing capability matrix: {CAPABILITY_MATRIX_RELATIVE_PATH}")
    else:
        matrix = json.loads(matrix_path.read_text(encoding="utf-8"))
        known_keys = {row["key"] for row in matrix.get("capabilities", [])}
        if cap_key not in known_keys:
            problems.append(f"unknown qualificationBoundary.capabilityKey: {cap_key!r}")
    return claims, problems


def _validate_facets(facets: list[dict]) -> tuple[set[str], list[str], list[str]]:
    seen: set[str] = set()
    incomplete: list[str] = []
    problems: list[str] = []
    for entry in facets:
        fid = entry.get("id", "")
        if fid in seen:
            problems.append(f"duplicate facet id: {fid}")
        seen.add(fid)
        status = entry.get("status", "")
        if status not in VALID_STATUSES:
            problems.append(f"facet[{fid}]: invalid status {status!r}")
        elif status != "implemented":
            incomplete.append(fid)
            if not str(entry.get("currentGap", "")).strip():
                problems.append(f"facet[{fid}]: non-implemented facet requires currentGap")
        if not str(entry.get("requirement", "")).strip():
            problems.append(f"facet[{fid}]: missing requirement")
    missing = sorted(REQUIRED_FACETS - seen)
    if missing:
        problems.append(f"missing required GeoZarr facets: {missing}")
    return seen, incomplete, problems


def _validate_conformance_cell(cell: object, seen_facets: set[str]) -> list[str]:
    if not isinstance(cell, dict):
        return ["profile.conformanceCell must be an object"]
    problems: list[str] = []
    if cell.get("mode") not in {"diagnostic", "proposed"}:
        problems.append("conformanceCell.mode must be 'proposed' or 'diagnostic'")
    seen_checks: set[str] = set()
    covered: set[str] = set()
    for check in cell.get("checks", []):
        cid = check.get("id", "")
        if not CHECK_ID_RE.fullmatch(cid):
            problems.append(f"invalid conformance check id: {cid!r}")
        if cid in seen_checks:
            problems.append(f"duplicate conformance check id: {cid}")
        seen_checks.add(cid)
        cfacet = check.get("facet", "")
        if cfacet not in seen_facets:
            problems.append(f"check[{cid}]: unknown facet {cfacet!r}")
        else:
            covered.add(cfacet)
        if not str(check.get("assertion", "")).strip():
            problems.append(f"check[{cid}]: missing assertion")
        if check.get("noSilentFallback") is not True:
            problems.append(f"check[{cid}]: noSilentFallback must be true")
    uncovered = sorted(REQUIRED_FACETS - covered)
    if uncovered:
        problems.append(f"conformanceCell missing checks for facets: {uncovered}")
    return problems


def validate(document: dict, root: Path) -> list[str]:
    problems = _validate_header(document)
    profile = document.get("profile")
    if not isinstance(profile, dict):
        return problems + ["profile must be an object"]
    problems.extend(_validate_revision(document, profile))
    claims_conformance, boundary_problems = _validate_boundary(profile, root)
    problems.extend(boundary_problems)
    seen_facets, incomplete, facet_problems = _validate_facets(
        profile.get("requiredFacets", [])
    )
    problems.extend(facet_problems)
    if claims_conformance and incomplete:
        problems.append(
            f"claimsConformance cannot be true while facets are incomplete: {sorted(incomplete)}"
        )
    cell = profile.get("conformanceCell")
    if claims_conformance and isinstance(cell, dict) and cell.get("mode") in {"proposed", "diagnostic"}:
        problems.append(
            f"claimsConformance cannot be true while conformanceCell.mode is {cell.get('mode')!r}"
        )
    problems.extend(_validate_conformance_cell(cell, seen_facets))
    return problems


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=None)
    parser.add_argument("--profile", type=Path, default=None)
    parser.add_argument("--print-revision", action="store_true")
    args = parser.parse_args(argv)
    root = args.root or repository_root(Path(__file__).parent)
    profile_path = args.profile or (root / PROFILE_RELATIVE_PATH)
    try:
        document = json.loads(profile_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        print(f"FAIL {profile_path}: {exc}", file=sys.stderr)
        return 2
    if args.print_revision:
        print(canonical_json_digest(document["profile"]))
        return 0
    problems = validate(document, root)
    if problems:
        print(f"FAIL {len(problems)} geozarr profile problem(s):", file=sys.stderr)
        for problem in problems:
            print(f"  - {problem}", file=sys.stderr)
        return 1
    print(f"OK   {PROFILE_RELATIVE_PATH}")
    print(f"     profileRevision {document['profileRevision']}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
