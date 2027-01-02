#!/usr/bin/env python3
"""Offline tests for cite-receipt.py and the CITE Evidence Report's verdict wiring."""

from __future__ import annotations

import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("cite-receipt.py")
FRESHNESS_SCRIPT = Path(__file__).with_name("check-cite-status-freshness.sh")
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
                            "--image", f"ghcr.io/honua-io/honua-server@{DIGEST}", "--architecture", "arm64",
                            "--verdict-outcome", "success", "--status-page-fresh", "false"],
                           check=True, capture_output=True)
            document = json.loads(output.read_text(encoding="utf-8"))
        self.assertEqual((document["contract"], document["imageDigest"], document["sourceSha"],
                          document["architecture"], document["verdict"], document["statusPageFresh"]),
                         (MODULE.CONTRACT, DIGEST, SHA, "arm64", "passed", False))

    def test_candidate_receipt_requires_arm64_while_source_build_allows_amd64(self):
        with tempfile.TemporaryDirectory() as directory:
            summary = Path(directory, "conformance-summary.json")
            summary.write_text(json.dumps({"suites": [suite("KML 2.2", 3, 3)]}), encoding="utf-8")
            cand_out = Path(directory, "candidate-amd64.json")
            subprocess.run([sys.executable, str(SCRIPT), "--summary", str(summary), "--output", str(cand_out),
                            "--source-sha", SHA, "--run-url", "https://runs/1",
                            "--image", f"ghcr.io/honua-io/honua-server@{DIGEST}", "--architecture", "amd64",
                            "--candidate", "--verdict-outcome", "success", "--status-page-fresh", "true"],
                           check=True, capture_output=True)
            cand_doc = json.loads(cand_out.read_text(encoding="utf-8"))
            src_out = Path(directory, "source-amd64.json")
            subprocess.run([sys.executable, str(SCRIPT), "--summary", str(summary), "--output", str(src_out),
                            "--source-sha", SHA, "--run-url", "https://runs/2",
                            "--image-id", DIGEST, "--architecture", "amd64",
                            "--verdict-outcome", "success", "--status-page-fresh", "true"],
                           check=True, capture_output=True)
            src_doc = json.loads(src_out.read_text(encoding="utf-8"))
        self.assertEqual((cand_doc["architecture"], cand_doc["verdict"]), ("amd64", "failed"))
        self.assertEqual(cand_doc["requiredArchitectures"], ["arm64"])
        self.assertEqual((src_doc["architecture"], src_doc["verdict"]), ("amd64", "passed"))

    def test_wcs20_core_only_scope_is_recorded_in_receipt(self):
        summary = {"suites": [suite("WCS 2.0", 82, 82), suite("KML 2.2", 42, 42)]}
        document = MODULE.receipt(summary, {"sourceSha": SHA, "architecture": "arm64",
                                            "verdict": "passed", "statusPageFresh": True})
        wcs = next(entry for entry in document["suites"] if entry["name"] == "WCS 2.0")
        self.assertEqual(wcs["scope"]["profile"], "core")
        self.assertEqual(wcs["scope"]["scope"], "core-only")
        self.assertIn("eo-wcs", wcs["scope"]["excludedExtensions"])
        self.assertEqual(document["suiteScopeLimitations"]["WCS 2.0"], wcs["scope"])
        wcs_script = (ROOT / "docker/cite/shared/scripts/execute-wcs20-tests.sh").read_text(encoding="utf-8")
        self.assertIn("WCS 2.0 CITE Thin-Slice Limitations", wcs_script)


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        workflow = yaml.load((ROOT / ".github/workflows/cite-evidence-report.yml").read_text(encoding="utf-8"),
                             Loader=yaml.BaseLoader)
        self.evidence = workflow["jobs"]["evidence"]
        self.steps = {step.get("id") or step.get("name"): step for step in self.evidence["steps"]}

    def test_candidate_runs_use_arm64_runner_and_pass_architecture_to_receipts(self):
        runs_on = self.evidence["runs-on"]
        self.assertIn("ubuntu-24.04-arm", runs_on)
        self.assertIn("inputs.server_image", runs_on)
        self.assertIn("inputs.candidate_id", runs_on)
        self.assertIn("ubuntu-latest", runs_on)
        receipt = self.steps["receipt"]
        self.assertIn("--architecture", receipt["run"])
        self.assertIn("--candidate", receipt["run"])
        release_receipt = self.steps["Write the release promise receipt"]
        self.assertIn("--architecture", release_receipt["run"])
        qemu = self.steps["Set up QEMU for cross-arch CITE harness images"]
        self.assertIn("runner.arch == 'ARM64'", qemu["if"])

    @staticmethod
    def _write_receipt_fixture(directory: Path) -> tuple[Path, Path]:
        stub_bin = directory / "bin"
        stub_bin.mkdir()
        docker_stub = stub_bin / "docker"
        docker_stub.write_text(
            "#!/usr/bin/env bash\n"
            "case \"$*\" in\n"
            "  *'{{.Architecture}}'*) printf '%s\\n' \"$FAKE_ARCH\" ;;\n"
            "  *'{{.Id}}'*) printf '%s\\n' \"$FAKE_ID\" ;;\n"
            "  *) exit 1 ;;\n"
            "esac\n",
            encoding="utf-8",
        )
        docker_stub.chmod(0o755)
        work = directory / "work"
        (work / "artifacts/cite-evidence").mkdir(parents=True)
        (work / "artifacts/cite-evidence/conformance-summary.json").write_text(
            json.dumps({"suites": [suite("WCS 2.0", 82, 82)]}), encoding="utf-8")
        (work / "scripts").symlink_to(ROOT / "scripts")
        return stub_bin, work

    def test_receipt_step_script_records_tested_arch_and_enforces_candidate_arm64(self):
        script = self.steps["receipt"]["run"]
        with tempfile.TemporaryDirectory() as directory:
            stub_bin, work = self._write_receipt_fixture(Path(directory))
            gh_out, gh_sum = Path(directory, "gh_out.txt"), Path(directory, "gh_sum.txt")
            for fake_arch, expected_verdict in (("arm64", "passed"), ("amd64", "failed")):
                gh_out.write_text("", encoding="utf-8")
                gh_sum.write_text("", encoding="utf-8")
                env = {
                    "PATH": f"{stub_bin}:/usr/bin:/bin",
                    "SERVER_IMAGE": f"ghcr.io/honua-io/honua-server@{DIGEST}",
                    "CANDIDATE_ID": DIGEST,
                    "SOURCE_SHA": SHA,
                    "RUN_URL": "https://runs/42",
                    "STATUS_PAGE_FRESH": "true",
                    "VERDICT_OUTCOME": "success",
                    "RUNNER_ARCH": "ARM64" if fake_arch == "arm64" else "X64",
                    "FAKE_ARCH": fake_arch,
                    "FAKE_ID": DIGEST,
                    "GITHUB_OUTPUT": str(gh_out),
                    "GITHUB_STEP_SUMMARY": str(gh_sum),
                }
                subprocess.run(["bash", "-c", script], cwd=work, env=env, check=True, capture_output=True)
                doc = json.loads((work / "artifacts/cite-receipt/cite.json").read_text(encoding="utf-8"))
                self.assertEqual((doc["architecture"], doc["verdict"]), (fake_arch, expected_verdict))
                self.assertEqual(doc["suiteScopeLimitations"]["WCS 2.0"]["profile"], "core")
                self.assertIn(f"tested_arch={fake_arch}", gh_out.read_text(encoding="utf-8"))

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


