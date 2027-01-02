#!/usr/bin/env python3
"""Tests for check-server-test-skips.py."""
import importlib.util
from pathlib import Path
import tempfile
import unittest

import yaml

SCRIPT = Path(__file__).with_name("check-server-test-skips.py")
SPEC = importlib.util.spec_from_file_location("check_server_test_skips", SCRIPT)
check = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(check)

SERVER_TEST = {"runs-on": "ubuntu-latest", "env": {"HONUA_BASE_URL": "https://candidate.example"}, "steps": [{"run": "test"}]}
TOOL_CHECK = {"runs-on": "ubuntu-latest", "steps": [{"run": "python3 -m unittest"}]}


def found(triggers, **jobs):
    with tempfile.TemporaryDirectory() as root:
        directory = Path(root) / ".github/workflows"
        directory.mkdir(parents=True)
        (directory / "example.yml").write_text(yaml.safe_dump({"on": triggers, "jobs": jobs}))
        return check.violations(Path(root))


class ServerTestSkipTests(unittest.TestCase):
    def test_repository_workflows_pass(self):
        self.assertEqual(check.violations(check.ROOT), [])

    def test_server_test_that_runs_only_on_dispatch_is_refused_for_a_push(self):
        lines = found(["push", "workflow_dispatch"], tool=TOOL_CHECK,
                      server={**SERVER_TEST, "if": "github.event_name == 'workflow_dispatch'"})
        self.assertEqual(len(lines), 1)
        self.assertIn("a push run can end green without its server test (server)", lines[0])

    def test_schedule_whose_target_is_not_configured_is_refused(self):
        lines = found(["schedule"],
                      notice={**TOOL_CHECK, "if": "github.event_name == 'schedule' && vars.TARGET_URL == ''"},
                      server={**SERVER_TEST, "if": "github.event_name == 'workflow_dispatch' || (github.event_name == 'schedule' && vars.TARGET_URL != '')"})
        self.assertEqual(len(lines), 1)
        self.assertIn("only notice can run", lines[0])

    def test_server_test_skipped_for_a_missing_input_is_refused(self):
        self.assertEqual(len(found(["push"], tool=TOOL_CHECK, server={**SERVER_TEST, "if": "inputs.server_image != ''"})), 1)

    def test_server_test_that_needs_a_skipped_job_is_refused(self):
        gate = {**TOOL_CHECK, "if": "github.event_name == 'workflow_dispatch'"}
        server = {**SERVER_TEST, "needs": "build"}
        build = {**TOOL_CHECK, "needs": ["gate"]}
        self.assertEqual(len(found(["push"], tool=TOOL_CHECK, gate=gate, build=build, server=server)), 1)
        self.assertEqual(found(["push"], tool=TOOL_CHECK, gate=gate, build=build,
                               server={**server, "if": "${{ !cancelled() }}"}), [])

    def test_server_test_that_can_run_is_accepted(self):
        for condition in ("github.event_name != 'pull_request' || !github.event.pull_request.draft",
                          "${{ !cancelled() && needs.plan.outputs.count != '0' }}",
                          "needs.plan.outputs.run && fromJson(needs.plan.outputs.plan).light[0]",
                          "always() && github.ref == 'refs/heads/trunk'"):
            with self.subTest(condition=condition):
                self.assertEqual(found(["push", "schedule"], tool=TOOL_CHECK, server={**SERVER_TEST, "if": condition}), [])

    def test_attended_events_and_tool_only_workflows_are_accepted(self):
        skipped = {**SERVER_TEST, "if": "github.event_name == 'workflow_dispatch'"}
        self.assertEqual(found(["pull_request", "workflow_dispatch"], tool=TOOL_CHECK, server=skipped), [])
        self.assertEqual(found(["push"], tool=TOOL_CHECK), [])

    def test_run_in_which_every_job_is_skipped_is_not_green(self):
        self.assertEqual(found(["push"], server={**SERVER_TEST, "if": "github.event_name == 'workflow_dispatch'"}), [])

    def test_unreadable_condition_is_an_error(self):
        for condition in ("github.event_name ==", "a b", "(github.ref"):
            with self.subTest(condition=condition), self.assertRaises(ValueError):
                found(["push"], server={**SERVER_TEST, "if": condition})


if __name__ == "__main__":
    unittest.main()
