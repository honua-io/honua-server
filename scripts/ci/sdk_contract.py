#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Compare checked-out SDK declarations without importing or running SDK code."""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
from pathlib import Path
from typing import NamedTuple

SERVER = Path(__file__).resolve().parents[2]
FIXTURES = SERVER / "scripts/ci/fixtures/sdk-contract"
REGISTRY = SERVER / "docs/gis/data/capability-keys.v1.json"


class Layout(NamedTuple):
    fixtures: str
    coverage: str
    collection: str
    header: dict[str, str | int]


LAYOUTS = {
    "dotnet": Layout("tests/Honua.Sdk.Abstractions.Tests/Fixtures/sdk-contract",
                     "contracts/sdk-coverage.v1.json", "coverage",
                     {"schemaVersion": "1.0.0", "sourceRepository": "honua-io/honua-sdk-dotnet"}),
    "python": Layout("tests/fixtures/sdk-contract", "compatibility/sdk-coverage.v1.json", "capabilities",
                     {"schemaVersion": "sdk-coverage.v1"}),
    "js": Layout("packages/sdk/test/fixtures/sdk-contract", "config/sdk-coverage.v1.json", "capabilities",
                 {"schemaVersion": 1, "format": "honua.sdk.sdk-coverage.v1"}),
}


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def verify_fixture(directory: Path) -> str:
    name = "behavior.v1.json"
    expected = digest(FIXTURES / name)
    if digest(directory / name) != expected:
        raise ValueError(f"{directory}: fixture differs from server {expected}")
    if (directory / "behavior.v1.sha256").read_text().split() != [expected, name]:
        raise ValueError(f"{directory}: incorrect fixture pin")
    return expected


def validate_cases(path: Path) -> None:
    fixture = json.loads(path.read_text())
    paging = fixture["paging"]
    ids = paging["ids"]
    if not 0 < paging["serverCap"] < len(ids) or len(ids) != len(set(ids)):
        raise ValueError("paging fixture needs distinct IDs spanning multiple pages")
    if not paging["cases"]:
        raise ValueError("missing paging cases")
    for case in paging["cases"]:
        offset, limit = case["offset"], case["limit"]
        if offset < 0 or (limit is not None and limit < 0):
            raise ValueError("negative paging bound")
        if ids[offset:][:limit] != case["expectedIds"]:
            raise ValueError(f"invalid paging expectation {case}")
    identity = fixture["identity"]
    if (len(set(identity["services"])) < 2
            or identity["storageId"] == identity["serviceLayerIndex"]):
        raise ValueError("identity fixture must distinguish services and storage from service IDs")
    extent = fixture["extent"]
    if extent["xmin"] >= extent["xmax"] or extent["ymin"] >= extent["ymax"]:
        raise ValueError("invalid test bounds")
    if int(fixture["odata"]["largeId"]) < 2**53:
        raise ValueError("expected an ID outside JavaScript safe integer range")
    edit = fixture["edit"]
    outcomes = edit["committedIds"] + edit["failedIds"] + edit["unconfirmedIds"]
    if (len(set(outcomes)) != len(outcomes) or sorted(outcomes) != sorted(edit["requestedIds"])
            or edit["automaticReplayIds"]):
        raise ValueError("each edit needs one outcome and no automatic replay")


def index_by_key(rows: list[dict]) -> dict:
    if not isinstance(rows, list) or not rows:
        raise ValueError("empty or invalid inventory")
    for row in rows:
        if not isinstance(row, dict) or not isinstance(row.get("key"), str) or not row["key"].strip():
            raise ValueError("missing or invalid capability key")
    result = {row["key"]: row for row in rows}
    if len(result) != len(rows):
        raise ValueError("duplicate capability key")
    return result


