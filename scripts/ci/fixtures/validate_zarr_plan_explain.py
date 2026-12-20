#!/usr/bin/env python3
"""Validate server-authored Zarr tile plan/explain v1 payloads."""

from __future__ import annotations

import argparse
import copy
import json
import re
import sys
import unittest
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[3]
DEFAULT_SCHEMA_PATH = ROOT / "docs/developer/api-specs/zarr-tile-plan-explain.v1.schema.json"

SCHEMA_CONST = "honua.zarr-tile-plan-explain/v1"
SCHEMA_ID = "https://honua.io/spec/zarr/tile-plan-explain/v1.schema.json"
STORE_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")
MAX_CHUNKS = 4096
MAX_DECODED_BYTES = 256 * 1024 * 1024
MAX_COMPRESSED_BYTES = 257 * 1024 * 1024
MAX_CONCURRENT_READS = 8
FORBIDDEN_KEYS = {
    "authorization",
    "bucket",
    "connection_string",
    "filesystem_path",
    "secret",
    "storage_uri",
    "token",
    "x-api-key",
}
REFUSAL_CODES = {
    "chunk_limit_exceeded",
    "decoded_byte_limit_exceeded",
    "compressed_byte_limit_exceeded",
    "unsupported_codec",
    "crs_mismatch",
    "ambiguous_store",
    "variable_not_found",
    "axis_out_of_range",
    "not_found",
}
REQUIRED_TOP = {"schema", "request", "store_selection", "decision", "reads", "totals"}


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _reject_forbidden(obj: Any, path: str = "$") -> None:
    if isinstance(obj, dict):
        for key, value in obj.items():
            if key.lower() in FORBIDDEN_KEYS:
                raise ValueError(f"forbidden internal/secret field {key!r} at {path}")
            _reject_forbidden(value, f"{path}.{key}")
    elif isinstance(obj, list):
        for idx, item in enumerate(obj):
            _reject_forbidden(item, f"{path}[{idx}]")


def validate_schema_file(schema_path: Path = DEFAULT_SCHEMA_PATH) -> dict[str, Any]:
    schema = json.loads(schema_path.read_text(encoding="utf-8"))
    if schema.get("$schema") != "https://json-schema.org/draft/2020-12/schema":
        raise ValueError("schema must declare JSON Schema draft 2020-12")
    if schema.get("$id") != SCHEMA_ID:
        raise ValueError(f"schema $id must equal {SCHEMA_ID}")
    if schema.get("additionalProperties") is not False:
        raise ValueError("root schema must set additionalProperties=false")
    if set(schema.get("required", [])) != REQUIRED_TOP:
        raise ValueError("schema required keys drift from validator")
    try:
        import jsonschema  # type: ignore

        jsonschema.Draft202012Validator.check_schema(schema)
    except ImportError:
        pass
    return schema


def _validate_request(req: Any) -> None:
    if not isinstance(req, dict):
        raise ValueError("request must be an object")
    if set(req) - {"layer_id", "request_kind", "tile", "window", "variable", "datetime", "elevation"}:
        raise ValueError("request has unknown properties")
    if not isinstance(req.get("layer_id"), str) or not 1 <= len(req["layer_id"]) <= 128:
        raise ValueError("request.layer_id must be a non-empty string")
    kind = req.get("request_kind")
    if kind == "tile":
        tile = req.get("tile")
        if not isinstance(tile, dict) or set(tile) != {"tile_matrix_set_id", "z", "x", "y"}:
            raise ValueError("tile request requires exact request.tile fields")
        if not isinstance(tile["tile_matrix_set_id"], str) or not 1 <= len(tile["tile_matrix_set_id"]) <= 64:
            raise ValueError("request.tile.tile_matrix_set_id is invalid")
        if not all(_is_int(tile[k]) and tile[k] >= 0 for k in ("z", "x", "y")):
            raise ValueError("request.tile z/x/y must be non-negative integers")
    elif kind == "window":
        win = req.get("window")
        if not isinstance(win, dict) or set(win) != {"bbox", "crs"}:
            raise ValueError("window request requires exact request.window fields")
        bbox = win["bbox"]
        if not isinstance(bbox, list) or len(bbox) != 4 or not all(isinstance(v, (int, float)) and not isinstance(v, bool) for v in bbox):
            raise ValueError("request.window.bbox must be 4 numbers")
        if not isinstance(win["crs"], str) or not 1 <= len(win["crs"]) <= 128:
            raise ValueError("request.window.crs is invalid")
    else:
        raise ValueError("request.request_kind must be 'tile' or 'window'")


