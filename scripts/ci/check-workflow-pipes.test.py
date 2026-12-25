#!/usr/bin/env python3
"""Tests for check-workflow-pipes.py, and for the GeoParquet evidence step it protects."""

import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[2]
CHECKER = Path(__file__).with_name("check-workflow-pipes.py")
SPEC = importlib.util.spec_from_file_location("check_workflow_pipes", CHECKER)
pipes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(pipes)

RUNNER_SHELLS = {None: ["bash", "-e"], "bash": ["bash", "--noprofile", "--norc", "-eo", "pipefail"]}


def workflow(run, **step):
    return {"jobs": {"check": {"runs-on": "ubuntu-latest", "steps": [{"name": "Check", "run": run, **step}]}}}


class UnguardedPipeTests(unittest.TestCase):
    def assert_refused(self, definition):
        self.assertEqual([("check", "Check")], list(pipes.unguarded_steps(definition)))

    def assert_accepted(self, definition):
        self.assertEqual([], list(pipes.unguarded_steps(definition)))

    def test_a_pipe_in_the_default_shell_is_refused(self):
        for run in ("verify | tee log", "verify \\\n  | tee log", "verify |& tee log",
                    'count="$(verify | wc -l)"', "if verify | grep -q ok; then echo ok; fi",
                    "verify | tee log || true", "verify <<'EOF' | tee log\ntext\nEOF", "x=$((1<<4))\nverify | tee log",
                    "cat <<'END-X'\ntext\nEND-X\nverify | tee log",
                    '{\n  echo "body<<EOF"\n  cat body\n  echo "EOF"\n} >> "$GITHUB_OUTPUT"\nverify | tee log'):
            with self.subTest(run=run):
                self.assert_refused(workflow(run))

    def test_a_shell_with_pipefail_is_accepted(self):
        self.assert_accepted(workflow("verify | tee log", shell="bash"))
        self.assert_accepted(workflow("verify | tee log", shell="bash -eo pipefail {0}"))
        for level in ("workflow", "job"):
            definition = workflow("verify | tee log")
            (definition if level == "workflow" else definition["jobs"]["check"])["defaults"] = {"run": {"shell": "bash"}}
            with self.subTest(level=level):
                self.assert_accepted(definition)

    def test_an_explicit_shell_without_pipefail_is_refused(self):
        self.assert_refused(workflow("verify | tee log", shell="bash -e {0}"))
        self.assert_refused(workflow("verify | tee log", shell="sh"))
        self.assert_refused(workflow("verify | tee log", shell="/bin/bash -e {0}"))

    def test_pipefail_protects_only_the_pipes_after_it(self):
        for guard in ("set -o pipefail", "set -euo pipefail", "set -e -o pipefail", "set -o errexit -o pipefail"):
            with self.subTest(guard=guard):
                self.assert_accepted(workflow(f"{guard}\nverify | tee log"))
        self.assert_refused(workflow("verify | tee log\nset -o pipefail"))
        self.assert_refused(workflow("# set -o pipefail\nverify | tee log"))

    def test_a_bar_that_is_not_a_pipe_is_accepted(self):
        for run in ("verify || exit 1", "jq '.a | .b' file", "dotnet test --filter 'A|B'", "echo ok # a | b",
                    '[[ "$x" =~ ^(a|b)$ ]]', 'case "$x" in\n  a|b) echo ok ;;\nesac', "python3 - <<'PY'\nx = 1 | 2\nPY",
                    "echo '${{ a || b }}'", "echo text >| file"):
            with self.subTest(run=run):
                self.assert_accepted(workflow(run))

    def test_a_composite_action_step_is_checked(self):
        step = {"name": "Check", "run": "verify | tee log", "shell": "sh"}
        self.assertEqual([("action", "Check")], list(pipes.unguarded_steps({"runs": {"steps": [step]}})))

    def test_the_command_names_the_step_and_fails(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root) / ".github/workflows"
            directory.mkdir(parents=True)
            (directory / "fixture.yml").write_text(yaml.safe_dump(workflow("verify | tee log")))
            result = subprocess.run(["python3", str(CHECKER), root], capture_output=True, text=True)
        self.assertEqual(1, result.returncode)
        self.assertIn("fixture.yml: check: Check", result.stdout)


class GeoParquetEvidenceStepTests(unittest.TestCase):
    def test_the_step_is_red_when_the_verifier_fails(self):
        definition = yaml.safe_load((ROOT / ".github/workflows/geoparquet-interop.yml").read_text())
        steps = [step for job in definition["jobs"].values() for step in job["steps"]]
        [step] = [step for step in steps if "verify-geoparquet-export-interop.py" in step.get("run", "")]
        for verifier_exit in (0, 3):
            with self.subTest(verifier_exit=verifier_exit), tempfile.TemporaryDirectory() as directory:
                verifier = Path(directory) / "bin/python3"
                verifier.parent.mkdir()
                verifier.write_text(f"#!/bin/sh\necho verified\nexit {verifier_exit}\n")
                verifier.chmod(0o755)
                (Path(directory) / "artifacts/test-results").mkdir(parents=True)
                result = subprocess.run([*RUNNER_SHELLS[step.get("shell")], "-c", step["run"]], cwd=directory,
                                        env={**os.environ, "PATH": f"{verifier.parent}:{os.environ['PATH']}"},
                                        capture_output=True, text=True)
                self.assertEqual("verified\n", result.stdout)
                self.assertEqual(verifier_exit, result.returncode)


if __name__ == "__main__":
    unittest.main()
