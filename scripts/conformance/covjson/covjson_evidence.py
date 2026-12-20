#!/usr/bin/env python3
"""Live EDR CoverageJSON runner and fail-closed evidence verifier."""

from __future__ import annotations

import base64
import json
import os
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from covjson_core import (
    DEFAULT_PIN_PATH,
    EVIDENCE_SCHEMA,
    HTTP_URL_RE,
    RAW_RESULTS_SCHEMA,
    RAW_SHA256_RE,
    RECEIPT_SCHEMA,
    REVISION_RE,
    SHA256_DIGEST_RE,
    SHA40_RE,
    canonical_json_bytes,
    format_utc,
    is_nonempty_trimmed_str,
    load_pin,
    load_strict_json_object,
    parse_strict_json,
    parse_timestamp,
    sha256_hex,
    sha256_prefixed,
)
from covjson_doc import run_external_covjson_validator, validate_coveragejson_document, verify_validator_checkout


def _build_query_url(cfg: dict[str, Any], query_kind: str) -> tuple[str, str]:
    base = cfg["base_url"].rstrip("/")
    encoded_col = urllib.parse.quote(cfg["collection_id"], safe="")
    params: list[tuple[str, str]] = [("f", "CoverageJSON"), ("crs", "CRS84")]
    if query_kind == "position":
        rel_path = f"/edr/collections/{encoded_col}/position"
        params.append(("coords", cfg["point_coords"]))
    elif query_kind == "position-multipoint":
        rel_path = f"/edr/collections/{encoded_col}/position"
        params.append(("coords", cfg["multipoint_coords"]))
    elif query_kind == "cube":
        rel_path = f"/edr/collections/{encoded_col}/cube"
        params.append(("bbox", cfg["cube_bbox"]))
    else:
        raise ValueError(f"unsupported query_kind: {query_kind}")
    if cfg.get("parameter_name"):
        params.append(("parameter-name", cfg["parameter_name"]))
    if cfg.get("datetime_filter"):
        params.append(("datetime", cfg["datetime_filter"]))
    sanitized = f"{rel_path}?{urllib.parse.urlencode(params)}"
    return f"{base}{sanitized}", sanitized


def _fetch_live(url: str, headers: dict[str, str], timeout_seconds: float) -> dict[str, Any]:
    request = urllib.request.Request(url, headers=headers, method="GET")
    started_at = datetime.now(timezone.utc)
    try:
        with urllib.request.urlopen(request, timeout=timeout_seconds) as response:
            body, status, content_type = response.read(), int(response.status), response.headers.get("Content-Type")
    except urllib.error.HTTPError as exc:
        body, status = exc.read(), int(exc.code)
        content_type = exc.headers.get("Content-Type") if exc.headers else None
    completed_at = datetime.now(timezone.utc)
    return {
        "status": status, "content_type": content_type, "body": body,
        "bytes": len(body), "sha256": sha256_hex(body),
        "started_at": format_utc(started_at), "completed_at": format_utc(completed_at),
    }


