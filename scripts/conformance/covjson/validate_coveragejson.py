#!/usr/bin/env python3
"""Validate live EDR responses against CoverageJSON 1.0 and emit digest-bound evidence."""

from __future__ import annotations

import argparse
import hashlib
import json
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "certification"))
from covjson_core import (  # noqa: E402,F401
    DEFAULT_PIN_PATH,
    canonical_json_bytes,
    load_pin,
    load_strict_json_object,
    parse_strict_json,
    validate_pin,
)
from covjson_doc import (  # noqa: E402,F401
    run_external_covjson_validator,
    validate_coveragejson_document,
    verify_validator_checkout,
)
from covjson_evidence import run_live_suite, verify_evidence  # noqa: E402,F401
from nightly_producer_run import producer_run  # noqa: E402

WORKFLOW = "coveragejson-conformance-nightly.yml"
NOT_RUN_SCHEMA = "honua.coveragejson10-conformance-not-run/v1"


def emit_not_run_evidence(output_dir: Path, pin_path: Path, reason: str) -> dict:
    pin = load_pin(pin_path)
    pin_digest = "sha256:" + hashlib.sha256(pin_path.read_bytes()).hexdigest()
    payload = {
        "schema": NOT_RUN_SCHEMA,
        "workflow": WORKFLOW,
        "executionStatus": "not-run",
        "result": "not-run",
        "passed": False,
        "reason": reason,
        "suite": pin.get("suite", "coveragejson-1.0"),
        "pinSha256": pin_digest,
        "generatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    output_dir.mkdir(parents=True, exist_ok=True)
    (output_dir / "coveragejson-evidence.json").write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    return payload


def _add_run_parser(sub: argparse._SubParsersAction) -> None:
    run_cmd = sub.add_parser("run", help="Run live EDR CoverageJSON 1.0 checks and emit raw + digest-bound evidence.")
    for flag, kwargs in (
        ("--base-url", {"required": True}), ("--collection-id", {"required": True}),
        ("--point-coords", {"required": True}), ("--multipoint-coords", {"required": True}),
        ("--cube-bbox", {"required": True}), ("--parameter-name", {}), ("--datetime", {}),
        ("--auth-token-env", {}), ("--candidate-source-sha", {"required": True}),
        ("--producer-source-sha", {"required": True}), ("--image-digest", {"required": True}),
        ("--candidate-cut-at", {"required": True}), ("--fixture-revision", {}),
        ("--auth-policy-revision", {}), ("--timeout-seconds", {"type": float, "default": 30.0}),
        ("--validator-dir", {"type": Path}), ("--output-dir", {"type": Path, "required": True}),
        ("--pin", {"type": Path, "default": DEFAULT_PIN_PATH}), ("--nightly-dispatch-id", {"default": ""}),
    ):
        run_cmd.add_argument(flag, **kwargs)


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    doc_cmd = sub.add_parser("validate-doc", help="Validate a single CoverageJSON 1.0 document.")
    doc_cmd.add_argument("--input", type=Path, required=True)
    doc_cmd.add_argument("--expected-type", choices=["Coverage", "CoverageCollection"])
    doc_cmd.add_argument("--expected-domain-type", choices=["PointSeries", "Grid"])
    doc_cmd.add_argument("--validator-dir", type=Path)
    doc_cmd.add_argument("--pin", type=Path, default=DEFAULT_PIN_PATH)
    _add_run_parser(sub)
    verify_cmd = sub.add_parser("verify", help="Fail-closed verification of raw + digest-bound evidence.")
    for flag, kwargs in (
        ("--evidence", {"type": Path, "required": True}), ("--raw-results", {"type": Path, "required": True}),
        ("--raw-dir", {"type": Path}), ("--expected-source-sha", {}), ("--expected-producer-sha", {}),
        ("--expected-image-digest", {}), ("--expected-fixture-revision", {}),
        ("--expected-auth-policy-revision", {}), ("--max-age-seconds", {"type": int}),
        ("--allow-failed-verdict", {"action": "store_true"}), ("--pin", {"type": Path, "default": DEFAULT_PIN_PATH}),
    ):
        verify_cmd.add_argument(flag, **kwargs)
    not_run_cmd = sub.add_parser("not-run", help="Emit fail-closed not-run evidence when no live candidate is wired.")
    not_run_cmd.add_argument("--output-dir", type=Path, required=True)
    not_run_cmd.add_argument("--pin", type=Path, default=DEFAULT_PIN_PATH)
    not_run_cmd.add_argument("--reason", default="no live candidate base_url supplied")
    return parser


def _dispatch(args: argparse.Namespace) -> int:
    if args.command == "not-run":
        payload = emit_not_run_evidence(args.output_dir, args.pin, args.reason)
        print(json.dumps(payload, indent=2))
        return 1
    if args.command == "validate-doc":
        pin = load_pin(args.pin)
        doc = load_strict_json_object(args.input, args.input.name)
        errors = validate_coveragejson_document(doc, {"expected_type": args.expected_type, "expected_domain_type": args.expected_domain_type})
        if args.validator_dir is not None:
            verify_validator_checkout(args.validator_dir, pin["sources"]["validator"]["commit_sha"])
            errors.extend(run_external_covjson_validator(args.validator_dir, args.input))
        print(json.dumps({"valid": not errors, "error_count": len(errors), "errors": errors}, indent=2))
        return 0 if not errors else 1
    if args.command == "run":
        raw_results, evidence, passed = run_live_suite({
            "producer_run": producer_run(args.nightly_dispatch_id, WORKFLOW),
            "base_url": args.base_url, "collection_id": args.collection_id,
            "point_coords": args.point_coords, "multipoint_coords": args.multipoint_coords,
            "cube_bbox": args.cube_bbox, "output_dir": args.output_dir,
            "candidate_source_sha": args.candidate_source_sha, "producer_source_sha": args.producer_source_sha,
            "image_digest": args.image_digest, "candidate_cut_at": args.candidate_cut_at,
            "pin_path": args.pin, "fixture_revision": args.fixture_revision,
            "auth_policy_revision": args.auth_policy_revision, "auth_token_env": args.auth_token_env,
            "parameter_name": args.parameter_name, "datetime_filter": args.datetime,
            "timeout_seconds": args.timeout_seconds, "validator_dir": args.validator_dir,
        })
        print(json.dumps({"result": raw_results["result"], "passed_tests": raw_results["passed_tests"], "failed_tests": raw_results["failed_tests"], "evidence_digest": evidence["evidence_digest"], "raw_results_sha256": evidence["raw_results_sha256"]}, indent=2))
        return 0 if passed else 1
    summary = verify_evidence(args.evidence, args.raw_results, {
        "pin_path": args.pin, "raw_dir": args.raw_dir,
        "expected_source_sha": args.expected_source_sha, "expected_producer_sha": args.expected_producer_sha,
        "expected_image_digest": args.expected_image_digest, "expected_fixture_revision": args.expected_fixture_revision,
        "expected_auth_policy_revision": args.expected_auth_policy_revision,
        "max_age_seconds": args.max_age_seconds, "allow_failed_verdict": args.allow_failed_verdict,
    })
    print(json.dumps(summary, indent=2))
    return 0


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    try:
        return _dispatch(args)
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
