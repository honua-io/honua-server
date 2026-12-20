#!/usr/bin/env python3
"""Validate live EDR responses against CoverageJSON 1.0 and emit digest-bound evidence."""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import math
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

DEFAULT_PIN_PATH = Path(__file__).resolve().parent / "suite-pin.v1.json"
PIN_SCHEMA = "honua.coveragejson-suite-pin/v1"
RAW_RESULTS_SCHEMA = "honua.coveragejson-raw-results/v1"
RECEIPT_SCHEMA = "honua.certification-evidence-receipt/v2"
EVIDENCE_SCHEMA = "honua.coveragejson-evidence/v1"

SHA40_RE = re.compile(r"^[0-9a-f]{40}$")
SHA256_DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
RAW_SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
BCP47_RE = re.compile(
    r"^(((([A-Za-z]{2,3}(-([A-Za-z]{3}(-[A-Za-z]{3}){0,2}))?)|[A-Za-z]{4}|[A-Za-z]{5,8})"
    r"(-([A-Za-z]{4}))?(-([A-Za-z]{2}|[0-9]{3}))?"
    r"(-([A-Za-z0-9]{5,8}|[0-9][A-Za-z0-9]{3}))*"
    r"(-([0-9A-WY-Za-wy-z](-[A-Za-z0-9]{2,8})+))*))$"
)
HTTP_URL_RE = re.compile(r"^https?://\S+$")
REVISION_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._/@:-]{0,199}$")
ISO_TIMESTAMP_FIELDS = ("candidate_cut_at", "started_at", "completed_at")


def _is_nonempty_trimmed_str(value: Any) -> bool:
    return (
        isinstance(value, str)
        and bool(value)
        and value == value.strip()
        and not any(ord(ch) < 32 or ord(ch) == 127 for ch in value)
    )


def _is_real_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _is_finite_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def parse_timestamp(value: Any, field: str = "timestamp") -> datetime:
    if not _is_nonempty_trimmed_str(value):
        raise ValueError(f"{field} must be a trimmed non-empty single-line ISO-8601 timestamp")
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise ValueError(f"{field} is not a valid ISO-8601 timestamp: {value}") from exc
    if parsed.tzinfo is None:
        raise ValueError(f"{field} must include a timezone offset: {value}")
    return parsed.astimezone(timezone.utc)


def _format_utc(instant: datetime) -> str:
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
        return json.loads(
            text,
            object_pairs_hook=reject_duplicates,
            parse_constant=reject_constant,
        )
    except json.JSONDecodeError as exc:
        raise ValueError(f"{label} is malformed JSON: {exc.msg}") from exc


def load_strict_json_object(path: Path, label: str | None = None) -> dict[str, Any]:
    raw = path.read_bytes()
    doc = parse_strict_json(raw, label or path.name)
    if not isinstance(doc, dict):
        raise ValueError(f"{label or path.name} must contain a JSON object")
    return doc


def validate_pin(pin: dict[str, Any]) -> dict[str, Any]:
    if not isinstance(pin, dict):
        raise ValueError("suite pin must be a JSON object")
    if pin.get("schema") != PIN_SCHEMA:
        raise ValueError(f"suite pin schema must be {PIN_SCHEMA}")
    if pin.get("required_tier") != "nightly":
        raise ValueError("CoverageJSON lane must remain required_tier='nightly' until promoted")
    for field in (
        "suite_id",
        "capability_key",
        "surface",
        "canonical_client",
        "client_lane",
        "deployment_target",
        "maturity",
        "contract_revision",
        "auth_policy_revision",
        "fixture_revision_template",
    ):
        if not _is_nonempty_trimmed_str(pin.get(field)):
            raise ValueError(f"suite pin field {field!r} must be a trimmed non-empty string")
    if "{source_sha}" not in pin["fixture_revision_template"]:
        raise ValueError("suite pin fixture_revision_template must include '{source_sha}'")

    media_types = pin.get("media_types")
    if not isinstance(media_types, list) or not media_types or not all(_is_nonempty_trimmed_str(m) for m in media_types):
        raise ValueError("suite pin media_types must be a non-empty list of strings")

    sources = pin.get("sources")
    if not isinstance(sources, dict):
        raise ValueError("suite pin sources must be an object")
    for source_name in ("validator", "specification"):
        entry = sources.get(source_name)
        if not isinstance(entry, dict):
            raise ValueError(f"suite pin sources.{source_name} must be an object")
        sha = entry.get("commit_sha")
        if not isinstance(sha, str) or not SHA40_RE.fullmatch(sha):
            raise ValueError(f"suite pin sources.{source_name}.commit_sha must be a lowercase 40-char SHA")
        if not _is_nonempty_trimmed_str(entry.get("repository")):
            raise ValueError(f"suite pin sources.{source_name}.repository must be non-empty")
    release_base_sha = sources["validator"].get("release_base_sha")
    if release_base_sha is not None and (not isinstance(release_base_sha, str) or not SHA40_RE.fullmatch(release_base_sha)):
        raise ValueError("suite pin sources.validator.release_base_sha must be a lowercase 40-char SHA")

    tests = pin.get("governed_tests")
    if not isinstance(tests, list) or not tests:
        raise ValueError("suite pin governed_tests must be a non-empty list")
    seen_ids: set[str] = set()
    for test in tests:
        if not isinstance(test, dict):
            raise ValueError("each governed_tests entry must be an object")
        test_id = test.get("test_id")
        if not _is_nonempty_trimmed_str(test_id):
            raise ValueError("governed test_id must be a non-empty trimmed string")
        if test_id in seen_ids:
            raise ValueError(f"duplicate governed test_id in suite pin: {test_id}")
        seen_ids.add(test_id)
        for field in ("operation", "facet", "query_kind", "expected_coverage_type", "expected_domain_type"):
            if not _is_nonempty_trimmed_str(test.get(field)):
                raise ValueError(f"governed test {test_id} missing valid {field!r}")
        if test["expected_coverage_type"] not in {"Coverage", "CoverageCollection"}:
            raise ValueError(f"governed test {test_id} has unsupported expected_coverage_type")
        if test["query_kind"] not in {"position", "position-multipoint", "cube"}:
            raise ValueError(f"governed test {test_id} has unsupported query_kind")
    return pin


def load_pin(pin_path: Path = DEFAULT_PIN_PATH) -> dict[str, Any]:
    return validate_pin(load_strict_json_object(pin_path, "suite pin"))


