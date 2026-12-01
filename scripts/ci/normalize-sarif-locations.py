#!/usr/bin/env python3
"""Ensure every SARIF result carries a non-empty physical artifact location URI.

Trivy SBOM scans emit empty ``artifactLocation.uri`` values for container/SPDX
packages without a repository file path, which GitHub Code Scanning rejects with
``locationFromSarifResult: expected artifact location``.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

DEFAULT_FALLBACK_URI = "eng/security/supported-images.json"


def _default_location(fallback_uri: str) -> dict[str, Any]:
    return {
        "physicalLocation": {
            "artifactLocation": {
                "uri": fallback_uri,
                "uriBaseId": "ROOTPATH",
            },
            "region": {
                "startLine": 1,
                "startColumn": 1,
                "endLine": 1,
                "endColumn": 1,
            },
        }
    }


def _normalize_location(location: Any, fallback_uri: str) -> tuple[dict[str, Any], int]:
    if not isinstance(location, dict):
        return _default_location(fallback_uri), 1
    physical = location.get("physicalLocation")
    if not isinstance(physical, dict):
        updated_loc = {**location, "physicalLocation": _default_location(fallback_uri)["physicalLocation"]}
        return updated_loc, 1
    artifact = physical.get("artifactLocation")
    if not isinstance(artifact, dict):
        new_physical = {**physical, "artifactLocation": {"uri": fallback_uri, "uriBaseId": "ROOTPATH"}}
        return {**location, "physicalLocation": new_physical}, 1
    uri = artifact.get("uri")
    if isinstance(uri, str) and uri.strip():
        return dict(location), 0
    new_artifact = {**artifact, "uri": fallback_uri, "uriBaseId": artifact.get("uriBaseId") or "ROOTPATH"}
    return {**location, "physicalLocation": {**physical, "artifactLocation": new_artifact}}, 1


def _normalize_result(result: Any, fallback_uri: str) -> tuple[Any, int]:
    if not isinstance(result, dict):
        return result, 0
    locations = result.get("locations")
    if not isinstance(locations, list) or not locations:
        return {**result, "locations": [_default_location(fallback_uri)]}, 1
    updated = 0
    normalized: list[dict[str, Any]] = []
    for entry in locations:
        fixed, count = _normalize_location(entry, fallback_uri)
        normalized.append(fixed)
        updated += count
    return {**result, "locations": normalized}, updated


def _normalize_run(run: Any, fallback_uri: str) -> tuple[Any, int]:
    if not isinstance(run, dict) or not isinstance(run.get("results"), list):
        return run, 0
    updated = 0
    normalized_results: list[Any] = []
    for result in run["results"]:
        fixed, count = _normalize_result(result, fallback_uri)
        normalized_results.append(fixed)
        updated += count
    return {**run, "results": normalized_results}, updated


def normalize_sarif_document(document: dict[str, Any], fallback_uri: str) -> tuple[dict[str, Any], int]:
    """Return a copy of the SARIF document with blank artifactLocation URIs populated."""
    uri = fallback_uri.strip()
    if not uri:
        raise ValueError("fallback_uri must be a non-empty relative path")
    runs = document.get("runs")
    if not isinstance(runs, list):
        return dict(document), 0
    updated = 0
    normalized_runs: list[Any] = []
    for run in runs:
        fixed, count = _normalize_run(run, uri)
        normalized_runs.append(fixed)
        updated += count
    return {**document, "runs": normalized_runs}, updated


def normalize_sarif_file(input_path: Path, fallback_uri: str, output_path: Path | None = None) -> int:
    """Read, normalize, and write a SARIF file; return number of locations updated."""
    document = json.loads(input_path.read_text(encoding="utf-8"))
    normalized, updated = normalize_sarif_document(document, fallback_uri)
    target = output_path or input_path
    target.write_text(json.dumps(normalized, indent=2) + "\n", encoding="utf-8")
    return updated


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", required=True, type=Path, help="Input SARIF file path")
    parser.add_argument("--output", type=Path, default=None, help="Optional output path (defaults to in-place)")
    parser.add_argument(
        "--fallback-uri",
        default=DEFAULT_FALLBACK_URI,
        help="Repository-relative URI used when artifactLocation.uri is missing or blank",
    )
    args = parser.parse_args()
    updated = normalize_sarif_file(args.input, args.fallback_uri, args.output)
    print(f"Normalized {updated} SARIF location(s) in {args.output or args.input}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
