#!/usr/bin/env python3
"""Offline tests for serving-smoke-verdict.py."""

from __future__ import annotations

import importlib.util
import sys
import unittest
from pathlib import Path
from unittest import mock

SCRIPT = Path(__file__).with_name("serving-smoke-verdict.py")
SPEC = importlib.util.spec_from_file_location("serving_smoke_verdict", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)


def smoke(run_id: int, status: str = "completed", conclusion: str | None = "success"):
    return {"id": run_id, "name": MODULE.CHECK_NAME, "status": status, "conclusion": conclusion,
            "app": {"slug": "github-actions"}, "html_url": f"https://example.test/runs/{run_id}"}


class NewestSmokeRunTests(unittest.TestCase):
    def test_a_rerun_replaces_the_first_attempt(self):
        runs = [smoke(1, conclusion="failure"), smoke(2)]
        self.assertEqual(MODULE.newest_smoke_run(runs)["id"], 2)

    def test_a_check_run_from_another_app_is_ignored(self):
        self.assertIsNone(MODULE.newest_smoke_run([{**smoke(5), "app": {"slug": "some-app"}}]))

    def test_other_check_names_are_ignored(self):
        other = {**smoke(3), "name": "PR Gate"}
        self.assertIsNone(MODULE.newest_smoke_run([other]))


class JudgeTests(unittest.TestCase):
    def test_success_passes(self):
        self.assertEqual(MODULE.judge(smoke(1), 0)[:2], (True, True))

    def test_every_other_conclusion_fails(self):
        for conclusion in ("failure", "cancelled", "timed_out", "skipped", "neutral", "action_required"):
            with self.subTest(conclusion=conclusion):
                self.assertEqual(MODULE.judge(smoke(1, conclusion=conclusion), 0)[:2], (True, False))

    def test_a_running_smoke_keeps_waiting(self):
        self.assertFalse(MODULE.judge(smoke(1, status="in_progress", conclusion=None), 0).done)

    def test_a_missing_smoke_waits_out_the_grace_then_fails(self):
        self.assertFalse(MODULE.judge(None, MODULE.START_GRACE_SECONDS - 1).done)
        verdict = MODULE.judge(None, MODULE.START_GRACE_SECONDS)
        self.assertEqual(verdict[:2], (True, False))
        self.assertIn("never started", verdict.message)


class FetchRetryTests(unittest.TestCase):
    def test_transient_failures_are_retried(self):
        error = MODULE.urllib.error.HTTPError("u", 502, "bad gateway", {}, None)
        answers = [error, MODULE.urllib.error.URLError("reset"), [smoke(1)]]

        def respond(*_):
            answer = answers.pop(0)
            if isinstance(answer, Exception):
                raise answer
            return answer
        with mock.patch.object(MODULE, "request_check_runs", side_effect=respond), mock.patch.object(MODULE.time, "sleep"):
            self.assertEqual(MODULE.fetch_check_runs("o/r", "s", "t")[0]["id"], 1)

    def test_a_permanent_error_is_raised_at_once(self):
        error = MODULE.urllib.error.HTTPError("u", 404, "missing", {}, None)
        with mock.patch.object(MODULE, "request_check_runs", side_effect=error) as request, \
                mock.patch.object(MODULE.time, "sleep"), self.assertRaises(MODULE.urllib.error.HTTPError):
            MODULE.fetch_check_runs("o/r", "s", "t")
        self.assertEqual(request.call_count, 1)


class AwaitVerdictTests(unittest.TestCase):
    def test_waits_for_completion_then_reports_the_conclusion(self):
        answers = iter([[smoke(1, status="queued", conclusion=None)], [smoke(1, conclusion="failure")]])
        with mock.patch.object(MODULE.time, "sleep"):
            verdict = MODULE.await_verdict(lambda: next(answers), 600, 1)
        self.assertEqual(verdict[:2], (True, False))
        self.assertIn("concluded failure", verdict.message)

    def test_times_out_as_a_failure(self):
        with mock.patch.object(MODULE.time, "sleep"):
            verdict = MODULE.await_verdict(lambda: [smoke(1, status="in_progress", conclusion=None)], 0, 1)
        self.assertEqual(verdict[:2], (True, False))
        self.assertIn("timed out", verdict.message)


if __name__ == "__main__":
    unittest.main()
