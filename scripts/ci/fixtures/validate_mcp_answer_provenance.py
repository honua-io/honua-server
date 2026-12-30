#!/usr/bin/env python3
"""Validate Honua MCP answer provenance envelopes against the v1 schema contract."""

from __future__ import annotations

import argparse
import copy
import hashlib
import json
import re
import sys
import unittest
from datetime import datetime, timezone
from pathlib import Path
from typing import Any
from urllib.parse import parse_qsl, unquote

ROOT = Path(__file__).resolve().parents[3]
DEFAULT_SCHEMA_PATH = ROOT / "docs/developer/api-specs/mcp-answer-provenance.v1.schema.json"
VENDORED_SCHEMA_PATH = (
    ROOT / "tests/dotnet/Honua.Ai.Tests/ConformanceSchemas/geospatial-mcp/common/answer-provenance.schema.json"
)
VENDORED_INDEX_PATH = ROOT / "tests/dotnet/Honua.Ai.Tests/ConformanceSchemas/geospatial-mcp/index.json"

SCHEMA_CONST = "honua.mcp-answer-provenance/v1"
RECEIPT_SCHEMA_CONST = "honua.certification-evidence-receipt/v2"
SCHEMA_ID = "https://honua.io/spec/mcp/answer-provenance/v1.schema.json"
SHA40_RE = re.compile(r"^[0-9a-f]{40}$")
SHA256_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
RECEIPT_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,199}$")
JOB_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")
PATH_RE = re.compile(r"^/[^\s?#]*$")
LEGACY_URI_RE = re.compile(r"^honua://results/[A-Za-z0-9._-]+/provenance$")
ALLOWED_PROTOCOLS = {
    "geoservices-rest",
    "ogc-api-features",
    "ogc-api-tiles",
    "ogc-api-coverages",
    "ogc-api-edr",
    "ogc-api-processes",
    "wfs",
    "wms",
    "wcs",
    "wmts",
    "odata",
    "stac",
    "sensorthings",
    "grpc",
}
ALLOWED_METHODS = {"GET", "POST", "HEAD", "RPC"}
ALLOWED_GP_STATUS = {"succeeded", "failed", "cancelled"}
FORBIDDEN_SECRET_KEYS = {"authorization", "cookie", "x-api-key", "api_key", "token", "access_token", "secret"}
REQUIRED_TOP_KEYS = {
    "schema",
    "candidate",
    "layers",
    "executed_requests",
    "result_digest",
    "receipt_id",
    "executed_at",
}
REQUEST_KEYS = {
    "protocol",
    "method",
    "path",
    "query_canonical",
    "query_canonical_sha256",
    "body_sha256",
    "response_sha256",
    "partial_response",
}
OPTIONAL_TOP_KEYS = {"evidence_receipt_schema", "geoprocessing", "legacy_provenance_uri"}