def _add_error(errors: list[dict[str, str]], code: str, path: str, message: str) -> None:
    errors.append({"code": code, "path": path, "message": message})


def _validate_i18n(value: Any, path: str, errors: list[dict[str, str]]) -> None:
    if not isinstance(value, dict) or not value:
        _add_error(errors, "i18n_invalid", path, "must be a non-empty BCP 47 language-tag object")
        return
    for lang, text in value.items():
        if not isinstance(lang, str) or not BCP47_RE.fullmatch(lang):
            _add_error(errors, "i18n_tag_invalid", f"{path}.{lang}", f"invalid BCP 47 language tag: {lang!r}")
        if not isinstance(text, str):
            _add_error(errors, "i18n_value_invalid", f"{path}.{lang}", "localized text must be a string")


def _validate_parameter(name: str, param: Any, path: str, errors: list[dict[str, str]]) -> None:
    if not isinstance(param, dict):
        _add_error(errors, "parameter_invalid", path, "parameter must be an object")
        return
    if param.get("type") != "Parameter":
        _add_error(errors, "parameter_type_invalid", f"{path}.type", "must equal 'Parameter'")
    if "description" in param:
        _validate_i18n(param["description"], f"{path}.description", errors)
    observed = param.get("observedProperty")
    if not isinstance(observed, dict):
        _add_error(errors, "observed_property_missing", f"{path}.observedProperty", "must be an object")
    else:
        if "label" not in observed:
            _add_error(errors, "observed_property_label_missing", f"{path}.observedProperty.label", "is required")
        else:
            _validate_i18n(observed["label"], f"{path}.observedProperty.label", errors)
        if "description" in observed:
            _validate_i18n(observed["description"], f"{path}.observedProperty.description", errors)
        if "id" in observed and not isinstance(observed["id"], str):
            _add_error(errors, "observed_property_id_invalid", f"{path}.observedProperty.id", "must be a string")
    if "unit" in param:
        unit = param["unit"]
        if not isinstance(unit, dict):
            _add_error(errors, "unit_invalid", f"{path}.unit", "must be an object")
        else:
            if "label" in unit:
                _validate_i18n(unit["label"], f"{path}.unit.label", errors)
            if "id" in unit and not isinstance(unit["id"], str):
                _add_error(errors, "unit_id_invalid", f"{path}.unit.id", "must be a string")
    if not name:
        _add_error(errors, "parameter_name_empty", path, "parameter key must be non-empty")


def _axis_length(axis: Any, axis_path: str, axis_kind: str, errors: list[dict[str, str]]) -> int | None:
    if not isinstance(axis, dict):
        _add_error(errors, "axis_invalid", axis_path, "axis must be an object")
        return None
    if "values" in axis:
        values = axis["values"]
        if not isinstance(values, list) or not values:
            _add_error(errors, "axis_values_invalid", f"{axis_path}.values", "must be a non-empty array")
            return None
        if axis_kind == "numeric":
            if not all(_is_finite_number(v) for v in values):
                _add_error(errors, "axis_values_type", f"{axis_path}.values", "numeric axis values must be finite numbers")
                return None
        elif axis_kind == "string":
            if not all(isinstance(v, str) for v in values):
                _add_error(errors, "axis_values_type", f"{axis_path}.values", "string axis values must be strings")
                return None
        return len(values)
    if axis_kind == "numeric" and {"start", "stop", "num"}.issubset(axis.keys()):
        if not (_is_finite_number(axis["start"]) and _is_finite_number(axis["stop"]) and _is_real_int(axis["num"]) and axis["num"] >= 1):
            _add_error(errors, "axis_regular_invalid", axis_path, "regular numeric axis requires finite start/stop and integer num >= 1")
            return None
        return axis["num"]
    _add_error(errors, "axis_encoding_invalid", axis_path, f"invalid {axis_kind} axis encoding")
    return None


def _validate_referencing(
    referencing: Any,
    axis_names: set[str],
    path: str,
    errors: list[dict[str, str]],
) -> None:
    if not isinstance(referencing, list) or not referencing:
        _add_error(errors, "referencing_missing", path, "must be a non-empty array")
        return
    for idx, entry in enumerate(referencing):
        entry_path = f"{path}[{idx}]"
        if not isinstance(entry, dict):
            _add_error(errors, "referencing_entry_invalid", entry_path, "must be an object")
            continue
        coords = entry.get("coordinates")
        if not isinstance(coords, list) or not coords or not all(isinstance(c, str) and c for c in coords):
            _add_error(errors, "referencing_coordinates_invalid", f"{entry_path}.coordinates", "must be a non-empty array of strings")
        else:
            for coord in coords:
                if coord not in axis_names:
                    _add_error(
                        errors,
                        "referencing_coordinate_unknown",
                        f"{entry_path}.coordinates",
                        f"references undeclared axis {coord!r}",
                    )
        system = entry.get("system")
        if not isinstance(system, dict):
            _add_error(errors, "referencing_system_missing", f"{entry_path}.system", "must be an object")
            continue
        sys_type = system.get("type")
        if not _is_nonempty_trimmed_str(sys_type):
            _add_error(errors, "referencing_system_type_invalid", f"{entry_path}.system.type", "must be a non-empty string")
            continue
        if sys_type == "TemporalRS":
            calendar = system.get("calendar")
            if not isinstance(calendar, str) or (calendar != "Gregorian" and not HTTP_URL_RE.fullmatch(calendar)):
                _add_error(
                    errors,
                    "temporal_rs_calendar_invalid",
                    f"{entry_path}.system.calendar",
                    "TemporalRS requires 'calendar' equal to 'Gregorian' or an http(s) URI",
                )
        elif sys_type in {"GeographicCRS", "ProjectedCRS", "VerticalCRS"}:
            if not _is_nonempty_trimmed_str(system.get("id")):
                _add_error(errors, "crs_id_missing", f"{entry_path}.system.id", f"{sys_type} requires a non-empty 'id'")


