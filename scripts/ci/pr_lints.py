"""The vendor-term and clean-code checks, at the revision their workflows pin."""
from contextlib import contextmanager
import hashlib
import os
from pathlib import Path
import re
import subprocess
import time

from pr_gate_definition import read_yaml
from pr_gate_steps import EXPRESSION, Command, git

try:
    import fcntl
except ImportError:
    fcntl = None

LINT_LOCK = Path('/tmp/honua-laptop-lint.lock')
LINT_LOCK_SECONDS = 180
FETCH_SECONDS = 120
INSTALL_SECONDS = 300
PR_BODY_VARIABLE = 'HONUA_PRE_PR_BODY_FILE'


@contextmanager
def one_at_a_time(label):
    """Allows one check at a time on a shared machine, up to a limit; `flock` on the same file waits for it too."""
    try:
        if fcntl is None:
            raise OSError('file locks are not supported here')
        lock = os.fdopen(os.open(LINT_LOCK, os.O_RDONLY | os.O_CREAT, 0o666))
    except OSError as error:
        print(f'{label}: running without the lock ({error})', flush=True)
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
                    print(f'{label}: waiting for another check on this machine', flush=True)
                waiting = True
            if time.monotonic() - started >= LINT_LOCK_SECONDS:
                print(f'{label}: running without the lock after {LINT_LOCK_SECONDS} s', flush=True)
                break
            time.sleep(min(1, LINT_LOCK_SECONDS))
        yield


class Unavailable(Exception):
    """The pinned tool cannot run here."""


class PinnedLint:
    """The check of a reusable workflow in another repository, once per commit."""

    def __init__(self, runner):
        self.runner = runner
        self.root = runner.definition.root
        self.tools = runner.workspace / f'{self.JOB}-tools'
        self.job = read_yaml(self.root / self.WORKFLOW)['jobs'][self.JOB]
        self.source = re.fullmatch(r'([\w.-]+/[\w.-]+)/(\.github/workflows/[\w.-]+)@([0-9a-f]{40})', self.job['uses'])
        if not self.source:
            raise ValueError(f'{self.WORKFLOW} does not pin a commit: {self.job["uses"]}')

    def passed_before(self, subject):
        return bool(subject) and self.receipt().is_file() and self.receipt().read_text() == subject

    def receipt(self):
        return Path(git(self.root, 'rev-parse', '--path-format=absolute', '--git-path', f'{self.JOB}-passed'))

    def subject(self):
        """The commit and the tool revision; empty with uncommitted edits, which no commit identifies."""
        edited = git(self.root, 'status', '--porcelain')
        return '' if edited else f'{git(self.root, "rev-parse", "HEAD")} {self.source[3]}'

    def fetch(self):
        repository, _, revision = self.source.groups()
        self.tools.mkdir()
        for command in (('init', '-q', '.'),
                        ('sparse-checkout', 'set', '--no-cone', self.TOOL_DIRECTORY, '/.github/workflows/'),
                        ('fetch', '-q', '--depth=1', '--filter=blob:none', f'https://github.com/{repository}.git',
                         revision), ('checkout', '-q', 'FETCH_HEAD')):
            subprocess.run(['git', *command], cwd=self.tools, env=os.environ | {'GIT_TERMINAL_PROMPT': '0'},
                           timeout=FETCH_SECONDS, check=True, capture_output=True)

    def prepare(self):
        try:
            self.fetch()
        except (OSError, subprocess.SubprocessError) as error:
            raise Unavailable('its pinned tool cannot be fetched') from error

    def workflow_files(self, *names):
        """An empty file for each of the files that GitHub offers to a step."""
        files = {name: self.runner.workspace / f'{self.JOB}.{name}' for name in names}
        for path in files.values():
            path.touch()
        return {name: str(path) for name, path in files.items()}

    def run(self):
        """False when the check found something, or when a tool that must be there is missing."""
        subject = self.subject()
        if not self.passed_before(subject):
            try:
                self.prepare()
            except Unavailable as error:
                return self.without_tool(str(error))
            with one_at_a_time(self.NAME):
                if not self.passed_before(subject):
                    if not self.check():
                        return False
                    if subject:
                        self.receipt().write_text(subject)
                    return True
        print(f'Check passed earlier for this commit: {self.NAME}', flush=True)
        return True


