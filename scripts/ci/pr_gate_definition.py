"""The PR Gate jobs that the local pre-PR check mirrors: which steps run locally and which do not."""
import hashlib
import importlib.util
import json
from pathlib import Path
import re

import yaml

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = '.github/workflows/pr-gate.yml'
WORKFLOW_SOURCE = 'pr-gate'
MATRIX_SOURCE = 'matrix'
LOCAL_ACTION = './.github/actions/'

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
