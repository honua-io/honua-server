#!/usr/bin/env python3
"""Executable GeoZarr conventions conformance cell (GEOZARR-01 through GEOZARR-06).

Generates deterministic pinned GeoZarr v3 multiscale and fail-closed negative fixtures
and evaluates Honua's emitted consumer evidence against independent formula and
metadata oracles. Preserves claimsConformance=false and does not modify the frozen
CNG denominator.
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import json
import math
import shutil
import struct
import sys
from pathlib import Path
from typing import Any

CELL_SCHEMA = "honua.geozarr-conventions-cell/v1"
CELL_ID = "geozarr-conventions-v1"
POSITIVE_ROOT = "geozarr-multiscale-v1.zarr"

PROJ_UUID = "f17cb550-5864-4468-aeb7-f3180cfb622f"
SPATIAL_UUID = "689b58e2-cf7b-45e0-9fff-9cfc0883d6b4"
MULTISCALES_UUID = "d35379db-88df-4056-af3a-620245f8e347"

EXPECTED_SRID = 3857
EXPECTED_PROJ_CODE = "EPSG:3857"
EXPECTED_BBOX = [0.0, 0.0, 64000.0, 64000.0]
EXPECTED_TRANSFORM = [1000.0, 0.0, 0.0, 0.0, -1000.0, 64000.0]
OGC_STANDARD_PIXEL_METERS = 0.00028

LEVEL_SPECS = (
    {"asset": "0", "rows": 64, "cols": 64, "chunk": 32, "res": 1000.0, "derived_from": None, "scale": None, "level_id": 0},
    {"asset": "1", "rows": 32, "cols": 32, "chunk": 32, "res": 2000.0, "derived_from": "0", "scale": [2.0, 2.0], "level_id": 1},
    {"asset": "2", "rows": 16, "cols": 16, "chunk": 16, "res": 4000.0, "derived_from": "1", "scale": [2.0, 2.0], "level_id": 2},
)

NEGATIVE_EXPECTATIONS = {
    "unknown-convention": "geozarr.convention.unsupported",
    "crs-conflict": "geozarr.crs.conflict",
    "path-traversal": "geozarr.asset.unsafe-path",
    "singular-transform": "geozarr.transform.invalid",
}


def sample_formula(level_id: int, row: int, col: int) -> float:
    return float(level_id * 10000 + row * 100 + col)


def _write_json(path: Path, payload: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, indent=2, sort_keys=True), encoding="utf-8")


def _write_v3_array(array_dir: Path, spec: dict[str, Any]) -> None:
    rows, cols, chunk = spec["rows"], spec["cols"], spec["chunk"]
    res = spec["res"]
    zarr_json = {
        "zarr_format": 3,
        "node_type": "array",
        "shape": [rows, cols],
        "data_type": "float32",
        "chunk_grid": {"name": "regular", "configuration": {"chunk_shape": [chunk, chunk]}},
        "chunk_key_encoding": {"name": "default", "configuration": {"separator": "/"}},
        "fill_value": "NaN",
        "codecs": [
            {"name": "bytes", "configuration": {"endian": "little"}},
            {"name": "gzip", "configuration": {"level": 1}},
        ],
        "dimension_names": ["y", "x"],
        "attributes": {
            "spatial:dimensions": ["y", "x"],
            "spatial:shape": [rows, cols],
            "spatial:transform": [res, 0.0, 0.0, 0.0, -res, 64000.0],
            "spatial:bbox": list(EXPECTED_BBOX),
        },
    }
    _write_json(array_dir / "zarr.json", zarr_json)
    for cr in range(math.ceil(rows / chunk)):
        for cc in range(math.ceil(cols / chunk)):
            buf = bytearray()
            for r in range(chunk):
                for c in range(chunk):
                    gr, gc = cr * chunk + r, cc * chunk + c
                    val = sample_formula(spec["level_id"], gr, gc) if gr < rows and gc < cols else float("nan")
                    buf.extend(struct.pack("<f", val))
            chunk_path = array_dir / "c" / str(cr) / str(cc)
            chunk_path.parent.mkdir(parents=True, exist_ok=True)
            chunk_path.write_bytes(gzip.compress(bytes(buf), compresslevel=1))


def generate_geozarr_fixtures(output_dir: Path) -> Path:
    output_dir.mkdir(parents=True, exist_ok=True)
    positive_dir = output_dir / POSITIVE_ROOT
    if positive_dir.exists():
        shutil.rmtree(positive_dir)

    layout = []
    for spec in LEVEL_SPECS:
        entry: dict[str, Any] = {"asset": spec["asset"]}
        if spec["derived_from"] is not None:
            entry["derived_from"] = spec["derived_from"]
            entry["resampling_method"] = "average"
        if spec["scale"] is not None:
            entry["transform"] = {"scale": spec["scale"], "translation": [0.0, 0.0]}
        layout.append(entry)
        _write_v3_array(positive_dir / spec["asset"], spec)

    root_zarr = {
        "zarr_format": 3,
        "node_type": "group",
        "attributes": {
            "zarr_conventions": [
                {"uuid": PROJ_UUID, "name": "proj"},
                {"uuid": SPATIAL_UUID, "name": "spatial"},
                {"uuid": MULTISCALES_UUID, "name": "multiscales"},
            ],
            "proj:code": EXPECTED_PROJ_CODE,
            "spatial:dimensions": ["y", "x"],
            "spatial:transform": list(EXPECTED_TRANSFORM),
            "spatial:bbox": list(EXPECTED_BBOX),
            "spatial:shape": [64, 64],
            "spatial:registration": "pixel",
            "multiscales": {"resampling_method": "average", "layout": layout},
        },
    }
    _write_json(positive_dir / "zarr.json", root_zarr)
    _generate_negative_fixtures(output_dir)
    return positive_dir


NEGATIVE_FIXTURE_PAYLOADS: dict[str, dict[str, Any]] = {
    "geozarr-negative-unknown-convention.zarr": {
        "zarr_format": 3,
        "node_type": "group",
        "attributes": {
            "zarr_conventions": [{"uuid": "00000000-0000-0000-0000-000000000000", "name": "unknown-required"}],
            "proj:code": EXPECTED_PROJ_CODE,
        },
    },
    "geozarr-negative-crs-conflict.zarr": {
        "zarr_format": 3,
        "node_type": "group",
        "attributes": {
            "zarr_conventions": [{"uuid": PROJ_UUID, "name": "proj"}],
            "proj:code": "EPSG:3857",
            "proj:wkt2": 'GEOGCRS["WGS 84",ID["EPSG",4326]]',
        },
    },
    "geozarr-negative-path-traversal.zarr": {
        "zarr_format": 3,
        "node_type": "group",
        "attributes": {
            "zarr_conventions": [{"uuid": MULTISCALES_UUID, "name": "multiscales"}],
            "multiscales": {"layout": [{"asset": "../other-tenant/secret"}]},
        },
    },
    "geozarr-negative-singular-transform.zarr": {
        "zarr_format": 3,
        "node_type": "group",
        "attributes": {
            "zarr_conventions": [{"uuid": SPATIAL_UUID, "name": "spatial"}],
            "spatial:dimensions": ["y", "x"],
            "spatial:transform": [0.0, 0.0, 0.0, 0.0, 0.0, 0.0],
        },
    },
}


def _generate_negative_fixtures(output_dir: Path) -> None:
    for name, payload in NEGATIVE_FIXTURE_PAYLOADS.items():
        target = output_dir / name
        if target.exists():
            shutil.rmtree(target)
        _write_json(target / "zarr.json", payload)


def _check_geozarr_01(positive: dict[str, Any]) -> tuple[bool, str]:
    subset = positive.get("core_subset") or {}
    expected = [sample_formula(0, r, c) for r in range(2, 6) for c in range(3, 7)]
    values = subset.get("values") or []
    if positive.get("zarr_format") != 3 or subset.get("shape") != [4, 4] or subset.get("data_type") != "<f4":
        return False, "core Zarr v3 metadata/shape/dtype mismatch"
    if len(values) != len(expected) or any(abs(a - b) > 1e-5 for a, b in zip(values, expected)):
        return False, "decoded subset values diverge from independent formula oracle"
    return True, "Zarr v3 metadata and 4x4 subset match independent oracle"


def _check_geozarr_02(positive: dict[str, Any]) -> tuple[bool, str]:
    spatial = positive.get("spatial") or {}
    if spatial.get("proj_code") != EXPECTED_PROJ_CODE or spatial.get("resolved_srid") != EXPECTED_SRID:
        return False, "proj:code or resolved SRID mismatch"
    if spatial.get("spatial_dimensions") != ["y", "x"]:
        return False, "spatial:dimensions mismatch"
    if spatial.get("affine_transform") != EXPECTED_TRANSFORM or spatial.get("spatial_bbox") != EXPECTED_BBOX:
        return False, "spatial:transform or spatial:bbox round-trip mismatch"
    return True, "CRS, affine transform, and bbox round-trip cleanly"


def _check_geozarr_03(positive: dict[str, Any]) -> tuple[bool, str]:
    layout = (positive.get("multiscales") or {}).get("layout") or []
    if len(layout) != len(LEVEL_SPECS):
        return False, f"expected {len(LEVEL_SPECS)} multiscale levels, got {len(layout)}"
    for actual, expected in zip(layout, LEVEL_SPECS):
        if (actual.get("asset") != expected["asset"]
                or actual.get("shape") != [expected["rows"], expected["cols"]]
                or abs(float(actual.get("resolution_x", 0)) - expected["res"]) > 1e-6
                or abs(float(actual.get("resolution_y", 0)) - expected["res"]) > 1e-6):
            return False, f"multiscale level {expected['asset']} descriptor mismatch"
    return True, "all 3 multiscale levels enumerated with consistent shape and scale"


def _check_geozarr_04(positive: dict[str, Any]) -> tuple[bool, str]:
    tms = positive.get("tile_matrix_set") or {}
    matrices = tms.get("tile_matrices") or []
    if len(matrices) != len(LEVEL_SPECS):
        return False, "tile_matrix_set level count disagrees with multiscales"
    expected_resolutions = sorted((spec["res"] for spec in LEVEL_SPECS), reverse=True)
    for matrix, expected_res in zip(matrices, expected_resolutions):
        expected_sd = expected_res / OGC_STANDARD_PIXEL_METERS
        if (abs(float(matrix.get("cell_size", 0)) - expected_res) > 1e-6
                or abs(float(matrix.get("scale_denominator", 0)) - expected_sd) > 1e-2):
            return False, "tile_matrix cell_size or scale_denominator mismatch"
    selection = positive.get("tile_selection") or {}
    coarse = selection.get("coarse") or {}
    fine = selection.get("fine") or {}
    if coarse.get("selected_asset") != "2" or coarse.get("level0_chunks_delta") != 0 or coarse.get("level2_chunks_delta", 0) < 1:
        return False, "coarse tile did not exclusively select and read overview level 2"
    if fine.get("selected_asset") != "0" or fine.get("level0_chunks_delta", 0) < 1:
        return False, "fine tile did not select and read full-resolution level 0"
    return True, "TMS matches multiscale scales and overview selection prunes level 0 reads"


def _check_geozarr_05(positive: dict[str, Any]) -> tuple[bool, str]:
    discovery = positive.get("discovery") or {}
    roles = discovery.get("asset_roles") or []
    levels = discovery.get("resolution_levels") or []
    if (discovery.get("proj_code") != EXPECTED_PROJ_CODE
            or discovery.get("proj_epsg") != EXPECTED_SRID
            or discovery.get("proj_bbox") != EXPECTED_BBOX
            or discovery.get("proj_transform") != EXPECTED_TRANSFORM):
        return False, "discovery CRS/transform/bbox disagrees with GeoZarr source"
    if "data" not in roles or "geozarr" not in roles:
        return False, "discovery asset roles missing 'data' or 'geozarr'"
    if len(levels) != len(LEVEL_SPECS):
        return False, "discovery resolution levels count mismatch"
    return True, "STAC/OGC discovery metadata matches CRS, bounds, roles, and levels"


def _check_geozarr_06(evidence: dict[str, Any]) -> tuple[bool, str]:
    rows = {row.get("name"): row for row in (evidence.get("negative_rejections") or [])}
    for name, expected_code in NEGATIVE_EXPECTATIONS.items():
        row = rows.get(name)
        if not row or row.get("rejected") is not True or row.get("reason_code") != expected_code:
            return False, f"negative control '{name}' was not rejected with {expected_code}"
    return True, "all 4 negative controls failed closed with explicit GeoZarr reason codes"


def evaluate_geozarr_cell(evidence: dict[str, Any]) -> dict[str, Any]:
    positive = evidence.get("positive") or {}
    checks_spec = (
        ("GEOZARR-01", "zarr-core-format", _check_geozarr_01(positive)),
        ("GEOZARR-02", "spatial-crs-attributes", _check_geozarr_02(positive)),
        ("GEOZARR-03", "multiscales-metadata", _check_geozarr_03(positive)),
        ("GEOZARR-04", "tile-matrix-set", _check_geozarr_04(positive)),
        ("GEOZARR-05", "discovery-advertising", _check_geozarr_05(positive)),
        ("GEOZARR-06", "negative-rejection", _check_geozarr_06(evidence)),
    )
    checks = [
        {"id": cid, "facet": facet, "result": "pass" if ok else "fail", "detail": detail}
        for cid, facet, (ok, detail) in checks_spec
    ]
    overall = "pass" if all(c["result"] == "pass" for c in checks) else "fail"
    body = {
        "schema": CELL_SCHEMA,
        "cell_id": CELL_ID,
        "claims_conformance": False,
        "included_in_frozen_cng_denominator": False,
        "result": overall,
        "checks": checks,
    }
    canonical = json.dumps(body, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    body["evidence_digest"] = "sha256:" + hashlib.sha256(canonical).hexdigest()
    return body


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    gen = sub.add_parser("generate")
    gen.add_argument("--output", required=True, type=Path)
    ev = sub.add_parser("evaluate")
    ev.add_argument("--evidence", required=True, type=Path)
    ev.add_argument("--output", type=Path, default=None)
    args = parser.parse_args(argv)

    if args.command == "generate":
        target = generate_geozarr_fixtures(args.output)
        print(f"generated GeoZarr conformance fixtures in {target.parent}")
        return 0

    evidence = json.loads(args.evidence.read_text(encoding="utf-8"))
    report = evaluate_geozarr_cell(evidence)
    if args.output is not None:
        _write_json(args.output, report)
    print(json.dumps(report, indent=2))
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
