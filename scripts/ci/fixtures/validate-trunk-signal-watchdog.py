#!/usr/bin/env python3
"""Execute the watchdog against isolated Actions and issue API responses."""

import json
from pathlib import Path
import subprocess
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]
DEFINITION = yaml.load(
    (ROOT / '.github/workflows/trunk-signal-watchdog.yml').read_text(),
    Loader=yaml.BaseLoader,
)
STEP = DEFINITION['jobs']['watch']['steps'][0]
RED_STEP = DEFINITION['jobs']['watch']['steps'][1]
WATCHDOG_HARNESS = r'''
const vm = require('node:vm');
const input = JSON.parse(process.argv[1]);
const now = Date.parse(input.now || '2026-11-11T12:00:00Z');
const calls = [];
const result = {status: 'completed', conclusion: 'success',
  updated_at: new Date(now - 3600000).toISOString(),
  html_url: 'https://example.test/result'};
const sandbox = {
  context: {repo: {owner: 'example', repo: 'server'}},
  Date: class extends Date { static now() { return now; } },
  process: {env: input.env},
  setTimeout(resolve, delay) { calls.push(['delay', delay]); resolve(); },
  core: {info() {}, warning(message) { calls.push(['warning', message]); },
    setFailed(message) { calls.push(['failed', message]); }},
  github: {rest: {
    actions: {async listJobsForWorkflowRun(params) {
      calls.push(['jobs', params]);
      const failures = input.jobErrors[`${params.run_id}:${params.page}`];
      if (failures?.length) {
        throw Object.assign(new Error('jobs request failed'), {status: failures.shift()});
      }
      const jobs = input.jobs[String(params.run_id)] || [];
      const start = (params.page - 1) * params.per_page;
      const end = start + params.per_page;
      const links = [];
      if (start > 0) links.push(`<https://example.test/jobs?page=${params.page - 1}>; rel="prev"`);
      if (end < jobs.length) links.push(`<https://example.test/jobs?page=${params.page + 1}>; rel="next"`);
      return {data: {jobs: jobs.slice(start, end)}, headers: {link: links.join(', ')}};
    }, async createWorkflowDispatch(params) { calls.push(['dispatch', params]); },
    async getWorkflowRunAttempt(params) {
      const run = input.runs.find(candidate => candidate.id === params.run_id);
      return {data: run.earlier_attempts[params.attempt_number - 1]};
    }, async listWorkflowRuns(params) {
      calls.push(['query', params]);
      return {data: {workflow_runs: params.event === 'schedule' ? input.scheduled : (input.runs || [result])}};
    }},
    issues: {
      async listForRepo() { return {data: input.issues}; },
      async create(params) { calls.push(['create', params]); },
      async createComment(params) { calls.push(['comment', params]); },
      async update(params) { calls.push(['update', params]); },
    },
  }},
};
vm.runInNewContext('(async () => {' + input.script + '})()', sandbox)
  .catch(error => { calls.push(['exception', error.message]); })
  .then(() => process.stdout.write(JSON.stringify(calls)));
'''


