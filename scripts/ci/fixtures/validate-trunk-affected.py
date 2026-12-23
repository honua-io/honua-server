#!/usr/bin/env python3
"""Keep the post-merge affected run event-driven, queued, least-privilege and visible."""

from pathlib import Path
import json
import os
import subprocess
import tempfile
import sys
import unittest
from unittest.mock import patch

import importlib.util

import yaml


ROOT = Path(__file__).resolve().parents[3]
WORKFLOWS = ROOT / ".github/workflows"
SUSPECT_RANGE = ROOT / "scripts/ci/trunk-suspect-range.sh"
CERTIFIED_SELECTOR = ROOT / "scripts/ci/select-certified-nightly-sha.py"
sys.path.insert(0, str(ROOT / "scripts/ci"))
from completed_ci_base import DEFERRED_STEP  # noqa: E402


def workflow(name):
    return yaml.load((WORKFLOWS / name).read_text(), Loader=yaml.BaseLoader)


def step_scripts(job):
    return "\n".join(step.get("run", "") for step in job["steps"])


class TrunkAffectedWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.definition = workflow("trunk-affected.yml")
        cls.job = cls.definition["jobs"]["dispatch"]

    def test_every_trunk_push_triggers_without_path_filters(self):
        triggers = self.definition["on"]
        self.assertEqual(set(triggers), {"push", "workflow_dispatch"})
        self.assertEqual(triggers["push"], {"branches": ["trunk"]})

    def test_rapid_merges_queue_instead_of_cancelling(self):
        self.assertNotIn("concurrency", self.definition)
        concurrency = self.job["concurrency"]
        self.assertEqual(concurrency["group"], "trunk-affected")
        self.assertEqual(concurrency["cancel-in-progress"], "false")

    def test_permissions_are_least_privilege(self):
        self.assertEqual(self.definition["permissions"], {})
        self.assertEqual(self.job["permissions"], {"actions": "write", "contents": "read"})
        self.assertEqual(self.job["if"], "github.repository == 'honua-io/honua-server'")

    def test_dispatches_ci_from_completed_head_and_reports_green_range(self):
        scripts = step_scripts(self.job)
        self.assertIn("actions/workflows/ci.yml/runs?branch=trunk&status=success", scripts)
        self.assertIn("git merge-base --is-ancestor", scripts)
        self.assertIn("actions/workflows/ci.yml/dispatches", scripts)
        self.assertIn("scripts/ci/completed_ci_base.py", scripts)
        self.assertIn("inputs[selective_base]=${COMPLETED_BASE}", scripts)
        self.assertIn("inputs[investigation_base]=${LAST_GREEN}", scripts)
        self.assertIn("scripts/ci/trunk-suspect-range.sh", scripts)

    def test_only_selective_runs_carry_the_title_certification_ignores(self):
        sys.path.insert(0, str(ROOT / "scripts/ci"))
        spec = importlib.util.spec_from_file_location("certified_selector", CERTIFIED_SELECTOR)
        selector = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(selector)
        self.assertEqual(workflow("ci.yml")["run-name"], "CI ${{ github.ref == 'refs/heads/trunk' && inputs.inherit_verdict_from && 'routed ' || github.ref == 'refs/heads/trunk' && inputs.deferred_shards && 'affected deferred ' || github.ref == 'refs/heads/trunk' && (github.event_name == 'schedule' || inputs.full_ci || !inputs.selective_base) && 'full ' || github.ref == 'refs/heads/trunk' && 'affected ' || '' }}${{ inputs.merge_train_nonce }}${{ inputs.candidate_id && format(' candidate {0}', inputs.candidate_id) || '' }}")
        from trailing_selection import AFFECTED_RUN_TITLE_PREFIX
        self.assertEqual(AFFECTED_RUN_TITLE_PREFIX, "CI affected ")
        scripts = step_scripts(self.job)
        selective_title = 'run_title="affected ${COMPLETED_BASE:0:12}..${HEAD_SHA:0:12}"'
        self.assertIn(selective_title, scripts)
        self.assertEqual(selector.AFFECTED_RUN_TITLE_PREFIX, "CI affected ")
        titles = [line.strip() for line in scripts.splitlines() if line.strip().startswith("run_title=")]
        self.assertEqual([t for t in titles if t.startswith('run_title="affected ')], [selective_title])

    def test_every_push_dispatches_the_shards_pr_gate_deferred(self):
        job = self.definition["jobs"]["deferred"]
        self.assertNotIn("concurrency", job)
        self.assertEqual(job["if"], "github.repository == 'honua-io/honua-server' && github.event_name == 'push'")
        self.assertEqual(job["permissions"], {"actions": "write", "contents": "read"})
        step = next(step for step in job["steps"] if step.get("name") == "Run the shards PR Gate deferred to trunk")
        self.assertIn('scripts/ci/pr_gate_deferrals.py "${BEFORE}" "${PUSHED_HEAD}"', step["run"])
        self.assertIn('inputs[deferred_shards]=${shards}', step["run"])
        self.assertIn("actions/workflows/ci.yml/dispatches", step["run"])

    def test_deferral_runs_run_only_their_shards_in_a_group_of_their_own(self):
        ci = workflow("ci.yml")
        self.assertIn("deferred_shards", ci["on"]["workflow_dispatch"]["inputs"])
        self.assertIn("inputs.deferred_shards && format('-deferred-{0}', inputs.merge_train_nonce)", ci["concurrency"]["group"])
        filter_step = next(step for step in ci["jobs"]["changes"]["steps"] if step.get("id") == "filter")
        self.assertIn('echo "integration_reason=pr_gate_deferred_to_trunk"', filter_step["run"])
        self.assertIn('echo "full_ci=false"', filter_step["run"])
        lanes_step = next(step for step in ci["jobs"]["changes"]["steps"] if step.get("id") == "specialized")
        self.assertIn("affected-ci-lanes.py --none", lanes_step["run"])
        compute = next(step for step in ci["jobs"]["targeted-shards"]["steps"] if step.get("id") == "compute")
        self.assertIn('reason: "pr_gate_deferred_to_trunk"', compute["run"])
        for side_lane in ("dotnet-foundation-family-tests", "dotnet-foundation-tests", "worker-gdal-tests", "js-typecheck"):
            self.assertIn("integration_reason != 'pr_gate_deferred_to_trunk'", ci["jobs"][side_lane]["if"], side_lane)

    def test_selective_ci_runs_never_replace_a_pending_full_run(self):
        ci = workflow("ci.yml")
        self.assertIn("selective_base", ci["on"]["workflow_dispatch"]["inputs"])
        self.assertIn("inputs.selective_base && '-affected'", ci["concurrency"]["group"])
        range_steps = [step for step in ci["jobs"]["changes"]["steps"]
                       if "trunk-suspect-range.sh" in step.get("run", "")]
        self.assertEqual(len(range_steps), 1)
        self.assertEqual(range_steps[0]["if"], "steps.diff.outputs.trailing_selective == 'true'")


class CompletedBaseExecutionTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.clone = Path(self.directory.name)
        self.env = dict(os.environ, GITHUB_REPOSITORY="honua-io/honua-server")
        self.env.update(GITHUB_OUTPUT=str(self.clone / "output"),
                        GITHUB_STEP_SUMMARY=str(self.clone / "summary"))
        self.git("init", "-q", "-b", "trunk")
        self.heads = []
        for index in range(3):
            self.git("commit", "-q", "--allow-empty", "-m", f"change {index}")
            self.heads.append(self.git("rev-parse", "HEAD"))
        gh = self.clone / "gh"
        gh.write_text('#!/bin/bash\n'
                      'case "$2" in\n'
                      '  *trunk-affected.yml*) cat affected.json ;;\n'
                      '  */jobs) cat "jobs-${2//[^0-9]/}.json" ;;\n'
                      '  *status=success*) jq -r "$4" green.json ;;\n'
                      '  *) cat completed.json ;;\n'
                      'esac\n')
        gh.chmod(0o755)
        self.env["PATH"] = f"{self.clone}:{os.environ['PATH']}"
        helper = self.clone / "scripts/ci/completed_ci_base.py"
        helper.parent.mkdir(parents=True)
        for name in ("completed_ci_base.py", "trailing_selection.py"):
            (helper.parent / name).write_bytes((ROOT / "scripts/ci" / name).read_bytes())
        self.env["PUSHED_HEAD"] = self.heads[-1]
        self.script = workflow("trunk-affected.yml")["jobs"]["dispatch"]["steps"][1]["run"]

    def git(self, *args):
        return subprocess.run(["git", "-c", "user.name=ci", "-c", "user.email=ci@example.invalid", *args],
                              cwd=self.clone, check=True, capture_output=True, text=True).stdout.strip()

    def resolve(self, completed, green, affected=()):
        for name, runs in (("completed", completed), ("green", green), ("affected", list(affected))):
            (self.clone / f"{name}.json").write_text(json.dumps({"workflow_runs": runs}))
        subprocess.run(["bash", "-e", "-c", self.script], cwd=self.clone, env=self.env,
                       check=True, capture_output=True, text=True)
        return dict(line.split("=", 1) for line in (self.clone / "output").read_text().splitlines())

    def run_record(self, index, conclusion, updated):
        return {"head_sha": self.heads[index], "conclusion": conclusion, "updated_at": updated}

    def test_failed_or_cancelled_head_cannot_advance_execution_base(self):
        green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        failed = self.run_record(1, "failure", "2026-11-10T13:00:00Z")
        cancelled = self.run_record(2, "cancelled", "2026-11-10T14:00:00Z")
        outputs = self.resolve([green, cancelled, failed], [green])
        self.assertEqual(outputs["completed_base"], self.heads[0])
        self.assertEqual(outputs["last_green"], self.heads[0])
        self.assertEqual(outputs["head"], self.heads[2])

    def test_successful_selective_run_cannot_hide_an_earlier_failure(self):
        full_green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        selective_green = self.run_record(1, "success", "2026-11-10T14:00:00Z")
        selective_green["display_title"] = "CI affected failed..unrelated"
        outputs = self.resolve([selective_green], [selective_green, full_green])
        self.assertEqual(outputs["completed_base"], self.heads[1])
        self.assertEqual(outputs["last_green"], self.heads[0])

    def test_green_deferral_run_never_becomes_the_completed_base(self):
        affected_green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        deferral_green = self.run_record(2, "success", "2026-11-10T14:00:00Z")
        deferral_green["display_title"] = f"CI affected deferred {self.heads[2][:12]}"
        outputs = self.resolve([deferral_green, affected_green], [])
        self.assertEqual(outputs["completed_base"], self.heads[0])

    def test_newest_completion_time_wins_over_api_creation_order(self):
        outputs = self.resolve([self.run_record(0, "success", "2026-11-10T12:00:00Z"),
                                self.run_record(1, "success", "2026-11-10T13:00:00Z")], [])
        self.assertEqual(outputs["completed_base"], self.heads[1])
        self.assertEqual(outputs["last_green"], "")

    def test_missing_completed_history_requests_full_fallback(self):
        outputs = self.resolve([], [])
        self.assertEqual(outputs["completed_base"], "")
        self.assertEqual(outputs["last_green"], "")

    def test_nonancestor_and_malformed_heads_do_not_advance_base(self):
        ancestor = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        self.git("checkout", "-q", "-b", "side", self.heads[0])
        self.git("commit", "-q", "--allow-empty", "-m", "side")
        foreign = self.run_record(1, "failure", "2026-11-10T13:00:00Z")
        foreign["head_sha"] = self.git("rev-parse", "HEAD")
        self.git("checkout", "-q", "trunk")
        malformed = dict(foreign, head_sha="invalid", updated_at="2026-11-10T14:00:00Z")
        outputs = self.resolve([malformed, foreign, ancestor], [ancestor])
        self.assertEqual(outputs["completed_base"], self.heads[0])

    def affected_run(self, index, run_id, step_conclusion):
        steps = [{"name": "Bound affected CI fanout", "conclusion": "success"},
                 {"name": DEFERRED_STEP, "conclusion": step_conclusion}]
        (self.clone / f"jobs-{run_id}.json").write_text(json.dumps({"jobs": [{"steps": steps}]}))
        return {"id": run_id, "head_sha": self.heads[index], "updated_at": f"2026-11-10T1{index}:30:00Z"}

    def test_range_deferred_to_full_ci_no_longer_holds_back_later_merges(self):
        green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        outputs = self.resolve([green], [green], [self.affected_run(1, 71, "success")])
        self.assertEqual(outputs["completed_base"], self.heads[1])
        self.assertEqual(outputs["last_green"], self.heads[0])

    def test_dispatched_range_still_needs_a_successful_run(self):
        green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        outputs = self.resolve([green], [green], [self.affected_run(1, 72, "skipped")])
        self.assertEqual(outputs["completed_base"], self.heads[0])

    def test_newer_success_after_a_deferral_remains_the_base(self):
        runs = [self.run_record(2, "success", "2026-11-10T15:00:00Z"),
                self.run_record(0, "success", "2026-11-10T12:00:00Z")]
        outputs = self.resolve(runs, runs, [self.affected_run(1, 73, "success")])
        self.assertEqual(outputs["completed_base"], self.heads[2])

    def test_deferral_before_the_completed_base_is_ignored(self):
        green = self.run_record(1, "success", "2026-11-10T13:00:00Z")
        outputs = self.resolve([green], [green], [self.affected_run(0, 75, "success")])
        self.assertEqual(outputs["completed_base"], self.heads[1])

    def test_newest_of_several_deferrals_wins(self):
        green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        deferrals = [self.affected_run(2, 76, "success"), self.affected_run(1, 77, "success")]
        outputs = self.resolve([green], [green], deferrals)
        self.assertEqual(outputs["completed_base"], self.heads[2])

    def test_deferral_on_a_side_branch_is_ignored(self):
        green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        self.git("checkout", "-q", "-b", "side", self.heads[0])
        self.git("commit", "-q", "--allow-empty", "-m", "side")
        side = dict(self.affected_run(1, 78, "success"), head_sha=self.git("rev-parse", "HEAD"))
        self.git("checkout", "-q", "trunk")
        outputs = self.resolve([green], [green], [side])
        self.assertEqual(outputs["completed_base"], self.heads[0])

    def test_unavailable_deferral_history_keeps_the_completed_base(self):
        green = self.run_record(0, "success", "2026-11-10T12:00:00Z")
        missing_jobs = {"id": 74, "head_sha": self.heads[1], "updated_at": "2026-11-10T13:00:00Z"}
        outputs = self.resolve([green], [green], [missing_jobs])
        self.assertEqual(outputs["completed_base"], self.heads[0])

    def test_deferral_is_recorded_only_when_admission_refuses(self):
        steps = workflow("trunk-affected.yml")["jobs"]["dispatch"]["steps"]
        record = next(step for step in steps if step.get("name") == DEFERRED_STEP)
        self.assertEqual(record["if"], "steps.base.outputs.superseded == 'false' "
                                       "&& steps.admission.outputs.deferred == 'true'")

    def test_superseded_push_does_not_dispatch(self):
        self.env["PUSHED_HEAD"] = self.heads[0]
        self.assertEqual(self.resolve([], []), {"superseded": "true"})

    def run_investigation_summary(self, base):
        helper = self.clone / "scripts/ci/trunk-suspect-range.sh"
        helper.parent.mkdir(parents=True, exist_ok=True)
        helper.write_bytes(SUSPECT_RANGE.read_bytes())
        helper.chmod(0o755)
        self.env.update(INVESTIGATION_BASE=base, GITHUB_SHA=self.heads[-1])
        steps = workflow("ci.yml")["jobs"]["changes"]["steps"]
        step = next(step for step in steps if step.get("name") == "Record suspect merge range")
        self.assertEqual(step["env"]["INVESTIGATION_BASE"], "${{ inputs.investigation_base }}")
        subprocess.run(["bash", "-e", "-c", step["run"]], cwd=self.clone, env=self.env,
                       check=True, capture_output=True, text=True)
        return (self.clone / "summary").read_text()

    def test_investigation_summary_keeps_failed_merge_in_green_range(self):
        summary = self.run_investigation_summary(self.heads[0])
        self.assertIn(f"`{self.heads[0]}`..`{self.heads[2]}` (2 merges", summary)
        self.assertIn("change 1", summary)
        self.assertIn("change 2", summary)

    def test_missing_green_does_not_mislabel_execution_base_as_green(self):
        self.assertIn("ancestor unknown", self.run_investigation_summary(""))

    def test_both_daily_full_schedules_remain_enabled(self):
        self.assertEqual(workflow("ci.yml")["on"]["schedule"],
                         [{"cron": "23 7 * * *"}, {"cron": "23 13 * * *"}])


