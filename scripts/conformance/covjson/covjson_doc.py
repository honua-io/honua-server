#!/usr/bin/env python3
"""CoverageJSON 1.0 document validator and external pinned schema runner."""

from __future__ import annotations

import math
import subprocess
from pathlib import Path
from typing import Any

from covjson_core import (
    BCP47_RE,
    HTTP_URL_RE,
    SHA40_RE,
    is_finite_number,
    is_nonempty_trimmed_str,
    is_real_int,
    load_strict_json_object,
)


def _err(code: str, detail: tuple[str, str]) -> dict[str, str]:
    path, message = detail
    return {"code": code, "path": path, "message": message}


def _validate_i18n(value: Any, path: str) -> list[dict[str, str]]:
    if not isinstance(value, dict) or not value:
        return [_err("i18n_invalid", (path, "must be a non-empty BCP 47 language-tag object"))]
    errors: list[dict[str, str]] = []
    for lang, text in value.items():
        if not isinstance(lang, str) or not BCP47_RE.fullmatch(lang):
            errors.append(_err("i18n_tag_invalid", (f"{path}.{lang}", f"invalid BCP 47 language tag: {lang!r}")))
        if not isinstance(text, str):
            errors.append(_err("i18n_value_invalid", (f"{path}.{lang}", "localized text must be a string")))
    return errors


def _validate_parameter(pair: tuple[str, Any], path: str) -> list[dict[str, str]]:
    name, param = pair
    if not isinstance(param, dict):
        return [_err("parameter_invalid", (path, "parameter must be an object"))]
    errors: list[dict[str, str]] = []
    if param.get("type") != "Parameter":
        errors.append(_err("parameter_type_invalid", (f"{path}.type", "must equal 'Parameter'")))
    if "description" in param:
        errors.extend(_validate_i18n(param["description"], f"{path}.description"))
    observed = param.get("observedProperty")
    if not isinstance(observed, dict):
        errors.append(_err("observed_property_missing", (f"{path}.observedProperty", "must be an object")))
    elif "label" not in observed:
        errors.append(_err("observed_property_label_missing", (f"{path}.observedProperty.label", "is required")))
    else:
        errors.extend(_validate_i18n(observed["label"], f"{path}.observedProperty.label"))
        if "description" in observed:
            errors.extend(_validate_i18n(observed["description"], f"{path}.observedProperty.description"))
        if "id" in observed and not isinstance(observed["id"], str):
            errors.append(_err("observed_property_id_invalid", (f"{path}.observedProperty.id", "must be a string")))
    if "unit" in param:
        unit = param["unit"]
        if not isinstance(unit, dict):
            errors.append(_err("unit_invalid", (f"{path}.unit", "must be an object")))
        elif "label" in unit:
            errors.extend(_validate_i18n(unit["label"], f"{path}.unit.label"))
    if not name:
        errors.append(_err("parameter_name_empty", (path, "parameter key must be non-empty")))
    return errors


def _axis_length(axis: Any, spec: tuple[str, str]) -> tuple[int | None, list[dict[str, str]]]:
    axis_path, axis_kind = spec
    if not isinstance(axis, dict):
        return None, [_err("axis_invalid", (axis_path, "axis must be an object"))]
    if "values" in axis:
        values = axis["values"]
        if not isinstance(values, list) or not values:
            return None, [_err("axis_values_invalid", (f"{axis_path}.values", "must be a non-empty array"))]
        valid = all(is_finite_number(v) for v in values) if axis_kind == "numeric" else all(isinstance(v, str) for v in values)
        if not valid:
            return None, [_err("axis_values_type", (f"{axis_path}.values", f"invalid {axis_kind} axis values"))]
        return len(values), []
    if axis_kind == "numeric" and {"start", "stop", "num"}.issubset(axis):
        if not (is_finite_number(axis["start"]) and is_finite_number(axis["stop"]) and is_real_int(axis["num"]) and axis["num"] >= 1):
            return None, [_err("axis_regular_invalid", (axis_path, "regular numeric axis requires finite start/stop and integer num >= 1"))]
        return axis["num"], []
    return None, [_err("axis_encoding_invalid", (axis_path, f"invalid {axis_kind} axis encoding"))]


