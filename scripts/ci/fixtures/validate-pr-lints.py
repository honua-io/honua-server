#!/usr/bin/env python3
"""The vendor-term and clean-code stages of the local pre-PR check, with stand-ins for the pinned tools."""
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import Mock, patch

from pr_gate_repository import ROOT, RepositoryFixture
from pr_gate_steps import MergeView, StepRunner
import pr_lints


class LintTestCase(RepositoryFixture, unittest.TestCase):
    def setUp(self):
        super().setUp()
        self.write('artifacts/.gitignore', '*')
        self.write(self.LINT.WORKFLOW, (ROOT / self.LINT.WORKFLOW).read_text())
        self.commit()
        self.base = self.git('rev-parse', 'HEAD')
        self.lock = self.scratch / 'lint.lock'
        self.runs = 0
        self.output = []
        for replacement in (patch.object(pr_lints, 'LINT_LOCK', self.lock),
                            patch('builtins.print', lambda *text, **_: self.output.append(' '.join(map(str, text))))):
            replacement.start()
            self.addCleanup(replacement.stop)

    def install(self, lint):
        """Stands in for the fetch of the pinned revision."""
        target = lint.tools / lint.source[2]
        target.parent.mkdir(parents=True)
        target.write_text(self.PINNED_WORKFLOW)

    def stage(self, fetch=None):
        """Returns the runner after the check; `passed` says whether the run may go on."""
        workspace = Path(tempfile.mkdtemp(dir=self.scratch))
        runner = StepRunner(Mock(root=self.root), MergeView(self.root, self.base, workspace), workspace)
        with patch.object(self.LINT, 'fetch', lambda lint: (fetch or self.install)(lint)):
            runner.passed = self.LINT(runner).run()
        runs = workspace / f'{self.LINT.JOB}-tools/runs'
        self.runs += len(runs.read_text().splitlines()) if runs.exists() else 0
        return runner


