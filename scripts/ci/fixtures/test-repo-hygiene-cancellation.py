#!/usr/bin/env python3
"""Exercise aggregate cancellation admission and the production shell verdict."""
import itertools
import os
from pathlib import Path
import subprocess
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]


class HygieneCancellationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        workflow = yaml.safe_load((ROOT / '.github/workflows/repo-hygiene.yml').read_text())
        cls.job = workflow['jobs']['repo-hygiene']
        cls.verdict = next(step for step in cls.job['steps']
                           if step.get('name') == 'Require all hygiene checks')

    def test_only_a_cancelled_workflow_leaves_the_aggregate_out(self):
        # A job that reaches its timeout reports cancelled, and GitHub counts a skipped required job as passed.
        self.assertEqual(self.job['if'], '${{ !cancelled() }}')

    def verdict_passes(self, results):
        return subprocess.run(['bash', '-e', '-c', self.verdict['run']],
                              env={**os.environ, **results}).returncode == 0

    def test_active_verdict_requires_all_successes(self):
        variables = list(self.verdict['env'])
        all_green = dict.fromkeys(variables, 'success')
        self.assertTrue(self.verdict_passes(all_green))
        for variable, result in itertools.product(variables, ['failure', 'skipped', 'cancelled', '']):
            with self.subTest(variable=variable, result=result):
                self.assertFalse(self.verdict_passes({**all_green, variable: result}))

    def test_label_changes_rerun_bundle_policy(self):
        workflow = yaml.safe_load((ROOT / '.github/workflows/repo-hygiene.yml').read_text())
        types = workflow[True]['pull_request']['types']
        for action in ('opened', 'synchronize', 'reopened', 'edited', 'labeled', 'unlabeled'):
            self.assertIn(action, types)
        for key, job in workflow['jobs'].items():
            with self.subTest(job=key):
                self.assertNotIn('event.action', str(job.get('if', '')))

    def test_only_a_new_head_cancels_a_running_light_check(self):
        for path in ('.github/workflows/repo-hygiene.yml', '.github/workflows/clean-code.yml'):
            with self.subTest(workflow=path):
                concurrency = yaml.safe_load((ROOT / path).read_text())['concurrency']
                self.assertEqual(concurrency['group'],
                                 '${{ github.workflow }}-${{ github.event.pull_request.number }}')
                self.assertEqual(concurrency['cancel-in-progress'],
                                 "${{ github.event.action == 'synchronize' }}")

    def test_required_contract_stays_intact(self):
        self.assertEqual(self.job['name'], 'repo-hygiene / Repository hygiene')
        self.assertIn('evidence-paths', self.job['needs'])
        self.assertIn('retired-cache-mentions', self.job['needs'])
        self.assertIn('generated-file-ownership', self.job['needs'])
        self.assertIn('shard-identities', self.job['needs'])
        self.assertIn('surface-vocabulary', self.job['needs'])
        self.assertIn('shared-hygiene', self.job['needs'])
        self.assertEqual(len(self.verdict['env']), len(self.job['needs']))

    def test_shard_validation_uses_merge_tree_and_production_checker(self):
        workflow = yaml.safe_load((ROOT / '.github/workflows/repo-hygiene.yml').read_text())
        job = workflow['jobs']['shard-identities']
        checkout = next(step for step in job['steps']
                        if step.get('uses', '').startswith('actions/checkout@'))
        validation = next(step for step in job['steps']
                          if step.get('name') == 'Require unique shard identities')
        self.assertNotIn('ref', checkout.get('with', {}))
        self.assertIn('python3 scripts/ci/check-shard-identities.py', validation['run'])
        self.assertLessEqual(job['timeout-minutes'], 5)


if __name__ == '__main__':
    unittest.main()