def _validate_ndarray(
    range_obj: Any,
    axis_lengths: dict[str, int],
    path: str,
    errors: list[dict[str, str]],
) -> None:
    if not isinstance(range_obj, dict):
        _add_error(errors, "range_invalid", path, "range must be an object")
        return
    if range_obj.get("type") != "NdArray":
        _add_error(errors, "range_type_invalid", f"{path}.type", "must equal 'NdArray'")
        return
    data_type = range_obj.get("dataType")
    if data_type not in {"float", "integer", "string"}:
        _add_error(errors, "ndarray_datatype_invalid", f"{path}.dataType", "must be 'float', 'integer', or 'string'")
        return
    axis_names = range_obj.get("axisNames")
    shape = range_obj.get("shape")
    values = range_obj.get("values")

    if not isinstance(axis_names, list) or not all(isinstance(a, str) and a for a in axis_names):
        _add_error(errors, "ndarray_axis_names_invalid", f"{path}.axisNames", "must be an array of non-empty strings")
        return
    if len(set(axis_names)) != len(axis_names):
        _add_error(errors, "ndarray_axis_names_duplicate", f"{path}.axisNames", "must contain unique axis names")
        return
    if not isinstance(shape, list) or not all(_is_real_int(s) and s >= 0 for s in shape):
        _add_error(errors, "ndarray_shape_invalid", f"{path}.shape", "must be an array of non-negative integers")
        return
    if len(shape) != len(axis_names):
        _add_error(errors, "ndarray_shape_rank_mismatch", f"{path}.shape", "shape length must match axisNames length")
        return
    for axis_name, dim in zip(axis_names, shape):
        if axis_name not in axis_lengths:
            _add_error(errors, "ndarray_axis_unknown", f"{path}.axisNames", f"axis {axis_name!r} not declared in domain.axes")
        elif axis_lengths[axis_name] != dim:
            _add_error(
                errors,
                "ndarray_axis_length_mismatch",
                f"{path}.shape",
                f"axis {axis_name!r} has domain length {axis_lengths[axis_name]} but shape declares {dim}",
            )

    if not isinstance(values, list) or not values:
        _add_error(errors, "ndarray_values_invalid", f"{path}.values", "must be a non-empty array")
        return
    expected_len = math.prod(shape) if shape else 1
    if len(values) != expected_len:
        _add_error(
            errors,
            "ndarray_values_length_mismatch",
            f"{path}.values",
            f"expected {expected_len} values for shape {shape}, found {len(values)}",
        )
    for idx, item in enumerate(values):
        if item is None:
            continue
        if data_type == "float" and not _is_finite_number(item):
            _add_error(errors, "ndarray_value_type", f"{path}.values[{idx}]", "expected finite number or null")
            break
        if data_type == "integer" and not _is_real_int(item):
            _add_error(errors, "ndarray_value_type", f"{path}.values[{idx}]", "expected integer or null")
            break
        if data_type == "string" and not isinstance(item, str):
            _add_error(errors, "ndarray_value_type", f"{path}.values[{idx}]", "expected string or null")
            break


def _validate_coverage(
    cov: Any,
    path: str,
    errors: list[dict[str, str]],
    *,
    expected_domain_type: str | None = None,
    inherited_parameters: dict[str, Any] | None = None,
    require_referencing: bool = True,
) -> None:
    if not isinstance(cov, dict):
        _add_error(errors, "coverage_invalid", path, "Coverage must be an object")
        return
    if cov.get("type") != "Coverage":
        _add_error(errors, "coverage_type_invalid", f"{path}.type", "must equal 'Coverage'")

    domain = cov.get("domain")
    axis_lengths: dict[str, int] = {}
    if not isinstance(domain, dict):
        _add_error(errors, "domain_missing", f"{path}.domain", "Coverage requires a domain object")
    else:
        if domain.get("type") != "Domain":
            _add_error(errors, "domain_type_invalid", f"{path}.domain.type", "must equal 'Domain'")
        domain_type = domain.get("domainType")
        if expected_domain_type is not None and domain_type != expected_domain_type:
            _add_error(
                errors,
                "domain_type_mismatch",
                f"{path}.domain.domainType",
                f"expected {expected_domain_type!r}, got {domain_type!r}",
            )
        axes = domain.get("axes")
        if not isinstance(axes, dict) or not axes:
            _add_error(errors, "domain_axes_missing", f"{path}.domain.axes", "must be a non-empty object")
        else:
            if domain_type in {"Grid", "PointSeries"}:
                allowed = {"x", "y", "z", "t"}
                for extra in set(axes) - allowed:
                    _add_error(
                        errors,
                        "domain_axis_unexpected",
                        f"{path}.domain.axes.{extra}",
                        f"{domain_type} only permits axes {sorted(allowed)}",
                    )
                for req in ("x", "y"):
                    if req not in axes:
                        _add_error(errors, "domain_axis_missing", f"{path}.domain.axes.{req}", f"{domain_type} requires axis {req!r}")
                for axis_name, axis_val in axes.items():
                    kind = "string" if axis_name == "t" else "numeric"
                    length = _axis_length(axis_val, f"{path}.domain.axes.{axis_name}", kind, errors)
                    if length is not None:
                        axis_lengths[axis_name] = length
                        if domain_type == "PointSeries" and axis_name in {"x", "y", "z"} and length != 1:
                            _add_error(
                                errors,
                                "point_series_axis_not_singleton",
                                f"{path}.domain.axes.{axis_name}",
                                "PointSeries spatial axis must have length 1",
                            )
            else:
                for axis_name, axis_val in axes.items():
                    kind = "string" if axis_name == "t" else "numeric"
                    length = _axis_length(axis_val, f"{path}.domain.axes.{axis_name}", kind, errors)
                    if length is not None:
                        axis_lengths[axis_name] = length

        if require_referencing or "referencing" in domain:
            _validate_referencing(domain.get("referencing"), set(axes.keys()) if isinstance(axes, dict) else set(), f"{path}.domain.referencing", errors)

    parameters = cov.get("parameters")
    effective_parameters: dict[str, Any] = {}
    if parameters is not None:
        if not isinstance(parameters, dict) or not parameters:
            _add_error(errors, "parameters_invalid", f"{path}.parameters", "must be a non-empty object")
        else:
            for name, param in parameters.items():
                _validate_parameter(name, param, f"{path}.parameters.{name}", errors)
            effective_parameters = parameters
    elif inherited_parameters:
        effective_parameters = inherited_parameters
    else:
        _add_error(errors, "parameters_missing", f"{path}.parameters", "Coverage requires parameters (or collection-level parameters)")

    ranges = cov.get("ranges")
    if not isinstance(ranges, dict) or not ranges:
        _add_error(errors, "ranges_missing", f"{path}.ranges", "Coverage requires a non-empty ranges object")
        return
    for name, range_obj in ranges.items():
        if effective_parameters and name not in effective_parameters:
            _add_error(errors, "range_parameter_unknown", f"{path}.ranges.{name}", f"range {name!r} has no matching parameter")
        _validate_ndarray(range_obj, axis_lengths, f"{path}.ranges.{name}", errors)


