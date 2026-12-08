#!/usr/bin/env python3
"""Parse OGC SensorThings API 1.0 (ets-sta10) TestNG results with strict accounting."""

from __future__ import annotations

import argparse
import json
import sys
import xml.etree.ElementTree as ET
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path


LEVEL_CLASSES = {
    "level-1": "org.opengis.cite.sta10.sensingCore.Capability1Tests",
    "level-2": "org.opengis.cite.sta10.createUpdateDelete.Capability2Tests",
    "level-3": "org.opengis.cite.sta10.filteringExtension.Capability3Tests",
}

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


@dataclass
class Counts:
    total: int = 0
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    canttell: int = 0

    def add(self, status: str) -> None:
        self.total += 1
        normalized = status.upper()
        if normalized in {"PASS", "PASSED", "SUCCESS"}:
            self.passed += 1
        elif normalized in {"FAIL", "FAILED", "FAILURE"}:
            self.failed += 1
        elif normalized in {"SKIP", "SKIPPED", "IGNORED"}:
            self.skipped += 1
        else:
            self.canttell += 1

    def same_as(self, other: "Counts") -> bool:
        return asdict(self) == asdict(other)


@dataclass
class MethodResult:
    test_id: str
    level: str
    status: str
    exception_class: str | None = None
    exception_message: str | None = None


def _find_result(path: Path) -> Path:
    if path.is_file():
        return path
    matches = sorted(path.rglob("testng-results.xml"), key=lambda item: item.stat().st_mtime)
    if not matches:
        raise ValueError(f"No testng-results.xml found below {path}")
    return matches[-1]


def _level_for_class(class_name: str) -> str | None:
    for level, expected_class in LEVEL_CLASSES.items():
        if class_name == expected_class:
            return level
    return None


def parse_testng(path: Path) -> tuple[Path, list[MethodResult], Counts, list[str]]:
    result_file = _find_result(path)
    root = ET.parse(result_file).getroot()

    methods: list[MethodResult] = []
    observed = Counts()
    accounting_errors: list[str] = []

    for class_node in root.findall(".//test/class"):
        class_name = class_node.get("name", "")
        level = _level_for_class(class_name)
        for method in class_node.findall("./test-method"):
            status = method.get("status", "UNKNOWN").upper()
            method_name = method.get("name", "")
            is_config = method.get("is-config", "false").lower() == "true"
            exc_node = method.find("./exception")
            exc_class = exc_node.get("class") if exc_node is not None else None
            msg_node = exc_node.find("./message") if exc_node is not None else None
            exc_message = (msg_node.text or "").strip() if msg_node is not None else None

            if is_config:
                # Level 2/3 BeforeClass intentionally throws AssertionError when a lower
                # profile (core/cud) is selected; those config checks are validated per
                # selected level during evaluation.
                methods.append(
                    MethodResult(
                        test_id=f"{class_name}#{method_name}[config]",
                        level=level or "unknown",
                        status=status,
                        exception_class=exc_class,
                        exception_message=exc_message,
                    )
                )
                continue

            observed.add(status)
            if level is None:
                accounting_errors.append(f"Unrecognized STA test class: {class_name}#{method_name}")
            methods.append(
                MethodResult(
                    test_id=f"{class_name}#{method_name}",
                    level=level or "unknown",
                    status=status,
                    exception_class=exc_class,
                    exception_message=exc_message,
                )
            )

    raw = Counts()
    raw_attributes = ("total", "passed", "failed", "skipped", "ignored")
    if any(root.get(attribute) is not None for attribute in raw_attributes):
        values = {}
        for attribute in raw_attributes:
            value = int(root.get(attribute, "0"))
            if value < 0:
                raise ValueError(f"TestNG root attribute {attribute} cannot be negative")
            values[attribute] = value
        raw.total = values["total"]
        raw.passed = values["passed"]
        raw.failed = values["failed"]
        raw.skipped = values["skipped"] + values["ignored"]
        accounted = raw.passed + raw.failed + raw.skipped
        if accounted > raw.total:
            accounting_errors.append(
                f"Raw TestNG statuses total {accounted}, exceeding root total {raw.total}"
            )
        raw.canttell = max(raw.total - accounted, 0)
    else:
        raw = Counts(**asdict(observed))

    if not raw.same_as(observed):
        accounting_errors.append(
            f"Raw TestNG totals do not match observed test methods: raw={asdict(raw)}, observed={asdict(observed)}"
        )

    return result_file, methods, raw, accounting_errors