def canonical_digest(payload: Any) -> str:
    encoded = json.dumps(payload, sort_keys=True, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode(
        "utf-8"
    )
    return f"sha256:{hashlib.sha256(encoded).hexdigest()}"


def _parse_tz_timestamp(value: Any, field: str) -> datetime:
    if not isinstance(value, str) or not value or value != value.strip():
        raise ValueError(f"{field} must be a trimmed non-empty ISO-8601 timestamp")
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise ValueError(f"{field} is not valid ISO-8601: {value}") from exc
    if parsed.tzinfo is None:
        raise ValueError(f"{field} must include a timezone offset: {value}")
    return parsed.astimezone(timezone.utc)


def _reject_secret_keys(obj: Any, path: str = "$") -> None:
    if isinstance(obj, dict):
        for key, value in obj.items():
            if key.lower() in FORBIDDEN_SECRET_KEYS:
                raise ValueError(f"forbidden secret field {key!r} at {path}")
            _reject_secret_keys(value, f"{path}.{key}")
    elif isinstance(obj, list):
        for idx, item in enumerate(obj):
            _reject_secret_keys(item, f"{path}[{idx}]")


def validate_schema_file(schema_path: Path = DEFAULT_SCHEMA_PATH) -> dict[str, Any]:
    schema = json.loads(schema_path.read_text(encoding="utf-8"))
    if schema.get("$schema") != "https://json-schema.org/draft/2020-12/schema":
        raise ValueError("schema must declare JSON Schema draft 2020-12")
    if schema.get("$id") != SCHEMA_ID:
        raise ValueError(f"schema $id must be {SCHEMA_ID}")
    if schema.get("additionalProperties") is not False:
        raise ValueError("root schema must set additionalProperties=false")
    if set(schema.get("required", [])) != REQUIRED_TOP_KEYS:
        raise ValueError("schema required keys drift from validator contract")
    if schema.get("properties", {}).get("schema", {}).get("const") != SCHEMA_CONST:
        raise ValueError("schema const mismatch")
    try:
        import jsonschema  # type: ignore

        jsonschema.Draft202012Validator.check_schema(schema)
    except ImportError:
        pass
    return schema


def validate_vendored_schema_pin(
    canonical_schema_path: Path = DEFAULT_SCHEMA_PATH,
    vendored_schema_path: Path = VENDORED_SCHEMA_PATH,
    vendored_index_path: Path = VENDORED_INDEX_PATH,
) -> None:
    if not vendored_schema_path.is_file():
        raise ValueError(f"vendored geospatial-mcp provenance schema missing: {vendored_schema_path}")
    if vendored_schema_path.read_bytes() != canonical_schema_path.read_bytes():
        raise ValueError("vendored geospatial-mcp provenance schema drifted from canonical api-spec schema")
    index = json.loads(vendored_index_path.read_text(encoding="utf-8"))
    common_entries = index.get("common", [])
    pinned = [
        entry
        for entry in common_entries
        if isinstance(entry, dict) and entry.get("schema") == "common/answer-provenance.schema.json"
    ]
    if len(pinned) != 1 or pinned[0].get("name") != "AnswerProvenance":
        raise ValueError("geospatial-mcp index.json must pin AnswerProvenance -> common/answer-provenance.schema.json")


def _validate_candidate(envelope: dict[str, Any]) -> None:
    candidate = envelope["candidate"]
    if not isinstance(candidate, dict):
        raise ValueError("candidate must be an object")
    if set(candidate) - {"source_sha", "image_digest", "candidate_cut_at"}:
        raise ValueError("candidate has unknown properties")
    if not isinstance(candidate.get("source_sha"), str) or not SHA40_RE.fullmatch(candidate["source_sha"]):
        raise ValueError("candidate.source_sha must be a lowercase 40-char SHA")
    if not isinstance(candidate.get("image_digest"), str) or not SHA256_RE.fullmatch(candidate["image_digest"]):
        raise ValueError("candidate.image_digest must be a lowercase sha256 digest")
    executed_dt = _parse_tz_timestamp(envelope["executed_at"], "executed_at")
    if "candidate_cut_at" in candidate:
        cut_dt = _parse_tz_timestamp(candidate["candidate_cut_at"], "candidate.candidate_cut_at")
        if executed_dt < cut_dt:
            raise ValueError("executed_at precedes candidate.candidate_cut_at")


def _check_str_bounds(value: Any, bounds: tuple[int, int], label: str) -> None:
    lo, hi = bounds
    if not isinstance(value, str) or len(value) < lo or len(value) > hi:
        raise ValueError(f"{label} must be a string with length in [{lo}, {hi}]")


def _validate_layers(layers: Any) -> None:
    if not isinstance(layers, list) or not layers:
        raise ValueError("layers must be a non-empty array")
    seen_layers: set[tuple[str, str]] = set()
    for idx, layer in enumerate(layers):
        if not isinstance(layer, dict):
            raise ValueError(f"layers[{idx}] must be an object")
        if set(layer) - {"layer_id", "version", "resource_uri", "source_revision"}:
            raise ValueError(f"layers[{idx}] has unknown properties")
        _check_str_bounds(layer.get("layer_id"), (1, 256), f"layers[{idx}].layer_id")
        _check_str_bounds(layer.get("version"), (1, 128), f"layers[{idx}].version")
        if "resource_uri" in layer:
            _check_str_bounds(layer["resource_uri"], (1, 512), f"layers[{idx}].resource_uri")
        if "source_revision" in layer:
            _check_str_bounds(layer["source_revision"], (1, 200), f"layers[{idx}].source_revision")
        key = (layer["layer_id"], layer["version"])
        if key in seen_layers:
            raise ValueError(f"duplicate layer reference: {key}")
        seen_layers.add(key)


def _check_query_canonical(query: Any, idx: int) -> None:
    _check_str_bounds(query, (0, 4096), f"executed_requests[{idx}].query_canonical")
    for raw_key, _ in parse_qsl(query, keep_blank_values=True):
        decoded = unquote(raw_key).strip().lower()
        if decoded in FORBIDDEN_SECRET_KEYS:
            raise ValueError(f"executed_requests[{idx}].query_canonical must not contain credentials ({decoded})")


def _check_query_digest(req: dict[str, Any], idx: int) -> None:
    digest = req["query_canonical_sha256"]
    if not isinstance(digest, str) or not SHA256_RE.fullmatch(digest):
        raise ValueError(f"executed_requests[{idx}].query_canonical_sha256 must be a lowercase sha256 digest")
    if "query_canonical" in req:
        raise ValueError(f"executed_requests[{idx}] must not carry both query_canonical and query_canonical_sha256")


def _validate_requests(requests: Any) -> None:
    if not isinstance(requests, list) or not requests:
        raise ValueError("executed_requests must be a non-empty array")
    for idx, req in enumerate(requests):
        if not isinstance(req, dict):
            raise ValueError(f"executed_requests[{idx}] must be an object")
        if set(req) - REQUEST_KEYS:
            raise ValueError(f"executed_requests[{idx}] has unknown properties")
        if req.get("protocol") not in ALLOWED_PROTOCOLS:
            raise ValueError(f"executed_requests[{idx}].protocol is invalid")
        if req.get("method") not in ALLOWED_METHODS:
            raise ValueError(f"executed_requests[{idx}].method is invalid")
        if not isinstance(req.get("path"), str) or not PATH_RE.fullmatch(req["path"]):
            raise ValueError(f"executed_requests[{idx}].path must be a sanitized absolute path without query/fragment")
        if "query_canonical" in req:
            _check_query_canonical(req["query_canonical"], idx)
        if "query_canonical_sha256" in req:
            _check_query_digest(req, idx)
        if not isinstance(req.get("response_sha256"), str) or not SHA256_RE.fullmatch(req["response_sha256"]):
            raise ValueError(f"executed_requests[{idx}].response_sha256 must be a lowercase sha256 digest")
        if "body_sha256" in req and (not isinstance(req["body_sha256"], str) or not SHA256_RE.fullmatch(req["body_sha256"])):
            raise ValueError(f"executed_requests[{idx}].body_sha256 must be a lowercase sha256 digest")
        if "partial_response" in req and not isinstance(req["partial_response"], bool):
            raise ValueError(f"executed_requests[{idx}].partial_response must be a boolean")


def _validate_geoprocessing(gp: Any) -> None:
    if not isinstance(gp, dict):
        raise ValueError("geoprocessing must be an object")
    if set(gp) - {"job_id", "status", "artifacts"}:
        raise ValueError("geoprocessing has unknown properties")
    if not isinstance(gp.get("job_id"), str) or not JOB_ID_RE.fullmatch(gp["job_id"]):
        raise ValueError("geoprocessing.job_id is invalid")
    if "status" in gp and gp["status"] not in ALLOWED_GP_STATUS:
        raise ValueError("geoprocessing.status is invalid")
    artifacts = gp.get("artifacts")
    if not isinstance(artifacts, list):
        raise ValueError("geoprocessing.artifacts must be an array")
    for idx, art in enumerate(artifacts):
        if not isinstance(art, dict) or set(art) - {"artifact_id", "sha256", "bytes", "reference_sha256"}:
            raise ValueError(f"geoprocessing.artifacts[{idx}] is invalid")
        _check_str_bounds(art.get("artifact_id"), (1, 200), f"geoprocessing.artifacts[{idx}].artifact_id")
        for field in ("sha256", "reference_sha256"):
            if field in art and (not isinstance(art[field], str) or not SHA256_RE.fullmatch(art[field])):
                raise ValueError(f"geoprocessing.artifacts[{idx}].{field} must be a lowercase sha256 digest")
        if "bytes" in art and (not isinstance(art["bytes"], int) or isinstance(art["bytes"], bool) or art["bytes"] < 0):
            raise ValueError(f"geoprocessing.artifacts[{idx}].bytes must be a non-negative integer")


def validate_envelope(envelope: dict[str, Any], *, expected_result_payload: Any | None = None) -> None:
    if not isinstance(envelope, dict):
        raise ValueError("provenance envelope must be a JSON object")
    _reject_secret_keys(envelope)
    unknown = set(envelope) - (REQUIRED_TOP_KEYS | OPTIONAL_TOP_KEYS)
    if unknown:
        raise ValueError(f"unknown envelope properties: {sorted(unknown)}")
    missing = REQUIRED_TOP_KEYS - set(envelope)
    if missing:
        raise ValueError(f"missing required envelope properties: {sorted(missing)}")
    if envelope["schema"] != SCHEMA_CONST:
        raise ValueError(f"schema must equal {SCHEMA_CONST}")
    _validate_candidate(envelope)
    _validate_layers(envelope["layers"])
    _validate_requests(envelope["executed_requests"])
    if not isinstance(envelope["result_digest"], str) or not SHA256_RE.fullmatch(envelope["result_digest"]):
        raise ValueError("result_digest must be a lowercase sha256 digest")
    if expected_result_payload is not None and envelope["result_digest"] != canonical_digest(expected_result_payload):
        raise ValueError(f"result_digest mismatch: expected {canonical_digest(expected_result_payload)}, found {envelope['result_digest']}")
    if not isinstance(envelope["receipt_id"], str) or not RECEIPT_ID_RE.fullmatch(envelope["receipt_id"]):
        raise ValueError("receipt_id is invalid")
    if "evidence_receipt_schema" in envelope and envelope["evidence_receipt_schema"] != RECEIPT_SCHEMA_CONST:
        raise ValueError(f"evidence_receipt_schema must equal {RECEIPT_SCHEMA_CONST}")
    if "legacy_provenance_uri" in envelope and (not isinstance(envelope["legacy_provenance_uri"], str) or not LEGACY_URI_RE.fullmatch(envelope["legacy_provenance_uri"])):
        raise ValueError("legacy_provenance_uri must match honua://results/<id>/provenance")
    if "geoprocessing" in envelope:
        _validate_geoprocessing(envelope["geoprocessing"])


def _sample_envelope(payload: dict[str, Any]) -> dict[str, Any]:
    return {
        "schema": SCHEMA_CONST,
        "candidate": {
            "source_sha": "a" * 40,
            "image_digest": "sha256:" + ("b" * 64),
            "candidate_cut_at": "2026-12-20T00:00:00Z",
        },
        "layers": [
            {
                "layer_id": "critical_facilities",
                "version": "2026.05",
                "resource_uri": "honua://layers/critical_facilities",
            }
        ],
        "executed_requests": [
            {
                "protocol": "ogc-api-features",
                "method": "GET",
                "path": "/ogc/features/collections/critical_facilities/items",
                "query_canonical": "limit=10",
                "response_sha256": "sha256:" + ("c" * 64),
            }
        ],
        "result_digest": canonical_digest(payload),
        "receipt_id": "rcpt_20261220_0001",
        "evidence_receipt_schema": RECEIPT_SCHEMA_CONST,
        "executed_at": "2026-12-20T02:00:00Z",
        "legacy_provenance_uri": "honua://results/result_3f21/provenance",
    }


class McpProvenanceContractTests(unittest.TestCase):
    def test_checked_in_schema_is_valid(self) -> None:
        schema = validate_schema_file()
        self.assertEqual(schema["properties"]["schema"]["const"], SCHEMA_CONST)
        validate_vendored_schema_pin()

    def test_valid_query_envelope_and_digest(self) -> None:
        payload = {"count": 2, "ids": [1, 2]}
        env = _sample_envelope(payload)
        validate_envelope(env, expected_result_payload=payload)

    def test_valid_geoprocessing_envelope(self) -> None:
        payload = {"job": "gp_42"}
        env = _sample_envelope(payload)
        env["geoprocessing"] = {
            "job_id": "gp_42",
            "status": "succeeded",
            "artifacts": [
                {"artifact_id": "exposed_facilities.fgb", "sha256": "sha256:" + ("d" * 64), "bytes": 4096}
            ],
        }
        validate_envelope(env, expected_result_payload=payload)

    def test_query_digest_replaces_an_over_limit_query(self) -> None:
        env = _sample_envelope({"ok": True})
        request = env["executed_requests"][0]
        request["query_canonical_sha256"] = "sha256:" + ("e" * 64)
        with self.assertRaisesRegex(ValueError, "must not carry both"):
            validate_envelope(env)
        del request["query_canonical"]
        validate_envelope(env)
        request["query_canonical_sha256"] = "truncated"
        with self.assertRaisesRegex(ValueError, "query_canonical_sha256"):
            validate_envelope(env)

    def test_artifact_without_content_digest_carries_only_its_reference(self) -> None:
        env = _sample_envelope({"ok": True})
        artifact = {"artifact_id": "remote.tif", "reference_sha256": "sha256:" + ("f" * 64)}
        env["geoprocessing"] = {"job_id": "gp_42", "artifacts": [artifact]}
        validate_envelope(env)
        for field in ("sha256", "reference_sha256"):
            env["geoprocessing"]["artifacts"] = [{**artifact, field: "not-a-digest"}]
            with self.assertRaisesRegex(ValueError, field):
                validate_envelope(env)

    def test_partial_response_must_be_a_boolean(self) -> None:
        env = _sample_envelope({"ok": True})
        env["executed_requests"][0]["partial_response"] = True
        validate_envelope(env)
        env["executed_requests"][0]["partial_response"] = "yes"
        with self.assertRaisesRegex(ValueError, "partial_response"):
            validate_envelope(env)

    def test_rejects_missing_required_fields(self) -> None:
        for field in ("receipt_id", "layers", "executed_requests", "result_digest"):
            env = _sample_envelope({"ok": True})
            del env[field]
            with self.assertRaisesRegex(ValueError, "missing required"):
                validate_envelope(env)

    def test_rejects_invalid_shas_and_digests(self) -> None:
        env = _sample_envelope({"ok": True})
        env["candidate"]["source_sha"] = "abc123"
        with self.assertRaisesRegex(ValueError, "source_sha"):
            validate_envelope(env)

        env = _sample_envelope({"ok": True})
        env["result_digest"] = "md5:deadbeef"
        with self.assertRaisesRegex(ValueError, "result_digest"):
            validate_envelope(env)

        env = _sample_envelope({"ok": True})
        with self.assertRaisesRegex(ValueError, "result_digest mismatch"):
            validate_envelope(env, expected_result_payload={"ok": False})

    def test_rejects_credentials_and_unknown_properties(self) -> None:
        env = _sample_envelope({"ok": True})
        env["executed_requests"][0]["query_canonical"] = "limit=10&token=secret"
        with self.assertRaisesRegex(ValueError, "credentials"):
            validate_envelope(env)

        env = _sample_envelope({"ok": True})
        env["executed_requests"][0]["authorization"] = "Bearer secret"
        with self.assertRaisesRegex(ValueError, "forbidden secret"):
            validate_envelope(env)

        env = _sample_envelope({"ok": True})
        env["extra"] = 1
        with self.assertRaisesRegex(ValueError, "unknown envelope"):
            validate_envelope(env)

    def test_rejects_naive_and_inverted_timestamps(self) -> None:
        env = _sample_envelope({"ok": True})
        env["executed_at"] = "2026-12-20T02:00:00"
        with self.assertRaisesRegex(ValueError, "timezone"):
            validate_envelope(env)

        env = _sample_envelope({"ok": True})
        env["executed_at"] = "2026-12-19T23:59:59Z"
        with self.assertRaisesRegex(ValueError, "precedes"):
            validate_envelope(env)

    def test_rejects_query_string_in_path(self) -> None:
        env = _sample_envelope({"ok": True})
        env["executed_requests"][0]["path"] = "/ogc/features/collections/a/items?token=secret"
        with self.assertRaisesRegex(ValueError, "sanitized absolute path"):
            validate_envelope(env)

    def test_rejects_encoded_credentials_and_schema_type_violations(self) -> None:
        for bad_q in ("secret=val", "authorization=Bearer%20x", "%74oken=val"):
            env = _sample_envelope({"ok": True})
            env["executed_requests"][0]["query_canonical"] = bad_q
            with self.assertRaisesRegex(ValueError, "credentials"):
                validate_envelope(env)
        for field, val, msg in (
            ("query_canonical", None, "length in"),
            ("query_canonical", "a" * 4097, "length in"),
        ):
            env = _sample_envelope({"ok": True})
            env["executed_requests"][0][field] = val
            with self.assertRaisesRegex(ValueError, msg):
                validate_envelope(env)
        env = _sample_envelope({"ok": True})
        env["layers"][0]["resource_uri"] = {"not": "a string"}
        with self.assertRaisesRegex(ValueError, "resource_uri"):
            validate_envelope(env)
        env = _sample_envelope({"ok": True})
        env["layers"][0]["layer_id"] = "x" * 257
        with self.assertRaisesRegex(ValueError, "layer_id"):
            validate_envelope(env)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--schema", type=Path, default=DEFAULT_SCHEMA_PATH)
    parser.add_argument("--input", type=Path, help="Optional provenance envelope JSON file to validate.")
    parser.add_argument("--test", action="store_true", help="Run built-in unittest suite.")
    args = parser.parse_args()

    if args.test:
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(McpProvenanceContractTests)
        result = unittest.TextTestRunner(verbosity=2).run(suite)
        return 0 if result.wasSuccessful() else 1

    try:
        validate_schema_file(args.schema)
        if args.schema == DEFAULT_SCHEMA_PATH:
            validate_vendored_schema_pin()
        if args.input is not None:
            envelope = json.loads(args.input.read_text(encoding="utf-8"))
            validate_envelope(envelope)
        print("OK: MCP answer provenance v1 schema contract verified.")
        return 0
    except (OSError, ValueError, json.JSONDecodeError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
