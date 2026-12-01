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
        location["physicalLocation"] = _default_location(fallback_uri)["physicalLocation"]
        return location, 1
    artifact = physical.get("artifactLocation")
    if not isinstance(artifact, dict):
        physical["artifactLocation"] = {"uri": fallback_uri, "uriBaseId": "ROOTPATH"}
        return location, 1
    uri = artifact.get("uri")
    if isinstance(uri, str) and uri.strip():
        return location, 0
    artifact["uri"] = fallback_uri
    artifact.setdefault("uriBaseId", "ROOTPATH")
    return location, 1


def _normalize_result(result: Any, fallback_uri: str) -> int:
    if not isinstance(result, dict):
        return 0
    locations = result.get("locations")
    if not isinstance(locations, list) or not locations:
        result["locations"] = [_default_location(fallback_uri)]
        return 1
    updated = 0
    normalized: list[dict[str, Any]] = []
    for entry in locations:
        fixed, count = _normalize_location(entry, fallback_uri)
        normalized.append(fixed)
        updated += count
    result["locations"] = normalized
    return updated


def normalize_sarif_document(document: dict[str, Any], fallback_uri: str) -> int:
    """Populate missing or blank artifactLocation URIs in-place; return update count."""
    uri = fallback_uri.strip()
    if not uri:
        raise ValueError("fallback_uri must be a non-empty relative path")
    runs = document.get("runs")
    if not isinstance(runs, list):
        return 0
    updated = 0
    for run in runs:
        results = run.get("results") if isinstance(run, dict) else None
        if not isinstance(results, list):
            continue
        for result in results:
            updated += _normalize_result(result, uri)
    return updated


def normalize_sarif_file(input_path: Path, fallback_uri: str, output_path: Path | None = None) -> int:
    """Read, normalize, and write a SARIF file; return number of locations updated."""
    document = json.loads(input_path.read_text(encoding="utf-8"))
    updated = normalize_sarif_document(document, fallback_uri)
    target = output_path or input_path
    target.write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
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
