#!/usr/bin/env python3
"""Offline tests for cite-nightly-outcome.py and the nightly wiring in cite-evidence-report.yml."""

from __future__ import annotations

import copy
import importlib.util
import json
import re
import sys
import tempfile
import unittest
from pathlib import Path

import yaml

SCRIPT = Path(__file__).with_name("cite-nightly-outcome.py")
SPEC = importlib.util.spec_from_file_location("cite_nightly_outcome", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

ROOT = Path(__file__).resolve().parents[2]
PAGE = (ROOT / "docs/cite-status.md").read_text(encoding="utf-8")
RUN = MODULE.EvidenceRun("48300000001", "https://github.com/honua-io/honua-server/actions/runs/48300000001",
                         "cite-conformance-evidence-40", "2026-12-10", "f" * 40)
SUITES = [("ogcapi-features", "OGC API Features", 137), ("ogcapi-tiles", "OGC API Tiles", 16),
          ("wfs10", "WFS 1.0", 162), ("wfs11", "WFS 1.1", 39), ("wfs20", "WFS 2.0", 167),
          ("wfs20-transactional", "WFS 2.0 Transactional", 25), ("wms11", "WMS 1.1.1", 127),
          ("wms13", "WMS 1.3", 216), ("wmts10", "WMTS 1.0", 60), ("wcs20", "WCS 2.0", 82),
          ("wps20", "WPS 2.0", 21), ("gml32", "GML 3.2", 17), ("gpkg12", "GeoPackage 1.2", 31),
          ("kml22", "KML 2.2", 42), ("sta10", "SensorThings API 1.0", 20)]
TOTAL = sum(total for _, _, total in SUITES)


def green_summary() -> dict:
    suites = [{"id": suite_id, "name": name, "status": "passed", "totalTests": total, "passed": total,
               "failed": 0, "skipped": 0, "cantTell": 0} for suite_id, name, total in SUITES]
    total = sum(suite["totalTests"] for suite in suites)
    return {"totals": {"suites": len(suites), "totalTests": total, "passed": total, "failed": 0,
                       "skipped": 0, "cantTell": 0, "allPassed": True}, "suites": suites}


def previous_total(page: str) -> str:
    return MODULE.REPORTED_PASSED.search(MODULE.EVIDENCE_PARAGRAPH.search(page).group(0)).group(1)


class RenderStatusTests(unittest.TestCase):
    def setUp(self):
        self.rendered = MODULE.render_status(PAGE, green_summary(), RUN)

    def test_every_suite_row_cites_the_new_run_and_its_counts(self):
        rows = MODULE.SUITE_ROW.findall(self.rendered)
        self.assertEqual(len(rows), len(SUITES))
        self.assertIn("| WMS 1.3 | `default` | 216 / 216 | 100% | [2026-12-10](" + RUN.run_url + ") |", self.rendered)
        self.assertIn("| OGC API Features 1.0 | `default` | 137 / 137 | 100% |", self.rendered)
        self.assertNotIn("actions/runs/44766846845) |", self.rendered)

    def test_evidence_paragraph_review_date_and_totals_move_together(self):
        self.assertIn("Last reviewed: 2026-12-10", self.rendered)
        self.assertIn(f"[CITE Evidence Report run {RUN.run_id}]({RUN.run_url})", self.rendered)
        self.assertIn(f"`{RUN.sha}` and started 2026-12-10. It reports\n{TOTAL} passed, 0 failed", self.rendered)
        self.assertIn(f"{TOTAL}/{TOTAL}", self.rendered)
        stale_page = PAGE.replace(previous_total(PAGE), "1100")
        rendered = MODULE.render_status(stale_page, green_summary(), RUN)
        self.assertIn(f"{TOTAL}/{TOTAL}", rendered)
        self.assertNotIn("1100/1100", rendered)

    def test_the_rest_of_the_page_is_unchanged(self):
        def strip(text: str) -> str:
            text = MODULE.SUITE_ROW.sub("ROW", MODULE.EVIDENCE_PARAGRAPH.sub("PARAGRAPH", text))
            text = re.sub(r"\b\d+/\d+\b", "N/N", MODULE.LAST_REVIEWED.sub("REVIEWED", text))
            return re.sub(r"\b(weekly|nightly)(\s+)schedule", r"SCHEDULE\2", text)
        self.assertEqual(strip(self.rendered), strip(PAGE))

    def test_rendering_is_idempotent(self):
        self.assertEqual(MODULE.render_status(self.rendered, green_summary(), RUN), self.rendered)

    def test_a_hand_refreshed_paragraph_is_replaced_whole(self):
        page = MODULE.EVIDENCE_PARAGRAPH.sub(lambda _: "\n".join([
            "Every row is backed by", "[CITE Evidence Report run 1](https://example.invalid/1)",
            "and its `cite-conformance-evidence-38` bundle, built from source commit", "`" + "e" * 40 + "`.",
            "That commit's tree is identical to `trunk`.", "It reports 1142 passed, 0 failed, 0 skipped, and 0 CantTell",
            "across 14 suites (`allPassed=true`).", "Every suite passed; the run failed only its freshness check."]), PAGE)
        rendered = MODULE.render_status(page, green_summary(), RUN)
        self.assertNotIn("freshness check", rendered)
        self.assertIn(f"[CITE Evidence Report run {RUN.run_id}]", rendered)

    def test_refuses_a_summary_that_is_not_fully_green(self):
        summary = green_summary()
        summary["suites"][4].update(status="failed", passed=166, failed=1)
        summary["totals"]["allPassed"] = False
        with self.assertRaisesRegex(MODULE.OutcomeError, "not fully green"):
            MODULE.render_status(PAGE, summary, RUN)

    def test_a_suite_new_to_the_page_gets_a_row_after_the_last_one(self):
        summary = green_summary()
        summary["suites"].append({"id": "ogcapi-processes", "name": "OGC API Processes", "status": "passed",
                                  "totalTests": 40, "passed": 40, "failed": 0, "skipped": 0, "cantTell": 0})
        summary["totals"].update(suites=len(SUITES) + 1, totalTests=TOTAL + 40, passed=TOTAL + 40)
        rendered = MODULE.render_status(PAGE, summary, RUN)
        rows = MODULE.SUITE_ROW.findall(rendered)
        self.assertEqual(len(rows), len(SUITES) + 1)
        self.assertEqual(rows[-1][0], "OGC API Processes")
        self.assertIn(f"| OGC API Processes | `default` | 40 / 40 | 100% | [2026-12-10]({RUN.run_url}) |", rendered)
        self.assertIn(f"across {len(SUITES) + 1} suites", rendered)
        self.assertEqual(MODULE.render_status(rendered, summary, RUN), rendered)

    def test_refuses_a_page_row_without_a_suite(self):
        summary = green_summary()
        summary["suites"] = [suite for suite in summary["suites"] if suite["name"] != "KML 2.2"]
        with self.assertRaisesRegex(MODULE.OutcomeError, "KML 2.2"):
            MODULE.render_status(PAGE, summary, RUN)


TESTNG = """<?xml version="1.0" encoding="UTF-8"?>
<testng-results>
  <suite name="wfs20"><test name="t">
    <class name="org.opengis.cite.iso19142.basic.GetFeatureTests">
      <test-method status="PASS" name="getFeatureByType"/>
      <test-method status="FAIL" is-config="true" name="setUp"/>
      <test-method status="SKIP" name="skippedOne"/>
      <test-method status="FAIL" name="propertyIsEqualTo_matchCase"/>
    </class>
  </test></suite>
</testng-results>
"""


class FailureTests(unittest.TestCase):
    def evidence(self, summary: dict, testng: str | None = None) -> Path:
        directory = Path(tempfile.mkdtemp())
        (directory / "conformance-summary.json").write_text(json.dumps(summary), encoding="utf-8")
        if testng:
            results = directory / "reports/wfs20/run"
            results.mkdir(parents=True)
            (results / "testng-results.xml").write_text(testng, encoding="utf-8")
        return directory

    def red_summary(self) -> dict:
        summary = copy.deepcopy(green_summary())
        summary["suites"][4].update(status="failed", passed=166, failed=1)
        summary["totals"]["allPassed"] = False
        return summary

    def test_names_the_suite_and_its_first_failing_test(self):
        lines = MODULE.failures(self.evidence(self.red_summary(), TESTNG))
        self.assertEqual(len(lines), 1)
        self.assertTrue(lines[0].startswith("WFS 2.0: first failing test "
                                            "`org.opengis.cite.iso19142.basic.GetFeatureTests.propertyIsEqualTo_matchCase`"))

    def test_without_testng_results_the_suite_is_still_named(self):
        lines = MODULE.failures(self.evidence(self.red_summary()))
        self.assertIn("WFS 2.0: no failing test recorded", lines[0])

    def test_a_missing_summary_is_reported(self):
        lines = MODULE.failures(Path(tempfile.mkdtemp()))
        self.assertIn("no conformance summary", lines[0])


class IssueTests(unittest.TestCase):
    def requests(self, open_issue: dict | None):
        calls = []

        def request(method: str, path: str, payload: dict):
            calls.append((method, path, payload))
            if method == "GET":
                return {"items": [open_issue] if open_issue else []}
            return {"html_url": "https://example.invalid/issues/9"}

        return calls, request

    def test_opens_one_issue_when_none_is_open(self):
        calls, request = self.requests(None)
        MODULE.Issues("o/r", request).track(["WFS 2.0: first failing test `X.y`"], "https://example.invalid/run")
        method, path, payload = calls[-1]
        self.assertEqual((method, path), ("POST", "repos/o/r/issues"))
        self.assertEqual(payload["title"], MODULE.ISSUE_TITLE)
        self.assertIn(MODULE.ISSUE_MARKER, payload["body"])
        self.assertIn("- WFS 2.0: first failing test `X.y`", payload["body"])

    def test_updates_and_comments_on_the_open_issue(self):
        issue = {"number": 9, "title": MODULE.ISSUE_TITLE, "body": MODULE.ISSUE_MARKER, "html_url": "u"}
        calls, request = self.requests(issue)
        MODULE.Issues("o/r", request).track(["WMS 1.3: first failing test `A.b`"], "https://example.invalid/run")
        self.assertEqual([(method, path) for method, path, _ in calls[1:]],
                         [("PATCH", "repos/o/r/issues/9"), ("POST", "repos/o/r/issues/9/comments")])

    def test_an_issue_without_the_marker_is_not_reused(self):
        calls, request = self.requests({"number": 3, "title": MODULE.ISSUE_TITLE, "body": "by hand"})
        MODULE.Issues("o/r", request).track(["x"], "run")
        self.assertEqual(calls[-1][1], "repos/o/r/issues")

    def test_green_run_closes_the_open_issue(self):
        issue = {"number": 9, "title": MODULE.ISSUE_TITLE, "body": MODULE.ISSUE_MARKER, "html_url": "u"}
        calls, request = self.requests(issue)
        MODULE.Issues("o/r", request).close("https://example.invalid/run")
        self.assertEqual(calls[-1], ("PATCH", "repos/o/r/issues/9", {"state": "closed"}))


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        text = (ROOT / ".github/workflows/cite-evidence-report.yml").read_text(encoding="utf-8")
        self.workflow = yaml.load(text, Loader=yaml.BaseLoader)
        self.outcome = self.workflow["jobs"]["nightly-outcome"]

    def test_runs_nightly_outside_the_quiet_window(self):
        self.assertEqual(self.workflow["on"]["schedule"], [{"cron": "30 4 * * *"}])

    def test_outcome_follows_trunk_nightly_runs_only(self):
        condition = self.outcome["if"]
        self.assertIn("github.ref == 'refs/heads/trunk'", condition)
        self.assertIn("inputs.server_image == ''", condition)
        self.assertIn("cite-evidence-report.yml@", condition)
        self.assertEqual(self.workflow["jobs"]["evidence"]["outputs"]["suites_green"],
                         "${{ steps.verdict.outcome == 'success' }}")

    def test_green_refreshes_the_page_and_red_tracks_the_failure(self):
        steps = {step.get("name"): step for step in self.outcome["steps"]}
        refresh = steps["Open or update the status refresh pull request"]
        self.assertEqual(refresh["if"], "needs.evidence.outputs.suites_green == 'true'")
        self.assertIn("render-status", refresh["run"])
        self.assertIn("gh pr create", refresh["run"])
        self.assertIn("ci/cite-status-refresh", refresh["run"])
        self.assertNotIn("--force", refresh["run"])
        track = steps["Open or update the failure tracking issue"]
        self.assertEqual(track["if"], "needs.evidence.outputs.suites_green != 'true'")
        self.assertIn("track-failure", track["run"])
        self.assertIn("git push --quiet origin HEAD:refs/heads/ci/cite-status-refresh", refresh["run"])

    def test_issue_steps_fail_when_the_outcome_script_fails(self):
        steps = {step.get("name"): step for step in self.outcome["steps"]}
        for name in ("Close the failure tracking issue", "Open or update the failure tracking issue"):
            with self.subTest(step=name):
                self.assertIn("| tee", steps[name]["run"])
                self.assertTrue(steps[name]["run"].startswith("set -euo pipefail\n"))


if __name__ == "__main__":
    unittest.main()
