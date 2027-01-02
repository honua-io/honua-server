#!/usr/bin/env python3
"""Parse OGC SensorThings API 1.0 (ets-sta10) TestNG results with strict accounting."""

from __future__ import annotations

import argparse
import json
import sys
import xml.etree.ElementTree as ET
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path


LEVEL_CLASSES = {
    "level-1": "org.opengis.cite.sta10.sensingCore.Capability1Tests",
    "level-2": "org.opengis.cite.sta10.createUpdateDelete.Capability2Tests",
    "level-3": "org.opengis.cite.sta10.filteringExtension.Capability3Tests",
}

CLASS_TO_LEVEL = {cls: lvl for lvl, cls in LEVEL_CLASSES.items()}

PROFILE_LEVELS = {
    "core": ("level-1",),
    "level-1": ("level-1",),
    "cud": ("level-1", "level-2"),
    "level-2": ("level-1", "level-2"),
    "default": ("level-1", "level-2", "level-3"),
    "full": ("level-1", "level-2", "level-3"),
    "level-3": ("level-1", "level-2", "level-3"),
    "strict": ("level-1", "level-2", "level-3"),
}

PASS_STATUSES = frozenset({"PASS", "PASSED", "SUCCESS"})
FAIL_STATUSES = frozenset({"FAIL", "FAILED", "FAILURE"})
SKIP_STATUSES = frozenset({"SKIP", "SKIPPED", "IGNORED"})
REQUIRED_TEST_PROFILES = frozenset({"default", "full", "level-3", "strict"})
KNOWN_DEFECT_WAIVER_PROFILES = frozenset({"default", "full", "level-3"})


@dataclass
class Tally:
    total: int = 0
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    canttell: int = 0

    def record(self, status: str) -> None:
        self.total += 1
        token = status.upper()
        bucket = (
            "passed" if token in PASS_STATUSES else
            "failed" if token in FAIL_STATUSES else
            "skipped" if token in SKIP_STATUSES else
            "canttell"
        )
        setattr(self, bucket, getattr(self, bucket) + 1)

    def matches(self, other: "Tally") -> bool:
        return asdict(self) == asdict(other)


@dataclass(frozen=True)
class MethodResult:
    test_id: str
    level: str
    status: str
    exception_class: str | None = None
    exception_message: str | None = None


@dataclass(frozen=True)
class ParsedSuite:
    result_file: Path
    methods: list[MethodResult]
    raw: Tally
    accounting_errors: list[str]


@dataclass(frozen=True)
class EvalRequest:
    parsed: ParsedSuite
    profile: str
    baseline: dict


@dataclass(frozen=True)
class RenderMeta:
    sta_root_url: str
    server_version: str
    generator: str


@dataclass
class EvalAccumulator:
    evaluated: Tally = field(default_factory=Tally)
    matched_defects: list[dict] = field(default_factory=list)
    unexpected_failures: list[dict] = field(default_factory=list)


def _find_result(path: Path) -> Path:
    if path.is_file():
        return path
    matches = sorted(path.rglob("testng-results.xml"), key=lambda item: item.stat().st_mtime)
    if not matches:
        raise ValueError(f"No testng-results.xml found below {path}")
    return matches[-1]


def _parse_method_node(class_name: str, level: str | None, node: ET.Element) -> tuple[MethodResult, bool]:
    status = node.get("status", "UNKNOWN").upper()
    name = node.get("name", "")
    is_config = node.get("is-config", "false").lower() == "true"
    exc = node.find("./exception")
    exc_cls = exc.get("class") if exc is not None else None
    msg = exc.find("./message") if exc is not None else None
    exc_msg = (msg.text or "").strip() if msg is not None else None
    suffix = "[config]" if is_config else ""
    result = MethodResult(f"{class_name}#{name}{suffix}", level or "unknown", status, exc_cls, exc_msg)
    return result, is_config


