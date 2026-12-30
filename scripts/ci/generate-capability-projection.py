#!/usr/bin/env python3
"""Generate the canonical shared capability projection (docs/gis/data/capability-projection.v1.json).

Joins the authored capability definitions, maturity overrides, no-surface allowlist,
runtime CapabilityRegistry descriptors, capability-manifest crosswalk, and required
client-interop pairs into one deterministic projection consumed by:

  * the runtime capability manifest (Honua.Server embedded resource)
  * the generated capability documentation (scripts/ci/generate-capability-concepts.py)
  * the release evidence matrix and validator (scripts/ci/generate-capability-matrix.py)

Separates the four governed capability axes without coupling to volatile per-PR
feature-catalog route/test counts:
  1. Definition (capability key, displayName, category, edition, description, manifestBindings)
  2. Effective availability policy (optInRequired, implementationStatus, manifest routing)
  3. Release maturity (ga, preview, experimental, deferred, planned, internal, live)
  4. Certification contract (required flag, proving/security floors, expected CITE/parity/interop)

Usage:
    python3 scripts/ci/generate-capability-projection.py           # write
    python3 scripts/ci/generate-capability-projection.py --check   # drift gate
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from collections import Counter
from pathlib import Path
from typing import Any, NamedTuple

REPO_ROOT = Path(__file__).resolve().parents[2]
DATA_DIR = REPO_ROOT / "docs" / "gis" / "data"
KEYS_PATH = DATA_DIR / "capability-keys.v1.json"
OVERRIDES_PATH = DATA_DIR / "capability-maturity-overrides.v1.json"
NO_SURFACE_PATH = DATA_DIR / "capability-no-surface-allowlist.v1.json"
CROSSWALK_PATH = DATA_DIR / "capability-manifest-crosswalk.v1.json"
REGISTRY_CS = (
    REPO_ROOT / "src" / "Honua.Core" / "Core" / "Features" / "Capabilities" / "CapabilityRegistry.cs"
)
EXPECTED_PAIRS_PATH = REPO_ROOT / "tests" / "baselines" / "client-compat" / "expected-pairs.json"
OUTPUT_PATH = DATA_DIR / "capability-projection.v1.json"

SCHEMA_VERSION = "1.0.0"
MIN_GA_PROVING_TESTS = 5
MIN_GA_SECURITY_TESTS = 1

COMMENT_RE = re.compile(r"//[^\n]*|/\*.*?\*/", re.DOTALL)
DESCRIPTOR_ROW_RE = re.compile(
    r'\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*([^,]+?)\s*,\s*'
    r"CapabilityKind\.(\w+)\s*,\s*([^,]+?)\s*,\s*CapabilityMaturity\.(\w+)\s*\)"
)
OPT_IN_EXEMPT_RE = re.compile(r"RequiresOptIn\s*=\s*id\s+is\s+not\s*\((?P<body>[^)]+)\)", re.DOTALL)
QUOTED_ID_RE = re.compile(r'"([^"]+)"')
OPT_IN_MATURITIES = frozenset({"internal", "preview", "experimental"})

MATURITY_ORDER = {
    "internal": 0,
    "planned": 1,
    "deferred": 2,
    "experimental": 3,
    "preview": 4,
    "partial": 5,
    "live": 6,
    "ga": 7,
}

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

SOURCE_PATHS = [
    "docs/gis/data/capability-keys.v1.json",
    "docs/gis/data/capability-maturity-overrides.v1.json",
    "docs/gis/data/capability-no-surface-allowlist.v1.json",
    "docs/gis/data/capability-manifest-crosswalk.v1.json",
    "src/Honua.Core/Core/Features/Capabilities/CapabilityRegistry.cs",
    "tests/baselines/client-compat/expected-pairs.json",
]


class _ProjectionInputs(NamedTuple):
    keys_doc: dict[str, Any]
    overrides: dict[str, str]
    no_surface: dict[str, str]
    crosswalk_entries: list[dict[str, Any]]
    registry_meta: dict[str, dict[str, Any]]
    expectations: dict[str, dict[str, list[str]]]


def load_json(path: Path) -> Any:
    return json.loads(path.read_text(encoding="utf-8"))


def parse_registry_manifest_metadata(registry_path: Path = REGISTRY_CS) -> dict[str, dict[str, Any]]:
    """Read manifest descriptor maturity and RequiresOptIn semantics from CapabilityRegistry.cs."""
    source = registry_path.read_text(encoding="utf-8")
    start = source.index("BuildManifestCapabilityDescriptors")
    array = source.index("capabilities =", start)
    end = source.index("];", array)
    block = COMMENT_RE.sub("", source[array:end])

    exempt_match = OPT_IN_EXEMPT_RE.search(source)
    if not exempt_match:
        raise RuntimeError(f"Could not find RequiresOptIn exemption list in {registry_path}")
    exempt_ids = frozenset(QUOTED_ID_RE.findall(exempt_match.group("body")))

    metadata: dict[str, dict[str, Any]] = {}
    for manifest_id, category, _entitlement, kind, _pkg, maturity in DESCRIPTOR_ROW_RE.findall(block):
        tier = maturity.lower()
        metadata[manifest_id] = {
            "category": category,
            "kind": kind,
            "registryMaturity": tier,
            "optInRequired": (tier in OPT_IN_MATURITIES) and (manifest_id not in exempt_ids),
            "implementationStatus": "known-gap" if tier == "planned" else "served",
        }

    expected = len(re.findall(r"CapabilityKind\.", block))
    if len(metadata) != expected:
        raise RuntimeError(
            f"Parsed {len(metadata)} manifest descriptors from {registry_path.name}, expected {expected}"
        )
    return metadata


def load_required_interop_pairs(path: Path = EXPECTED_PAIRS_PATH) -> frozenset[tuple[str, str]]:
    """Return non-nightly expected client/protocol interop pairs."""
    doc = load_json(path)
    return frozenset(
        (row["client_lane"], row["protocol"])
        for row in doc.get("expected_pairs", [])
        if not row.get("nightly_only")
    )


def derive_release_maturity(
    key_entry: dict[str, Any],
    override_maturity: str | None,
    bindings: list[dict[str, Any]],
) -> str:
    """Derive canonical release maturity for one capability key."""
    candidates: list[str] = []
    explicit = (key_entry.get("status") or "").strip().lower()
    if explicit:
        candidates.append(explicit)
    if override_maturity:
        candidates.append(override_maturity.strip().lower())
    for binding in bindings:
        reg = binding.get("registryMaturity", "implemented")
        candidates.append("ga" if reg == "implemented" else reg)
    if not candidates:
        return "ga"
    return min(candidates, key=lambda item: MATURITY_ORDER.get(item, 4))


def _build_manifest_binding(
    cw_entry: dict[str, Any],
    registry_meta: dict[str, dict[str, Any]],
) -> dict[str, Any]:
    manifest_id = cw_entry["manifestId"]
    reg = registry_meta.get(manifest_id)
    if reg is None:
        raise RuntimeError(
            f"Manifest id {manifest_id!r} in capability-manifest-crosswalk.v1.json "
            "was not found in CapabilityRegistry.cs"
        )
    return {
        "manifestId": manifest_id,
        "category": cw_entry["category"],
        "kind": cw_entry["kind"],
        "resolution": cw_entry["resolution"],
        "registryMaturity": reg["registryMaturity"],
        "optInRequired": reg["optInRequired"],
        "implementationStatus": reg["implementationStatus"],
    }


def _index_crosswalk_expectations(
    keys_doc: dict[str, Any],
    required_interop: frozenset[tuple[str, str]],
) -> dict[str, dict[str, list[str]]]:
    crosswalks = keys_doc.get("crosswalks", {})
    unmapped = required_interop - {(row["clientLane"], row["protocol"]) for row in crosswalks.get("interop", [])}
    if unmapped:
        raise RuntimeError(
            "Required client/protocol pairs in expected-pairs.json without a crosswalks.interop row in "
            f"capability-keys.v1.json: {', '.join(sorted('/'.join(pair) for pair in unmapped))}"
        )
    by_key: dict[str, dict[str, list[str]]] = {}
    for cap_key, suites in CAPABILITY_TO_CITE_SUITES.items():
        by_key.setdefault(cap_key, {"cite": [], "parity": [], "required_interop": []})["cite"].extend(suites)
    for row in crosswalks.get("geoservicesCompatMatrix", []):
        bucket = by_key.setdefault(row["capability"], {"cite": [], "parity": [], "required_interop": []})
        bucket["parity"].append(row["serviceId"])
    for row in crosswalks.get("interop", []):
        pair = (row["clientLane"], row["protocol"])
        if pair in required_interop:
            bucket = by_key.setdefault(row["capability"], {"cite": [], "parity": [], "required_interop": []})
            bucket["required_interop"].append(f"{pair[0]}/{pair[1]}")
    return by_key


def _load_projection_inputs() -> _ProjectionInputs:
    keys_doc = load_json(KEYS_PATH)
    overrides = {
        entry["capability"]: entry["maturity"]
        for entry in load_json(OVERRIDES_PATH).get("overrides", [])
    }
    no_surface = {
        entry["capability"]: entry["reasonCode"]
        for entry in load_json(NO_SURFACE_PATH).get("noSurfaceCapabilities", [])
    }
    crosswalk_entries = load_json(CROSSWALK_PATH).get("entries", [])
    registry_meta = parse_registry_manifest_metadata(REGISTRY_CS)
    required_interop = load_required_interop_pairs(EXPECTED_PAIRS_PATH)
    expectations = _index_crosswalk_expectations(keys_doc, required_interop)
    return _ProjectionInputs(keys_doc, overrides, no_surface, crosswalk_entries, registry_meta, expectations)


def _build_capability_records(inputs: _ProjectionInputs) -> list[dict[str, Any]]:
    bindings_by_key: dict[str, list[dict[str, Any]]] = {}
    for cw_entry in inputs.crosswalk_entries:
        cap_key = cw_entry.get("capability")
        if cap_key:
            bindings_by_key.setdefault(cap_key, []).append(
                _build_manifest_binding(cw_entry, inputs.registry_meta)
            )
    records: list[dict[str, Any]] = []
    for key_entry in sorted(inputs.keys_doc["capabilities"], key=lambda item: item["key"]):
        key = key_entry["key"]
        bindings = sorted(bindings_by_key.get(key, []), key=lambda item: item["manifestId"])
        ns_entry = inputs.no_surface.get(key)
        release_maturity = derive_release_maturity(key_entry, inputs.overrides.get(key), bindings)
        cw_lists = inputs.expectations.get(key, {"cite": [], "parity": [], "required_interop": []})
        required = release_maturity == "ga" and ns_entry is None
        record: dict[str, Any] = {
            "key": key,
            "category": key_entry["category"],
            "edition": key_entry["edition"],
            "releaseMaturity": release_maturity,
            "manifestBindings": bindings,
            "certificationPolicy": {
                "required": required,
                "minProvingTests": MIN_GA_PROVING_TESTS if required else 0,
                "minSecurityTests": MIN_GA_SECURITY_TESTS if required else 0,
                "expectedCiteSuites": sorted(set(cw_lists["cite"])),
                "expectedParityServices": sorted(set(cw_lists["parity"])),
                "requiredInteropPairs": sorted(set(cw_lists["required_interop"])),
            },
        }
        if ns_entry is not None:
            record["noSurfaceReasonCode"] = ns_entry
        records.append(record)
    return records


def _build_manifest_projection(
    inputs: _ProjectionInputs,
    cap_by_key: dict[str, dict[str, Any]],
) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    for cw_entry in sorted(inputs.crosswalk_entries, key=lambda item: item["manifestId"]):
        binding = _build_manifest_binding(cw_entry, inputs.registry_meta)
        cap_key = cw_entry.get("capability")
        cap = cap_by_key.get(cap_key) if cap_key else None
        if cap is not None:
            release_maturity = cap["releaseMaturity"]
            cert_required = cap["certificationPolicy"]["required"]
        elif binding["resolution"] == "declared-gap":
            release_maturity = "planned"
            cert_required = False
        else:
            reg = binding["registryMaturity"]
            release_maturity = "ga" if reg == "implemented" else reg
            cert_required = False
        rows.append(
            {
                "manifestId": binding["manifestId"],
                "capabilityKey": cap_key,
                "resolution": binding["resolution"],
                "category": binding["category"],
                "kind": binding["kind"],
                "registryMaturity": binding["registryMaturity"],
                "releaseMaturity": release_maturity,
                "optInRequired": binding["optInRequired"],
                "implementationStatus": binding["implementationStatus"],
                "certificationRequired": cert_required,
            }
        )
    return rows


def build_projection() -> dict[str, Any]:
    inputs = _load_projection_inputs()
    capabilities = _build_capability_records(inputs)
    cap_by_key = {cap["key"]: cap for cap in capabilities}
    manifest_projection = _build_manifest_projection(inputs, cap_by_key)
    maturity_counts = Counter(cap["releaseMaturity"] for cap in capabilities)
    return {
        "schemaVersion": SCHEMA_VERSION,
        "generator": "scripts/ci/generate-capability-projection.py",
        "description": (
            "Shared canonical capability projection unifying definition, effective availability "
            "policy, release maturity, and certification contracts for the runtime capability "
            "manifest, generated capability docs, and release evidence matrix."
        ),
        "sources": list(SOURCE_PATHS),
        "summary": {
            "capabilityCount": len(capabilities),
            "manifestIdCount": len(manifest_projection),
            "gaCapabilityCount": maturity_counts.get("ga", 0),
            "certificationRequiredCount": sum(
                1 for cap in capabilities if cap["certificationPolicy"]["required"]
            ),
            "byReleaseMaturity": dict(sorted(maturity_counts.items())),
        },
        "capabilities": capabilities,
        "manifestProjection": manifest_projection,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Fail if committed projection is stale")
    parser.add_argument("--output", type=Path, default=OUTPUT_PATH, help="Output JSON path")
    args = parser.parse_args(argv)

    projection = build_projection()
    rendered = json.dumps(projection, indent=2, ensure_ascii=False) + "\n"
    if args.check:
        if not args.output.exists() or args.output.read_text(encoding="utf-8") != rendered:
            print(
                f"::error::{args.output} is stale. Run "
                "'python3 scripts/ci/generate-capability-projection.py' and commit the result.",
                file=sys.stderr,
            )
            return 1
        summary = projection["summary"]
        print(
            f"capability projection is current: {summary['capabilityCount']} capabilities, "
            f"{summary['manifestIdCount']} manifest ids, "
            f"{summary['certificationRequiredCount']} certification-required GA capabilities."
        )
        return 0

    args.output.write_bytes(rendered.encode("utf-8"))
    summary = projection["summary"]
    print(
        f"Wrote {args.output.name}: {summary['capabilityCount']} capabilities, "
        f"{summary['manifestIdCount']} manifest ids, "
        f"{summary['certificationRequiredCount']} certification-required GA capabilities."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