def _validate_referencing(ref_ctx: tuple[Any, set[str], str]) -> list[dict[str, str]]:
    referencing, axis_names, path = ref_ctx
    if not isinstance(referencing, list) or not referencing:
        return [_err("referencing_missing", (path, "must be a non-empty array"))]
    errors: list[dict[str, str]] = []
    for idx, entry in enumerate(referencing):
        ep = f"{path}[{idx}]"
        if not isinstance(entry, dict):
            errors.append(_err("referencing_entry_invalid", (ep, "must be an object")))
            continue
        coords = entry.get("coordinates")
        if not isinstance(coords, list) or not coords or not all(isinstance(c, str) and c for c in coords):
            errors.append(_err("referencing_coordinates_invalid", (f"{ep}.coordinates", "must be a non-empty array of strings")))
        else:
            for coord in coords:
                if coord not in axis_names:
                    errors.append(_err("referencing_coordinate_unknown", (f"{ep}.coordinates", f"references undeclared axis {coord!r}")))
        errors.extend(_validate_ref_system(entry.get("system"), f"{ep}.system"))
    return errors


def _validate_ref_system(system: Any, path: str) -> list[dict[str, str]]:
    if not isinstance(system, dict):
        return [_err("referencing_system_missing", (path, "must be an object"))]
    sys_type = system.get("type")
    if not is_nonempty_trimmed_str(sys_type):
        return [_err("referencing_system_type_invalid", (f"{path}.type", "must be a non-empty string"))]
    if sys_type == "TemporalRS":
        cal = system.get("calendar")
        if not isinstance(cal, str) or (cal != "Gregorian" and not HTTP_URL_RE.fullmatch(cal)):
            return [_err("temporal_rs_calendar_invalid", (f"{path}.calendar", "TemporalRS requires 'calendar' equal to 'Gregorian' or an http(s) URI"))]
    elif sys_type in {"GeographicCRS", "ProjectedCRS", "VerticalCRS"} and not is_nonempty_trimmed_str(system.get("id")):
        return [_err("crs_id_missing", (f"{path}.id", f"{sys_type} requires a non-empty 'id'"))]
    return []


def _validate_ndarray_values(range_obj: dict[str, Any], path: str) -> list[dict[str, str]]:
    data_type, shape, values = range_obj["dataType"], range_obj["shape"], range_obj.get("values")
    if not isinstance(values, list) or not values:
        return [_err("ndarray_values_invalid", (f"{path}.values", "must be a non-empty array"))]
    errors: list[dict[str, str]] = []
    expected_len = math.prod(shape) if shape else 1
    if len(values) != expected_len:
        errors.append(_err("ndarray_values_length_mismatch", (f"{path}.values", f"expected {expected_len} values for shape {shape}, found {len(values)}")))
    for idx, item in enumerate(values):
        if item is None:
            continue
        ok = (
            is_finite_number(item) if data_type == "float"
            else is_real_int(item) if data_type == "integer"
            else isinstance(item, str)
        )
        if not ok:
            errors.append(_err("ndarray_value_type", (f"{path}.values[{idx}]", f"expected {data_type} or null")))
            return errors
    return errors


def _validate_ndarray(ctx: tuple[Any, dict[str, int], str]) -> list[dict[str, str]]:
    range_obj, axis_lengths, path = ctx
    if not isinstance(range_obj, dict) or range_obj.get("type") != "NdArray":
        return [_err("range_type_invalid", (f"{path}.type", "must equal 'NdArray'"))]
    if range_obj.get("dataType") not in {"float", "integer", "string"}:
        return [_err("ndarray_datatype_invalid", (f"{path}.dataType", "must be 'float', 'integer', or 'string'"))]
    axis_names, shape = range_obj.get("axisNames"), range_obj.get("shape")
    if not isinstance(axis_names, list) or not all(isinstance(a, str) and a for a in axis_names) or len(set(axis_names)) != len(axis_names):
        return [_err("ndarray_axis_names_invalid", (f"{path}.axisNames", "must be unique non-empty strings"))]
    if not isinstance(shape, list) or not all(is_real_int(s) and s >= 0 for s in shape) or len(shape) != len(axis_names):
        return [_err("ndarray_shape_invalid", (f"{path}.shape", "shape must match axisNames with non-negative integers"))]
    errors: list[dict[str, str]] = []
    for axis_name, dim in zip(axis_names, shape):
        if axis_name not in axis_lengths:
            errors.append(_err("ndarray_axis_unknown", (f"{path}.axisNames", f"axis {axis_name!r} not declared in domain.axes")))
        elif axis_lengths[axis_name] != dim:
            errors.append(_err("ndarray_axis_length_mismatch", (f"{path}.shape", f"axis {axis_name!r} length mismatch")))
    errors.extend(_validate_ndarray_values(range_obj, path))
    return errors