class SuspectRangeTests(unittest.TestCase):
    def test_lists_each_merge_and_names_its_pull_request(self):
        with tempfile.TemporaryDirectory() as clone:
            def git(*args):
                return subprocess.run(["git", "-C", clone, "-c", "user.name=ci", "-c", "user.email=ci@example.invalid",
                                       *args], check=True, capture_output=True, text=True).stdout.strip()

            git("init", "-q", "-b", "trunk")
            git("commit", "-q", "--allow-empty", "-m", "chore: baseline (#1)")
            base = git("rev-parse", "HEAD")
            git("commit", "-q", "--allow-empty", "-m", "fix(tiles): keep bounds usable (#7199)")
            git("commit", "-q", "--allow-empty", "-m", "docs: direct push without a pull request")
            head = git("rev-parse", "HEAD")

            report = subprocess.run([str(SUSPECT_RANGE), base, head], cwd=clone, check=True,
                                    capture_output=True, text=True,
                                    env={"PATH": "/usr/bin:/bin", "GITHUB_REPOSITORY": "honua-io/honua-server"}).stdout

        self.assertIn(f"`{base}`..`{head}` (2 merges", report)
        self.assertIn("fix(tiles): keep bounds usable (#7199)", report)
        self.assertIn("docs: direct push without a pull request", report)
        self.assertIn("Merged pull requests: [#7199](https://github.com/honua-io/honua-server/pull/7199)", report)
        self.assertNotIn("#1]", report)


class RuntimeBaseTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        sys.path.insert(0, str(ROOT / "scripts/ci"))
        spec = importlib.util.spec_from_file_location(
            "runtime_base", ROOT / "scripts/ci/resolve-trailing-base.py")
        cls.module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.module)
        cls.selector = sys.modules["completed_ci_base"]

    def resolve(self, records, ancestors):
        with patch.dict(os.environ, GITHUB_REPOSITORY="honua-io/honua-server"), \
                patch.object(self.module.subprocess, "check_output", return_value=json.dumps(
                    {"workflow_runs": records})), \
                patch.object(self.selector, "ancestor", side_effect=lambda a, b: (a, b) in ancestors):
            return self.selector.completed_base("d" * 40, "a" * 40)

    def record(self, letter, conclusion="success", updated="2"):
        return dict(head_sha=letter * 40, conclusion=conclusion, updated_at=updated)

    def test_completion_after_dispatch_advances_execution_base(self):
        self.assertEqual(self.resolve([self.record("b")],
                                     {("a" * 40, "b" * 40), ("b" * 40, "d" * 40)}), "b" * 40)

    def test_old_newer_foreign_and_cancelled_runs_do_not_regress_base(self):
        records = [self.record("b", "cancelled"), self.record("c"), self.record("e")]
        self.assertEqual(self.resolve(records, {("a" * 40, "b" * 40),
                                              ("b" * 40, "d" * 40),
                                              ("a" * 40, "e" * 40)}), "a" * 40)

    def test_failed_deferred_run_does_not_advance_base_when_cancel_api_failed(self):
        records = [self.record("b", "failure")]
        self.assertEqual(self.resolve(records, {("a" * 40, "b" * 40),
                                              ("b" * 40, "d" * 40)}), "a" * 40)

    def test_history_outage_retains_dispatched_scope(self):
        with tempfile.TemporaryDirectory() as directory, \
                patch.dict(os.environ, GITHUB_OUTPUT=f"{directory}/output",
                           GITHUB_STEP_SUMMARY=f"{directory}/summary"), \
                patch.object(sys, "argv", ["helper", "base", "head"]), \
                patch.object(self.module, "completed_base",
                             side_effect=subprocess.CalledProcessError(1, "gh")), \
                patch.object(self.module, "execution_base", return_value=("base", "unchanged")) as resolve:
            self.module.main()
            resolve.assert_called_once_with("base", "head")
            self.assertIn("base=base", Path(f"{directory}/output").read_text())

    def test_admitted_selection_keeps_complete_accumulated_range(self):
        with patch.object(self.module, "admission", return_value=(True, "within cap")):
            self.assertEqual(self.module.execution_base("base", "head"), ("base", "within cap"))

    def test_deferred_selection_cancels_before_publishing_outputs(self):
        with patch.object(self.module, "admission", return_value=(False, "over cap")), \
                patch.object(self.module, "record") as record, \
                patch.object(self.module, "gh_api") as api, \
                patch.dict(os.environ, GITHUB_RUN_ID="123", GITHUB_REPOSITORY="honua-io/honua-server"):
            with self.assertRaises(SystemExit):
                self.module.execution_base("base", "head")
            record.assert_called_once_with("over cap")
            api.assert_called_once_with("repos/honua-io/honua-server/actions/runs/123/cancel", "POST")

    def test_effective_base_reaches_routing_and_build_with_least_privilege(self):
        jobs = workflow("ci.yml")["jobs"]
        changes = jobs["changes"]
        self.assertEqual(changes["permissions"], {"contents": "read", "actions": "write", "issues": "read"})
        self.assertEqual(changes["outputs"]["selective_base"], "${{ steps.diff.outputs.base }}")
        self.assertIn("resolve-trailing-base.py", step_scripts(changes))
        for job_name in ("targeted-shards", "build"):
            self.assertIn("needs.changes.outputs.selective_base", json.dumps(jobs[job_name]))
        self.assertEqual(jobs["server-tests"]["strategy"]["max-parallel"],
                         "${{ inputs.selective_base && "
                         "fromJson(needs.targeted-shards.outputs.affected_max_parallel) || 16 }}")


