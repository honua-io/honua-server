import os
import json
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[2]


def workflow(name):
    return yaml.load((ROOT / '.github/workflows' / name).read_text(), Loader=yaml.BaseLoader)


class StoreProfileWorkflowTests(unittest.TestCase):
    def test_serving_formats_smoke_disables_excluded_test_providers(self):
        script = (ROOT / 'scripts/ci/smoke-serving-formats.sh').read_text()
        override = script.split('cat > "$work/override.yml" <<EOF\n', 1)[1].split('\nEOF', 1)[0]
        environment = yaml.load(override, Loader=yaml.BaseLoader)['services']['honua-server']['environment']
        for provider in ('Redshift', 'Snowflake', 'Databricks'):
            with self.subTest(provider=provider):
                self.assertEqual(environment.get(f'Experimental__Features__{provider}Provider'), 'false')

    def test_conformance_stacks_disable_excluded_test_providers(self):
        stacks = sorted((ROOT / 'docker/cite').glob('*/compose.yml'))
        stacks.append(ROOT / 'docker/cng/compose.yml')
        self.assertGreater(len(stacks), 1)
        for path in stacks:
            compose = yaml.load(path.read_text(), Loader=yaml.BaseLoader)
            for name, service in compose['services'].items():
                environment = service.get('environment', {})
                if isinstance(environment, list):
                    environment = dict(entry.split('=', 1) for entry in environment if '=' in entry)
                if environment.get('ASPNETCORE_ENVIRONMENT') != 'Test':
                    continue
                for provider in ('Redshift', 'Snowflake', 'Databricks'):
                    with self.subTest(stack=str(path.relative_to(ROOT)), service=name, provider=provider):
                        self.assertEqual(environment.get(f'Experimental__Features__{provider}Provider'), 'false')

    def test_release_bundle_promotes_verified_jit_postgis_digest(self):
        job = workflow('release-bundle.yml')['jobs']['rc-image']
        steps = job['steps']
        build = next(step for step in steps if step.get('id') == 'build')
        self.assertEqual(build['with']['file'], 'Dockerfile')
        self.assertIn('HONUA_STORE_PROFILE=postgis', build['with']['build-args'])
        verify = next(step for step in steps if step.get('name') == 'Verify RC JIT candidate before registry publication')
        self.assertIn('measure-serving-image.py "$CANDIDATE" --published --profile postgis --verify-jit-boundary', verify['run'])
        self.assertNotIn('--default-image', verify['run'], 'The AOT size target must not gate RC JIT promotion')
        self.assertIn('steps.build.outputs.digest', verify['env']['CANDIDATE'])
        text = (ROOT / '.github/workflows/release-bundle.yml').read_text()
        self.assertIn('${channel}-jit', text)
        self.assertIn(':latest-jit', text)
        self.assertNotIn('${channel}-aot', text)

    def test_release_inventory_registers_resolved_platform_manifest(self):
        jobs = workflow('release-security-assets.yml')['jobs']
        assets = jobs['assets']
        manifest = next(step for step in assets['steps']
                        if step.get('name') == 'Resolve the attestation-free platform manifest')
        self.assertIn('platform_ref=$platform_ref', manifest['run'])
        self.assertIn('>> "$GITHUB_OUTPUT"', manifest['run'])
        self.assertEqual(assets['outputs']['platform_ref'],
                         '${{ steps.' + manifest['id'] + '.outputs.platform_ref }}')
        register = jobs['register']
        self.assertEqual(register['env']['IMAGE'], '${{ needs.assets.outputs.platform_ref }}')
        command = next(step['run'] for step in register['steps']
                       if step.get('name') == 'Add the digest to the supported inventory')
        self.assertIn('--image "$IMAGE"', command)
        self.assertIn("--image '$IMAGE'", command)

    def test_release_manifest_step_exports_platform_digest_for_index_and_direct_inputs(self):
        steps = workflow('release-security-assets.yml')['jobs']['assets']['steps']
        script = next(step['run'] for step in steps
                      if step.get('name') == 'Resolve the attestation-free platform manifest')
        script = script.replace('${{ steps.names.outputs.asset_name }}', 'release-test')
        manifest_type = 'application/vnd.oci.image.manifest.v1+json'
        manifest = {'mediaType': manifest_type, 'layers': []}
        repository = 'ghcr.io/honua-io/honua-server@'
        platform_digest = 'sha256:' + 'a' * 64
        index = {'mediaType': 'application/vnd.oci.image.index.v1+json', 'manifests': [
            {'mediaType': manifest_type, 'digest': platform_digest,
             'platform': {'os': 'linux', 'architecture': 'amd64'}}]}
        docker = '''docker() {
  if [[ "$5" == "$SCAN_IMAGE" ]]; then
    printf '%s' "$SOURCE_MANIFEST"
  else
    printf '%s' "$PLATFORM_MANIFEST"
  fi
}
'''
        for source, digest in ((index, 'sha256:' + 'b' * 64), (manifest, platform_digest)):
            with self.subTest(index=source is index), tempfile.TemporaryDirectory() as directory:
                work = Path(directory)
                (work / 'scripts').symlink_to(ROOT / 'scripts', target_is_directory=True)
                output = work / 'output'
                environment = dict(os.environ, SCAN_IMAGE=repository + digest, SCAN_PLATFORM='linux/amd64',
                                   SOURCE_MANIFEST=json.dumps(source), PLATFORM_MANIFEST=json.dumps(manifest),
                                   GITHUB_ENV=str(work / 'env'), GITHUB_OUTPUT=str(output))
                subprocess.run(['bash', '-c', docker + script], cwd=work, env=environment, check=True)
                self.assertEqual(output.read_text().strip(), 'platform_ref=' + repository + platform_digest)
                self.assertEqual((work / 'release-test.attestation-free-ref.txt').read_text().strip(),
                                 repository + platform_digest)

    def test_shell_free_consumers_use_native_probe_and_external_http(self):
        jobs = workflow('security-nightly.yml')['jobs']
        steps = next(job['steps'] for job in jobs.values()
                     if any(step.get('id') == 'runtime-security' for step in job.get('steps', [])))
        security = next(step['run'] for step in steps if step.get('id') == 'runtime-security')
        self.assertIn('/app/honua-healthcheck --security', security)
        self.assertNotIn(' sh -c ', security)
        self.assertNotIn(' whoami', security)
        structure = next(step['run'] for step in steps if step.get('name') == 'Create structure test config')
        self.assertNotIn('commandTests:', structure)
        for name in ('wfs', 'wcs'):
            script = (ROOT / f'docker/cite/shared/tests/test-{name}-bootstrap.sh').read_text()
            self.assertNotIn('exec -T honua-server bash', script)

    def test_default_profile_verification_preserves_full_producer_and_runtime_proofs(self):
        jobs = workflow('pr-gate.yml')['jobs']
        producer_names = [step.get('name', '') for step in jobs['pr-gate']['steps']]
        verify_name = 'Verify default PostGIS store profile'
        self.assertNotIn(verify_name, producer_names)
        self.assertIn('Publish pristine managed test outputs', producer_names)
        self.assertIn('Honua.Server boot + migrations smoke', producer_names)
        consumer = workflow('ci.yml')['jobs']['runtime-proofs']
        self.assertEqual(consumer['needs'], 'build')
        steps = consumer['steps']
        names = [step.get('name', '') for step in steps]
        verify = steps[names.index(verify_name)]
        self.assertGreater(names.index(verify_name), names.index('Execute import and independent vector export fidelity proofs'))
        self.assertNotIn('Publish pristine managed test outputs', names)
        self.assertIn('-p:HonuaStoreProfile=postgis', verify['run'])
        self.assertIn('StoreProfileWritePolicyTests', verify['run'])
        self.assertIn('RunConfiguration.TreatNoTestsAsError=true', verify['run'])
        self.assertEqual(verify['env']['HONUA_EXPECTED_STORE_PROFILE'], 'postgis')
        self.assertNotIn('if', verify)

    def test_store_measurement_uses_heavy_runner_and_separate_profile_caches(self):
        jobs = workflow('store-image-size.yml')['jobs']
        job = jobs['measure']
        selector = jobs['runner-select']
        self.assertEqual(selector['uses'], './.github/workflows/advisory-runner-select.yml')
        self.assertEqual(selector['with']['hosted-runner'], 'ubuntu-24.04')
        self.assertEqual(job['needs'], 'runner-select')
        self.assertEqual(job['runs-on'], "${{ (!github.event.pull_request || github.event.pull_request.head.repo.full_name == github.repository) && fromJSON(needs.runner-select.outputs.runner || '\"ubuntu-24.04\"') || 'ubuntu-latest' }}")
        self.assertIn('always() && !cancelled()', job['if'])
        admission = workflow('advisory-runner-select.yml')['jobs']['select']
        self.assertIn('head.repo.full_name == github.repository', admission['runs-on'])
        self.assertIn('fromJSON(vars.HONUA_LIGHT_RUNNER)', admission['runs-on'])
        self.assertLessEqual(int(job['timeout-minutes']), 30)
        build = next(step for step in job['steps'] if step.get('name') == 'Build serving image')
        self.assertIn('matrix.profile', build['with']['cache-to'])
        self.assertIn('matrix.compilation', build['with']['cache-to'])
        self.assertIn('mode=max', build['with']['cache-to'])

    def test_store_matrix_jobs_use_isolated_local_images(self):
        job = workflow('store-image-size.yml')['jobs']['measure']
        reference = job.get('env', {}).get('IMAGE', '')
        for dimension in ('github.run_id', 'github.run_attempt', 'matrix.profile', 'matrix.compilation'):
            self.assertIn(dimension, reference)
        build = next(step for step in job['steps'] if step.get('name') == 'Build serving image')
        self.assertEqual(build['with']['tags'], '${{ env.IMAGE }}')
        text = (ROOT / '.github/workflows/store-image-size.yml').read_text()
        self.assertNotIn('honua-store-measure:current', text)
        for step in job['steps']:
            script = step.get('run', '')
            if any(command in script for command in ('docker image inspect', 'docker create',
                                                     'docker run --rm --env', 'smoke-serving-formats.sh',
                                                     'scripts/ci/measure-serving-image.py ', 'for version in before after')):
                self.assertIn('"$IMAGE"', script)

    def test_store_build_context_does_not_change_when_evidence_is_exported(self):
        job = workflow('store-image-size.yml')['jobs']['measure']
        prepare = next(step for step in job['steps'] if step.get('name') == 'Freeze serving build context')
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / 'source'
            source.mkdir()
            subprocess.run(['git', 'init', '-q', str(source)], check=True)
            (source / 'Dockerfile').write_text('FROM scratch\n')
            subprocess.run(['git', 'add', 'Dockerfile'], cwd=source, check=True)
            subprocess.run(['git', '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
                            'commit', '-qm', 'fixture'], cwd=source, check=True)
            temporary = root / 'runner'
            temporary.mkdir()
            environment = {**os.environ, 'RUNNER_TEMP': str(temporary)}
            subprocess.run(['bash', '-euo', 'pipefail', '-c', prepare['run']],
                           cwd=source, env=environment, check=True)
            context = temporary / 'store-image-context'
            self.assertEqual((context / 'Dockerfile').read_text(), 'FROM scratch\n')
            (source / 'artifacts').mkdir()
            (source / 'artifacts/image.oci.tar').write_bytes(b'exported image')
            self.assertFalse((context / 'artifacts').exists())
        builds = [step for step in job['steps'] if step.get('uses', '').startswith('docker/build-push-action@')]
        self.assertEqual(len(builds), 3)
        for build in builds:
            self.assertEqual(build['with']['context'], '${{ runner.temp }}/store-image-context')
            self.assertIn('runner.temp', build['with']['file'])
        concurrency = workflow('store-image-size.yml')['concurrency']
        self.assertIn('github.event.pull_request.number', concurrency['group'])
        self.assertEqual(concurrency['cancel-in-progress'], 'true')

    def test_full_ci_can_measure_images_without_opening_a_pr(self):
        ci = workflow('ci.yml')
        self.assertEqual(ci['jobs'].get('store-image-proofs', {}).get('uses'),
                         './.github/workflows/store-image-size.yml')
        self.assertIn('workflow_call', workflow('store-image-size.yml')['on'])
        self.assertIn('store-image-proofs', ci['jobs']['ci-gate']['needs'])

    def test_selected_image_proofs_cannot_be_skipped_or_red(self):
        for result in ('failure', 'cancelled', 'skipped', ''):
            with self.subTest(result=result):
                process = self.run_gate('true', result)
                self.assertNotEqual(process.returncode, 0, process.stdout)

    def test_selected_full_runs_require_both_interop_proofs(self):
        for name in ('GEOPARQUET_RESULT', 'GEOARROW_RESULT'):
            for result in ('failure', 'cancelled', 'skipped', ''):
                with self.subTest(name=name, result=result):
                    process = self.run_gate('true', 'success', **{name: result})
                    self.assertNotEqual(process.returncode, 0, process.stdout)

    def test_successful_or_unselected_image_proofs_leave_other_gates_intact(self):
        for required, result in (('true', 'success'), ('false', 'skipped')):
            with self.subTest(required=required, result=result):
                process = self.run_gate(required, result)
                self.assertEqual(process.returncode, 0, process.stderr)

    def test_publication_measures_every_variant_and_gates_default_before_promotion(self):
        job = workflow('deploy.yml')['jobs']['build-and-push']
        self.assertGreaterEqual(int(job['timeout-minutes']), 150,
                                'Native compilation must fit within the publication job budget')
        variants = {(row['image_key'], row['arch'], row['store_profile'])
                    for row in job['strategy']['matrix']['include']}
        self.assertEqual(variants, {(key, arch, profile)
                                   for key, profile in (('aot', 'postgis'), ('jit', 'postgis'), ('jit-full', 'full'))
                                   for arch in ('amd64', 'arm64')})
        steps = job['steps']
        names = [step.get('name', '') for step in steps]
        rows = job['strategy']['matrix']['include']
        for row in rows:
            self.assertEqual(row['tag_suffix'], {'jit': '', 'jit-full': '-full', 'aot': '-aot'}[row['image_key']])
        verify = steps[names.index('Verify serving candidate before registry publication')]
        self.assertIn('--published', verify['run'])
        self.assertNotIn('--default-image', verify['run'], 'The old AOT size target must not gate the JIT fallback')
        self.assertLess(names.index(verify['name']), names.index('Publish verified serving architecture tags'))
        self.assertNotIn('if', verify)
        self.assertEqual(verify['env']['IMAGE_TAGS'], '${{ steps.arch_tags.outputs.tags }}')
        manifests = workflow('deploy.yml')['jobs']['publish-manifests']['strategy']['matrix']['include']
        self.assertEqual([(row['tag_suffix'], row['compatibility_alias']) for row in manifests],
                         [('', '-jit'), ('-full', ''), ('-aot', '')])
        upload = steps[names.index('Upload exact published image sizes')]
        self.assertEqual(upload['if'], 'always()')
        self.assertEqual(upload['with']['if-no-files-found'], 'error')

    def test_optional_aot_cannot_block_default_publication(self):
        jobs = workflow('deploy.yml')['jobs']
        self.assertEqual(jobs['build-and-push'].get('continue-on-error'), "${{ matrix.image_key == 'aot' }}")
        self.assertEqual(jobs['publish-manifests'].get('continue-on-error'), "${{ matrix.tag_suffix == '-aot' }}")

    def test_nightly_publication_pins_the_native_aot_index(self):
        nightly = workflow('nightly-container-build.yml')['jobs']
        executor = nightly['compose-executor']
        self.assertIn('manifest-aot', executor['needs'])
        self.assertNotIn('manifest-jit', executor['needs'])
        text = (ROOT / '.github/workflows/nightly-container-build.yml').read_text()
        self.assertEqual(text.count('${{ needs.manifest-aot.outputs.image }}'), 4,
                         'the executor base, both bindings and the quickstart package use one AOT digest')
        self.assertNotIn('needs.manifest-jit.outputs', text)
        build = next(step for step in executor['steps'] if step.get('id') == 'executor_build')
        self.assertEqual(build['with']['build-args'], 'HONUA_SERVER_IMAGE=${{ needs.manifest-aot.outputs.image }}')
        jit_meta = next(step for step in nightly['manifest-jit']['steps'] if step.get('id') == 'meta')
        full_only = ",enable=${{ matrix.store_suffix != '' }}"
        for tag in jit_meta['with']['tags'].splitlines():
            with self.subTest(tag=tag):
                self.assertEqual(tag.endswith(full_only), '-jit' not in tag,
                                 'JIT may publish a default-named tag only for the full store')

    def test_nightly_aot_index_carries_the_default_tags(self):
        job = workflow('nightly-container-build.yml')['jobs']['manifest-aot']
        script = next(step['run'] for step in job['steps'] if step.get('id') == 'manifest')
        mapping = script[script.index('repository='):script.index('destinations=')]
        for tag, default in [('nightly-aot', 'nightly'), ('trunk-aot', 'trunk'),
                             ('nightly-aot-20261115', 'nightly-20261115'),
                             ('nightly-aot-abc1234', 'nightly-abc1234')]:
            with self.subTest(tag=tag):
                result = subprocess.run(['bash'], input=mapping + '\nprintf "%s" "$default_tag"',
                                        env={**os.environ, 'tag': 'ghcr.io/honua/server:' + tag},
                                        text=True, capture_output=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout, 'ghcr.io/honua/server:' + default)
        refused = subprocess.run(['bash'], input=mapping, text=True, capture_output=True,
                                 env={**os.environ, 'tag': 'ghcr.io/honua/server:nightly-jit'})
        self.assertNotEqual(refused.returncode, 0)
        self.assertIn('printf \'%s\\n\' "$tag" "$default_tag" | python3 scripts/ci/immutable-container-tags.py', script,
                      'both names go through the immutable-tag guard and one imagetools create')
        self.assertEqual(script.count('docker buildx imagetools create'), 1)
        proof = script[script.index('for repository in "${REGISTRY_GHCR}/${IMAGE_NAME_GHCR}" "docker.io/${IMAGE_NAME_DOCKERHUB}"; do'):]
        proof = proof[:proof.index('subject_name=')]
        self.assertLess(script.index('docker buildx imagetools create'), script.index('for repository in'))
        self.assertIn('aot_digest="$(index_digest "${repository}:nightly-aot-', proof)
        self.assertIn('default_digest="$(index_digest "${repository}:nightly-$', proof,
                      'digests are assigned first so a failed lookup stops the step')
        self.assertIn('[[ ! "$aot_digest" =~ ^sha256:[0-9a-f]{64}$ || "$default_digest" != "$aot_digest" ]]', proof)
        self.assertIn('exit 1', proof, 'a default tag that is not the AOT index must fail the publication')

    def test_nightly_default_tag_proof_refuses_missing_and_mismatched_digests(self):
        job = workflow('nightly-container-build.yml')['jobs']['manifest-aot']
        script = next(step['run'] for step in job['steps'] if step.get('id') == 'manifest')
        proof = script[script.index('for repository in'):script.index('subject_name=')]
        proof = proof.replace('${{ needs.select-candidate.outputs.sha7 }}', 'abc1234')
        aot = 'sha256:' + 'a' * 64
        for name, digests, expected in [
                ('same index', {'nightly-aot-abc1234': aot, 'nightly-abc1234': aot}, 0),
                ('different index', {'nightly-aot-abc1234': aot, 'nightly-abc1234': 'sha256:' + 'b' * 64}, 1),
                ('default missing', {'nightly-aot-abc1234': aot}, 1),
                ('both missing', {}, 1)]:
            with self.subTest(name=name):
                lookup = '\n'.join(f'    *:{tag}) echo {digest} ;;' for tag, digest in digests.items())
                stub = 'set -euo pipefail\nindex_digest() {\n  case "$1" in\n' + lookup + '\n    *) return 1 ;;\n  esac\n}\n'
                result = subprocess.run(['bash'], input=stub + proof, text=True, capture_output=True,
                                        env={**os.environ, 'REGISTRY_GHCR': 'ghcr.io', 'IMAGE_NAME_GHCR': 'honua/server',
                                             'IMAGE_NAME_DOCKERHUB': 'honua/server'})
                self.assertEqual(result.returncode != 0, bool(expected), result.stdout + result.stderr)

    def test_lifecycle_proves_manual_legacy_and_automated_compatible_rollback(self):
        steps = workflow('compose-release-lifecycle.yml')['jobs']['compose-release-lifecycle']['steps']
        catalog = next(step for step in steps if step.get('with', {}).get('repository') == 'honua-io/honua-release')
        self.assertRegex(catalog['with']['ref'], r'^[a-f0-9]{40}$')
        self.assertEqual(catalog['with']['persist-credentials'], 'false')
        journey = next(step for step in steps if 'tests/integration/test_compose_release_lifecycle.py' in step.get('run', ''))
        self.assertIn('install pytest jsonschema', journey['run'])
        self.assertIn('HONUA_DEPLOYMENT_CONFIGURATION_ROOT', journey['env'])
        self.assertLess(journey['run'].index('tests/integration/test_compose_manual_rc1_rollback.py'),
                        journey['run'].index('tests/integration/test_compose_release_lifecycle.py'))

    def test_nightly_jit_tag_mapping_uses_existing_architecture_tags(self):
        job = workflow('nightly-container-build.yml')['jobs']['manifest-jit']
        script = next(step['run'] for step in job['steps'] if step.get('id') == 'manifest')
        mapping = script[script.index('repository='):script.index('docker buildx imagetools create')]
        for tag, source in [('nightly-full', 'nightly-jit-full'), ('trunk-full', 'trunk-jit-full'),
                            ('nightly-abc1234-full', 'nightly-jit-abc1234-full'),
                            ('nightly-20261115-full', 'nightly-jit-20261115-full'),
                            ('nightly-jit', 'nightly-jit'), ('trunk-jit-full', 'trunk-jit-full')]:
            with self.subTest(tag=tag):
                result = subprocess.run(['bash'], input=mapping + '\nprintf "%s" "$source_tag"',
                                        env={**os.environ, 'tag': 'ghcr.io/honua/server:' + tag},
                                        text=True, capture_output=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout, 'ghcr.io/honua/server:' + source)
        for tag in ('nightly', 'trunk', 'nightly-abc1234', 'nightly-20261115'):
            with self.subTest(default_tag=tag):
                result = subprocess.run(['bash'], input=mapping, text=True, capture_output=True,
                                        env={**os.environ, 'tag': 'ghcr.io/honua/server:' + tag})
                self.assertNotEqual(result.returncode, 0, 'a default tag must never be built from JIT images')

    def run_gate(self, required, result, **overrides):
        script = workflow('ci.yml')['jobs']['ci-gate']['steps'][0]['run']
        script = re.sub(r'\$\{\{.*?\}\}', 'false', script)
        # The full-run interop proofs share the store images' selection.
        environment = {**os.environ, 'REQUIRE_MANAGED_BUILD': 'false', 'REQUIRE_FORMAT': 'false',
                       'REQUIRE_STORE_IMAGES': required, 'STORE_IMAGE_RESULT': result,
                       'GEOPARQUET_RESULT': result, 'GEOARROW_RESULT': result, **overrides}
        return subprocess.run(['bash'], input=script, env=environment, text=True, capture_output=True)


if __name__ == '__main__':
    unittest.main()
