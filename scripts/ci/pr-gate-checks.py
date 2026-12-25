#!/usr/bin/env python3
"""Run the PR Gate's format, architecture source and governance checks on the local change.

The commands come from the workflow and its composite actions. This file only
says in which order the steps run. The vendor-term and clean-code checks, which
have their own workflows, come first and can run apart from the rest.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from pr_gate_definition import (
    BUILD, CHECKS, CONTRACTS, DOCS_ONLY, FAST_SELECTION, FORMAT, FORMAT_SCOPE, LOCAL_GROUPS, RESTORE, ROOT, TESTS,
    UNCONDITIONAL, GateDefinition, load_script, test_groups)
from pr_gate_steps import Command, MergeView, StepRunner
from pr_lints import LINTS

TEST_PROJECT = re.compile(r'dotnet test (\S+\.csproj)')


class PrePrRun:
    """Orders the checks: select, build once, then test side by side."""

    def __init__(self, runner, feedback_arguments):
        self.runner = runner
        self.root = runner.definition.root
        self.feedback_arguments = feedback_arguments
        self.groups = []
        self.formats = False
        self.feedback_plan = {}
        self.pending = []

    def plan_affected_tests(self):
        if self.feedback_arguments is None:
            return {'projects': []}
        return json.loads(subprocess.check_output(
            [sys.executable, 'scripts/ci/local-test-feedback.py', 'plan', *self.feedback_arguments],
            cwd=self.root, text=True))

    def select(self):
        context = self.runner.context
        self.feedback_plan = self.plan_affected_tests()
        if not self.runner.run(DOCS_ONLY):
            return False
        if context['steps.docs-only.outputs.docs_only'] == 'true':
            return True
        if not self.runner.run(FAST_SELECTION) or not self.runner.run(FORMAT_SCOPE):
            return False
        self.groups = [group for group in LOCAL_GROUPS
                       if context[f'steps.fast-selection.outputs.{group}'] != 'false']
        self.formats = context['steps.format-scope.outputs.mode'] != 'skip'
        return True

    def selected(self, keys):
        groups = {key: test_groups(self.runner.definition.steps[key]) for key in keys}
        return [key for key in keys if groups[key] is None or groups[key].intersection(self.groups)]

    def projects(self):
        commands = [self.runner.definition.steps[key]['run'] for key in self.selected(TESTS)]
        return sorted({*self.feedback_plan['projects'],
                       *(project for command in commands for project in TEST_PROJECT.findall(command))})

    def configure_build(self, projects):
        selection = self.runner.workspace / 'pre-pr.slnf'
        selection.write_text(json.dumps(
            {'solution': {'path': str(self.root / 'Honua.sln'), 'projects': projects}}))
        self.runner.context |= {'steps.producer-scope.outputs.mode': 'test-roots',
                                'steps.producer-scope.outputs.filter': str(selection)}
        self.runner.definition.inputs['lean-gate'] |= {
            'run-format': str(self.formats).lower(), 'trx-prefix': 'pre-pr'}

    def run_affected_tests(self):
        plan = self.runner.workspace / 'feedback-plan.json'
        plan.write_text(json.dumps(self.feedback_plan))
        return self.runner.execute(
            'Affected tests',
            Command([sys.executable, 'scripts/ci/local-test-feedback.py', 'run', '--built-plan', str(plan)],
                    dict(os.environ)))

    def start(self, pool, *call):
        self.pending.append(pool.submit(*call))

    def build_and_test(self, pool):
        projects = self.projects()
        self.configure_build(projects)
        if not (projects or self.formats) or not self.runner.run(RESTORE):
            return
        if self.formats:
            self.start(pool, self.runner.run, FORMAT)
        if not projects or not self.runner.run(BUILD):
            return
        for key in self.selected(TESTS):
            self.start(pool, self.runner.run, key)
        if self.feedback_plan['projects']:
            self.start(pool, self.run_affected_tests)

    def lint(self, _pool):
        return all([lint(self.runner).run() for lint in LINTS])

    def gate(self, pool):
        for key in UNCONDITIONAL:
            self.start(pool, self.runner.run, key)
        if self.select():
            for key in filter(self.runner.has_shell, self.selected(CONTRACTS)):
                self.start(pool, self.runner.run, key)
            self.build_and_test(pool)
        for check in self.pending:
            check.result()
        return not self.runner.failures

    def run(self, *stages):
        """Runs the stages in turn; one that fails is the last."""
        workers = load_script('local-test-feedback').test_parallelism(self.runner.environment)
        with ThreadPoolExecutor(max_workers=workers) as pool:
            try:
                all(stage(pool) for stage in stages)
            except BaseException:
                self.runner.cancel()
                raise
        return self.runner.failures


def interrupt(*_):
    raise KeyboardInterrupt


def parse_arguments():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('operation', choices=['plan', 'run', 'lint'], help='lint: only the checks that need no build')
    parser.add_argument('--base', default='origin/trunk')
    parser.add_argument('--integration', action='store_true', help='Include affected integration shards')
    parser.add_argument('--ci-only', action='store_true', help='Leave the unit tests to the PR Gate')
    parser.add_argument('--skip-lint', action='store_true', help='The lint operation already ran for this change')
    return parser.parse_args()


def print_plan(feedback_arguments):
    labels = [*(lint.NAME for lint in LINTS), *(label for _, label in CHECKS)]
    print('Checks for this change:', *(f'  {label}' for label in labels), sep='\n', file=sys.stderr)
    if feedback_arguments is None:
        return 0
    return subprocess.run([sys.executable, 'scripts/ci/local-test-feedback.py', 'plan', *feedback_arguments],
                          cwd=ROOT, check=False).returncode


def main():
    args = parse_arguments()
    feedback_arguments = (None if args.ci_only
                          else ['--base', args.base] + ([] if args.integration else ['--unit-only']))
    if args.operation == 'plan':
        return print_plan(feedback_arguments)
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, interrupt)
    with tempfile.TemporaryDirectory(prefix='honua-pre-pr-') as directory:
        workspace = Path(directory)
        runner = StepRunner(GateDefinition(ROOT), MergeView(ROOT, args.base, workspace), workspace)
        run = PrePrRun(runner, feedback_arguments)
        stages = [run.lint] if args.operation == 'lint' else [run.lint, run.gate]
        if args.skip_lint:
            stages.remove(run.lint)
            for lint in LINTS:
                runner.leave_out(lint.NAME, '--skip-lint')
        failures = run.run(*stages)
    if runner.not_run:
        print('Not run, left to GitHub: ' + ', '.join(runner.not_run))
    print('Failed: ' + ', '.join(failures) if failures else 'Every check that ran for this change passed.')
    return 1 if failures else 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except (ValueError, OSError, KeyError, subprocess.CalledProcessError) as error:
        sys.exit(f'The checks could not run: {error!r}')
    except KeyboardInterrupt:
        sys.exit(130)