def _read_root_tally(root: ET.Element, observed: Tally) -> tuple[Tally, str | None]:
    attrs = ("total", "passed", "failed", "skipped", "ignored")
    if not any(root.get(a) is not None for a in attrs):
        return observed, None
    vals = {a: int(root.get(a, "0")) for a in attrs}
    for attr, val in vals.items():
        if val < 0:
            raise ValueError(f"TestNG root attribute {attr} cannot be negative")
    raw = Tally(vals["total"], vals["passed"], vals["failed"], vals["skipped"] + vals["ignored"])
    if raw.matches(observed):
        return raw, None
    return raw, f"TestNG root accounting mismatch: root={asdict(raw)} vs parsed methods={asdict(observed)}"


def parse_testng(path: Path) -> ParsedSuite:
    result_file = _find_result(path)
    root = ET.parse(result_file).getroot()
    methods: list[MethodResult] = []
    observed, errors = Tally(), []

    for class_node in root.findall(".//test/class"):
        class_name = class_node.get("name", "")
        level = CLASS_TO_LEVEL.get(class_name)
        for node in class_node.findall("./test-method"):
            item, is_config = _parse_method_node(class_name, level, node)
            methods.append(item)
            if not is_config:
                observed.record(item.status)
                if level is None:
                    errors.append(f"Unrecognized STA test class: {item.test_id}")

    raw, mismatch = _read_root_tally(root, observed)
    if mismatch is not None:
        errors.append(mismatch)
    return ParsedSuite(result_file, methods, raw, errors)


def _check_config_methods(methods: list[MethodResult], selected_levels: set[str]) -> list[str]:
    issues: list[str] = []
    for cfg in methods:
        if cfg.test_id.endswith("[config]") and cfg.level in selected_levels and cfg.status not in PASS_STATUSES:
            issues.append(
                f"Configuration method {cfg.test_id} did not pass ({cfg.status}): {cfg.exception_message or 'no message'}"
            )
    return issues


def _classify_defect_item(item: MethodResult, defect: dict, acc: EvalAccumulator) -> None:
    if item.status in PASS_STATUSES:
        acc.evaluated.record(item.status)
        return
    expected_cls, expected_msg = defect["expectedExceptionClass"], defect["expectedMessageContains"]
    if item.status in FAIL_STATUSES and item.exception_class == expected_cls and expected_msg in (item.exception_message or ""):
        acc.matched_defects.append({
            "testId": item.test_id, "upstreamRef": defect["upstreamRef"], "reason": defect["reason"],
            "observedException": item.exception_class, "observedMessage": item.exception_message,
        })
        return
    acc.evaluated.record(item.status)
    acc.unexpected_failures.append({
        "testId": item.test_id, "status": item.status,
        "exceptionClass": item.exception_class, "message": item.exception_message,
        "note": f"Known upstream defect signature did not match (expected {expected_cls} containing {expected_msg!r}).",
    })


def _classify_selected(selected: list[MethodResult], known_defects: dict[str, dict], acc: EvalAccumulator) -> None:
    for item in selected:
        if item.test_id in known_defects:
            _classify_defect_item(item, known_defects[item.test_id], acc)
            continue
        acc.evaluated.record(item.status)
        if item.status not in PASS_STATUSES:
            acc.unexpected_failures.append({
                "testId": item.test_id, "status": item.status,
                "exceptionClass": item.exception_class, "message": item.exception_message,
            })


def _tally_by_level(test_methods: list[MethodResult]) -> dict[str, dict]:
    by_level = {level: Tally() for level in LEVEL_CLASSES}
    for item in test_methods:
        if item.level in by_level:
            by_level[item.level].record(item.status)
    return {level: asdict(tally) for level, tally in by_level.items()}


def _validate_profile_disposition(baseline: dict) -> tuple[dict | None, list[str]]:
    disposition = baseline.get("profileDisposition")
    if disposition is None:
        return None, []
    errors: list[str] = []
    ets_ver = disposition.get("etsSpecVersion")
    target_ver = disposition.get("targetEndpointVersion")
    if ets_ver != target_ver and disposition.get("certifiesTargetVersion") is not False:
        errors.append(
            f"Profile disposition cannot certify STA {target_ver} using STA {ets_ver} ETS results"
        )
    return disposition, errors


