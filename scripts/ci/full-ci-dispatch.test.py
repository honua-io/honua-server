#!/usr/bin/env python3
"""Offline tests for full-ci-dispatch.py and its workflow wiring."""

from __future__ import annotations

import datetime as dt
import importlib.util
import json
import sys
import subprocess
import unittest
from pathlib import Path
from unittest import mock
from urllib.parse import parse_qsl

import yaml

SCRIPT = Path(__file__).with_name("full-ci-dispatch.py")
SPEC = importlib.util.spec_from_file_location("full_ci_dispatch", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

ROOT = Path(__file__).resolve().parents[2]
HEAD = "a" * 40
OLD = "b" * 40


def at(text: str) -> dt.datetime:
    return dt.datetime.fromisoformat(text + "+00:00")


RUN_DEFAULTS = dict(event="schedule", display_title="CI full ", status="completed",
                    conclusion="failure", head_sha=OLD, head_branch="trunk")


def run(run_id: int, created: str, **fields) -> dict:
    return {**RUN_DEFAULTS, "id": run_id, "created_at": created + "Z", **fields}


def decide(moment: str, runs: list[dict]) -> tuple[bool, str]:
    return MODULE.decide(MODULE.Snapshot(at(moment), runs, HEAD))


class DecideTests(unittest.TestCase):
    def test_dispatches_after_a_merge_when_trunk_head_has_no_full_run(self):
        runs = [run(1, "2026-11-15T01:05:40", conclusion="success")]
        dispatch, reason = decide("2026-11-15T18:10:00", runs)
        self.assertTrue(dispatch)
        self.assertIn("no full result", reason)

    def test_dispatches_when_the_full_run_budget_ends_before_the_quiet_window(self):
        for moment in ("2026-11-15T00:00:00", "2026-11-15T10:15:00", "2026-11-15T10:30:00",
                       "2026-11-15T13:15:00", "2026-11-15T20:00:00", "2027-07-15T04:30:00"):
            self.assertTrue(decide(moment, [])[0], moment)

    def test_refuses_a_full_run_that_would_spill_into_the_quiet_window(self):
        for moment in ("2026-11-15T10:30:01", "2026-11-15T10:45:00", "2026-11-15T11:59:59"):
            dispatch, reason = decide(moment, [])
            self.assertFalse(dispatch, moment)
            self.assertIn("quiet window", reason)

    def test_never_starts_a_full_run_inside_the_quiet_window(self):
        for moment in ("2026-11-15T12:00:00", "2026-11-15T12:40:00", "2026-11-15T13:14:59"):
            dispatch, reason = decide(moment, [])
            self.assertFalse(dispatch, moment)
            self.assertIn("quiet window", reason)

    def test_active_full_run_at_trunk_head_blocks_dispatch(self):
        for status in ("queued", "in_progress", "waiting", "pending"):
            runs = [run(7, "2026-11-15T03:00:00", status=status, conclusion=None, head_sha=HEAD)]
            dispatch, reason = decide("2026-11-15T07:00:00", runs)
            self.assertFalse(dispatch, status)
            self.assertIn(status, reason)

    def test_running_full_run_at_an_older_head_queues_one_more(self):
        runs = [run(7, "2026-11-15T03:00:00", status="in_progress", conclusion=None, head_sha=OLD)]
        dispatch, reason = decide("2026-11-15T07:00:00", runs)
        self.assertTrue(dispatch)
        self.assertIn("queues behind full run 7", reason)

    def test_pending_full_run_at_an_older_head_is_replaced_by_the_newest_head(self):
        runs = [run(7, "2026-11-15T03:00:00", status="in_progress", conclusion=None, head_sha="c" * 40),
                run(8, "2026-11-15T04:00:00", status="pending", conclusion=None, head_sha=OLD)]
        self.assertTrue(decide("2026-11-15T07:00:00", runs)[0])

    def test_active_affected_run_does_not_block(self):
        runs = [run(8, "2026-11-15T06:30:00", event="workflow_dispatch", status="in_progress",
                    conclusion=None, head_sha=HEAD, display_title="CI affected affected 98c4e5355c31..b54d93edd04d")]
        self.assertTrue(decide("2026-11-15T07:00:00", runs)[0])

    def test_branch_runs_are_ignored(self):
        runs = [run(9, "2026-11-15T06:30:00", status="in_progress", conclusion=None, head_sha=HEAD,
                    head_branch="train/batch/x")]
        self.assertTrue(decide("2026-11-15T07:00:00", runs)[0])

    def test_trunk_head_with_full_result_is_not_rerun(self):
        runs = [run(10, "2026-11-15T06:05:00", event="workflow_dispatch", conclusion="success", head_sha=HEAD)]
        dispatch, reason = decide("2026-11-15T09:30:00", runs)
        self.assertFalse(dispatch)
        self.assertIn("already has full result", reason)

    def test_failed_full_result_on_head_is_not_rerun(self):
        runs = [run(10, "2026-11-15T06:05:00", event="workflow_dispatch", conclusion="failure", head_sha=HEAD)]
        self.assertFalse(decide("2026-11-15T09:30:00", runs)[0])

    def test_cancelled_full_run_on_head_does_not_count(self):
        runs = [run(11, "2026-11-15T06:05:00", event="workflow_dispatch", conclusion="cancelled", head_sha=HEAD)]
        self.assertTrue(decide("2026-11-15T09:30:00", runs)[0])


class CoalescingTests(unittest.TestCase):
    """A burst of merges starts at most two full runs: the running one and one at the newest head."""

    def test_burst_of_merges_dispatches_once_per_pending_slot(self):
        heads = [f"{index:040x}" for index in range(1, 9)]
        runs = [run(100, "2026-11-15T15:00:00", status="in_progress", conclusion=None, head_sha=OLD)]
        started = {OLD}
        for minute, head in enumerate(heads):
            snapshot = MODULE.Snapshot(at(f"2026-11-15T16:{minute:02d}:00"), runs, head)
            dispatch, _ = MODULE.decide(snapshot)
            if dispatch:
                # GitHub's concurrency group cancels the pending run a newer dispatch replaces.
                for row in runs:
                    if row["status"] == "pending":
                        row.update(status="completed", conclusion="cancelled")
                runs.append(run(200 + minute, f"2026-11-15T16:{minute:02d}:30", status="pending",
                                conclusion=None, head_sha=head, event="workflow_dispatch"))
        pending = [row for row in runs if row["status"] == "pending"]
        self.assertEqual(len(pending), 1)
        self.assertEqual(pending[0]["head_sha"], heads[-1])
        started.update(row["head_sha"] for row in runs if row.get("conclusion") != "cancelled")
        self.assertEqual(len(started), 2)


class CoveredBaseTests(unittest.TestCase):
    def test_newest_earlier_finished_full_run_that_head_contains(self):
        runs = [run(1, "2026-11-14T07:00:00", conclusion="success", head_sha="1" * 40),
                run(2, "2026-11-15T07:00:00", conclusion="failure", head_sha="2" * 40),
                run(3, "2026-11-15T09:00:00", conclusion="cancelled", head_sha="3" * 40),
                run(4, "2026-11-15T10:00:00", conclusion="success", head_sha="4" * 40,
                    display_title="CI affected affected x..y", event="workflow_dispatch"),
                run(5, "2026-11-15T11:00:00", status="in_progress", conclusion=None, head_sha=HEAD)]
        base = MODULE.covered_base(MODULE.finished_full_heads(runs, HEAD, "trunk"), HEAD, lambda base, head: True)
        self.assertEqual(base, "2" * 40)

    def test_runs_off_the_head_history_are_skipped(self):
        runs = [run(1, "2026-11-14T07:00:00", conclusion="success", head_sha="1" * 40),
                run(2, "2026-11-15T07:00:00", conclusion="success", head_sha="2" * 40)]
        heads = MODULE.finished_full_heads(runs, HEAD, "trunk")
        self.assertEqual(heads, ["2" * 40, "1" * 40])
        self.assertEqual(MODULE.covered_base(heads, HEAD, lambda base, head: base == "1" * 40), "1" * 40)
        self.assertEqual(MODULE.covered_base([], HEAD, lambda base, head: True), "")


TEST_ONLY = {"status": "ahead", "files": [{"filename": "tests/python/test_cli.py"},
                                         {"filename": "scripts/ci/gh_api.py"}]}
RUNTIME = {"status": "ahead", "files": [{"filename": "tests/python/test_cli.py"},
                                       {"filename": "src/Honua.Server/Program.cs"}]}


def route(runs: list[dict], comparisons: dict[str, dict]):
    return MODULE.route(MODULE.Snapshot(at("2026-11-15T04:00:00"), runs, HEAD), "trunk",
                        lambda base, head: comparisons.get(base, {"status": "diverged"}))


class RoutingTests(unittest.TestCase):
    def test_scripts_or_tests_since_a_green_full_run_route_and_inherit_it(self):
        runs = [run(7, "2026-11-15T01:00:00", conclusion="success")]
        routing = route(runs, {OLD: TEST_ONLY})
        self.assertEqual(routing, MODULE.Routing(OLD, 7, HEAD))
        self.assertEqual(routing.inputs(), {"selective_base": OLD, "inherit_verdict_from": "7",
                                            "merge_train_nonce": f"{OLD[:12]}..{HEAD[:12]}"})

    def test_a_runtime_change_dispatches_the_full_matrix(self):
        self.assertIsNone(route([run(7, "2026-11-15T01:00:00", conclusion="success")], {OLD: RUNTIME}))

    def test_a_red_previous_verdict_is_never_inherited(self):
        older = "c" * 40
        runs = [run(8, "2026-11-15T02:00:00", conclusion="failure"),
                run(7, "2026-11-15T01:00:00", conclusion="success", head_sha=older)]
        self.assertIsNone(route(runs, {OLD: TEST_ONLY, older: TEST_ONLY}))

    def test_runs_off_the_head_history_cancelled_or_affected_are_not_inherited(self):
        older = "c" * 40
        runs = [run(9, "2026-11-15T03:00:00", conclusion="success", head_sha="d" * 40),
                run(8, "2026-11-15T02:30:00", conclusion="cancelled"),
                run(6, "2026-11-15T02:00:00", conclusion="success", display_title="CI affected x..y",
                    event="workflow_dispatch"),
                run(7, "2026-11-15T01:00:00", conclusion="success", head_sha=older)]
        self.assertEqual(route(runs, {OLD: TEST_ONLY, older: TEST_ONLY}), MODULE.Routing(older, 7, HEAD))

    def test_a_success_superseded_by_a_cancelled_run_at_the_same_head_is_not_inherited(self):
        runs = [run(8, "2026-11-15T02:00:00", conclusion="cancelled"),
                run(7, "2026-11-15T01:00:00", conclusion="success")]
        self.assertIsNone(route(runs, {OLD: TEST_ONLY}))

    def test_a_routed_run_can_be_inherited(self):
        runs = [run(7, "2026-11-15T01:00:00", conclusion="success", event="workflow_dispatch",
                    display_title=f"CI routed {OLD[:12]}..{HEAD[:12]}")]
        self.assertEqual(route(runs, {OLD: TEST_ONLY}), MODULE.Routing(OLD, 7, HEAD))

    def test_no_finished_full_run_dispatches_the_full_matrix(self):
        self.assertIsNone(route([], {}))

    def test_routed_dispatch_posts_the_routing_inputs(self):
        with mock.patch.object(MODULE.gh_api, "gh_api",
                               return_value=subprocess.CompletedProcess([], 0, "", "")) as post:
            MODULE.dispatch_once(MODULE.Target("honua-io/honua-server", "ci.yml", "trunk"),
                                 MODULE.Routing(OLD, 7, HEAD))
        body = json.loads(post.call_args.args[1])
        self.assertEqual(body["inputs"]["inherit_verdict_from"], "7")
        self.assertNotIn("full_ci", body["inputs"])

    def test_unreadable_routing_evidence_falls_back_to_the_full_matrix(self):
        target = MODULE.Target("honua-io/honua-server", "ci.yml", "trunk")
        with mock.patch.object(MODULE, "gh_json", side_effect=MODULE.DispatchError("HTTP 502")), \
                mock.patch("sys.stderr"):
            self.assertIsNone(MODULE.routing_for(target, HEAD))

    def test_an_active_routed_run_at_head_blocks_another_dispatch(self):
        runs = [run(5, "2026-11-15T18:00:00", head_sha=HEAD, status="in_progress", conclusion=None,
                    event="workflow_dispatch", display_title="CI routed x..y")]
        self.assertFalse(decide("2026-11-15T18:10:00", runs)[0])


class RunHistoryTests(unittest.TestCase):
    """Filtered, fully paged listings, so selective traffic cannot hide a full run."""

    TARGET = MODULE.Target("honua-io/honua-server", "ci.yml", "trunk")

    def fetcher(self, listings: dict[str, list[dict]]):
        requested = []

        def fetch(path: str) -> dict:
            requested.append(path)
            base, _, query = path.partition("?")
            params = dict(parse_qsl(query))
            page, size = int(params.pop("page")), int(params.pop("per_page"))
            self.assertEqual(base, "repos/honua-io/honua-server/actions/workflows/ci.yml/runs")
            self.assertEqual(params.pop("branch"), "trunk")
            (name, value), = params.items()
            rows = listings.get(f"{name}={value}", [])
            return {"total_count": len(rows), "workflow_runs": rows[(page - 1) * size:page * size]}

        return fetch, requested

    def affected(self, first_id: int, count: int, **fields) -> list[dict]:
        return [run(first_id + index, "2026-11-15T07:00:00", event="workflow_dispatch",
                    display_title="CI affected x..y", **fields) for index in range(count)]

    def test_active_full_run_behind_a_page_of_affected_runs_blocks_dispatch(self):
        full = run(1, "2026-11-15T03:00:00", status="in_progress", conclusion=None, head_sha=HEAD)
        fetch, _ = self.fetcher({"status=in_progress": self.affected(100, 150, status="in_progress",
                                                                     conclusion=None) + [full]})
        runs = MODULE.RunHistory(fetch, self.TARGET).collect(HEAD)
        self.assertIn(1, {row["id"] for row in runs})
        dispatch, reason = MODULE.decide(MODULE.Snapshot(at("2026-11-15T08:00:00"), runs, HEAD))
        self.assertFalse(dispatch)
        self.assertIn("full run 1 at trunk head", reason)

    def test_head_results_are_read_across_pages(self):
        at_head = self.affected(400, 101, head_sha=HEAD) + [
            run(4, "2026-11-14T06:05:00", conclusion="success", head_sha=HEAD)]
        fetch, requested = self.fetcher({f"head_sha={HEAD}": at_head})
        ids = {row["id"] for row in MODULE.RunHistory(fetch, self.TARGET).collect(HEAD)}
        self.assertIn(4, ids)
        for status in MODULE.ACTIVE_STATUSES:
            self.assertTrue(any(f"status={status}&" in path for path in requested), status)

    def test_covered_base_lookback_reads_created_runs(self):
        fetch, requested = self.fetcher({"created=>=2026-11-12T00:00:00Z": [
            run(4, "2026-11-14T06:05:00", conclusion="success")]})
        rows = MODULE.RunHistory(fetch, self.TARGET).since(at("2026-11-12T00:00:00"))
        self.assertEqual([row["id"] for row in rows], [4])

    def test_truncated_listing_refuses_to_decide(self):
        calls = 0

        def fetch(path: str) -> dict:
            nonlocal calls
            calls += 1
            return {"total_count": 5, "workflow_runs": []}

        with mock.patch.object(MODULE.gh_api.time, "sleep") as sleep:
            with self.assertRaisesRegex(MODULE.DispatchError, "truncated"):
                MODULE.RunHistory(fetch, self.TARGET, retry_delays=(1, 2)).collect(HEAD)
        self.assertEqual(calls, 3)
        self.assertEqual([call.args[0] for call in sleep.call_args_list], [1, 2])

    def test_transient_total_count_mismatch_retries_and_succeeds(self):
        attempts = 0
        active = run(55, "2026-11-15T06:10:00", status="in_progress", conclusion=None)

        def fetch(path: str) -> dict:
            nonlocal attempts
            if "status=in_progress&" in path:
                attempts += 1
                if attempts == 1:
                    return {"total_count": 2, "workflow_runs": [active]}
                return {"total_count": 1, "workflow_runs": [active]}
            return {"total_count": 0, "workflow_runs": []}

        with mock.patch.object(MODULE.gh_api.time, "sleep") as sleep:
            rows = MODULE.RunHistory(fetch, self.TARGET, retry_delays=(1, 2)).collect(HEAD)
        self.assertEqual([row["id"] for row in rows], [55])
        self.assertEqual(attempts, 2)
        sleep.assert_called_once_with(1)

    def test_malformed_listing_fails_without_retry(self):
        calls = 0

        def fetch(path: str) -> dict:
            nonlocal calls
            calls += 1
            return {"total_count": 1}

        with mock.patch.object(MODULE.gh_api.time, "sleep") as sleep:
            with self.assertRaisesRegex(MODULE.DispatchError, "has no workflow_runs list"):
                MODULE.RunHistory(fetch, self.TARGET, retry_delays=(1, 2)).collect(HEAD)
        self.assertEqual(calls, 1)
        sleep.assert_not_called()


class GetJsonTests(unittest.TestCase):
    """The shared retrying GET in gh_api.py."""

    def results(self, *outcomes: tuple[int, str, str]):
        return [subprocess.CompletedProcess([], code, out, err) for code, out, err in outcomes]

    def get(self, *outcomes: tuple[int, str, str], delays=(1, 2)):
        with mock.patch.object(MODULE.gh_api.subprocess, "run", side_effect=self.results(*outcomes)) as run, \
                mock.patch.object(MODULE.gh_api.time, "sleep") as sleep:
            try:
                return MODULE.gh_api.get_json("repos/x", MODULE.DispatchError, delays), run, sleep
            except MODULE.DispatchError as exc:
                return exc, run, sleep

    def test_retries_transient_failure_then_returns_json(self):
        value, run, sleep = self.get((1, "", "HTTP 502"), (0, '{"sha": "a"}', ""))
        self.assertEqual(value, {"sha": "a"})
        self.assertEqual(run.call_count, 2)
        sleep.assert_called_once_with(1)

    def test_404_and_422_fail_without_retry(self):
        for status in ("HTTP 404", "HTTP 422"):
            value, run, sleep = self.get((1, "", f"gh: Not Found ({status})"))
            self.assertIsInstance(value, MODULE.DispatchError)
            self.assertEqual(run.call_count, 1)
            sleep.assert_not_called()

    def test_persistent_failure_and_non_json_raise(self):
        value, run, _ = self.get((1, "", "HTTP 502"), (1, "", "HTTP 502"), (1, "", "HTTP 502"))
        self.assertIn("failed", str(value))
        self.assertEqual(run.call_count, 3)
        value, _, _ = self.get((0, "not json", ""))
        self.assertIn("non-JSON", str(value))

    def test_no_delays_means_a_single_attempt(self):
        value, run, _ = self.get((1, "", "HTTP 502"), delays=())
        self.assertIsInstance(value, MODULE.DispatchError)
        self.assertEqual(run.call_count, 1)


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        text = (ROOT / ".github/workflows/full-ci-dispatch.yml").read_text()
        self.workflow = yaml.load(text, Loader=yaml.BaseLoader)

    def test_triggers_on_trunk_push(self):
        on = self.workflow["on"]
        self.assertEqual(on["push"]["branches"], ["trunk"])
        self.assertNotIn("schedule", on)
        self.assertIn("workflow_dispatch", on)

    def test_pushes_are_debounced_before_the_decision(self):
        steps = self.workflow["jobs"]["dispatch"]["steps"]
        names = [step.get("name", "") for step in steps]
        debounce = steps[names.index("Debounce trunk pushes")]
        self.assertEqual(debounce["if"], "github.event_name == 'push'")
        self.assertRegex(debounce["run"], r"^sleep \d+$")
        self.assertLess(names.index("Debounce trunk pushes"),
                        next(index for index, step in enumerate(steps) if "full-ci-dispatch.py " in step.get("run", "")))

    def test_full_runs_share_one_uncancelled_trunk_concurrency_group(self):
        ci = yaml.load((ROOT / ".github/workflows/ci.yml").read_text(), Loader=yaml.BaseLoader)
        self.assertEqual(ci["concurrency"]["group"],
                         "ci-${{ github.event.pull_request.number || github.ref }}"
                         "${{ inputs.inherit_verdict_from && '-routed' || inputs.deferred_shards && format('-deferred-{0}', inputs.merge_train_nonce) || inputs.selective_base && '-affected' || '' }}")
        self.assertEqual(ci["concurrency"]["cancel-in-progress"], "${{ github.ref != 'refs/heads/trunk' }}")
        # The 13:23 UTC run catches up merges held by the 12:00-13:15 UTC quiet window.
        self.assertEqual(ci["on"]["schedule"], [{"cron": "23 7 * * *"}, {"cron": "23 13 * * *"}])

    def test_runs_serialized_with_least_privilege(self):
        self.assertEqual(self.workflow["permissions"], {})
        self.assertEqual(self.workflow["concurrency"]["cancel-in-progress"], "false")
        job = self.workflow["jobs"]["dispatch"]
        self.assertEqual(job["permissions"], {"actions": "write", "contents": "read"})
        self.assertIn("vars.HONUA_FULL_CI_DISPATCH != 'off'", job["if"])
        self.assertIn("github.repository == 'honua-io/honua-server'", job["if"])

    def test_dispatches_the_full_run_without_selective_inputs(self):
        steps = self.workflow["jobs"]["dispatch"]["steps"]
        script = next(step["run"] for step in steps if "full-ci-dispatch.py " in step.get("run", ""))
        self.assertNotIn("selective_base", script)
        with mock.patch.object(MODULE.gh_api, "gh_api",
                               return_value=subprocess.CompletedProcess([], 0, "", "")) as post:
            MODULE.dispatch_once(MODULE.Target("honua-io/honua-server", "ci.yml", "trunk"))
        body = json.loads(post.call_args.args[1])
        self.assertEqual(body, {"ref": "trunk", "inputs": {"full_ci": "true"}})
        self.assertIn("python3 scripts/ci/full-ci-dispatch.test.py", "".join(step.get("run", "") for step in steps))

    def test_sparse_checkout_carries_the_shared_gh_api_module(self):
        checkout = self.workflow["jobs"]["dispatch"]["steps"][0]["with"]["sparse-checkout"].split()
        self.assertIn("scripts/ci/gh_api.py", checkout)
        self.assertIn("scripts/ci/routed_certification.py", checkout)

    def test_full_title_prefix_matches_ci_run_name(self):
        ci = (ROOT / ".github/workflows/ci.yml").read_text()
        self.assertIn("&& 'full ' ||", ci.splitlines()[1])
        self.assertIn("inputs.inherit_verdict_from && 'routed ' ||", ci.splitlines()[1])
        self.assertTrue(ci.splitlines()[1].startswith('run-name: "CI '))


if __name__ == "__main__":
    unittest.main()
