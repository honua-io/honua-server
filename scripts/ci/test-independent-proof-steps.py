#!/usr/bin/env python3
"""In the full-run proof jobs, one failed test step must not hide the result of the next one."""
from pathlib import Path
import re
import unittest

import yaml

WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/ci.yml"
PROOF_JOBS = {"worker-gdal-tests": 4, "python-integration-tests": 2, "runtime-proofs": 4}
RUNS_TESTS = re.compile(r"\bdotnet test\b|(?m:^\s*pytest\b)|\brun-import-export-fidelity-proof\.py\b")
SETUP_SUCCEEDED = re.compile(r"\$\{\{ !cancelled\(\) && steps\.([\w-]+)\.outcome == 'success' \}\}")


def dependence(steps):
    """Names each later test step that waits for more, or for less, than the job's setup."""
    tests = [index for index, step in enumerate(steps) if RUNS_TESTS.search(step.get("run", ""))]
    last_setup = steps[tests[0] - 1]
    problems = []
    for index in tests[1:]:
        condition = SETUP_SUCCEEDED.fullmatch(steps[index].get("if", ""))
        if not condition or condition[1] != last_setup.get("id") or "if" in last_setup:
            problems.append(steps[index]["name"])
    return len(tests), problems


class IndependentProofStepTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)["jobs"]

    def test_each_test_step_waits_for_the_setup_only(self):
        for name, count in PROOF_JOBS.items():
            with self.subTest(job=name):
                self.assertEqual(dependence(self.jobs[name]["steps"]), (count, []))

    def test_step_that_depends_on_an_earlier_test_is_named(self):
        setup = {"name": "Build", "id": "ready", "run": "dotnet build"}
        first = {"name": "First", "id": "first", "run": "dotnet test a"}
        for condition in ({}, {"if": "always()"}, {"if": "${{ !cancelled() && steps.first.outcome == 'success' }}"},
                          {"if": "${{ steps.ready.outcome == 'success' }}"}):
            with self.subTest(condition=condition):
                second = {"name": "Second", "run": "dotnet test b", **condition}
                self.assertEqual(dependence([setup, first, second]), (2, ["Second"]))

    def test_no_proof_step_may_fail_silently(self):
        for name in PROOF_JOBS:
            for step in self.jobs[name]["steps"]:
                with self.subTest(job=name, step=step.get("name")):
                    self.assertNotIn("continue-on-error", step)


if __name__ == "__main__":
    unittest.main()