def _validate_store_selection(sel: Any, outcome: Any, reason_codes: set[str]) -> None:
    keys = {"store_id", "zarr_format", "selection_reason", "candidate_store_ids"}
    if not isinstance(sel, dict) or set(sel) != keys:
        raise ValueError("store_selection has missing or unknown properties")
    store_id, candidates, zfmt, reason = sel["store_id"], sel["candidate_store_ids"], sel["zarr_format"], sel["selection_reason"]
    if not isinstance(candidates, list) or not all(isinstance(c, str) and STORE_ID_RE.fullmatch(c) for c in candidates) or len(set(candidates)) != len(candidates):
        raise ValueError("store_selection.candidate_store_ids must contain unique opaque identifiers")
    if reason == "unresolved":
        if store_id is not None or zfmt is not None or outcome != "refuse" or not (reason_codes & {"not_found", "ambiguous_store"}):
            raise ValueError("unresolved store_selection is only valid for not_found or ambiguous_store refusals")
        return
    if reason not in {"explicit-store-id", "single-store", "default-primary"} or zfmt not in {"v2", "v3"}:
        raise ValueError("store_selection has invalid selection_reason or zarr_format")
    if not isinstance(store_id, str) or not STORE_ID_RE.fullmatch(store_id) or not candidates or store_id not in candidates:
        raise ValueError("store_selection.store_id must be present in candidate_store_ids")


def _sum_reads(reads: Any) -> tuple[tuple[int, int, int], bool]:
    if not isinstance(reads, list):
        raise ValueError("reads must be an array")
    req_keys = {"array_name", "dtype", "chunk_shape", "chunk_ranges", "chunk_count", "estimated_decoded_bytes", "estimated_compressed_bytes"}
    sum_chunks = sum_decoded = sum_compressed = 0
    chunk_limit_hit = False
    for idx, entry in enumerate(reads):
        if not isinstance(entry, dict) or set(entry) != req_keys:
            raise ValueError(f"reads[{idx}] has missing or unknown properties")
        if not isinstance(entry["array_name"], str) or not entry["array_name"] or not isinstance(entry["dtype"], str) or not entry["dtype"]:
            raise ValueError(f"reads[{idx}] requires non-empty array_name and dtype")
        for field in ("chunk_count", "estimated_decoded_bytes", "estimated_compressed_bytes"):
            if not _is_int(entry[field]) or entry[field] < 0:
                raise ValueError(f"reads[{idx}].{field} must be a non-negative integer")
        for r in entry["chunk_ranges"]:
            if not isinstance(r, dict) or not _is_int(r.get("start")) or not _is_int(r.get("stop")) or r["stop"] <= r["start"]:
                raise ValueError(f"reads[{idx}].chunk_ranges has invalid half-open range")
        cc = entry["chunk_count"]
        if cc > 0 and (entry["estimated_decoded_bytes"] > MAX_DECODED_BYTES * cc or entry["estimated_compressed_bytes"] > MAX_COMPRESSED_BYTES * cc):
            chunk_limit_hit = True
        sum_chunks += cc
        sum_decoded += entry["estimated_decoded_bytes"]
        sum_compressed += entry["estimated_compressed_bytes"]
    return (sum_chunks, sum_decoded, sum_compressed), chunk_limit_hit