class WatchdogTests(unittest.TestCase):
    def run_watchdog(self, scheduled, **responses):
        payload = dict(scheduled=scheduled, issues=responses.get('issues', ()),
                       runs=responses.get('runs'), jobs=responses.get('jobs', {}),
                       jobErrors=responses.get('job_errors', {}),
                       env=STEP['env'], script=STEP['with']['script'])
        completed = subprocess.run(['node', '-e', WATCHDOG_HARNESS, json.dumps(payload)],
                                   text=True, capture_output=True, check=True)
        calls = json.loads(completed.stdout)
        if 'job_errors' not in responses:
            self.assertFalse(any(kind == 'exception' for kind, _ in calls), calls)
        return calls

    def test_queued_schedule_with_assigned_jobs_has_started(self):
        queued = {'id': 42, 'status': 'queued', 'run_started_at': '2026-11-11T11:00:00Z',
                  'updated_at': '2026-11-11T11:00:00Z'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={
            '42': [{'status': 'in_progress', 'runner_id': 12, 'started_at': '2026-11-11T11:01:00Z'}],
        })
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))
        self.assertEqual(sum(kind == 'jobs' for kind, _ in calls), 1)

    @staticmethod
    def recent_result():
        return {'status': 'completed', 'conclusion': 'success', 'updated_at': '2026-11-11T11:30:00Z'}

    def test_queued_job_timestamps_without_runner_do_not_prove_schedule_start(self):
        calls = self.run_watchdog([
            {'id': 42, 'status': 'queued', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], jobs={'42': [{'status': 'queued', 'runner_id': 0, 'started_at': '2026-11-11T11:01:00Z'}]})
        self.assertTrue(any(kind == 'failed' and '20 h' in value for kind, value in calls))

    def test_stalled_child_queue_still_alerts_after_schedule_starts(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T11:00:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'completed', 'runner_id': 12, 'started_at': '2026-11-11T11:01:00Z'},
            {'status': 'queued', 'runner_id': 0, 'started_at': '2026-11-11T11:02:00Z', 'name': 'Waiting shard'},
        ]})
        self.assertTrue(any(kind == 'failed' and 'Waiting shard' in value for kind, value in calls))
        self.assertFalse(any(kind == 'failed' and '20 h' in value for kind, value in calls))

    def test_cancellation_churn_still_alerts_with_fresh_result(self):
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], runs=[self.recent_result()] + [{'status': 'completed', 'conclusion': 'cancelled',
                                           'created_at': '2026-11-11T10:00:00Z'}] * 6)
        self.assertTrue(any(kind == 'failed' and '6 of the last 10' in value for kind, value in calls))

    def test_cancellations_a_later_full_run_covers_do_not_alert(self):
        superseded = [{'status': 'completed', 'conclusion': 'cancelled', 'display_title': 'CI affected ',
                       'created_at': '2026-11-11T10:00:00Z'}] * 4
        replaced = [{'status': 'completed', 'conclusion': 'cancelled', 'display_title': 'CI full ',
                     'created_at': '2026-11-11T10:30:00Z'}] * 3
        full = {'status': 'in_progress', 'conclusion': None, 'display_title': 'CI full ',
                'created_at': '2026-11-11T11:00:00Z', 'updated_at': '2026-11-11T11:00:00Z'}
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], runs=[full, self.recent_result()] + replaced + superseded)
        self.assertFalse(any(kind == 'failed' and 'were cancelled' in value for kind, value in calls))

    def test_a_later_full_run_without_a_result_covers_nothing(self):
        cancelled = [{'status': 'completed', 'conclusion': 'cancelled', 'display_title': 'CI affected ',
                      'created_at': '2026-11-11T10:00:00Z'}] * 6
        timed_out = {'status': 'completed', 'conclusion': 'timed_out', 'display_title': 'CI full ',
                     'created_at': '2026-11-11T11:00:00Z'}
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], runs=[timed_out, self.recent_result()] + cancelled)
        self.assertTrue(any(kind == 'failed' and '6 of the last 10' in value for kind, value in calls))

    def test_cancelled_full_runs_still_count_as_churn(self):
        cancelled_full = [{'status': 'completed', 'conclusion': 'cancelled', 'display_title': 'CI full ',
                           'created_at': '2026-11-11T10:00:00Z'}] * 6
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], runs=[self.recent_result()] + cancelled_full)
        self.assertTrue(any(kind == 'failed' and '6 of the last 10' in value for kind, value in calls))

    def test_cancellations_older_than_window_do_not_alert(self):
        # Trunk CI is sparse; ten runs can span a day. Churn that stopped hours ago must not keep
        # the watchdog red after later runs produced results.
        old = [{'status': 'completed', 'conclusion': 'cancelled', 'created_at': '2026-11-11T05:59:00Z'}]
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], runs=[self.recent_result()] + old * 8)
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_cancellation_window_boundary_counts_runs_inside_it(self):
        inside = [{'status': 'completed', 'conclusion': 'cancelled', 'created_at': '2026-11-11T06:00:00Z'}]
        outside = [{'status': 'completed', 'conclusion': 'cancelled', 'created_at': '2026-11-11T05:59:59Z'}]
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], runs=[self.recent_result()] + inside * 6 + outside * 3)
        self.assertTrue(any(kind == 'failed' and '6 of the last 10' in value and '6 h' in value
                            for kind, value in calls))

    def test_workflow_with_no_jobs_retains_queue_alert(self):
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'},
        ], runs=[self.recent_result(), {'id': 42, 'status': 'queued',
                                       'updated_at': '2026-11-11T11:00:00Z'}])
        self.assertTrue(any(kind == 'failed' and 'queued since' in value for kind, value in calls))

    def test_fresh_child_queue_does_not_inherit_old_workflow_timestamp(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'completed', 'runner_id': 12, 'started_at': '2026-11-11T11:01:00Z'},
            {'status': 'queued', 'runner_id': 0, 'started_at': '2026-11-11T11:50:00Z'},
        ]})
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))
        query = [value for kind, value in calls if kind == 'jobs']
        self.assertEqual(query[0]['filter'], 'latest')
        self.assertEqual(query[0]['per_page'], 25)

    def test_page_two_retry_keeps_schedule_start_and_queue_alert(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'queued', 'runner_id': 0, 'started_at': '2026-11-11T11:50:00Z'},
        ] * 25 + [
            {'status': 'in_progress', 'runner_id': 12, 'started_at': '2026-11-11T11:55:00Z'},
            {'status': 'queued', 'runner_id': 0, 'started_at': '2026-11-11T11:00:00Z',
             'name': 'Stalled shard'},
        ]}, job_errors={'42:2': [502]})
        self.assertEqual([value['page'] for kind, value in calls if kind == 'jobs'], [1, 2, 2])
        self.assertIn(['delay', 1000], calls)
        self.assertTrue(any(kind == 'warning' and 'page 2 (status 502)' in value for kind, value in calls))
        self.assertFalse(any(kind == 'exception' for kind, _ in calls))
        problems = [value for kind, value in calls if kind == 'failed']
        self.assertEqual(len(problems), 1)
        self.assertIn('Stalled shard', problems[0])
        self.assertNotIn('No scheduled full CI run', problems[0])

    def test_jobs_retry_exhaustion_and_nontransient_failure_stay_visible(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z'}
        for failures, delays in [([502, 503, 504], [1000, 2000]), ([403], [])]:
            with self.subTest(failures=failures):
                calls = self.run_watchdog([queued], job_errors={'42:1': failures})
                self.assertEqual(sum(kind == 'jobs' for kind, _ in calls), len(failures))
                self.assertEqual([value for kind, value in calls if kind == 'delay'], delays)
                self.assertIn(['exception', f'Actions jobs API for run 42, page 1 (status {failures[-1]}): '
                               'jobs request failed'], calls)
                self.assertFalse(any(kind in {'create', 'comment', 'update'} for kind, _ in calls))

    def test_full_crons_are_twice_daily_off_hour(self):
        ci = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)
        self.assertEqual(ci['on']['schedule'], [{'cron': '23 7 * * *'}, {'cron': '23 13 * * *'}])

    def test_long_daily_gap_allows_scheduled_start_and_result_latency(self):
        # The 13:23-to-07:23 UTC gap is 18 h, plus up to 4 h for a result.
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-10T18:01:00Z'},
        ], runs=[{'status': 'completed', 'conclusion': 'success',
                  'updated_at': '2026-11-10T14:01:00Z'}])
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_missing_schedule_fails_despite_recent_affected_result(self):
        calls = self.run_watchdog([])
        self.assertTrue(any(kind == 'failed' and '20 h' in value for kind, value in calls))
        query = [value for kind, value in calls if kind == 'query' and value.get('event') == 'schedule']
        self.assertEqual(len(query), 1)
        self.assertEqual(query[0]['branch'], 'trunk')
        self.assertTrue(any(kind == 'create' for kind, _ in calls))

    def test_only_a_real_recent_start_recovers(self):
        for run in [
            {'status': 'completed', 'run_started_at': '2026-11-10T15:59:59Z'},
            {'status': 'queued', 'run_started_at': '2026-11-11T11:00:00Z'},
            {'status': 'pending', 'run_started_at': '2026-11-11T11:00:00Z'},
            {'status': 'waiting', 'run_started_at': '2026-11-11T11:00:00Z'},
            {'status': 'in_progress', 'run_started_at': None},
            {'status': 'in_progress', 'run_started_at': '2026-11-12T11:00:00Z'},
        ]:
            with self.subTest(run=run):
                calls = self.run_watchdog([run], issues=[{'number': 1, 'title': STEP['env']['ISSUE_TITLE']}])
                self.assertTrue(any(kind == 'failed' for kind, _ in calls))
                self.assertFalse(any(kind == 'update' for kind, _ in calls))

    def test_recent_scheduled_start_closes_existing_issue(self):
        calls = self.run_watchdog([
            {'status': 'in_progress', 'run_started_at': '2026-11-10T22:00:00Z'}
        ], issues=[{'number': 1, 'title': STEP['env']['ISSUE_TITLE']}])
        self.assertIn(['update', {'owner': 'example', 'repo': 'server', 'issue_number': 1, 'state': 'closed'}], calls)
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_idle_trunk_does_not_require_continuous_results(self):
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T09:00:00Z'}
        ], runs=[{'status': 'completed', 'conclusion': 'success', 'updated_at': '2026-11-11T09:00:00Z'}])
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_latest_completion_and_current_queue_attempt_are_used(self):
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'}
        ], runs=[
            {'status': 'completed', 'conclusion': 'success', 'updated_at': '2026-11-11T08:00:00Z'},
            {'status': 'completed', 'conclusion': 'success', 'updated_at': '2026-11-11T11:00:00Z'},
            {'status': 'queued', 'created_at': '2026-11-10T09:00:00Z', 'updated_at': '2026-11-11T11:59:00Z'},
        ])
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_fresh_schedule_does_not_hide_stuck_run(self):
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'}
        ], runs=[
            {'status': 'completed', 'conclusion': 'success', 'updated_at': '2026-11-11T05:00:00Z'},
            {'id': 42, 'status': 'in_progress', 'run_started_at': '2026-11-11T07:00:00Z',
             'html_url': 'https://example.test/stuck'},
        ], jobs={'42': [
            {'status': 'in_progress', 'runner_id': 12, 'started_at': '2026-11-11T07:59:59Z'},
            {'status': 'completed', 'runner_id': 13, 'started_at': '2026-11-11T08:10:00Z'},
        ]})
        self.assertTrue(any(kind == 'failed' and '4 h' in value and 'example.test/stuck' in value
                            for kind, value in calls))

    def test_run_waiting_behind_concurrency_is_not_stuck(self):
        # ci.yml serialises trunk full runs; a second one stays pending (no runner) for the whole
        # first run. Its age only counts from the first job that got a runner.
        calls = self.run_watchdog([
            {'status': 'in_progress', 'run_started_at': '2026-11-11T10:00:00Z'}
        ], runs=[
            {'status': 'completed', 'conclusion': 'success', 'updated_at': '2026-11-11T05:00:00Z'},
            {'id': 43, 'status': 'pending', 'run_started_at': '2026-11-11T06:00:00Z'},
            {'id': 44, 'status': 'in_progress', 'run_started_at': '2026-11-11T06:00:00Z'},
        ], jobs={'44': [
            {'status': 'queued', 'runner_id': 0, 'started_at': '2026-11-11T06:00:00Z'},
            {'status': 'in_progress', 'runner_id': 12, 'started_at': '2026-11-11T09:00:00Z'},
        ]})
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_rerun_of_failed_jobs_counts_from_the_new_attempt(self):
        # "Re-run failed jobs" keeps attempt-1 jobs (with runners and old start times) in the latest
        # job list; run_started_at resets to the new attempt's start.
        calls = self.run_watchdog([
            {'status': 'in_progress', 'run_started_at': '2026-11-11T11:30:00Z'}
        ], runs=[
            {'status': 'completed', 'conclusion': 'failure', 'updated_at': '2026-11-11T05:00:00Z'},
            {'id': 45, 'status': 'in_progress', 'run_attempt': 2, 'run_started_at': '2026-11-11T11:30:00Z'},
        ], jobs={'45': [
            {'status': 'completed', 'runner_id': 12, 'run_attempt': 1, 'started_at': '2026-11-11T06:00:00Z'},
            {'status': 'in_progress', 'runner_id': 13, 'run_attempt': 2, 'started_at': '2026-11-11T11:31:00Z'},
        ]})
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_rerun_pending_behind_concurrency_is_not_stuck(self):
        calls = self.run_watchdog([
            {'status': 'in_progress', 'run_started_at': '2026-11-11T11:30:00Z'}
        ], runs=[
            {'status': 'completed', 'conclusion': 'failure', 'updated_at': '2026-11-11T05:00:00Z'},
            {'id': 46, 'status': 'pending', 'run_attempt': 2, 'run_started_at': '2026-11-11T07:00:00Z'},
        ], jobs={'46': [
            {'status': 'completed', 'runner_id': 12, 'run_attempt': 1, 'started_at': '2026-11-11T03:00:00Z'},
            {'status': 'queued', 'runner_id': 0, 'run_attempt': 2, 'started_at': '2026-11-11T07:00:00Z'},
        ]})
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_result_older_than_bound_alerts_even_without_outstanding_runs(self):
        # Runs that keep ending cancelled or timed_out below the churn threshold must not hide
        # a last real result that is more than a cadence old.
        calls = self.run_watchdog([
            {'status': 'completed', 'run_started_at': '2026-11-11T11:00:00Z'}
        ], runs=[
            {'status': 'completed', 'conclusion': 'timed_out', 'created_at': '2026-11-11T05:00:00Z'},
            {'status': 'completed', 'conclusion': 'success', 'updated_at': '2026-11-10T13:59:59Z',
             'html_url': 'https://example.test/old'},
        ])
        self.assertTrue(any(kind == 'failed' and '22 h' in value and 'example.test/old' in value
                            for kind, value in calls))

    def test_full_run_in_progress_after_sparse_results_is_not_stale(self):
        # Trunk ci.yml runs as a ~3 h full run a few times a day, so the previous result is always
        # hours old while the next run is working. Only the in-flight run's own age matters.
        calls = self.run_watchdog([
            {'status': 'in_progress', 'run_started_at': '2026-11-11T10:00:00Z'}
        ], runs=[
            {'status': 'completed', 'conclusion': 'failure', 'updated_at': '2026-11-11T01:00:00Z'},
            {'status': 'in_progress', 'run_started_at': '2026-11-11T08:00:00Z'},
        ])
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_draining_matrix_queue_on_active_runner_pool_does_not_alert(self):
        # A full CI matrix can queue tail shards past 45 min while sibling shards on the same
        # runner pool are actively starting and completing.
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T10:30:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'in_progress', 'runner_id': 12, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T11:55:00Z', 'name': 'Server Tests (Active shard)'},
            {'status': 'queued', 'runner_id': 0, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T11:05:00Z', 'name': 'Server Tests (Tail shard)'},
        ]})
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_stalled_runner_pool_still_alerts_when_different_pool_is_active(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T10:30:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'in_progress', 'runner_id': 12, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T11:55:00Z', 'name': 'Server Tests (Active shard)'},
            {'status': 'queued', 'runner_id': 0, 'labels': ['honua-heavy'],
             'started_at': '2026-11-11T11:05:00Z', 'name': 'AOT Build Verification'},
        ]})
        self.assertTrue(any(kind == 'failed' and 'AOT Build Verification' in value for kind, value in calls))

    def test_stale_sibling_activity_on_same_pool_still_alerts_for_queued_sibling(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T10:30:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'in_progress', 'runner_id': 12, 'labels': ['honua-heavy'],
             'started_at': '2026-11-11T11:00:00Z', 'name': 'Hung heavy job'},
            {'status': 'queued', 'runner_id': 0, 'labels': ['honua-heavy'],
             'started_at': '2026-11-11T11:05:00Z', 'name': 'Waiting heavy job'},
        ]})
        self.assertTrue(any(kind == 'failed' and 'Waiting heavy job' in value for kind, value in calls))

    def test_unassigned_recent_sibling_does_not_mark_runner_pool_active(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T10:30:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'completed', 'runner_id': 12, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T10:31:00Z', 'completed_at': '2026-11-11T10:35:00Z'},
            {'status': 'queued', 'runner_id': 0, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T11:55:00Z', 'name': 'Freshly queued sibling'},
            {'status': 'queued', 'runner_id': 0, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T11:05:00Z', 'name': 'Stalled shard'},
        ]})
        self.assertTrue(any(kind == 'failed' and 'Stalled shard' in value for kind, value in calls))

    def test_unlabelled_queued_job_always_alerts_even_with_recent_unlabelled_sibling(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T10:30:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'in_progress', 'runner_id': 12, 'started_at': '2026-11-11T11:55:00Z'},
            {'status': 'queued', 'runner_id': 0, 'started_at': '2026-11-11T11:05:00Z',
             'name': 'Unlabelled waiting shard'},
        ]})
        self.assertTrue(any(kind == 'failed' and 'Unlabelled waiting shard' in value for kind, value in calls))

    def test_recent_completion_alone_marks_pool_active_and_normalizes_label_order(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T10:00:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'completed', 'runner_id': 12, 'labels': ['self-hosted', 'linux'],
             'started_at': '2026-11-11T10:30:00Z', 'completed_at': '2026-11-11T11:55:00Z'},
            {'status': 'queued', 'runner_id': 0, 'labels': ['linux', 'self-hosted'],
             'started_at': '2026-11-11T11:05:00Z', 'name': 'Tail self-hosted shard'},
        ]})
        self.assertFalse(any(kind == 'failed' for kind, _ in calls))

    def test_prior_attempt_activity_does_not_mark_current_attempt_pool_active(self):
        queued = {'id': 42, 'status': 'queued', 'run_attempt': 2, 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T11:00:00Z', 'html_url': 'https://example.test/full'}
        calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
            {'status': 'completed', 'runner_id': 12, 'run_attempt': 1, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T11:50:00Z', 'completed_at': '2026-11-11T11:55:00Z'},
            {'status': 'queued', 'runner_id': 0, 'run_attempt': 2, 'labels': ['ubuntu-latest'],
             'started_at': '2026-11-11T11:05:00Z', 'name': 'Attempt 2 waiting shard'},
        ]})
        self.assertTrue(any(kind == 'failed' and 'Attempt 2 waiting shard' in value for kind, value in calls))

    def test_active_pool_activity_window_boundary(self):
        queued = {'id': 42, 'status': 'queued', 'updated_at': '2026-11-11T11:00:00Z',
                  'run_started_at': '2026-11-11T10:30:00Z', 'html_url': 'https://example.test/full'}
        for started_at, expect_fail in [('2026-11-11T11:15:00Z', False), ('2026-11-11T11:14:59Z', True)]:
            with self.subTest(started_at=started_at):
                calls = self.run_watchdog([queued], runs=[queued, self.recent_result()], jobs={'42': [
                    {'status': 'in_progress', 'runner_id': 12, 'labels': ['ubuntu-latest'],
                     'started_at': started_at},
                    {'status': 'queued', 'runner_id': 0, 'labels': ['ubuntu-latest'],
                     'started_at': '2026-11-11T11:05:00Z', 'name': 'Boundary shard'},
                ]})
                self.assertEqual(any(kind == 'failed' and 'Boundary shard' in value for kind, value in calls),
                                 expect_fail)

    def test_triggers_on_ci_and_full_ci_dispatch_workflow_run_with_light_runner_guard(self):
        triggers = DEFINITION['on']
        self.assertEqual(triggers.get('schedule'), [{'cron': '*/30 * * * *'}])
        self.assertIn('workflow_dispatch', triggers)
        workflow_run = triggers.get('workflow_run')
        self.assertIsInstance(workflow_run, dict)
        self.assertEqual(set(workflow_run.get('workflows', [])), {'CI', 'Full CI dispatch'})
        self.assertEqual(workflow_run.get('branches'), ['trunk'])
        self.assertEqual(workflow_run.get('types'), ['completed'])

        concurrency = DEFINITION['concurrency']
        self.assertEqual(concurrency['group'], 'trunk-signal-watchdog')
        self.assertEqual(concurrency['cancel-in-progress'], 'true')

        watch = DEFINITION['jobs']['watch']
        canonical = yaml.load(
            (ROOT / '.github/workflows/flake-quarantine.yml').read_text(),
            Loader=yaml.BaseLoader,
        )['jobs']['publish']['runs-on']
        self.assertEqual(watch['runs-on'], canonical)
        self.assertIn('github.event.workflow_run.head_repository.full_name == github.repository', watch['if'])


