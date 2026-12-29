#!/usr/bin/env python3
"""Execute FIX2-* fixture expansion cases against a candidate server and verify v2 receipts."""
from __future__ import annotations

import argparse
import importlib.util
import json
import re
import sys
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

RECEIPT_SCHEMA = "honua.fixture-expansion-v2-receipt/v1"
HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
TRANCHE2_FAMILIES = frozenset(
    {"crs-axis", "limits", "range-conditional-http", "auth-denial", "recovery"}
)


def _load_sibling(module_name: str, filename: str):
    script = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(module_name, script)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


VERIFIER = _load_sibling("verify_fixture_expansion_v2", "verify-fixture-expansion-v2.py")
PROBES = _load_sibling("fixture_expansion_v2_probes", "fixture_expansion_v2_probes.py")


@dataclass(frozen=True)
class CandidateTarget:
    base_url: str
    source_sha: str
    image_digest: str
    cut_at: str


def _parse_iso_timestamp(value: Any, field_name: str) -> datetime:
    if not isinstance(value, str) or not value.strip():
        raise ValueError(f"{field_name} must be a non-empty ISO-8601 timestamp")
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError(f"{field_name} must include a timezone offset or Z")
    return parsed


def validate_candidate(target: CandidateTarget) -> dict[str, str]:
    if not target.base_url.startswith(("http://", "https://")):
        raise ValueError("base_url must start with http:// or https://")
    if not HEX40_RE.fullmatch(target.source_sha):
        raise ValueError("source_sha must be a 40-character lowercase hex SHA")
    if not DIGEST_RE.fullmatch(target.image_digest):
        raise ValueError("image_digest must be a sha256:<64-hex> digest")
    _parse_iso_timestamp(target.cut_at, "cut_at")
    return {
        "baseUrl": target.base_url.rstrip("/"),
        "sourceSha": target.source_sha,
        "imageDigest": target.image_digest,
        "cutAt": target.cut_at,
    }


def _select_cases_for_families(manifest: dict[str, Any], families: set[str] | None) -> list[dict[str, Any]]:
    chosen = families if families is not None else set(TRANCHE2_FAMILIES)
    return [case for case in manifest["spec"]["cases"] if case["family"] in chosen]


def _build_receipt(
    manifest: dict[str, Any],
    candidate_block: dict[str, str],
    results: list[dict[str, Any]],
) -> dict[str, Any]:
    passed = sum(1 for row in results if row["status"] == "pass")
    failed = len(results) - passed
    body: dict[str, Any] = {
        "schema": RECEIPT_SCHEMA,
        "manifestId": manifest["manifestId"],
        "specRevision": manifest["specRevision"],
        "baseFixture": {
            "fixtureRevision": manifest["baseFixture"]["fixtureRevision"],
            "serverConfigRevision": manifest["baseFixture"]["serverConfigRevision"],
            "authPolicyRevision": manifest["baseFixture"]["authPolicyRevision"],
        },
        "candidate": candidate_block,
        "generatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "summary": {
            "total": len(results),
            "passed": passed,
            "failed": failed,
            "families": sorted({row["family"] for row in results}),
        },
        "results": results,
    }
    return {**body, "receiptDigest": VERIFIER.canonical_json_digest(body)}


def run_harness(
    root: Path,
    target: CandidateTarget,
    options: dict[str, Any],
) -> tuple[dict[str, Any], bool]:
    manifest = json.loads((root / VERIFIER.EXPANSION_RELATIVE_PATH).read_text(encoding="utf-8"))
    problems = VERIFIER.verify(manifest, root)
    if problems:
        raise ValueError(f"manifest verification failed: {problems[0]}")
    candidate_block = validate_candidate(target)
    settings = PROBES.build_settings(candidate_block["baseUrl"], options)
    probes = PROBES.static_probe_table(settings)
    selected = (
        manifest["spec"]["cases"]
        if options.get("run_all")
        else _select_cases_for_families(manifest, options.get("families"))
    )
    results = [PROBES.execute_case(case, probes, settings) for case in selected]
    receipt = _build_receipt(manifest, candidate_block, results)
    return receipt, receipt["summary"]["failed"] == 0 and receipt["summary"]["total"] > 0