def _build_report(req: EvalRequest, acc: EvalAccumulator, errors: list[str]) -> dict:
    selected_levels = set(PROFILE_LEVELS[req.profile])
    waive_known_defects = req.profile in KNOWN_DEFECT_WAIVER_PROFILES
    test_methods = [m for m in req.parsed.methods if not m.test_id.endswith("[config]")]
    disposition, disposition_errors = _validate_profile_disposition(req.baseline)
    all_errors = list(errors) + disposition_errors
    ev = acc.evaluated
    passed = not all_errors and ev.total > 0 and ev.passed == ev.total and ev.failed == ev.skipped == ev.canttell == 0
    report = {
        "schema": "honua.sta10-cite-results/v1",
        "generatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "profile": req.profile,
        "selectedLevels": sorted(selected_levels),
        "baselineMode": waive_known_defects,
        "suite": {
            "id": req.baseline.get("suite", "ets-sta10"),
            "version": req.baseline.get("suiteVersion", "1.5"),
            "image": req.baseline.get("suiteImage", "ogccite/ets-sta10:1.5-teamengine-6.0.0-RC2"),
        },
        "resultFile": str(req.parsed.result_file),
        "passed": passed,
        "evaluated": {**asdict(ev), "knownUpstreamFailed": len(acc.matched_defects)},
        "raw": asdict(req.parsed.raw),
        "levels": _tally_by_level(test_methods),
        "knownUpstreamDefects": acc.matched_defects,
        "unexpectedFailures": acc.unexpected_failures,
        "errors": all_errors,
    }
    if disposition is not None:
        report["profileDisposition"] = disposition
    return report


def evaluate(req: EvalRequest) -> dict:
    if req.profile not in PROFILE_LEVELS:
        raise ValueError(f"Unsupported profile '{req.profile}'. Supported: {', '.join(PROFILE_LEVELS)}")
    selected_levels = set(PROFILE_LEVELS[req.profile])
    errors = list(req.parsed.accounting_errors) + _check_config_methods(req.parsed.methods, selected_levels)
    selected = [m for m in req.parsed.methods if not m.test_id.endswith("[config]") and m.level in selected_levels]
    if req.profile in REQUIRED_TEST_PROFILES:
        missing = sorted(set(req.baseline.get("requiredTests", [])) - {m.test_id for m in selected})
        if missing:
            errors.append("Missing baseline required tests: " + ", ".join(missing))
    known = {e["testId"]: e for e in req.baseline.get("knownUpstreamDefects", [])} if req.profile in KNOWN_DEFECT_WAIVER_PROFILES else {}
    acc = EvalAccumulator()
    _classify_selected(selected, known, acc)
    if acc.evaluated.total == 0:
        errors.append("No executable tests were evaluated for the selected profile.")
    return _build_report(req, acc, errors)


def _render_header_and_counts(report: dict, meta: RenderMeta) -> list[str]:
    ev, raw = report["evaluated"], report["raw"]
    rate = (ev["passed"] * 100) // ev["total"] if ev["total"] > 0 else 0
    return [
        "# OGC SensorThings API 1.0 CITE Conformance Test Results",
        "",
        f"**Execution Date**: {report['generatedAt']}",
        f"**Profile**: {report['profile']} ({', '.join(report['selectedLevels'])})",
        f"**Honua Server Version**: {meta.server_version}",
        "",
        "## Test Summary",
        "",
        f"- **Total Tests**: {ev['total']}",
        f"- **Passed**: {ev['passed']}",
        f"- **Failed**: {ev['failed']}",
        f"- **Known Upstream Failures**: {ev['knownUpstreamFailed']}",
        f"- **Skipped**: {ev['skipped']}",
        f"- **CantTell**: {ev['canttell']}",
        f"- **Success Rate**: {rate}%",
        "",
        "## Raw Upstream ETS Counts",
        "",
        f"- **Raw Total**: {raw['total']}",
        f"- **Raw Passed**: {raw['passed']}",
        f"- **Raw Failed**: {raw['failed']}",
        f"- **Raw Skipped**: {raw['skipped']}",
        f"- **Raw CantTell**: {raw['canttell']}",
        "",
    ]