class VendorTermsTests(LintTestCase):
    """The real check with a stand-in for the pinned tool, which refuses the word `avoidable`."""

    LINT = pr_lints.VendorTerms
    PINNED_WORKFLOW = """jobs:
  vendor-terms:
    steps:
      - run: exit 9
      - id: lint
        run: |
          echo run >> "$TOOLS/runs"
          test "$REPO_NAME" = honua-server
          ! git -C target grep --untracked -n avoidable -- '*.cs'
"""

    def test_new_term_stops_the_run(self):
        self.write('source.cs', 'an avoidable word')
        self.commit()
        runner = self.stage()
        self.assertEqual((runner.passed, runner.failures, self.runs), (False, [self.LINT.NAME], 1))

    def test_clean_commit_passes_and_is_not_checked_again(self):
        for _ in range(2):
            runner = self.stage()
            self.assertEqual((runner.passed, runner.failures), (True, []))
        self.assertEqual(self.runs, 1)
        self.assertIn('Check passed earlier for this commit: Vendor terms', self.output)
        self.write('source.cs', 'an avoidable word')
        self.assertEqual(self.stage().failures, [self.LINT.NAME])
        self.write('source.cs', 'changed')
        self.commit()
        self.stage()
        self.assertEqual(self.runs, 3)
        self.assertEqual(self.git('status', '--porcelain'), '')

    def test_unavailable_tool_fails_and_is_named(self):
        def unreachable(_):
            raise subprocess.CalledProcessError(128, 'git fetch', stderr=b'fatal: no route to the server\n')
        runner = self.stage(fetch=unreachable)
        self.assertEqual((runner.passed, runner.not_run, runner.failures), (False, [], [self.LINT.NAME]))
        self.assertRegex(self.output[-1], r'its tool honua-io/\S+@[0-9a-f]{12} cannot be fetched: fatal: no route')
        self.assertFalse(any('passed' in line for line in self.output), self.output)

    def test_different_tool_and_rule_revisions_fail(self):
        workflow = (self.root / self.LINT.WORKFLOW).read_text()
        self.write(self.LINT.WORKFLOW, re.sub('tools_ref: .*', 'tools_ref: ' + 40 * 'a', workflow))
        runner = self.stage()
        self.assertEqual((runner.not_run, runner.failures, self.runs), ([], [self.LINT.NAME], 0))
        self.assertRegex(self.output[-1], f'uses names commit [0-9a-f]{{40}} and tools_ref names {40 * "a"}')

    def hold_lock(self):
        holder = subprocess.Popen(
            [sys.executable, '-c', 'import fcntl, sys; lock = open(sys.argv[1], "w"); fcntl.flock(lock, 2); '
             'print("held", flush=True); sys.stdin.read()', str(self.lock)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        self.addCleanup(holder.stdout.close)
        self.assertEqual(holder.stdout.readline(), 'held\n')
        return holder

    def test_lint_runs_once_without_the_lock_after_the_longest_wait(self):
        holder = self.hold_lock()
        self.addCleanup(holder.communicate)
        with patch.object(pr_lints, 'LINT_LOCK_SECONDS', 0.2):
            self.assertEqual((self.stage().failures, self.runs), ([], 1))
            self.assertIn('Vendor terms: running without the lock after 0.2 s', self.output)
            self.write('source.cs', 'an avoidable word')
            self.assertEqual((self.stage().failures, self.runs), ([self.LINT.NAME], 2))

    def test_lint_waits_for_the_lock_and_then_runs(self):
        holder = self.hold_lock()
        run = threading.Thread(target=self.stage)
        run.start()
        waiting = f'{self.LINT.NAME}: waiting for another check on this machine'
        deadline = time.monotonic() + 30
        while waiting not in self.output and time.monotonic() < deadline:
            time.sleep(0.02)
        self.assertFalse(any('Check passed' in line for line in self.output))
        holder.communicate()
        run.join()
        self.assertEqual(self.runs, 1)
        self.assertLess(self.output.index(waiting),
                        next(i for i, line in enumerate(self.output) if line.startswith('Check passed: Vendor terms')))

    def test_lint_runs_without_file_locks(self):
        with patch.object(pr_lints, 'fcntl', None):
            self.assertEqual(self.stage().failures, [])
        self.assertEqual(self.runs, 1)
        self.assertTrue(any('running without the lock' in line for line in self.output))

    def test_pass_recorded_while_waiting_is_reused(self):
        def passed_meanwhile(lint):
            lint.receipt().write_text(lint.subject())
        self.assertEqual(self.stage(fetch=passed_meanwhile).failures, [])
        self.assertEqual(self.runs, 0)


class CleanCodeTests(LintTestCase):
    """A stand-in with the layout of the pinned workflow, which refuses the word `untidy` in added lines."""

    LINT = pr_lints.CleanCode
    PINNED_WORKFLOW = """on:
  workflow_call:
    inputs:
      exclude: {type: string, default: ""}
      xml-docs: {type: string, default: forbid}
jobs:
  check:
    steps:
      - run: echo "TMPDIR=${RUNNER_TEMP}" >> "${GITHUB_ENV}"
      - uses: actions/checkout@0000 # v4
        with: {fetch-depth: 2}
      - uses: actions/checkout@0000 # v4
        with: {path: .clean-code-tool}
      - run: .clean-code-tool/install.sh "$RUNNER_TEMP/linters" >> "$GITHUB_PATH"
      - env:
          PR_BODY: ${{ github.event.pull_request.body }}
          OPTIONS: ${{ inputs.xml-docs }}:${{ inputs.exclude }}
        run: linter "$OPTIONS" "$PR_BODY" HEAD^1 HEAD
"""
    INSTALLER = """#!/bin/bash
set -e
mkdir "$1"; cd "$(dirname "$0")"; cp linter "$1/linter"; pwd > "$1/tools"; echo "$1"
"""
    LINTER = """#!/bin/bash
echo "$1" >> "$(cat "$(dirname "$0")/tools")/runs"
[[ "$2" == *quality-exception:* ]] || ! git diff "$3" "$4" | grep '^+.*untidy'
"""

    def install(self, lint):
        super().install(lint)
        for name, text in (('install.sh', self.INSTALLER), ('linter', self.LINTER)):
            (lint.tools / name).write_text(text)
            (lint.tools / name).chmod(0o755)

    def test_finding_in_an_added_line_fails(self):
        self.write('source.cs', 'untidy')
        self.commit()
        runner = self.stage()
        self.assertEqual((runner.passed, runner.failures, self.runs), (False, ['Clean code'], 1))
        self.assertEqual(self.stage().failures, ['Clean code'])

    def test_clean_change_passes_once_per_commit(self):
        self.write('source.cs', 'untidy')
        self.commit()
        self.base = self.git('rev-parse', 'HEAD')
        self.write('other.cs', 'tidy')
        self.commit()
        for _ in range(2):
            runner = self.stage()
            self.assertEqual((runner.passed, runner.failures, runner.not_run, self.runs), (True, [], [], 1))
        self.assertIn('Check passed earlier for this commit: Clean code', self.output)
        self.write('other.cs', 'untidy')
        self.assertEqual(self.stage().failures, ['Clean code'])
        self.assertEqual(self.git('diff', '--name-only'), 'other.cs')

    def test_missing_tool_fails(self):
        def unreachable(_):
            raise subprocess.CalledProcessError(128, 'git fetch')

        def without_linter(lint):
            self.install(lint)
            (lint.tools / 'linter').unlink()

        def without_installer(lint):
            self.install(lint)
            (lint.tools / 'install.sh').unlink()
        for fetch in (unreachable, without_linter, without_installer):
            with self.subTest(fetch=fetch.__name__):
                runner = self.stage(fetch=fetch)
                self.assertEqual((runner.passed, runner.failures, runner.not_run), (False, ['Clean code'], []))
        self.assertIn('its linters cannot be installed', self.output[-1])
        self.assertFalse(any('passed' in line for line in self.output), self.output)

    def test_action_without_a_local_counterpart_fails(self):
        with patch.object(self, 'PINNED_WORKFLOW', self.PINNED_WORKFLOW.replace('actions/checkout@0000 # v4', 'other/x@1', 1)):
            self.assertEqual(self.stage().failures, ['Clean code'])

    def test_options_come_from_the_workflows(self):
        options = []

        def record(lint):
            self.install(lint)
            options.append(lint.tools / 'runs')
        self.stage(fetch=record)
        caller = self.root / self.LINT.WORKFLOW
        caller.write_text(caller.read_text() + '    with:\n      exclude: generated/**\n')
        self.stage(fetch=record)
        self.assertEqual([path.read_text() for path in options], ['forbid:\n', 'forbid:generated/**\n'])

    def test_pull_request_text_can_hold_an_exception(self):
        self.write('source.cs', 'untidy')
        self.commit()
        body = self.scratch / 'body.md'
        body.write_text('quality-exception: generated table')
        with patch.dict(pr_lints.os.environ, {pr_lints.PR_BODY_VARIABLE: str(body)}):
            self.assertEqual(self.stage().failures, [])
        self.assertEqual(self.stage().failures, ['Clean code'])


class RepositoryWorkflowTests(unittest.TestCase):
    def test_each_check_reads_the_commit_that_its_workflow_calls(self):
        for lint in pr_lints.PINNED_LINTS:
            with self.subTest(lint=lint.NAME), tempfile.TemporaryDirectory() as directory:
                workflow = (ROOT / lint.WORKFLOW).read_text()
                pinned = re.search(r'uses: honua-io/\S+@([0-9a-f]{40})', workflow)[1]
                for revision in (pinned, 40 * '0'):
                    target = Path(directory) / lint.WORKFLOW
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_text(workflow.replace(pinned, revision))
                    runner = Mock(workspace=Path(directory), environment={}, view=Mock(environment={}))
                    runner.definition.root = Path(directory)
                    self.assertEqual(lint(runner).source[3], revision)


class QuickChecksTests(RepositoryFixture, unittest.TestCase):
    def setUp(self):
        super().setUp()
        self.write('artifacts/.gitignore', '*')
        for workflow in pr_lints.QUICK_WORKFLOWS:
            self.write(workflow, (ROOT / workflow).read_text())
        self.commit()
        self.base = self.git('rev-parse', 'HEAD')
        self.output = []
        replacement = patch('builtins.print', lambda *text, **_: self.output.append(' '.join(map(str, text))))
        replacement.start()
        self.addCleanup(replacement.stop)

    def make_runner(self):
        workspace = Path(tempfile.mkdtemp(dir=self.scratch))
        return StepRunner(Mock(root=self.root), MergeView(self.root, self.base, workspace), workspace)

    def test_surface_vocabulary_uses_workflow_commands_and_leaves_tree_clean(self):
        self.write('scripts/ci/check-surface-vocabulary.test.py',
                   'import subprocess, tempfile\n'
                   'd = tempfile.mkdtemp()\n'
                   'subprocess.run(["git", "init", "-q", d], check=True)\n'
                   'open(d + "/f.txt", "w").write("ok")\n'
                   'subprocess.run(["git", "add", "f.txt"], cwd=d, check=True)\n')
        self.write('scripts/ci/check-surface-vocabulary.py',
                   'import os, sys\nprint("base=" + sys.argv[2])\nsys.exit(0 if os.environ.get("FAIL_VOCAB") != "1" else 1)\n')
        self.write('scripts/ci/check-competitor-terms.test.py', 'print("ok")\n')
        self.write('scripts/ci/check-competitor-terms.py', 'print("ok")\n')
        self.commit()
        self.base = self.git('rev-parse', 'HEAD')
        self.write('README.md', 'dirty')
        status_before = self.git('status', '--porcelain')
        runner = self.make_runner()
        self.assertTrue(pr_lints.SurfaceVocabulary(runner).run())
        self.assertEqual((runner.failures, runner.not_run), ([], []))
        self.assertEqual(self.git('status', '--porcelain'), status_before)
        with patch.dict(runner.environment, {'FAIL_VOCAB': '1'}):
            self.assertFalse(pr_lints.SurfaceVocabulary(runner).run())
        self.assertEqual(runner.failures, ['Surface vocabulary'])

    def test_migration_numbers_reports_not_run_when_trunk_cannot_be_fetched(self):
        runner = self.make_runner()
        self.assertTrue(pr_lints.MigrationNumbers(runner).run())
        self.assertEqual(runner.not_run, ['Migration numbers'])
        self.assertEqual(runner.failures, [])

    def test_migration_numbers_fetches_trunk_into_private_view_only(self):
        origin = self.scratch / 'origin.git'
        subprocess.run(['git', 'init', '--bare', '-b', 'trunk', str(origin)], check=True, capture_output=True)
        self.write('scripts/ci/check-migration-numbers.test.py',
                   'import subprocess, tempfile\n'
                   'd = tempfile.mkdtemp()\n'
                   'subprocess.run(["git", "init", "-q", d], check=True)\n'
                   'open(d + "/f.txt", "w").write("ok")\n'
                   'subprocess.run(["git", "add", "f.txt"], cwd=d, check=True)\n')
        self.write('scripts/ci/check-migration-numbers.py',
                   'import sys\nsys.exit(1 if "FAIL_MIGRATION" in open("flag").read() else 0)\n')
        self.write('flag', 'ok')
        self.commit()
        self.base = self.git('rev-parse', 'HEAD')
        self.git('remote', 'add', 'origin', str(origin))
        self.git('push', 'origin', 'HEAD:refs/heads/trunk')
        status_before = self.git('status', '--porcelain')
        runner = self.make_runner()
        self.assertTrue(pr_lints.MigrationNumbers(runner).run())
        self.assertEqual((runner.failures, runner.not_run), ([], []))
        self.assertEqual(self.git('status', '--porcelain'), status_before)
        self.write('flag', 'FAIL_MIGRATION')
        runner_fail = self.make_runner()
        self.assertFalse(pr_lints.MigrationNumbers(runner_fail).run())
        self.assertEqual(runner_fail.failures, ['Migration numbers'])

    def test_openapi_contracts_skips_unrelated_changes_and_notes_github_approval_on_break(self):
        self.write('README.md', 'docs only')
        runner = self.make_runner()
        self.assertTrue(pr_lints.OpenApiContracts(runner).run())
        self.assertTrue(any('Check skipped (no matching files): OpenAPI contracts' in line for line in self.output))
        self.assertEqual((runner.failures, runner.not_run), ([], []))

        self.write('tests/python/unit/test_openapi_breaking_change_policy.py',
                   'import unittest\nclass T(unittest.TestCase):\n def test_ok(self): pass\n')
        self.write('scripts/ci/openapi-breaking-change-policy.py',
                   'import os\nwith open(os.environ["GITHUB_OUTPUT"], "a") as f:\n'
                   ' f.write("allow=false\\nsource=local\\n")\n')
        self.write('scripts/ci/validate-openapi-contracts.sh',
                   '#!/usr/bin/env bash\n'
                   'echo "allow=$OPENAPI_ALLOW_BREAKING_CHANGES"\n'
                   'echo "breaking change detected"\nexit 1\n')
        (self.root / 'scripts/ci/validate-openapi-contracts.sh').chmod(0o755)
        self.write('docs/developer/api-specs/admin-api.json', '{}')
        self.commit()
        runner_break = self.make_runner()
        self.assertFalse(pr_lints.OpenApiContracts(runner_break).run())
        self.assertEqual(runner_break.failures, ['OpenAPI contracts'])
        self.assertTrue(any('read only on GitHub' in line for line in self.output), self.output)


if __name__ == '__main__':
    unittest.main()
