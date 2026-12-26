#!/usr/bin/env python3
"""Pin required PR producer/consumer semantics without .NET or GitHub access."""
import os
import importlib.util
import json
import sys
import tempfile
from pathlib import Path
import re
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[3]
TEXT = (ROOT / '.github/workflows/pr-gate.yml').read_text()
CI = (ROOT / '.github/workflows/ci.yml').read_text()


def job(name, source=TEXT):
    return re.search(r'^  '+re.escape(name)+r':\n(.*?)(?=^  [\w-]+:|\Z)', source, re.M | re.S).group(1)


class PrManagedBuildTests(unittest.TestCase):
    def test_final_gate_checks_parallel_producer_for_manual_and_pr_runs(self):
        import yaml
        required = yaml.safe_load(TEXT)['jobs']['required']
        self.assertIn('server-test-producer', required['needs'])
        guard = next(step for step in required['steps'] if step.get("name") == "Require build, tests, format, CI router validation, and affected shards")
        for event in ['pull_request', 'workflow_dispatch']:
            for result in ['success', 'failure', 'cancelled', 'skipped', '']:
                environment = dict(os.environ, GITHUB_EVENT_NAME=event,
                                   SERVER_PRODUCER_RESULT=result, BUILD_AND_TEST_RESULT='success',
                                   FAST_RESULT='success', FAST_SERVER_RESULT='success', FORMAT_RESULT='success',
                                   CI_ROUTER_RESULT='success', AFFECTED_SHARDS_RESULT='success',
                                   PROTOCOL_CLIENT_RESULT='success', SERVING_SMOKE_RESULT='skipped',
                                   POSTGRES_COMPAT_RESULT='skipped', AOT_PUBLISH_SMOKE_RESULT='skipped',
                                   PROTOCOL_PROFILES_RESULT='skipped', JS_TYPECHECK_RESULT='skipped',
                                   PREVIOUS_IMAGE_RESULT='success')
                actual = subprocess.run(['bash', '-e', '-c', guard['run']], env=environment,
                                        capture_output=True)
                self.assertEqual(actual.returncode == 0, result == 'success')

    def test_parallel_producer_failure_rejects_empty_shard_success(self):
        import yaml
        jobs = yaml.safe_load(TEXT)['jobs']
        aggregate = jobs['affected-shards']
        self.assertIn('server-test-producer', aggregate['needs'])
        guard = next(step for step in aggregate['steps']
                     if step.get('name') == 'Require parallel producer success')
        self.assertEqual('always()', guard['if'])
        for result in ['success', 'failure', 'cancelled', 'skipped', '']:
            actual = subprocess.run(['bash', '-e', '-c', guard['run']],
                                    env=dict(os.environ, SERVER_PRODUCER_RESULT=result))
            self.assertEqual(actual.returncode == 0, result == 'success')
        self.assertTrue(jobs['affected-shard']['strategy']['fail-fast'])
        self.assertFalse(jobs['fast-tests']['strategy']['fail-fast'])
        self.assertFalse(jobs['fast-server-tests']['strategy']['fail-fast'])
        self.assertEqual(jobs['fast-server-tests']['needs'], ['runner-select', 'server-test-producer', 'flake-quarantine'])
        self.assertEqual(jobs['fast-tests']['strategy']['matrix']['test-group'], ['architecture', 'unit-fast'])
        self.assertEqual(jobs['fast-server-tests']['strategy']['matrix']['test-group'], ['server-fast', 'server-governance'])
        producer = job('server-test-producer')
        for contract in ['Await exact-head review', 'Classify docs-only diff', 'phase: build',
                         'test-group: server-producer', 'partition-managed-producer.py server-projects',
                         'Publish selected server test outputs']:
            self.assertIn(contract, producer)

    def test_consumers_select_their_own_producer_sdk_and_attempt(self):
        import yaml
        jobs = yaml.safe_load(TEXT)['jobs']
        producer = jobs['server-test-producer']
        self.assertIn('managed-sdk', producer['outputs']['managed-sdk-version'])
        self.assertIn('managed-producer', producer['outputs']['producer-attempt'])
        for name, producer_gate in (
            ('affected-shard', "outputs.producer == 'server'"),
            ('affected-shard-held', "outputs.producer != 'none'"),
        ):
            steps = jobs[name]['steps']
            plan = next(step for step in steps if step.get('id') == 'consumer-plan')
            sdk = next(step for step in steps if step.get('name') == 'Setup .NET')
            consume = next(step for step in steps if step.get('id') == 'managed-consumer')
            self.assertLess(steps.index(plan), steps.index(sdk))
            self.assertIn('partition-managed-producer.py consumer', plan['run'])
            self.assertIn('needs.server-test-producer.outputs.managed-sdk-version', sdk['with']['artifact-sdk-version'])
            self.assertIn('needs.server-test-producer.outputs.producer-attempt', consume['with']['producer-attempt'])
            self.assertIn(producer_gate, consume['with']['enabled'])
        self.assertTrue(jobs['affected-shard-held']['strategy']['fail-fast'])

    def test_required_results_fail_closed(self):
        required = job('required')
        self.assertIn('needs: [pr-gate, fast-tests, fast-server-tests, format, ci-router-validation, affected-shards, server-test-producer, protocol-client-tests, serving-smoke-verdict, postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]', required)
        self.assertIn("steps.server-restore.outputs.restored == 'true' && 'test' || 'all'", job('fast-server-tests'))
        self.assertIn('if: always()', required)
        import yaml
        verdict = next(step for step in yaml.safe_load(TEXT)['jobs']['required']['steps']
                       if step.get('name') == 'Require build, tests, format, CI router validation, and affected shards')
        script = verdict['run']
        keys = ['BUILD_AND_TEST_RESULT', 'SERVER_PRODUCER_RESULT', 'FAST_RESULT', 'FAST_SERVER_RESULT', 'FORMAT_RESULT', 'CI_ROUTER_RESULT',
                'AFFECTED_SHARDS_RESULT']
        dependencies = ['pr-gate', 'server-test-producer', 'fast-tests', 'fast-server-tests', 'format', 'ci-router-validation', 'affected-shards']
        for key, dependency in zip(keys, dependencies):
            self.assertIn(key+': ${{ needs.'+dependency+'.result }}', required)
        success = {key: 'success' for key in keys}
        success.update(GITHUB_EVENT_NAME='pull_request', PROTOCOL_CLIENT_RESULT='success', SERVING_SMOKE_RESULT='skipped',
                                   POSTGRES_COMPAT_RESULT='skipped', AOT_PUBLISH_SMOKE_RESULT='skipped', PROTOCOL_PROFILES_RESULT='skipped', JS_TYPECHECK_RESULT='skipped', PREVIOUS_IMAGE_RESULT='success')
        self.assertEqual(subprocess.run(['bash','-e','-c',script], env=dict(os.environ,**success),capture_output=True).returncode, 0)
        for proof in ('PROTOCOL_CLIENT_RESULT', 'SERVING_SMOKE_RESULT'):
            for result in ['failure', 'cancelled', '']:
                self.assertNotEqual(subprocess.run(['bash', '-e', '-c', script], env=dict(os.environ, **(success | {proof: result})),
                                                   capture_output=True).returncode, 0, (proof, result))
        for key in keys:
            for result in ['failure','cancelled','skipped','']:
                self.assertNotEqual(subprocess.run(['bash','-e','-c',script],env=dict(os.environ,**(success | {key:result})),capture_output=True).returncode,0,(key,result))

        draft = success | {key: 'skipped' for key in keys if key != 'FORMAT_RESULT'}
        draft['PR_IS_DRAFT'] = 'true'
        self.assertEqual(subprocess.run(['bash', '-e', '-c', script], env=dict(os.environ, **draft),
                                          capture_output=True).returncode, 0)

    def test_fast_architecture_remains_independent_and_required(self):
        fast = job('fast-tests')
        self.assertIn('    needs: [runner-select, flake-quarantine]\n', fast)
        self.assertIn('phase: all', fast)
        self.assertIn('build-scope: test-roots', fast)
        self.assertIn("run-analyzers: 'false'", fast)
        self.assertIn('Await exact-head review', fast)
        self.assertIn('fast-tests', job('required'))
        self.assertNotIn('Lean gate (fast unit and architecture verification)', job('runtime-proofs', CI))

    def test_every_verification_step_runs_in_one_fast_matrix_job(self):
        import yaml
        jobs = yaml.safe_load(TEXT)['jobs']
        matrices = {
            name: jobs[name]['strategy']['matrix']['test-group']
            for name in ('fast-tests', 'fast-server-tests')
        }
        groups = [group for names in matrices.values() for group in names]
        self.assertEqual(len(groups), len(set(groups)))
        action = yaml.safe_load((ROOT / '.github/actions/lean-gate/action.yml').read_text())
        verification = [step for step in action['runs']['steps']
                        if 'dotnet test ' in step.get('run', '') or 'gate-fast' in step.get('run', '')
                        or step['name'].startswith('Regenerate projections')]
        covered = set()
        for step in verification:
            owners = re.findall(r'"(\w[\w-]*)"', step['if'])
            self.assertEqual(owners[0], 'all', step['name'])
            self.assertEqual(len(owners), 2, step['name'])
            self.assertIn(owners[1], groups, step['name'])
            covered.add(owners[1])
        self.assertEqual(covered, set(groups))

    def test_proof_handoff_and_diagnostics_remain_scoped(self):
        import yaml
        consumer = yaml.safe_load(CI)['jobs']['runtime-proofs']
        plan = next(step['run'] for step in consumer['steps'] if step.get('name') == 'Plan managed test consumer')
        self.assertIn('--lane shard --project tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj', plan)
        self.assertIn('--lane pr-shards --matrix-file', job('pr-gate'))
        uploads = [step for step in consumer['steps'] if 'actions/upload-artifact@' in step.get('uses', '')]
        for proof in ('copy-features', 'layer', 'protocol-tier'):
            matching = [step for step in uploads if f'{proof}-execution-proof.trx' in step['with']['path']]
            self.assertEqual(len(matching), 1, proof)
            self.assertEqual(matching[0]['if'], 'always()')
        router = (ROOT / 'scripts/ci/validate-ci-router.sh').read_text()
        for fixture in ('validate-serving-image-boundary.py', 'validate-promote-verified-image.py'):
            self.assertIn(fixture, router)
        fast = yaml.safe_load(TEXT)['jobs']['fast-tests']['steps']
        cleanup = next(step for step in fast if step.get('name') == 'Free disk space')
        self.assertIn("steps.docs-only.outputs.docs_only != 'true'", cleanup['if'])
        self.assertIn("steps.generated-only.outputs.generated_only != 'true'", cleanup['if'])
        self.assertLess(fast.index(cleanup), next(i for i, step in enumerate(fast) if step.get('name') == 'Setup .NET'))

    def test_full_ci_requires_runtime_proofs(self):
        import yaml
        full = yaml.safe_load(CI)
        required = full['jobs']['ci-gate']
        self.assertIn('runtime-proofs', required['needs'])
        step = required['steps'][0]
        self.assertEqual(step['env']['RUNTIME_PROOFS_RESULT'], '${{ needs.runtime-proofs.result }}')
        script = step['run'].replace("${{ contains(needs.*.result, 'failure') }}", 'false').replace("${{ contains(needs.*.result, 'cancelled') }}", 'false')
        for result in ('success', 'failure', 'cancelled', 'skipped', ''):
            env = dict(os.environ, REQUIRE_MANAGED_BUILD='true', REQUIRE_RUNTIME_PROOFS='true',
                       BUILD_RESULT='success', PROFILES_RESULT='success', REQUIRE_FORMAT='true', FORMAT_RESULT='success',
                       RUNTIME_PROOFS_RESULT=result)
            run = subprocess.run(['bash', '-e', '-c', script], env=env, capture_output=True)
            self.assertEqual(run.returncode == 0, result == 'success', result)
        unselected = dict(os.environ, REQUIRE_MANAGED_BUILD='true', REQUIRE_RUNTIME_PROOFS='false',
                          BUILD_RESULT='success', PROFILES_RESULT='success', REQUIRE_FORMAT='true', FORMAT_RESULT='success',
                          RUNTIME_PROOFS_RESULT='skipped')
        self.assertEqual(0, subprocess.run(['bash', '-e', '-c', script], env=unselected, capture_output=True).returncode)
        self.assertIn("cron: '23 7 * * *'", CI)
        self.assertIn("cron: '23 13 * * *'", CI)
        self.assertNotIn('Build selected protocol profiles', job('pr-gate'))
        self.assertIn('Build selected protocol profiles', job('protocol-profiles', CI))
        self.assertNotIn('Build selected protocol profiles', job('build', CI))

    def test_admission_and_consumer_ownership(self):
        producer, consumer = job('pr-gate'), job('runtime-proofs', CI)
        self.assertIn('name: PR Gate / Build and tests', producer)
        self.assertIn('- name: Await exact-head review', producer)
        self.assertIn("github.run_attempt == 1", producer)
        self.assertIn('needs: [build, changes]', consumer)
        self.assertNotIn('  runtime-proofs:', TEXT)
        self.assertIn('phase: build',producer)
        self.assertIn('producer-attempt: ${{ needs.build.outputs.producer_attempt }}', consumer)
        self.assertIn('producer-attempt: ${{ steps.managed-producer.outputs.producer-attempt }}', producer)
        self.assertNotIn('needs.pr-gate', consumer)
        self.assertNotIn('continue-on-error: true',consumer.split('- name: Lean gate',1)[0])
        self.assertNotIn('REVIEW_FIRST_MODE', consumer)

    def test_review_admission_mutations_rejected(self):
        path = ROOT / 'scripts/ci/fixtures/validate-review-first-dispatch.py'
        spec = importlib.util.spec_from_file_location('review_contract', path)
        contract = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(contract)
        mutations = [TEXT.replace('name: PR Gate / Build and tests', 'name: Renamed admission', 1)]
        producer = job('pr-gate')
        for name in ('Setup .NET', 'Plan managed test producer', 'Lean gate (managed build producer)'):
            prefix, rest = producer.split('- name: ' + name, 1)
            step, suffix = rest.split('- name:', 1)
            gate = next(line for line in step.splitlines() if line.strip().startswith('if:'))
            altered_step = step.replace(gate, "        if: steps.docs-only.outputs.docs_only != 'true'", 1)
            altered = prefix + '- name: ' + name + altered_step + '- name:' + suffix
            mutations.append(TEXT.replace(producer, altered, 1))
        with tempfile.TemporaryDirectory() as directory:
            candidate = Path(directory) / 'pr-gate.yml'
            contract.PR_GATE = candidate
            # The tracked inventory page is trunk-published and may lag; project
            # this head's page so each rejection below comes from its mutation.
            generator = importlib.util.spec_from_file_location(
                'inventory', ROOT / 'scripts/ci/generate-workflow-inventory.py')
            inventory = importlib.util.module_from_spec(generator)
            generator.loader.exec_module(inventory)
            contract.WORKFLOW_INVENTORY = Path(directory) / 'workflow-inventory.md'
            contract.WORKFLOW_INVENTORY.write_text(inventory.render(ROOT))
            candidate.write_text(TEXT)
            contract.main()
            for source in mutations:
                candidate.write_text(source)
                with self.assertRaises((AssertionError, ValueError)):
                    contract.main()

    def test_boot_proof_uses_producer_host_after_pristine_publication(self):
        producer, consumer = job('pr-gate'), job('runtime-proofs', CI)
        self.assertLess(producer.index('Pre-pull Testcontainers PostGIS'), producer.index('phase: build'))
        self.assertLess(producer.index('Publish pristine managed test outputs'), producer.index('Await Testcontainers PostGIS pre-pull'))
        self.assertLess(producer.index('Await Testcontainers PostGIS pre-pull'), producer.index('timeout 175s scripts/ci/server-boot-smoke.sh'))
        self.assertNotIn('server-boot-smoke.sh', consumer)
        proof = producer.split('- name: Honua.Server boot + migrations smoke', 1)[1].split('- name:', 1)[0]
        self.assertIn("steps.docs-only.outputs.docs_only != 'true'", proof)
        self.assertIn("steps.generated-only.outputs.generated_only != 'true'", proof)
        self.assertIn("env.REVIEW_FIRST_MODE != 'enforce'", proof)
        self.assertNotIn('continue-on-error', proof)

    def test_same_canonical_selector_and_runtime_tests(self):
        producer = job('pr-gate')
        selector = job('affected-shards-select')
        self.assertIn('compute-affected-shards.py --cap "${CAP}" --time-budget --annotate-resources',producer)
        self.assertIn('compute-affected-shards.py',selector)
        self.assertIn('AFFECTED_SHARDS_CAP',producer)
        self.assertIn('AFFECTED_SHARDS_CAP',selector)
        self.assertIn('--cap "${CAP}"', selector)
        self.assertIn('--annotate-resources', selector)
        self.assertIn('--time-budget', selector)
        consumer=job('runtime-proofs', CI)
        # Server receipts stay in the managed consumer; native Worker coverage
        # uses the existing full-CI owner instead of compiling PDAL twice.
        categories = ['RemoteSourceExecutionProof', 'CopyFeaturesExecutionProof',
                      'LayerExecutionProof', 'ImageryClassifyExecutionProof',
                      'GeometryFormatExecutionProof', 'CalculateFieldExecutionProof']
        for category in categories:
            self.assertIn('Category=' + category, consumer)
        worker = job('worker-gdal-tests', CI)
        for marker in ['Category=RasterExecutionProof', 'Category=GDAL',
                       'Build production PDAL native tools for execution proofs',
                       'Prove the raster execution cases ran, not skipped']:
            self.assertIn(marker, worker)
        self.assertNotIn('Build production PDAL native tools', consumer)
        full_profile_proofs, separator, _ = consumer.partition('- name: Verify default PostGIS store profile')
        self.assertTrue(separator)
        commands = re.findall(r'^          dotnet test (.*?)(?=\n\s*\n|\n\s*- name:|\Z)',full_profile_proofs,re.S | re.M)
        self.assertEqual(len(commands), 5)
        for command in commands:
            self.assertIn('--no-build',command)
            self.assertIn('--no-restore',command)
        early = job('affected-shard')
        held = job('affected-shard-held')
        self.assertIn('needs: [affected-shards-select, server-test-producer, runner-select, flake-quarantine]', early)
        self.assertNotIn('needs.pr-gate.outputs', early)
        self.assertIn('needs.server-test-producer.outputs.producer-attempt', early)
        self.assertIn('needs.server-test-producer.outputs.managed-sdk-version', early)
        self.assertIn('needs: [affected-shards-select, pr-gate, server-test-producer, flake-quarantine]', held)
        self.assertIn('needs.pr-gate.outputs.producer-attempt', held)
        self.assertIn('needs.server-test-producer.outputs.producer-attempt', held)

    def test_fast_tests_run_once_on_a_pull_request(self):
        excludes_fast = "HONUA_SERVER_TEST_EXCLUDE_FAST"
        self.assertIn(excludes_fast + ": 'false'", job('affected-shard-held'))
        self.assertNotIn(excludes_fast, job('affected-shard'))
        self.assertIn('test-group: [server-fast, server-governance]', job('fast-server-tests'))
        path = ROOT / 'scripts/ci/compute-affected-shards.py'
        spec = importlib.util.spec_from_file_location('affected_shards', path)
        selector = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = selector
        spec.loader.exec_module(selector)
        config = json.loads((ROOT / '.github/ci-shards.json').read_text())
        shards = selector.matrix_include({'shards': [shard['name'] for shard in config['shards']]}, config)
        for lane, runs_server_tests in zip(selector.partition_producer_matrices(shards), (True, False)):
            self.assertEqual({runs_server_tests}, {
                selector.DEFAULT_TEST_PROJECT in selector.shard_projects(shard) for shard in lane})

    def test_local_only_projects_wired_in_pr_gate(self):
        producer = job('pr-gate')
        self.assertIn('partition-managed-producer.py local-only-projects', producer)
        self.assertIn('local-only-projects-file: artifacts/pr-gate/local-only-projects.json', producer)


if __name__ == '__main__':
    unittest.main()
