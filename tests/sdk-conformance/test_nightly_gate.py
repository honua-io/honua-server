# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the nightly gate, against a local stand-in for the workflow runs API."""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
import unittest
from urllib.parse import parse_qsl, urlsplit

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from nightly_gate import nightly_problem  # noqa: E402

NOW = datetime.now(timezone.utc)
REPOSITORY, BRANCH, HEAD = "org/sdk", "trunk", "a" * 40


def nightly(conclusion="success", age=timedelta(hours=1), repository=REPOSITORY):
    """A run of the nightly workflow; one without a conclusion is still running."""
    return {"status": "completed" if conclusion else "in_progress", "conclusion": conclusion, "run_attempt": 1,
            "created_at": (NOW - age).isoformat(), "html_url": f"https://example.test/{conclusion}",
            "head_repository": repository and {"full_name": repository}}


def rerun(conclusion):
    return {**nightly(conclusion), "run_attempt": 2}


class NightlyProblemTests(unittest.TestCase):
    def test_only_a_recent_success_is_no_problem(self):
        longest_age = timedelta(days=3)
        self.assertIsNone(nightly_problem([nightly(age=longest_age), nightly("failure")], NOW, longest_age))
        self.assertIn("no finished nightly run", nightly_problem([], NOW, longest_age))
        self.assertIn("ended with failure", nightly_problem([nightly("failure"), nightly()], NOW, longest_age))
        self.assertIn("more than 3 days old", nightly_problem([nightly(age=longest_age + timedelta(seconds=1))], NOW, longest_age))


class RunsApi(BaseHTTPRequestHandler):
    def do_GET(self):
        address = urlsplit(self.path)
        self.server.requests.append((address.path, self.headers["Authorization"]))
        query = dict(parse_qsl(address.query))
        runs = self.server.runs["head" if query.get("head_sha") == HEAD else "branch" if query.get("branch") == BRANCH else "other"]
        body = json.dumps({"workflow_runs": [run for run in runs if query.get("status", run["status"]) == run["status"]]}).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


class NightlyGateCommandTests(unittest.TestCase):
    def setUp(self):
        self.api = ThreadingHTTPServer(("127.0.0.1", 0), RunsApi)
        self.api.requests, self.api.runs = [], {"head": [], "branch": [], "other": []}
        threading.Thread(target=self.api.serve_forever, daemon=True).start()
        self.addCleanup(self.api.server_close)
        self.addCleanup(self.api.shutdown)

    def gate(self, on_branch=(), on_head=(), head=HEAD):
        branch, on_head_commit = ([run if isinstance(run, dict) else nightly(*run) for run in runs] for runs in (on_branch, on_head))
        self.api.runs.update(branch=branch, head=on_head_commit)
        return subprocess.run(
            [sys.executable, SUITE_DIR / "nightly_gate.py", "--repository", REPOSITORY, "--workflow", "nightly.yml",
             "--branch", BRANCH, "--head-sha", head], capture_output=True, text=True,
            env={**os.environ, "GH_TOKEN": "token", "GITHUB_API_URL": f"http://127.0.0.1:{self.api.server_port}"})

    def test_a_nightly_failure_blocks_the_next_pull_request(self):
        blocked = self.gate([("failure",), ("success", timedelta(days=1))])
        self.assertEqual(blocked.returncode, 1, blocked.stderr)
        self.assertIn("::error::Nightly conformance: the last nightly run ended with failure", blocked.stdout)
        passed = self.gate([("success",), ("failure", timedelta(days=1))])
        self.assertEqual((passed.returncode, passed.stdout), (0, "The last nightly run succeeded\n"))
        self.assertEqual(self.gate().returncode, 1)
        for days, status in ((2, 0), (3, 1)):
            self.assertEqual(self.gate([("success", timedelta(days=days, minutes=1))]).returncode, status)

    def test_the_newest_run_with_a_verdict_decides_whatever_the_order_of_the_reply(self):
        self.assertEqual(self.gate([("success", timedelta(days=1)), ("failure",)]).returncode, 1)
        for passed_over in ("skipped", None):
            self.assertEqual(self.gate([(passed_over,), ("failure", timedelta(days=1))]).returncode, 1)
            self.assertEqual(self.gate([(passed_over,), ("success", timedelta(days=1))]).returncode, 0)

    def test_a_nightly_run_stopped_at_its_time_limit_blocks(self):
        blocked = self.gate([("cancelled",), ("success", timedelta(days=1))])
        self.assertEqual(blocked.returncode, 1, blocked.stderr)
        self.assertIn("the last nightly run ended with cancelled", blocked.stdout)

    def test_a_nightly_run_that_is_run_again_blocks_until_it_succeeds(self):
        blocked = self.gate([rerun(None), ("success", timedelta(days=1))])
        self.assertEqual(blocked.returncode, 1, blocked.stderr)
        self.assertIn("the last nightly run is being run again", blocked.stdout)
        self.assertEqual(self.gate([rerun("success"), ("failure", timedelta(days=1))]).returncode, 0)

    def test_a_success_on_the_pull_request_itself_opens_the_gate(self):
        self.assertEqual(self.gate([("failure",)], on_head=[("success",)]).returncode, 0)
        for on_head in ([("failure",)], [("failure",), ("success", timedelta(hours=2))], [("success", timedelta(days=4))]):
            self.assertEqual(self.gate([("failure",)], on_head=on_head).returncode, 1)

    def test_the_head_commit_is_a_full_commit_id(self):
        for head in ("", HEAD[:12]):
            self.assertEqual(self.gate([("success",)], head=head).returncode, 2)

    def test_a_run_of_another_repository_never_counts(self):
        foreign = ("success", timedelta(), "fork/sdk")
        self.assertEqual(self.gate([foreign]).returncode, 1)
        self.assertEqual(self.gate([("failure", timedelta(), None), ("success",)]).returncode, 0)
        self.assertEqual(self.gate([foreign, ("failure",)], on_head=[foreign]).returncode, 1)

    def test_the_request_names_the_workflow_and_carries_the_token(self):
        self.gate()
        self.assertEqual(set(self.api.requests), {("/repos/org/sdk/actions/workflows/nightly.yml/runs", "Bearer token")})


if __name__ == "__main__":
    unittest.main()