def _execute_test_case(test: dict[str, Any], cfg: dict[str, Any], run_ctx: dict[str, Any]) -> dict[str, Any]:
    test_id = test["test_id"]
    url, sanitized = _build_query_url(cfg, test["query_kind"])
    obs = _fetch_live(url, run_ctx["headers"], float(cfg.get("timeout_seconds", 30.0)))
    raw_file = run_ctx["raw_dir"] / f"{test_id}.response.json"
    raw_file.write_bytes(obs["body"])
    errors: list[dict[str, str]] = []
    if obs["status"] != 200:
        errors.append({"code": "http_status_unexpected", "path": "$.http.status", "message": f"expected HTTP 200, got {obs['status']}"})
    media_base = (obs["content_type"] or "").split(";", 1)[0].strip().lower()
    if media_base not in run_ctx["allowed_media"]:
        errors.append({"code": "media_type_unexpected", "path": "$.http.content_type", "message": f"unexpected media type {obs['content_type']!r}"})
    parsed = None
    parsed_ok = False
    if obs["bytes"] == 0:
        errors.append({"code": "empty_response", "path": "$", "message": "response body is empty"})
    else:
        try:
            parsed = parse_strict_json(obs["body"], test_id)
            parsed_ok = True
        except ValueError as exc:
            errors.append({"code": "json_malformed", "path": "$", "message": str(exc)})
    if parsed_ok:
        if not isinstance(parsed, dict):
            errors.append({"code": "root_not_object", "path": "$", "message": f"CoverageJSON root must be a JSON object, got {type(parsed).__name__}"})
        else:
            errors.extend(validate_coveragejson_document(parsed, {"expected_type": test["expected_coverage_type"], "expected_domain_type": test["expected_domain_type"]}))
            if cfg.get("validator_dir") is not None:
                errors.extend(run_external_covjson_validator(cfg["validator_dir"], raw_file))
    return {
        "test_id": test_id, "operation": test["operation"], "facet": test["facet"], "query_kind": test["query_kind"],
        "request_path": sanitized, "http_status": obs["status"], "content_type": obs["content_type"],
        "response_bytes": obs["bytes"], "response_sha256": obs["sha256"], "raw_file": f"raw/{raw_file.name}",
        "started_at": obs["started_at"], "completed_at": obs["completed_at"],
        "result": "pass" if not errors else "fail", "error_count": len(errors), "errors": errors,
    }


def _prepare_run_context(cfg: dict[str, Any], pin: dict[str, Any]) -> dict[str, Any]:
    if not HTTP_URL_RE.fullmatch(cfg["base_url"]):
        raise ValueError(f"base_url must be an http(s) URL: {cfg['base_url']!r}")
    if not is_nonempty_trimmed_str(cfg["collection_id"]):
        raise ValueError("collection_id must be a non-empty trimmed string")
    if not SHA40_RE.fullmatch(cfg["candidate_source_sha"]) or not SHA40_RE.fullmatch(cfg["producer_source_sha"]):
        raise ValueError("source and producer SHAs must be lowercase full 40-char commit SHAs")
    if not SHA256_DIGEST_RE.fullmatch(cfg["image_digest"]):
        raise ValueError("image_digest must be a lowercase sha256:<64 hex> digest")
    cut_dt = parse_timestamp(cfg["candidate_cut_at"], "candidate_cut_at")
    fixture = cfg.get("fixture_revision") or pin["fixture_revision_template"].replace("{source_sha}", cfg["candidate_source_sha"])
    auth = cfg.get("auth_policy_revision") or pin["auth_policy_revision"]
    if not REVISION_RE.fullmatch(fixture) or not REVISION_RE.fullmatch(auth):
        raise ValueError("invalid fixture_revision or auth_policy_revision")
    pinned_sha = pin["sources"]["validator"]["commit_sha"]
    validator_dir = cfg.get("validator_dir")
    executed_sha = verify_validator_checkout(validator_dir, pinned_sha) if validator_dir else None
    headers = {"Accept": ", ".join(pin["media_types"])}
    auth_token = None
    if cfg.get("auth_token_env"):
        auth_token = os.environ.get(cfg["auth_token_env"])
        if not auth_token:
            raise ValueError(f"auth token env var {cfg['auth_token_env']!r} is unset or empty")
        headers["Authorization"] = f"Bearer {auth_token}"
    raw_dir = Path(cfg["output_dir"]) / "raw"
    raw_dir.mkdir(parents=True, exist_ok=True)
    started = datetime.now(timezone.utc)
    if started < cut_dt:
        raise ValueError("suite execution start precedes candidate_cut_at")
    return {
        "fixture": fixture, "auth": auth, "executed_sha": executed_sha, "headers": headers,
        "authenticated": bool(auth_token), "raw_dir": raw_dir, "started_str": format_utc(started),
        "allowed_media": {m.lower() for m in pin["media_types"]},
        "validator_mode": "builtin+covjson-validator" if validator_dir else "builtin-coveragejson-1.0",
    }