def _validate_decision_and_totals(plan: dict[str, Any], read_info: tuple[tuple[int, int, int], bool]) -> set[str]:
    decision = plan["decision"]
    if not isinstance(decision, dict) or set(decision) != {"outcome", "refusal_reasons"} or decision["outcome"] not in {"allow", "refuse"}:
        raise ValueError("decision.outcome must be 'allow' or 'refuse'")
    reasons = decision["refusal_reasons"]
    if not isinstance(reasons, list) or (decision["outcome"] == "refuse" and not reasons):
        raise ValueError("outcome='refuse' requires at least one refusal_reasons entry")
    codes: set[str] = set()
    for idx, reason in enumerate(reasons):
        if not isinstance(reason, dict) or set(reason) != {"code", "message"} or reason["code"] not in REFUSAL_CODES or not isinstance(reason["message"], str) or not 1 <= len(reason["message"]) <= 256:
            raise ValueError(f"decision.refusal_reasons[{idx}] is invalid")
        codes.add(reason["code"])
    sums, chunk_limit_hit = read_info
    totals = plan["totals"]
    req_totals = {"chunk_count", "estimated_decoded_bytes", "estimated_compressed_bytes", "estimated_output_bytes", "max_chunks", "max_decoded_bytes", "max_compressed_bytes", "max_concurrent_reads"}
    if not isinstance(totals, dict) or set(totals) != req_totals:
        raise ValueError("totals has missing or unknown properties")
    if (totals["max_chunks"], totals["max_decoded_bytes"], totals["max_compressed_bytes"], totals["max_concurrent_reads"]) != (MAX_CHUNKS, MAX_DECODED_BYTES, MAX_COMPRESSED_BYTES, MAX_CONCURRENT_READS):
        raise ValueError("totals serving limits must match documented Zarr limits")
    if (totals["chunk_count"], totals["estimated_decoded_bytes"], totals["estimated_compressed_bytes"]) != sums:
        raise ValueError("totals.chunk_count does not match sum of reads")
    if not _is_int(totals["estimated_output_bytes"]) or totals["estimated_output_bytes"] < 0:
        raise ValueError("totals.estimated_output_bytes must be a non-negative integer")
    if decision["outcome"] == "allow" and (sums[0] > MAX_CHUNKS or totals["estimated_output_bytes"] > MAX_DECODED_BYTES or chunk_limit_hit):
        raise ValueError("outcome='allow' cannot exceed documented Zarr serving limits")
    return codes


def validate_plan(plan: dict[str, Any]) -> None:
    if not isinstance(plan, dict):
        raise ValueError("plan must be a JSON object")
    _reject_forbidden(plan)
    if set(plan) != REQUIRED_TOP:
        raise ValueError(f"plan keys {sorted(plan)} must equal {sorted(REQUIRED_TOP)}")
    if plan["schema"] != SCHEMA_CONST:
        raise ValueError(f"schema must equal {SCHEMA_CONST}")
    _validate_request(plan["request"])
    codes = _validate_decision_and_totals(plan, _sum_reads(plan["reads"]))
    _validate_store_selection(plan["store_selection"], plan["decision"]["outcome"], codes)


def _sample_tile_plan() -> dict[str, Any]:
    return {
        "schema": SCHEMA_CONST,
        "request": {
            "layer_id": "42", "request_kind": "tile", "variable": "temperature",
            "tile": {"tile_matrix_set_id": "WebMercatorQuad", "z": 5, "x": 10, "y": 12},
        },
        "store_selection": {
            "store_id": "store_primary_v3", "zarr_format": "v3", "selection_reason": "explicit-store-id",
            "candidate_store_ids": ["store_primary_v3", "store_archive_v2"],
        },
        "decision": {"outcome": "allow", "refusal_reasons": []},
        "reads": [{
            "array_name": "temperature", "dtype": "<f4", "chunk_shape": [1, 256, 256],
            "chunk_ranges": [
                {"axis": "t", "start": 0, "stop": 1},
                {"axis": "y", "start": 2, "stop": 4},
                {"axis": "x", "start": 3, "stop": 5},
            ],
            "chunk_count": 4, "estimated_decoded_bytes": 1048576, "estimated_compressed_bytes": 524288,
        }],
        "totals": {
            "chunk_count": 4, "estimated_decoded_bytes": 1048576, "estimated_compressed_bytes": 524288,
            "estimated_output_bytes": 262144, "max_chunks": MAX_CHUNKS, "max_decoded_bytes": MAX_DECODED_BYTES,
            "max_compressed_bytes": MAX_COMPRESSED_BYTES, "max_concurrent_reads": MAX_CONCURRENT_READS,
        },
    }