def _validate_domain(domain: Any, ctx: dict[str, Any]) -> tuple[dict[str, int], list[dict[str, str]]]:
    path = ctx["path"]
    if not isinstance(domain, dict):
        return {}, [_err("domain_missing", (f"{path}.domain", "Coverage requires a domain object"))]
    errors: list[dict[str, str]] = []
    if domain.get("type") != "Domain":
        errors.append(_err("domain_type_invalid", (f"{path}.domain.type", "must equal 'Domain'")))
    domain_type = domain.get("domainType")
    if ctx["expected_domain_type"] is not None and domain_type != ctx["expected_domain_type"]:
        errors.append(_err("domain_type_mismatch", (f"{path}.domain.domainType", f"expected {ctx['expected_domain_type']!r}, got {domain_type!r}")))
    axes = domain.get("axes")
    axis_lengths: dict[str, int] = {}
    if not isinstance(axes, dict) or not axes:
        errors.append(_err("domain_axes_missing", (f"{path}.domain.axes", "must be a non-empty object")))
    else:
        axis_lengths, axis_errors = _validate_axes(axes, (domain_type, f"{path}.domain.axes"))
        errors.extend(axis_errors)
    if ctx["require_referencing"] or "referencing" in domain:
        errors.extend(_validate_referencing((domain.get("referencing"), set(axes) if isinstance(axes, dict) else set(), f"{path}.domain.referencing")))
    return axis_lengths, errors


def _validate_axes(axes: dict[str, Any], spec: tuple[Any, str]) -> tuple[dict[str, int], list[dict[str, str]]]:
    domain_type, path = spec
    errors: list[dict[str, str]] = []
    if domain_type in {"Grid", "PointSeries"}:
        for extra in set(axes) - {"x", "y", "z", "t"}:
            errors.append(_err("domain_axis_unexpected", (f"{path}.{extra}", f"unexpected axis for {domain_type}")))
        for req in ("x", "y"):
            if req not in axes:
                errors.append(_err("domain_axis_missing", (f"{path}.{req}", f"{domain_type} requires axis {req!r}")))
    lengths: dict[str, int] = {}
    for axis_name, axis_val in axes.items():
        kind = "string" if axis_name == "t" else "numeric"
        length, axis_errors = _axis_length(axis_val, (f"{path}.{axis_name}", kind))
        errors.extend(axis_errors)
        if length is not None:
            lengths[axis_name] = length
            if domain_type == "PointSeries" and axis_name in {"x", "y", "z"} and length != 1:
                errors.append(_err("point_series_axis_not_singleton", (f"{path}.{axis_name}", "PointSeries spatial axis must have length 1")))
    return lengths, errors


def _validate_coverage(cov: Any, ctx: dict[str, Any]) -> list[dict[str, str]]:
    path = ctx["path"]
    if not isinstance(cov, dict) or cov.get("type") != "Coverage":
        return [_err("coverage_type_invalid", (f"{path}.type", "must equal 'Coverage'"))]
    axis_lengths, errors = _validate_domain(cov.get("domain"), ctx)
    parameters = cov.get("parameters")
    effective: dict[str, Any] = {}
    if parameters is not None:
        if not isinstance(parameters, dict) or not parameters:
            errors.append(_err("parameters_invalid", (f"{path}.parameters", "must be a non-empty object")))
        else:
            for name, param in parameters.items():
                errors.extend(_validate_parameter((name, param), f"{path}.parameters.{name}"))
            effective = parameters
    elif ctx.get("inherited_parameters"):
        effective = ctx["inherited_parameters"]
    else:
        errors.append(_err("parameters_missing", (f"{path}.parameters", "Coverage requires parameters")))
    ranges = cov.get("ranges")
    if not isinstance(ranges, dict) or not ranges:
        errors.append(_err("ranges_missing", (f"{path}.ranges", "Coverage requires a non-empty ranges object")))
        return errors
    for name, range_obj in ranges.items():
        if effective and name not in effective:
            errors.append(_err("range_parameter_unknown", (f"{path}.ranges.{name}", f"range {name!r} has no matching parameter")))
        errors.extend(_validate_ndarray((range_obj, axis_lengths, f"{path}.ranges.{name}")))
    return errors