def _build_receipt(cfg: dict[str, Any], pin: dict[str, Any], meta: dict[str, Any]) -> dict[str, Any]:
    state, overall, completed_str, raw_digest = meta["state"], meta["overall"], meta["completed_str"], meta["raw_digest"]
    payload = {
        "suite_id": pin["suite_id"], "validator_commit_sha": state["executed_sha"],
        "specification_commit_sha": pin["sources"]["specification"]["commit_sha"], "raw_results_sha256": raw_digest,
        "tests": [{k: t[k] for k in ("test_id", "operation", "facet", "result", "response_sha256", "error_count")} for t in state["tests"]],
    }
    producer_run = cfg.get("producer_run") or {
        "repository": os.environ.get("GITHUB_REPOSITORY", "local"),
        "workflow": os.environ.get("GITHUB_WORKFLOW", "coveragejson-conformance-nightly.yml"),
        "run_id": int(os.environ["GITHUB_RUN_ID"]) if os.environ.get("GITHUB_RUN_ID", "").isdigit() else 0,
        "run_attempt": int(os.environ["GITHUB_RUN_ATTEMPT"]) if os.environ.get("GITHUB_RUN_ATTEMPT", "").isdigit() else 0,
    }
    return {
        "schema": RECEIPT_SCHEMA, "result": overall, "facets": {"media-schema": overall},
        "payload_base64": base64.b64encode(canonical_json_bytes(payload)).decode("ascii"),
        "identity": {
            "capability_key": pin["capability_key"], "surface": pin["surface"], "operation": pin["capability_key"],
            "canonical_client": pin["canonical_client"], "client_version": f"{pin['sources']['validator']['repository']}@{state['executed_sha']}" if state["executed_sha"] else "honua-builtin-coveragejson-1.0",
            "deployment_target": pin["deployment_target"], "source_sha": cfg["candidate_source_sha"],
            "producer_source_sha": cfg["producer_source_sha"], "image_digest": cfg["image_digest"],
            "fixture_revision": state["fixture"], "contract_revision": pin["contract_revision"],
            "auth_policy_revision": state["auth"], "started_at": state["started_str"], "completed_at": completed_str,
            "maturity": pin["maturity"], "required_tier": pin["required_tier"],
            "requirements_revision": pin["contract_revision"], "producer_run": producer_run,
            "candidate_cut_at": cfg["candidate_cut_at"],
        },
    }


def _emit_bundle(cfg: dict[str, Any], pin: dict[str, Any], state: dict[str, Any]) -> tuple[dict[str, Any], dict[str, Any]]:
    tests = state["tests"]
    overall = "pass" if tests and all(t["result"] == "pass" for t in tests) else "fail"
    completed_str = format_utc(datetime.now(timezone.utc))
    raw_results = {
        "schema": RAW_RESULTS_SCHEMA, "suite_id": pin["suite_id"], "validator_mode": state["validator_mode"],
        "validator_repository": pin["sources"]["validator"]["repository"], "validator_commit_sha": state["executed_sha"],
        "specification_repository": pin["sources"]["specification"]["repository"], "specification_commit_sha": pin["sources"]["specification"]["commit_sha"],
        "source_sha": cfg["candidate_source_sha"], "producer_source_sha": cfg["producer_source_sha"],
        "image_digest": cfg["image_digest"], "candidate_cut_at": cfg["candidate_cut_at"],
        "fixture_revision": state["fixture"], "auth_policy_revision": state["auth"],
        "authenticated_request": state["authenticated"], "collection_id": cfg["collection_id"],
        "started_at": state["started_str"], "completed_at": completed_str, "result": overall,
        "total_tests": len(tests), "passed_tests": sum(t["result"] == "pass" for t in tests),
        "failed_tests": sum(t["result"] != "pass" for t in tests), "tests": tests,
    }
    raw_bytes = json.dumps(raw_results, indent=2, sort_keys=True, ensure_ascii=False).encode("utf-8") + b"\n"
    raw_path = Path(cfg["output_dir"]) / "coveragejson-raw-results.json"
    raw_path.write_bytes(raw_bytes)
    raw_digest = sha256_prefixed(raw_bytes)
    receipt = _build_receipt(cfg, pin, {"state": state, "overall": overall, "completed_str": completed_str, "raw_digest": raw_digest})
    evidence = {
        "schema": EVIDENCE_SCHEMA, "evidence_digest": sha256_prefixed(canonical_json_bytes(receipt)),
        "raw_results_file": raw_path.name, "raw_results_sha256": raw_digest,
        "operations": sorted({t["operation"] for t in tests}), "test_ids": [t["test_id"] for t in tests],
        "receipt": receipt,
    }
    (Path(cfg["output_dir"]) / "coveragejson-evidence.json").write_bytes(json.dumps(evidence, indent=2, sort_keys=True, ensure_ascii=False).encode("utf-8") + b"\n")
    return raw_results, evidence