class ZarrPlanExplainTests(unittest.TestCase):
    def test_checked_in_schema_is_valid(self) -> None:
        schema = validate_schema_file()
        self.assertEqual(schema["properties"]["schema"]["const"], SCHEMA_CONST)

    def test_valid_allow_multi_store_tile_plan(self) -> None:
        validate_plan(_sample_tile_plan())

    def test_valid_refuse_chunk_limit_window_plan(self) -> None:
        plan = _sample_tile_plan()
        plan["request"] = {
            "layer_id": "42",
            "request_kind": "window",
            "window": {"bbox": [-180, -90, 180, 90], "crs": "OGC:CRS84"},
        }
        plan["reads"][0]["chunk_count"] = 5000
        plan["totals"]["chunk_count"] = 5000
        plan["decision"] = {
            "outcome": "refuse",
            "refusal_reasons": [{"code": "chunk_limit_exceeded", "message": "Requested 5000 chunks (limit 4096)."}],
        }
        validate_plan(plan)

    def test_rejects_refuse_without_reasons(self) -> None:
        plan = _sample_tile_plan()
        plan["decision"] = {"outcome": "refuse", "refusal_reasons": []}
        with self.assertRaisesRegex(ValueError, "refusal_reasons"):
            validate_plan(plan)

    def test_rejects_allow_exceeding_chunk_limit(self) -> None:
        plan = _sample_tile_plan()
        plan["reads"][0]["chunk_count"] = MAX_CHUNKS + 1
        plan["totals"]["chunk_count"] = MAX_CHUNKS + 1
        with self.assertRaisesRegex(ValueError, "serving limits"):
            validate_plan(plan)

    def test_rejects_store_id_not_in_candidates(self) -> None:
        plan = _sample_tile_plan()
        plan["store_selection"]["store_id"] = "other_store"
        with self.assertRaisesRegex(ValueError, "candidate_store_ids"):
            validate_plan(plan)

    def test_rejects_forbidden_path_and_sum_mismatch(self) -> None:
        plan = _sample_tile_plan()
        plan["store_selection"]["bucket"] = "secret-bucket"
        with self.assertRaisesRegex(ValueError, "forbidden internal/secret"):
            validate_plan(plan)

        plan = _sample_tile_plan()
        plan["totals"]["chunk_count"] = 99
        with self.assertRaisesRegex(ValueError, "totals.chunk_count"):
            validate_plan(plan)

    def test_validates_schema_fields_per_chunk_limits_and_unresolved_refusals(self) -> None:
        bad_tile = _sample_tile_plan()
        bad_tile["request"] = {"layer_id": "42", "request_kind": "tile", "tile": {}}
        with self.assertRaisesRegex(ValueError, "request.tile"):
            validate_plan(bad_tile)
        bad_read = _sample_tile_plan()
        del bad_read["reads"][0]["array_name"]
        with self.assertRaisesRegex(ValueError, "reads\\[0\\]"):
            validate_plan(bad_read)
        bad_sel = _sample_tile_plan()
        bad_sel["store_selection"]["extra"] = True
        with self.assertRaisesRegex(ValueError, "store_selection"):
            validate_plan(bad_sel)
        many_chunks = _sample_tile_plan()
        many_chunks["reads"][0].update({"chunk_count": 4, "estimated_decoded_bytes": 400 * 1024 * 1024, "estimated_compressed_bytes": 400 * 1024 * 1024})
        many_chunks["totals"].update({"chunk_count": 4, "estimated_decoded_bytes": 400 * 1024 * 1024, "estimated_compressed_bytes": 400 * 1024 * 1024, "estimated_output_bytes": 1024})
        validate_plan(many_chunks)
        huge_out = copy.deepcopy(many_chunks)
        huge_out["totals"]["estimated_output_bytes"] = MAX_DECODED_BYTES + 1
        with self.assertRaisesRegex(ValueError, "serving limits"):
            validate_plan(huge_out)
        not_found = _sample_tile_plan()
        not_found["store_selection"] = {"store_id": None, "zarr_format": None, "selection_reason": "unresolved", "candidate_store_ids": []}
        not_found["decision"] = {"outcome": "refuse", "refusal_reasons": [{"code": "not_found", "message": "No store registered."}]}
        not_found["reads"] = []
        not_found["totals"].update({"chunk_count": 0, "estimated_decoded_bytes": 0, "estimated_compressed_bytes": 0, "estimated_output_bytes": 0})
        validate_plan(not_found)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--schema", type=Path, default=DEFAULT_SCHEMA_PATH)
    parser.add_argument("--test", action="store_true")
    args = parser.parse_args()

    if args.test:
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(ZarrPlanExplainTests)
        result = unittest.TextTestRunner(verbosity=2).run(suite)
        return 0 if result.wasSuccessful() else 1

    try:
        validate_schema_file(args.schema)
        print("OK: Zarr tile plan/explain v1 schema verified.")
        return 0
    except (OSError, ValueError, json.JSONDecodeError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
