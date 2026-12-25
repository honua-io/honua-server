#!/usr/bin/env python3
"""Run the PR Gate's format, architecture and governance checks on the local change.

The commands come from the workflow and its composite actions. This file only
says which steps run, in which order, and which steps stay in the PR Gate.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import suppress
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time

import yaml

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = '.github/workflows/pr-gate.yml'
WORKFLOW_SOURCE = 'pr-gate'
MATRIX_SOURCE = 'matrix'
LOCAL_ACTION = './.github/actions/'
EXPRESSION = re.compile(r'\$\{\{\s*(.*?)\s*\}\}')
FAILURE_LINE = re.compile(r'error|\[FAIL\]|^\s*Failed |::error', re.IGNORECASE)
FAILURE_LINES_SHOWN = 40
STOP_SECONDS = 10
INTERRUPTS = (signal.SIGINT, signal.SIGTERM, signal.SIGHUP)
# The lines GitHub puts around a pwsh step, so that its exit code is the step's.
PWSH_STEP = """$ErrorActionPreference = 'stop'
{}
if ((Test-Path -LiteralPath variable:\\LASTEXITCODE)) {{ exit $LASTEXITCODE }}
"""

DOCS_ONLY = (WORKFLOW_SOURCE, 'Classify docs-only diff')
FAST_SELECTION = (WORKFLOW_SOURCE, 'Select affected fast-test groups')
FORMAT_SCOPE = ('format-check', 'Compute gate format scope')
FORMAT = ('format-check', 'Format Check')
RESTORE = ('lean-gate', 'Restore selected build scope')
BUILD = ('lean-gate', 'Build (warnings as errors)')
REGENERATE = ('lean-gate', 'Regenerate projections and report advisory drift')
OPERATION_JOIN = ('lean-gate', 'Validate operation-capability join against fresh catalog')
UNCONDITIONAL = (
    (WORKFLOW_SOURCE, 'Lint workflow syntax and expressions'),
    (WORKFLOW_SOURCE, 'Require every server test class to be claimed by a shard'),
)
CONTRACTS = (
    ('lean-gate', 'Validate lean-gate command contract'),
    ('lean-gate', 'Documentation Command Policy'),
    ('lean-gate', 'OpenAPI <-> EndpointRegistry drift'),
)
TESTS = (
    ('lean-gate', 'Run .NET Tests (Architecture)'),
    ('lean-gate', 'Run .NET Tests (Server Governance/Drift)'),
    ('lean-gate', 'Run .NET Tests (Architecture Source)'),
    ('lean-gate', 'Run .NET Tests (MCP Registry/Taxonomy Drift)'),
)
LOCAL_GROUPS = ('architecture', 'server-governance')
MATRIX_ROWS = tuple((MATRIX_SOURCE, row) for row in ('Format', *LOCAL_GROUPS))
CHECKS = (*MATRIX_ROWS, DOCS_ONLY, FAST_SELECTION, FORMAT_SCOPE, FORMAT, RESTORE, BUILD, REGENERATE,
          OPERATION_JOIN, *UNCONDITIONAL, *CONTRACTS, *TESTS)

ANALYZERS = 'the analyzer partitions stay in the PR Gate'
HOSTED_JOB = 'prepares or admits a hosted job; checks nothing in the change'
ONE_BUILD = 'one local build covers the test roots of every selected group'
FAST_SUITES = ('whole Fast suites take minutes for every change; the affected unit projects run instead, '
               'and none for a change to CI files only, where the selection would be all of them')
# Each entry has its reason and the digest of the commands it excuses, so that a
# check added inside an excused step is noticed. Matrix rows have no command.
DELIBERATE_DIFFERENCES = {
    (MATRIX_SOURCE, 'unit-fast'): (FAST_SUITES, None),
    (MATRIX_SOURCE, 'server-fast'): (FAST_SUITES, None),
    ('lean-gate', 'Run .NET Tests (Server Fast Tier)'): (FAST_SUITES, 'ca5b412e7cbf'),
    ('lean-gate', 'Run .NET Tests (Isolated Unit Fast Tier)'): (FAST_SUITES, '03929c8d3440'),
    (MATRIX_SOURCE, 'Analyzers'): (ANALYZERS, None),
    (MATRIX_SOURCE, 'Analyzers (tests)'): (ANALYZERS, None),
    (MATRIX_SOURCE, 'Analyzers (server tests)'): (ANALYZERS, None),
    ('format-check', 'Compute analyzer build scope'): (ANALYZERS, '20daea72e6ab'),
    ('format-check', 'Partition test analyzer roots'): (ANALYZERS, '1d52b299b6e3'),
    ('format-check', 'Restore analyzer build scope'): (ANALYZERS, 'df95666f4ed4'),
    ('format-check', 'Build with analyzers (warnings as errors)'): (ANALYZERS, '6f9bb676fe22'),
    (WORKFLOW_SOURCE, "Use the job's own temp directory"): (HOSTED_JOB, '1af981228338'),
    (WORKFLOW_SOURCE, 'Await exact-head review'): (HOSTED_JOB, 'e1502236c1a9'),
    (WORKFLOW_SOURCE, 'Revalidate exact-head review before success'): (HOSTED_JOB, '5388866613d4'),
    (WORKFLOW_SOURCE, 'actions/checkout'): (HOSTED_JOB, '728eabd6c513'),
    (WORKFLOW_SOURCE, 'Free disk space'): (HOSTED_JOB, 'a74fa6add455'),
    (WORKFLOW_SOURCE, 'Setup .NET'): (HOSTED_JOB, '05781708ffbd'),
    (WORKFLOW_SOURCE, 'Classify validated generated-only diff'):
        ('only skips checks for the automated generated-file pull request', '23bd407697ca'),
    (WORKFLOW_SOURCE, 'Load validated flaky-test quarantine'):
        ('needs the issue tracker; without it every test counts', '27355b7397e1'),
    (WORKFLOW_SOURCE, 'Restore'):
        ('the lean-gate restore covers the whole solution when the format check runs', 'ed48d23cbd6d'),
    (WORKFLOW_SOURCE, 'Plan server test restore'): (ONE_BUILD, '0d272f0853a8'),
    (WORKFLOW_SOURCE, 'Restore verified managed test outputs'): (ONE_BUILD, '6d7de8b793a5'),
    (WORKFLOW_SOURCE, 'Record server test restore'): (ONE_BUILD, '3c113ac0e3cf'),
    ('lean-gate', 'Validate gate phase'): (HOSTED_JOB, '601d22805f21'),
    ('lean-gate', 'Create Test Results Directory'): (HOSTED_JOB, '3f183c5a9c7f'),
    ('lean-gate', 'Pre-pull Testcontainers PostGIS image (background)'): (HOSTED_JOB, '8193b9819ddc'),
    ('lean-gate', 'Await Testcontainers PostGIS pre-pull'): (HOSTED_JOB, '4b5d5c3513f4'),
    ('lean-gate', 'Compute gate build scope'): (ONE_BUILD, '20daea72e6ab'),
    ('lean-gate', 'Union producer test roots'): (ONE_BUILD, 'e7f4adb49132'),
    ('lean-gate', 'Format Check'):
        ('the workflow turns the inline copy off; the format-check action runs instead', 'bdab182cdc21'),
    ('lean-gate', 'Regenerate admin parity exports'):
        ('regenerate-generated-files.sh runs the same generator before every group', '518cf116f332'),
}


def read_yaml(path):
    return yaml.load(path.read_text(), Loader=getattr(yaml, 'CSafeLoader', yaml.SafeLoader))


def load_script(name):
    spec = importlib.util.spec_from_file_location(name.replace('-', '_'), ROOT / 'scripts/ci' / f'{name}.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def step_label(step):
    return step.get('name') or step['uses'].split('@')[0]


def matrix_rows(job):
    matrix = job['strategy']['matrix']
    included = matrix.get('include', [])
    if isinstance(included, str):
        lists = re.findall(r"'(\[.*?\])'", included)
        if not lists:
            raise ValueError(f'Cannot read the matrix rows of {included!r}')
        included = [row for text in lists for row in json.loads(text)]
    rows = [row.get('check') or row.get('test-group') or json.dumps(row) for row in included]
    return list(dict.fromkeys([*matrix.get('test-group', []), *rows]))


class GateDefinition:
    """The steps and matrix rows of the PR Gate jobs that this script mirrors."""

    def __init__(self, root):
        self.root = root
        self.steps = {}
        self.inputs = {}
        self.rows = []
        self.excused = {}
        workflow = read_yaml(root / WORKFLOW)
        for job in workflow['jobs'].values():
            name = job.get('name', '')
            if name.startswith('PR Gate / Fast and architecture') or 'matrix.check' in name:
                self.rows += matrix_rows(job)
                self._collect(WORKFLOW_SOURCE, job['steps'])
        self.keys = {(MATRIX_SOURCE, row) for row in self.rows} | set(self.steps)

    def _collect(self, source, steps):
        for step in steps:
            key = (source, step_label(step))
            uses = step.get('uses', '')
            if key in DELIBERATE_DIFFERENCES:
                self.steps[key] = step
                self.excused.setdefault(key, set()).add(self._commands(step))
            elif uses.startswith(LOCAL_ACTION):
                self._expand_action(uses.removeprefix(LOCAL_ACTION), step.get('with', {}))
            elif self.steps.setdefault(key, step).get('run') != step.get('run'):
                raise ValueError(f'Steps with the name {key[1]!r} run different commands')

    def _commands(self, step):
        uses = step.get('uses', '')
        if uses.startswith(LOCAL_ACTION):
            steps = self._action(uses.removeprefix(LOCAL_ACTION))['runs']['steps']
            return '\n'.join(self._commands(inner) for inner in steps)
        return step.get('run') or uses.split('@')[0]

    def excused_digest(self, key):
        return hashlib.sha256('\0'.join(sorted(self.excused[key])).encode()).hexdigest()[:12]

    def _action(self, name):
        return read_yaml(self.root / '.github/actions' / name / 'action.yml')

    def _expand_action(self, name, supplied):
        action = self._action(name)
        inputs = {key: value.get('default') for key, value in action['inputs'].items()} | supplied
        shared = self.inputs.get(name, inputs)
        self.inputs[name] = {key: value for key, value in inputs.items()
                             if '${{' not in str(value) and shared.get(key) == value}
        self._collect(name, action['runs']['steps'])


def test_groups(step):
    match = re.search(r"fromJSON\('(\[.*?\])'\), inputs\.test-group", str(step.get('if', '')))
    return set(json.loads(match[1])) if match else None


def git(root, *args, **options):
    return subprocess.check_output(['git', *args], cwd=root, text=True, **options).strip()


class MergeView:
    """A private git directory whose HEAD is the merge commit the PR Gate checks out.

    Its tree is the working tree, so the caller's HEAD and index never move and
    the exact earlier content of every regenerated file can be put back.
    """

    def __init__(self, root, base, directory):
        self.root = root
        repository = directory / 'merge-view'
        head = git(root, 'rev-parse', 'HEAD')
        merge_base = git(root, 'merge-base', base, head)
        git(root, 'init', '-q', str(repository))
        store = repository / '.git'
        objects = git(root, 'rev-parse', '--path-format=absolute', '--git-path', 'objects')
        (store / 'objects/info/alternates').write_text(objects + '\n')
        for name in ('shallow', 'info/exclude'):
            original = Path(git(root, 'rev-parse', '--path-format=absolute', '--git-path', name))
            if original.is_file():
                shutil.copyfile(original, store / name)
        self.environment = {'GIT_DIR': str(store), 'GIT_WORK_TREE': str(root)}
        self.git('read-tree', head)
        self.git('add', '-A')
        tree = self.git('write-tree')
        change = self._commit(tree, head)
        self.git('update-ref', '--no-deref', 'HEAD', self._commit(tree, merge_base, change))

    def git(self, *args):
        return git(self.root, *args, env=os.environ | self.environment)

    def _commit(self, tree, *parents):
        identity = ('-c', 'user.name=pre-pr', '-c', 'user.email=pre-pr@localhost')
        parent_arguments = [argument for parent in parents for argument in ('-p', parent)]
        return self.git(*identity, 'commit-tree', tree, *parent_arguments, '-m', 'Pre-PR merge view')

    def restore_generated_files(self):
        paths = subprocess.check_output(
            ['bash', '-c', 'source scripts/ci/generated-files.sh; printf "%s\\n" "${GENERATED_FILES[@]}"'],
            cwd=self.root, text=True).splitlines()
        created = self.git('ls-files', '-z', '--others', '--exclude-standard', '--', *paths)
        for path in filter(None, created.split('\0')):
            (self.root / path).unlink()
        changed = [path for path in self.git('diff', '--name-only', '-z', '--', *paths).split('\0') if path]
        if changed:
            self.git('checkout-index', '-f', '--', *changed)


def running_processes():
    rows = subprocess.check_output(['ps', '-A', '-o', 'pid=,ppid=,sess=,stat='], text=True).splitlines()
    return [tuple(map(int, row.split()[:3])) for row in rows if not row.split()[3].startswith('Z')]


class StepRunner:
    """Runs workflow steps with resolved expressions, one log per step."""

    def __init__(self, definition, view, workspace):
        self.definition = definition
        self.view = view
        self.workspace = workspace
        self.logs = definition.root / 'artifacts/test-results/pr-gate-checks' / workspace.name
        self.logs.mkdir(parents=True)
        self.context = {'github.event_name': 'pull_request', 'runner.temp': str(workspace)}
        self.failures = []
        self.not_run = []
        self.cancelled = False
        self.lock = threading.Lock()
        packages = str(workspace / 'python')
        self.environment = load_script('local-test-feedback').feedback_environment() | {
            'GITHUB_EVENT_NAME': 'pull_request', 'RUNNER_TEMP': str(workspace),
            'PIP_TARGET': packages, 'PYTHONPATH': os.pathsep.join(
                filter(None, (packages, os.environ.get('PYTHONPATH'))))}

    def resolve(self, source, text):
        def value(match):
            name = match[1]
            if name.startswith('inputs.'):
                return str(self.definition.inputs[source][name.removeprefix('inputs.')])
            return str(self.context[name])
        return EXPRESSION.sub(value, str(text))

    def has_shell(self, key):
        """Names a check whose shell is missing here as not run; it is never counted as passed."""
        shell = self.definition.steps[key].get('shell', 'bash')
        if shutil.which(shell):
            return True
        print(f'PR Gate check NOT RUN: {key[1]} ({shell} is not installed; left to the PR Gate)', flush=True)
        self.not_run.append(key[1])
        return False

    def run(self, key):
        source, label = key
        step = self.definition.steps[key]
        slug = re.sub(r'\W+', '-', f'{source} {label}').strip('-').lower()
        shell = step.get('shell', 'bash')
        script = self.workspace / f'{slug}.{"ps1" if shell == "pwsh" else "sh"}'
        text = self.resolve(source, step['run'])
        script.write_text(PWSH_STEP.format(text) if shell == 'pwsh' else text)
        command = (['pwsh', '-NoProfile', '-File', str(script)] if shell == 'pwsh'
                   else ['bash', '--noprofile', '--norc', '-eo', 'pipefail', str(script)])
        output = self.workspace / f'{slug}.output'
        output.touch()
        environment = self.environment | {'GITHUB_OUTPUT': str(output)} | {
            name: self.resolve(source, value) for name, value in step.get('env', {}).items()}
        if key in (DOCS_ONLY, FAST_SELECTION, FORMAT_SCOPE, REGENERATE):
            environment |= self.view.environment
        passed = self.execute(label, command, environment)
        for line in output.read_text().splitlines():
            name, _, value = line.partition('=')
            self.context[f'steps.{step.get("id")}.outputs.{name}'] = value
        return passed

    def execute(self, label, command, environment):
        log = self.logs / (re.sub(r'\W+', '-', label).strip('-').lower() + '.log')
        started = time.monotonic()
        with log.open('w') as output:
            with self.lock:
                if self.cancelled:
                    return False
                process = subprocess.Popen(command, cwd=self.definition.root, env=environment, stdout=output,
                                           stderr=subprocess.STDOUT, start_new_session=True)
            code = process.wait()
        with self.lock:
            if self.cancelled:
                return False
            verdict = 'passed' if code == 0 else 'FAILED'
            print(f'PR Gate check {verdict}: {label} ({time.monotonic() - started:.0f} s)', flush=True)
            if code:
                self.failures.append(label)
                self.show_failure(log)
        return code == 0

    @staticmethod
    def show_failure(log):
        lines = log.read_text(errors='replace').splitlines()
        relevant = [line for line in lines if FAILURE_LINE.search(line)] or lines
        print('\n'.join(f'    {line[:400]}' for line in relevant[-FAILURE_LINES_SHOWN:]), flush=True)
        print(f'    Full log: {log}', flush=True)

    def cancel(self):
        """Stops every step and returns once nothing of them can still write to the working tree.

        Each step leads its own session. A step may start further process groups
        in it, as `timeout` does, so the session is stopped and not the group.
        """
        ignore_interrupts()
        with self.lock:
            self.cancelled = True
        sessions = {pid for pid, parent, session in running_processes() if parent == os.getpid() and pid == session}
        terminated = set()
        deadline = time.monotonic() + STOP_SECONDS
        while members := {pid for pid, _, session in running_processes() if session in sessions}:
            overdue = time.monotonic() > deadline
            for pid in members if overdue else members - terminated:
                with suppress(ProcessLookupError):
                    os.kill(pid, signal.SIGKILL if overdue else signal.SIGTERM)
            terminated |= members
            time.sleep(0.05)


class PrePrRun:
    """Orders the checks: select, build once, regenerate, then test side by side."""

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

    def test_roots(self, group):
        return subprocess.check_output(
            ['bash', 'scripts/ci/compute-lean-gate-build-scope.sh', '--test-roots'], cwd=self.root,
            env=os.environ | {'GATE_TEST_GROUP': group}, text=True).splitlines()

    def projects(self):
        with ThreadPoolExecutor() as pool:
            roots = list(pool.map(self.test_roots, self.groups))
        return sorted({*self.feedback_plan['projects'], *(project for group in roots for project in group)})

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
            'Affected tests', [sys.executable, 'scripts/ci/local-test-feedback.py', 'run', '--built-plan', str(plan)],
            dict(os.environ))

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
        if not all(self.runner.run(key) for key in self.selected((REGENERATE, OPERATION_JOIN))):
            return
        for key in self.selected(TESTS):
            self.start(pool, self.runner.run, key)
        if self.feedback_plan['projects']:
            self.start(pool, self.run_affected_tests)

    def run(self):
        workers = load_script('local-test-feedback').test_parallelism(self.runner.environment)
        with ThreadPoolExecutor(max_workers=workers) as pool:
            try:
                for key in UNCONDITIONAL:
                    self.start(pool, self.runner.run, key)
                if self.select():
                    for key in filter(self.runner.has_shell, self.selected(CONTRACTS)):
                        self.start(pool, self.runner.run, key)
                    self.build_and_test(pool)
                for check in self.pending:
                    check.result()
            except BaseException:
                self.runner.cancel()
                raise
        return self.runner.failures


def ignore_interrupts():
    for number in INTERRUPTS:
        signal.signal(number, signal.SIG_IGN)


def interrupt(*_):
    ignore_interrupts()
    raise KeyboardInterrupt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('operation', choices=['plan', 'run'])
    parser.add_argument('--base', default='origin/trunk')
    parser.add_argument('--integration', action='store_true', help='Include affected integration shards')
    parser.add_argument('--ci-only', action='store_true', help='Leave the unit tests to the PR Gate')
    args = parser.parse_args()
    feedback_arguments = (None if args.ci_only
                          else ['--base', args.base] + ([] if args.integration else ['--unit-only']))
    if args.operation == 'plan':
        print('PR Gate checks for this change:', *(f'  {label}' for _, label in CHECKS), sep='\n', file=sys.stderr)
        if args.ci_only:
            return 0
        return subprocess.run([sys.executable, 'scripts/ci/local-test-feedback.py', 'plan', *feedback_arguments],
                              cwd=ROOT, check=False).returncode
    for number in INTERRUPTS:
        if signal.getsignal(number) != signal.SIG_IGN:
            signal.signal(number, interrupt)
    with tempfile.TemporaryDirectory(prefix='honua-pre-pr-') as directory:
        workspace = Path(directory)
        view = MergeView(ROOT, args.base, workspace)
        try:
            try:
                runner = StepRunner(GateDefinition(ROOT), view, workspace)
                failures = PrePrRun(runner, feedback_arguments).run()
            finally:
                ignore_interrupts()
        finally:
            view.restore_generated_files()
    if runner.not_run:
        print('Not run, left to the PR Gate: ' + ', '.join(runner.not_run))
    print('Failed: ' + ', '.join(failures) if failures else 'Every PR Gate check that ran for this change passed.')
    return 1 if failures else 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except (ValueError, OSError, KeyError, subprocess.CalledProcessError) as error:
        sys.exit(f'PR Gate checks could not run: {error!r}')
    except KeyboardInterrupt:
        sys.exit(130)
