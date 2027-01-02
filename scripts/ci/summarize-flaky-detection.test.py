#!/usr/bin/env python3

from __future__ import annotations

import importlib.util
import json
import os
import subprocess
import textwrap
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("summarize-flaky-detection.py")
SPEC = importlib.util.spec_from_file_location("flaky_summary", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def trx(results: list[tuple[str, str]] | list[tuple[str, str, str]], message: str = "boom") -> str:
    rows = ""
    for row in results:
        if len(row) == 3:
            name, outcome, test_id = row
        else:
            name, outcome = row
            test_id = f"id-{name}"
        rows += (
            f'<UnitTestResult testId="{test_id}" testName="{name}" outcome="{outcome}">'
            + (
                f"<Output><ErrorInfo><Message>{message}</Message></ErrorInfo></Output>"
                if outcome == "Failed"
                else ""
            )
            + "</UnitTestResult>"
        )
    return f'<TestRun xmlns="urn:test"><Results>{rows}</Results></TestRun>'


def write(root: Path, shard: str, iteration: int, results, message: str = "boom") -> None:
    path = root / f"flaky-detection-{shard}" / f"flake-{shard}__iter{iteration}.trx"
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(trx(results, message), encoding="utf-8")


class FlakyDetectionTests(unittest.TestCase):
    def test_inconsistent_test_in_one_shard_is_a_candidate(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed"), ("B", "Passed")])
            write(root, "core", 2, [("A", "Failed"), ("B", "Passed")])
            report = MODULE.summarize(root)
            self.assertEqual(report["flaky_count"], 1)
            candidate = report["flaky_candidates"][0]
            self.assertEqual(candidate["name"], "A")
            self.assertEqual(candidate["shard"], "core")
            self.assertEqual(candidate["sample_message"], "boom")

    def test_consistently_failing_test_is_not_a_candidate(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Failed")])
            write(root, "core", 2, [("A", "Failed")])
            report = MODULE.summarize(root)
            self.assertEqual(report["flaky_count"], 0)
            self.assertEqual(report["shards_observed"], 1)

    def test_shards_are_scored_independently(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed")])
            write(root, "core", 2, [("A", "Passed")])
            write(root, "odata", 1, [("A", "Passed")])
            write(root, "odata", 2, [("A", "Failed")])
            report = MODULE.summarize(root)
            self.assertEqual(report["shards_observed"], 2)
            self.assertEqual(report["flaky_count"], 1)
            self.assertEqual(report["flaky_candidates"][0]["shard"], "odata")

    def test_test_missing_from_an_iteration_is_ignored(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed"), ("B", "Failed")])
            write(root, "core", 2, [("A", "Failed")])
            report = MODULE.summarize(root)
            self.assertEqual([item["name"] for item in report["flaky_candidates"]], ["A"])

    def test_theory_rows_sharing_a_display_name_are_not_merged(self) -> None:
        # Two theory rows, same display name, distinct testId: row-1 always
        # passes and row-2 always fails. Keying on testName alone would report
        # one "flaky" test; keying on testId reports none.
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            rows = [("Theory", "Passed", "row-1"), ("Theory", "Failed", "row-2")]
            write(root, "core", 1, rows)
            write(root, "core", 2, rows)
            report = MODULE.summarize(root)
            self.assertEqual(report["flaky_count"], 0)
            self.assertEqual(report["tests_seen"], 2)

    def test_duplicate_rows_within_one_iteration_collapse_to_one_outcome(self) -> None:
        # Same testId twice in one iteration (a retry row, or a TRX that lists
        # the case more than once) must be ONE trial, not a pass+fail pair.
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed", "id-A"), ("A", "Failed", "id-A")])
            write(root, "core", 2, [("A", "Failed", "id-A")])
            report = MODULE.summarize(root)
            self.assertEqual(report["flaky_count"], 0)

    def test_truncated_trx_is_recorded_and_does_not_abort_other_shards(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed")])
            write(root, "core", 2, [("A", "Failed")])
            broken = root / "flaky-detection-odata" / "flake-odata__iter1.trx"
            broken.parent.mkdir(parents=True, exist_ok=True)
            broken.write_text("", encoding="utf-8")
            report = MODULE.summarize(root)
            self.assertEqual(report["unparseable_count"], 1)
            self.assertEqual(report["unparseable"][0]["shard"], "odata")
            self.assertEqual(report["flaky_count"], 1)

    def test_missing_selection_is_a_coverage_problem(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed")])
            write(root, "core", 2, [("A", "Passed")])
            report = MODULE.summarize(root)
            problems = MODULE.coverage_problems(report, expect_shards=2, expect_iterations=2)
            self.assertEqual(len(problems), 1)
            self.assertIn("found 1", problems[0])

    def test_missing_iteration_is_a_coverage_problem(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed")])
            report = MODULE.summarize(root)
            problems = MODULE.coverage_problems(report, expect_shards=1, expect_iterations=2)
            self.assertEqual(len(problems), 1)
            self.assertIn("parsed 1 of 2", problems[0])

    def test_complete_evidence_has_no_coverage_problem(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root, "core", 1, [("A", "Passed")])
            write(root, "core", 2, [("A", "Passed")])
            report = MODULE.summarize(root)
            self.assertEqual(MODULE.coverage_problems(report, 1, 2), [])

    def test_zero_evidence_is_never_a_clean_report(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            report = MODULE.summarize(Path(temp))
            self.assertEqual(report["contract"], "honua.flaky-detection/v1")
            self.assertEqual(report["shards_observed"], 0)
            problems = MODULE.coverage_problems(report, expect_shards=6, expect_iterations=2)
            self.assertTrue(problems)
            self.assertIn("Incomplete evidence", MODULE.render_markdown(report, problems))


class FlakeHuntPlanTests(unittest.TestCase):
    def plan(self, iterations, shards="WFS 1", project="", budget="45"):
        root = Path(__file__).resolve().parents[2]
        workflow = (root / ".github/workflows/flaky-detection.yml").read_text()
        start = workflow.index("        run: |", workflow.index("      - id: plan"))
        script = textwrap.dedent(workflow[start:].split("\n", 1)[1].split("\n  flake-hunt:", 1)[0])
        with tempfile.TemporaryDirectory() as temp:
            output = Path(temp) / "output"
            env = dict(os.environ, IN_ITERATIONS=str(iterations), IN_SHARD_COUNT="6",
                       IN_SHARDS=shards, IN_PROJECT=project, IN_FILTER="",
                       IN_ADHOC_TIMEOUT=budget, GITHUB_OUTPUT=str(output),
                       GITHUB_STEP_SUMMARY=str(Path(temp) / "summary"))
            result = subprocess.run(["bash", "-c", script], cwd=root, env=env,
                                    capture_output=True, text=True)
            values = {}
            if output.exists():
                lines = output.read_text().splitlines()
                idx = 0
                while idx < len(lines):
                    line = lines[idx]
                    if "<<" in line and ("=" not in line or line.index("<<") < line.index("=")):
                        key, delim = line.split("<<", 1)
                        idx += 1
                        body = []
                        while idx < len(lines) and lines[idx] != delim:
                            body.append(lines[idx])
                            idx += 1
                        values[key] = "\n".join(body)
                    else:
                        key, value = line.split("=", 1)
                        values[key] = value
                    idx += 1
            return result, values

    @staticmethod
    def wfs_budget():
        root = Path(__file__).resolve().parents[2]
        shards = json.loads((root / ".github/ci-shards.json").read_text())["shards"]
        cap = next(shard["test_timeout_minutes"] for shard in shards if shard["name"] == "WFS 1")
        return cap, (350 - 25) // cap

    def test_wfs_iterations_past_the_job_cap_rejected_before_allocating_jobs(self):
        _, most = self.wfs_budget()
        result, outputs = self.plan(most + 1)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(f"maximum iterations at this budget: {most}", result.stderr)
        self.assertEqual(outputs, {})

    def test_wfs_most_iterations_preserve_setup_allowance(self):
        cap, most = self.wfs_budget()
        result, outputs = self.plan(most)
        self.assertEqual(result.returncode, 0, result.stderr)
        row = json.loads(outputs["matrix"])["include"][0]
        self.assertEqual(row["job_timeout_minutes"], cap * most + 25)

    def test_adhoc_over_cap_rejected_but_exact_cap_allowed(self):
        project = "tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj"
        result, _ = self.plan(5, project=project, budget="66")
        self.assertNotEqual(result.returncode, 0)
        result, outputs = self.plan(5, project=project, budget="65")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(json.loads(outputs["matrix"])["include"][0]["job_timeout_minutes"], 350)

    def test_default_rotation_fits_every_selected_budget(self):
        result, outputs = self.plan("", shards="")
        self.assertEqual(result.returncode, 0, result.stderr)
        for row in json.loads(outputs["matrix"])["include"]:
            self.assertLessEqual(row["job_timeout_minutes"], 350)
            self.assertEqual(row["job_timeout_minutes"], row["test_timeout_minutes"] * 2 + 25)


class QuarantinedTestsWorkflowTests(unittest.TestCase):
    def _load_job(self) -> dict:
        import yaml

        root = Path(__file__).resolve().parents[2]
        workflow = yaml.safe_load((root / ".github/workflows/flaky-detection.yml").read_text(encoding="utf-8"))
        return workflow["jobs"]["quarantined-tests"]

    def test_quarantined_tests_propagates_non_test_failures(self) -> None:
        job = self._load_job()
        self.assertNotEqual(job.get("continue-on-error"), True)
        steps_by_name = {step.get("name"): step for step in job["steps"] if step.get("name")}
        observe = steps_by_name["Observe quarantined tests without retry or exclusion"]
        self.assertTrue(observe.get("continue-on-error"))
        for name, step in steps_by_name.items():
            if name != "Observe quarantined tests without retry or exclusion":
                self.assertNotEqual(step.get("continue-on-error"), True, name)

    def test_quarantined_tests_fails_on_missing_trx_evidence(self) -> None:
        job = self._load_job()
        steps_by_name = {step.get("name"): step for step in job["steps"] if step.get("name")}
        verify = steps_by_name.get("Verify quarantined test evidence exists")
        self.assertIsNotNone(verify)
        self.assertIn("*.trx", verify["run"])
        self.assertIn("exit 1", verify["run"])


if __name__ == "__main__":
    unittest.main()