class FreshnessScriptTests(unittest.TestCase):
    def _run_freshness(self, content: str | None, threshold_days: int = 14) -> subprocess.CompletedProcess[str]:
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory, "cite-status.md")
            if content is not None:
                target.write_text(content, encoding="utf-8")
            env = {**os.environ, "CITE_STATUS_FRESHNESS_DAYS": str(threshold_days)}
            return subprocess.run(
                ["bash", str(FRESHNESS_SCRIPT), str(target)],
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )

    def test_accepts_valid_non_future_dates_within_threshold(self):
        today = datetime.now(timezone.utc).date()
        for days_ago in (0, 5, 14):
            reviewed = (today - timedelta(days=days_ago)).isoformat()
            with self.subTest(days_ago=days_ago):
                result = self._run_freshness(f"# CITE Status\n\nLast reviewed: {reviewed}\n")
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_rejects_stale_missing_invalid_and_future_review_dates(self):
        today = datetime.now(timezone.utc).date()
        cases = {
            "missing-file": None,
            "missing-line": "# CITE Status\n\nNo review date here.\n",
            "unparseable-format": "# CITE Status\n\nLast reviewed: not-a-date\n",
            "invalid-calendar-date": "# CITE Status\n\nLast reviewed: 2026-13-45\n",
            "stale-date": f"# CITE Status\n\nLast reviewed: {(today - timedelta(days=15)).isoformat()}\n",
            "tomorrow": f"# CITE Status\n\nLast reviewed: {(today + timedelta(days=1)).isoformat()}\n",
            "next-year": f"# CITE Status\n\nLast reviewed: {(today + timedelta(days=365)).isoformat()}\n",
        }
        for name, content in cases.items():
            with self.subTest(case=name):
                result = self._run_freshness(content)
                self.assertEqual(result.returncode, 1, f"{name}: {result.stdout}{result.stderr}")


if __name__ == "__main__":
    unittest.main()