def validate_coveragejson_document(doc: Any, expectations: dict[str, Any] | None = None) -> list[dict[str, str]]:
    opts = expectations or {}
    expected_type, expected_domain = opts.get("expected_type"), opts.get("expected_domain_type")
    errors: list[dict[str, str]] = []
    if not isinstance(doc, dict):
        errors.append(_err("document_not_object", ("$", "CoverageJSON document must be a JSON object")))
        return errors
    doc_type = doc.get("type")
    if doc_type not in {"Coverage", "CoverageCollection"}:
        errors.append(_err("type_invalid", ("$.type", f"expected 'Coverage' or 'CoverageCollection', got {doc_type!r}")))
        return errors
    if expected_type is not None and doc_type != expected_type:
        errors.append(_err("type_mismatch", ("$.type", f"expected {expected_type!r}, got {doc_type!r}")))
    if doc_type == "Coverage":
        errors.extend(_validate_coverage(doc, {"path": "$", "expected_domain_type": expected_domain, "require_referencing": True}))
        return errors
    if expected_domain is not None and doc.get("domainType") not in (None, expected_domain):
        errors.append(_err("collection_domain_type_mismatch", ("$.domainType", f"expected {expected_domain!r}, got {doc.get('domainType')!r}")))
    inherited = doc.get("parameters") if isinstance(doc.get("parameters"), dict) and doc.get("parameters") else None
    if doc.get("parameters") is not None and inherited is None:
        errors.append(_err("parameters_invalid", ("$.parameters", "must be a non-empty object")))
    elif inherited:
        for name, param in inherited.items():
            errors.extend(_validate_parameter((name, param), f"$.parameters.{name}"))
    coverages = doc.get("coverages")
    if not isinstance(coverages, list) or not coverages:
        errors.append(_err("coverages_missing", ("$.coverages", "CoverageCollection requires a non-empty coverages array")))
        return errors
    for idx, cov in enumerate(coverages):
        errors.extend(_validate_coverage(cov, {"path": f"$.coverages[{idx}]", "expected_domain_type": expected_domain, "inherited_parameters": inherited, "require_referencing": "referencing" not in doc}))
    return errors


def verify_validator_checkout(validator_dir: Path, expected_sha: str) -> str:
    if not validator_dir.is_dir():
        raise ValueError(f"validator directory does not exist: {validator_dir}")
    actual = subprocess.check_output(["git", "-C", str(validator_dir), "rev-parse", "HEAD"], text=True, stderr=subprocess.STDOUT).strip()
    if not SHA40_RE.fullmatch(actual) or actual != expected_sha:
        raise ValueError(f"validator checkout SHA {actual!r} does not match pinned SHA {expected_sha}")
    return actual


def run_external_covjson_validator(validator_dir: Path, doc_path: Path) -> list[dict[str, str]]:
    schema_dir = validator_dir / "schemas"
    if not schema_dir.is_dir():
        raise ValueError(f"covjson-validator schemas directory missing: {schema_dir}")
    try:
        import jsonschema  # type: ignore
    except ImportError as exc:
        raise ValueError("jsonschema package is required when --validator-dir is specified") from exc
    store = {s["$id"]: s for s in (load_strict_json_object(p, p.name) for p in sorted(schema_dir.glob("*.json"))) if isinstance(s.get("$id"), str)}
    root_schema = store.get("/schemas/coveragejson")
    if root_schema is None:
        raise ValueError("covjson-validator schemas missing /schemas/coveragejson")
    doc = load_strict_json_object(doc_path, doc_path.name)
    try:
        from referencing import Registry, Resource  # type: ignore
        validator = jsonschema.Draft202012Validator(root_schema, registry=Registry().with_resources((k, Resource.from_contents(v)) for k, v in store.items()))
    except ImportError:
        validator = jsonschema.Draft202012Validator(root_schema, resolver=jsonschema.RefResolver(None, referrer=None, store=store))  # type: ignore[attr-defined]
    errors: list[dict[str, str]] = []
    for err in sorted(validator.iter_errors(doc), key=lambda e: list(e.absolute_path)):
        path = "$" + "".join(f"[{p}]" if isinstance(p, int) else f".{p}" for p in err.absolute_path)
        errors.append(_err("external_schema_violation", (path, err.message)))
    return errors
