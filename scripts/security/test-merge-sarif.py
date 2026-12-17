#!/usr/bin/env python3
"""Unit tests for per-platform SARIF merging."""

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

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

    def test_no_matching_files_writes_nothing(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            out = root / "release-image-arm64.sarif"
            self.assertEqual(0, ms.main(["--input-dir", str(root), "--pattern", "release-image-*-arm64-*.sarif", "--output", str(out)]))
            self.assertFalse(out.exists())


if __name__ == "__main__":
    unittest.main()