def validate_coveragejson_document(
    doc: Any,
    *,
    expected_type: str | None = None,
    expected_domain_type: str | None = None,
) -> list[dict[str, str]]:
    errors: list[dict[str, str]] = []
    if not isinstance(doc, dict):
        _add_error(errors, "document_not_object", "$", "CoverageJSON document must be a JSON object")
        return errors

    doc_type = doc.get("type")
    if doc_type not in {"Coverage", "CoverageCollection"}:
        _add_error(errors, "type_invalid", "$.type", f"expected 'Coverage' or 'CoverageCollection', got {doc_type!r}")
        return errors
    if expected_type is not None and doc_type != expected_type:
        _add_error(errors, "type_mismatch", "$.type", f"expected {expected_type!r}, got {doc_type!r}")

    if doc_type == "Coverage":
        _validate_coverage(doc, "$", errors, expected_domain_type=expected_domain_type, require_referencing=True)
        return errors

    collection_domain_type = doc.get("domainType")
    if expected_domain_type is not None and collection_domain_type is not None and collection_domain_type != expected_domain_type:
        _add_error(
            errors,
            "collection_domain_type_mismatch",
            "$.domainType",
            f"expected {expected_domain_type!r}, got {collection_domain_type!r}",
        )

    collection_params = doc.get("parameters")
    inherited_params: dict[str, Any] | None = None
    if collection_params is not None:
        if not isinstance(collection_params, dict) or not collection_params:
            _add_error(errors, "parameters_invalid", "$.parameters", "must be a non-empty object")
        else:
            for name, param in collection_params.items():
                _validate_parameter(name, param, f"$.parameters.{name}", errors)
            inherited_params = collection_params

    coverages = doc.get("coverages")
    if not isinstance(coverages, list) or not coverages:
        _add_error(errors, "coverages_missing", "$.coverages", "CoverageCollection requires a non-empty coverages array")
        return errors

    for idx, cov in enumerate(coverages):
        _validate_coverage(
            cov,
            f"$.coverages[{idx}]",
            errors,
            expected_domain_type=expected_domain_type,
            inherited_parameters=inherited_params,
            require_referencing="referencing" not in doc,
        )
    return errors


def verify_validator_checkout(validator_dir: Path, expected_sha: str) -> str:
    if not validator_dir.is_dir():
        raise ValueError(f"validator directory does not exist: {validator_dir}")
    actual = subprocess.check_output(
        ["git", "-C", str(validator_dir), "rev-parse", "HEAD"],
        text=True,
        stderr=subprocess.STDOUT,
    ).strip()
    if not SHA40_RE.fullmatch(actual):
        raise ValueError(f"validator directory HEAD is not a 40-char SHA: {actual!r}")
    if actual != expected_sha:
        raise ValueError(f"validator checkout SHA {actual} does not match pinned SHA {expected_sha}")
    return actual


def run_external_covjson_validator(validator_dir: Path, doc_path: Path) -> list[dict[str, str]]:
    """Run the pinned covjson/covjson-validator schema suite against a response file."""
    schema_dir = validator_dir / "schemas"
    if not schema_dir.is_dir():
        raise ValueError(f"covjson-validator schemas directory missing: {schema_dir}")
    try:
        import jsonschema  # type: ignore
    except ImportError as exc:
        raise ValueError("jsonschema package is required when --validator-dir is specified") from exc

    store: dict[str, dict[str, Any]] = {}
    for entry in sorted(schema_dir.glob("*.json")):
        schema = load_strict_json_object(entry, entry.name)
        schema_id = schema.get("$id")
        if not isinstance(schema_id, str):
            raise ValueError(f"schema missing $id: {entry}")
        store[schema_id] = schema

    root_schema = store.get("/schemas/coveragejson")
    if root_schema is None:
        raise ValueError("covjson-validator schemas missing /schemas/coveragejson")

    doc = load_strict_json_object(doc_path, doc_path.name)
    errors: list[dict[str, str]] = []
    try:
        from referencing import Registry, Resource  # type: ignore

        registry = Registry().with_resources(
            (schema_id, Resource.from_contents(schema)) for schema_id, schema in store.items()
        )
        validator = jsonschema.Draft202012Validator(root_schema, registry=registry)
    except ImportError:
        resolver = jsonschema.RefResolver(None, referrer=None, store=store)  # type: ignore[attr-defined]
        validator = jsonschema.Draft202012Validator(root_schema, resolver=resolver)

    for err in sorted(validator.iter_errors(doc), key=lambda e: list(e.absolute_path)):
        path = "$" + "".join(f"[{p}]" if isinstance(p, int) else f".{p}" for p in err.absolute_path)
        _add_error(errors, "external_schema_violation", path, err.message)
    return errors


def _build_query_url(
    base_url: str,
    collection_id: str,
    query_kind: str,
    point_coords: str,
    multipoint_coords: str,
    cube_bbox: str,
    parameter_name: str | None = None,
    datetime_filter: str | None = None,
) -> tuple[str, str]:
    base = base_url.rstrip("/")
    encoded_col = urllib.parse.quote(collection_id, safe="")
    params: list[tuple[str, str]] = [("f", "CoverageJSON"), ("crs", "CRS84")]
    if query_kind == "position":
        rel_path = f"/edr/collections/{encoded_col}/position"
        params.append(("coords", point_coords))
    elif query_kind == "position-multipoint":
        rel_path = f"/edr/collections/{encoded_col}/position"
        params.append(("coords", multipoint_coords))
    elif query_kind == "cube":
        rel_path = f"/edr/collections/{encoded_col}/cube"
        params.append(("bbox", cube_bbox))
    else:
        raise ValueError(f"unsupported query_kind: {query_kind}")
    if parameter_name:
        params.append(("parameter-name", parameter_name))
    if datetime_filter:
        params.append(("datetime", datetime_filter))
    query = urllib.parse.urlencode(params)
    sanitized = f"{rel_path}?{query}"
    return f"{base}{sanitized}", sanitized


def _media_type_base(content_type: str | None) -> str:
    if not content_type:
        return ""
    return content_type.split(";", 1)[0].strip().lower()


