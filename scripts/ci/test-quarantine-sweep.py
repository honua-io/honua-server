#!/usr/bin/env python3
"""Coalesced, failed and rerun completions must retain their publication evidence."""
from contextlib import redirect_stdout
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import stat
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
SPEC = importlib.util.spec_from_file_location('sweep', Path(__file__).with_name('quarantine-sweep.py'))
sweep = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(sweep)
REPOSITORY = 'example/repo'
SINCE = '2026-11-14T00:00:00Z'


def artifact(identity, run=10, **options):
    shard, attempt = options.get('shard', 'integration'), options.get('attempt', 1)
    return dict(id=identity, name=f'pr-gate-affected-shard-{shard}-attempt-{attempt}',
                created_at=SINCE, expired=False, size_in_bytes=100,
                workflow_run=dict(id=run, repository_id=1, head_repository_id=1))


def source(identity=10, **changes):
    return dict(id=identity, run_attempt=2, path='.github/workflows/pr-gate.yml',
                head_repository=dict(full_name=REPOSITORY), head_branch='trunk', status='completed', conclusion='success',
                updated_at='2026-11-15T00:00:00Z', html_url=f'https://github.com/{REPOSITORY}/actions/runs/{identity}',
                **changes)


def cursor(ids=()):
    return dict(schema=sweep.SCHEMA, since=SINCE, artifact_ids=list(ids))