class VendorTerms(PinnedLint):
    """Named as not run without its tool: GitHub runs it on every pull request."""

    NAME = 'Vendor terms'
    WORKFLOW = '.github/workflows/vendor-terms.yml'
    JOB = 'vendor-terms'
    TOOL_DIRECTORY = '/tools/'

    def prepare(self):
        if self.job['with']['tools_ref'] != self.source[3]:
            raise Unavailable('uses and tools_ref name different commits')
        super().prepare()

    def without_tool(self, reason):
        self.runner.leave_out(self.NAME, reason)
        return True

    def check(self):
        workspace = self.runner.workspace
        job = read_yaml(self.tools / self.source[2])['jobs'][self.JOB]
        step = next(step for step in job['steps'] if step.get('id') == 'lint')
        (workspace / 'target').symlink_to(self.root)
        environment = self.runner.environment | self.workflow_files('GITHUB_OUTPUT', 'GITHUB_STEP_SUMMARY') | {
            'REPO_NAME': 'honua-server', 'TOOLS': self.tools.name}
        arguments = ['bash', '--noprofile', '--norc', '-eo', 'pipefail', '-c', step['run']]
        return self.runner.execute(self.NAME, Command(arguments, environment, workspace))


class CleanCode(PinnedLint):
    """Judges the lines the change adds. A missing tool fails the run.

    The commands, their order and their options are those of the pinned workflow:
    every step but the last prepares the linters.
    """

    NAME = 'Clean code'
    WORKFLOW = '.github/workflows/clean-code.yml'
    JOB = 'clean-code'
    TOOL_DIRECTORY = '/clean-code/'
    CHECKOUT = 'actions/checkout'

    def __init__(self, runner):
        super().__init__(runner)
        self.directory = runner.workspace / self.JOB
        self.environment = runner.environment | runner.view.environment
        body = os.environ.get(PR_BODY_VARIABLE)
        self.body = Path(body).read_text() if body else ''

    def subject(self):
        subject = super().subject()
        body = hashlib.sha256(self.body.encode()).hexdigest()
        return subject and f'{subject} {self.runner.view.git("rev-parse", "HEAD^1")} {body}'

    def steps(self):
        workflow = read_yaml(self.tools / self.source[2])
        # YAML reads the key `on` as the boolean true.
        inputs = workflow[True]['workflow_call'].get('inputs', {})
        values = {f'inputs.{name}': value.get('default', '') for name, value in inputs.items()}
        values |= {f'inputs.{name}': value for name, value in self.job.get('with', {}).items()}
        values['github.event.pull_request.body'] = self.body
        (job,) = workflow['jobs'].values()
        checkouts = [step for step in job['steps'] if 'uses' in step]
        if any(step['uses'].split('@')[0] != self.CHECKOUT for step in checkouts):
            raise Unavailable('its workflow uses an action that has no local counterpart')
        self.directory.mkdir()
        for step in checkouts:
            if 'path' in step['with']:
                (self.directory / step['with']['path']).symlink_to(self.tools)
        return [(EXPRESSION.sub(lambda match: str(values[match[1]]), step['run']),
                 {name: EXPRESSION.sub(lambda match: str(values[match[1]]), str(value))
                  for name, value in step.get('env', {}).items()})
                for step in job['steps'] if 'run' in step]

    def prepare(self):
        super().prepare()
        *preparation, self.last = self.steps()
        self.environment |= self.workflow_files('GITHUB_ENV', 'GITHUB_OUTPUT', 'GITHUB_PATH', 'GITHUB_STEP_SUMMARY')
        for text, variables in preparation:
            try:
                subprocess.run(['bash', '-e', '-c', text], cwd=self.directory, env=self.environment | variables,
                               timeout=INSTALL_SECONDS, check=True, capture_output=True, text=True)
            except (OSError, subprocess.SubprocessError) as error:
                lines = (getattr(error, 'stderr', None) or str(error)).strip().splitlines()
                raise Unavailable(f'its linters cannot be installed: {lines[-1] if lines else error}') from error
        added = Path(self.environment['GITHUB_PATH']).read_text().split()
        self.environment['PATH'] = os.pathsep.join([*reversed(added), self.environment['PATH']])

    def without_tool(self, reason):
        self.runner.refuse(self.NAME, reason)
        return False

    def check(self):
        text, variables = self.last
        return self.runner.execute(
            self.NAME, Command(['bash', '-e', '-c', text], self.environment | variables, self.directory))


LINTS = (VendorTerms, CleanCode)