def evaluate(
    result_file: Path,
    methods: list[MethodResult],
    raw: Counts,
    accounting_errors: list[str],
    profile: str,
    baseline: dict,
) -> dict:
    if profile not in PROFILE_LEVELS:
        raise ValueError(f"Unsupported profile '{profile}'. Supported: {', '.join(PROFILE_LEVELS)}")

    selected_levels = set(PROFILE_LEVELS[profile])
    use_baseline = profile in {"default", "full", "level-3"}
    required_tests = set(baseline.get("requiredTests", []))
    known_defects = {
        entry["testId"]: entry for entry in baseline.get("knownUpstreamDefects", [])
    }

    errors = list(accounting_errors)
    config_methods = [m for m in methods if m.test_id.endswith("[config]")]
    test_methods = [m for m in methods if not m.test_id.endswith("[config]")]

    for cfg in config_methods:
        if cfg.level in selected_levels and cfg.status not in {"PASS", "PASSED", "SUCCESS"}:
            errors.append(
                f"Configuration method {cfg.test_id} did not pass ({cfg.status}): {cfg.exception_message or 'no message'}"
            )

    by_level = {level: Counts() for level in LEVEL_CLASSES}
    for item in test_methods:
        if item.level in by_level:
            by_level[item.level].add(item.status)

    evaluated = Counts()
    matched_known_defects: list[dict] = []
    unexpected_failures: list[dict] = []

    selected_test_methods = [m for m in test_methods if m.level in selected_levels]
    observed_ids = {m.test_id for m in selected_test_methods}

    if use_baseline:
        missing_required = sorted(required_tests - observed_ids)
        if missing_required:
            errors.append("Missing baseline required tests: " + ", ".join(missing_required))

    for item in selected_test_methods:
        if use_baseline and item.test_id in known_defects:
            defect = known_defects[item.test_id]
            if item.status in {"PASS", "PASSED", "SUCCESS"}:
                # If upstream fixes the defect, count it as passing!
                evaluated.add(item.status)
                continue
            expected_class = defect["expectedExceptionClass"]
            expected_substr = defect["expectedMessageContains"]
            if (
                item.status in {"FAIL", "FAILED", "FAILURE"}
                and item.exception_class == expected_class
                and expected_substr in (item.exception_message or "")
            ):
                matched_known_defects.append(
                    {
                        "testId": item.test_id,
                        "upstreamRef": defect["upstreamRef"],
                        "reason": defect["reason"],
                        "observedException": item.exception_class,
                        "observedMessage": item.exception_message,
                    }
                )
                continue
            # Fail closed if the known-defect test fails for a DIFFERENT reason or is skipped.
            evaluated.add(item.status)
            unexpected_failures.append(
                {
                    "testId": item.test_id,
                    "status": item.status,
                    "exceptionClass": item.exception_class,
                    "message": item.exception_message,
                    "note": (
                        f"Known upstream defect signature did not match "
                        f"(expected {expected_class} containing {expected_substr!r})."
                    ),
                }
            )
            continue

        evaluated.add(item.status)
        if item.status not in {"PASS", "PASSED", "SUCCESS"}:
            unexpected_failures.append(
                {
                    "testId": item.test_id,
                    "status": item.status,
                    "exceptionClass": item.exception_class,
                    "message": item.exception_message,
                }
            )

    if evaluated.total == 0:
        errors.append("No executable tests were evaluated for the selected profile.")

    passed = (
        not errors
        and evaluated.total > 0
        and evaluated.passed == evaluated.total
        and evaluated.failed == 0
        and evaluated.skipped == 0
        and evaluated.canttell == 0
    )

    return {
        "schema": "honua.sta10-cite-results/v1",
        "generatedAt": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "profile": profile,
        "selectedLevels": sorted(selected_levels),
        "baselineMode": use_baseline,
        "suite": {
            "id": baseline.get("suite", "ets-sta10"),
            "version": baseline.get("suiteVersion", "1.5"),
            "image": baseline.get("suiteImage", "ogccite/ets-sta10:1.5-teamengine-6.0.0-RC2"),
        },
        "resultFile": str(result_file),
        "passed": passed,
        "evaluated": asdict(evaluated),
        "raw": asdict(raw),
        "levels": {level: asdict(counts) for level, counts in by_level.items()},
        "knownUpstreamDefects": matched_known_defects,
        "unexpectedFailures": unexpected_failures,
        "errors": errors,
    }