def fetch_live_response(url: str, *, accept: str, auth_token: str | None, timeout_seconds: float) -> dict[str, Any]:
    headers = {"Accept": accept}
    if auth_token:
        headers["Authorization"] = f"Bearer {auth_token}"
    request = urllib.request.Request(url, headers=headers, method="GET")
    started_at = datetime.now(timezone.utc)
    try:
        with urllib.request.urlopen(request, timeout=timeout_seconds) as response:
            body = response.read()
            status = int(response.status)
            content_type = response.headers.get("Content-Type")
    except urllib.error.HTTPError as exc:
        body = exc.read()
        status = int(exc.code)
        content_type = exc.headers.get("Content-Type") if exc.headers else None
    completed_at = datetime.now(timezone.utc)
    return {
        "status": status,
        "content_type": content_type,
        "body": body,
        "bytes": len(body),
        "sha256": sha256_hex(body),
        "started_at": _format_utc(started_at),
        "completed_at": _format_utc(completed_at),
    }


def _compute_receipt_digest(receipt: dict[str, Any]) -> str:
    return sha256_prefixed(canonical_json_bytes(receipt))


def _resolve_fixture_revision(pin: dict[str, Any], source_sha: str, override: str | None) -> str:
    revision = override if override is not None else pin["fixture_revision_template"].replace("{source_sha}", source_sha)
    if not _is_nonempty_trimmed_str(revision) or not REVISION_RE.fullmatch(revision):
        raise ValueError(f"invalid fixture_revision: {revision!r}")
    return revision


def run_live_suite(
    *,
    base_url: str,
    collection_id: str,
    point_coords: str,
    multipoint_coords: str,
    cube_bbox: str,
    output_dir: Path,
    candidate_source_sha: str,
    producer_source_sha: str,
    image_digest: str,
    candidate_cut_at: str,
    pin_path: Path = DEFAULT_PIN_PATH,
    fixture_revision: str | None = None,
    auth_policy_revision: str | None = None,
    auth_token_env: str | None = None,
    parameter_name: str | None = None,
    datetime_filter: str | None = None,
    timeout_seconds: float = 30.0,
    validator_dir: Path | None = None,
    producer_run: dict[str, Any] | None = None,
) -> tuple[dict[str, Any], dict[str, Any], bool]:
    pin = load_pin(pin_path)
    if not HTTP_URL_RE.fullmatch(base_url):
        raise ValueError(f"base_url must be an http(s) URL: {base_url!r}")
    if not _is_nonempty_trimmed_str(collection_id):
        raise ValueError("collection_id must be a non-empty trimmed string")
    if not SHA40_RE.fullmatch(candidate_source_sha):
        raise ValueError("candidate_source_sha must be a lowercase full 40-char commit SHA")
    if not SHA40_RE.fullmatch(producer_source_sha):
        raise ValueError("producer_source_sha must be a lowercase full 40-char commit SHA")
    if not SHA256_DIGEST_RE.fullmatch(image_digest):
        raise ValueError("image_digest must be a lowercase sha256:<64 hex> digest")
    cut_dt = parse_timestamp(candidate_cut_at, "candidate_cut_at")
    resolved_fixture = _resolve_fixture_revision(pin, candidate_source_sha, fixture_revision)
    resolved_auth = auth_policy_revision if auth_policy_revision is not None else pin["auth_policy_revision"]
    if not _is_nonempty_trimmed_str(resolved_auth) or not REVISION_RE.fullmatch(resolved_auth):
        raise ValueError(f"invalid auth_policy_revision: {resolved_auth!r}")

    pinned_validator_sha = pin["sources"]["validator"]["commit_sha"]
    executed_validator_sha = pinned_validator_sha
    validator_mode = "builtin-coveragejson-1.0"
    if validator_dir is not None:
        executed_validator_sha = verify_validator_checkout(validator_dir, pinned_validator_sha)
        validator_mode = "builtin+covjson-validator"

    auth_token: str | None = None
    if auth_token_env:
        if auth_token_env not in os.environ or not os.environ[auth_token_env]:
            raise ValueError(f"auth token env var {auth_token_env!r} is unset or empty")
        auth_token = os.environ[auth_token_env]

    raw_dir = output_dir / "raw"
    raw_dir.mkdir(parents=True, exist_ok=True)
    allowed_media = {m.lower() for m in pin["media_types"]}
    accept_header = ", ".join(pin["media_types"])

    suite_started = datetime.now(timezone.utc)
    if suite_started < cut_dt:
        raise ValueError("suite execution start precedes candidate_cut_at")

    test_results: list[dict[str, Any]] = []
    for test in pin["governed_tests"]:
        test_id = test["test_id"]
        url, sanitized_path = _build_query_url(
            base_url,
            collection_id,
            test["query_kind"],
            point_coords,
            multipoint_coords,
            cube_bbox,
            parameter_name=parameter_name,
            datetime_filter=datetime_filter,
        )
        obs = fetch_live_response(url, accept=accept_header, auth_token=auth_token, timeout_seconds=timeout_seconds)
        raw_file = raw_dir / f"{test_id}.response.json"
        raw_file.write_bytes(obs["body"])

        errors: list[dict[str, str]] = []
        if obs["status"] != 200:
            _add_error(errors, "http_status_unexpected", "$.http.status", f"expected HTTP 200, got {obs['status']}")
        media_base = _media_type_base(obs["content_type"])
        if media_base not in allowed_media:
            _add_error(
                errors,
                "media_type_unexpected",
                "$.http.content_type",
                f"expected one of {sorted(allowed_media)}, got {obs['content_type']!r}",
            )

        parsed_doc: Any = None
        if obs["bytes"] == 0:
            _add_error(errors, "empty_response", "$", "response body is empty")
        else:
            try:
                parsed_doc = parse_strict_json(obs["body"], test_id)
            except ValueError as exc:
                _add_error(errors, "json_malformed", "$", str(exc))

        if parsed_doc is not None:
            errors.extend(
                validate_coveragejson_document(
                    parsed_doc,
                    expected_type=test["expected_coverage_type"],
                    expected_domain_type=test["expected_domain_type"],
                )
            )
            if validator_dir is not None:
                errors.extend(run_external_covjson_validator(validator_dir, raw_file))

        test_results.append(
            {
                "test_id": test_id,
                "operation": test["operation"],
                "facet": test["facet"],
                "query_kind": test["query_kind"],
                "request_path": sanitized_path,
                "http_status": obs["status"],
                "content_type": obs["content_type"],
                "response_bytes": obs["bytes"],
                "response_sha256": obs["sha256"],
                "raw_file": f"raw/{raw_file.name}",
                "started_at": obs["started_at"],
                "completed_at": obs["completed_at"],
                "result": "pass" if not errors else "fail",
                "error_count": len(errors),
                "errors": errors,
            }
        )

    suite_completed = datetime.now(timezone.utc)
    all_passed = bool(test_results) and all(t["result"] == "pass" for t in test_results)
    overall_result = "pass" if all_passed else "fail"
    started_str = _format_utc(suite_started)
    completed_str = _format_utc(suite_completed)

    resolved_producer_run = producer_run or {
        "repository": os.environ.get("GITHUB_REPOSITORY", "local"),
        "workflow": os.environ.get("GITHUB_WORKFLOW", "coveragejson-conformance-nightly.yml"),
        "run_id": int(os.environ["GITHUB_RUN_ID"]) if os.environ.get("GITHUB_RUN_ID", "").isdigit() else 0,
        "run_attempt": int(os.environ["GITHUB_RUN_ATTEMPT"]) if os.environ.get("GITHUB_RUN_ATTEMPT", "").isdigit() else 0,
    }

    raw_results = {
        "schema": RAW_RESULTS_SCHEMA,
        "suite_id": pin["suite_id"],
        "validator_mode": validator_mode,
        "validator_repository": pin["sources"]["validator"]["repository"],
        "validator_commit_sha": executed_validator_sha,
        "specification_repository": pin["sources"]["specification"]["repository"],
        "specification_commit_sha": pin["sources"]["specification"]["commit_sha"],
        "source_sha": candidate_source_sha,
        "producer_source_sha": producer_source_sha,
        "image_digest": image_digest,
        "candidate_cut_at": candidate_cut_at,
        "fixture_revision": resolved_fixture,
        "auth_policy_revision": resolved_auth,
        "authenticated_request": bool(auth_token),
        "collection_id": collection_id,
        "started_at": started_str,
        "completed_at": completed_str,
        "result": overall_result,
        "total_tests": len(test_results),
        "passed_tests": sum(1 for t in test_results if t["result"] == "pass"),
        "failed_tests": sum(1 for t in test_results if t["result"] != "pass"),
        "tests": test_results,
    }
    raw_results_bytes = json.dumps(raw_results, indent=2, sort_keys=True, ensure_ascii=False).encode("utf-8") + b"\n"
    raw_results_path = output_dir / "coveragejson-raw-results.json"
    raw_results_path.write_bytes(raw_results_bytes)
    raw_results_sha256 = sha256_prefixed(raw_results_bytes)

    payload = {
        "suite_id": pin["suite_id"],
        "validator_commit_sha": executed_validator_sha,
        "specification_commit_sha": pin["sources"]["specification"]["commit_sha"],
        "raw_results_sha256": raw_results_sha256,
        "tests": [
            {
                "test_id": t["test_id"],
                "operation": t["operation"],
                "facet": t["facet"],
                "result": t["result"],
                "response_sha256": t["response_sha256"],
                "error_count": t["error_count"],
            }
            for t in test_results
        ],
    }

    receipt = {
        "schema": RECEIPT_SCHEMA,
        "identity": {
            "capability_key": pin["capability_key"],
            "surface": pin["surface"],
            "operation": pin["capability_key"],
            "canonical_client": pin["canonical_client"],
            "client_version": f"{pin['sources']['validator']['repository']}@{executed_validator_sha}",
            "deployment_target": pin["deployment_target"],
            "source_sha": candidate_source_sha,
            "producer_source_sha": producer_source_sha,
            "image_digest": image_digest,
            "fixture_revision": resolved_fixture,
            "contract_revision": pin["contract_revision"],
            "auth_policy_revision": resolved_auth,
            "started_at": started_str,
            "completed_at": completed_str,
            "maturity": pin["maturity"],
            "required_tier": pin["required_tier"],
            "requirements_revision": pin["contract_revision"],
            "producer_run": resolved_producer_run,
            "candidate_cut_at": candidate_cut_at,
        },
        "result": overall_result,
        "facets": {
            "media-schema": overall_result,
        },
        "payload_base64": base64.b64encode(canonical_json_bytes(payload)).decode("ascii"),
    }
    evidence_digest = _compute_receipt_digest(receipt)
    evidence = {
        "schema": EVIDENCE_SCHEMA,
        "evidence_digest": evidence_digest,
        "raw_results_file": raw_results_path.name,
        "raw_results_sha256": raw_results_sha256,
        "operations": sorted({t["operation"] for t in test_results}),
        "test_ids": [t["test_id"] for t in test_results],
        "receipt": receipt,
    }
    evidence_path = output_dir / "coveragejson-evidence.json"
    evidence_path.write_bytes(json.dumps(evidence, indent=2, sort_keys=True, ensure_ascii=False).encode("utf-8") + b"\n")
    return raw_results, evidence, all_passed


