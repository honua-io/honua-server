"""Unit tests for OGC API - Maps 1.0 diagnostic ETS pin, evaluator, and workflow policy."""
from __future__ import annotations

import copy
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import yaml

REPO_ROOT = Path(__file__).resolve().parents[4]
MAPS_DIR = REPO_ROOT / "scripts" / "conformance" / "maps"
PIN_PATH = MAPS_DIR / "ets_pin.json"
RUNNER_PATH = MAPS_DIR / "run-cite-maps-tests.sh"
COMPOSE_PATH = REPO_ROOT / "docker" / "cite" / "ogc-api-maps" / "compose.yml"
SEED_PATH = REPO_ROOT / "docker" / "cite" / "ogc-api-maps" / "seed.sql"
WORKFLOW_PATH = REPO_ROOT / ".github" / "workflows" / "maps10-cite-nightly.yml"

sys.path.insert(0, str(MAPS_DIR))
import evaluate_maps10 as mod  # noqa: E402

VALID_SHA = "a" * 40


def _testng_xml(total: int, passed: int, failed: int) -> str:
    methods = [f'<test-method name="p_{i}" status="PASS"/>' for i in range(passed)]
    methods += [f'<test-method name="f_{i}" status="FAIL"/>' for i in range(failed)]
    return (
        f'<testng-results total="{total}" passed="{passed}" failed="{failed}" skipped="0" ignored="0">'
        '<suite name="maps10"><test name="Core"><class name="org.opengis.cite.ogcapimaps10.CoreTests">'
        + "".join(methods)
        + "</class></test></suite></testng-results>"
    )


def _testng_all_skipped_xml(count: int) -> str:
    methods = [f'<test-method name="s_{i}" status="SKIP"/>' for i in range(count)]
    return (
        f'<testng-results total="{count}" passed="0" failed="0" skipped="{count}" ignored="0">'
        '<suite name="maps10"><test name="Core"><class name="org.opengis.cite.ogcapimaps10.CoreTests">'
        + "".join(methods)
        + "</class></test></suite></testng-results>"
    )


class Maps10DiagnosticTests(unittest.TestCase):
    def test_repo_pin_is_valid_diagnostic_and_pinned(self) -> None:
        pin, digest = mod.load_validated_pin(PIN_PATH)
        self.assertTrue(digest.startswith("sha256:"))
        self.assertEqual(pin["capabilityKey"], "serve.ogc-api-maps")
        self.assertEqual(pin["mode"], "diagnostic")
        self.assertFalse(pin["releaseRequired"])
        self.assertRegex(pin["sourceCommit"], r"^[0-9a-f]{40}$")

    def test_rejects_mutable_or_release_gating_pin(self) -> None:
        pin = json.loads(PIN_PATH.read_text(encoding="utf-8"))
        bad = copy.deepcopy(pin)
        bad["sourceCommit"] = "main"
        bad["releaseRequired"] = True
        errors = mod.validate_pin(bad)
        self.assertTrue(any("sourceCommit" in err for err in errors))
        self.assertTrue(any("diagnostic" in err for err in errors))

    def test_diagnostic_mode_returns_zero_on_executed_failures_and_writes_common_summary(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            bad_xml = Path(tmp) / "bad.xml"
            out_json = Path(tmp) / "evidence.json"
            out_md = Path(tmp) / "cite-maps-summary.md"
            bad_xml.write_text(_testng_xml(3, 2, 1), encoding="utf-8")

            strict_rc = mod.main(["--pin", str(PIN_PATH), "--results-xml", str(bad_xml), "--source-sha", VALID_SHA, "--output", str(out_json)])
            self.assertEqual(strict_rc, 1)

            diag_rc = mod.main([
                "--pin", str(PIN_PATH), "--results-xml", str(bad_xml), "--source-sha", VALID_SHA,
                "--output", str(out_json), "--summary", str(out_md), "--diagnostic-mode",
            ])
            self.assertEqual(diag_rc, 0)
            summary = out_md.read_text(encoding="utf-8")
            for label, val in (
                ("Total Tests", "3"),
                ("Executed Tests", "3"),
                ("Passed", "2"),
                ("Failed", "1"),
                ("Skipped", "0"),
                ("CantTell", "0"),
                ("Success Rate", "66%"),
            ):
                self.assertIn(f"- **{label}**: {val}", summary)

    def test_diagnostic_mode_fails_closed_on_all_skip_mismatch_zero_or_not_run(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            for name, xml in (
                ("all_skip.xml", _testng_all_skipped_xml(3)),
                ("mismatch.xml", _testng_xml(5, 2, 0)),
                ("empty.xml", "<testng-results><suite/></testng-results>"),
            ):
                path = Path(tmp) / name
                path.write_text(xml, encoding="utf-8")
                rc = mod.main(["--pin", str(PIN_PATH), "--results-xml", str(path), "--source-sha", VALID_SHA, "--diagnostic-mode"])
                self.assertEqual(rc, 2, name)

            out = Path(tmp) / "not_run.json"
            rc = mod.main(["--pin", str(PIN_PATH), "--output", str(out), "--diagnostic-mode"])
            self.assertEqual(rc, 2)
            self.assertEqual(json.loads(out.read_text(encoding="utf-8"))["executionStatus"], "not-run")

    def test_runner_compose_seed_and_workflow_contract(self) -> None:
        help_res = subprocess.run(["bash", str(RUNNER_PATH), "--help"], capture_output=True, text=True, check=False)
        self.assertEqual(help_res.returncode, 0)
        self.assertIn("--verbose", help_res.stdout)
        runner_text = RUNNER_PATH.read_text(encoding="utf-8")
        self.assertIn("seed_collections", runner_text)
        self.assertIn("preflight_maps_endpoints", runner_text)
        self.assertTrue(SEED_PATH.is_file())

        compose = yaml.safe_load(COMPOSE_PATH.read_text(encoding="utf-8"))
        runner_env = compose["services"]["cite-maps-runner"]["environment"]
        self.assertEqual(runner_env["HOME"], "/tmp/cite-home")
        self.assertIn("-Duser.home=/tmp/cite-home", runner_env["JAVA_TOOL_OPTIONS"])

        doc = yaml.safe_load(WORKFLOW_PATH.read_text(encoding="utf-8"))
        triggers = doc.get("on") or doc.get(True)
        self.assertNotIn("pull_request", triggers)
        self.assertNotIn("push", triggers)
        self.assertEqual(set(triggers.keys()), {"schedule", "workflow_dispatch", "workflow_call"})
        minute, hour, dom, month, dow = triggers["schedule"][0]["cron"].split()
        self.assertEqual((dom, month, dow), ("*", "*", "*"))
        start = int(hour) * 60 + int(minute)
        self.assertFalse(12 * 60 <= start < 13 * 60 + 15)
        self.assertTrue(doc["jobs"]["cite"]["with"]["diagnostic-only"])


if __name__ == "__main__":
    unittest.main()
