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

SCRIPT_PATH = Path(__file__).resolve().parent / "check-trivy-sarif.py"


def load_module():
    spec = importlib.util.spec_from_file_location("check_trivy_sarif", SCRIPT_PATH)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


CHECK = load_module()


def write_sarif(directory: Path, results: list[dict]) -> Path:
    sarif = directory / "scan.sarif"
    sarif.write_text(json.dumps({"runs": [{"results": results}]}), encoding="utf-8")
    return sarif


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


if __name__ == "__main__":
    unittest.main()
