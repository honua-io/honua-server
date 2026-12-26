"""The vendor-term, clean-code, and quick repository checks, read from their workflows."""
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
            lines = (getattr(error, 'stderr', None) or b'').decode(errors='replace').strip().splitlines()
            raise Unavailable(f'its tool {self.source[1]}@{self.source[3][:12]} cannot be fetched: '
                              f'{lines[0] if lines else error}') from error

    def workflow_files(self, *names):
        """An empty file for each of the files that GitHub offers to a step."""
        files = {name: self.runner.workspace / f'{self.JOB}.{name}' for name in names}
        for path in files.values():
            path.touch()
        return {name: str(path) for name, path in files.items()}

    def run(self):
        """False when the check found something or its tool is missing: a pass always means that it ran."""
        subject = self.subject()
        if not self.passed_before(subject):
            try:
                self.prepare()
            except Unavailable as error:
                self.runner.refuse(self.NAME, str(error))
                return False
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
    NAME = 'Vendor terms'
    WORKFLOW = '.github/workflows/vendor-terms.yml'
    JOB = 'vendor-terms'
    TOOL_DIRECTORY = '/tools/'

    def prepare(self):
        tools = self.job['with']['tools_ref']
        if tools != self.source[3]:
            raise Unavailable(f'uses names commit {self.source[3]} and tools_ref names {tools}')
        super().prepare()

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
    """Judges the lines the change adds.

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

    def check(self):
        text, variables = self.last
        return self.runner.execute(
            self.NAME, Command(['bash', '-e', '-c', text], self.environment | variables, self.directory))


def _glob_to_regex(pattern):
    """Translate a GitHub Actions path glob (`**`, `*`, `?`) to a regex."""
    out = ['^']
    i = 0
    while i < len(pattern):
        if pattern.startswith('**/', i):
            out.append('(?:.*/)?')
            i += 3
        elif pattern.startswith('**', i):
            out.append('.*')
            i += 2
        elif pattern[i] == '*':
            out.append('[^/]*')
            i += 1
        elif pattern[i] == '?':
            out.append('[^/]')
            i += 1
        else:
            out.append(re.escape(pattern[i]))
            i += 1
    out.append('$')
    return re.compile(''.join(out))


def _paths_match(changed_files, patterns):
    regexes = [_glob_to_regex(pattern) for pattern in patterns]
    return any(regex.match(path) for path in changed_files for regex in regexes)


def _read_github_output(path):
    outputs = {}
    if path.is_file():
        for line in path.read_text().splitlines():
            key, sep, value = line.partition('=')
            if sep:
                outputs[key] = value
    return outputs


def _workflow_job_digest(job):
    if 'uses' in job:
        raw = job['uses'].split('@')[0]
    else:
        raw = '\n'.join(step.get('run') or step.get('uses', '').split('@')[0] for step in job.get('steps', []))
    return hashlib.sha256(raw.encode()).hexdigest()[:12]


class QuickWorkflowCheck:
    """Runs the commands of a quick pull-request workflow job locally, without changing the working tree."""

    USE_VIEW_ENV = True

    def __init__(self, runner):
        self.runner = runner
        self.root = runner.definition.root
        self.workspace = runner.workspace
        self.workflow = read_yaml(self.root / self.WORKFLOW)
        self.job = self.workflow['jobs'][self.JOB]

    def run_steps_after(self, marker_name, step_env_resolver, post_failure_note=None):
        """Run every `run` step after the named setup step verbatim via bash."""
        steps = self.job['steps']
        start = 0
        for index, step in enumerate(steps):
            if step.get('name') == marker_name or step.get('uses', '').startswith(marker_name):
                start = index + 1
                break
        outputs = {}
        env_files = {}
        for name in ('GITHUB_ENV', 'GITHUB_OUTPUT', 'GITHUB_PATH', 'GITHUB_STEP_SUMMARY'):
            path = self.workspace / f'{self.JOB}.{name}'
            path.touch()
            env_files[name] = str(path)
        view_env = self.runner.view.environment if self.USE_VIEW_ENV else {}
        for step in steps[start:]:
            if 'run' not in step:
                continue
            step_id = step.get('id')
            output_file = Path(env_files['GITHUB_OUTPUT'])
            output_file.write_text('')
            step_env = (
                self.runner.environment
                | view_env
                | env_files
                | {'RUNNER_TEMP': str(self.workspace)}
                | step_env_resolver(step, outputs)
            )
            script = step['run']
            if self.USE_VIEW_ENV:
                # Test fixtures initialize their own temp git repos; keep the private
                # MergeView GIT_DIR/GIT_WORK_TREE out of those subprocesses.
                script = re.sub(
                    r'^(\s*)(python3\s+\S*test\.py\b.*)$',
                    r'\1env -u GIT_DIR -u GIT_WORK_TREE \2',
                    script,
                    flags=re.MULTILINE,
                )
            arguments = ['bash', '--noprofile', '--norc', '-eo', 'pipefail', '-c', script]
            if not self.runner.execute(self.NAME, Command(arguments, step_env, self.root)):
                if post_failure_note and (not callable(post_failure_note) or post_failure_note(step)):
                    message = post_failure_note(step) if callable(post_failure_note) else post_failure_note
                    print(message, flush=True)
                return False
            if step_id:
                for key, value in _read_github_output(output_file).items():
                    outputs[f'steps.{step_id}.outputs.{key}'] = value
        return True


class SurfaceVocabulary(QuickWorkflowCheck):
    NAME = 'Surface vocabulary'
    WORKFLOW = '.github/workflows/repo-hygiene.yml'
    JOB = 'surface-vocabulary'
    USE_VIEW_ENV = False

    def run(self):
        base_sha = self.runner.view.git('rev-parse', 'HEAD^1')
        return self.run_steps_after(
            'actions/checkout',
            lambda _step, _outputs: {'BASE_SHA': base_sha},
        )


class MigrationNumbers(QuickWorkflowCheck):
    NAME = 'Migration numbers'
    WORKFLOW = '.github/workflows/repo-hygiene.yml'
    JOB = 'migration-numbers'

    def _prepare_trunk_in_view(self):
        try:
            origin_url = subprocess.run(
                ['git', 'remote', 'get-url', 'origin'],
                cwd=self.root,
                check=True,
                capture_output=True,
                text=True,
            ).stdout.strip()
        except (OSError, subprocess.SubprocessError) as error:
            stderr = (getattr(error, 'stderr', None) or '').strip()
            return f'origin remote is not configured ({stderr or error})'
        try:
            self.runner.view.git('config', 'remote.origin.url', origin_url)
            subprocess.run(
                ['git', 'fetch', '--no-tags', 'origin', 'refs/heads/trunk:refs/remotes/origin/trunk'],
                cwd=self.root,
                env=os.environ | self.runner.view.environment | {'GIT_TERMINAL_PROMPT': '0'},
                timeout=FETCH_SECONDS,
                check=True,
                capture_output=True,
            )
        except (OSError, subprocess.SubprocessError) as error:
            lines = (getattr(error, 'stderr', None) or b'').decode(errors='replace').strip().splitlines()
            return f'origin/trunk cannot be fetched: {lines[0] if lines else error}'
        return None

    def run(self):
        reason = self._prepare_trunk_in_view()
        if reason:
            self.runner.leave_out(self.NAME, reason)
            return True
        base_sha = self.runner.view.git('rev-parse', 'HEAD^1')
        head_sha = self.runner.view.git('rev-parse', 'HEAD')
        return self.run_steps_after(
            'actions/checkout',
            lambda _step, _outputs: {'BASE_SHA': base_sha, 'HEAD_SHA': head_sha},
        )


class OpenApiContracts(QuickWorkflowCheck):
    NAME = 'OpenAPI contracts'
    WORKFLOW = '.github/workflows/openapi-contract-governance.yml'
    JOB = 'validate-openapi-contracts'
    APPROVAL_NOTE = (
        'OpenAPI contracts: breaking-change approval in the pull request body is read only on GitHub.'
    )

    def _changed_files(self):
        output = self.runner.view.git('diff', '--name-only', 'HEAD^1', 'HEAD')
        return [line for line in output.splitlines() if line]

    def run(self):
        pr_config = self.workflow.get(True, self.workflow.get('on', {})).get('pull_request', {})
        patterns = pr_config.get('paths', [])
        changed = self._changed_files()
        if not _paths_match(changed, patterns):
            print(f'Check skipped (no matching files): {self.NAME}', flush=True)
            return True
        try:
            base_ref = self.runner.view.git('rev-parse', 'HEAD^1')
        except (OSError, subprocess.SubprocessError) as error:
            self.runner.leave_out(self.NAME, f'base ref cannot be resolved: {error}')
            return True

        def resolve_env(step, outputs):
            env = {}
            for key, value in step.get('env', {}).items():
                text = str(value)
                if key == 'OPENAPI_REPO_ALLOW_BREAKING_CHANGES':
                    env[key] = 'false'
                elif key == 'OPENAPI_PR_BODY':
                    env[key] = ''
                elif key == 'OPENAPI_BASE_REF':
                    env[key] = base_ref
                else:
                    env[key] = EXPRESSION.sub(lambda match: outputs.get(match[1], ''), text)
            return env

        return self.run_steps_after(
            'Determine baseline ref',
            resolve_env,
            post_failure_note=lambda step: (
                self.APPROVAL_NOTE if step.get('name') == 'Validate curated OpenAPI contracts' else None
            ),
        )


QUICK_WORKFLOWS = (
    '.github/workflows/repo-hygiene.yml',
    '.github/workflows/openapi-contract-governance.yml',
)
QUICK_MIRRORED_JOBS = {
    ('.github/workflows/repo-hygiene.yml', 'surface-vocabulary'),
    ('.github/workflows/repo-hygiene.yml', 'migration-numbers'),
    ('.github/workflows/openapi-contract-governance.yml', 'validate-openapi-contracts'),
}
QUICK_DELIBERATE_DIFFERENCES = {
    ('.github/workflows/repo-hygiene.yml', 'evidence-paths'): (
        'checks base-policy evidence paths; left to GitHub repo-hygiene',
        'e05e9d756710',
    ),
    ('.github/workflows/repo-hygiene.yml', 'retired-cache-mentions'): (
        'checks added text against trusted base retired-cache policy; left to GitHub repo-hygiene',
        '1aa7d5fd7f96',
    ),
    ('.github/workflows/repo-hygiene.yml', 'generated-file-ownership'): (
        'requires GitHub Actions token and trunk generation history',
        'c9dd15bd70e8',
    ),
    ('.github/workflows/repo-hygiene.yml', 'shard-identities'): (
        'checks GitHub merge tree; covered locally by validate-ci-router.sh',
        'a6f0b7de7480',
    ),
    ('.github/workflows/repo-hygiene.yml', 'shared-hygiene'): (
        'reusable workflow checks PR metadata such as closing issue references on GitHub',
        '8e64a8775d74',
    ),
    ('.github/workflows/repo-hygiene.yml', 'repo-hygiene'): (
        'aggregate status job requiring all repo-hygiene jobs',
        '7af740ee74f4',
    ),
}


def quick_workflow_parity_errors(root):
    """Fail when a quick PR workflow adds a job or changes an excused job without updating the local list."""
    workflow_jobs = {}
    for workflow_path in QUICK_WORKFLOWS:
        data = read_yaml(root / workflow_path)
        for job_name, job in data['jobs'].items():
            workflow_jobs[(workflow_path, job_name)] = job
    listed = QUICK_MIRRORED_JOBS | set(QUICK_DELIBERATE_DIFFERENCES)
    errors = (
        [f'only in workflow: {key}' for key in sorted(set(workflow_jobs) - listed)]
        + [f'only in local list: {key}' for key in sorted(listed - set(workflow_jobs))]
    )
    for key, (_reason, expected_digest) in sorted(QUICK_DELIBERATE_DIFFERENCES.items()):
        if key in workflow_jobs:
            actual_digest = _workflow_job_digest(workflow_jobs[key])
            if actual_digest != expected_digest:
                errors.append(
                    f'changed inside an excused job; if it adds no check, record {actual_digest}: {key}'
                )
    return errors


PINNED_LINTS = (VendorTerms, CleanCode)
LINTS = (*PINNED_LINTS, SurfaceVocabulary, MigrationNumbers, OpenApiContracts)
