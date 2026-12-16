#!/usr/bin/env python3
"""Offline tests for cite-receipt.py and the CITE Evidence Report's verdict wiring."""

from __future__ import annotations

import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("cite-receipt.py")
SPEC = importlib.util.spec_from_file_location("cite_receipt", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

DIGEST = "sha256:" + "a" * 64
SHA = "b" * 40


def suite(name: str, total: int, passed: int, **counts: int) -> dict:
    return {"name": name, "status": "passed" if passed == total and not counts else "failed",
            "totalTests": total, "passed": passed, "failed": counts.get("failed", 0),
            "skipped": counts.get("skipped", 0), "cantTell": counts.get("cantTell", 0)}


class ReceiptTests(unittest.TestCase):
    def test_counts_every_suite_and_keeps_the_run_facts(self):
        summary = {"suites": [suite("WFS 2.0", 1000, 1000), suite("WMS 1.3", 142, 142)]}
        document = MODULE.receipt(summary, {"sourceSha": SHA, "verdict": "passed", "statusPageFresh": False})
        self.assertEqual((document["verdict"], document["statusPageFresh"]), ("passed", False))
        self.assertEqual(document["totals"], {"suites": 2, "totalTests": 1142, "passed": 1142,
                                              "failed": 0, "skipped": 0, "cantTell": 0})
        self.assertEqual([entry["name"] for entry in document["suites"]], ["WFS 2.0", "WMS 1.3"])

    def test_missing_counts_and_summary_still_write_a_receipt(self):
        partial = {"suites": [{"name": "A", "status": "failed", "totalTests": None}]}
        self.assertEqual(MODULE.receipt(partial, {})["totals"]["totalTests"], 0)
        self.assertEqual(MODULE.receipt(None, {})["totals"]["suites"], 0)

    def test_identity_is_a_candidate_digest_or_a_source_build_id(self):
        self.assertEqual(MODULE.image_identity(f"ghcr.io/honua-io/honua-server@{DIGEST}", ""),
                         {"image": "ghcr.io/honua-io/honua-server", "imageDigest": DIGEST})
        self.assertEqual(MODULE.image_identity("", DIGEST), {"image": "source-build", "imageId": DIGEST})
        for image, image_id in (("ghcr.io/honua-io/honua-server:nightly", ""), ("", "honua-server:latest")):
            with self.subTest(image=image, image_id=image_id), self.assertRaises(ValueError):
                MODULE.image_identity(image, image_id)

    def test_cli_writes_cite_json(self):
        with tempfile.TemporaryDirectory() as directory:
            summary = Path(directory, "conformance-summary.json")
            summary.write_text(json.dumps({"suites": [suite("KML 2.2", 3, 3)]}), encoding="utf-8")
            output = Path(directory, "receipt", "cite.json")
            subprocess.run([sys.executable, str(SCRIPT), "--summary", str(summary), "--output", str(output),
                            "--source-sha", SHA, "--run-url", "https://runs/1",
                            "--image", f"ghcr.io/honua-io/honua-server@{DIGEST}", "--verdict-outcome", "success",
                            "--status-page-fresh", "false"],
                           check=True, capture_output=True)
            document = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual((document["contract"], document["imageDigest"], document["sourceSha"], document["verdict"],
                          document["statusPageFresh"]), (MODULE.CONTRACT, DIGEST, SHA, "passed", False))


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        workflow = yaml.load((ROOT / ".github/workflows/cite-evidence-report.yml").read_text(encoding="utf-8"),
                             Loader=yaml.BaseLoader)
        self.evidence = workflow["jobs"]["evidence"]
        self.steps = {step.get("id") or step.get("name"): step for step in self.evidence["steps"]}

    def test_freshness_is_a_separate_signal_that_never_fails_the_run(self):
        freshness = self.steps["freshness"]
        self.assertIn("check-cite-status-freshness.sh", freshness["run"])
        self.assertIn('echo "fresh=false"', freshness["run"])
        self.assertNotIn("exit 1", freshness["run"])
        self.assertIn("steps.freshness.outputs.fresh", self.evidence["outputs"]["status_page_fresh"])

    def test_the_receipt_is_written_and_uploaded_for_every_run(self):
        receipt = self.steps["receipt"]
        self.assertEqual(receipt["if"], "always()")
        self.assertIn("scripts/ci/cite-receipt.py", receipt["run"])
        self.assertEqual(receipt["env"]["VERDICT_OUTCOME"], "${{ steps.verdict.outcome }}")
        upload = next(step for step in self.evidence["steps"] if step.get("name") == "Upload the CITE receipt")
        self.assertEqual(upload["with"]["path"], "artifacts/cite-receipt/cite.json")
        self.assertEqual(upload["if"], "always()")

    def test_evidence_bundle_guards_missing_started_timestamp_and_normalize_requires_admitted_cite(self):
        bundle = self.steps["Build static evidence bundle"]
        self.assertIn("if [[ -f cite-execution-started-at.txt ]]; then", bundle["run"])
        cert = yaml.load((ROOT / ".github/workflows/cite-certification.yml").read_text(encoding="utf-8"),
                         Loader=yaml.BaseLoader)
        normalize = cert["jobs"]["normalize"]
        self.assertEqual(normalize["needs"], ["admit", "cite"])
        self.assertIn("needs.admit.result == 'success'", normalize["if"])
        self.assertIn("!cancelled()", normalize["if"])
        emit = next(step for step in normalize["steps"]
                    if step.get("name") == "Emit exact-candidate normalized observations")
        self.assertIn("if [[ ! -f artifacts/cite-evidence/execution-started-at.txt ]]; then", emit["run"])


if __name__ == "__main__":
    unittest.main()
