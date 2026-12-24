#!/usr/bin/env python3
"""Only a scheduled or dispatched full run on trunk can reach the trunk full-run runner pool.

honua-server is public, so these checks evaluate the real workflow expressions for every
event that could carry code from somewhere else.
"""
import json
from pathlib import Path
import re
import runpy
import subprocess
from typing import NamedTuple
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOWS = ROOT / ".github/workflows"
POOL = {"group": "honua-trunk-full", "labels": ["honua-trunk-full"]}
LABEL = "honua-trunk-full"
VARIABLE = "HONUA_TRUNK_FULL_RUNNER"
OUTPUT = "trunk-full-runner"
ROUTED_JOBS = {"build", "server-tests", "aot-build"}
TRUNK = "refs/heads/trunk"
SUMMARY = runpy.run_path(str(ROOT / "scripts/ci/summarize-runner-pools.py"))


class Run(NamedTuple):
    event_name: str
    ref: str
    inputs: dict = {}
    attempt: str = "1"


def dispatch(**inputs):
    return Run("workflow_dispatch", TRUNK, {"full_ci": True, "selective_base": "", **inputs})


TRUNK_FULL_RUNS = (Run("schedule", TRUNK), dispatch(), dispatch(full_ci=False))
AFFECTED_RUN = dispatch(full_ci=False, selective_base="a" * 40)
DEFERRED_RUN = dispatch(deferred_shards="SensorThings")
ROUTED_RUN = dispatch(inherit_verdict_from="42")
CANDIDATE_RUN = dispatch(candidate_id="rc")
UNTRUSTED_RUNS = tuple(Run(event_name, ref, dispatch().inputs) for event_name, ref in (
    ("pull_request", "refs/pull/1/merge"), ("pull_request", TRUNK),
    ("pull_request_target", TRUNK), ("pull_request_target", "refs/pull/1/merge"),
    ("push", TRUNK), ("workflow_run", TRUNK), ("merge_group", TRUNK), ("issue_comment", TRUNK),
    ("repository_dispatch", TRUNK),
    ("schedule", "refs/heads/topic"), ("workflow_dispatch", "refs/heads/topic"),
    ("workflow_dispatch", "refs/heads/trunk-2"), ("workflow_dispatch", "refs/tags/trunk"),
))
PROBE = r"""
const {expression, github, inputs, vars, needs, steps} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const bracketed = expression.replace(/\.([A-Za-z_]\w*(?:-\w+)+)/g, "['$1']");
const evaluate = new Function('github', 'inputs', 'vars', 'needs', 'steps', 'fromJSON', 'always', `return (${bracketed});`);
process.stdout.write(JSON.stringify(evaluate(github, inputs, vars, needs, steps, JSON.parse, () => true) ?? null));
"""


def load(name):
    return yaml.load((WORKFLOWS / name).read_text(), Loader=yaml.BaseLoader)


def evaluate(expression, run, context=None):
    event = {}
    if run.event_name.startswith("pull_request"):
        event = {"pull_request": {"head": {"repo": {"full_name": "fork/honua-server"}}}}
    if run.event_name == "workflow_run":
        event = {"workflow_run": {"head_repository": {"full_name": "fork/honua-server"}}}
    known = {"expression": expression.removeprefix("${{").removesuffix("}}").strip(),
             "github": {"event_name": run.event_name, "ref": run.ref, "repository": "honua-io/honua-server",
                        "run_attempt": run.attempt, "event": event},
             "inputs": run.inputs, "vars": {}, "needs": {},
             "steps": {"trusted-base": {"outcome": "success"}}, **(context or {})}
    result = subprocess.run(["node", "-e", PROBE], input=json.dumps(known),
                            text=True, capture_output=True, check=True, timeout=10)
    return json.loads(result.stdout)


class TrunkFullRunPoolTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = load("ci.yml")["jobs"]
        cls.selector = load("advisory-runner-select.yml")["jobs"]["select"]

    def runner(self, name, run, selected):
        # The selector's answer is supplied even where it could not have given one.
        needs = {"producer-runner": {"outputs": {OUTPUT: selected, "runner": '"ubuntu-latest"'}}}
        return evaluate(self.jobs[name]["runs-on"], run, {"needs": needs})

    def assert_every_routed_job_uses(self, runs, selected, expected):
        for name in ROUTED_JOBS:
            for run in runs:
                with self.subTest(job=name, run=run):
                    self.assertEqual(self.runner(name, run, selected), expected)

    def test_build_shards_and_aot_build_use_the_pool_on_trunk_full_runs(self):
        for name in ROUTED_JOBS:
            self.assertIn("producer-runner", self.jobs[name]["needs"])
        self.assert_every_routed_job_uses(TRUNK_FULL_RUNS, json.dumps(POOL), POOL)

    def test_without_a_selection_every_job_falls_back_to_hosted_runners(self):
        self.assert_every_routed_job_uses(TRUNK_FULL_RUNS, "", "ubuntu-latest")

    def test_a_rerun_leaves_the_pool(self):
        reruns = [run._replace(attempt="2") for run in TRUNK_FULL_RUNS]
        self.assert_every_routed_job_uses(reruns, json.dumps(POOL), "ubuntu-latest")

    def test_no_other_event_or_ref_can_name_the_pool_even_if_it_was_selected(self):
        for name in ROUTED_JOBS:
            for run in UNTRUSTED_RUNS:
                with self.subTest(job=name, run=run):
                    self.assertNotIn(LABEL, json.dumps(self.runner(name, run, json.dumps(POOL))))

    def test_the_selector_step_runs_only_for_trunk_schedule_and_dispatch_with_the_variable_set(self):
        step = next(step for step in self.selector["steps"] if step.get("id") == "trunk-full")
        configured = {"vars": {VARIABLE: json.dumps(POOL)}}
        for event_name in ("schedule", "workflow_dispatch"):
            asked = Run(event_name, TRUNK, {"trunk-full-run": True})
            with self.subTest(event=event_name):
                self.assertTrue(evaluate(step["if"], asked, configured))
                self.assertFalse(evaluate(step["if"], asked, {"vars": {VARIABLE: ""}}))
                self.assertFalse(evaluate(step["if"], asked._replace(inputs={"trunk-full-run": False}), configured))
        for run in UNTRUSTED_RUNS:
            with self.subTest(run=run):
                self.assertFalse(evaluate(step["if"], run._replace(inputs={"trunk-full-run": True}), configured))

    def test_only_full_runs_ask_for_the_pool(self):
        asks = self.jobs["producer-runner"]["with"]["trunk-full-run"]
        for run in TRUNK_FULL_RUNS:
            with self.subTest(run=run):
                self.assertIs(evaluate(asks, run), True)
        for run in (AFFECTED_RUN, DEFERRED_RUN, ROUTED_RUN, CANDIDATE_RUN):
            with self.subTest(run=run):
                self.assertIs(evaluate(asks, run), False)

    def test_no_other_workflow_or_job_mentions_the_pool(self):
        mention = re.compile("|".join((LABEL, VARIABLE, OUTPUT, "trunk-full-run")))
        files = {path.name for path in WORKFLOWS.glob("*.y*ml") if mention.search(path.read_text())}
        self.assertEqual(files, {"ci.yml", "advisory-runner-select.yml"})
        jobs = {name for name, job in self.jobs.items() if mention.search(json.dumps(job))}
        self.assertEqual(jobs, ROUTED_JOBS | {"producer-runner"})
        self.assertNotIn(LABEL, (WORKFLOWS / "ci.yml").read_text(), "the label comes only from the repository variable")

    def test_ci_has_no_event_that_carries_outside_code(self):
        self.assertEqual(set(load("ci.yml")["on"]), {"schedule", "workflow_dispatch"})


class RunnerPoolSummaryTests(unittest.TestCase):
    JOB = {"status": "completed", "conclusion": "success", "runner_group_name": "", "created_at": "2026-12-23T08:00:00Z",
           "started_at": "2026-12-23T08:02:00Z", "completed_at": "2026-12-23T08:12:30Z"}
    RUN = {"id": 42, "run_attempt": 1, "head_sha": "abc", "run_started_at": "2026-12-23T07:30:00Z"}

    def summarize(self, *jobs):
        return SUMMARY["summarize"](self.RUN, [{**self.JOB, **job} for job in jobs], "2026-12-23T09:00:00+00:00")

    def test_records_elapsed_time_and_the_pool_of_every_job(self):
        summary = self.summarize(
            {"name": "Build", "labels": [LABEL]}, {"name": "Shard | A", "labels": [LABEL], "conclusion": "failure"},
            {"name": "Changes", "labels": ["ubuntu-latest"]}, {"name": "Grouped", "labels": [], "runner_group_name": LABEL},
            {"name": "Skipped", "labels": [], "conclusion": "skipped"},
            {"name": "CI Gate", "labels": ["ubuntu-latest"], "status": "in_progress", "conclusion": None, "completed_at": None})
        self.assertEqual(summary["elapsed_minutes"], 90)
        self.assertEqual({pool: total["jobs"] for pool, total in summary["pools"].items()}, {LABEL: 3, "ubuntu-latest": 1})
        self.assertEqual(summary["pools"][LABEL], {
            "jobs": 3, "ran_minutes": 31.5, "median_queued_minutes": 2, "longest_queued_minutes": 2})
        self.assertEqual([job["name"] for job in summary["jobs"]], ["Build", "Changes", "Grouped", "Shard | A"])
        page = SUMMARY["markdown"](summary)
        self.assertIn("Elapsed: **90.0 minutes**", page)
        self.assertIn(f"| Shard \\| A | {LABEL} | failure | 2.0 | 10.5 |", page)

    def test_a_rerun_leaves_out_jobs_kept_from_the_earlier_attempt(self):
        summary = self.summarize({"name": "Build", "labels": [LABEL], "started_at": "2026-12-23T07:00:00Z"},
                                 {"name": "Shard", "labels": ["ubuntu-latest"]})
        self.assertEqual([job["name"] for job in summary["jobs"]], ["Shard"])

    def test_the_gate_records_full_runs_without_changing_its_verdict(self):
        steps = load("ci.yml")["jobs"]["ci-gate"]["steps"]
        first = next(index for index, step in enumerate(steps) if step.get("id") == "pool-summary-source")
        recording = steps[first:first + 3]
        self.assertIn("summarize-runner-pools.py", recording[1]["run"])
        self.assertTrue(recording[2]["uses"].startswith("actions/upload-artifact@"))
        self.assertEqual({step["continue-on-error"] for step in recording}, {"true"})
        for run in TRUNK_FULL_RUNS:
            self.assertTrue(evaluate(recording[0]["if"], run))
        for run in (AFFECTED_RUN, DEFERRED_RUN, ROUTED_RUN):
            with self.subTest(run=run):
                self.assertFalse(evaluate(recording[0]["if"], run))


if __name__ == "__main__":
    unittest.main()