def _verify_receipt_identity(receipt: dict[str, Any], expected: dict[str, Any]) -> list[str]:
    problems: list[str] = []
    candidate = receipt.get("candidate")
    if not isinstance(candidate, dict):
        return ["receipt.candidate must be an object"]
    cut_at_dt: datetime | None = None
    try:
        validate_candidate(CandidateTarget(
            base_url=str(candidate.get("baseUrl", "")),
            source_sha=str(candidate.get("sourceSha", "")),
            image_digest=str(candidate.get("imageDigest", "")),
            cut_at=str(candidate.get("cutAt", "")),
        ))
        cut_at_dt = _parse_iso_timestamp(candidate.get("cutAt"), "candidate.cutAt")
    except ValueError as exc:
        problems.append(f"invalid candidate identity: {exc}")
    if expected.get("source_sha") and candidate.get("sourceSha") != expected["source_sha"]:
        problems.append("candidate.sourceSha mismatch")
    if expected.get("image_digest") and candidate.get("imageDigest") != expected["image_digest"]:
        problems.append("candidate.imageDigest mismatch")
    if expected.get("cut_at") and candidate.get("cutAt") != expected["cut_at"]:
        problems.append("candidate.cutAt mismatch")
    try:
        generated_at_dt = _parse_iso_timestamp(receipt.get("generatedAt"), "generatedAt")
    except ValueError as exc:
        problems.append(f"invalid receipt.generatedAt: {exc}")
        return problems
    if cut_at_dt is not None and generated_at_dt < cut_at_dt:
        problems.append("receipt.generatedAt precedes candidate.cutAt")
    return problems


def _missing_tranche2(results: list[dict[str, Any]], manifest: dict[str, Any]) -> list[str]:
    t2_ids = {c["id"] for c in manifest["spec"]["cases"] if c["family"] in TRANCHE2_FAMILIES}
    passed_ids = {r.get("id") for r in results if isinstance(r, dict) and r.get("status") == "pass"}
    return sorted(t2_ids - passed_ids)


def _count_passing(results: list[Any]) -> int:
    return sum(1 for row in results if isinstance(row, dict) and row.get("status") == "pass")


def _inspect_result_rows(results: list[Any], manifest_cases: dict[str, str]) -> tuple[list[str], list[str]]:
    problems: list[str] = []
    seen_ids: set[str] = set()
    observed_families: set[str] = set()
    for index, row in enumerate(results):
        if not isinstance(row, dict):
            problems.append(f"receipt.results[{index}] must be an object")
            continue
        case_id = row.get("id")
        if not isinstance(case_id, str) or case_id not in manifest_cases:
            problems.append(f"receipt.results[{index}] has unknown case id {case_id!r}")
            continue
        if case_id in seen_ids:
            problems.append(f"receipt.results contains duplicate case id {case_id}")
            continue
        seen_ids.add(case_id)
        row_family = row.get("family")
        if row_family != manifest_cases[case_id]:
            problems.append(
                f"receipt.results[{case_id}] family {row_family!r} does not match manifest family {manifest_cases[case_id]!r}"
            )
        if isinstance(row_family, str):
            observed_families.add(row_family)
    return problems, sorted(observed_families)


def _verify_receipt_results(receipt: dict[str, Any], manifest: dict[str, Any]) -> list[str]:
    results = receipt.get("results")
    if not isinstance(results, list) or not results:
        return ["receipt.results must be a non-empty list"]
    manifest_cases = {case["id"]: case["family"] for case in manifest["spec"]["cases"]}
    problems, expected_families = _inspect_result_rows(results, manifest_cases)
    passed = _count_passing(results)
    failed = len(results) - passed
    summary = receipt.get("summary")
    if not isinstance(summary, dict):
        problems.append("receipt.summary must be an object")
    else:
        counts = (summary.get("total"), summary.get("passed"), summary.get("failed"))
        if any(isinstance(val, bool) for val in counts) or counts != (len(results), passed, failed):
            problems.append("receipt.summary does not match results")
        if summary.get("families") != expected_families:
            problems.append("receipt.summary.families does not match results")
    if failed > 0:
        problems.append(f"receipt contains {failed} non-passing case(s)")
    return problems


def _verify_tranche2_completeness(receipt: dict[str, Any], manifest: dict[str, Any]) -> list[str]:
    results = receipt.get("results")
    if not isinstance(results, list):
        return []
    missing = _missing_tranche2(results, manifest)
    return [f"missing passing tranche-2 cases: {missing}"] if missing else []


