#!/usr/bin/env python3
"""Validate GeoTIFF 1.1 ETS config and emit digest-bound conformance evidence."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path

EVIDENCE_SCHEMA = "honua.geotiff11-cite-evidence/v1"
CONFIG_SCHEMA = "honua.geotiff11-cite-config/v1"
VALID_APPLICABILITY = frozenset({"applicable", "excluded", "not_applicable"})
EXPECTED_ETS_REPO = "https://github.com/opengeospatial/ets-geotiff11"
HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
IMAGE_DIGEST_RE = re.compile(r"^ghcr\.io/honua-io/honua-server@sha256:[0-9a-f]{64}$")
PASS_STATUSES = frozenset({"PASS", "PASSED", "SUCCESS"})
FAIL_STATUSES = frozenset({"FAIL", "FAILED", "FAILURE"})
SKIP_STATUSES = frozenset({"SKIP", "SKIPPED", "IGNORED"})


@dataclass(frozen=True)
class CandidateIdentity:
    server_image: str
    source_sha: str
    candidate_cut_at: str


@dataclass(frozen=True)
class Tally:
    total: int
    passed: int
    failed: int
    skipped: int
    canttell: int


@dataclass(frozen=True)
class EvaluationContext:
    results_dir: Path | None
    expected_sha: str
    observed_sha: str | None


@dataclass(frozen=True)
class EvidenceRequest:
    config: dict
    config_digest: str
    candidate: CandidateIdentity | None
    results_dir: Path | None
    observed_ets_sha: str | None = None


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return f"sha256:{digest.hexdigest()}"


def validate_candidate_identity(identity: CandidateIdentity) -> dict[str, str]:
    if not IMAGE_DIGEST_RE.fullmatch(identity.server_image):
        raise ValueError("server_image must be an immutable ghcr.io/honua-io/honua-server@sha256:<64-hex> digest")
    if not HEX40_RE.fullmatch(identity.source_sha):
        raise ValueError("source_sha must be a full 40-character lowercase commit SHA")
    parsed = datetime.fromisoformat(identity.candidate_cut_at.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError("candidate_cut_at must include a timezone offset or Z")
    return {
        "serverImage": identity.server_image,
        "sourceSha": identity.source_sha,
        "candidateCutAt": identity.candidate_cut_at,
    }


def _validate_ets_block(ets: dict) -> list[str]:
    errors: list[str] = []
    if ets.get("repository") != EXPECTED_ETS_REPO:
        errors.append(f"ets.repository must be {EXPECTED_ETS_REPO}")
    commit_sha = ets.get("commitSha", "")
    if not isinstance(commit_sha, str) or not HEX40_RE.fullmatch(commit_sha):
        errors.append("ets.commitSha must be a full 40-character lowercase commit SHA")
    if not ets.get("ref"):
        errors.append("ets.ref must be non-empty")
    classes = ets.get("conformanceClasses") or []
    class_ids = {entry.get("id") for entry in classes if isinstance(entry, dict)}
    required = {"Core", "Raster2Model_CoordinateTransformation_GeoKey"}
    if not required.issubset(class_ids):
        errors.append(f"ets.conformanceClasses missing required entries: {sorted(required - class_ids)}")
    return errors


def _validate_operation(op: dict, class_ids: set[str]) -> list[str]:
    errors: list[str] = []
    op_id = op.get("id")
    if not isinstance(op_id, str) or not op_id.strip():
        return ["operation is missing a non-empty id"]

    applicability = op.get("applicability")
    if applicability not in VALID_APPLICABILITY:
        errors.append(f"{op_id}: invalid applicability {applicability!r}")
    rationale = op.get("rationale", "")
    if not isinstance(rationale, str) or not rationale.strip():
        errors.append(f"{op_id}: rationale must be non-empty")
    if applicability == "applicable" and not op.get("requestTemplate"):
        errors.append(f"{op_id}: applicable operation requires requestTemplate")
    for cls in op.get("conformanceClasses") or []:
        if cls not in class_ids:
            errors.append(f"{op_id}: unknown conformance class {cls!r}")
    return errors


def validate_config(config: dict) -> list[str]:
    errors: list[str] = []
    if config.get("schema") != CONFIG_SCHEMA:
        errors.append(f"schema must be {CONFIG_SCHEMA}")
    if config.get("mode") not in {"diagnostic", "release"}:
        errors.append("mode must be 'diagnostic' or 'release'")
    ets = config.get("ets")
    if not isinstance(ets, dict):
        return errors + ["ets block must be an object"]
    errors.extend(_validate_ets_block(ets))
    class_ids = {entry.get("id") for entry in ets.get("conformanceClasses") or [] if isinstance(entry, dict)}
    ops = config.get("operations")
    if not isinstance(ops, list) or not ops:
        return errors + ["operations must be a non-empty list"]
    seen_ids: set[str] = set()
    for op in ops:
        if not isinstance(op, dict):
            errors.append("operation entry must be an object")
            continue
        op_id = op.get("id")
        if isinstance(op_id, str) and op_id.strip():
            if op_id in seen_ids:
                errors.append(f"duplicate operation id: {op_id}")
            seen_ids.add(op_id)
        errors.extend(_validate_operation(op, class_ids))
    return errors


def load_validated_config(config_path: Path) -> tuple[dict, str]:
    config = json.loads(config_path.read_text(encoding="utf-8"))
    errors = validate_config(config)
    if errors:
        raise ValueError("Invalid GeoTIFF 1.1 config:\n- " + "\n- ".join(errors))
    return config, sha256_file(config_path)


def write_test_run_props(iut_path: Path, output_path: Path) -> Path:
    root = ET.Element("properties", {"version": "1.0"})
    comment = ET.SubElement(root, "comment")
    comment.text = "GeoTIFF 1.1 ETS test run arguments"
    entry = ET.SubElement(root, "entry", {"key": "iut"})
    entry.text = iut_path.resolve().as_uri()
    output_path.parent.mkdir(parents=True, exist_ok=True)
    xml_bytes = ET.tostring(root, encoding="utf-8", xml_declaration=True)
    header = b'<!DOCTYPE properties SYSTEM "http://java.sun.com/dtd/properties.dtd">\n'
    first_nl = xml_bytes.find(b"?>") + 2
    output_path.write_bytes(xml_bytes[:first_nl] + b"\n" + header + xml_bytes[first_nl:] + b"\n")
    return output_path


def parse_testng_results(xml_path: Path) -> tuple[Tally, list[dict[str, str]], list[str]]:
    root = ET.parse(xml_path).getroot()
    passed = failed = skipped = canttell = 0
    failures: list[dict[str, str]] = []
    for node in root.findall(".//test/class/test-method"):
        if node.get("is-config", "false").lower() == "true":
            continue
        status = node.get("status", "UNKNOWN").upper()
        name = node.get("name", "")
        if status in PASS_STATUSES:
            passed += 1
        elif status in FAIL_STATUSES:
            failed += 1
            failures.append({"test": name, "status": status})
        elif status in SKIP_STATUSES:
            skipped += 1
            failures.append({"test": name, "status": status})
        else:
            canttell += 1
            failures.append({"test": name, "status": status})
    observed = Tally(passed + failed + skipped + canttell, passed, failed, skipped, canttell)
    errors = _check_root_accounting(root, observed)
    return observed, failures, errors


def _check_root_accounting(root: ET.Element, observed: Tally) -> list[str]:
    if observed.total == 0:
        return ["TestNG results contain zero executed test methods"]
    attrs = ("total", "passed", "failed", "skipped", "ignored")
    if not any(root.get(a) is not None for a in attrs):
        return []
    vals = {a: int(root.get(a, "0")) for a in attrs}
    if any(v < 0 for v in vals.values()):
        return ["TestNG root counts cannot be negative"]
    expected = (vals["total"], vals["passed"], vals["failed"], vals["skipped"] + vals["ignored"])
    actual = (observed.total, observed.passed, observed.failed, observed.skipped)
    if expected != actual:
        return [f"TestNG root accounting mismatch: root={expected} parsed={actual}"]
    return []


def _evaluate_operation(op: dict, ctx: EvaluationContext) -> dict:
    applicability = op["applicability"]
    base = {
        "id": op["id"],
        "surface": op["surface"],
        "routes": op["routes"],
        "applicability": applicability,
        "conformanceClasses": op["conformanceClasses"],
        "rationale": op["rationale"],
    }
    if applicability in {"excluded", "not_applicable"}:
        return {**base, "verdict": applicability}
    if ctx.observed_sha is not None and ctx.observed_sha != ctx.expected_sha:
        return {**base, "verdict": "ets_sha_mismatch", "errors": [f"expected {ctx.expected_sha}, got {ctx.observed_sha}"]}
    if ctx.results_dir is None:
        return {**base, "verdict": "missing_raw_result"}
    if ctx.observed_sha != ctx.expected_sha:
        return {**base, "verdict": "ets_sha_mismatch", "errors": [f"expected {ctx.expected_sha}, got {ctx.observed_sha}"]}
    return _score_executed_operation(base, op["id"], ctx.results_dir)


def _score_executed_operation(base: dict, op_id: str, results_dir: Path) -> dict:
    op_dir = results_dir / op_id
    xml_path = op_dir / "testng-results.xml"
    artifact_path = op_dir / "response.tif"
    if not xml_path.is_file() or not artifact_path.is_file():
        return {**base, "verdict": "missing_raw_result"}
    tally, failures, errors = parse_testng_results(xml_path)
    digests = {
        "artifactSha256": sha256_file(artifact_path),
        "rawResultsSha256": sha256_file(xml_path),
    }
    expected_digest_file = op_dir / "response.tif.sha256"
    if expected_digest_file.is_file():
        tokens = expected_digest_file.read_text(encoding="utf-8").strip().split()
        recorded = tokens[0] if tokens else ""
        if not recorded or recorded.removeprefix("sha256:") != digests["artifactSha256"].removeprefix("sha256:"):
            errors.append("response.tif digest does not match recorded response.tif.sha256")
    verdict = "pass" if not errors and tally.failed == 0 and tally.skipped == 0 and tally.canttell == 0 else "fail"
    return {
        **base,
        "verdict": verdict,
        "counts": {
            "total": tally.total,
            "passed": tally.passed,
            "failed": tally.failed,
            "skipped": tally.skipped,
            "canttell": tally.canttell,
        },
        "digests": digests,
        "failures": failures,
        "errors": errors,
    }


def _resolve_observed_sha(observed_ets_sha: str | None, results_dir: Path | None) -> str | None:
    normalized = observed_ets_sha.strip() if observed_ets_sha is not None else ""
    if normalized:
        return normalized
    if results_dir is not None:
        raise ValueError("observed_ets_sha is required when scoring executed results")
    return None


def build_evidence(request: EvidenceRequest) -> dict:
    expected_sha = request.config["ets"]["commitSha"]
    observed_sha = _resolve_observed_sha(request.observed_ets_sha, request.results_dir)
    candidate_block = validate_candidate_identity(request.candidate) if request.candidate is not None else None
    if request.results_dir is not None and candidate_block is None:
        raise ValueError("candidate identity is required when scoring executed results")
    ctx = EvaluationContext(request.results_dir, expected_sha, observed_sha)
    operations = [_evaluate_operation(op, ctx) for op in request.config["operations"]]
    applicable = [op for op in operations if op["applicability"] == "applicable"]
    all_applicable_passed = bool(applicable) and all(op["verdict"] == "pass" for op in applicable)
    execution_status = "not-run" if request.results_dir is None else ("pass" if all_applicable_passed else "fail")
    unwired_reason = "no live candidate base_url supplied" if request.results_dir is None else None
    return {
        "schema": EVIDENCE_SCHEMA,
        "generatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "mode": request.config["mode"],
        "releaseRequired": request.config["releaseRequired"],
        "executionStatus": execution_status,
        "unwiredReason": unwired_reason,
        "configDigest": request.config_digest,
        "ets": {
            "repository": request.config["ets"]["repository"],
            "ref": request.config["ets"]["ref"],
            "pinnedCommitSha": expected_sha,
            "observedCommitSha": observed_sha,
            "specVersion": request.config["ets"]["specVersion"],
        },
        "candidate": candidate_block,
        "fixture": request.config["fixture"],
        "allApplicablePassed": all_applicable_passed,
        "operations": operations,
    }


def _parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Validate GeoTIFF 1.1 ETS config and emit evidence.")
    parser.add_argument("--config", type=Path, default=Path(__file__).with_name("config.json"))
    parser.add_argument("--check-config", action="store_true")
    parser.add_argument("--emit-props", type=Path, help="Write test-run-props.xml to this path.")
    parser.add_argument("--iut", type=Path, help="Path to GeoTIFF artifact when using --emit-props.")
    parser.add_argument("--results-dir", type=Path)
    parser.add_argument("--observed-ets-sha")
    parser.add_argument("--server-image")
    parser.add_argument("--source-sha")
    parser.add_argument("--candidate-cut-at")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--allow-unwired", action="store_true")
    return parser.parse_args(argv)


def _resolve_candidate(args: argparse.Namespace) -> CandidateIdentity | None:
    parts = (args.server_image, args.source_sha, args.candidate_cut_at)
    if all(p is None for p in parts):
        return None
    if not all(parts):
        raise ValueError("Specify all three of --server-image, --source-sha, and --candidate-cut-at, or none")
    return CandidateIdentity(args.server_image, args.source_sha, args.candidate_cut_at)


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    config, digest = load_validated_config(args.config)
    if args.check_config:
        print(json.dumps({"status": "ok", "configDigest": digest, "pinnedCommitSha": config["ets"]["commitSha"]}))
        return 0
    if args.emit_props is not None:
        if args.iut is None:
            raise ValueError("--iut is required with --emit-props")
        write_test_run_props(args.iut, args.emit_props)
        return 0
    candidate = _resolve_candidate(args)
    request = EvidenceRequest(config, digest, candidate, args.results_dir, args.observed_ets_sha)
    evidence = build_evidence(request)
    rendered = json.dumps(evidence, indent=2) + "\n"
    if args.output is not None:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(rendered, encoding="utf-8")
    else:
        print(rendered, end="")
    if evidence["executionStatus"] == "not-run":
        return 0 if args.allow_unwired else 1
    return 0 if evidence["allApplicablePassed"] else 1


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        raise SystemExit(2)
