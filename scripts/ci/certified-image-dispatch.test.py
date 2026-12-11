#!/usr/bin/env python3
"""Offline tests for certified-image-dispatch.py and its workflow wiring."""

from __future__ import annotations

import datetime as dt
import importlib.util
import subprocess
import sys
import unittest
from pathlib import Path
from unittest import mock

import yaml

SCRIPT = Path(__file__).with_name("certified-image-dispatch.py")
SPEC = importlib.util.spec_from_file_location("certified_image_dispatch", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

ROOT = Path(__file__).resolve().parents[2]
SHA = "a" * 40


def nightly(run_id: int, **fields) -> dict:
    return {"id": run_id, "status": "completed", "conclusion": "success",
            "html_url": f"https://example.invalid/runs/{run_id}", **fields}


MORNING = dt.datetime(2026, 11, 15, 7, 0, tzinfo=dt.timezone.utc)


def decide(runs: list[dict], imaged: set[int] = frozenset(), now: dt.datetime = MORNING) -> tuple[bool, str]:
    return MODULE.decide(SHA, runs, lambda run: run["id"] in imaged, now)


class DecideTests(unittest.TestCase):
    def test_refuses_a_build_that_would_reach_the_quiet_window(self):
        for hour, minute in ((10, 45), (12, 30)):
            dispatch, reason = decide([], now=MORNING.replace(hour=hour, minute=minute))
            self.assertFalse(dispatch)
            self.assertIn("quiet window", reason)
        self.assertTrue(decide([], now=MORNING.replace(hour=10, minute=15))[0])

    def test_dispatches_when_no_nightly_run_imaged_the_sha(self):
        dispatch, reason = decide([])
        self.assertTrue(dispatch)
        self.assertIn("no Nightly Container Build run has imaged", reason)

    def test_successful_run_with_evidence_skips(self):
        dispatch, reason = decide([nightly(5)], imaged={5})
        self.assertFalse(dispatch)
        self.assertIn("already imaged", reason)

    def test_successful_hand_off_without_evidence_does_not_count(self):
        # A trunk run at this head that redirected to an older certified sha also succeeds.
        self.assertTrue(decide([nightly(5)])[0])

    def test_failed_run_does_not_count(self):
        self.assertTrue(decide([nightly(6, conclusion="failure")], imaged={6})[0])

    def test_active_run_skips_so_the_hand_off_does_not_collide(self):
        for status in ("queued", "in_progress", "pending"):
            dispatch, reason = decide([nightly(7, status=status, conclusion=None)])
            self.assertFalse(dispatch, status)
            self.assertIn(status, reason)

    def test_branch_proof_runs_at_the_sha_do_not_block_the_dispatch(self):
        own = {"full_name": "o/r"}
        runs = [nightly(1, status="in_progress", conclusion=None, head_branch="feature/x", head_repository=own),
                nightly(2, head_branch="trunk", head_repository=own),
                nightly(3, head_branch="nightly-candidate-aaaaaaa", head_repository=own),
                nightly(4, head_branch="trunk", head_repository={"full_name": "fork/r"})]
        listed = MODULE.nightly_runs_at("o/r", SHA, lambda path: {"workflow_runs": runs})
        self.assertEqual([run["id"] for run in listed], [2, 3])

    def test_evidence_check_reads_the_quickstart_artifact(self):
        listings = {"repos/o/r/actions/runs/9/artifacts?name=honua-compose-quickstart-aaaaaaa": {
            "artifacts": [{"name": "honua-compose-quickstart-aaaaaaa", "expired": False}]}}
        check = MODULE.run_has_evidence("o/r", SHA, lambda path: listings.get(path, {"artifacts": []}))
        self.assertTrue(check({"id": 9}))
        self.assertFalse(check({"id": 10}))

    def test_expired_evidence_does_not_count(self):
        check = MODULE.run_has_evidence("o/r", SHA, lambda path: {
            "artifacts": [{"name": "honua-compose-quickstart-aaaaaaa", "expired": True}]})
        self.assertFalse(check({"id": 9}))


class DispatchTests(unittest.TestCase):
    def test_dispatches_ecs_only_on_trunk_for_the_certified_sha(self):
        with mock.patch.object(MODULE.gh_api, "gh_api", return_value=subprocess.CompletedProcess(
                [], 0, "https://example.invalid/runs/11\n", "")) as post:
            url = MODULE.dispatch("o/r", SHA)
        args = post.call_args.args[0]
        self.assertEqual(url, "https://example.invalid/runs/11")
        self.assertIn("repos/o/r/actions/workflows/nightly-container-build.yml/dispatches", args)
        for field in ("ref=trunk", f"inputs[candidate_sha]={SHA}", "inputs[ecs_only]=true"):
            self.assertIn(field, args)

    def test_refused_dispatch_raises(self):
        with mock.patch.object(MODULE.gh_api, "gh_api",
                               return_value=subprocess.CompletedProcess([], 1, "", "HTTP 422")):
            with self.assertRaises(MODULE.DispatchError):
                MODULE.dispatch("o/r", SHA)

    def test_rejects_a_short_sha(self):
        self.assertEqual(MODULE.main(["--sha", "abc1234"]), 2)


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        text = (ROOT / ".github/workflows/certified-image-dispatch.yml").read_text(encoding="utf-8")
        self.workflow = yaml.load(text, Loader=yaml.BaseLoader)
        self.job = self.workflow["jobs"]["dispatch"]

    def test_runs_after_ci_completes(self):
        self.assertEqual(self.workflow["on"]["workflow_run"], {"workflows": ["CI"], "types": ["completed"]})

    def test_only_successful_full_trunk_runs_from_this_repository_dispatch(self):
        condition = self.job["if"]
        for clause in ("github.event.workflow_run.conclusion == 'success'",
                       "github.event.workflow_run.head_branch == 'trunk'",
                       "github.event.workflow_run.head_repository.full_name == github.repository",
                       "startsWith(github.event.workflow_run.display_title, 'CI full')",
                       "startsWith(github.event.workflow_run.display_title, 'CI routed ')"):
            self.assertIn(clause, condition)
        self.assertNotIn("CI affected", condition)

    def test_least_privilege(self):
        self.assertEqual(self.workflow["permissions"], {})
        self.assertEqual(self.job["permissions"], {"actions": "write", "contents": "read"})

    def test_nightly_keeps_the_06_utc_build_and_requires_certification(self):
        nightly = (ROOT / ".github/workflows/nightly-container-build.yml").read_text(encoding="utf-8")
        parsed = yaml.load(nightly, Loader=yaml.BaseLoader)
        self.assertEqual(parsed["on"]["schedule"], [{"cron": "0 6 * * *"}])
        self.assertIn("select-certified-nightly-sha.py", nightly)
        self.assertIn("--sha \"${REQUESTED_SHA:-}\"", nightly)
        self.assertEqual(parsed["concurrency"]["cancel-in-progress"],
                         "${{ !startsWith(github.ref, 'refs/tags/nightly-candidate-') && !inputs.ecs_only }}")


if __name__ == "__main__":
    unittest.main()
