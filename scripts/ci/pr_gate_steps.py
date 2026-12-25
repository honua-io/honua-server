"""Runs workflow steps on the local change, as if on the merge commit of its pull request."""
from dataclasses import dataclass
import os
from pathlib import Path
import re
import shutil
import subprocess
import threading
import time

from pr_gate_definition import DOCS_ONLY, FAST_SELECTION, FORMAT_SCOPE, load_script

EXPRESSION = re.compile(r'\$\{\{\s*(.*?)\s*\}\}')
FAILURE_LINE = re.compile(r'error|\[FAIL\]|^\s*Failed |::error', re.IGNORECASE)
FAILURE_LINES_SHOWN = 40
# The lines GitHub puts around a pwsh step, so that its exit code is the step's.
PWSH_STEP = """$ErrorActionPreference = 'stop'
{}
if ((Test-Path -LiteralPath variable:\\LASTEXITCODE)) {{ exit $LASTEXITCODE }}
"""


def git(root, *args, **options):
    return subprocess.check_output(['git', *args], cwd=root, text=True, **options).strip()


class MergeView:
    """A private git directory whose HEAD is the merge commit the PR Gate checks out.

    Its tree is the working tree, so the caller's HEAD and index never move.
    """

    def __init__(self, root, base, directory):
        if any(line.startswith('S ') for line in git(root, 'ls-files', '-t').splitlines()):
            raise ValueError('this worktree is a sparse checkout, whose missing files would count as deleted')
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


@dataclass(frozen=True)
class Command:
    arguments: list
    environment: dict
    directory: Path | None = None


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

    def refuse(self, label, reason):
        print(f'Check FAILED: {label} ({reason})', flush=True)
        self.failures.append(label)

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
        passed = self.execute(label, Command(command, environment))
        for line in output.read_text().splitlines():
            name, _, value = line.partition('=')
            self.context[f'steps.{step.get("id")}.outputs.{name}'] = value
        return passed

    def execute(self, label, command):
        log = self.logs / (re.sub(r'\W+', '-', label).strip('-').lower() + '.log')
        started = time.monotonic()
        with log.open('w') as output:
            with self.lock:
                if self.cancelled:
                    return False
                process = subprocess.Popen(
                    command.arguments, cwd=command.directory or self.definition.root, env=command.environment,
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