class SweepTests(unittest.TestCase):
    def setUp(self):
        self.environment = patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY, 'QUARANTINE_DEFAULT_BRANCH': 'trunk'})
        self.environment.start()
        self.addCleanup(self.environment.stop)

    def execute(self, artifacts, runs=None, previous=None):
        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / 'cursor.json'
            with patch.object(sweep, 'utc_now', return_value=sweep.timestamp('2026-11-16T00:00:00Z')), \
                    patch.object(sweep, 'load_cursor', return_value=previous or cursor()), \
                    patch.object(sweep, 'source_runs', return_value=[run for run in (runs or {}).values()
                        if sweep.trusted(run, sweep.SOURCES) and run['status'] == 'completed'
                        and run['conclusion'] in {'success', 'failure'}
                        and sweep.timestamp(run['updated_at']) >= sweep.timestamp((previous or cursor())['since'])]), \
                    patch.object(sweep, 'inventory', side_effect=lambda path, key:
                        [item for item in artifacts if item['workflow_run']['id'] == int(path.split('/')[2])]), \
                    patch.object(sweep, 'api', side_effect=lambda path: (runs or {})[int(path.split('/')[2])]), \
                    patch.object(sweep, 'publish_run') as publish:
                sweep.sweep(checkpoint)
            return json.loads(checkpoint.read_text()), publish

    def test_replaced_pending_events_are_all_published_by_next_sweep(self):
        evidence = [artifact(1, 10), artifact(2, 11), artifact(3, 12)]
        state, publish = self.execute(evidence, {i: source(i) for i in (10, 11, 12)})
        self.assertEqual([1, 2, 3], state['artifact_ids'])
        self.assertEqual([10, 11, 12], [call.args[0]['id'] for call in publish.call_args_list])
        _, replay = self.execute(evidence, previous=state)
        replay.assert_not_called()

    def test_failure_leaves_checkpoint_uncommitted_and_retry_replays(self):
        evidence = [artifact(1), artifact(2, 11)]
        runs = {10: source(), 11: source(11)}
        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / 'cursor.json'
            with patch.object(sweep, 'utc_now', return_value=sweep.timestamp('2026-11-16T00:00:00Z')), \
                    patch.object(sweep, 'load_cursor', return_value=cursor()), \
                    patch.object(sweep, 'inventory', return_value=evidence), \
                    patch.object(sweep, 'source_runs', return_value=[source()]), \
                    patch.object(sweep, 'api', return_value=source()), \
                    patch.object(sweep, 'publish_run', side_effect=RuntimeError('API unavailable')), \
                    self.assertRaises(RuntimeError):
                sweep.sweep(checkpoint)
            self.assertFalse(checkpoint.exists())
        state, publish = self.execute(evidence, runs)
        self.assertEqual([1, 2], state['artifact_ids'])
        self.assertEqual(2, publish.call_count)

    def test_incomplete_source_is_revisited_and_old_run_rerun_is_discovered(self):
        # Source creation time is deliberately old; only completion matters.
        evidence = [artifact(1)]
        pending = source(); pending['status'] = 'in_progress'
        state, publish = self.execute(evidence, {10: pending})
        self.assertEqual([], state['artifact_ids'])
        publish.assert_not_called()
        rerun = source(created_at='2020-01-01T00:00:00Z')
        rerun['updated_at'] = state['since']
        state, publish = self.execute(evidence, {10: rerun}, previous=state)
        self.assertEqual([1], state['artifact_ids'])
        self.assertEqual(1, publish.call_count)

    def test_untrusted_cancelled_and_pre_marker_sources_never_publish(self):
        runs = {10: source(), 11: source(11), 12: source(12), 13: source(13)}
        runs[10]['head_repository'] = dict(full_name='fork/repo')
        runs[11]['path'] = '.github/workflows/untrusted.yml'
        runs[12]['conclusion'] = 'cancelled'
        runs[13]['updated_at'] = '2026-11-13T23:59:59Z'
        state, publish = self.execute([artifact(i, i) for i in runs], runs)
        publish.assert_not_called()
        self.assertEqual([], state['artifact_ids'])

    def test_batch_cap_preserves_backlog_and_missing_artifacts_are_pruned(self):
        with patch.object(sweep, 'MAX_BATCH_RUNS', 1):
            state, publish = self.execute([artifact(1), artifact(2, 11)], {10: source(), 11: source(11)}, cursor([999]))
        self.assertEqual([1], state['artifact_ids'])
        self.assertEqual(1, publish.call_count)

    def test_a_sweep_out_of_time_saves_its_progress_and_the_next_one_continues(self):
        evidence = [artifact(1), artifact(2, 11), artifact(3, 12)]
        runs = {i: source(i) for i in (10, 11, 12)}
        clock = [sweep.timestamp('2026-11-16T00:00:00Z')]

        def slow_publish(*_):
            clock[0] += sweep.PUBLICATION_BUDGET / 2

        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / 'cursor.json'
            with patch.object(sweep, 'utc_now', side_effect=lambda: clock[0]), \
                    patch.object(sweep, 'load_cursor', return_value=cursor()), \
                    patch.object(sweep, 'source_runs', return_value=list(runs.values())), \
                    patch.object(sweep, 'inventory', side_effect=lambda path, key:
                        [item for item in evidence if item['workflow_run']['id'] == int(path.split('/')[2])]), \
                    patch.object(sweep, 'api', side_effect=lambda path: runs[int(path.split('/')[2])]), \
                    patch.object(sweep, 'publish_run', side_effect=slow_publish) as publish, \
                    redirect_stdout(io.StringIO()) as output:
                sweep.sweep(checkpoint)
            state = json.loads(checkpoint.read_text())
        self.assertEqual([10, 11], [call.args[0]['id'] for call in publish.call_args_list])
        self.assertEqual([1, 2], state['artifact_ids'])
        self.assertIn('::warning::The publication budget ran out; 1 source run(s)', output.getvalue())
        _, publish = self.execute(evidence, runs, state)
        self.assertEqual([12], [call.args[0]['id'] for call in publish.call_args_list])

    def test_the_job_outlasts_the_publication_budget(self):
        workflow = (Path(__file__).resolve().parents[2] / sweep.WORKFLOW).read_text()
        job_limit = int(re.search(r'^    timeout-minutes: (\d+)$', workflow, re.MULTILINE).group(1))
        self.assertGreaterEqual(job_limit * 60, 2 * sweep.PUBLICATION_BUDGET.total_seconds())

    def test_empty_runs_count_toward_budget_and_resume_equal_timestamp_backlog(self):
        runs = {i: source(i) for i in range(1, 1201)}
        with patch.object(sweep, 'MAX_BATCH_RUNS', 25):
            state, publish = self.execute([], runs)
            self.assertEqual(25, len(state['run_versions']))
            publish.assert_not_called()
            state, _ = self.execute([], runs, state)
        self.assertEqual(50, len(state['run_versions']))
        self.assertLessEqual(sweep.timestamp(state['since']), sweep.timestamp(source()['updated_at']))

    def test_default_batch_size_covers_peak_daily_volume_and_skips_expired_runs(self):
        self.assertGreaterEqual(sweep.MAX_BATCH_RUNS, 100)
        old = source(1)
        old['updated_at'] = '2026-11-01T00:00:00Z'
        fresh = source(2)
        fresh['updated_at'] = '2026-11-15T00:00:00Z'
        cutoff = sweep.timestamp('2026-11-09T00:00:00Z')
        selected = sweep.publication_batch([old, fresh], {}, cutoff=cutoff)
        self.assertEqual({2}, selected)

    def test_current_evidence_is_published_while_historical_backlog_advances(self):
        runs = {i: source(i) for i in range(1, 61)}
        for identity, run in runs.items():
            run['updated_at'] = f'2026-11-15T00:{identity - 1:02d}:00Z'
        evidence = [artifact(identity, identity) for identity in runs]
        with patch.object(sweep, 'MAX_BATCH_RUNS', 25):
            state, publish = self.execute(evidence, runs)
            published = {call.args[0]['id'] for call in publish.call_args_list}
            self.assertEqual(set(range(1, 6)) | set(range(41, 61)), published)
            self.assertEqual(25, publish.call_count)
            self.assertLessEqual(sweep.timestamp(state['since']), sweep.timestamp(runs[6]['updated_at']))

            # New completions must not displace the oldest unpublished evidence forever.
            for identity in range(61, 91):
                runs[identity] = source(identity)
                runs[identity]['updated_at'] = f'2026-11-15T01:{identity - 61:02d}:00Z'
                evidence.append(artifact(identity, identity))
            state, publish = self.execute(evidence, runs, state)
            published = {call.args[0]['id'] for call in publish.call_args_list}
            self.assertEqual(set(range(6, 11)) | set(range(71, 91)), published)
            self.assertEqual(25, publish.call_count)
            self.assertLessEqual(sweep.timestamp(state['since']), sweep.timestamp(runs[11]['updated_at']))

            observed = set(range(1, 11)) | set(range(41, 61)) | set(range(71, 91))
            for _ in range(3):
                state, publish = self.execute(evidence, runs, state)
                batch = {call.args[0]['id'] for call in publish.call_args_list}
                self.assertFalse(observed & batch)
                self.assertLessEqual(len(batch), 25)
                observed.update(batch)
        self.assertEqual(set(runs), observed)

    def test_rerun_started_after_discovery_never_consumes_new_attempt(self):
        listed = source()
        pending = dict(listed, status='in_progress', run_attempt=3)
        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / 'cursor.json'
            with patch.object(sweep, 'utc_now', return_value=sweep.timestamp('2026-11-16T00:00:00Z')), \
                    patch.object(sweep, 'load_cursor', return_value=cursor()), \
                    patch.object(sweep, 'source_runs', return_value=[listed]), \
                    patch.object(sweep, 'inventory', return_value=[artifact(3, attempt=3)]), \
                    patch.object(sweep, 'api', return_value=pending), \
                    patch.object(sweep, 'publish_run') as publish:
                sweep.sweep(checkpoint)
            state = json.loads(checkpoint.read_text())
        publish.assert_not_called()
        self.assertEqual([], state['artifact_ids'])
        self.assertEqual({}, state['run_versions'])
        state, publish = self.execute([artifact(3, attempt=3)], {10: dict(pending, status='completed')}, state)
        self.assertEqual([3], state['artifact_ids'])
        self.assertEqual(1, publish.call_count)

    def test_source_discovery_scans_old_creation_pages_and_only_source_workflows(self):
        old = source(created_at='2020-01-01T00:00:00Z')
        stale = source(11); stale['updated_at'] = '2020-01-01T00:00:00Z'
        fork = source(12); fork['head_repository'] = dict(full_name='fork/repo')
        with patch.object(sweep, 'inventory', return_value=[stale, fork, old]) as listing:
            self.assertEqual([10], [run['id'] for run in sweep.source_runs(SINCE)])
        self.assertEqual({('actions/workflows/ci.yml/runs', 'workflow_runs'),
                          ('actions/workflows/pr-gate.yml/runs', 'workflow_runs')},
                         {call.args for call in listing.call_args_list})

    def test_batch_cursor_does_not_skip_deferred_equal_timestamp_runs(self):
        evidence = [artifact(1), artifact(2, 11)]
        runs = {10: source(), 11: source(11)}
        with patch.object(sweep, 'MAX_BATCH_RUNS', 1):
            state, _ = self.execute(evidence, runs)
        self.assertLessEqual(sweep.timestamp(state['since']), sweep.timestamp(runs[11]['updated_at']))
        state, publish = self.execute(evidence, runs, state)
        self.assertEqual([11], [call.args[0]['id'] for call in publish.call_args_list])

    def test_newest_attempt_wins_even_when_artifact_ids_rank_differently(self):
        items = [artifact(100, attempt=1), artifact(10, attempt=2), artifact(11, shard='unit')]
        self.assertEqual({10, 11}, {item['id'] for item in sweep.newest_shards(items)})
        self.assertIn(10, sweep.candidates(items, {10, 11}))  # unseen older artifact is consumed, not replayed
        with patch.object(sweep, 'download') as download, patch.object(sweep.PUBLISHER, 'publish') as publish:
            sweep.publish_run(source(), items, {10, 11})
        download.assert_not_called()
        publish.assert_not_called()

    def test_publication_preserves_source_link_and_uses_artifact_ids_as_directories(self):
        with patch.object(sweep, 'download') as download, patch.object(sweep.PUBLISHER, 'publish') as publish:
            sweep.publish_run(source(), [artifact(42)], set())
        self.assertEqual('42', download.call_args.args[1].name)
        self.assertEqual(1, publish.call_count)
        self.assertEqual({}, publish.call_args.kwargs['changed_files'])
        self.assertTrue(os.environ['QUARANTINE_EVIDENCE_URL'].endswith('/runs/10/attempts/1'))

    def test_pr_run_passes_pr_changed_files_and_rejects_untied_or_stale_head_runs(self):
        pr_run = {**source(event='pull_request', head_sha='abc123',
                           pull_requests=[dict(number=9317, base=dict(ref='trunk'))]),
                  'head_branch': 'feat/stream'}
        pr_meta = dict(number=9317, base=dict(ref='trunk'), head=dict(sha='abc123'))
        files = [dict(filename='tests/FeatureStreamEndpointsTests.Authorization.cs',
                      previous_filename='tests/Old.cs', patch='+public partial class FeatureStreamEndpointsTests')]
        fake_api = lambda path: pr_meta if path == 'pulls/9317' else files
        with patch.object(sweep, 'api', side_effect=fake_api), \
                patch.object(sweep, 'download'), patch.object(sweep.PUBLISHER, 'publish') as publish:
            sweep.publish_run(pr_run, [artifact(50)], set())
        self.assertEqual(
            {'tests/FeatureStreamEndpointsTests.Authorization.cs': '+public partial class FeatureStreamEndpointsTests',
             'tests/Old.cs': '+public partial class FeatureStreamEndpointsTests'},
            publish.call_args.kwargs['changed_files'])

        stale_meta = dict(number=9317, base=dict(ref='trunk'), head=dict(sha='reverted999'))
        with patch.object(sweep, 'api', return_value=stale_meta), \
                patch.object(sweep, 'download') as download, patch.object(sweep.PUBLISHER, 'publish') as publish:
            sweep.publish_run(pr_run, [artifact(53)], set())
        download.assert_not_called()
        publish.assert_not_called()

        rejected = [
            {**source(event='push'), 'head_branch': 'feat/branch'},
            {**source(event='pull_request', pull_requests=[]), 'head_branch': 'feat/branch'},
            {**source(event='pull_request',
                      pull_requests=[dict(number=1, base=dict(ref='trunk')), dict(number=2, base=dict(ref='trunk'))]),
             'head_branch': 'feat/branch'},
            {**source(event='pull_request', head_sha='abc123', pull_requests=[dict(number=3, base=dict(ref='release/2026.1'))]),
             'head_branch': 'feat/branch'},
        ]
        for run in rejected:
            with self.subTest(run=run), patch.object(sweep, 'api', return_value=dict(base=dict(ref='release/2026.1'), head=dict(sha='abc123'))), \
                    patch.object(sweep, 'download') as download, patch.object(sweep.PUBLISHER, 'publish') as publish:
                sweep.publish_run(run, [artifact(51)], set())
            download.assert_not_called()
            publish.assert_not_called()

    def test_pr_run_with_truncated_file_list_fails_closed(self):
        pr_run = {**source(event='pull_request', head_sha='abc123',
                           pull_requests=[dict(number=9999, base=dict(ref='trunk'))]),
                  'head_branch': 'feat/huge'}
        pr_meta = dict(number=9999, base=dict(ref='trunk'), head=dict(sha='abc123'))
        full_page = [dict(filename=f'file_{i}.cs') for i in range(sweep.PAGE_SIZE)]
        fake_api = lambda path: pr_meta if path == 'pulls/9999' else full_page
        with patch.object(sweep, 'api', side_effect=fake_api), \
                patch.object(sweep, 'download') as download, patch.object(sweep.PUBLISHER, 'publish') as publish:
            sweep.publish_run(pr_run, [artifact(52)], set())
        download.assert_not_called()
        publish.assert_not_called()


