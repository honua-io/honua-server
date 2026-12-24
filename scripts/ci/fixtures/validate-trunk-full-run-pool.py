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

FULL = {"full_ci": True, "selective_base": ""}
TRUNK_FULL_RUNS = (
    ("schedule", TRUNK, {}),
    ("workflow_dispatch", TRUNK, FULL),
    ("workflow_dispatch", TRUNK, {"full_ci": False, "selective_base": ""}),
)
PARTIAL_TRUNK_RUNS = (
    ("affected", {"full_ci": False, "selective_base": "a" * 40}),
    ("deferred", {**FULL, "deferred_shards": "SensorThings"}),
    ("routed", {**FULL, "inherit_verdict_from": "42"}),
    ("candidate", {**FULL, "candidate_id": "rc"}),
)
UNTRUSTED_RUNS = (
    ("pull_request", "refs/pull/1/merge"), ("pull_request", TRUNK),
    ("pull_request_target", TRUNK), ("pull_request_target", "refs/pull/1/merge"),
    ("push", TRUNK), ("workflow_run", TRUNK), ("merge_group", TRUNK), ("issue_comment", TRUNK),
    ("repository_dispatch", TRUNK),
    ("schedule", "refs/heads/topic"), ("workflow_dispatch", "refs/heads/topic"),
    ("workflow_dispatch", "refs/heads/trunk-2"), ("workflow_dispatch", "refs/tags/trunk"),
)
PROBE = r"""
const {expression, github, inputs, vars, needs, steps} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
const bracketed = expression.replace(/\.([A-Za-z_]\w*(?:-\w+)+)/g, "['$1']");
const evaluate = new Function('github', 'inputs', 'vars', 'needs', 'steps', 'fromJSON', 'always', `return (${bracketed});`);
process.stdout.write(JSON.stringify(evaluate(github, inputs, vars, needs, steps, JSON.parse, () => true) ?? null));
"""


def load(name):
    return yaml.load((WORKFLOWS / name).read_text(), Loader=yaml.BaseLoader)


def evaluate(expression, event_name, ref, inputs=None, variables=None, needs=None, attempt="1"):
    event = {}
    if event_name.startswith("pull_request"):
        event = {"pull_request": {"head": {"repo": {"full_name": "fork/honua-server"}}}}
    if event_name == "workflow_run":
        event = {"workflow_run": {"head_repository": {"full_name": "fork/honua-server"}}}
    context = {"expression": expression.removeprefix("${{").removesuffix("}}").strip(),
               "github": {"event_name": event_name, "ref": ref, "repository": "honua-io/honua-server",
                          "run_attempt": attempt, "event": event},
               "inputs": inputs or {}, "vars": variables or {}, "needs": needs or {},
               "steps": {"trusted-base": {"outcome": "success"}}}
    result = subprocess.run(["node", "-e", PROBE], input=json.dumps(context),
                            text=True, capture_output=True, check=True, timeout=10)
    return json.loads(result.stdout)


class TrunkFullRunPoolTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = load("ci.yml")["jobs"]
        cls.selector = load("advisory-runner-select.yml")["jobs"]["select"]

    def runner(self, name, event_name, ref, selected, inputs=None, attempt="1"):
        # The selector's answer is supplied even where it could not have given one.
        needs = {"producer-runner": {"outputs": {OUTPUT: selected, "runner": '"ubuntu-latest"'}}}
        return evaluate(self.jobs[name]["runs-on"], event_name, ref, inputs, needs=needs, attempt=attempt)

    def test_build_shards_and_aot_build_use_the_pool_on_trunk_full_runs(self):
        for name in ROUTED_JOBS:
            self.assertIn("producer-runner", self.jobs[name]["needs"])
            for event_name, ref, inputs in TRUNK_FULL_RUNS:
                with self.subTest(job=name, event=event_name, inputs=inputs):
                    self.assertEqual(self.runner(name, event_name, ref, json.dumps(POOL), inputs), POOL)

    def test_without_a_selection_every_job_falls_back_to_hosted_runners(self):
        for name in ROUTED_JOBS:
            for event_name, ref, inputs in TRUNK_FULL_RUNS:
                with self.subTest(job=name, event=event_name, inputs=inputs):
                    self.assertEqual(self.runner(name, event_name, ref, "", inputs), "ubuntu-latest")

    def test_a_rerun_leaves_the_pool(self):
        for name in ROUTED_JOBS:
            for event_name, ref, inputs in TRUNK_FULL_RUNS:
                with self.subTest(job=name, event=event_name, inputs=inputs):
                    runner = self.runner(name, event_name, ref, json.dumps(POOL), inputs, attempt="2")
                    self.assertEqual(runner, "ubuntu-latest")

    def test_no_other_event_or_ref_can_name_the_pool_even_if_it_was_selected(self):
        for name in ROUTED_JOBS:
            for event_name, ref in UNTRUSTED_RUNS:
                with self.subTest(job=name, event=event_name, ref=ref):
                    runner = self.runner(name, event_name, ref, json.dumps(POOL), FULL)
                    self.assertNotIn(LABEL, json.dumps(runner))

    def test_the_selector_step_runs_only_for_trunk_schedule_and_dispatch_with_the_variable_set(self):
        step = next(step for step in self.selector["steps"] if step.get("id") == "trunk-full")
        condition, asked = step["if"], {"trunk-full-run": True}
        configured = {VARIABLE: json.dumps(POOL)}
        for event_name in ("schedule", "workflow_dispatch"):
            self.assertTrue(evaluate(condition, event_name, TRUNK, asked, configured))
            self.assertFalse(evaluate(condition, event_name, TRUNK, asked, {VARIABLE: ""}))
            self.assertFalse(evaluate(condition, event_name, TRUNK, {"trunk-full-run": False}, configured))
        for event_name, ref in UNTRUSTED_RUNS:
            with self.subTest(event=event_name, ref=ref):
                self.assertFalse(evaluate(condition, event_name, ref, asked, configured))

    def test_only_full_runs_ask_for_the_pool(self):
        asks = self.jobs["producer-runner"]["with"]["trunk-full-run"]
        for event_name, ref, inputs in TRUNK_FULL_RUNS:
            with self.subTest(event=event_name, inputs=inputs):
                self.assertIs(evaluate(asks, event_name, ref, inputs), True)
        for name, inputs in PARTIAL_TRUNK_RUNS:
            with self.subTest(run=name):
                self.assertIs(evaluate(asks, "workflow_dispatch", TRUNK, inputs), False)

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
        for event_name, ref, inputs in TRUNK_FULL_RUNS:
            self.assertTrue(evaluate(recording[0]["if"], event_name, ref, inputs))
        for name, inputs in PARTIAL_TRUNK_RUNS[:3]:
            with self.subTest(run=name):
                self.assertFalse(evaluate(recording[0]["if"], "workflow_dispatch", TRUNK, inputs))


if __name__ == "__main__":
    unittest.main()