def load_inventory(path: Path, layout: Layout, keys: set[str]) -> dict:
    document = json.loads(path.read_text())
    if not isinstance(document, dict):
        raise ValueError(f"{path}: invalid inventory")
    for field, expected in layout.header.items():
        value = document.get(field)
        if type(value) is not type(expected) or value != expected:
            raise ValueError(f"{path}: invalid {field}")
    inventory = index_by_key(document.get(layout.collection))
    unknown = inventory.keys() - keys
    if unknown:
        raise ValueError(f"{path}: unregistered keys {sorted(unknown)}")
    for key, row in inventory.items():
        if row.get("status") not in ("partial", "covered"):
            raise ValueError(f"{path}: invalid status for {key}")
        entries = row.get("entrypoints")
        if not isinstance(entries, list) or not entries or not all(isinstance(e, str) and e.strip() for e in entries):
            raise ValueError(f"{path}: missing entry points for {key}")
        if len(entries) != len(set(entries)):
            raise ValueError(f"{path}: duplicate entry points for {key}")
    return inventory


def current_js_version(value: object) -> bool:
    """Current SDK and UI packages use exact SemVer starting at major version 1."""
    numeric = r"(?:0|[1-9][0-9]*)"
    identifier = rf"(?:{numeric}|[0-9]*[A-Za-z-][0-9A-Za-z-]*)"
    version = (rf"[1-9][0-9]*\.{numeric}\.{numeric}(?:-{identifier}(?:\.{identifier})*)?"
               r"(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?")
    return isinstance(value, str) and re.fullmatch(version, value) is not None


def verify_js(root: Path) -> None:
    coverage = json.loads((root / LAYOUTS["js"].coverage).read_text())
    contract = json.loads((root / "config/protocol-certification.v1.json").read_text())
    for role in ("sdk", "ui"):
        package = json.loads((root / "packages" / role / "package.json").read_text())
        if (package["name"] != f"@honua/{role}" or coverage[role]["package"] != package["name"]
                or coverage[role]["version"] != package["version"]):
            raise ValueError(f"wrong JS {role} identity")
    version = coverage["sdk"]["version"]
    if not current_js_version(version) or coverage["ui"]["version"] != version:
        raise ValueError("JS SDK and UI require matching exact versions at major 1 or later")
    if (contract.get("sourceRepository") != "honua-io/honua-sdk-js"
            or contract.get("canonicalClient") != coverage["sdk"]["package"]
            or contract.get("clientVersion") != version):
        raise ValueError("JS protocol client differs from current SDK")
    if digest(root / "config/retired-terms.v1.json") != digest(SERVER / "scripts/ci/retired-terms.v1.json"):
        raise ValueError("JS vocabulary rules differ from server")


def revision(root: Path) -> str:
    return subprocess.check_output(["git", "-C", str(root), "rev-parse", "HEAD"], text=True).strip()


def compare(key: str, inventories: dict) -> dict:
    claims = {name: data.get(key, {"status": "unlisted"}) for name, data in inventories.items()}
    levels = {row["status"] for row in claims.values()} - {"unlisted"}
    return {"key": key, "disagreement": len(levels) > 1, "claims": claims}


def report(roots: dict[str, Path]) -> dict:
    validate_cases(FIXTURES / "behavior.v1.json")
    keys = set(index_by_key(json.loads(REGISTRY.read_text())["capabilities"]))
    verify_js(roots["js"])
    inventories, sources = {}, {}
    for sdk, layout in LAYOUTS.items():
        root = roots[sdk]
        verify_fixture(root / layout.fixtures)
        coverage = root / layout.coverage
        inventories[sdk] = load_inventory(coverage, layout, keys)
        sources[sdk] = {"revision": revision(root), "inventorySha256": digest(coverage)}
    return {
        "schemaVersion": 1, "evidence": "source-declarations", "serverRevision": revision(SERVER),
        "behaviorSha256": verify_fixture(FIXTURES), "registrySha256": digest(REGISTRY), "sources": sources,
        "capabilities": [compare(key, inventories) for key in sorted(keys)],
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    for name in LAYOUTS:
        parser.add_argument(f"--{name}", type=Path, required=True)
    args = parser.parse_args()
    print(json.dumps(report(vars(args)), indent=2, sort_keys=True))


if __name__ == "__main__":
    main()
