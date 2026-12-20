#!/usr/bin/env python3
"""Core constants, strict JSON/timestamp parsing, and suite-pin validation."""

from __future__ import annotations

import hashlib
import json
import math
import re
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

DEFAULT_PIN_PATH = Path(__file__).resolve().parent / "suite-pin.v1.json"
PIN_SCHEMA = "honua.coveragejson-suite-pin/v1"
RAW_RESULTS_SCHEMA = "honua.coveragejson-raw-results/v1"
RECEIPT_SCHEMA = "honua.certification-evidence-receipt/v2"
EVIDENCE_SCHEMA = "honua.coveragejson-evidence/v1"

ASCII_CONTROL_LIMIT = 32
ASCII_DEL = 127
SHA40_RE = re.compile(r"^[0-9a-f]{40}$")
SHA256_DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
RAW_SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
HTTP_URL_RE = re.compile(r"^https?://\S+$")
REVISION_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._/@:-]{0,199}$")
BCP47_RE = re.compile(
    r"^(((([A-Za-z]{2,3}(-([A-Za-z]{3}(-[A-Za-z]{3}){0,2}))?)|[A-Za-z]{4}|[A-Za-z]{5,8})"
    r"(-([A-Za-z]{4}))?(-([A-Za-z]{2}|[0-9]{3}))?"
    r"(-([A-Za-z0-9]{5,8}|[0-9][A-Za-z0-9]{3}))*"
    r"(-([0-9A-WY-Za-wy-z](-[A-Za-z0-9]{2,8})+))*))$"
)
_PIN_STR_FIELDS = (
    "suite_id", "capability_key", "surface", "canonical_client", "client_lane",
    "deployment_target", "maturity", "contract_revision", "auth_policy_revision",
    "fixture_revision_template",
)


def is_nonempty_trimmed_str(value: Any) -> bool:
    return (
        isinstance(value, str)
        and bool(value)
        and value == value.strip()
        and not any(ord(ch) < ASCII_CONTROL_LIMIT or ord(ch) == ASCII_DEL for ch in value)
    )


def is_real_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def is_finite_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def parse_timestamp(value: Any, field: str = "timestamp") -> datetime:
    if not is_nonempty_trimmed_str(value):
        raise ValueError(f"{field} must be a trimmed non-empty single-line ISO-8601 timestamp")
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise ValueError(f"{field} is not a valid ISO-8601 timestamp: {value}") from exc
    if parsed.tzinfo is None:
        raise ValueError(f"{field} must include a timezone offset: {value}")
    return parsed.astimezone(timezone.utc)


def format_utc(instant: datetime) -> str:
    return instant.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


def canonical_json_bytes(value: Any) -> bytes:
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode("utf-8")


def sha256_prefixed(data: bytes) -> str:
    return f"sha256:{hashlib.sha256(data).hexdigest()}"


def sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def parse_strict_json(raw: bytes | str, label: str = "document") -> Any:
    text = raw.decode("utf-8") if isinstance(raw, (bytes, bytearray)) else raw

    def reject_duplicates(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        obj: dict[str, Any] = {}
        for key, value in pairs:
            if key in obj:
                raise ValueError(f"{label} contains duplicate JSON key: {key!r}")
            obj[key] = value
        return obj

    def reject_constant(token: str) -> Any:
        raise ValueError(f"{label} contains non-JSON numeric constant: {token}")

    try:
        return json.loads(text, object_pairs_hook=reject_duplicates, parse_constant=reject_constant)
    except json.JSONDecodeError as exc:
        raise ValueError(f"{label} is malformed JSON: {exc.msg}") from exc


def load_strict_json_object(path: Path, label: str | None = None) -> dict[str, Any]:
    doc = parse_strict_json(path.read_bytes(), label or path.name)
    if not isinstance(doc, dict):
        raise ValueError(f"{label or path.name} must contain a JSON object")
    return doc


def _validate_pin_sources(sources: Any) -> None:
    if not isinstance(sources, dict):
        raise ValueError("suite pin sources must be an object")
    for source_name in ("validator", "specification"):
        entry = sources.get(source_name)
        if not isinstance(entry, dict):
            raise ValueError(f"suite pin sources.{source_name} must be an object")
        if not isinstance(entry.get("commit_sha"), str) or not SHA40_RE.fullmatch(entry["commit_sha"]):
            raise ValueError(f"suite pin sources.{source_name}.commit_sha must be a lowercase 40-char SHA")
        if not is_nonempty_trimmed_str(entry.get("repository")):
            raise ValueError(f"suite pin sources.{source_name}.repository must be non-empty")
    base_sha = sources["validator"].get("release_base_sha")
    if base_sha is not None and (not isinstance(base_sha, str) or not SHA40_RE.fullmatch(base_sha)):
        raise ValueError("suite pin sources.validator.release_base_sha must be a lowercase 40-char SHA")


def _validate_pin_tests(tests: Any) -> None:
    if not isinstance(tests, list) or not tests:
        raise ValueError("suite pin governed_tests must be a non-empty list")
    seen_ids: set[str] = set()
    for test in tests:
        if not isinstance(test, dict):
            raise ValueError("each governed_tests entry must be an object")
        test_id = test.get("test_id")
        if not is_nonempty_trimmed_str(test_id):
            raise ValueError("governed test_id must be a non-empty trimmed string")
        if test_id in seen_ids:
            raise ValueError(f"duplicate governed test_id in suite pin: {test_id}")
        seen_ids.add(test_id)
        for field in ("operation", "facet", "query_kind", "expected_coverage_type", "expected_domain_type"):
            if not is_nonempty_trimmed_str(test.get(field)):
                raise ValueError(f"governed test {test_id} missing valid {field!r}")
        if test["expected_coverage_type"] not in {"Coverage", "CoverageCollection"}:
            raise ValueError(f"governed test {test_id} has unsupported expected_coverage_type")
        if test["query_kind"] not in {"position", "position-multipoint", "cube"}:
            raise ValueError(f"governed test {test_id} has unsupported query_kind")


def validate_pin(pin: dict[str, Any]) -> dict[str, Any]:
    if not isinstance(pin, dict) or pin.get("schema") != PIN_SCHEMA:
        raise ValueError(f"suite pin schema must be {PIN_SCHEMA}")
    if pin.get("required_tier") != "nightly":
        raise ValueError("CoverageJSON lane must remain required_tier='nightly' until promoted")
    for field in _PIN_STR_FIELDS:
        if not is_nonempty_trimmed_str(pin.get(field)):
            raise ValueError(f"suite pin field {field!r} must be a trimmed non-empty string")
    if "{source_sha}" not in pin["fixture_revision_template"]:
        raise ValueError("suite pin fixture_revision_template must include '{source_sha}'")
    media_types = pin.get("media_types")
    if not isinstance(media_types, list) or not media_types or not all(is_nonempty_trimmed_str(m) for m in media_types):
        raise ValueError("suite pin media_types must be a non-empty list of strings")
    _validate_pin_sources(pin.get("sources"))
    _validate_pin_tests(pin.get("governed_tests"))
    return pin


def load_pin(pin_path: Path = DEFAULT_PIN_PATH) -> dict[str, Any]:
    return validate_pin(load_strict_json_object(pin_path, "suite pin"))