def _verify_receipt_revisions(receipt: dict[str, Any], manifest: dict[str, Any]) -> list[str]:
    problems: list[str] = []
    if receipt.get("schema") != RECEIPT_SCHEMA:
        problems.append(f"receipt.schema must be {RECEIPT_SCHEMA}")
    if receipt.get("manifestId") != manifest.get("manifestId"):
        problems.append("receipt.manifestId does not match repo manifest")
    if receipt.get("specRevision") != manifest.get("specRevision"):
        problems.append("receipt.specRevision does not match repo manifest")
    base = receipt.get("baseFixture") or {}
    for field in ("fixtureRevision", "serverConfigRevision", "authPolicyRevision"):
        if base.get(field) != manifest["baseFixture"].get(field):
            problems.append(f"receipt.baseFixture.{field} mismatch")
    recorded = receipt.get("receiptDigest", "")
    body = {k: v for k, v in receipt.items() if k != "receiptDigest"}
    if not isinstance(recorded, str) or recorded != VERIFIER.canonical_json_digest(body):
        problems.append("receiptDigest mismatch")
    return problems


def verify_receipt(receipt: dict[str, Any], root: Path, expected: dict[str, Any] | None = None) -> list[str]:
    manifest = json.loads((root / VERIFIER.EXPANSION_RELATIVE_PATH).read_text(encoding="utf-8"))
    opts = expected or {}
    problems = [
        *VERIFIER.verify(manifest, root),
        *_verify_receipt_revisions(receipt, manifest),
        *_verify_receipt_identity(receipt, opts),
        *_verify_receipt_results(receipt, manifest),
    ]
    if opts.get("require_all_tranche2"):
        problems.extend(_verify_tranche2_completeness(receipt, manifest))
    return problems


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    run_cmd = sub.add_parser("run", help="Run FIX2-* probes against a live candidate server")
    run_cmd.add_argument("--base-url", required=True)
    run_cmd.add_argument("--source-sha", required=True)
    run_cmd.add_argument("--image-digest", required=True)
    run_cmd.add_argument("--cut-at", required=True)
    run_cmd.add_argument("--output", type=Path, required=True)
    run_cmd.add_argument("--api-key", default="")
    run_cmd.add_argument("--oidc-signing-key", default="")
    run_cmd.add_argument("--reader-token", default="")
    run_cmd.add_argument("--cross-tenant-token", default="")
    run_cmd.add_argument("--expired-token", default="")
    run_cmd.add_argument("--pmtiles-path", default="")
    run_cmd.add_argument("--edr-collection", default=PROBES.DEFAULT_EDR_COLLECTION)
    run_cmd.add_argument("--editable-collection", default=PROBES.DEFAULT_EDITABLE_COLLECTION)
    run_cmd.add_argument("--family", action="append", dest="families")
    run_cmd.add_argument("--all", action="store_true", dest="run_all")
    run_cmd.add_argument("--timeout", type=float, default=PROBES.DEFAULT_TIMEOUT_SECONDS)
    run_cmd.add_argument("--root", type=Path, default=None)

    verify_cmd = sub.add_parser("verify", help="Verify a content-addressed v2 fixture receipt")
    verify_cmd.add_argument("--receipt", type=Path, required=True)
    verify_cmd.add_argument("--expected-source-sha", default="")
    verify_cmd.add_argument("--expected-image-digest", default="")
    verify_cmd.add_argument("--expected-cut-at", default="")
    verify_cmd.add_argument("--require-all-tranche2", action="store_true")
    verify_cmd.add_argument("--root", type=Path, default=None)
    return parser


def _run_options_from_args(args: argparse.Namespace) -> dict[str, Any]:
    return {
        "api_key": args.api_key,
        "oidc_signing_key": args.oidc_signing_key,
        "reader_token": args.reader_token,
        "cross_tenant_token": args.cross_tenant_token,
        "expired_token": args.expired_token,
        "pmtiles_path": args.pmtiles_path,
        "edr_collection": args.edr_collection,
        "editable_collection": args.editable_collection,
        "families": set(args.families) if args.families else None,
        "run_all": args.run_all,
        "timeout": args.timeout,
    }


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    root = args.root or VERIFIER.repository_root(Path(__file__).parent)
    if args.command == "run":
        target = CandidateTarget(args.base_url, args.source_sha, args.image_digest, args.cut_at)
        receipt, ok = run_harness(root, target, _run_options_from_args(args))
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
        return 0 if ok else 1
    receipt = json.loads(args.receipt.read_text(encoding="utf-8"))
    problems = verify_receipt(
        receipt,
        root,
        {
            "source_sha": args.expected_source_sha,
            "image_digest": args.expected_image_digest,
            "cut_at": args.expected_cut_at,
            "require_all_tranche2": args.require_all_tranche2,
        },
    )
    if problems:
        for problem in problems:
            print(f"FAIL {problem}", file=sys.stderr)
        return 1
    print(f"OK   {args.receipt} ({receipt['summary']['passed']}/{receipt['summary']['total']} passed)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
