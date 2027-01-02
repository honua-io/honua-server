#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Unit tests for scripts/ci/check-trivy-sarif.py."""

from __future__ import annotations

import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = Path(__file__).resolve().parent / "check-trivy-sarif.py"


def load_module():
    spec = importlib.util.spec_from_file_location("check_trivy_sarif", SCRIPT_PATH)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


CHECK = load_module()


def write_sarif(directory: Path, results: list[dict], rules: list[dict] | None = None) -> Path:
    sarif = directory / "scan.sarif"
    run: dict = {"results": results}
    if rules is not None:
        run["tool"] = {"driver": {"name": "Trivy", "rules": rules}}
    sarif.write_text(json.dumps({"runs": [run]}), encoding="utf-8")
    return sarif


def make_rule(rule_id: str, severity: str, score: str) -> dict:
    level = {"CRITICAL": "error", "HIGH": "error", "MEDIUM": "warning"}.get(severity, "note")
    return {
        "id": rule_id,
        "defaultConfiguration": {"level": level},
        "properties": {
            "security-severity": score,
            "tags": ["vulnerability", "security", severity],
        },
    }


class CheckTrivySarifTests(unittest.TestCase):
    def test_clean_report_and_publish_pass_and_write_summary(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sarif = write_sarif(root, [])
            for mode in ("report", "publish"):
                summary = root / f"{mode}.md"
                code = CHECK.main(["--sarif", str(sarif), "--mode", mode, "--summary", str(summary)])
                self.assertEqual(code, 0)
                text = summary.read_text(encoding="utf-8")
                self.assertIn("clean", text)
                self.assertIn(mode, text)

    def test_findings_warn_in_report_mode_and_fail_in_publish_mode(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sarif = write_sarif(root, [{"ruleId": "CVE-2026-0001"}])
            report_summary = root / "report.md"
            publish_summary = root / "publish.md"

            self.assertEqual(
                CHECK.main(["--sarif", str(sarif), "--mode", "report", "--summary", str(report_summary)]),
                0,
            )
            self.assertIn("reported 1", report_summary.read_text(encoding="utf-8"))

            self.assertEqual(
                CHECK.main(["--sarif", str(sarif), "--mode", "publish", "--summary", str(publish_summary)]),
                1,
            )
            self.assertIn("publish blocked", publish_summary.read_text(encoding="utf-8"))

    def test_missing_or_invalid_sarif_fails_in_both_modes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            missing = root / "missing.sarif"
            malformed = root / "malformed.sarif"
            malformed.write_text("{not-json", encoding="utf-8")
            no_runs = root / "no-runs.sarif"
            no_runs.write_text("{}", encoding="utf-8")

            for sarif in (missing, malformed, no_runs):
                for mode in ("report", "publish"):
                    summary = root / f"{sarif.stem}-{mode}.md"
                    code = CHECK.main(["--sarif", str(sarif), "--mode", mode, "--summary", str(summary)])
                    self.assertEqual(code, 2, f"{sarif.name} in {mode} mode must fail")
                    self.assertIn("valid SARIF", summary.read_text(encoding="utf-8"))

    def test_low_medium_and_unknown_findings_return_zero_and_pass_publish(self) -> None:
        rules = [
            make_rule("CVE-2026-0100", "LOW", "3.1"),
            make_rule("CVE-2026-0101", "MEDIUM", "5.3"),
            make_rule("CVE-2026-0102", "UNKNOWN", "0.0"),
        ]
        results = [
            {"ruleId": "CVE-2026-0100", "level": "note", "message": {"text": "Severity: LOW"}},
            {"ruleId": "CVE-2026-0101", "level": "warning", "message": {"text": "Severity: MEDIUM"}},
            {"ruleId": "CVE-2026-0102", "level": "note", "message": {"text": "Severity: UNKNOWN"}},
            {"ruleId": "CVE-2026-0103", "level": "warning"},
            {"ruleId": "CVE-2026-0104", "properties": {"security-severity": "6.9"}},
        ]
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sarif = write_sarif(root, results, rules=rules)
            summary = root / "publish.md"
            self.assertEqual(CHECK.count_sarif_findings(sarif), 0)
            code = CHECK.main(["--sarif", str(sarif), "--mode", "publish", "--summary", str(summary)])
            self.assertEqual(code, 0)
            self.assertIn("clean", summary.read_text(encoding="utf-8"))

    def test_mixed_severities_count_only_critical_and_high_findings(self) -> None:
        rules = [
            make_rule("CVE-2026-0200", "CRITICAL", "9.8"),
            make_rule("CVE-2026-0201", "HIGH", "7.5"),
            make_rule("CVE-2026-0202", "MEDIUM", "6.5"),
            make_rule("CVE-2026-0203", "LOW", "2.0"),
            make_rule("CVE-2026-0204", "UNKNOWN", "0.0"),
        ]
        results = [
            {"ruleId": "CVE-2026-0200", "level": "error"},
            {"ruleId": "CVE-2026-0201", "level": "error"},
            {"ruleId": "CVE-2026-0202", "level": "warning"},
            {"ruleId": "CVE-2026-0203", "level": "note"},
            {"ruleId": "CVE-2026-0204", "level": "note"},
        ]
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sarif = write_sarif(root, results, rules=rules)
            summary = root / "publish.md"
            self.assertEqual(CHECK.count_sarif_findings(sarif), 2)
            code = CHECK.main(["--sarif", str(sarif), "--mode", "publish", "--summary", str(summary)])
            self.assertEqual(code, 1)
            self.assertIn("2 CRITICAL/HIGH", summary.read_text(encoding="utf-8"))

    def test_geoai_workflow_limits_trivy_sarif_severities(self) -> None:
        workflow = yaml.safe_load(
            (REPO_ROOT / ".github/workflows/worker-nvidia-geoai-image.yml").read_text(encoding="utf-8")
        )
        steps = workflow["jobs"]["build-scan-sign"]["steps"]
        scan_step = next(step for step in steps if step.get("name") == "Scan image with Trivy (CRITICAL/HIGH)")
        scan_with = scan_step["with"]
        self.assertEqual(scan_with.get("severity"), "CRITICAL,HIGH")
        self.assertIsInstance(scan_with.get("ignore-unfixed"), bool)
        self.assertTrue(scan_with.get("ignore-unfixed"))
        self.assertIsInstance(scan_with.get("limit-severities-for-sarif"), bool)
        self.assertTrue(scan_with.get("limit-severities-for-sarif"))


if __name__ == "__main__":
    unittest.main()