def run_live_suite(config: dict[str, Any]) -> tuple[dict[str, Any], dict[str, Any], bool]:
    pin = load_pin(Path(config.get("pin_path", DEFAULT_PIN_PATH)))
    run_ctx = _prepare_run_context(config, pin)
    run_ctx["tests"] = [_execute_test_case(test, config, run_ctx) for test in pin["governed_tests"]]
    raw_results, evidence = _emit_bundle(config, pin, run_ctx)
    return raw_results, evidence, raw_results["result"] == "pass"


def _verify_identity_and_times(evidence: dict[str, Any], raw_results: dict[str, Any], opts: dict[str, Any]) -> None:
    identity = evidence["receipt"]["identity"]
    pin = opts["pin"]
    pinned_val = pin["sources"]["validator"]["commit_sha"]
    mode = raw_results.get("validator_mode")
    if raw_results.get("specification_commit_sha") != pin["sources"]["specification"]["commit_sha"]:
        raise ValueError("raw results pinned SHA mismatch")
    if mode == "builtin+covjson-validator":
        if raw_results.get("validator_commit_sha") != pinned_val:
            raise ValueError("raw results pinned SHA mismatch")
        if identity.get("client_version") != f"{pin['sources']['validator']['repository']}@{pinned_val}":
            raise ValueError("receipt identity client_version does not match pinned validator SHA")
    elif mode == "builtin-coveragejson-1.0" and opts.get("allow_builtin_only"):
        if raw_results.get("validator_commit_sha") is not None or identity.get("client_version") != "honua-builtin-coveragejson-1.0":
            raise ValueError("built-in evidence must not claim a pinned validator SHA")
    else:
        raise ValueError(f"evidence validator_mode {mode!r} is non-certifying; pinned upstream validator execution is required")
    if identity.get("capability_key") != pin["capability_key"] or identity.get("surface") != pin["surface"]:
        raise ValueError("receipt identity capability_key/surface does not match suite pin")
    for key in ("source_sha", "producer_source_sha", "image_digest", "candidate_cut_at", "fixture_revision", "auth_policy_revision", "started_at", "completed_at"):
        if identity.get(key) != raw_results.get(key):
            raise ValueError(f"identity.{key} does not match raw_results.{key}")
    for field in ("source_sha", "producer_source_sha", "image_digest", "fixture_revision", "auth_policy_revision"):
        exp = opts.get(f"expected_{field}" if field != "producer_source_sha" else "expected_producer_sha")
        if exp is not None and identity.get(field) != exp:
            raise ValueError(f"evidence {field} mismatch")
    cut_dt, start_dt, end_dt = parse_timestamp(identity["candidate_cut_at"]), parse_timestamp(identity["started_at"]), parse_timestamp(identity["completed_at"])
    if start_dt < cut_dt or end_dt < start_dt:
        raise ValueError("evidence timestamps are inverted")
    max_age = opts.get("max_age_seconds")
    if max_age is not None and ((opts.get("now") or datetime.now(timezone.utc)) - end_dt).total_seconds() > max_age:
        raise ValueError("evidence is stale")


