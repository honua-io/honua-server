#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Evaluate a Trivy SARIF file for reporting vs publish-enforcing CI runs."""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
from pathlib import Path
from typing import Any, Sequence

BLOCKING_SEVERITIES = frozenset({"CRITICAL", "HIGH"})
KNOWN_SEVERITIES = frozenset({"CRITICAL", "HIGH", "MEDIUM", "LOW", "UNKNOWN", "INFO", "NONE"})
HIGH_SECURITY_SEVERITY_FLOOR = 7.0
SEVERITY_MESSAGE_PATTERN = re.compile(
    r"\bSeverity:\s*(CRITICAL|HIGH|MEDIUM|LOW|UNKNOWN|INFO|NONE)\b",
    re.IGNORECASE,
)


def _rule_index(run: dict[str, Any]) -> dict[str, dict[str, Any]]:
    tool = run.get("tool")
    driver = tool.get("driver") if isinstance(tool, dict) else None
    rules = driver.get("rules") if isinstance(driver, dict) else None
    if not isinstance(rules, list):
        return {}
    return {
        rule["id"]: rule
        for rule in rules
        if isinstance(rule, dict) and isinstance(rule.get("id"), str)
    }


def _severity_label_from_properties(properties: object) -> str | None:
    if not isinstance(properties, dict):
        return None
    direct = properties.get("severity")
    if isinstance(direct, str) and direct.upper() in KNOWN_SEVERITIES:
        return direct.upper()
    tags = properties.get("tags")
    if not isinstance(tags, list):
        return None
    for tag in tags:
        if isinstance(tag, str) and tag.upper() in KNOWN_SEVERITIES:
            return tag.upper()
    return None


def _severity_label(entry: dict[str, Any]) -> str | None:
    from_props = _severity_label_from_properties(entry.get("properties"))
    if from_props is not None:
        return from_props
    message = entry.get("message")
    text = message.get("text") if isinstance(message, dict) else None
    if not isinstance(text, str):
        return None
    match = SEVERITY_MESSAGE_PATTERN.search(text)
    return match.group(1).upper() if match else None


def _severity_score_is_blocking(entry: dict[str, Any]) -> bool | None:
    properties = entry.get("properties")
    raw_score = properties.get("security-severity") if isinstance(properties, dict) else None
    if raw_score is None:
        return None
    try:
        return float(raw_score) >= HIGH_SECURITY_SEVERITY_FLOOR
    except (TypeError, ValueError):
        return None


def _sarif_level_is_blocking(level: object) -> bool | None:
    if not isinstance(level, str):
        return None
    normalized = level.lower()
    if normalized == "error":
        return True
    if normalized in ("warning", "note", "none"):
        return False
    return None


def _is_blocking_finding(result: dict[str, Any], rules: dict[str, dict[str, Any]]) -> bool:
    rule_id = result.get("ruleId")
    rule = rules.get(rule_id, {}) if isinstance(rule_id, str) else {}

    label = _severity_label(result) or _severity_label(rule)
    if label is not None:
        return label in BLOCKING_SEVERITIES

    score_verdict = _severity_score_is_blocking(result)
    if score_verdict is None:
        score_verdict = _severity_score_is_blocking(rule)
    if score_verdict is not None:
        return score_verdict

    default_config = rule.get("defaultConfiguration")
    rule_level = default_config.get("level") if isinstance(default_config, dict) else None
    level_verdict = _sarif_level_is_blocking(result.get("level"))
    if level_verdict is None:
        level_verdict = _sarif_level_is_blocking(rule_level)
    return True if level_verdict is None else level_verdict


def _count_run_findings(run: dict[str, Any]) -> int:
    results = run.get("results")
    if results is None:
        return 0
    if not isinstance(results, list):
        raise ValueError("Trivy SARIF 'results' field is not an array")
    rules = _rule_index(run)
    total = 0
    for result in results:
        if not isinstance(result, dict):
            raise ValueError("Trivy SARIF 'results' entry is not an object")
        if _is_blocking_finding(result, rules):
            total += 1
    return total


def count_sarif_findings(sarif_path: Path) -> int:
    """Return CRITICAL/HIGH finding count across SARIF runs, or raise ValueError if unreadable."""
    if not sarif_path.is_file():
        raise ValueError(f"Trivy SARIF output not found at {sarif_path}")

    raw = sarif_path.read_text(encoding="utf-8")
    if not raw.strip():
        raise ValueError(f"Trivy SARIF output is empty at {sarif_path}")

    try:
        document = json.loads(raw)
    except json.JSONDecodeError as exc:
        raise ValueError(f"Trivy SARIF output is not valid JSON: {exc}") from exc

    runs = document.get("runs") if isinstance(document, dict) else None
    if not isinstance(runs, list):
        raise ValueError("Trivy SARIF output is missing a 'runs' array")

    total = 0
    for run in runs:
        if not isinstance(run, dict):
            raise ValueError("Trivy SARIF 'runs' entry is not an object")
        total += _count_run_findings(run)
    return total


def write_summary(summary_path: str | None, lines: Sequence[str]) -> None:
    if not summary_path:
        return
    with Path(summary_path).open("a", encoding="utf-8") as handle:
        handle.write("\n".join(lines) + "\n")


def report_outcome(args: argparse.Namespace, findings: int) -> int:
    if findings == 0:
        write_summary(
            args.summary,
            [
                "### Trivy image scan",
                f"- Mode: `{args.mode}`",
                "- Status: **clean** (0 CRITICAL/HIGH fixable findings)",
            ],
        )
        return 0

    if args.mode == "publish":
        message = f"Trivy found {findings} CRITICAL/HIGH fixable finding(s); image publish blocked."
        print(f"::error::{message}", file=sys.stderr)
        write_summary(
            args.summary,
            [
                "### Trivy image scan",
                f"- Mode: `{args.mode}`",
                f"- Status: **failed — {findings} CRITICAL/HIGH fixable finding(s), publish blocked**",
            ],
        )
        return 1

    print(
        f"::warning::Trivy found {findings} CRITICAL/HIGH fixable finding(s) (report-only mode)."
    )
    write_summary(
        args.summary,
        [
            "### Trivy image scan",
            f"- Mode: `{args.mode}`",
            f"- Status: **reported {findings} CRITICAL/HIGH fixable finding(s)** (non-blocking)",
        ],
    )
    return 0


def evaluate(args: argparse.Namespace) -> int:
    try:
        findings = count_sarif_findings(Path(args.sarif))
    except ValueError as exc:
        print(f"::error::{exc}", file=sys.stderr)
        write_summary(
            args.summary,
            [
                "### Trivy image scan",
                f"- Mode: `{args.mode}`",
                "- Status: **failed — scan did not produce a valid SARIF report**",
                f"- Detail: {exc}",
            ],
        )
        return 2

    return report_outcome(args, findings)


def parse_args(argv: Sequence[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Evaluate Trivy SARIF output.")
    parser.add_argument("--sarif", required=True, help="Path to Trivy SARIF file.")
    parser.add_argument(
        "--mode",
        choices=("report", "publish"),
        required=True,
        help="report warns without failing; publish fails when findings > 0.",
    )
    parser.add_argument(
        "--summary",
        default=os.environ.get("GITHUB_STEP_SUMMARY"),
        help="Optional Markdown step summary path.",
    )
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    return evaluate(parse_args(sys.argv[1:] if argv is None else argv))


if __name__ == "__main__":
    raise SystemExit(main())