FULL_HEAD, PRIOR_HEAD, NEWER_HEAD = "c" * 40, "b" * 40, "d" * 40


def trunk_run(run_id, head, title):
    event = "schedule" if title == "CI " else "workflow_dispatch"
    return {"id": run_id, "head_sha": head, "display_title": title, "status": "in_progress",
            "event": event}


class SupersedeTrailingRunsTests(unittest.TestCase):
    """Never let one trunk head hold a full and a selective matrix of hosted runners."""

    @classmethod
    def setUpClass(cls):
        sys.path.insert(0, str(ROOT / "scripts/ci"))
        spec = importlib.util.spec_from_file_location(
            "supersede_trailing_runs", ROOT / "scripts/ci/supersede_trailing_runs.py")
        cls.module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.module)

    def contains(self, covering_head, head):
        order = [PRIOR_HEAD, FULL_HEAD, NEWER_HEAD]
        return order.index(head) <= order.index(covering_head)

    def decide(self, strategy, runs, own_id, own_head):
        with patch.object(self.module, "contains", side_effect=self.contains):
            return strategy(runs, own_id, own_head)

    def test_full_run_cancels_selective_runs_at_or_before_its_head_but_never_a_deferred_run(self):
        runs = [trunk_run(1, FULL_HEAD, "CI "),
                trunk_run(2, FULL_HEAD, "CI affected aaaa..cccc"),
                {**trunk_run(3, PRIOR_HEAD, "CI affected aaaa..bbbb"), "status": "pending"},
                trunk_run(4, NEWER_HEAD, "CI affected cccc..dddd"),
                trunk_run(5, PRIOR_HEAD, "CI "),
                trunk_run(6, PRIOR_HEAD, "CI affected deferred bbbb"),
                trunk_run(7, NEWER_HEAD, "CI affected deferred dddd")]
        message, cancellations = self.decide(self.module.supersede_from_full_run, runs, 1, FULL_HEAD)
        self.assertEqual(cancellations, [2, 3])
        self.assertIn("(2)", message)

    def test_deferred_run_never_cancels_itself_under_a_covering_full_run(self):
        runs = [trunk_run(9, NEWER_HEAD, "CI "), trunk_run(6, FULL_HEAD, "CI affected deferred cccc")]
        message, cancellations = self.decide(self.module.keep_deferred_run, runs, 6, FULL_HEAD)
        self.assertEqual(cancellations, [])
        self.assertIn("never superseded", message)

    def test_deferred_scope_cancels_nothing_end_to_end(self):
        def gh_api(endpoint, method="GET"):
            if method == "POST":
                raise AssertionError("a deferred shard run cancels no run")
            if "status=in_progress" in endpoint:
                return {"workflow_runs": [trunk_run(9, NEWER_HEAD, "CI ")]}
            return {"workflow_runs": []}

        self.assertIn("never superseded", self.run_main("deferred", gh_api))

    def test_full_run_without_covered_selective_runs_cancels_nothing(self):
        runs = [trunk_run(1, FULL_HEAD, "CI "), trunk_run(4, NEWER_HEAD, "CI affected cccc..dddd")]
        _, cancellations = self.decide(self.module.supersede_from_full_run, runs, 1, FULL_HEAD)
        self.assertEqual(cancellations, [])

    def test_selective_run_cancels_itself_under_a_started_covering_full_run(self):
        for status in ("in_progress", "queued"):
            runs = [{**trunk_run(9, NEWER_HEAD, "CI "), "status": status},
                    trunk_run(2, FULL_HEAD, "CI affected aaaa..cccc")]
            message, cancellations = self.decide(
                self.module.supersede_own_selective_run, runs, 2, FULL_HEAD)
            self.assertEqual(cancellations, [2], status)
            self.assertIn("covers this head", message)

    def test_selective_run_continues_without_a_started_covering_full_run(self):
        cases = {"full run held by concurrency": [{**trunk_run(9, NEWER_HEAD, "CI "), "status": "pending"}],
                 "full run at an older head": [trunk_run(9, PRIOR_HEAD, "CI ")],
                 "only other selective runs": [trunk_run(4, NEWER_HEAD, "CI affected cccc..dddd")],
                 "titled dispatch of unknown scope": [trunk_run(9, NEWER_HEAD, "CI train-42")],
                 "manual dispatch without a title": [
                     {**trunk_run(9, NEWER_HEAD, "CI "), "event": "workflow_dispatch"}]}
        for case, runs in cases.items():
            own = trunk_run(2, FULL_HEAD, "CI affected aaaa..cccc")
            _, cancellations = self.decide(
                self.module.supersede_own_selective_run, runs + [own], 2, FULL_HEAD)
            self.assertEqual(cancellations, [], case)

    def test_compare_status_decides_containment(self):
        responses = {"ahead": True, "identical": True, "behind": False, "diverged": False}
        for status, expected in responses.items():
            with patch.dict(os.environ, {"GITHUB_REPOSITORY": "honua-io/honua-server"}), \
                    patch.object(self.module, "gh_api", return_value={"status": status}) as api:
                self.assertEqual(self.module.contains(FULL_HEAD, PRIOR_HEAD), expected, status)
            api.assert_called_once_with(
                f"repos/honua-io/honua-server/compare/{PRIOR_HEAD}...{FULL_HEAD}")

    def run_main(self, scope, gh_api):
        with tempfile.TemporaryDirectory() as directory:
            summary = Path(directory) / "summary.md"
            environment = {"GITHUB_RUN_ID": "2", "GITHUB_SHA": FULL_HEAD,
                           "GITHUB_REPOSITORY": "honua-io/honua-server",
                           "GITHUB_STEP_SUMMARY": str(summary)}
            with patch.dict(os.environ, environment), \
                    patch.object(sys, "argv", ["supersede_trailing_runs.py", scope]), \
                    patch.object(self.module, "gh_api", side_effect=gh_api), \
                    patch("sys.stdout"):
                self.module.main()
            return summary.read_text()

    def test_summary_is_written_before_a_self_cancellation(self):
        observed = []

        def gh_api(endpoint, method="GET"):
            if method == "POST":
                observed.append((endpoint, Path(os.environ["GITHUB_STEP_SUMMARY"]).read_text()))
                return {}
            if "status=in_progress" in endpoint:
                return {"workflow_runs": [trunk_run(9, FULL_HEAD, "CI ")]}
            return {"workflow_runs": []}

        self.run_main("selective", gh_api)
        self.assertEqual(len(observed), 1)
        endpoint, summary_at_cancel = observed[0]
        self.assertTrue(endpoint.endswith("actions/runs/2/cancel"))
        self.assertIn("covers this head", summary_at_cancel)

    def test_unavailable_history_cancels_nothing_and_warns(self):
        def gh_api(endpoint, method="GET"):
            if method == "POST":
                raise AssertionError("no run may be cancelled without history")
            raise subprocess.CalledProcessError(1, "gh")

        self.assertIn("history unavailable", self.run_main("full", gh_api))

    def test_failed_cancellation_warns_without_failing(self):
        def gh_api(endpoint, method="GET"):
            if method == "POST":
                raise subprocess.CalledProcessError(1, "gh")
            if "status=in_progress" in endpoint:
                return {"workflow_runs": [trunk_run(3, FULL_HEAD, "CI affected aaaa..cccc")]}
            return {"workflow_runs": []}

        self.assertIn("Cancelling selective runs", self.run_main("full", gh_api))

    def test_job_runs_on_trunk_full_and_selective_runs_with_cancel_permission(self):
        job = workflow("ci.yml")["jobs"]["supersede-trailing-runs"]
        self.assertEqual(job["permissions"], {"actions": "write", "contents": "read"})
        self.assertIn("github.ref == 'refs/heads/trunk'", job["if"])
        self.assertNotIn("pull_request", job["if"])
        step = next(step for step in job["steps"] if step.get("name") == "Cancel runs a full run covers")
        self.assertEqual(step["env"]["RUN_SCOPE"],
                         "${{ inputs.deferred_shards && 'deferred' || (inputs.selective_base && !inputs.full_ci) && 'selective' || 'full' }}")
        self.assertIn('supersede_trailing_runs.py "${RUN_SCOPE}"', step["run"])



class PrGateDeferralTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        spec = importlib.util.spec_from_file_location("pr_gate_deferrals", ROOT / "scripts/ci/pr_gate_deferrals.py")
        cls.deferrals = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.deferrals)

    def test_reads_the_cap_pr_gate_runs_with(self):
        cap = workflow("pr-gate.yml")["env"]["AFFECTED_SHARDS_CAP"]
        self.assertEqual(self.deferrals.pr_gate_cap(), int(cap))

    def test_union_keeps_each_merges_deferrals_once_in_order(self):
        owed = {"a": ["Shard 2", "Shard 1"], "b": [], "c": ["Shard 1", "Shard 3"]}
        self.assertEqual(self.deferrals.union_of_deferrals(["a", "b", "c"], owed.__getitem__),
                         ["Shard 2", "Shard 1", "Shard 3"])

    def test_a_push_without_a_known_previous_head_covers_its_head_only(self):
        self.assertEqual(self.deferrals.pushed_merges(self.deferrals.NULL_SHA, "head"), ["head"])

    def test_router_failure_fails_the_step_instead_of_owing_nothing(self):
        with patch.object(self.deferrals, "git"), \
                patch.object(self.deferrals, "pr_gate_cap", return_value=6), \
                patch.object(self.deferrals.subprocess, "run", side_effect=subprocess.CalledProcessError(1, "router")):
            with self.assertRaises(subprocess.CalledProcessError):
                self.deferrals.router_deferrals("head")


if __name__ == "__main__":
    unittest.main()