def _verify_tests_and_raw_files(raw_results: dict[str, Any], evidence: dict[str, Any], opts: dict[str, Any]) -> str:
    expected_tests = {t["test_id"]: t for t in opts["pin"]["governed_tests"]}
    raw_tests = raw_results.get("tests")
    if not isinstance(raw_tests, list) or not raw_tests:
        raise ValueError("raw results must include a non-empty tests array")
    seen: set[str] = set()
    base_dir = opts["raw_dir"]
    for entry in raw_tests:
        tid = entry.get("test_id") if isinstance(entry, dict) else None
        if not isinstance(tid, str) or tid not in expected_tests or tid in seen:
            raise ValueError(f"unexpected or duplicate test_id in raw results: {tid!r}")
        seen.add(tid)
        raw_rel = entry.get("raw_file")
        if not isinstance(raw_rel, str) or not raw_rel or Path(raw_rel).is_absolute() or ".." in Path(raw_rel).parts:
            raise ValueError(f"test {tid} has invalid raw_file path")
        raw_file = base_dir / raw_rel
        if not raw_file.is_file() or not RAW_SHA256_RE.fullmatch(str(entry.get("response_sha256", ""))):
            raise ValueError(f"missing raw response file or invalid digest for {tid}")
        if sha256_hex(raw_file.read_bytes()) != entry["response_sha256"]:
            raise ValueError(f"raw response digest mismatch for {tid}")
    missing = sorted(set(expected_tests) - seen)
    if missing:
        raise ValueError(f"partial execution detected; missing required test_ids: {missing}")
    if evidence.get("test_ids") != [t["test_id"] for t in raw_tests]:
        raise ValueError("evidence test_ids do not match raw results")
    verdict = "pass" if all(t["result"] == "pass" and not t.get("errors") for t in raw_tests) else "fail"
    if raw_results.get("result") != verdict or evidence["receipt"].get("result") != verdict or evidence["receipt"].get("facets") != {"media-schema": verdict}:
        raise ValueError("summary result disagrees with per-test outcomes")
    return verdict


def verify_evidence(evidence_path: Path, raw_results_path: Path, options: dict[str, Any] | None = None) -> dict[str, Any]:
    opts = dict(options or {})
    pin = load_pin(Path(opts.get("pin_path", DEFAULT_PIN_PATH)))
    evidence = load_strict_json_object(evidence_path, "evidence")
    digest = evidence.get("evidence_digest")
    if evidence.get("schema") != EVIDENCE_SCHEMA or not isinstance(digest, str) or not SHA256_DIGEST_RE.fullmatch(digest):
        raise ValueError("evidence_digest is missing or invalid")
    receipt = evidence.get("receipt")
    if not isinstance(receipt, dict) or receipt.get("schema") != RECEIPT_SCHEMA:
        raise ValueError(f"receipt schema must be {RECEIPT_SCHEMA}")
    if sha256_prefixed(canonical_json_bytes(receipt)) != digest:
        raise ValueError("evidence_digest mismatch")
    raw_bytes = raw_results_path.read_bytes()
    raw_digest = sha256_prefixed(raw_bytes)
    if evidence.get("raw_results_sha256") != raw_digest:
        raise ValueError("raw_results_sha256 mismatch")
    raw_results = parse_strict_json(raw_bytes, raw_results_path.name)
    opts.update({"pin": pin, "raw_dir": opts.get("raw_dir") or raw_results_path.parent})
    _verify_identity_and_times(evidence, raw_results, opts)
    payload = parse_strict_json(base64.b64decode(receipt["payload_base64"], validate=True), "payload_base64")
    if payload.get("raw_results_sha256") != raw_digest:
        raise ValueError("receipt payload raw_results_sha256 does not match raw results file")
    verdict = _verify_tests_and_raw_files(raw_results, evidence, opts)
    if not opts.get("allow_failed_verdict") and verdict != "pass":
        raise ValueError("CoverageJSON conformance evidence verdict is fail")
    return {"verified": True, "result": verdict, "evidence_digest": digest, "raw_results_sha256": raw_digest, "test_count": len(raw_results["tests"])}