def verify_evidence(
    evidence_path: Path,
    raw_results_path: Path,
    *,
    pin_path: Path = DEFAULT_PIN_PATH,
    raw_dir: Path | None = None,
    expected_source_sha: str | None = None,
    expected_producer_sha: str | None = None,
    expected_image_digest: str | None = None,
    expected_fixture_revision: str | None = None,
    expected_auth_policy_revision: str | None = None,
    max_age_seconds: int | None = None,
    now: datetime | None = None,
    allow_failed_verdict: bool = False,
) -> dict[str, Any]:
    pin = load_pin(pin_path)
    evidence = load_strict_json_object(evidence_path, "evidence")
    if evidence.get("schema") != EVIDENCE_SCHEMA:
        raise ValueError(f"evidence schema must be {EVIDENCE_SCHEMA}")

    digest = evidence.get("evidence_digest")
    if not isinstance(digest, str) or not SHA256_DIGEST_RE.fullmatch(digest):
        raise ValueError("evidence_digest is missing or invalid")

    receipt = evidence.get("receipt")
    if not isinstance(receipt, dict) or receipt.get("schema") != RECEIPT_SCHEMA:
        raise ValueError(f"receipt schema must be {RECEIPT_SCHEMA}")

    recomputed = _compute_receipt_digest(receipt)
    if recomputed != digest:
        raise ValueError(f"evidence_digest mismatch: expected {recomputed}, found {digest}")

    raw_bytes = raw_results_path.read_bytes()
    actual_raw_digest = sha256_prefixed(raw_bytes)
    declared_raw_digest = evidence.get("raw_results_sha256")
    if not isinstance(declared_raw_digest, str) or declared_raw_digest != actual_raw_digest:
        raise ValueError(f"raw_results_sha256 mismatch: expected {actual_raw_digest}, found {declared_raw_digest!r}")

    raw_results = parse_strict_json(raw_bytes, raw_results_path.name)
    if not isinstance(raw_results, dict) or raw_results.get("schema") != RAW_RESULTS_SCHEMA:
        raise ValueError(f"raw results schema must be {RAW_RESULTS_SCHEMA}")

    identity = receipt.get("identity")
    if not isinstance(identity, dict):
        raise ValueError("receipt.identity must be an object")

    pinned_validator_sha = pin["sources"]["validator"]["commit_sha"]
    pinned_spec_sha = pin["sources"]["specification"]["commit_sha"]
    if raw_results.get("validator_commit_sha") != pinned_validator_sha:
        raise ValueError("raw results validator_commit_sha does not match suite pin")
    if raw_results.get("specification_commit_sha") != pinned_spec_sha:
        raise ValueError("raw results specification_commit_sha does not match suite pin")
    expected_client_version = f"{pin['sources']['validator']['repository']}@{pinned_validator_sha}"
    if identity.get("client_version") != expected_client_version:
        raise ValueError("receipt identity client_version does not match pinned validator SHA")

    if identity.get("capability_key") != pin["capability_key"] or identity.get("surface") != pin["surface"]:
        raise ValueError("receipt identity capability_key/surface does not match suite pin")

    if not SHA40_RE.fullmatch(str(identity.get("source_sha", ""))):
        raise ValueError("receipt identity source_sha must be a lowercase 40-char SHA")
    if not SHA40_RE.fullmatch(str(identity.get("producer_source_sha", ""))):
        raise ValueError("receipt identity producer_source_sha must be a lowercase 40-char SHA")
    if not SHA256_DIGEST_RE.fullmatch(str(identity.get("image_digest", ""))):
        raise ValueError("receipt identity image_digest must be a lowercase sha256 digest")

    for key in ("source_sha", "producer_source_sha", "image_digest", "candidate_cut_at", "fixture_revision", "auth_policy_revision", "started_at", "completed_at"):
        if identity.get(key) != raw_results.get(key):
            raise ValueError(f"identity.{key} does not match raw_results.{key}")

    if expected_source_sha is not None and identity.get("source_sha") != expected_source_sha:
        raise ValueError("evidence source_sha mismatch")
    if expected_producer_sha is not None and identity.get("producer_source_sha") != expected_producer_sha:
        raise ValueError("evidence producer_source_sha mismatch")
    if expected_image_digest is not None and identity.get("image_digest") != expected_image_digest:
        raise ValueError("evidence image_digest mismatch")
    if expected_fixture_revision is not None and identity.get("fixture_revision") != expected_fixture_revision:
        raise ValueError("evidence fixture_revision mismatch")
    if expected_auth_policy_revision is not None and identity.get("auth_policy_revision") != expected_auth_policy_revision:
        raise ValueError("evidence auth_policy_revision mismatch")

    cut_dt = parse_timestamp(identity.get("candidate_cut_at"), "candidate_cut_at")
    started_dt = parse_timestamp(identity.get("started_at"), "started_at")
    completed_dt = parse_timestamp(identity.get("completed_at"), "completed_at")
    if started_dt < cut_dt:
        raise ValueError("evidence started_at precedes candidate_cut_at")
    if completed_dt < started_dt:
        raise ValueError("evidence completed_at precedes started_at")
    if max_age_seconds is not None:
        reference_now = now or datetime.now(timezone.utc)
        age = (reference_now - completed_dt).total_seconds()
        if age > max_age_seconds:
            raise ValueError(f"evidence is stale: age {age:.1f}s exceeds max_age_seconds={max_age_seconds}")

    try:
        payload_bytes = base64.b64decode(receipt["payload_base64"], validate=True)
        payload = parse_strict_json(payload_bytes, "receipt.payload_base64")
    except Exception as exc:
        raise ValueError(f"receipt.payload_base64 is invalid: {exc}") from exc
    if not isinstance(payload, dict) or payload.get("raw_results_sha256") != actual_raw_digest:
        raise ValueError("receipt payload raw_results_sha256 does not match raw results file")

    expected_tests = {t["test_id"]: t for t in pin["governed_tests"]}
    raw_tests = raw_results.get("tests")
    if not isinstance(raw_tests, list) or not raw_tests:
        raise ValueError("raw results must include a non-empty tests array")

    seen_ids: set[str] = set()
    base_raw_dir = raw_dir if raw_dir is not None else raw_results_path.parent
    for entry in raw_tests:
        if not isinstance(entry, dict):
            raise ValueError("raw results test entry must be an object")
        test_id = entry.get("test_id")
        if not isinstance(test_id, str) or test_id not in expected_tests:
            raise ValueError(f"unexpected test_id in raw results: {test_id!r}")
        if test_id in seen_ids:
            raise ValueError(f"duplicate test_id in raw results: {test_id}")
        seen_ids.add(test_id)
        spec = expected_tests[test_id]
        if entry.get("operation") != spec["operation"] or entry.get("facet") != spec["facet"]:
            raise ValueError(f"test {test_id} operation/facet does not match suite pin")
        if entry.get("result") not in {"pass", "fail"}:
            raise ValueError(f"test {test_id} has invalid result: {entry.get('result')!r}")
        if not RAW_SHA256_RE.fullmatch(str(entry.get("response_sha256", ""))):
            raise ValueError(f"test {test_id} has invalid response_sha256")
        raw_rel = entry.get("raw_file")
        if not isinstance(raw_rel, str) or not raw_rel or Path(raw_rel).is_absolute() or ".." in Path(raw_rel).parts:
            raise ValueError(f"test {test_id} has invalid raw_file path: {raw_rel!r}")
        raw_file = base_raw_dir / raw_rel
        if not raw_file.is_file():
            raise ValueError(f"missing raw response file for {test_id}: {raw_file}")
        actual_resp_sha = sha256_hex(raw_file.read_bytes())
        if actual_resp_sha != entry["response_sha256"]:
            raise ValueError(f"raw response digest mismatch for {test_id}")

    missing_ids = sorted(set(expected_tests) - seen_ids)
    if missing_ids:
        raise ValueError(f"partial execution detected; missing required test_ids: {missing_ids}")

    if evidence.get("test_ids") != [t["test_id"] for t in raw_tests]:
        raise ValueError("evidence test_ids do not match raw results")

    payload_tests = payload.get("tests")
    if not isinstance(payload_tests, list) or len(payload_tests) != len(raw_tests):
        raise ValueError("receipt payload tests do not match raw results")
    for pt, rt in zip(payload_tests, raw_tests):
        if (
            pt.get("test_id") != rt.get("test_id")
            or pt.get("result") != rt.get("result")
            or pt.get("response_sha256") != rt.get("response_sha256")
        ):
            raise ValueError(f"receipt payload entry mismatch for {rt.get('test_id')}")

    all_passed = all(t["result"] == "pass" and not t.get("errors") for t in raw_tests)
    expected_result = "pass" if all_passed else "fail"
    if raw_results.get("result") != expected_result or receipt.get("result") != expected_result:
        raise ValueError("summary result disagrees with per-test outcomes")
    if receipt.get("facets") != {"media-schema": expected_result}:
        raise ValueError("receipt facets disagree with per-test outcomes")

    if not allow_failed_verdict and expected_result != "pass":
        raise ValueError("CoverageJSON conformance evidence verdict is fail")

    return {
        "verified": True,
        "result": expected_result,
        "evidence_digest": digest,
        "raw_results_sha256": actual_raw_digest,
        "test_count": len(raw_tests),
    }


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)

    doc_cmd = sub.add_parser("validate-doc", help="Validate a single CoverageJSON 1.0 document.")
    doc_cmd.add_argument("--input", type=Path, required=True)
    doc_cmd.add_argument("--expected-type", choices=["Coverage", "CoverageCollection"])
    doc_cmd.add_argument("--expected-domain-type", choices=["PointSeries", "Grid"])
    doc_cmd.add_argument("--validator-dir", type=Path)
    doc_cmd.add_argument("--pin", type=Path, default=DEFAULT_PIN_PATH)

    run_cmd = sub.add_parser("run", help="Run live EDR CoverageJSON 1.0 checks and emit raw + digest-bound evidence.")
    run_cmd.add_argument("--base-url", required=True)
    run_cmd.add_argument("--collection-id", required=True)
    run_cmd.add_argument("--point-coords", required=True, help="WKT POINT(lon lat)")
    run_cmd.add_argument("--multipoint-coords", required=True, help="WKT MULTIPOINT((lon lat),(lon lat))")
    run_cmd.add_argument("--cube-bbox", required=True, help="minLon,minLat,maxLon,maxLat")
    run_cmd.add_argument("--parameter-name")
    run_cmd.add_argument("--datetime")
    run_cmd.add_argument("--auth-token-env")
    run_cmd.add_argument("--candidate-source-sha", required=True)
    run_cmd.add_argument("--producer-source-sha", required=True)
    run_cmd.add_argument("--image-digest", required=True)
    run_cmd.add_argument("--candidate-cut-at", required=True)
    run_cmd.add_argument("--fixture-revision")
    run_cmd.add_argument("--auth-policy-revision")
    run_cmd.add_argument("--timeout-seconds", type=float, default=30.0)
    run_cmd.add_argument("--validator-dir", type=Path)
    run_cmd.add_argument("--output-dir", type=Path, required=True)
    run_cmd.add_argument("--pin", type=Path, default=DEFAULT_PIN_PATH)

    verify_cmd = sub.add_parser("verify", help="Fail-closed verification of raw + digest-bound evidence.")
    verify_cmd.add_argument("--evidence", type=Path, required=True)
    verify_cmd.add_argument("--raw-results", type=Path, required=True)
    verify_cmd.add_argument("--raw-dir", type=Path)
    verify_cmd.add_argument("--expected-source-sha")
    verify_cmd.add_argument("--expected-producer-sha")
    verify_cmd.add_argument("--expected-image-digest")
    verify_cmd.add_argument("--expected-fixture-revision")
    verify_cmd.add_argument("--expected-auth-policy-revision")
    verify_cmd.add_argument("--max-age-seconds", type=int)
    verify_cmd.add_argument("--allow-failed-verdict", action="store_true")
    verify_cmd.add_argument("--pin", type=Path, default=DEFAULT_PIN_PATH)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    try:
        if args.command == "validate-doc":
            pin = load_pin(args.pin)
            doc = load_strict_json_object(args.input, args.input.name)
            errors = validate_coveragejson_document(
                doc,
                expected_type=args.expected_type,
                expected_domain_type=args.expected_domain_type,
            )
            if args.validator_dir is not None:
                verify_validator_checkout(args.validator_dir, pin["sources"]["validator"]["commit_sha"])
                errors.extend(run_external_covjson_validator(args.validator_dir, args.input))
            print(json.dumps({"valid": not errors, "error_count": len(errors), "errors": errors}, indent=2))
            return 0 if not errors else 1

        if args.command == "run":
            raw_results, evidence, passed = run_live_suite(
                base_url=args.base_url,
                collection_id=args.collection_id,
                point_coords=args.point_coords,
                multipoint_coords=args.multipoint_coords,
                cube_bbox=args.cube_bbox,
                output_dir=args.output_dir,
                candidate_source_sha=args.candidate_source_sha,
                producer_source_sha=args.producer_source_sha,
                image_digest=args.image_digest,
                candidate_cut_at=args.candidate_cut_at,
                pin_path=args.pin,
                fixture_revision=args.fixture_revision,
                auth_policy_revision=args.auth_policy_revision,
                auth_token_env=args.auth_token_env,
                parameter_name=args.parameter_name,
                datetime_filter=args.datetime,
                timeout_seconds=args.timeout_seconds,
                validator_dir=args.validator_dir,
            )
            print(
                json.dumps(
                    {
                        "result": raw_results["result"],
                        "passed_tests": raw_results["passed_tests"],
                        "failed_tests": raw_results["failed_tests"],
                        "evidence_digest": evidence["evidence_digest"],
                        "raw_results_sha256": evidence["raw_results_sha256"],
                    },
                    indent=2,
                )
            )
            return 0 if passed else 1

        if args.command == "verify":
            summary = verify_evidence(
                args.evidence,
                args.raw_results,
                pin_path=args.pin,
                raw_dir=args.raw_dir,
                expected_source_sha=args.expected_source_sha,
                expected_producer_sha=args.expected_producer_sha,
                expected_image_digest=args.expected_image_digest,
                expected_fixture_revision=args.expected_fixture_revision,
                expected_auth_policy_revision=args.expected_auth_policy_revision,
                max_age_seconds=args.max_age_seconds,
                allow_failed_verdict=args.allow_failed_verdict,
            )
            print(json.dumps(summary, indent=2))
            return 0
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
