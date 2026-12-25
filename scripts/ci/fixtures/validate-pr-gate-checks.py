#!/usr/bin/env python3
"""The local pre-PR check and the PR Gate jobs it mirrors must run the same checks."""
import copy
import importlib.util
from pathlib import Path
import shutil
import tempfile
import time
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / 'scripts/ci/pr-gate-checks.py'
spec = importlib.util.spec_from_file_location('pr_gate_checks', SCRIPT)
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)

DEFINITION = gate.GateDefinition(ROOT)


def parity_errors(definition, checks=gate.CHECKS):
    workflow = definition.keys
    listed = set(checks) | set(gate.DELIBERATE_DIFFERENCES)
    return ([f'only in the PR Gate: {key}' for key in sorted(workflow - listed)]
            + [f'only in the local check: {key}' for key in sorted(listed - workflow)]
            + [f'changed inside an excused step; if it adds no check, record {digest}: {key}'
               for key in sorted(definition.excused) if (digest := definition.excused_digest(key))
               != gate.DELIBERATE_DIFFERENCES[key][1]])


class RecordingRunner:
    """Accepts every step and answers the selection steps like the workflow does."""

    def __init__(self, workspace, groups=gate.LOCAL_GROUPS, docs_only='false', format_mode='affected'):
        self.definition = copy.deepcopy(DEFINITION)
        self.workspace = workspace
        self.environment = {'DOTNET_PROCESSOR_COUNT': '2'}
        self.failures = []
        self.ran = []
        self.context = {'steps.docs-only.outputs.docs_only': docs_only,
                        'steps.format-scope.outputs.mode': format_mode}
        self.context |= {f'steps.fast-selection.outputs.{group}': str(group in groups).lower()
                         for group in gate.LOCAL_GROUPS}

    def has_shell(self, key):
        return True

    def run(self, key):
        self.ran.append(key)
        return True


