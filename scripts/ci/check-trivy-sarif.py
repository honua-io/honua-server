#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Evaluate a Trivy SARIF file for reporting vs publish-enforcing CI runs."""

from __future__ import annotations

import argparse
import json
import os
import sys
from pathlib import Path
from typing import Sequence


def count_sarif_findings(sarif_path: Path) -> int:
    """Return total finding count across SARIF runs, or raise ValueError if unreadable."""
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
        results = run.get("results")
        if results is None:
            continue
        if not isinstance(results, list):
            raise ValueError("Trivy SARIF 'results' field is not an array")
        total += len(results)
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
