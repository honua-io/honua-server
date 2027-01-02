#!/usr/bin/env python3
"""Service-free contracts for local affected-test feedback orchestration."""
import importlib.util
from datetime import datetime, timezone
import json
import os
import shutil
import signal
import sys
from pathlib import Path
import subprocess
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[1] / 'local-test-feedback.py'
spec = importlib.util.spec_from_file_location('feedback', SCRIPT)
feedback = importlib.util.module_from_spec(spec)
spec.loader.exec_module(feedback)


class FeedbackTests(unittest.TestCase):
    def setUp(self):
        self.unit = 'tests/dotnet/Owner.UnitTests/Owner.UnitTests.csproj'
        self.component = 'tests/dotnet/Owner.ComponentTests/Owner.ComponentTests.csproj'
        self.mixed = feedback.MONOLITH
        self.catalog = {'projects': {
            self.unit: {'role': 'unit', 'isolated': True, 'resources': []},
            self.component: {'role': 'component', 'isolated': False, 'resources': ['postgres']},
            self.mixed: {'role': 'mixed', 'isolated': False, 'resources': ['docker', 'postgres']}}}
        self.registry = {'shards': [
            {'name': 'unit-id', 'shard_name': 'Unit', 'csproj': self.unit, 'filter': 'FullyQualifiedName~Unit'},
            {'shard_name': 'Component', 'csproj': self.component, 'filter': 'FullyQualifiedName~Component', 'timeout_minutes': 3},
            {'shard_name': 'Mixed', 'filter': 'FullyQualifiedName~Mixed'}]}

    def plan(self, selected=None, routed=None, all_shards=False):
        return feedback.make_plan(self.catalog, {'selectedProjects': selected or []},
                                  {'run_all': all_shards, 'shards': routed or [], 'reason': 'fixture'},
                                  self.registry, ['src/Owner/Changed.cs'])

    def test_timing_order_preserves_exact_selected_entries(self):
        root = SCRIPT.parents[2]
        config = json.loads((root / '.github/ci-shards.json').read_text())
        catalog = json.loads((root / '.github/test-projects.json').read_text())['projects']
        monolith = 'tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj'
        selected = [next(shard for shard in config['shards']
                         if catalog[(shard.get('csprojs') or [shard.get('csproj') or monolith])[0]]['role'] == role)
                    for role in ('unit', 'component', 'mixed')]
        original = [{'name': s['shard_name'], 'effectiveFilter': s['filter'], 'marker': i}
                    for i, s in enumerate(selected)]
        with tempfile.TemporaryDirectory() as directory:
            timings = Path(directory)
            for i, shard in enumerate(selected):
                expected_filter = '(' + shard['filter'] + ')&Tier!=Slow'
                if i == 2:  # Only the legacy/mixed role excludes Fast cases.
                    expected_filter = '(' + expected_filter + ')&Tier!=Fast'
                (timings / f'{i}.timing.json').write_text(json.dumps({
                    'shard': shard['shard_name'], 'status': 'passed', 'duration_seconds': (i + 1) * 10,
                    'started_at': datetime.now(timezone.utc).isoformat(),
                    'filter': expected_filter, 'projects': shard.get('csprojs')}))
            plan = {'shards': original.copy(), 'projects': ['keep'], 'resources': ['postgres']}
            feedback.order_shards(root, plan, timings)
            self.assertEqual(plan['shards'], original[::-1])
            self.assertTrue(plan['ordering']['changed'])
            self.assertEqual(plan['projects'], ['keep'])
            self.assertEqual(plan['resources'], ['postgres'])
            (timings / '0.timing.json').unlink()
            plan['shards'] = original.copy()
            feedback.order_shards(root, plan, timings)
            self.assertEqual(plan['shards'], original)
            self.assertFalse(plan['ordering']['changed'])

    def test_ordering_preserves_all_group_members(self):
        root = SCRIPT.parents[2]
        name = json.loads((root / '.github/ci-shards.json').read_text())['shards'][0]['shard_name']
        original = [{'name': name, 'project': project} for project in ('A.csproj', 'B.csproj')]
        plan = {'shards': original.copy()}
        with tempfile.TemporaryDirectory() as directory:
            feedback.order_shards(root, plan, Path(directory))
        self.assertEqual(original, plan['shards'])

    def test_full_unit_owns_overlap_but_retains_component_and_mixed_filters(self):
        result = self.plan([self.unit], ['unit-id', 'Component', 'Mixed'])
        self.assertEqual(result['projects'], sorted([self.unit, self.component, self.mixed]))
        self.assertEqual([s['name'] for s in result['shards']], ['Component', 'Mixed'])
        self.assertNotIn('Tier!=Fast', result['shards'][0]['effectiveFilter'])
        self.assertIn('Tier!=Fast', result['shards'][1]['effectiveFilter'])
        self.assertEqual(result['resources'], ['docker', 'postgres'])
        self.assertFalse(result['validatesPullRequest'])
        self.assertTrue(result['fullGatesRequired'])

    def test_a_shard_runs_the_fast_tests_that_no_other_feedback_step_runs(self):
        protocol = 'tests/dotnet/Protocol.Tests/Protocol.Tests.csproj'
        self.catalog['projects'][protocol] = {'role': 'mixed', 'isolated': False, 'resources': []}
        self.registry['shards'].append({'shard_name': 'Protocol', 'csproj': protocol, 'filter': 'FullyQualifiedName~Protocol'})
        for shard in self.plan(routed=['Protocol', 'Mixed'])['shards']:
            leaves_out_fast = shard['project'] == self.mixed
            with self.subTest(shard=shard['name']):
                self.assertEqual(leaves_out_fast, 'Tier!=Fast' in shard['effectiveFilter'])
                environment = feedback.shard_environment({}, shard, Path('results'))
                self.assertEqual(str(leaves_out_fast).lower(), environment['HONUA_SERVER_TEST_EXCLUDE_FAST'])

    def test_router_broadening_keeps_all_shards_without_private_mapping(self):
        result = self.plan(all_shards=True)
        self.assertEqual(len(result['shards']), 3)
        self.assertFalse(result['emptySelection'])

    def test_unit_feedback_omits_integration_but_preserves_routing_validation(self):
        result = feedback.unit_feedback(self.plan([self.unit], all_shards=True), self.catalog)
        self.assertEqual(result['projects'], [self.unit])
        self.assertEqual(result['shards'], [])
        self.assertEqual(len(result['skips']), 3)

    def test_unknown_shard_fails_instead_of_silent_omission(self):
        with self.assertRaisesRegex(ValueError, 'Unknown routed shards'):
            self.plan(routed=['unknown'])

    def test_malformed_router_receipts_fail_closed(self):
        for routing in [{}, {'run_all': 'false', 'shards': []}, {'run_all': False},
                        {'run_all': False, 'shards': 'Unit'}, {'run_all': True, 'shards': [None]}]:
            with self.subTest(routing=routing), self.assertRaises(ValueError):
                feedback.make_plan(self.catalog, {'selectedProjects': []}, routing, self.registry, [])

    def test_architecture_rejected(self):
        self.catalog['projects'][self.component]['role'] = 'architecture'
        with self.assertRaisesRegex(ValueError, 'Architecture'):
            self.plan(routed=['Component'])

    def test_empty_selection_is_explicit_and_executes_nothing(self):
        result = self.plan()
        self.assertTrue(result['emptySelection'])
        feedback.execute(Path('.'), result, run=lambda *a, **k: self.fail('unexpected execution'))

    @patch.dict(os.environ, {'HONUA_STAGE0_MAX_CPU_COUNT': '5'})
    def test_single_admitted_build_then_no_build_tests_and_canonical_shard(self):
        result = self.plan([self.unit], ['Unit', 'Component'])
        calls = []
        def run(command, **kwargs):
            calls.append((command, kwargs))
            if command[:2] == ['dotnet', 'test']:
                directory = Path(command[command.index('--results-directory') + 1])
            elif command[0] == 'bash':
                directory = Path(kwargs['env']['HONUA_SERVER_TEST_RESULTS_DIR'])
            else:
                return
            (directory / 'feedback.trx').write_text('<TestRun><ResultSummary><Counters total="2" executed="2"/></ResultSummary></TestRun>')
        with tempfile.TemporaryDirectory() as root:
            feedback.execute(Path(root), result, run=run)
        self.assertEqual(len(calls), 4)
        self.assertEqual([c[0][0:2] for c in calls[:2]], [['dotnet', 'restore'], ['dotnet', 'build']])
        tests = {c[0][0]: c for c in calls[2:]}
        self.assertEqual(sorted(tests), ['bash', 'dotnet'])
        self.assertTrue(all(call[1]['env']['DOTNET_PROCESSOR_COUNT'] == '5' for call in calls))
        self.assertIn('--no-build', tests['dotnet'][0])
        self.assertIn('--no-restore', tests['dotnet'][0])
        self.assertEqual(tests['bash'][0], ['bash', 'scripts/ci/run-server-test-shard.sh'])
        self.assertEqual(tests['bash'][1]['env']['HONUA_SERVER_TEST_FILTER'], 'FullyQualifiedName~Component')
        self.assertTrue(all(c[1]['check'] for c in calls))
        self.assertIn('--no-restore', calls[1][0])
        self.assertIn('-p:RunAnalyzers=false', calls[1][0])
        self.assertTrue(any(arg.startswith('-maxCpuCount:') for arg in calls[1][0]))

    @staticmethod
    def write_trx(command, kwargs):
        if command[:2] == ['dotnet', 'test']:
            directory = Path(command[command.index('--results-directory') + 1])
        elif command[0] == 'bash':
            directory = Path(kwargs['env']['HONUA_SERVER_TEST_RESULTS_DIR'])
        else:
            return
        (directory / 'feedback.trx').write_text('<TestRun><Counters total="1" executed="1"/></TestRun>')

    @patch.dict(os.environ, {'HONUA_STAGE0_MAX_CPU_COUNT': '4', 'HONUA_STAGE0_TEST_PARALLELISM': '2'})
    def test_independent_test_commands_overlap(self):
        # Two parties only meet when the unit project and the shard run at the same time.
        barrier = threading.Barrier(2, timeout=10)
        def run(command, **kwargs):
            if command[1] not in ('restore', 'build'):
                barrier.wait()
            self.write_trx(command, kwargs)
        with tempfile.TemporaryDirectory() as root:
            results = feedback.execute(Path(root), self.plan([self.unit], ['Unit', 'Component']), run=run)
            status = json.loads((results / 'result.json').read_text())
        self.assertEqual(status['status'], 'passed')
        self.assertEqual([c['status'] for c in status['commands']], ['passed'] * 4)

    @patch.dict(os.environ, {'HONUA_STAGE0_MAX_CPU_COUNT': '4', 'HONUA_STAGE0_TEST_PARALLELISM': '2'})
    def test_one_failing_test_command_fails_the_run(self):
        def run(command, **kwargs):
            if command[0] == 'bash':
                raise subprocess.CalledProcessError(1, command)
            self.write_trx(command, kwargs)
        with tempfile.TemporaryDirectory() as root:
            with self.assertRaises(subprocess.CalledProcessError):
                feedback.execute(Path(root), self.plan([self.unit], ['Unit', 'Component']), run=run)
            runs = list((Path(root) / 'artifacts/test-results/local-feedback').iterdir())
            status = json.loads((runs[0] / 'result.json').read_text())
        self.assertEqual(status['status'], 'failed')
        shard = [c for c in status['commands'] if c['command'][0] == 'bash']
        self.assertEqual([c['status'] for c in shard], ['failed'])

    @patch.dict(os.environ, {'HONUA_STAGE0_MAX_CPU_COUNT': '4', 'HONUA_STAGE0_TEST_PARALLELISM': '1'})
    def test_interrupt_starts_no_queued_test_command(self):
        started = []
        def run(command, **kwargs):
            started.append(command[1])
            if command[1] not in ('restore', 'build'):
                os.kill(os.getpid(), signal.SIGINT)  # Ctrl-C lands in the main thread while this job runs
                time.sleep(0.5)
        # A background job of a shell without job control starts with SIGINT ignored.
        previous = signal.signal(signal.SIGINT, signal.default_int_handler)
        try:
            with tempfile.TemporaryDirectory() as root, self.assertRaises(KeyboardInterrupt):
                feedback.execute(Path(root), self.plan([self.unit], ['Unit', 'Component']), run=run)
        finally:
            signal.signal(signal.SIGINT, previous)
        self.assertEqual(len(started), 3)

    @patch.dict(os.environ, {'HONUA_STAGE0_MAX_CPU_COUNT': '4', 'HONUA_STAGE0_TEST_PARALLELISM': '1'})
    def test_late_interrupt_starts_no_queued_test_command(self):
        # A loaded host can run the Ctrl-C handler only after the running job returns.
        started, interrupted, real_wait = [], threading.Event(), feedback.wait
        def run(command, **kwargs):
            started.append(command[1])
            if command[1] not in ('restore', 'build'):
                os.kill(os.getpid(), signal.SIGINT)
        def late_wait(*args, **kwargs):
            result = real_wait(*args, **kwargs)
            if interrupted.is_set():
                raise KeyboardInterrupt
            return result
        previous = signal.signal(signal.SIGINT, lambda *_: interrupted.set())
        try:
            with patch.object(feedback, 'wait', late_wait), tempfile.TemporaryDirectory() as root, \
                    self.assertRaises(KeyboardInterrupt):
                feedback.execute(Path(root), self.plan([self.unit], ['Unit', 'Component']), run=run)
        finally:
            signal.signal(signal.SIGINT, previous)
        self.assertEqual(len(started), 3)

    @patch.dict(os.environ, {'HONUA_STAGE0_MAX_CPU_COUNT': '4', 'HONUA_STAGE0_TEST_PARALLELISM': '9'})
    def test_invalid_parallelism_fails_before_the_build(self):
        calls = []
        with tempfile.TemporaryDirectory() as root, self.assertRaisesRegex(ValueError, 'TEST_PARALLELISM'):
            feedback.execute(Path(root), self.plan([self.unit]), run=lambda command, **kwargs: calls.append(command))
        self.assertEqual(calls, [])

    def test_test_parallelism_is_bounded_by_the_cpu_budget(self):
        for value in ['0', '5']:
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, 'TEST_PARALLELISM'):
                feedback.test_parallelism({'DOTNET_PROCESSOR_COUNT': '4', 'HONUA_STAGE0_TEST_PARALLELISM': value})
        self.assertEqual(feedback.test_parallelism({'DOTNET_PROCESSOR_COUNT': '4'}), 3)
        self.assertEqual(feedback.test_parallelism({'DOTNET_PROCESSOR_COUNT': '2'}), 2)
        self.assertEqual(feedback.test_parallelism({'DOTNET_PROCESSOR_COUNT': '1'}), 1)

    def test_zero_or_missing_trx_fails_even_if_executor_exits_successfully(self):
        for contents in [None, '<TestRun><Counters total="0"/></TestRun>',
                         '<TestRun><Counters total="1" executed="0" notExecuted="1"/></TestRun>']:
            with self.subTest(contents=contents), tempfile.TemporaryDirectory() as root:
                if contents:
                    (Path(root) / 'empty.trx').write_text(contents)
                with self.assertRaisesRegex(ValueError, 'No tests recorded'):
                    feedback.require_tests(root)

    def test_empty_diff_never_invokes_router_default_smoke(self):
        with patch.object(feedback.subprocess, 'check_output') as command:
            self.assertEqual(feedback.route(Path('.'), []),
                             {'run_all': False, 'shards': [], 'reason': 'no_changes'})
            command.assert_not_called()

    def test_failure_retains_plan_logs_status_without_deleting_caller_files(self):
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            results = root / 'evidence'
            results.mkdir()
            marker = results / 'keep.txt'
            marker.write_text('caller-owned')
            def fail(command, **kwargs):
                kwargs['stdout'].write('diagnostic output')
                raise subprocess.CalledProcessError(1, command)
            with self.assertRaises(subprocess.CalledProcessError):
                feedback.execute(root, self.plan([self.unit]), run=fail, results_directory=results)
            runs = [p for p in results.iterdir() if p.is_dir()]
            self.assertEqual(len(runs), 1)
            self.assertEqual(marker.read_text(), 'caller-owned')
            self.assertTrue((runs[0] / 'plan.json').is_file())
            self.assertEqual((runs[0] / 'command-0.log').read_text(), 'diagnostic output')
            status = json.loads((runs[0] / 'result.json').read_text())
            self.assertEqual(status['status'], 'failed')
            self.assertFalse(status['validatesPullRequest'])
            self.assertFalse(list(root.glob('.honua-local-feedback-*')))

    def test_cancellation_records_terminal_status_and_retains_evidence(self):
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            def cancel(command, **kwargs):
                raise KeyboardInterrupt()
            with self.assertRaises(KeyboardInterrupt):
                feedback.execute(root, self.plan([self.unit]), run=cancel)
            results = list((root / 'artifacts/test-results/local-feedback').iterdir())
            status = json.loads((results[0] / 'result.json').read_text())
            self.assertEqual(status['status'], 'cancelled')
            self.assertFalse(status['validatesPullRequest'])
            self.assertTrue(Path(status['commands'][0]['log']).is_absolute())

    def test_pre_pr_feedback_uses_working_python_after_broken_python3_alias(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            ci = root / 'scripts/ci'
            ci.mkdir(parents=True)
            shutil.copyfile(SCRIPT.parent / 'pre-pr-check.sh', ci / 'pre-pr-check.sh')
            stub = 'import json,sys; print(json.dumps(sys.argv[1:]))'
            (ci / 'pr-gate-checks.py').write_text(stub)
            (ci / 'test-projects.py').write_text(stub)
            binaries = root / 'bin'
            binaries.mkdir()
            (binaries / 'python3').write_text('#!/bin/sh\nexit 99\n')
            (binaries / 'python').symlink_to(sys.executable)
            (binaries / 'python3').chmod(0o755)
            env = os.environ.copy()
            env['PATH'] = str(binaries) + os.pathsep + env['PATH']
            for flags, expected in [(['--affected-tests'], []),
                                    (['--affected-tests', '--integration'], ['--integration']),
                                    (['--affected-tests', '--lint-only'], []),
                                    (['--affected-tests', '--skip-lint'], ['--skip-lint']),
                                    (['--unit-only'], [])]:
                result = subprocess.run(['bash', str(ci / 'pre-pr-check.sh'), *flags,
                                         '--dry-run', '--base', 'fixture-base'],
                                        env=env, text=True, capture_output=True, check=True)
                self.assertEqual(json.loads(result.stdout), ['plan', '--base', 'fixture-base'] + expected)

    def test_namespaced_trx_is_supported(self):
        with tempfile.TemporaryDirectory() as root:
            (Path(root) / 'good.trx').write_text('<TestRun xmlns="urn:test"><Counters total="1" executed="1"/></TestRun>')
            feedback.require_tests(root)

    def test_built_plan_runs_its_tests_without_another_build(self):
        calls = []
        def run(command, **kwargs):
            calls.append(command)
            self.write_trx(command, kwargs)
        with tempfile.TemporaryDirectory() as root:
            feedback.execute(Path(root), self.plan([self.unit]) | {'alreadyBuilt': True}, run=run)
        self.assertEqual([command[1] for command in calls], ['test'])

    def test_build_failure_stops_before_tests(self):
        calls = []
        def fail(command, **kwargs):
            calls.append(command)
            raise subprocess.CalledProcessError(1, command)
        with tempfile.TemporaryDirectory() as root:
            with self.assertRaises(subprocess.CalledProcessError):
                feedback.execute(Path(root), self.plan([self.unit]), run=fail)
        self.assertEqual(len(calls), 1)

    def test_one_manifest_keeps_staged_deleted_and_untracked_paths(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)

            def git(*args):
                return subprocess.check_output(['git', '-C', str(root), *args], text=True).strip()

            git('init', '-q')
            git('config', 'user.name', 'Fixture')
            git('config', 'user.email', 'fixture@example.invalid')
            (root / 'src').mkdir()
            (root / 'src/a.cs').write_text('base')
            (root / 'tests').mkdir()
            (root / 'tests/b.cs').write_text('base')
            (root / 'src/committed.cs').write_text('base')
            git('add', '.')
            git('commit', '-qm', 'baseline')
            base = git('rev-parse', 'HEAD')
            (root / 'src/committed.cs').write_text('committed')
            git('add', 'src/committed.cs')
            git('commit', '-qm', 'committed')
            (root / 'src/a.cs').write_text('unstaged')
            staged = root / 'tests/staged-only.cs'
            staged.write_text('index')
            git('add', 'tests/staged-only.cs')
            staged.unlink()
            (root / 'tests/b.cs').unlink()
            (root / 'new.cs').write_text('untracked')
            self.assertEqual(feedback.changed_files(root, base), [
                'new.cs', 'src/a.cs', 'src/committed.cs', 'tests/b.cs', 'tests/staged-only.cs'])


if __name__ == '__main__':
    unittest.main()
