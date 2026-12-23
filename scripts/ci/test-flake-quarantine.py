#!/usr/bin/env python3
"""Quarantine expiry and retry completeness must fail closed."""
from contextlib import redirect_stdout, suppress
from datetime import datetime, timedelta, timezone
import importlib.util
import io
import json
import os
import shutil
import signal
import subprocess
import sys
from pathlib import Path
from types import SimpleNamespace
import tempfile
import time
import unittest
from unittest.mock import MagicMock, patch
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location('quarantine', Path(__file__).with_name('flake_quarantine.py'))
q = importlib.util.module_from_spec(spec)
spec.loader.exec_module(q)
PROJECT = 'tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj'
NOW = datetime(2026, 11, 10, tzinfo=timezone.utc)


def module(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


runner = module('retry', 'retry-failed-shard-tests.py')
publisher = module('publisher', 'quarantine-issues.py')


def wait_until(condition, seconds=5):
    deadline = time.monotonic() + seconds
    while not condition() and time.monotonic() < deadline:
        time.sleep(0.05)
    return condition()


def kill_recorded(path):
    with suppress(FileNotFoundError, ValueError, ProcessLookupError):
        os.kill(int(path.read_text()), signal.SIGKILL)


def process_alive(pid):
    """A killed orphan may linger as a zombie until its new parent reaps it."""
    stat = Path('/proc') / str(pid) / 'stat'
    try:
        return stat.read_text().split(') ', 1)[1].split()[0] != 'Z'
    except (FileNotFoundError, ProcessLookupError):
        return False


def entry(index=0):
    return dict(project=PROJECT, test=f'Honua.Tests.Case.Test{index}', issue=index + 1,
                quarantined_at=NOW.isoformat(), expires_at=(NOW + timedelta(days=14)).isoformat())


def trx(path, cases):
    root = ET.Element('TestRun')
    results = ET.SubElement(root, 'Results')
    definitions = ET.SubElement(root, 'TestDefinitions')
    for index, (name, outcome) in enumerate(cases):
        identity = str(index)
        ET.SubElement(results, 'UnitTestResult', testId=identity, testName=name, outcome=outcome)
        definition = ET.SubElement(definitions, 'UnitTest', id=identity)
        ET.SubElement(definition, 'TestMethod', className='Honua.Tests.Case', name=name.split('(')[0])
    ET.SubElement(ET.SubElement(root, 'ResultSummary'), 'Counters',
                  total=str(len(cases)), executed=str(sum(o != 'NotExecuted' for _, o in cases)),
                  passed=str(sum(o == 'Passed' for _, o in cases)), failed=str(sum(o == 'Failed' for _, o in cases)))
    ET.ElementTree(root).write(path)


class PolicyTests(unittest.TestCase):
    def test_expired_entries_regate_and_capacity_is_enforced(self):
        self.assertEqual(1, len(q.active_entries([entry()], NOW)))
        self.assertEqual([], q.active_entries([entry()], NOW + timedelta(days=14)))
        with self.assertRaises(ValueError):
            q.active_entries([entry(i) for i in range(26)], NOW)

    def test_expired_retired_project_does_not_block_current_snapshot(self):
        retired = {**entry(), 'project': 'tests/Retired.Tests.csproj'}
        self.assertEqual([], q.active_entries([retired], NOW + timedelta(days=14)))
        with self.assertRaises(ValueError):
            q.active_entries([retired], NOW)

    def test_invalid_duplicate_or_extended_entries_are_rejected(self):
        bad_values = [dict(test='A|FullyQualifiedName~B'), dict(project='../evil.csproj'),
                      dict(expires_at=(NOW + timedelta(days=15)).isoformat()), dict(issue=0),
                      dict(quarantined_at=(NOW + timedelta(hours=1)).isoformat())]
        for delta in bad_values:
            with self.subTest(delta=delta), self.assertRaises(ValueError):
                q.active_entries([{**entry(), **delta}], NOW)
        with self.assertRaises(ValueError):
            q.active_entries([entry(), entry()], NOW)

    def test_isolated_fast_gate_excludes_the_same_quarantined_method(self):
        catalog = module('catalog', 'test-projects.py')
        with tempfile.TemporaryDirectory() as directory:
            snapshot = Path(directory) / 'quarantine.json'
            current = datetime.now(timezone.utc)
            active = {**entry(), 'quarantined_at': current.isoformat(),
                      'expires_at': (current + timedelta(days=14)).isoformat()}
            snapshot.write_text(json.dumps({'schema': q.SCHEMA, 'entries': [active]}))
            with patch.dict(os.environ, {'HONUA_TEST_QUARANTINE_FILE': str(snapshot)}), \
                    patch.object(catalog.subprocess, 'run') as execute:
                catalog.execute_gate_fast(q.ROOT, [PROJECT])
            command = execute.call_args.args[0]
            self.assertEqual('(Tier=Fast)&FullyQualifiedName!=Honua.Tests.Case.Test0',
                             command[command.index('--filter') + 1])

    def test_exclusion_is_project_specific_and_exact(self):
        self.assertEqual('(Tier=Integration)&FullyQualifiedName!=Honua.Tests.Case.Test0',
                         q.exclude_filter('Tier=Integration', [entry()], PROJECT))
        self.assertEqual('Tier=Integration', q.exclude_filter('Tier=Integration', [entry()], 'other.csproj'))


class DuplicateCoverageTests(unittest.TestCase):
    def test_unfiltered_foundation_command_gets_exact_exclusion(self):
        command = ['dotnet', 'test', PROJECT]
        output = io.StringIO()
        with patch.dict(os.environ, {'HONUA_TEST_QUARANTINE_FILE': 'snapshot.json'}, clear=True), \
                patch.object(runner, 'load_snapshot', return_value=[entry()]), redirect_stdout(output):
            filtered = runner.snapshot_filter(command, PROJECT)
        self.assertEqual([*command, '--filter', 'FullyQualifiedName!=Honua.Tests.Case.Test0'], filtered)
        prefix, payload = output.getvalue().strip().split(' ', 1)
        self.assertEqual('HONUA_QUARANTINE_FILTER', prefix)
        evidence = json.loads(payload)
        self.assertEqual(PROJECT, evidence['project'])
        self.assertEqual(filtered[-1], evidence['effective_filter'])
        self.assertEqual([{key: entry()[key] for key in ('test', 'issue', 'expires_at')}],
                         evidence['exclusions'])

    def test_filter_evidence_only_lists_exclusions_for_the_executed_project(self):
        command = ['dotnet', 'test', PROJECT, '--filter', 'Tier=Fast|Tier=Unit']
        other = {**entry(1), 'project': 'other.csproj'}
        output = io.StringIO()
        with patch.dict(os.environ, {'HONUA_TEST_QUARANTINE_FILE': 'snapshot.json'}, clear=True), \
                patch.object(runner, 'load_snapshot', return_value=[other, entry()]), redirect_stdout(output):
            filtered = runner.snapshot_filter(command, PROJECT)
        evidence = json.loads(output.getvalue().split(' ', 1)[1])
        self.assertEqual('(Tier=Fast|Tier=Unit)&FullyQualifiedName!=Honua.Tests.Case.Test0', filtered[-1])
        self.assertEqual(filtered[-1], evidence['effective_filter'])
        self.assertEqual(['Honua.Tests.Case.Test0'], [item['test'] for item in evidence['exclusions']])


class RetryTests(unittest.TestCase):
    def compare(self, retry_cases):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        trx(root / 'first.xml', [('Stable', 'Passed'), ('Flaky(1)', 'Failed'), ('Flaky(2)', 'Failed')])
        trx(root / 'retry.xml', retry_cases)
        return q.retry_replacements(root / 'first.xml', root / 'retry.xml')

    def test_only_complete_actual_passing_retry_is_accepted(self):
        replacements = self.compare([('Flaky(1)', 'Passed'), ('Flaky(2)', 'Passed')])
        self.assertEqual(2, len(replacements))

    def test_missing_failed_skipped_unknown_and_unrelated_retry_cannot_pass(self):
        for cases in ([], [('Flaky(1)', 'Passed')], [('Flaky(1)', 'Passed'), ('Flaky(2)', 'Failed')],
                      [('Flaky(1)', 'Passed'), ('Flaky(2)', 'NotExecuted')],
                      [('Flaky(1)', 'Passed'), ('Flaky(2)', 'Error')], [('Other', 'Passed')]):
            with self.subTest(cases=cases), self.assertRaises(ValueError):
                self.compare(cases)

    def test_ambiguous_theory_rows_cannot_hide_an_omitted_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            first, retry = Path(directory) / 'first.xml', Path(directory) / 'retry.xml'
            for original, repeated in (
                    ([('Flaky(...)', 'Failed'), ('Flaky(...)', 'Passed')], [('Flaky(...)', 'Passed')]),
                    ([('Flaky(...)', 'Failed')], [('Flaky(...)', 'Passed'), ('Flaky(...)', 'Passed')])):
                trx(first, original)
                trx(retry, repeated)
                with self.subTest(original=original), self.assertRaises(ValueError):
                    q.retry_replacements(first, retry)

    def test_unselected_passing_collisions_preserve_results_after_retry(self):
        with tempfile.TemporaryDirectory() as directory:
            first, retry, merged = (Path(directory) / name for name in ('first.xml', 'retry.xml', 'merged.xml'))
            trx(first, [('Stable(...)', 'Passed'), ('Stable(...)', 'Passed'), ('Flaky', 'Failed')])
            trx(retry, [('Flaky', 'Passed')])
            q.merge_retry(first, retry, merged)
            cases = q.read_cases(merged)
            self.assertEqual([('Stable(...)', 'Passed'), ('Stable(...)', 'Passed'), ('Flaky', 'Passed')],
                             [(case[1], case[2]) for case in cases])

    def test_selected_method_passing_sibling_collisions_remain_ambiguous(self):
        with tempfile.TemporaryDirectory() as directory:
            first, retry = Path(directory) / 'first.xml', Path(directory) / 'retry.xml'
            trx(first, [('Flaky(1)', 'Failed'), ('Flaky(...)', 'Passed'), ('Flaky(...)', 'Passed')])
            trx(retry, [('Flaky(1)', 'Passed')])
            with self.assertRaisesRegex(ValueError, 'ambiguous test-case identities'):
                q.retry_replacements(first, retry)

    def test_run_level_errors_cannot_be_reclassified_as_a_flake(self):
        for key in ('error', 'timeout', 'aborted', 'disconnected', 'notRunnable'):
            with self.subTest(key=key), tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / 'run.xml'
                trx(path, [('Flaky', 'Failed')])
                tree = ET.parse(path)
                tree.find('.//Counters').set(key, '1')
                tree.write(path)
                with self.assertRaises(ValueError):
                    q.read_cases(path)

    def test_xunit_failure_and_warning_messages_allow_retry_but_host_errors_do_not(self):
        messages = [('Error', '[xUnit.net 00:00:01.52]     Flaky [FAIL]', True),
                    ('Warning', "Data collector 'Blame': All tests finished", True),
                    ('Error', 'Test host crashed', False),
                    ('Error', '[xUnit.net 00:00:01.52] host crashed', False)]
        for outcome, text, accepted in messages:
            with self.subTest(text=text), tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / 'run.xml'
                trx(path, [('Flaky', 'Failed')])
                tree = ET.parse(path)
                info = ET.SubElement(ET.SubElement(tree.find('.//ResultSummary'), 'RunInfos'), 'RunInfo', outcome=outcome)
                ET.SubElement(info, 'Text').text = text
                tree.write(path)
                if accepted:
                    self.assertEqual('Failed', q.read_cases(path)[0][2])
                else:
                    with self.assertRaises(ValueError):
                        q.read_cases(path)

    def test_counter_tampering_cannot_supply_retry_evidence(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'bad.xml'
            trx(path, [('Flaky', 'Passed')])
            tree = ET.parse(path)
            tree.find('.//Counters').set('passed', '5')
            tree.write(path)
            with self.assertRaises(ValueError):
                q.read_cases(path)


class ProcessSnapshotTests(unittest.TestCase):
    def test_stalled_snapshot_preserves_outer_deadline_cleanup(self):
        with tempfile.TemporaryDirectory() as directory:
            fake = Path(directory) / 'ps'
            fake.write_text('#!/usr/bin/env python3\nimport time\ntime.sleep(30)\n')
            fake.chmod(0o755)
            with patch.dict(os.environ, {'PATH': f'{directory}:{os.environ["PATH"]}'}):
                RunnerTests().assert_timeout_cleanup(foreground=False)

    def test_missing_snapshot_preserves_group_identity(self):
        import shard_processes
        with patch.object(shard_processes.subprocess, 'check_output', side_effect=FileNotFoundError):
            self.assertEqual({1234}, shard_processes.descendant_pids(1234))

    def test_snapshot_survives_signal_to_supervisor_group(self):
        with tempfile.TemporaryDirectory() as directory:
            fake = Path(directory) / 'ps'
            real_ps = shutil.which('ps')
            fake.write_text('#!/usr/bin/env python3\n'
                            'import os, signal, sys\n'
                            'os.killpg(os.getpgid(os.getppid()), signal.SIGTERM)\n'
                            f'os.execv({real_ps!r}, [{real_ps!r}, *sys.argv[1:]])\n')
            fake.chmod(0o755)
            command = [sys.executable, '-c',
                       'import os, signal, sys; '
                       'signal.signal(signal.SIGTERM, lambda *_: None); '
                       'sys.path.insert(0, sys.argv[1]); '
                       'from shard_processes import descendant_pids; '
                       'assert os.getpid() in descendant_pids(os.getpid())',
                       str(Path(runner.__file__).parent)]
            with patch.dict(os.environ, {'PATH': f'{directory}:{os.environ["PATH"]}'}):
                result = subprocess.run(command, start_new_session=True, timeout=5,
                                        capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)


class RunnerTests(unittest.TestCase):
    def test_cancellation_does_not_reenter_an_active_child_wait(self):
        child = MagicMock(pid=1234)
        child.__enter__.return_value = child
        waiting = False
        cancelled = False

        def wait(timeout=None):
            nonlocal waiting, cancelled
            self.assertFalse(waiting, 'Cancellation reentered the active child wait')
            waiting = True
            if not cancelled:
                cancelled = True
                signal.raise_signal(signal.SIGTERM)
            waiting = False
            return 0

        child.wait.side_effect = wait
        with patch.object(runner.subprocess, 'Popen', return_value=child), \
                patch.object(runner, 'descendant_pids', return_value={1234}), \
                patch('shard_processes.descendant_depths', side_effect=lambda seeds, *_: dict(seeds)), \
                patch.object(runner.os, 'killpg'), patch.object(runner.os, 'kill'):
            self.assertEqual(-signal.SIGTERM, runner.call_test(['fixture']))

    def test_duplicate_gate_wrapper_cleans_up_term_ignoring_child(self):
        self.assert_timeout_cleanup(foreground=False)

    def test_foreground_timeout_kills_term_ignoring_test_group(self):
        self.assert_timeout_cleanup(foreground=True)

    def test_timeout_cleans_up_descendant_outside_inherited_group(self):
        self.assert_timeout_cleanup(foreground=False, descendant_setup='os.setsid()')

    def test_cleanup_kills_a_child_forked_after_the_first_snapshot(self):
        with tempfile.TemporaryDirectory() as directory:
            late = Path(directory) / 'late.pid'
            # The child forks a detached grandchild from its TERM handler, i.e. after the
            # supervisor's pre-TERM snapshot; killing only that snapshot orphans the grandchild.
            # The parent publishes the pid atomically, so a stopped grandchild cannot hide it.
            source = ('import os, pathlib, signal, sys, time\n'
                      'def spawn(*_):\n'
                      '    pid = os.fork()\n'
                      '    if pid == 0:\n'
                      '        os.setsid()\n'
                      '        time.sleep(30)\n'
                      '        os._exit(0)\n'
                      '    staging = pathlib.Path(sys.argv[1] + ".tmp")\n'
                      '    staging.write_text(str(pid))\n'
                      '    os.replace(staging, sys.argv[1])\n'
                      'signal.signal(signal.SIGTERM, spawn)\n'
                      'print("ready", flush=True)\n'
                      'while True:\n'
                      '    time.sleep(1)\n')
            real_kill = runner.kill_descendants

            def kill_after_fork(*parents):
                # Make "forked after the snapshot" a guarantee rather than a timing assumption.
                wait_until(late.exists)
                real_kill(*parents)

            with subprocess.Popen([sys.executable, '-c', source, str(late)], stdout=subprocess.PIPE) as child, \
                    patch.object(runner, 'kill_descendants', kill_after_fork):
                try:
                    self.assertEqual(b'ready\n', child.stdout.readline())
                    runner.terminate_test(child, signal.SIGTERM)
                    pid = int(late.read_text())
                    self.assertTrue(wait_until(lambda: not process_alive(pid)), f'grandchild {pid} survived cleanup')
                finally:
                    child.kill()
                    kill_recorded(late)

    def test_timeout_cleans_up_child_forked_after_process_snapshot(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            marker = root / 'snapshot'
            fake_ps = root / 'ps'
            real_ps = shutil.which('ps')
            fake_ps.write_text('#!/usr/bin/env python3\n'
                               'import pathlib, subprocess, sys\n'
                               f'listing = subprocess.check_output([{real_ps!r}, *sys.argv[1:]])\n'
                               f'pathlib.Path({str(marker)!r}).touch()\n'
                               'sys.stdout.buffer.write(listing)\n')
            fake_ps.chmod(0o755)
            before_fork = f'while not pathlib.Path({str(marker)!r}).exists(): time.sleep(0.01)\n'
            with patch.dict(os.environ, {'PATH': f'{directory}:{os.environ["PATH"]}'}):
                self.assert_timeout_cleanup(foreground=False, before_fork=before_fork)

    def assert_timeout_cleanup(self, foreground, descendant_setup='pass', before_fork=''):
        with tempfile.TemporaryDirectory() as directory:
            fake = Path(directory) / 'dotnet'
            fake.write_text('#!/usr/bin/env python3\n'
                            'import os, pathlib, signal, time\n'
                            'signal.signal(signal.SIGTERM, signal.SIG_IGN)\n'
                            + before_fork +
                            'is_child = os.fork() == 0\n'
                            f'if is_child: {descendant_setup}\n'
                            'suffix = ".descendant.pid" if is_child else ".pid"\n'
                            'pathlib.Path(__file__).with_suffix(suffix).write_text(str(os.getpid()))\n'
                            'time.sleep(30)\n')
            fake.chmod(0o755)
            def cleanup():
                for suffix in ('.pid', '.descendant.pid'):
                    path = fake.with_suffix(suffix)
                    if path.exists():
                        try:
                            os.kill(int(path.read_text()), signal.SIGKILL)
                        except ProcessLookupError:
                            # The timeout supervisor may already have reaped this process.
                            pass
            # Production grants a 30 s grace; 5 s keeps a loaded runner's interpreter start-up from
            # killing the supervisor mid-cleanup. A setsid descendant is still outside timeout's reach.
            command = ['timeout', *(['--foreground'] if foreground else []), '--kill-after=5', '1', sys.executable,
                       str(Path(runner.__file__).with_name('run-quarantine-filtered-tests.py')),
                       'dotnet', 'test', PROJECT]
            with patch.dict(os.environ, {'PATH': f'{directory}:{os.environ["PATH"]}',
                                         'HONUA_TEST_QUARANTINE_OBSERVE': 'true',
                                         'HONUA_SERVER_TEST_TIMEOUT_FOREGROUND': str(foreground).lower()}):
                try:
                    # Interpreter start-up on a loaded hosted runner can use most of a few seconds; a
                    # descendant that escaped the kill would still hold the pipe for its full 30 s sleep.
                    result = subprocess.run(command, timeout=20, capture_output=True)
                except BaseException:
                    cleanup()
                    raise
            self.assertEqual(124, result.returncode)
            # A process killed before it recorded its pid never reached the fork; any escapee
            # would still hold the captured pipe and time the run out above.
            recorded = [path for path in map(fake.with_suffix, ('.pid', '.descendant.pid')) if path.exists()]
            if not before_fork:
                # These fakes record both pids at start-up, well before the deadline.
                self.assertEqual(2, len(recorded), 'fake test never recorded its processes')
            for path in recorded:
                # A SIGKILLed process can show as running briefly while a loaded kernel tears it down.
                pid = int(path.read_text())
                self.assertTrue(wait_until(lambda: not process_alive(pid)), f'{path.name} {pid} survived cleanup')

    def test_retry_is_bounded_by_the_original_outer_timeout(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            first = root / 'first.trx'
            trx(first, [('Flaky', 'Failed')])
            fake = root / 'fake-test.py'
            fake.write_text('import pathlib, sys, time\n'
                            'root = pathlib.Path(__file__).parent\n'
                            'logger = sys.argv[sys.argv.index("--logger") + 1]\n'
                            'if "retry-attempt" in logger:\n'
                            '    time.sleep(30)\n'
                            'else:\n'
                            '    (root / "run.trx").write_bytes((root / "first.trx").read_bytes())\n'
                            '    sys.exit(1)\n')
            command = ['timeout', '--kill-after=1', '2', sys.executable, str(Path(runner.__file__)),
                       '--project', PROJECT, '--results', directory, '--log', 'run', '--',
                       sys.executable, str(fake), '--filter', 'Tier=Integration',
                       '--logger', 'trx;LogFileName=run.trx']
            result = subprocess.run(command, timeout=5, capture_output=True)
            self.assertEqual(124, result.returncode)
            self.assertTrue((root / 'run.first-attempt.xml').exists())
            self.assertFalse((root / 'run.flake-candidates.json').exists())

    def attempt(self, retry_cases, retry_code=0, enabled='true'):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        options = SimpleNamespace(project=PROJECT, output=root / 'run.trx', first=root / 'run.first-attempt.xml',
                                  retry=root / 'run.retry-attempt.xml', candidates=root / 'run.flake-candidates.json',
                                  command=['dotnet', 'test', PROJECT, '--filter', 'Tier=Integration',
                                           '--logger', 'trx;LogFileName=run.trx'])
        def execute(command):
            if command == options.command:
                trx(options.output, [('Stable', 'Passed'), ('Flaky(1)', 'Failed')])
                return 1
            if retry_cases is not None:
                trx(options.retry, retry_cases)
            return retry_code
        environment = {'HONUA_SERVER_TEST_RETRY_FAILED': enabled}
        with patch.dict(os.environ, environment, clear=True), patch.object(runner, 'call_test', side_effect=execute) as call:
            code = runner.run(options)
        return code, options, call

    def test_complete_retry_preserves_raw_evidence_and_final_counts(self):
        code, options, calls = self.attempt([('Flaky(1)', 'Passed')])
        self.assertEqual(0, code)
        self.assertEqual(2, calls.call_count)
        self.assertIn('(Tier=Integration)&(FullyQualifiedName=Honua.Tests.Case.Flaky)', calls.call_args.args[0])
        self.assertEqual(['Passed', 'Passed'], [case[2] for case in q.read_cases(options.output)])
        self.assertEqual(['Passed', 'Failed'], [case[2] for case in q.read_cases(options.first)])
        self.assertEqual(1, len(publisher.candidate_entries(options.output.parent)))

    def test_partial_retry_and_retry_process_failures_remain_red(self):
        for cases, exit_code in ((None, 0), ([], 0), ([('Other', 'Passed')], 0),
                                 ([('Flaky(1)', 'Failed')], 1), ([('Flaky(1)', 'Passed')], 124)):
            with self.subTest(cases=cases, exit_code=exit_code):
                code, options, calls = self.attempt(cases, exit_code)
                self.assertNotEqual(0, code)
                self.assertEqual(2, calls.call_count)
                self.assertFalse(options.candidates.exists())

    def test_retry_annotations_name_the_tests_and_the_verdict(self):
        for cases, exit_code, verdict in (([('Flaky(1)', 'Passed')], 0, '::warning::HONUA_SHARD_FLAKE_CANDIDATE'),
                                          ([('Flaky(1)', 'Failed')], 1, '::error::HONUA_SHARD_RETRY_FAILED')):
            with self.subTest(verdict=verdict), redirect_stdout(io.StringIO()) as output:
                self.attempt(cases, exit_code)
            lines = output.getvalue().splitlines()
            self.assertIn('Honua.Tests.Case.Flaky', next(line for line in lines if 'Retrying 1 failed' in line))
            self.assertIn('Honua.Tests.Case.Flaky', next(line for line in lines if line.startswith(verdict)))

    def test_retry_annotation_bounds_the_named_tests(self):
        failed = [(f'Honua.Tests.Case.T{index}', '', 'Failed') for index in range(7)]
        self.assertEqual('Honua.Tests.Case.T0, Honua.Tests.Case.T1, Honua.Tests.Case.T2, Honua.Tests.Case.T3, '
                         'Honua.Tests.Case.T4 and 2 more', runner.describe(failed))

    def test_observation_mode_keeps_the_first_failure(self):
        code, options, calls = self.attempt([('Flaky(1)', 'Passed')], enabled='false')
        self.assertEqual(1, code)
        self.assertEqual(1, calls.call_count)
        self.assertFalse(options.candidates.exists())

    def test_publisher_rejects_changed_raw_evidence(self):
        _, options, _ = self.attempt([('Flaky(1)', 'Passed')])
        options.retry.write_text('changed')
        with self.assertRaisesRegex(ValueError, 'digest mismatch'):
            publisher.candidate_entries(options.output.parent)


class PublisherTests(unittest.TestCase):
    def publish(self, active, existing=None):
        candidate = dict(project=PROJECT, test='Honua.Tests.Case.Flaky')
        key = publisher.title(candidate)
        with patch.object(publisher, 'candidate_entries', return_value={key: candidate}), \
                patch.object(publisher, 'ensure_labels'), \
                patch.object(publisher, 'issues', return_value=existing or []), \
                patch.object(publisher, 'current_entries', return_value=active), \
                patch.dict(os.environ, {'GITHUB_REPOSITORY': 'example/repo', 'QUARANTINE_EVIDENCE_URL': 'https://example.com/run'}), \
                patch.object(publisher, 'api') as api:
            publisher.publish(Path('.'))
        return api

    def test_cap_files_issue_without_excluding_a_twenty_sixth_test(self):
        api = self.publish([entry(i) for i in range(25)])
        self.assertEqual([publisher.LABEL], api.call_args.args[1]['labels'])

    def test_existing_issue_is_reused_and_active_expiry_is_not_extended(self):
        candidate = dict(project=PROJECT, test='Honua.Tests.Case.Flaky')
        issue = dict(title=publisher.title(candidate), number=123, user=dict(login='github-actions[bot]'))
        api = self.publish([], [issue])
        self.assertTrue(api.call_args.args[0].endswith('/issues/123'))
        self.assertEqual('open', api.call_args.args[1]['state'])
        api = self.publish([{**entry(), **candidate}], [issue])
        api.assert_not_called()

    def test_replayed_publication_does_not_reopen_closed_or_expired_issue(self):
        candidate = dict(project=PROJECT, test='Honua.Tests.Case.Flaky')
        issue = dict(title=publisher.title(candidate), number=123, user=dict(login='github-actions[bot]'),
                     body=publisher.issue_body(candidate, 'https://example.com/run'))
        self.publish([], [issue]).assert_not_called()
        issue['body'] = publisher.issue_body(candidate, 'https://example.com/new-run')
        self.assertEqual(1, self.publish([], [issue]).call_count)

    def test_pr_local_class_file_edit_skips_only_edited_test_class(self):
        edited = dict(project=PROJECT, test='Honua.Server.Tests.Features.Streaming.FeatureStreamEndpointsTests.Stream_Revoked')
        nested = dict(project=PROJECT, test='Honua.Server.Tests.Features.Streaming.FeatureStreamEndpointsTests+Nested.Case')
        mismatched = dict(project='tests/dotnet/Honua.Db.Postgres.Tests/Honua.Db.Postgres.Tests.csproj',
                          test='Honua.Db.Postgres.Tests.PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests.ReadFeatures')
        unrelated = dict(project=PROJECT, test='Honua.Server.Tests.Features.Wfs.OtherTests.UnrelatedFlake')
        candidates = {publisher.title(item): item for item in (edited, nested, mismatched, unrelated)}
        changed = {
            'tests/dotnet/Honua.Server.Tests/Features/Streaming/FeatureStreamEndpointsTests.Authorization.cs': None,
            'tests/dotnet/Honua.Db.Postgres.Tests/PostgresStorageMappedFeatureReader.NativeAttributesIntegrationTests.cs': None,
        }
        with patch.object(publisher, 'candidate_entries', return_value=candidates), \
                patch.object(publisher, 'ensure_labels'), \
                patch.object(publisher, 'issues', return_value=[]), \
                patch.object(publisher, 'current_entries', return_value=[]), \
                patch.dict(os.environ, {'GITHUB_REPOSITORY': 'example/repo', 'QUARANTINE_EVIDENCE_URL': 'https://example.com/run'}), \
                patch.object(publisher, 'api') as api:
            publisher.publish(Path('.'), changed_files=changed)
        self.assertEqual(1, api.call_count)
        self.assertEqual(publisher.title(unrelated), api.call_args.args[1]['title'])

    def test_pr_local_guard_matches_patch_declaration_and_fails_closed_without_patch(self):
        guard = module('guard', 'quarantine_pr_guard.py')
        candidate = dict(project=PROJECT, test='Honua.Server.Tests.CustomTests.Flaky')
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.assertTrue(guard.test_class_edited(
                candidate, {'tests/dotnet/Honua.Server.Tests/NewPartial.cs': '+public partial class CustomTests {}'}, root))
            self.assertFalse(guard.test_class_edited(
                candidate, {'tests/dotnet/Honua.Server.Tests/NewOther.cs': '+public class OtherTests {}'}, root))
            self.assertTrue(guard.test_class_edited(
                candidate, {'tests/dotnet/Honua.Server.Tests/UnmappedNew.cs': None}, root))


class GitHubApiTests(unittest.TestCase):
    ENDPOINT = 'repos/example/repo/issues?labels=ci-flake-quarantine'

    def call(self, outcomes, payload=None):
        results = [subprocess.CompletedProcess([], code, stdout, stderr) for code, stdout, stderr in outcomes]
        with patch.object(publisher.subprocess, 'run', side_effect=results) as execute, \
                patch.object(publisher.time, 'sleep'):
            try:
                return publisher.api(self.ENDPOINT, payload), execute
            except publisher.GitHubApiError as error:
                return error, execute

    def test_transient_read_failure_is_retried(self):
        result, execute = self.call([(1, '', 'HTTP 502: Bad Gateway'), (0, '[]', '')])
        self.assertEqual([], result)
        self.assertEqual(2, execute.call_count)

    def test_exhausted_read_reports_sanitized_stderr(self):
        failure = (1, '', 'HTTP 401: Bad credentials ghs_abcdefghijklmnopqrstuvwxyz0123456789')
        error, execute = self.call([failure] * publisher.API_READ_ATTEMPTS)
        self.assertEqual(publisher.API_READ_ATTEMPTS, execute.call_count)
        self.assertIn('HTTP 401: Bad credentials', str(error))
        self.assertIn(self.ENDPOINT, str(error))
        self.assertNotIn('ghs_abcdef', str(error))

    def test_failed_write_is_not_repeated(self):
        error, execute = self.call([(1, '', 'HTTP 502: Bad Gateway')], payload={'title': 'flaky'})
        self.assertEqual(1, execute.call_count)
        self.assertIn('HTTP 502', str(error))

    def test_timed_out_read_is_retried(self):
        with patch.object(publisher.subprocess, 'run',
                          side_effect=[subprocess.TimeoutExpired('gh', 1), subprocess.CompletedProcess([], 0, '[]', '')]), \
                patch.object(publisher.time, 'sleep'):
            self.assertEqual([], publisher.api(self.ENDPOINT))

    def test_read_retries_tolerate_a_multi_minute_outage(self):
        failure = subprocess.CompletedProcess([], 1, '', 'No server is currently available to service your request')
        sleeps = []
        with patch.object(publisher.subprocess, 'run', return_value=failure), \
                patch.object(publisher.time, 'sleep', side_effect=sleeps.append):
            with self.assertRaises(publisher.GitHubApiError):
                publisher.api(self.ENDPOINT)
        self.assertGreaterEqual(sum(sleeps), 180)

    def test_snapshot_allow_unavailable_falls_back_to_empty_quarantine_and_warns(self):
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory) / 'quarantine.json'
            summary = Path(directory) / 'summary.md'
            err = io.StringIO()
            with patch.object(publisher, 'current_entries', side_effect=publisher.GitHubApiError('HTTP 503')), \
                    patch.dict(os.environ, {'GITHUB_STEP_SUMMARY': str(summary)}), \
                    patch.object(sys, 'argv', ['quarantine-issues.py', 'snapshot', '--allow-unavailable', '--output', str(out)]), \
                    patch.object(sys, 'stderr', err):
                publisher.main()
            data = json.loads(out.read_text())
            self.assertEqual(q.SCHEMA, data['schema'])
            self.assertEqual([], data['entries'])
            self.assertTrue(data.get('unavailable'))
            self.assertIn('empty quarantine', err.getvalue().lower())
            self.assertIn('empty quarantine', summary.read_text().lower())

    def test_workflows_load_quarantine_once_per_run_and_pass_it_to_shards(self):
        import yaml
        workflows_dir = Path(__file__).resolve().parents[2] / '.github/workflows'
        ci = yaml.load((workflows_dir / 'ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        self.assertIn('quarantine-issues.py snapshot --allow-unavailable',
                      '\n'.join(s.get('run', '') for s in ci['jobs']['changes']['steps']))
        self.assertIn('quarantine_json', ci['jobs']['changes']['outputs'])
        for job_name in ('dotnet-foundation-family-tests', 'server-tests', 'worker-gdal-tests', 'postgres-compat'):
            runs = '\n'.join(s.get('run', '') for s in ci['jobs'][job_name]['steps'])
            self.assertNotIn('quarantine-issues.py', runs, job_name)

        pr_gate = yaml.load((workflows_dir / 'pr-gate.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        loader = pr_gate['jobs']['flake-quarantine']
        self.assertEqual({'contents': 'read', 'issues': 'read'}, loader['permissions'])
        worst_case_seconds = (
            publisher.API_READ_ATTEMPTS * publisher.API_TIMEOUT_SECONDS
            + sum(min(publisher.API_RETRY_BACKOFF_SECONDS * (2 ** (i - 1)), publisher.API_MAX_RETRY_BACKOFF_SECONDS)
                  for i in range(1, publisher.API_READ_ATTEMPTS))
        )
        self.assertGreaterEqual(int(loader['timeout-minutes']) * 60 - worst_case_seconds, 120)
        self.assertIn('quarantine-issues.py snapshot --allow-unavailable',
                      '\n'.join(s.get('run', '') for s in loader['steps']))
        self.assertIn('quarantine_json', loader['outputs'])
        self.assertNotIn('quarantine-issues.py',
                         '\n'.join(s.get('run', '') for s in pr_gate['jobs']['runner-select']['steps']))
        for job_name in ('fast-tests', 'fast-server-tests', 'affected-shard', 'affected-shard-held', 'postgres-compat'):
            job = pr_gate['jobs'][job_name]
            needs = job['needs'] if isinstance(job['needs'], list) else [job['needs']]
            self.assertIn('flake-quarantine', needs, job_name)
            runs = '\n'.join(s.get('run', '') for s in job['steps'])
            self.assertNotIn('quarantine-issues.py', runs, job_name)


class QuarantineWorkflowScheduleTests(unittest.TestCase):
    def test_schedule_runs_every_six_hours(self):
        import yaml
        workflow_path = Path(__file__).resolve().parents[2] / '.github/workflows/flake-quarantine.yml'
        workflow = yaml.load(workflow_path.read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        schedule = workflow['on']['schedule']
        self.assertEqual([{'cron': '0 */6 * * *'}], schedule)


if __name__ == '__main__':
    unittest.main()