def _render_levels_and_env(report: dict, meta: RenderMeta) -> list[str]:
    lvls, known_failed = report["levels"], report["evaluated"]["knownUpstreamFailed"]
    verdict = (
        f"**PASSED**: All evaluated conformance tests passed ({known_failed} documented upstream ETS failure(s) waived by exact signature)."
        if report["passed"] and known_failed > 0
        else "**PASSED**: All evaluated conformance tests passed successfully."
        if report["passed"]
        else "**FAILED**: One or more conformance assertions or accounting checks failed."
    )
    return [
        "## Conformance Levels",
        "",
        "| Level | Conformance Class | Total | Passed | Failed | Skipped |",
        "|---|---|---:|---:|---:|---:|",
        f"| Level 1 | A.1 SensorThings API Sensing Core | {lvls['level-1']['total']} | {lvls['level-1']['passed']} | {lvls['level-1']['failed']} | {lvls['level-1']['skipped']} |",
        f"| Level 2 | A.2 Create-Update-Delete | {lvls['level-2']['total']} | {lvls['level-2']['passed']} | {lvls['level-2']['failed']} | {lvls['level-2']['skipped']} |",
        f"| Level 3 | A.3 Filtering Extension | {lvls['level-3']['total']} | {lvls['level-3']['passed']} | {lvls['level-3']['failed']} | {lvls['level-3']['skipped']} |",
        "",
        "## Test Environment",
        "",
        f"- **Honua Server**: {meta.sta_root_url}",
        "- **Database**: PostgreSQL with PostGIS",
        f"- **CITE Suite**: {report['suite']['id']} {report['suite']['version']} (`{report['suite']['image']}`)",
        "",
        "## Results",
        "",
        verdict,
        "",
    ]


def _render_detail_sections(report: dict) -> list[str]:
    lines: list[str] = []
    if report["knownUpstreamDefects"]:
        lines.extend([
            "## Documented Upstream ETS Defects (Verified by Exact Failure Signature)",
            "",
            "The upstream `ets-sta10` 1.5 suite is run completely unmodified. The following",
            "upstream ETS defects matched their exact expected failure signatures and are",
            "independently covered by Honua's `.NET` integration tests:",
            "",
        ])
        lines.extend(f"- `{i['testId']}` ({i['upstreamRef']}): {i['reason']}" for i in report["knownUpstreamDefects"])
        lines.append("")
    if report["unexpectedFailures"]:
        lines.extend(["## Unexpected Failures", ""])
        for f in report["unexpectedFailures"]:
            detail = f"{f.get('exceptionClass') or ''} {f.get('message') or ''}".strip()
            lines.append(f"- `{f['testId']}` [{f['status']}]: {detail}")
            if f.get("note"):
                lines.append(f"  - {f['note']}")
        lines.append("")
    if report["errors"]:
        lines.extend(["## Accounting / Configuration Errors", ""])
        lines.extend(f"- {err}" for err in report["errors"])
        lines.append("")
    return lines


def render_summary(report: dict, meta: RenderMeta) -> str:
    lines = _render_header_and_counts(report, meta) + _render_levels_and_env(report, meta) + _render_detail_sections(report)
    lines.extend(["---", f"Generated by: {meta.generator}", ""])
    return "\n".join(lines)


def _parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Parse OGC STA 1.0 CITE TestNG results.")
    parser.add_argument("--input", type=Path, required=True, help="Results directory or testng-results.xml")
    parser.add_argument("--baseline", type=Path, required=True, help="Path to sta10-baseline.json")
    parser.add_argument("--profile", default="default", help="Profile: default, cud, core, strict")
    parser.add_argument("--json-out", type=Path, required=True, help="Output JSON report path")
    parser.add_argument("--summary-out", type=Path, required=True, help="Output markdown summary path")
    parser.add_argument("--sta-root-url", default="http://honua-server:8080/sta/v1.1")
    parser.add_argument("--server-version", default="unknown")
    parser.add_argument("--generator", default="scripts/conformance/cite/run-cite-sta10-tests.sh")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    baseline = json.loads(args.baseline.read_text(encoding="utf-8"))
    parsed = parse_testng(args.input)
    report = evaluate(EvalRequest(parsed=parsed, profile=args.profile, baseline=baseline))
    meta = RenderMeta(args.sta_root_url, args.server_version, args.generator)

    args.json_out.parent.mkdir(parents=True, exist_ok=True)
    args.json_out.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    args.summary_out.parent.mkdir(parents=True, exist_ok=True)
    args.summary_out.write_text(render_summary(report, meta), encoding="utf-8")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
