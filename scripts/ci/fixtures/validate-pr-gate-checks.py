#!/usr/bin/env python3
"""The local pre-PR check and the PR Gate jobs it mirrors must run the same checks."""
import copy
import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / 'scripts/ci/pr-gate-checks.py'
spec = importlib.util.spec_from_file_location('pr_gate_checks', SCRIPT)
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)

DEFINITION = gate.GateDefinition(ROOT)
ALL_GROUPS = ('architecture', 'unit-fast', 'server-fast', 'server-governance')


def parity_errors(definition, checks=gate.CHECKS):
    workflow = definition.keys
    listed = set(checks) | set(gate.DELIBERATE_DIFFERENCES)
    return ([f'only in the PR Gate: {key}' for key in sorted(workflow - listed)]
            + [f'only in the local check: {key}' for key in sorted(listed - workflow)])


class RecordingRunner:
    """Accepts every step and answers the selection steps like the workflow does."""

    def __init__(self, workspace, groups=ALL_GROUPS, docs_only='false', format_mode='affected'):
        self.definition = copy.deepcopy(DEFINITION)
        self.workspace = workspace
        self.environment = {'DOTNET_PROCESSOR_COUNT': '2'}
        self.failures = []
        self.ran = []
        self.context = {'steps.docs-only.outputs.docs_only': docs_only,
                        'steps.format-scope.outputs.mode': format_mode}
        self.context |= {f'steps.fast-selection.outputs.{group}': str(group in groups).lower()
                         for group in ALL_GROUPS}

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

    def test_a_step_removed_from_the_workflow_is_reported(self):
        self.assertEqual(
            self.errors_after('.github/actions/lean-gate/action.yml',
                              '- name: Run .NET Tests (Architecture Source)', '- name: Renamed suite'),
            ["only in the PR Gate: ('lean-gate', 'Renamed suite')",
             "only in the local check: ('lean-gate', 'Run .NET Tests (Architecture Source)')"])

    def test_a_skipped_generator_still_runs_in_the_full_regeneration(self):
        step = DEFINITION.steps[('lean-gate', 'Regenerate admin parity exports')]
        generator = 'scripts/ci/generate-admin-operation-parity-exports.sh'
        self.assertIn(generator, step['run'])
        self.assertIn(generator, (ROOT / 'scripts/ci/regenerate-generated-files.sh').read_text())


class ExecutionTests(unittest.TestCase):
    def execute(self, **options):
        with tempfile.TemporaryDirectory() as directory:
            runner = RecordingRunner(Path(directory), **options)
            with patch.object(gate.PrePrRun, 'plan_affected_tests', return_value={'projects': []}), \
                    patch.object(gate.PrePrRun, 'test_roots', return_value=['Tests.csproj']):
                gate.PrePrRun(runner, []).run()
            return runner

    def test_every_listed_check_is_executed(self):
        runner = self.execute()
        self.assertEqual(sorted(runner.ran), sorted(set(gate.CHECKS) - set(gate.MATRIX_ROWS)))

    def test_projections_are_regenerated_before_the_tests(self):
        ran = self.execute().ran
        self.assertLess(ran.index(gate.BUILD), ran.index(gate.REGENERATE))
        self.assertLess(ran.index(gate.OPERATION_JOIN), min(ran.index(key) for key in gate.TESTS))

    def test_docs_only_change_runs_only_the_unconditional_checks(self):
        runner = self.execute(docs_only='true', groups=())
        self.assertLessEqual({gate.DOCS_ONLY, *gate.UNCONDITIONAL}, set(runner.ran))
        self.assertFalse(set(runner.ran) & {gate.FORMAT, *gate.CONTRACTS, *gate.TESTS})

    def test_unselected_fast_groups_are_left_out(self):
        ran = self.execute(groups=('architecture', 'server-governance'), format_mode='skip').ran
        self.assertNotIn(gate.FORMAT, ran)
        self.assertNotIn(('lean-gate', 'Run .NET Tests (Server Fast Tier)'), ran)
        self.assertNotIn(('lean-gate', 'Run .NET Tests (Isolated Unit Fast Tier)'), ran)
        self.assertIn(('lean-gate', 'Run .NET Tests (Server Governance/Drift)'), ran)

    def test_failed_check_is_reported_with_its_output(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'workspace').mkdir()
            definition = copy.deepcopy(DEFINITION)
            definition.root = root
            definition.steps[gate.OPERATION_JOIN] = {'run': 'false | true\necho unreachable'}
            runner = gate.StepRunner(definition, None, root / 'workspace')
            self.assertFalse(runner.run(gate.OPERATION_JOIN))
            self.assertEqual(runner.failures, [gate.OPERATION_JOIN[1]])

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
        self.write('scripts/ci/generated-files.sh', 'GENERATED_FILES=(\n  docs/catalog.json\n  docs/pages\n)\n')
        self.write('docs/catalog.json', 'stale')
        self.write('docs/pages/one.md', 'one')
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

    def test_regenerated_files_are_put_back(self):
        self.write('docs/catalog.json', 'uncommitted edit')
        view = self.view()
        self.write('docs/catalog.json', 'regenerated')
        (self.root / 'docs/pages/one.md').unlink()
        self.write('docs/pages/two.md', 'created')
        self.write('source.cs', 'edited meanwhile')
        view.restore_generated_files()
        self.assertEqual((self.root / 'docs/catalog.json').read_text(), 'uncommitted edit')
        self.assertEqual((self.root / 'docs/pages/one.md').read_text(), 'one')
        self.assertFalse((self.root / 'docs/pages/two.md').exists())
        self.assertEqual((self.root / 'source.cs').read_text(), 'edited meanwhile')


if __name__ == '__main__':
    unittest.main()