def render_summary(report: dict, sta_root_url: str, server_version: str, generator: str) -> str:
    ev = report["evaluated"]
    raw = report["raw"]
    total = ev["total"]
    success_rate = (ev["passed"] * 100) // total if total > 0 else 0
    verdict_line = (
        "**PASSED**: All evaluated conformance tests passed successfully."
        if report["passed"]
        else "**FAILED**: One or more conformance assertions or accounting checks failed."
    )

    lines = [
        "# OGC SensorThings API 1.0 CITE Conformance Test Results",
        "",
        f"**Execution Date**: {report['generatedAt']}",
        f"**Profile**: {report['profile']} ({', '.join(report['selectedLevels'])})",
        f"**Honua Server Version**: {server_version}",
        "",
        "## Test Summary",
        "",
        f"- **Total Tests**: {ev['total']}",
        f"- **Passed**: {ev['passed']}",
        f"- **Failed**: {ev['failed']}",
        f"- **Skipped**: {ev['skipped']}",
        f"- **CantTell**: {ev['canttell']}",
        f"- **Success Rate**: {success_rate}%",
        "",
        "## Raw Upstream ETS Counts",
        "",
        f"- **Raw Total**: {raw['total']}",
        f"- **Raw Passed**: {raw['passed']}",
        f"- **Raw Failed**: {raw['failed']}",
        f"- **Raw Skipped**: {raw['skipped']}",
        f"- **Raw CantTell**: {raw['canttell']}",
        "",
        "## Conformance Levels",
        "",
        "| Level | Conformance Class | Total | Passed | Failed | Skipped |",
        "|---|---|---:|---:|---:|---:|",
        f"| Level 1 | A.1 SensorThings API Sensing Core | {report['levels']['level-1']['total']} | {report['levels']['level-1']['passed']} | {report['levels']['level-1']['failed']} | {report['levels']['level-1']['skipped']} |",
        f"| Level 2 | A.2 Create-Update-Delete | {report['levels']['level-2']['total']} | {report['levels']['level-2']['passed']} | {report['levels']['level-2']['failed']} | {report['levels']['level-2']['skipped']} |",
        f"| Level 3 | A.3 Filtering Extension | {report['levels']['level-3']['total']} | {report['levels']['level-3']['passed']} | {report['levels']['level-3']['failed']} | {report['levels']['level-3']['skipped']} |",
        "",
        "## Test Environment",
        "",
        f"- **Honua Server**: {sta_root_url}",
        "- **Database**: PostgreSQL with PostGIS",
        f"- **CITE Suite**: {report['suite']['id']} {report['suite']['version']} (`{report['suite']['image']}`)",
        "",
        "## Results",
        "",
        verdict_line,
        "",
    ]

    if report["knownUpstreamDefects"]:
        lines.extend(
            [
                "## Documented Upstream ETS Defects (Verified by Exact Failure Signature)",
                "",
                "The upstream `ets-sta10` 1.5 suite is run completely unmodified. The following",
                "upstream ETS defects matched their exact expected failure signatures and are",
                "independently covered by Honua's `.NET` integration tests:",
                "",
            ]
        )
        for item in report["knownUpstreamDefects"]:
            lines.append(
                f"- `{item['testId']}` ({item['upstreamRef']}): {item['reason']}"
            )
        lines.append("")

    if report["unexpectedFailures"]:
        lines.extend(["## Unexpected Failures", ""])
        for failure in report["unexpectedFailures"]:
            lines.append(
                f"- `{failure['testId']}` [{failure['status']}]: {failure.get('exceptionClass') or ''} {failure.get('message') or ''}".strip()
            )
            if failure.get("note"):
                lines.append(f"  - {failure['note']}")
        lines.append("")

    if report["errors"]:
        lines.extend(["## Accounting / Configuration Errors", ""])
        for err in report["errors"]:
            lines.append(f"- {err}")
        lines.append("")

    lines.extend(["---", f"Generated by: {generator}", ""])
    return "\n".join(lines)


def main() -> int:
    parser = argparse.ArgumentParser(description="Parse OGC STA 1.0 CITE TestNG results.")
    parser.add_argument("--input", type=Path, required=True, help="Results directory or testng-results.xml")
    parser.add_argument("--baseline", type=Path, required=True, help="Path to sta10-baseline.json")
    parser.add_argument("--profile", default="default", help="Profile: default, cud, core, strict")
    parser.add_argument("--json-out", type=Path, required=True, help="Output JSON report path")
    parser.add_argument("--summary-out", type=Path, required=True, help="Output markdown summary path")
    parser.add_argument("--sta-root-url", default="http://honua-server:8080/sta/v1.1")
    parser.add_argument("--server-version", default="unknown")
    parser.add_argument("--generator", default="scripts/conformance/cite/run-cite-sta10-tests.sh")
    args = parser.parse_args()

    baseline = json.loads(args.baseline.read_text(encoding="utf-8"))
    result_file, methods, raw, accounting_errors = parse_testng(args.input)
    report = evaluate(result_file, methods, raw, accounting_errors, args.profile, baseline)

    args.json_out.parent.mkdir(parents=True, exist_ok=True)
    args.json_out.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")

    summary_md = render_summary(report, args.sta_root_url, args.server_version, args.generator)
    args.summary_out.parent.mkdir(parents=True, exist_ok=True)
    args.summary_out.write_text(summary_md, encoding="utf-8")

    return 0 if report["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
