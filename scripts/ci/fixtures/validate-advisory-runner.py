#!/usr/bin/env python3
"""Read-only heavy runner selection and hosted fallback contracts."""
import json
from itertools import product
import os
import runpy
import socket
from pathlib import Path
import subprocess
import tempfile
import time
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / 'scripts/ci/select-advisory-runner.sh'
TRUNK_FULL_POOL = {'group': 'honua-trunk-full', 'labels': ['honua-trunk-full']}


def admission_event(scenario):
    event_name, ref, head_repository, _ = scenario
    event = {'event_name': event_name, 'repository': 'honua-io/honua-server',
             'ref': ref, 'sha': 'dispatch-sha',
             'event': {'repository': {'default_branch': 'trunk'}}}
    if head_repository:
        event['event']['pull_request'] = {'head': {'repo': {'full_name': head_repository}},
                                          'base': {'sha': 'base-sha'}}
    return event


class AdvisoryRunnerTests(unittest.TestCase):
    def select(self, options=None):
        options = options or {}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            heartbeat = {'version': 1, 'instance': options.get('instance', 'i-123abc'), 'at': int(time.time()) - options.get('age', 0),
                         'heavy': {'version': 1, 'idle': options.get('idle', 3)}}
            if 'trunk_full' in options:
                heartbeat['trunk_full'] = options['trunk_full']
            (path / 'heartbeat').write_text(json.dumps(heartbeat))
            (path / 'aws').write_text('''#!/usr/bin/env bash
printf '%s\\n' "$*" >> "$MOCK_DIR/calls"
[[ "$AWS_MAX_ATTEMPTS" == 1 && "$AWS_EC2_METADATA_DISABLED" == true ]] || exit 9
case "$*" in
  *describe-auto-scaling-groups*) [[ "$MOCK_ERROR" != host ]] || exit 1; echo i-123abc;;
  *get-parameter*) [[ "$MOCK_ERROR" != heartbeat ]] || exit 1; cat "$MOCK_DIR/heartbeat";;
  *) exit 8;;
esac
''')
            (path / 'aws').chmod(0o755)
            env = {**os.environ, 'PATH': f'{directory}:{os.environ["PATH"]}',
                   'MOCK_DIR': directory, 'MOCK_ERROR': options.get('error', ''), 'GITHUB_OUTPUT': str(path / 'output'),
                   'HONUA_HEAVY_RUNNER': options.get('label', '["self-hosted","honua-heavy"]'), 'HOSTED_RUNNER': 'ubuntu-24.04'}
            env.pop('HONUA_TRUNK_FULL_RUNNER', None)
            if 'trunk_full_label' in options:
                env['HONUA_TRUNK_FULL_RUNNER'] = options['trunk_full_label']
            env.pop('AWS_ACCESS_KEY_ID', None)
            if options.get('credential', 'present') == 'present':
                env['AWS_ACCESS_KEY_ID'] = 'fixture'
            result = subprocess.run(['bash', str(SCRIPT), *options.get('pool', ())], env=env, capture_output=True, text=True, check=True)
            output = (path / 'output').read_text().removeprefix('runner=').strip()
            calls = (path / 'calls').read_text() if (path / 'calls').exists() else ''
            self.assertNotIn('set-desired-capacity', calls)
            self.assertNotIn('start-instances', calls)
            self.assertIn('Advisory compute:', result.stdout)
            return json.loads(output or 'null'), calls

    def test_fresh_idle_pool(self):
        selected, calls = self.select()
        self.assertEqual(selected, ['self-hosted', 'honua-heavy'])
        self.assertEqual(len(calls.splitlines()), 2)

    def test_group_selector_preserves_pool_restriction(self):
        for selector in ({'group': 'honua-heavy', 'labels': ['honua-heavy']},
                         {'group': 'honua-heavy', 'labels': 'honua-heavy'}, {'group': 'honua-heavy'}):
            with self.subTest(selector=selector):
                selected, calls = self.select({'label': json.dumps(selector)})
                self.assertEqual(selected, selector)
                self.assertEqual(len(calls.splitlines()), 2)

    def test_advisory_work_stays_on_fresh_online_heavy_pool_even_when_busy(self):
        for idle in (0, 1, 2, 3, 8, 20, 64):
            with self.subTest(idle=idle):
                self.assertEqual(self.select({'idle': idle})[0], ['self-hosted', 'honua-heavy'])

    def select_trunk_full(self, **options):
        return self.select({'pool': ['trunk-full'], 'label': '', 'idle': 0, 'trunk_full': {'version': 1, 'idle': 12},
                            'trunk_full_label': json.dumps(TRUNK_FULL_POOL), **options})

    def test_trunk_full_pool_is_selected_when_host_is_fresh_and_online(self):
        for idle in (0, 9, 10, 12, 64):
            with self.subTest(idle=idle):
                self.assertEqual(self.select_trunk_full(trunk_full={'version': 1, 'idle': idle})[0], TRUNK_FULL_POOL)

    def test_trunk_full_run_keeps_its_usual_runners_when_the_pool_is_not_ready(self):
        for options in ({'trunk_full': {'version': 1, 'idle': -1}}, {'trunk_full': {'version': 1, 'idle': 65}},
                        {'trunk_full': {'version': 2, 'idle': 12}},
                        {'trunk_full': {'version': 1, 'idle': '12'}}, {'trunk_full': None}, {'age': 100}, {'age': -100},
                        {'instance': 'i-old'}, {'error': 'host'}, {'error': 'heartbeat'}):
            with self.subTest(options=options):
                self.assertIsNone(self.select_trunk_full(**options)[0])

    def test_trunk_full_pool_is_off_until_its_variable_is_set(self):
        for options in ({'trunk_full_label': ''}, {'trunk_full_label': '"honua-trunk-full"'}, {'credential': 'absent'}):
            with self.subTest(options=options):
                self.assertEqual(self.select_trunk_full(**options), (None, ''))

    def test_heavy_selection_never_names_the_trunk_full_pool(self):
        self.assertEqual(self.select_trunk_full(pool=[])[0], 'ubuntu-24.04')

    def test_stale_mismatched_invalid_or_future_heartbeat_falls_back(self):
        for options in ({'idle': -1}, {'idle': 65}, {'age': 100}, {'age': -100}, {'instance': 'i-old'}):
            with self.subTest(options=options):
                self.assertEqual(self.select(options)[0], 'ubuntu-24.04')

    def test_api_failure_falls_back(self):
        for error in ('host', 'heartbeat'):
            with self.subTest(error=error):
                self.assertEqual(self.select({'error': error})[0], 'ubuntu-24.04')

    def test_absent_credential_or_malformed_labels_never_query_aws(self):
        for options in ({'credential': 'absent'}, {'label': ''}, {'label': '"honua-heavy"'},
                        {'label': '[]'}, {'label': '[1]'}, {'label': '{"group":""}'},
                        {'label': '{"group":"honua-heavy","labels":[]}'}, {'label': '{"labels":["honua-heavy"]}'}):
            with self.subTest(options=options):
                selected, calls = self.select(options)
                self.assertEqual(selected, 'ubuntu-24.04')
                self.assertEqual(calls, '')

    def test_full_ci_forwards_selector_role_through_every_workflow_hop(self):
        ci = yaml.safe_load((ROOT / '.github/workflows/ci.yml').read_text())
        caller = ci['jobs']['store-image-proofs']
        self.assertEqual(caller['uses'], './.github/workflows/store-image-size.yml')
        role = 'HONUA_PR_GATE_WAKE_ROLE_ARN'
        self.assertEqual(caller.get('secrets', {}).get(role), '${{ secrets.' + role + ' }}')
        store = yaml.safe_load((ROOT / '.github/workflows/store-image-size.yml').read_text())
        # PyYAML's YAML 1.1 loader parses the workflow's `on` key as True.
        triggers = store.get('on', store.get(True))
        self.assertFalse(triggers['workflow_call']['secrets'][role]['required'])
        selector = store['jobs']['runner-select']
        self.assertEqual(selector['uses'], './.github/workflows/advisory-runner-select.yml')
        self.assertEqual(selector['secrets']['wake-role'], '${{ secrets.' + role + ' }}')

    def test_selector_trust_and_timeouts(self):
        workflow = yaml.safe_load((ROOT / '.github/workflows/advisory-runner-select.yml').read_text())
        job = workflow['jobs']['select']
        # Must stay GitHub-hosted so scale-to-zero never deadlocks the health probe itself.
        self.assertEqual(job['runs-on'], 'ubuntu-latest')
        self.assertEqual(job['outputs']['runner'], '${{ steps.select.outputs.runner || toJSON(inputs.hosted-runner) }}')
        checkout = job['steps'][0]
        self.assertEqual(checkout['id'], 'trusted-base')
        self.assertEqual(checkout['with']['ref'], "${{ github.event_name == 'pull_request' && github.event.pull_request.base.sha || github.sha }}")
        self.assertFalse(checkout['with']['persist-credentials'])
        for step in job['steps'][:-1]:
            self.assertIn("github.event_name == 'pull_request'", step['if'])
            self.assertIn('github.event.pull_request.head.repo.full_name == github.repository', step['if'])
        for step in job['steps']:
            self.assertTrue(step['continue-on-error'])
            self.assertLessEqual(step['timeout-minutes'], 2)
        for step in job['steps'][1:]:
            self.assertIn("steps.trusted-base.outcome == 'success' &&", step['if'])

    def test_selector_admission_uses_only_trusted_event_refs(self):
        workflow = yaml.safe_load((ROOT / '.github/workflows/advisory-runner-select.yml').read_text())
        steps = workflow['jobs']['select']['steps']
        evaluate = runpy.run_path(str(ROOT / 'scripts/ci/fixtures/validate-pr-workflow-load.py'))['evaluate']
        repository = 'honua-io/honua-server'
        scenarios = (
            ('pull_request', 'refs/pull/1/merge', repository, True),
            ('pull_request', 'refs/pull/1/merge', 'fork/honua-server', False),
            ('schedule', 'refs/heads/trunk', None, True),
            ('workflow_dispatch', 'refs/heads/trunk', None, True),
            ('workflow_dispatch', 'refs/heads/topic', None, False),
            ('workflow_dispatch', 'refs/tags/trunk', None, False),
            ('schedule', 'refs/heads/topic', None, False),
            ('push', 'refs/heads/trunk', None, False),
            ('pull_request_target', 'refs/heads/trunk', 'fork/honua-server', False),
        )
        cases = product(scenarios, (False, True), ('success', 'failure'), enumerate(steps[:-1]))
        for scenario, configured, checkout_outcome, (index, step) in cases:
            condition = step['if'].replace('vars.HONUA_HEAVY_RUNNER', "'configured'" if configured else "''")
            condition = condition.replace('steps.trusted-base', "steps['trusted-base']")
            condition = condition.replace('inputs.trunk-full-run', 'false')
            with self.subTest(scenario=scenario, configured=configured, outcome=checkout_outcome, step=index):
                actual = evaluate(condition, admission_event(scenario),
                                  {'steps': {'trusted-base': {'outcome': checkout_outcome}}})
                self.assertEqual(actual, scenario[3] and configured and (index == 0 or checkout_outcome == 'success'))
        for scenario in filter(lambda case: case[3], scenarios):
            with self.subTest(checkout_scenario=scenario):
                self.assertEqual(evaluate(steps[0]['with']['ref'], admission_event(scenario)),
                                 'base-sha' if scenario[0] == 'pull_request' else 'dispatch-sha')

    def test_codeql_extraction_obeys_the_runner_slice_budget(self):
        workflow = yaml.safe_load((ROOT / '.github/workflows/codeql.yml').read_text())
        steps = workflow['jobs']['analyze']['steps']
        limits = next(step for step in steps if step.get('name') == 'Bound self-hosted CodeQL resources')
        self.assertEqual(limits['if'], "${{ runner.environment == 'self-hosted' }}")
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / 'environment'
            subprocess.run(['bash', '-eu', '-c', limits['run']], check=True,
                           env={**os.environ, 'GITHUB_ENV': str(output)})
            budget = dict(line.split('=', 1) for line in output.read_text().splitlines())
        self.assertGreater(int(budget['CODEQL_RAM']), 0)
        self.assertLessEqual(int(budget['CODEQL_RAM']), 8 * 1024)
        self.assertGreater(int(budget['CODEQL_THREADS']), 0)
        self.assertLessEqual(int(budget['CODEQL_THREADS']), 4)
        self.assertEqual(budget['DOTNET_PROCESSOR_COUNT'], budget['CODEQL_THREADS'])
        initializers = [step for step in steps if step.get('uses', '').startswith('github/codeql-action/init@')]
        self.assertEqual(len(initializers), 2)
        for step in initializers:
            self.assertLess(steps.index(limits), steps.index(step))
            self.assertEqual(step['with']['ram'], '${{ env.CODEQL_RAM }}')
            self.assertEqual(step['with']['threads'], '${{ env.CODEQL_THREADS }}')
        # Analysis inherits the budget from initialization; an input here would override it.
        analysis = [step for step in steps if step.get('uses', '').startswith('github/codeql-action/analyze@')]
        self.assertEqual(len(analysis), 1)
        self.assertFalse({'ram', 'threads'} & set(analysis[0].get('with', {})))

    def test_store_native_checks_support_unprivileged_heavy_runners(self):
        workflow = yaml.safe_load((ROOT / '.github/workflows/store-image-size.yml').read_text())
        steps = workflow['jobs']['measure']['steps']
        probe = next(step['run'] for step in steps if step.get('name') == 'Test measurement and health probe')
        self.assertIn('runner.environment', probe)
        self.assertIn('else\n  docker build --file scripts/ci/Dockerfile.native-runtime-test .', probe)
        self.assertIn('sudo python3 scripts/ci/test-runtime-native.py', probe)

    def test_smoke_automatic_ports_avoid_existing_host_listeners(self):
        script = ROOT / 'scripts/ci/smoke-serving-formats.sh'
        prefix = script.read_text().split('COMPOSE_FILE=', 1)[0]
        with socket.socket() as occupied:
            occupied.bind(('127.0.0.1', 0))
            env = {**os.environ, 'CI': 'true', 'GITHUB_ACTIONS': 'true'}
            for variable in ('HONUA_AOT_GEOPARQUET_PORT', 'HONUA_AOT_GEOPARQUET_POSTGRES_PORT'):
                env.pop(variable, None)
            command = prefix.replace('${BASH_SOURCE[0]}', '$0') + '\nprintf "%s %s" "$PORT" "$PG_PORT"\n'
            result = subprocess.run(['bash', '-eu', '-c', command, str(script), 'image', '/tmp', '0', '0'],
                                    env=env, capture_output=True, text=True, check=True)
            ports = [int(port) for port in result.stdout.split()]
            self.assertEqual(len(set(ports)), 2)
            self.assertNotIn(occupied.getsockname()[1], ports)
            for port in ports:
                self.assertGreater(port, 0)
                with socket.socket() as available:
                    available.bind(('127.0.0.1', port))

    def test_smoke_automatic_ports_retry_collisions(self):
        script = ROOT / 'scripts/ci/smoke-serving-formats.sh'
        prefix = script.read_text().split('COMPOSE_FILE=', 1)[0].replace('${BASH_SOURCE[0]}', '$0')
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            # Force a collision for both positional and environment-driven allocation.
            (path / 'python3').write_text(
                '#!/bin/sh\n'
                'case "$4" in *POSTGRES*) value=${HONUA_AOT_GEOPARQUET_POSTGRES_PORT:-0};; '
                '*) value=${HONUA_AOT_GEOPARQUET_PORT:-0};; esac\n'
                'if [ "$value" != 0 ]; then echo "$value"; exit 0; fi\ncount=0\n'
                'if [ -f "$PORT_CALL_MARKER" ]; then read -r count < "$PORT_CALL_MARKER"; fi\n'
                'count=$((count+1))\nprintf "%s\\n" "$count" > "$PORT_CALL_MARKER"\n'
                'if [ "$count" -le 2 ]; then echo 35189; else echo 35190; fi\n')
            (path / 'python3').chmod(0o755)
            command = prefix + '\nprintf "%s %s" "$PORT" "$PG_PORT"\n'
            cases = [
                (['', '35189'], {'CI': 'false'}, '35190 35189'),
                (['35189'], {'CI': 'false'}, '35189 35190'),
                ([], {'CI': 'false'}, '35190 35189'),
                (['0', '35189'], {}, '35190 35189'),
                (['35189', '0'], {}, '35189 35190'),
                (['0', '0'], {}, '35190 35189'),
                (['0', '0'], {'HONUA_AOT_GEOPARQUET_PORT': '35187', 'HONUA_AOT_GEOPARQUET_POSTGRES_PORT': '35188'}, '35190 35189'),
                ([], {'HONUA_AOT_GEOPARQUET_PORT': '0', 'HONUA_AOT_GEOPARQUET_POSTGRES_PORT': '0'}, '35190 35189'),
                ([], {'HONUA_AOT_GEOPARQUET_PORT': '0', 'HONUA_AOT_GEOPARQUET_POSTGRES_PORT': '35189'}, '35190 35189'),
                ([], {'HONUA_AOT_GEOPARQUET_PORT': '35189', 'HONUA_AOT_GEOPARQUET_POSTGRES_PORT': '0'}, '35189 35190'),
            ]
            for arguments, overrides, expected in cases:
                with self.subTest(arguments=arguments, environment=overrides):
                    (path / 'called').unlink(missing_ok=True)
                    env = {**os.environ, 'CI': 'true', 'PATH': f'{path}:{os.environ["PATH"]}',
                           'PORT_CALL_MARKER': str(path / 'called')}
                    for variable in ('HONUA_AOT_GEOPARQUET_PORT', 'HONUA_AOT_GEOPARQUET_POSTGRES_PORT'):
                        env.pop(variable, None)
                    env.update(overrides)
                    result = subprocess.run(
                        ['bash', '-eu', '-c', command, str(script), 'image', '/tmp', *arguments],
                        env=env, capture_output=True, text=True, check=True, timeout=5)
                    self.assertEqual(result.stdout, expected)

    def test_store_scans_use_the_selected_docker_socket(self):
        workflow = yaml.safe_load((ROOT / '.github/workflows/store-image-size.yml').read_text())
        scan = next(step['run'] for step in workflow['jobs']['measure']['steps']
                    if step.get('name') == 'Compare vulnerability findings')
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            (path / 'docker').write_text('#!/bin/sh\nprintf "%s\\n" "$*" >> "$MOCK_CALLS"\necho "{}"\n')
            (path / 'docker').chmod(0o755)
            # Exercise the actual scan loop, excluding the JSON comparison.
            loop = scan.split("python3 - <<'PYTHON'", 1)[0]
            (path / 'artifacts').mkdir()
            for host, expected in [('', '/var/run/docker.sock'),
                                   ('unix:///run/user/1001/docker.sock', '/run/user/1001/docker.sock')]:
                calls = path / 'calls'
                calls.unlink(missing_ok=True)
                env = {**os.environ, 'PATH': f'{path}:{os.environ["PATH"]}',
                       'DOCKER_HOST': host, 'MOCK_CALLS': str(calls), 'BASELINE': 'baseline',
                       'IMAGE': 'honua-store-measure:fixture-run-attempt-profile-compilation'}
                subprocess.run(['bash', '-eu', '-c', loop], cwd=path, env=env, check=True)
                self.assertEqual(calls.read_text().count(f'-v {expected}:/var/run/docker.sock'), 2)
                commands = calls.read_text().splitlines()
                self.assertEqual(len(commands), 2)
                self.assertTrue(commands[0].endswith(' baseline'))
                self.assertTrue(commands[1].endswith(' ' + env['IMAGE']))

    def test_all_callers_preserve_analysis_and_fallback(self):
        cases = [('codeql.yml', 'analyze', 'ubuntu-latest'),
                 ('store-image-size.yml', 'measure', 'ubuntu-24.04'),
                 ('serving-image-boundary.yml', 'build-and-verify', 'ubuntu-latest'),
                 ('compose-release-lifecycle.yml', 'compose-release-lifecycle', 'ubuntu-latest'),
                 ('ai-admission-contract.yml', 'contract', 'ubuntu-latest'),
                 ('cloud-integration-harness.yml', 'local-substrate', 'ubuntu-latest')]
        for name, job_name, hosted in cases:
            with self.subTest(workflow=name):
                workflow = yaml.safe_load((ROOT / '.github/workflows' / name).read_text())
                selector, job = workflow['jobs']['runner-select'], workflow['jobs'][job_name]
                self.assertEqual(selector['uses'], './.github/workflows/advisory-runner-select.yml')
                self.assertEqual(selector['with']['hosted-runner'], hosted)
                self.assertIn('runner-select', job['needs'])
                self.assertIn('always() && !cancelled()', job['if'])
                self.assertIn('!github.event.pull_request.draft)', job['if'])
                self.assertIn(f"'\"{hosted}\"'", job['runs-on'])
                self.assertIn('(!github.event.pull_request || github.event.pull_request.head.repo.full_name == github.repository) && fromJSON(', job['runs-on'])
                self.assertTrue(job['runs-on'].endswith(" || 'ubuntu-latest' }}"))
                self.assertTrue(job['steps'])
        serving = yaml.safe_load((ROOT / '.github/workflows/serving-image-boundary.yml').read_text())
        self.assertIn("needs.detect.result == 'success'", serving['jobs']['build-and-verify']['if'])


if __name__ == '__main__':
    unittest.main()
