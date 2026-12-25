#!/usr/bin/env python3
"""Run the PR Gate's format, architecture source and governance checks on the local change.

The commands come from the workflow and its composite actions. This file only
says which steps run, in which order, and which steps stay in the PR Gate. The
lint of the Vendor terms workflow runs first.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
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

try:
    import fcntl
except ImportError:
    fcntl = None

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = '.github/workflows/pr-gate.yml'
WORKFLOW_SOURCE = 'pr-gate'
MATRIX_SOURCE = 'matrix'
VENDOR_TERMS = 'Vendor terms'
VENDOR_TERMS_WORKFLOW = '.github/workflows/vendor-terms.yml'
LINT_LOCK = Path('/tmp/honua-laptop-lint.lock')
LINT_LOCK_SECONDS = 180
FETCH_SECONDS = 120
LOCAL_ACTION = './.github/actions/'
EXPRESSION = re.compile(r'\$\{\{\s*(.*?)\s*\}\}')
TEST_PROJECT = re.compile(r'dotnet test (\S+\.csproj)')
FAILURE_LINE = re.compile(r'error|\[FAIL\]|^\s*Failed |::error', re.IGNORECASE)
FAILURE_LINES_SHOWN = 40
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
    ('lean-gate', 'Run .NET Tests (Server Governance/Drift)'),
    ('lean-gate', 'Run .NET Tests (Architecture Source)'),
    ('lean-gate', 'Run .NET Tests (MCP Registry/Taxonomy Drift)'),
)
LOCAL_GROUPS = ('architecture', 'server-governance')
MATRIX_ROWS = tuple((MATRIX_SOURCE, row) for row in ('Format', *LOCAL_GROUPS))
CHECKS = (*MATRIX_ROWS, DOCS_ONLY, FAST_SELECTION, FORMAT_SCOPE, FORMAT, RESTORE, BUILD,
          *UNCONDITIONAL, *CONTRACTS, *TESTS)

ANALYZERS = 'the analyzer partitions stay in the PR Gate'
HOSTED_JOB = 'prepares or admits a hosted job; checks nothing in the change'
ONE_BUILD = 'one local build covers every test project that runs here'
ARCHITECTURE_TESTS = 'Honua.Architecture.Tests and the projections it needs take too long for a local check'
FAST_SUITES = ('whole Fast suites take minutes for every change; the affected unit projects run instead, '
               'and none for a change to CI files only, where the selection would be all of them')
# Each entry has its reason and the digest of the commands it excuses, so that a
# check added inside an excused step is noticed. Matrix rows have no command.
DELIBERATE_DIFFERENCES = {
    ('lean-gate', 'Run .NET Tests (Architecture)'): (ARCHITECTURE_TESTS, '42089d4a60e7'),
    ('lean-gate', 'Regenerate projections and report advisory drift'): (ARCHITECTURE_TESTS, 'f87d75894f3c'),
    ('lean-gate', 'Validate operation-capability join against fresh catalog'): (ARCHITECTURE_TESTS, '6ad60aaef820'),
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
        ('only the Server Fast suite compares these exports', '518cf116f332'),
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

    Its tree is the working tree, so the caller's HEAD and index never move.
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
        self.processes = set()
        self.cancelled = False
        self.lock = threading.Lock()
        self.environment = load_script('local-test-feedback').feedback_environment() | {
            'GITHUB_EVENT_NAME': 'pull_request', 'RUNNER_TEMP': str(workspace)}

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
        self.leave_out(key[1], f'{shell} is not installed')
        return False

    def leave_out(self, label, reason):
        print(f'Check NOT RUN: {label} ({reason}; left to GitHub)', flush=True)
        self.not_run.append(label)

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
        if key in (DOCS_ONLY, FAST_SELECTION, FORMAT_SCOPE):
            environment |= self.view.environment
        passed = self.execute(label, command, environment)
        for line in output.read_text().splitlines():
            name, _, value = line.partition('=')
            self.context[f'steps.{step.get("id")}.outputs.{name}'] = value
        return passed

    def execute(self, label, command, environment, directory=None):
        log = self.logs / (re.sub(r'\W+', '-', label).strip('-').lower() + '.log')
        started = time.monotonic()
        with log.open('w') as output:
            with self.lock:
                if self.cancelled:
                    return False
                process = subprocess.Popen(command, cwd=directory or self.definition.root, env=environment,
                                           stdout=output, stderr=subprocess.STDOUT, start_new_session=True)
                self.processes.add(process)
            code = process.wait()
        with self.lock:
            self.processes.discard(process)
            if self.cancelled:
                return False
            verdict = 'passed' if code == 0 else 'FAILED'
            print(f'Check {verdict}: {label} ({time.monotonic() - started:.0f} s)', flush=True)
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
        """Stops whole sessions, because `timeout` puts its command in a new process group."""
        with self.lock:
            self.cancelled = True
            for process in self.processes:
                subprocess.run(['pkill', '-TERM', '-s', str(process.pid)], check=False)


@contextmanager
def one_at_a_time(path):
    """Allows one check at a time on a shared machine, up to a limit; `flock` on the same file waits for it too."""
    try:
        if fcntl is None:
            raise OSError('file locks are not supported here')
        lock = os.fdopen(os.open(path, os.O_RDONLY | os.O_CREAT, 0o666))
    except OSError as error:
        print(f'{VENDOR_TERMS}: running without the lock ({error})', flush=True)
        yield
        return
    with lock:
        started = time.monotonic()
        waiting = False
        while True:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                if not waiting:
                    print(f'{VENDOR_TERMS}: waiting for another check on this machine', flush=True)
                waiting = True
            if time.monotonic() - started >= LINT_LOCK_SECONDS:
                print(f'{VENDOR_TERMS}: running without the lock after {LINT_LOCK_SECONDS} s', flush=True)
                break
            time.sleep(min(1, LINT_LOCK_SECONDS))
        yield


class VendorTerms:
    """The lint of the Vendor terms workflow, at the revision the workflow pins, once per commit."""

    def __init__(self, runner):
        self.runner = runner
        self.root = runner.definition.root
        self.tools = runner.workspace / 'release-tools'
        job = read_yaml(self.root / VENDOR_TERMS_WORKFLOW)['jobs']['vendor-terms']
        uses = job['uses']
        self.rules = job['with']['tools_ref']
        self.source = re.fullmatch(r'([\w.-]+/[\w.-]+)/(\.github/workflows/[\w.-]+)@([0-9a-f]{40})', uses)
        if not self.source:
            raise ValueError(f'{VENDOR_TERMS_WORKFLOW} does not pin a commit: {uses}')

    def passed_before(self, subject):
        return bool(subject) and self.receipt().is_file() and self.receipt().read_text() == subject

    def receipt(self):
        return Path(git(self.root, 'rev-parse', '--path-format=absolute', '--git-path', 'vendor-terms-passed'))

    def subject(self):
        """The commit and the tool revision; empty with uncommitted edits, which no commit identifies."""
        edited = git(self.root, 'status', '--porcelain')
        return '' if edited else f'{git(self.root, "rev-parse", "HEAD")} {self.source[3]}'

    def fetch(self):
        repository, _, revision = self.source.groups()
        self.tools.mkdir()
        for command in (('init', '-q', '.'), ('sparse-checkout', 'set', '--no-cone', '/tools/', '/.github/workflows/'),
                        ('fetch', '-q', '--depth=1', '--filter=blob:none', f'https://github.com/{repository}.git',
                         revision), ('checkout', '-q', 'FETCH_HEAD')):
            subprocess.run(['git', *command], cwd=self.tools, env=os.environ | {'GIT_TERMINAL_PROMPT': '0'},
                           timeout=FETCH_SECONDS, check=True, capture_output=True)

    def lint(self):
        workspace = self.runner.workspace
        job = read_yaml(self.tools / self.source[2])['jobs']['vendor-terms']
        step = next(step for step in job['steps'] if step.get('id') == 'lint')
        (workspace / 'target').symlink_to(self.root)
        files = {name: str(workspace / f'vendor-terms.{name}') for name in ('GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY')}
        environment = self.runner.environment | files | {'REPO_NAME': 'honua-server', 'TOOLS': self.tools.name}
        command = ['bash', '--noprofile', '--norc', '-eo', 'pipefail', '-c', step['run']]
        return self.runner.execute(VENDOR_TERMS, command, environment, workspace)

    def run(self):
        """False when the lint found a new term; a lint that cannot run is named and left to GitHub."""
        if self.rules != self.source[3]:
            self.runner.leave_out(VENDOR_TERMS, 'uses and tools_ref name different commits')
            return True
        subject = self.subject()
        if not self.passed_before(subject):
            try:
                self.fetch()
            except (OSError, subprocess.SubprocessError):
                self.runner.leave_out(VENDOR_TERMS, 'its pinned tool cannot be fetched')
                return True
            with one_at_a_time(LINT_LOCK):
                if not self.passed_before(subject):
                    if not self.lint():
                        return False
                    if subject:
                        self.receipt().write_text(subject)
                    return True
        print(f'Check passed earlier for this commit: {VENDOR_TERMS}', flush=True)
        return True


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
        for key in self.selected(TESTS):
            self.start(pool, self.runner.run, key)
        if self.feedback_plan['projects']:
            self.start(pool, self.run_affected_tests)

    def run(self):
        workers = load_script('local-test-feedback').test_parallelism(self.runner.environment)
        with ThreadPoolExecutor(max_workers=workers) as pool:
            try:
                if not VendorTerms(self.runner).run():
                    return self.runner.failures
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


def interrupt(*_):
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
        labels = [VENDOR_TERMS, *(label for _, label in CHECKS)]
        print('Checks for this change:', *(f'  {label}' for label in labels), sep='\n', file=sys.stderr)
        if args.ci_only:
            return 0
        return subprocess.run([sys.executable, 'scripts/ci/local-test-feedback.py', 'plan', *feedback_arguments],
                              cwd=ROOT, check=False).returncode
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, interrupt)
    with tempfile.TemporaryDirectory(prefix='honua-pre-pr-') as directory:
        workspace = Path(directory)
        runner = StepRunner(GateDefinition(ROOT), MergeView(ROOT, args.base, workspace), workspace)
        failures = PrePrRun(runner, feedback_arguments).run()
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