RED_ISSUE_NUMBER = 9


def job(name, conclusion, attempt=1):
    return {'name': name, 'conclusion': conclusion, 'run_attempt': attempt,
            'html_url': f'https://example.test/{name}'}


def full_run(run_id, conclusion, minute):
    return {'id': run_id, 'status': 'completed', 'conclusion': conclusion, 'display_title': 'CI full ',
            'created_at': f'2026-11-11T{minute // 60:02d}:{minute % 60:02d}:00Z',
            'updated_at': f'2026-11-11T{minute // 60:02d}:{minute % 60:02d}:30Z',
            'html_url': f'https://example.test/runs/{run_id}', 'head_sha': f'{run_id}'.ljust(40, 'a')}


def affected_run(run_id, conclusion, minute):
    return {**full_run(run_id, conclusion, minute), 'display_title': 'CI affected affected a..b'}


class RedTrunkAlarmTests(unittest.TestCase):
    def run_alarm(self, runs, issues=(), **recorded):
        payload = dict(scheduled=[], issues=list(issues), runs=runs, jobErrors={},
                       jobs={str(run['id']): run['jobs'] for run in runs if 'jobs' in run},
                       now=recorded.get('now'), env=RED_STEP['env'], script=RED_STEP['with']['script'])
        completed = subprocess.run(['node', '-e', WATCHDOG_HARNESS, json.dumps(payload)],
                                   text=True, capture_output=True, check=True)
        calls = json.loads(completed.stdout)
        self.assertFalse(any(kind == 'exception' for kind, _ in calls), calls)
        return calls

    def test_two_consecutive_red_full_runs_open_one_issue(self):
        calls = self.run_alarm([full_run(3, 'failure', 600), full_run(2, 'failure', 300),
                                full_run(1, 'success', 100)])
        created = [value for kind, value in calls if kind == 'create']
        self.assertEqual(len(created), 1)
        self.assertEqual(created[0]['title'], 'Trunk CI is red')
        self.assertEqual(created[0]['labels'], ['trunk-signal'])
        self.assertIn('The last 2 full ci.yml runs on trunk failed', created[0]['body'])
        self.assertIn('https://example.test/runs/1', created[0]['body'])

    def test_timed_out_full_runs_count_as_red(self):
        calls = self.run_alarm([full_run(3, 'timed_out', 600), full_run(2, 'failure', 300),
                                full_run(1, 'success', 100)])
        self.assertEqual(sum(kind == 'create' for kind, _ in calls), 1)

    def test_one_red_full_run_does_not_alarm(self):
        calls = self.run_alarm([full_run(2, 'failure', 300), full_run(1, 'success', 100)])
        self.assertFalse(any(kind in ('create', 'update', 'comment') for kind, _ in calls))

    def test_a_red_full_run_that_is_run_again_keeps_the_open_issue(self):
        issue = {'number': RED_ISSUE_NUMBER, 'title': 'Trunk CI is red'}
        for latest in ({'status': 'in_progress', 'conclusion': None}, {'conclusion': 'cancelled'}):
            with self.subTest(latest=latest):
                red = full_run(3, 'failure', 600)
                run_again = {**red, 'run_attempt': 2, 'earlier_attempts': [red], **latest}
                calls = self.run_alarm([run_again, full_run(2, 'success', 300)], issues=[issue])
                self.assertFalse(any(kind in ('update', 'comment') for kind, _ in calls), calls)
                calls = self.run_alarm([run_again, full_run(2, 'failure', 300), full_run(1, 'success', 100)])
                self.assertEqual(sum(kind == 'create' for kind, _ in calls), 1)

    def test_affected_and_cancelled_runs_neither_extend_nor_break_the_streak(self):
        calls = self.run_alarm([
            full_run(5, 'failure', 700), affected_run(4, 'success', 650),
            full_run(3, 'cancelled', 600), full_run(2, 'failure', 300), full_run(1, 'success', 100)])
        created = [value for kind, value in calls if kind == 'create']
        self.assertEqual(len(created), 1)
        self.assertIn('The last 2 full ci.yml runs', created[0]['body'])

    def test_an_open_issue_is_updated_in_place_while_red(self):
        issue = {'number': RED_ISSUE_NUMBER, 'title': 'Trunk CI is red'}
        calls = self.run_alarm([full_run(3, 'failure', 600), full_run(2, 'failure', 300)], issues=[issue])
        self.assertFalse(any(kind == 'create' for kind, _ in calls))
        updates = [value for kind, value in calls if kind == 'update']
        self.assertEqual(len(updates), 1)
        self.assertEqual(updates[0]['issue_number'], RED_ISSUE_NUMBER)
        self.assertIn('no green full run', updates[0]['body'])

    def test_a_green_full_run_closes_the_open_issue(self):
        issue = {'number': RED_ISSUE_NUMBER, 'title': 'Trunk CI is red'}
        calls = self.run_alarm([full_run(3, 'success', 600), full_run(2, 'failure', 300),
                                full_run(1, 'failure', 100)], issues=[issue])
        self.assertTrue(any(kind == 'comment' and value['issue_number'] == RED_ISSUE_NUMBER for kind, value in calls))
        self.assertIn(['update', {'owner': 'example', 'repo': 'server', 'issue_number': RED_ISSUE_NUMBER,
                                  'state': 'closed'}], calls)
        self.assertIn(['dispatch', {'owner': 'example', 'repo': 'server', 'ref': 'trunk',
                                    'workflow_id': 'trunk-red-hold-release.yml'}], calls)

    def test_a_recorded_red_deferred_run_opens_the_issue_and_names_its_jobs(self):
        red, later_green = json.loads((ROOT / 'scripts/ci/fixtures/red-deferred-trunk-runs.json').read_text())
        for runs in ([red], [later_green, red]):
            with self.subTest(newest=runs[0]['display_title']):
                calls = self.run_alarm(runs, now='2026-12-30T16:30:00Z')
                created = [value for kind, value in calls if kind == 'create']
                self.assertEqual([issue['title'] for issue in created], ['Trunk CI is red'])
                for shard, job in (3, 163063036370), (5, 163063034630), (6, 163063036507):
                    self.assertIn(f'- Server Tests (GeoServices Catalog and ImageServer Support {shard}): '
                                  f'{red["html_url"]}/job/{job}', created[0]['body'])
                self.assertNotIn('ImageServer Support 1)', created[0]['body'])

    def test_a_job_of_an_affected_run_stays_red_until_it_has_passed(self):
        issue = {'number': RED_ISSUE_NUMBER, 'title': 'Trunk CI is red'}
        green_full = full_run(1, 'success', 100)
        red = {**affected_run(2, 'failure', 300), 'jobs': [job('Shard A', 'failure'), job('Shard B', 'success')]}
        cases = {
            'the job was not selected': ({**affected_run(3, 'success', 400), 'jobs': [job('Shard B', 'success')]}, False),
            'the job was skipped': ({**affected_run(3, 'success', 400), 'jobs': [job('Shard A', 'skipped')]}, False),
            'the job passed': ({**affected_run(3, 'success', 400), 'jobs': [job('Shard A', 'success')]}, True),
            'the job passed in a run that is not finished': (
                {**affected_run(3, None, 400), 'status': 'in_progress', 'jobs': [job('Shard A', 'success')]}, True),
            'the job passed in a red full run': (
                {**full_run(3, 'failure', 400), 'jobs': [job('Shard A', 'success'), job('Shard C', 'failure')]}, None),
            'a later full run is green': (full_run(3, 'success', 400), True),
        }
        for name, (later, closes) in cases.items():
            with self.subTest(name):
                calls = self.run_alarm([later, red, green_full], issues=[issue])
                updates = [value for kind, value in calls if kind == 'update']
                self.assertEqual([update.get('state') for update in updates],
                                 [] if closes is None else ['closed'] if closes else [None])

    def test_a_failed_job_that_is_run_again_stays_red_until_the_new_attempt_passes(self):
        run_again = {**affected_run(2, None, 300), 'status': 'in_progress', 'run_attempt': 2}
        for latest, opens in (None, 1), ('failure', 1), ('success', 0):
            with self.subTest(latest=latest):
                run_again['jobs'] = [job('Shard A', latest, 2), job('Shard A', 'failure', 1)]
                run_again['earlier_attempts'] = [{**affected_run(2, 'failure', 300), 'run_attempt': 1}]
                calls = self.run_alarm([run_again, full_run(1, 'success', 100)])
                self.assertEqual(sum(kind == 'create' for kind, _ in calls), opens)

    def test_a_finished_affected_run_wakes_the_watchdog(self):
        ci = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)
        step = next(step for step in ci['jobs']['ci-gate']['steps']
                    if 'gh workflow run trunk-signal-watchdog.yml' in step.get('run', ''))
        self.assertIn('always()', step['if'])
        self.assertIn('inputs.deferred_shards || inputs.selective_base', step['if'])

    def test_the_stale_signal_issue_is_left_alone(self):
        stale = {'number': 4, 'title': 'Trunk CI signal is stale'}
        calls = self.run_alarm([full_run(3, 'success', 600)], issues=[stale])
        self.assertFalse(any(kind in ('update', 'comment') for kind, _ in calls))

    def test_red_alarm_runs_even_when_the_staleness_check_fails(self):
        self.assertEqual(RED_STEP['if'], '${{ !cancelled() }}')


if __name__ == '__main__':
    unittest.main()
