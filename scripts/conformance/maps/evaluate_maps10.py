#!/usr/bin/env python3
"""Validate OGC API - Maps 1.0 ETS pin and emit digest-bound diagnostic evidence."""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

EVIDENCE_SCHEMA = "honua.maps10-cite-diagnostic/v1"
PIN_SCHEMA = "honua.ets-pin/v1"
EXPECTED_REPO = "https://github.com/opengeospatial/ets-ogcapi-maps10"
HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
PASS_STATUSES = frozenset({"PASS", "PASSED", "SUCCESS"})
FAIL_STATUSES = frozenset({"FAIL", "FAILED", "FAILURE"})
SKIP_STATUSES = frozenset({"SKIP", "SKIPPED", "IGNORED"})
DEFAULT_PIN_PATH = Path(__file__).with_name("ets_pin.json")


@dataclass(frozen=True)
class Tally:
    total: int
    passed: int
    failed: int
    skipped: int
    canttell: int


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return f"sha256:{digest.hexdigest()}"


def validate_pin(pin: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if pin.get("schema") != PIN_SCHEMA:
        errors.append(f"pin.schema must be {PIN_SCHEMA}")
    if pin.get("capabilityKey") != "serve.ogc-api-maps":
        errors.append("pin.capabilityKey must be serve.ogc-api-maps")
    if pin.get("sourceRepository") != EXPECTED_REPO:
        errors.append(f"pin.sourceRepository must be {EXPECTED_REPO}")
    if not isinstance(pin.get("sourceCommit"), str) or not HEX40_RE.fullmatch(pin["sourceCommit"]):
        errors.append("pin.sourceCommit must be a 40-character lowercase commit SHA")
    if pin.get("mode") != "diagnostic" or pin.get("releaseRequired") is not False:
        errors.append("OGC API - Maps 1.0 ETS pin must stay diagnostic and non-release-gating")
    return errors


def load_validated_pin(pin_path: Path) -> tuple[dict[str, Any], str]:
    pin = json.loads(pin_path.read_text(encoding="utf-8"))
    errors = validate_pin(pin)
    if errors:
        raise ValueError("; ".join(errors))
    return pin, sha256_file(pin_path)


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
    return [] if expected == actual else [f"TestNG root accounting mismatch: root={expected} parsed={actual}"]


def parse_testng_results(xml_path: Path) -> tuple[Tally, list[dict[str, str]], list[str]]:
    root = ET.parse(xml_path).getroot()
    counts = {"passed": 0, "failed": 0, "skipped": 0, "canttell": 0}
    failures: list[dict[str, str]] = []
    for node in root.findall(".//test/class/test-method"):
        if node.get("is-config", "false").lower() == "true":
            continue
        status = node.get("status", "UNKNOWN").upper()
        name = node.get("name", "")
        bucket = (
            "passed" if status in PASS_STATUSES else
            "failed" if status in FAIL_STATUSES else
            "skipped" if status in SKIP_STATUSES else
            "canttell"
        )
        counts[bucket] += 1
        if bucket != "passed":
            failures.append({"test": name, "status": status})
    total = sum(counts.values())
    observed = Tally(total, counts["passed"], counts["failed"], counts["skipped"], counts["canttell"])
    return observed, failures, _check_root_accounting(root, observed)


def _base_evidence(pin: dict[str, Any], pin_digest: str, metadata: dict[str, str]) -> dict[str, Any]:
    observed_ets = metadata.get("observed_ets_sha") or pin["sourceCommit"]
    return {
        "schema": EVIDENCE_SCHEMA,
        "generatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "capabilityKey": pin["capabilityKey"],
        "diagnosticOnly": True,
        "releaseRequired": False,
        "pinDigest": pin_digest,
        "ets": {
            "repository": pin["sourceRepository"],
            "pinnedCommitSha": pin["sourceCommit"],
            "observedCommitSha": observed_ets,
        },
        "candidate": {
            "sourceSha": metadata.get("source_sha") or None,
            "serverImage": metadata.get("server_image") or None,
        },
    }


def _validate_metadata(pin: dict[str, Any], metadata: dict[str, str]) -> list[str]:
    source_sha = metadata.get("source_sha", "")
    if source_sha and not HEX40_RE.fullmatch(source_sha):
        raise ValueError("source_sha must be a 40-character lowercase commit SHA")
    observed_ets = metadata.get("observed_ets_sha") or pin["sourceCommit"]
    if observed_ets != pin["sourceCommit"]:
        return [f"ETS commit mismatch: expected {pin['sourceCommit']}, got {observed_ets}"]
    return []


def _is_passing_run(tally: TestTally, errors: list[str]) -> bool:
    return not errors and tally.total > 0 and tally.failed == 0 and tally.skipped == 0 and tally.canttell == 0


def build_evidence(pin_path: Path, xml_path: Path | None, metadata: dict[str, str]) -> dict[str, Any]:
    pin, pin_digest = load_validated_pin(pin_path)
    errors = _validate_metadata(pin, metadata)
    base = _base_evidence(pin, pin_digest, metadata)
    if xml_path is None:
        return {**base, "executionStatus": "not-run", "errors": errors}
    tally, failures, parse_errors = parse_testng_results(xml_path)
    all_errors = errors + parse_errors
    return {
        **base,
        "executionStatus": "pass" if _is_passing_run(tally, all_errors) else "fail",
        "rawResultsSha256": sha256_file(xml_path),
        "counts": asdict(tally),
        "failures": failures,
        "errors": all_errors,
    }


def render_summary_markdown(evidence: dict[str, Any]) -> str:
    counts = evidence.get("counts") or {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "canttell": 0}
    total = int(counts.get("total", 0))
    passed = int(counts.get("passed", 0))
    failed = int(counts.get("failed", 0))
    skipped = int(counts.get("skipped", 0))
    canttell = int(counts.get("canttell", 0))
    executed = passed + failed
    rate = (100 * passed // total) if total else 0
    errors = evidence.get("errors") or []
    lines = [
        "# OGC API - Maps 1.0 CITE Diagnostic Summary",
        "",
        "## Summary",
        "",
        f"- **Status**: {evidence['executionStatus']}",
        f"- **Capability Key**: `{evidence['capabilityKey']}`",
        f"- **Total Tests**: {total}",
        f"- **Executed Tests**: {executed}",
        f"- **Passed**: {passed}",
        f"- **Failed**: {failed}",
        f"- **Skipped**: {skipped}",
        f"- **CantTell**: {canttell}",
        f"- **Success Rate**: {rate}%",
        "",
        "## Provenance",
        "",
        f"- Pinned ETS commit: `{evidence['ets']['pinnedCommitSha']}`",
        f"- Observed ETS commit: `{evidence['ets']['observedCommitSha']}`",
        f"- Pin digest: `{evidence['pinDigest']}`",
        f"- Raw result digest: `{evidence.get('rawResultsSha256') or 'none'}`",
        "",
        "## Infrastructure/accounting errors",
        "",
        *([f"- {err}" for err in errors] or ["- None"]),
        "",
    ]
    return "\n".join(lines)


def diagnostic_exit_code(evidence: dict[str, Any]) -> int:
    if evidence.get("executionStatus") == "not-run" or evidence.get("errors"):
        return 2
    counts = evidence.get("counts") or {}
    executed = int(counts.get("passed", 0)) + int(counts.get("failed", 0))
    return 0 if int(counts.get("total", 0)) > 0 and executed > 0 else 2


def strict_exit_code(evidence: dict[str, Any]) -> int:
    return 0 if evidence.get("executionStatus") == "pass" else 1


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pin", type=Path, default=DEFAULT_PIN_PATH)
    parser.add_argument("--check-pin", action="store_true")
    parser.add_argument("--results-xml", type=Path)
    parser.add_argument("--source-sha", default="")
    parser.add_argument("--server-image", default="")
    parser.add_argument("--observed-ets-sha", default="")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--summary", type=Path)
    parser.add_argument("--diagnostic-mode", action="store_true")
    return parser


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    if args.check_pin:
        pin, digest = load_validated_pin(args.pin)
        print(json.dumps({"status": "ok", "pinDigest": digest, "sourceCommit": pin["sourceCommit"]}))
        return 0
    evidence = build_evidence(
        args.pin,
        args.results_xml,
        {"source_sha": args.source_sha, "server_image": args.server_image, "observed_ets_sha": args.observed_ets_sha},
    )
    rendered = json.dumps(evidence, indent=2) + "\n"
    if args.output is not None:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(rendered, encoding="utf-8")
    else:
        print(rendered, end="")
    if args.summary is not None:
        args.summary.parent.mkdir(parents=True, exist_ok=True)
        args.summary.write_text(render_summary_markdown(evidence), encoding="utf-8")
    return diagnostic_exit_code(evidence) if args.diagnostic_mode else strict_exit_code(evidence)


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        raise SystemExit(2)
