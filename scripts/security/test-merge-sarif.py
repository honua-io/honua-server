#!/usr/bin/env python3
"""Unit tests for per-platform SARIF merging."""

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[2]

spec = importlib.util.spec_from_file_location("merge_sarif", Path(__file__).with_name("merge_sarif.py"))
ms = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ms)


def sarif_doc(rule_id: str | None) -> dict:
    results = [] if rule_id is None else [{"ruleId": rule_id, "message": {"text": rule_id}}]
    return {
        "$schema": ms.SARIF_SCHEMA,
        "version": "2.1.0",
        "runs": [{"tool": {"driver": {"name": "Trivy"}}, "results": results}],
    }


class MergeSarifTests(unittest.TestCase):
    def test_merges_multiple_supported_releases_per_platform_without_dropping_runs(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            a = root / "rel-a" / "release-image-2026.1-amd64-aaaaaaaaaaaa.sarif"
            b = root / "rel-b" / "release-image-2026.2-amd64-bbbbbbbbbbbb.sarif"
            arm = root / "rel-c" / "release-image-2026.1-arm64-cccccccccccc.sarif"
            for path, rule in ((a, "CVE-2026-1"), (b, None), (arm, "CVE-2026-2")):
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(json.dumps(sarif_doc(rule)), encoding="utf-8")

            amd64_out = root / "out" / "release-image-amd64.sarif"
            self.assertEqual(0, ms.main(["--input-dir", str(root), "--pattern", "release-image-*-amd64-*.sarif", "--output", str(amd64_out)]))
            merged = json.loads(amd64_out.read_text(encoding="utf-8"))
            self.assertEqual("2.1.0", merged["version"])
            self.assertEqual(2, len(merged["runs"]))
            self.assertEqual(["CVE-2026-1"], [r["ruleId"] for r in merged["runs"][0]["results"]])
            self.assertEqual([], merged["runs"][1]["results"])

    def test_no_matching_files_fails_closed_by_default(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            out = root / "release-image-arm64.sarif"
            self.assertEqual(1, ms.main(["--input-dir", str(root), "--pattern", "release-image-*-arm64-*.sarif", "--output", str(out)]))
            self.assertFalse(out.exists())

    def test_missing_input_dir_fails_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            out = root / "out.sarif"
            self.assertEqual(1, ms.main(["--input-dir", str(root / "missing"), "--pattern", "*.sarif", "--output", str(out)]))
            self.assertFalse(out.exists())

    def test_empty_runs_and_malformed_json_fail_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            empty_runs = root / "empty.sarif"
            empty_runs.write_text(json.dumps({"version": "2.1.0", "runs": []}), encoding="utf-8")
            out = root / "out.sarif"
            self.assertEqual(1, ms.main(["--input-dir", str(root), "--pattern", "empty.sarif", "--output", str(out)]))
            self.assertFalse(out.exists())

            bad = root / "bad.sarif"
            bad.write_text("{not-json", encoding="utf-8")
            self.assertEqual(1, ms.main(["--input-dir", str(root), "--pattern", "bad.sarif", "--output", str(out)]))
            self.assertFalse(out.exists())

            non_list = root / "non_list.sarif"
            non_list.write_text(json.dumps({"version": "2.1.0", "runs": {}}), encoding="utf-8")
            self.assertEqual(1, ms.main(["--input-dir", str(root), "--pattern", "non_list.sarif", "--output", str(out)]))
            self.assertFalse(out.exists())

    def test_allow_empty_writes_nothing_and_exits_zero(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            out = root / "release-image-amd64.sarif"
            self.assertEqual(
                0,
                ms.main([
                    "--input-dir", str(root),
                    "--pattern", "release-image-*-amd64-*.sarif",
                    "--output", str(out),
                    "--allow-empty",
                ]),
            )
            self.assertFalse(out.exists())

    def test_sbom_cve_monitor_fails_closed_on_missing_sarif_and_uploads_directly(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/sbom-cve-monitor.yml").read_text(encoding="utf-8"))
        steps = {step["name"]: step for step in workflow["jobs"]["scan-shipped-sbom"]["steps"] if step.get("name")}
        verify = steps["Verify SBOM SARIF was produced"]
        self.assertNotIn("continue-on-error", verify)
        self.assertIn("exit 1", verify["run"])
        upload = steps["Upload SBOM SARIF to GitHub Code Scanning"]
        self.assertTrue(upload["uses"].startswith("github/codeql-action/upload-sarif@"))
        self.assertNotIn("upload-sbom-sarif", workflow["jobs"])

    def test_security_nightly_fails_closed_on_missing_sarif_and_uploads_directly(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/security-nightly.yml").read_text(encoding="utf-8"))
        steps = {step["name"]: step for step in workflow["jobs"]["supported-release-image-scan"]["steps"] if step.get("name")}
        verify = steps["Verify release image SARIF was produced"]
        self.assertNotIn("continue-on-error", verify)
        self.assertIn("exit 1", verify["run"])
        upload = steps["Submit release image SARIF"]
        self.assertTrue(upload["uses"].startswith("github/codeql-action/upload-sarif@"))
        self.assertNotIn("supported-release-image-sarif", workflow["jobs"])


if __name__ == "__main__":
    unittest.main()