class CheckpointTests(unittest.TestCase):
    def test_legacy_success_reconciles_all_retained_backlog(self):
        run = source(event='workflow_run', created_at=SINCE)
        run['path'] = sweep.WORKFLOW
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY, 'QUARANTINE_DEFAULT_BRANCH': 'trunk'}), \
                patch.object(sweep, 'api', return_value={'workflow_runs': [run]}), \
                patch.object(sweep, 'inventory', side_effect=lambda path, key: [] if key == 'artifacts' else [{'conclusion': 'success'}]):
            self.assertEqual(dict(cursor(), since='1970-01-01T00:00:00Z'), sweep.load_cursor())

    def test_missing_new_checkpoint_fails_closed_instead_of_skipping_backlog(self):
        run = source(event='schedule', created_at=SINCE, display_title='Quarantine evidence sweep')
        run['path'] = sweep.WORKFLOW
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY, 'QUARANTINE_DEFAULT_BRANCH': 'trunk'}), \
                patch.object(sweep, 'api', return_value={'workflow_runs': [run]}), \
                patch.object(sweep, 'inventory', side_effect=lambda path, key: [] if key == 'artifacts' else [{'conclusion': 'success'}]), self.assertRaisesRegex(ValueError, 'checkpoint missing'):
            sweep.load_cursor()

    def test_successful_skipped_completion_does_not_hide_previous_checkpoint(self):
        skipped = source(event='workflow_run', display_title='Quarantine evidence sweep')
        skipped['path'] = sweep.WORKFLOW
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY, 'QUARANTINE_DEFAULT_BRANCH': 'trunk'}), \
                patch.object(sweep, 'api', return_value={'workflow_runs': [skipped, dict(skipped, id=11)]}), \
                patch.object(sweep, 'inventory', side_effect=[[], [{'conclusion': 'skipped'}],
                    [dict(artifact(2), name=sweep.CURSOR_PREFIX + '2')]]), \
                patch.object(sweep, 'download', side_effect=lambda item, root:
                    (root / 'quarantine-cursor.json').write_text(json.dumps(cursor([1])))):
            self.assertEqual(cursor([1]), sweep.load_cursor())

    def test_nondefault_dispatch_cannot_supply_checkpoint(self):
        run = source(event='workflow_dispatch'); run['path'] = sweep.WORKFLOW
        run['head_branch'] = 'feature/untrusted'
        trusted = dict(run, id=11, head_branch='trunk')
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY, 'QUARANTINE_DEFAULT_BRANCH': 'trunk'}), \
                patch.object(sweep, 'api', return_value={'workflow_runs': [run, trusted]}), \
                patch.object(sweep, 'cursor_from_run', return_value=cursor([1])) as read:
            self.assertEqual(cursor([1]), sweep.load_cursor())
            read.assert_called_once_with(trusted)
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY, 'QUARANTINE_DEFAULT_BRANCH': 'trunk'}), \
                self.assertRaisesRegex(ValueError, 'Untrusted'):
            sweep.cursor_from_run(run)

    def test_old_evidence_cannot_renew_legacy_quarantine_during_backfill(self):
        publisher = sweep.PUBLISHER
        entry = dict(project='tests/Honua.Core.Tests/Honua.Core.Tests.csproj', test='Example.Flaky')
        issue = dict(body=publisher.issue_body(entry, 'https://example.com/legacy-run'))
        with patch.dict(os.environ, {'QUARANTINE_EVIDENCE_CREATED_AT': '2020-01-01T00:00:00Z'}):
            self.assertTrue(publisher.repeats_evidence(issue, 'https://example.com/legacy-run/attempts/1'))
        with patch.dict(os.environ, {'QUARANTINE_EVIDENCE_CREATED_AT': '2099-01-01T00:00:00Z'}):
            self.assertFalse(publisher.repeats_evidence(issue, 'https://example.com/legacy-run/attempts/2'))

    def test_checkpoint_is_loaded_only_from_trusted_successful_publisher(self):
        run = source(event='workflow_run'); run['path'] = sweep.WORKFLOW
        def download(item, root):
            (root / 'quarantine-cursor.json').write_text(json.dumps(cursor([1])))
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY, 'QUARANTINE_DEFAULT_BRANCH': 'trunk'}), \
                patch.object(sweep, 'api', return_value={'workflow_runs': [run]}), \
                patch.object(sweep, 'inventory', return_value=[dict(artifact(2), name=sweep.CURSOR_PREFIX + '2')]), \
                patch.object(sweep, 'download', side_effect=download):
            self.assertEqual(cursor([1]), sweep.load_cursor())
            run['event'] = 'pull_request'
            with self.assertRaisesRegex(ValueError, 'Untrusted'):
                sweep.load_cursor()

    def test_inventory_is_paginated_and_capacity_overflow_fails_closed(self):
        with patch.object(sweep, 'api', side_effect=[
            dict(total_count=101, artifacts=[artifact(i) for i in range(1, 101)]),
            dict(total_count=101, artifacts=[artifact(101)]),
        ]):
            self.assertEqual(101, len(sweep.inventory('actions/artifacts', 'artifacts')))
        with patch.object(sweep, 'api', return_value=dict(total_count=sweep.MAX_PAGES * 100 + 1)), \
                self.assertRaisesRegex(ValueError, 'capacity'):
            sweep.inventory('actions/artifacts', 'artifacts')

    def test_inventory_fetches_bounded_parallel_pages_without_losing_order(self):
        barrier = threading.Barrier(8, timeout=2)
        active = 0
        peak = 0
        lock = threading.Lock()

        def page(path):
            nonlocal active, peak
            number = int(path.rsplit('=', 1)[1])
            if number > 1:
                with lock:
                    active += 1
                    peak = max(peak, active)
                barrier.wait()
                with lock:
                    active -= 1
            start = (number - 1) * 100
            return dict(total_count=850, artifacts=[dict(id=i) for i in range(start, min(start + 100, 850))])

        with patch.object(sweep, 'api', side_effect=page):
            items = sweep.inventory('actions/artifacts', 'artifacts')
        self.assertEqual(8, peak)
        self.assertEqual(list(range(850)), [item['id'] for item in items])

    def test_inventory_page_failure_leaves_checkpoint_unwritten(self):
        def page(path):
            if path.endswith('page=2'):
                raise RuntimeError('page unavailable')
            entries = [artifact(i) for i in range(1, 101)]
            # Discovery lists source runs first; serve the page under whichever key is listed.
            return dict(total_count=201, artifacts=entries, workflow_runs=entries)

        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / 'cursor.json'
            with patch.object(sweep, 'load_cursor', return_value=cursor()), \
                    patch.object(sweep, 'api', side_effect=page), \
                    patch.object(sweep, 'publish_run') as publish, \
                    self.assertRaisesRegex(RuntimeError, 'page unavailable'):
                sweep.sweep(checkpoint)
            self.assertFalse(checkpoint.exists())
            publish.assert_not_called()

    def test_inventory_upload_during_out_of_order_reads_leaves_checkpoint_unwritten(self):
        page_three_read = threading.Event()
        old = list(range(301, 0, -1))
        new = [302] + old

        def page(path):
            number = int(path.rsplit('=', 1)[1])
            if number == 1:
                snapshot = old
            elif number == 3:
                snapshot = old
                page_three_read.set()
            else:
                self.assertTrue(page_three_read.wait(2))
                snapshot = new
            start = (number - 1) * 100
            entries = [dict(id=i) for i in snapshot[start:start + 100]]
            return dict(total_count=len(snapshot), artifacts=entries, workflow_runs=entries)

        with tempfile.TemporaryDirectory() as directory:
            checkpoint = Path(directory) / 'cursor.json'
            with patch.object(sweep, 'load_cursor', return_value=cursor()), \
                    patch.object(sweep, 'api', side_effect=page), \
                    patch.object(sweep, 'publish_run') as publish, \
                    self.assertRaisesRegex(ValueError, 'changed during discovery'):
                sweep.sweep(checkpoint)
            self.assertFalse(checkpoint.exists())
            publish.assert_not_called()

    def test_inventory_restarts_once_when_a_new_run_changes_the_total(self):
        changed = threading.Event()

        def page(path):
            number = int(path.rsplit('=', 1)[1])
            if number == 2 and not changed.is_set():
                # A run created between the reads of pages 1 and 2.
                changed.set()
            total = 151 if changed.is_set() else 150
            identities = list(range(total))[(number - 1) * 100:number * 100]
            return dict(total_count=total, workflow_runs=[dict(id=i) for i in identities])

        output = io.StringIO()
        with patch.object(sweep, 'api', side_effect=page), redirect_stdout(output):
            items = sweep.inventory('actions/workflows/ci.yml/runs', 'workflow_runs')
        self.assertEqual(list(range(151)), [item['id'] for item in items])
        self.assertIn('restarting (attempt 2 of 3)', output.getvalue())

    def test_inventory_duplicate_across_pages_cannot_hide_a_missing_entry(self):
        with patch.object(sweep, 'api', side_effect=[
            dict(total_count=101, artifacts=[artifact(i) for i in range(100)]),
            dict(total_count=101, artifacts=[artifact(99)]),
        ]), self.assertRaisesRegex(ValueError, 'incomplete'):
            sweep.inventory('actions/artifacts', 'artifacts')

    def test_inventory_full_last_page_requires_empty_terminal_page(self):
        lock = threading.Lock()
        pages = []

        def page(path):
            number = int(path.rsplit('=', 1)[1])
            with lock:
                pages.append(number)
            return dict(total_count=200, artifacts=[dict(id=i) for i in range((number - 1) * 100, min(number * 100, 200))])

        with patch.object(sweep, 'api', side_effect=page):
            self.assertEqual(list(range(200)), [item['id'] for item in sweep.inventory('actions/artifacts', 'artifacts')])
        self.assertEqual(3, len(pages))
        self.assertEqual({1, 2, 3}, set(pages))

    def test_inventory_growth_beyond_capacity_in_later_page_fails_closed(self):
        def page(path):
            if path.endswith('page=1'):
                return dict(total_count=101, artifacts=[artifact(i) for i in range(100)])
            return dict(total_count=sweep.MAX_PAGES * 100 + 1, artifacts=[])

        with patch.object(sweep, 'api', side_effect=page), self.assertRaisesRegex(ValueError, 'capacity'):
            sweep.inventory('actions/artifacts', 'artifacts')

    def test_inventory_accepts_retained_repository_volume(self):
        count = 75855
        lock = threading.Lock()
        pages = []

        def page(path):
            number = int(path.rsplit('=', 1)[1])
            with lock:
                pages.append(number)
            start = (number - 1) * 100
            return dict(total_count=count, artifacts=[dict(id=i) for i in range(start, min(start + 100, count))])
        with patch.object(sweep, 'api', side_effect=page):
            items = sweep.inventory('actions/artifacts', 'artifacts')
        self.assertEqual(count, len(items))
        self.assertEqual(759, len(pages))
        self.assertEqual(set(range(1, 760)), set(pages))
        self.assertEqual(set(range(count)), {item['id'] for item in items})

    def test_archive_rejects_traversal_symlinks_and_expansion_overflow(self):
        for name, mode in (('../evil.flake-candidates.json', 0), ('/evil.retry-attempt.xml', 0),
                           ('link.first-attempt.xml', stat.S_IFLNK << 16)):
            with self.subTest(name=name), tempfile.TemporaryDirectory() as directory, \
                    zipfile.ZipFile(io.BytesIO(), 'w') as archive:
                item = zipfile.ZipInfo(name); item.external_attr = mode
                archive.writestr(item, 'bad')
                with self.assertRaisesRegex(ValueError, 'Unsafe'):
                    sweep.extract_proof(archive, Path(directory))
        with tempfile.TemporaryDirectory() as directory, zipfile.ZipFile(io.BytesIO(), 'w') as archive:
            archive.writestr('run.first-attempt.xml', '1234')
            with patch.object(sweep, 'MAX_EXPANDED_BYTES', 1), self.assertRaisesRegex(ValueError, 'extraction limit'):
                sweep.extract_proof(archive, Path(directory))

    def test_download_retries_transient_eof_timeout_and_truncated_zip(self):
        payload = io.BytesIO()
        with zipfile.ZipFile(payload, 'w') as archive:
            archive.writestr('quarantine-cursor.json', json.dumps(cursor([7])))
        valid_bytes = payload.getvalue()

        attempts = [0]
        truncated_attempt = 2

        def fake_run(_cmd, *, stdout, stderr, timeout):
            attempts[0] += 1
            if attempts[0] == 1:
                return sweep.subprocess.CompletedProcess(_cmd, 1, b'', b'unexpected EOF')
            if attempts[0] == truncated_attempt:
                stdout.write(valid_bytes[:10])
                return sweep.subprocess.CompletedProcess(_cmd, 0, b'', b'')
            stdout.write(valid_bytes)
            return sweep.subprocess.CompletedProcess(_cmd, 0, b'', b'')

        output = io.StringIO()
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY}), \
                tempfile.TemporaryDirectory() as directory, \
                patch.object(sweep.subprocess, 'run', side_effect=fake_run), \
                patch.object(sweep.time, 'sleep') as sleep, \
                redirect_stdout(output):
            sweep.download(artifact(99), Path(directory))
            extracted = json.loads((Path(directory) / 'quarantine-cursor.json').read_text())
        self.assertEqual(cursor([7]), extracted)
        self.assertEqual(3, attempts[0])
        self.assertEqual([10, 20], [call.args[0] for call in sleep.call_args_list])
        self.assertIn('retrying (attempt 2 of 3)', output.getvalue())

    def test_download_fails_closed_after_exhausting_retries_and_sanitizes_tokens(self):
        def fake_run(_cmd, *, stdout, stderr, timeout):
            return sweep.subprocess.CompletedProcess(_cmd, 1, b'', b'ghp_secret123456 unexpected EOF')

        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY}), \
                tempfile.TemporaryDirectory() as directory, \
                patch.object(sweep.subprocess, 'run', side_effect=fake_run) as run, \
                patch.object(sweep.time, 'sleep') as sleep:
            with self.assertRaises(sweep.PUBLISHER.GitHubApiError) as raised:
                sweep.download(artifact(101), Path(directory))
            self.assertFalse((Path(directory) / 'evidence.zip').exists())
        self.assertEqual(3, run.call_count)
        self.assertEqual(2, sleep.call_count)
        self.assertIn('[redacted]', str(raised.exception))
        self.assertNotIn('ghp_secret123456', str(raised.exception))

    def test_download_does_not_retry_timeout_past_budget_or_size_limit(self):
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY}), \
                tempfile.TemporaryDirectory() as directory, \
                patch.object(sweep.subprocess, 'run', side_effect=sweep.subprocess.TimeoutExpired(['gh'], 120)) as run, \
                patch.object(sweep.time, 'sleep') as sleep:
            with self.assertRaisesRegex(sweep.PUBLISHER.GitHubApiError, 'timed out'):
                sweep.download(artifact(102), Path(directory))
        self.assertEqual(3, run.call_count)
        self.assertEqual(2, sleep.call_count)

        oversized = dict(artifact(103), size_in_bytes=sweep.MAX_ZIP_BYTES + 1)
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': REPOSITORY}), \
                tempfile.TemporaryDirectory() as directory, \
                patch.object(sweep.subprocess, 'run') as run:
            with self.assertRaisesRegex(ValueError, 'download limit'):
                sweep.download(oversized, Path(directory))
        run.assert_not_called()


if __name__ == '__main__':
    unittest.main()
