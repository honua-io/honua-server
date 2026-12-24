# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the pin drift report, with local git repositories in place of the real ones."""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
import io
import os
from contextlib import redirect_stdout
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

import pin_drift  # noqa: E402
from check_results import repository_suite  # noqa: E402
from pin_drift import SuiteHistory, drift_problems, pins_in  # noqa: E402

NOW = datetime(2030, 3, 15, 12, tzinfo=timezone.utc)
ACTION = "honua-io/honua-server/.github/actions/sdk-conformance"


class Repository:
    def __init__(self, directory: Path):
        self.directory = directory
        directory.mkdir()
        self.git("init", "--quiet", "--initial-branch", "trunk")

    def git(self, *arguments, moment=NOW):
        identity = {f"GIT_{role}_{name}": value for role in ("AUTHOR", "COMMITTER") for name, value in (
            ("NAME", "Test"), ("EMAIL", "test@example.test"), ("DATE", moment.isoformat()))}
        return subprocess.run(
            ["git", "-C", self.directory, *arguments], check=True, capture_output=True, text=True, env={**os.environ, **identity}).stdout.strip()

    def commit(self, path, text, age=timedelta()):
        """Commit one file, as if that happened so long ago, and return the commit."""
        target = self.directory / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text, encoding="utf-8")
        self.git("add", ".")
        self.git("commit", "--quiet", "--message", path, moment=NOW - age)
        return self.git("rev-parse", "HEAD")


class PinDriftTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.server = Repository(self.directory / "server")
        self.first = self.server.commit("tests/sdk-conformance/list", "1", timedelta(days=60))
        self.history = SuiteHistory(self.server.directory, NOW, timedelta(days=14))

    def problem(self, *pins):
        return self.history.problem_with(set(pins))

    def test_an_old_pin_that_lacks_no_change_is_current(self):
        self.server.commit("src/other", "1", timedelta(days=40))
        self.assertIsNone(self.problem(self.first))

    def test_a_pin_with_the_same_files_as_the_branch_is_current(self):
        self.server.commit("tests/sdk-conformance/list", "2", timedelta(days=40))
        self.server.commit("tests/sdk-conformance/list", "1", timedelta(days=30))
        self.assertIsNone(self.problem(self.first))

    def test_a_pin_is_reported_once_the_first_change_it_lacks_is_older_than_the_limit(self):
        self.server.commit("tests/sdk-conformance/list", "2", timedelta(days=14))
        self.assertIsNone(self.problem(self.first))
        self.server.commit("tests/sdk-conformance/list", "3", timedelta(days=1))
        later = SuiteHistory(self.server.directory, NOW + timedelta(seconds=1), timedelta(days=14))
        self.assertRegex(later.problem_with({self.first}), "lacks 2 suite changes, the first of them 14 days old")

    def test_a_change_to_the_action_counts(self):
        self.server.commit(".github/actions/sdk-conformance/action.yml", "1", timedelta(days=20))
        self.assertIn("20 days old", self.problem(self.first))

    def test_a_change_counts_from_the_day_it_was_merged(self):
        self.server.git("switch", "--quiet", "--create", "topic")
        inside_topic = self.server.commit("tests/sdk-conformance/list", "2", timedelta(days=30))
        self.server.git("switch", "--quiet", "trunk")
        self.server.git("merge", "--quiet", "--no-ff", "--no-edit", "topic", moment=NOW - timedelta(days=3))
        self.assertIsNone(self.problem(self.first))
        self.assertIn("not on the default branch", self.problem(inside_topic))
        later = SuiteHistory(self.server.directory, NOW + timedelta(days=12), timedelta(days=14))
        self.assertIn("15 days old", later.problem_with({self.first}))

    def test_a_pin_must_be_one_commit_of_the_default_branch(self):
        self.assertIn("does not use the suite", self.problem())
        self.assertIn("several versions", self.problem(self.first, "a" * 40))
        self.assertIn("not on the default branch", self.problem("a" * 40))
        for reference in ("trunk", self.first[:12], self.first + "0"):
            with self.subTest(reference):
                self.assertIn("not a full commit id", self.problem(reference))

    def test_pins_are_read_from_every_workflow_and_action(self):
        workflow = (f"steps:\n  - uses: {ACTION}@one\n  - name: check\n    uses: '{ACTION}/verify@two' # note\n"
                    f"  # - uses: {ACTION}@commented\n  - uses: honua-io/honua-server/.github/actions/other@three\n")
        consumer = Repository(self.directory / "consumer")
        consumer.commit(".github/workflows/ci.yml", workflow)
        consumer.commit(".github/actions/run/action.yaml", f"runs:\n  steps:\n    - uses: \"{ACTION}/nightly-gate@four\"\n")
        consumer.commit("docs/example.yml", f"- uses: {ACTION}@five\n")
        self.assertEqual(pins_in(consumer.directory), {"one", "two", "four"})

    def test_a_pin_left_behind_is_reported_by_repository(self):
        latest = self.server.commit("tests/sdk-conformance/list", "2", timedelta(days=30))
        urls = {"org/missing": str(self.directory / "missing")}
        for name, pin in (("behind", self.first), ("current", latest)):
            consumer = Repository(self.directory / name)
            consumer.commit(".github/workflows/ci.yml", f"- uses: {ACTION}@{pin}\n")
            urls[f"org/{name}"] = consumer.directory.as_uri()
        missing, behind = drift_problems(self.history, urls)
        self.assertRegex(missing, "^org/missing cannot be read: git clone failed")
        self.assertRegex(behind, "^org/behind pins .* 30 days old")

    def run_command(self, suite, drift=()):
        output = io.StringIO()
        with mock.patch.object(sys, "argv", ["pin_drift.py"]), redirect_stdout(output), mock.patch.multiple(
                pin_drift, repository_suite=lambda: suite, drift_problems=mock.DEFAULT) as replaced:
            replaced["drift_problems"].return_value = drift
            status = pin_drift.main()
        history, urls = replaced["drift_problems"].call_args.args
        self.assertEqual((history.root, history.longest_lag), (SUITE_DIR.parents[1], timedelta(days=14)))
        self.assertEqual(len(urls), 4)
        return status, output.getvalue()

    def test_the_command_fails_on_a_drifted_pin_and_on_a_wrong_required_count(self):
        suite = repository_suite()
        self.assertEqual(self.run_command(suite)[0], 0)
        self.assertEqual(self.run_command(suite, ["org/behind pins"]), (1, "::error::org/behind pins\n4 SDK repositories: 1 problems\n"))
        shorter = suite._replace(scenarios={**suite.scenarios, "scenarios": suite.scenarios["scenarios"][1:]})
        status, output = self.run_command(shorter)
        self.assertEqual(status, 1)
        self.assertEqual(output.count("but the scenario list gives"), 4)

    def test_the_file_runs_as_a_program(self):
        shown = subprocess.run([sys.executable, SUITE_DIR / "pin_drift.py", "--help"], capture_output=True, text=True, timeout=60)
        self.assertEqual(shown.returncode, 0, shown.stderr)
        self.assertIn("--max-lag-days", shown.stdout)


if __name__ == "__main__":
    unittest.main()