class ParityTests(unittest.TestCase):
    def workflow_copy(self, directory):
        root = Path(directory)
        shutil.copytree(ROOT / '.github/actions', root / '.github/actions')
        (root / '.github/workflows').mkdir()
        shutil.copy(ROOT / gate.WORKFLOW, root / gate.WORKFLOW)
        return root

    def errors_after(self, path, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = self.workflow_copy(directory)
            text = (root / path).read_text()
            self.assertIn(old, text)
            (root / path).write_text(text.replace(old, new, 1))
            return parity_errors(gate.GateDefinition(root))

    def test_both_sides_run_the_same_checks(self):
        self.assertEqual(parity_errors(DEFINITION), [])

    def test_a_check_missing_from_the_script_is_reported(self):
        for removed in gate.CHECKS:
            with self.subTest(removed=removed):
                remaining = [key for key in gate.CHECKS if key != removed]
                self.assertEqual(parity_errors(DEFINITION, remaining), [f'only in the PR Gate: {removed}'])

    def test_a_new_workflow_step_is_reported(self):
        first_step = '      - name: Lint workflow syntax and expressions\n'
        self.assertEqual(
            self.errors_after(gate.WORKFLOW, first_step, '      - name: New lint\n        run: "true"\n' + first_step),
            ["only in the PR Gate: ('pr-gate', 'New lint')"])

    def test_a_new_action_step_is_reported(self):
        first_step = '    - name: Validate gate phase\n'
        self.assertEqual(
            self.errors_after('.github/actions/lean-gate/action.yml', first_step,
                              '    - name: New suite\n      shell: bash\n      run: "true"\n' + first_step),
            ["only in the PR Gate: ('lean-gate', 'New suite')"])

    def test_a_new_test_group_is_reported(self):
        self.assertEqual(
            self.errors_after(gate.WORKFLOW, 'test-group: [architecture, unit-fast]',
                              'test-group: [architecture, unit-fast, extra]'),
            ["only in the PR Gate: ('matrix', 'extra')"])

    def test_a_group_added_through_include_is_reported(self):
        groups = '        test-group: [architecture, unit-fast]\n'
        for row, name in (('test-group: extra', 'extra'), ('check: Extra', 'Extra'), ('other: x', '{"other": "x"}')):
            with self.subTest(row=row):
                self.assertEqual(
                    self.errors_after(gate.WORKFLOW, groups, f'{groups}        include:\n          - {row}\n'),
                    [f'only in the PR Gate: {(gate.MATRIX_SOURCE, name)}'])

    def test_an_unreadable_matrix_is_refused(self):
        with self.assertRaisesRegex(ValueError, 'matrix rows'):
            gate.matrix_rows({'strategy': {'matrix': {'include': '${{ fromJSON(needs.plan.outputs.rows) }}'}}})

    def test_a_new_command_inside_an_excused_step_is_reported(self):
        lean_gate = '.github/actions/lean-gate/action.yml'
        setup = '.github/actions/setup-dotnet-ci/action.yml'
        for path, command, key in (
                (lean_gate, 'mkdir -p ./artifacts/test-results', ('lean-gate', 'Create Test Results Directory')),
                (setup, self.first_command(setup), (gate.WORKFLOW_SOURCE, 'Setup .NET'))):
            with self.subTest(key=key):
                errors = self.errors_after(path, command, 'python3 scripts/ci/new-check.py && ' + command)
                self.assertEqual(len(errors), 1, errors)
                self.assertRegex(errors[0], 'changed inside an excused step')
                self.assertTrue(errors[0].endswith(str(key)), errors)

    @staticmethod
    def first_command(action):
        steps = gate.read_yaml(ROOT / action)['runs']['steps']
        return next(step['run'].splitlines()[0] for step in steps if 'run' in step)

    def test_a_step_removed_from_the_workflow_is_reported(self):
        self.assertEqual(
            self.errors_after('.github/actions/lean-gate/action.yml',
                              '- name: Run .NET Tests (Architecture Source)', '- name: Renamed suite'),
            ["only in the PR Gate: ('lean-gate', 'Renamed suite')",
             "only in the local check: ('lean-gate', 'Run .NET Tests (Architecture Source)')"])


class ExecutionTests(unittest.TestCase):
    def execute(self, **options):
        with tempfile.TemporaryDirectory() as directory:
            runner = RecordingRunner(Path(directory), **options)
            with patch.object(gate.PrePrRun, 'plan_affected_tests', return_value={'projects': []}):
                gate.PrePrRun(runner, []).run()
            return runner

    def test_every_listed_check_is_executed(self):
        runner = self.execute()
        self.assertEqual(sorted(runner.ran), sorted(set(gate.CHECKS) - set(gate.MATRIX_ROWS)))

    def test_only_projects_of_the_local_tests_are_built(self):
        run = gate.PrePrRun(RecordingRunner(Path()), None)
        run.groups, run.feedback_plan = list(gate.LOCAL_GROUPS), {'projects': ['Affected.csproj']}
        self.assertEqual([Path(project).stem for project in run.projects()], [
            'Affected', 'Honua.Ai.UnitTests', 'Honua.Architecture.SourceTests', 'Honua.Server.Tests'])
        run.groups = ['architecture']
        self.assertNotIn('Honua.Server.Tests', ' '.join(run.projects()))

    def test_docs_only_change_runs_only_the_unconditional_checks(self):
        runner = self.execute(docs_only='true', groups=())
        self.assertLessEqual({gate.DOCS_ONLY, *gate.UNCONDITIONAL}, set(runner.ran))
        self.assertFalse(set(runner.ran) & {gate.FORMAT, *gate.CONTRACTS, *gate.TESTS})

    def test_unselected_group_and_format_are_left_out(self):
        ran = self.execute(groups=('architecture',), format_mode='skip').ran
        self.assertNotIn(gate.FORMAT, ran)
        self.assertNotIn(('lean-gate', 'Run .NET Tests (Server Governance/Drift)'), ran)
        self.assertIn(('lean-gate', 'Run .NET Tests (Architecture Source)'), ran)

    def test_failed_check_is_reported_with_its_output(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'workspace').mkdir()
            definition = copy.deepcopy(DEFINITION)
            definition.root = root
            definition.steps[gate.BUILD] = {'run': 'false | true\necho unreachable'}
            runner = gate.StepRunner(definition, None, root / 'workspace')
            self.assertFalse(runner.run(gate.BUILD))
            self.assertEqual(runner.failures, [gate.BUILD[1]])

    def step_runner(self, directory, step):
        root = Path(directory)
        (root / 'workspace').mkdir()
        definition = copy.deepcopy(DEFINITION)
        definition.root = root
        definition.steps[gate.BUILD] = step
        return gate.StepRunner(definition, None, root / 'workspace')

    def test_powershell_step_ends_with_the_exit_code_of_its_last_command(self):
        with tempfile.TemporaryDirectory() as directory:
            runner = self.step_runner(directory, {'shell': 'pwsh', 'run': './inner.ps1'})
            with patch.object(runner, 'execute', return_value=True) as execute:
                runner.run(gate.BUILD)
            script = Path(execute.call_args.args[1][-1]).read_text()
            self.assertEqual(script.splitlines(), [
                "$ErrorActionPreference = 'stop'", './inner.ps1',
                r'if ((Test-Path -LiteralPath variable:\LASTEXITCODE)) { exit $LASTEXITCODE }'])

    @unittest.skipUnless(shutil.which('pwsh'), 'needs PowerShell')
    def test_failing_powershell_script_fails_its_step(self):
        for inner in ('exit 1', "Write-Error 'violation'; exit 1"):
            with self.subTest(inner=inner), tempfile.TemporaryDirectory() as directory:
                (Path(directory) / 'inner.ps1').write_text(inner)
                runner = self.step_runner(directory, {'shell': 'pwsh', 'run': './inner.ps1'})
                self.assertFalse(runner.run(gate.BUILD))

    def test_check_without_its_shell_is_named_and_not_started(self):
        policy = ('lean-gate', 'Documentation Command Policy')
        with tempfile.TemporaryDirectory() as directory:
            runner = self.step_runner(directory, {'run': 'true'})
            with patch.object(gate.shutil, 'which', side_effect=lambda shell: None if shell == 'pwsh' else shell):
                self.assertFalse(runner.has_shell(policy))
                self.assertTrue(runner.has_shell(gate.BUILD))
            self.assertEqual((runner.not_run, runner.failures), ([policy[1]], []))

    def test_ci_only_change_leaves_the_unit_projects_out(self):
        with patch.object(gate.subprocess, 'check_output') as command:
            self.assertEqual(gate.PrePrRun(RecordingRunner(Path()), None).plan_affected_tests(), {'projects': []})
        command.assert_not_called()

    def test_cancelled_step_leaves_no_command_running(self):
        with tempfile.TemporaryDirectory() as directory:
            runner = self.step_runner(directory, {'run': "timeout 1m bash -c 'touch started; sleep 2; touch late'"})
            with gate.ThreadPoolExecutor() as pool:
                step = pool.submit(runner.run, gate.BUILD)
                while not (Path(directory) / 'started').exists() and not step.done():
                    time.sleep(0.02)
                runner.cancel()
                self.assertFalse(step.result())
            time.sleep(2.5)
            self.assertFalse((Path(directory) / 'late').exists())

    def test_unknown_expression_stops_the_run(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'workspace').mkdir()
            definition = copy.deepcopy(DEFINITION)
            definition.root = root
            runner = gate.StepRunner(definition, None, root / 'workspace')
            with self.assertRaises(KeyError):
                runner.resolve('lean-gate', '${{ inputs.unknown }}')


class MergeViewTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name) / 'repository'
        self.scratch = Path(temporary.name) / 'scratch'
        self.scratch.mkdir()
        gate.git(Path(temporary.name), 'init', '-q', str(self.root))
        self.git('config', 'user.name', 'Fixture')
        self.git('config', 'user.email', 'fixture@example.invalid')
        self.write('source.cs', 'base')
        self.commit()
        self.base = self.git('rev-parse', 'HEAD')

    def git(self, *args):
        return gate.git(self.root, *args)

    def write(self, path, text):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text)

    def commit(self):
        self.git('add', '-A')
        self.git('commit', '-qm', 'fixture')

    def view(self):
        return gate.MergeView(self.root, self.base, self.scratch)

    def test_view_has_the_parents_of_a_pull_request_merge(self):
        self.write('source.cs', 'committed')
        self.commit()
        self.write('new.cs', 'untracked')
        head = self.git('rev-parse', 'HEAD')
        status = self.git('status', '--porcelain')
        view = self.view()
        self.assertEqual(view.git('rev-parse', 'HEAD^1'), self.base)
        self.assertEqual(view.git('rev-parse', 'HEAD^2^'), head)
        self.assertEqual(view.git('diff', '--name-only', 'HEAD^1', 'HEAD').splitlines(), ['new.cs', 'source.cs'])
        self.assertEqual((self.git('rev-parse', 'HEAD'), self.git('status', '--porcelain')), (head, status))


if __name__ == '__main__':
    unittest.main()
