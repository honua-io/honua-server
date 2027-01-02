import os
import json
from pathlib import Path
import re
import subprocess
import tempfile
from typing import NamedTuple
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[2]
_RELEASE_REPOSITORY = 'ghcr.io/honua-io/honua-server@'
_RELEASE_PLATFORM_DIGEST = 'sha256:' + 'a' * 64
_RELEASE_REQUESTED_DIGEST = 'sha256:' + 'b' * 64
_RELEASE_PULL_IDS = (_RELEASE_REPOSITORY, _RELEASE_PLATFORM_DIGEST, _RELEASE_REQUESTED_DIGEST)
_RELEASE_DOCKER = '''docker() {
  if [[ "${1-}" == login ]]; then cat >/dev/null; return 0; fi
  if [[ "${1-} ${2-} ${3-} ${4-}" == "buildx imagetools inspect --raw" ]]; then printf '%s' "$SOURCE_MANIFEST"; return 0; fi
  if [[ "${1-}" == pull ]]; then return 0; fi
  if [[ "${1-} ${2-}" == "image inspect" ]]; then printf '%s' "$INSPECT_JSON"; return 0; fi
  echo "unexpected docker $*" >&2
  return 1
}
'''


_WORKFLOWS = 'https://github.com/honua-io/honua-server/.github/workflows/'
_NIGHTLY_SIGNER = _WORKFLOWS + 'nightly-container-build.yml@refs/tags/nightly-candidate-3a03e6c'
_BUNDLE_SIGNER = _WORKFLOWS + 'release-bundle.yml@refs/heads/trunk'
_PROMOTION_TOOLS = '''gh() {
  local signer="$AOT_SIGNER"
  [[ "$*" == *"$SERVER_AOT_DIGEST"* ]] || signer="$JIT_SIGNER"
  while (($#)); do
    if [[ "$1" == --cert-identity-regex ]]; then [[ "$signer" =~ $2 ]] || return 1; fi
    shift
  done
}
docker() {
  if [[ "$*" == *--raw* ]]; then echo '{"mediaType":"application/vnd.oci.image.index.v1+json"}'
  elif [[ "$*" == *"$SERVER_AOT_DIGEST"* ]]; then echo "$AOT_IMAGE"
  else echo "$JIT_IMAGE"; fi
}
'''


class FakeRegistry(NamedTuple):
    """Refuses the first calls that name `refused`."""
    failures: int = 2
    error: str = 'unexpected status: 429 Too Many Requests'
    refused: str = 'docker.io/honuaio/honua-server:nightly-jit-abc1234-full-amd64'
    retry_budget: int = 480


def _image(compilation, **labels):
    kind = {'honua.runtime.profile': 'web', 'honua.runtime.compilation': compilation, 'honua.store.profile': 'postgis'}
    changed = {f'honua.{name}.profile': value for name, value in labels.items()}
    return {'config': {'Labels': {name: value for name, value in {**kind, **changed}.items() if value}}}


def _verify_promotion(changes):
    steps = workflow('promote-server-tags.yml')['jobs']['promote']['steps']
    script = next(step['run'] for step in steps if 'gh attestation verify' in step.get('run', ''))
    images = {'AOT_IMAGE': {'linux/amd64': _image('native-aot'), 'linux/arm64': _image('native-aot')},
              'JIT_IMAGE': _image('jit')}
    images.update({name: value for name, value in changes.items() if name in images})
    env = {'PATH': os.environ['PATH'], 'IMAGE': 'ghcr.io/honua-io/honua-server', 'AOT_SIGNER': _NIGHTLY_SIGNER,
           'JIT_SIGNER': _BUNDLE_SIGNER, 'SERVER_AOT_DIGEST': _RELEASE_PLATFORM_DIGEST,
           'SERVER_JIT_DIGEST': _RELEASE_REQUESTED_DIGEST, **changes,
           **{name: json.dumps(image) for name, image in images.items()}}
    return subprocess.run(['bash', '-c', _PROMOTION_TOOLS + script], env=env, capture_output=True, text=True)


def _run_release_pull():
    revision = 'e' * 40
    index = {'mediaType': 'application/vnd.oci.image.index.v1+json', 'manifests': [
        {'mediaType': 'application/vnd.oci.image.manifest.v1+json', 'digest': _RELEASE_PLATFORM_DIGEST,
         'platform': {'os': 'linux', 'architecture': 'amd64'}}]}
    inspected = [{'RepoDigests': [_RELEASE_REPOSITORY + _RELEASE_PLATFORM_DIGEST],
                  'Os': 'linux', 'Architecture': 'amd64', 'Id': 'sha256:' + 'c' * 64,
                  'Config': {'Labels': {'org.opencontainers.image.revision': revision}}}]
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        (work / 'scripts').symlink_to(ROOT / 'scripts', target_is_directory=True)
        environment = dict(os.environ, SCAN_IMAGE=_RELEASE_REPOSITORY + _RELEASE_REQUESTED_DIGEST,
                           SCAN_PLATFORM='linux/amd64', SCAN_REVISION=revision,
                           SOURCE_MANIFEST=json.dumps(index), INSPECT_JSON=json.dumps(inspected),
                           REGISTRY_TOKEN='unused', GITHUB_ACTOR='actor', RUNNER_TEMP=str(work),
                           GITHUB_ENV=str(work / 'env'), GITHUB_SERVER_URL='https://github.com',
                           GITHUB_REPOSITORY='honua-io/honua-server', GITHUB_RUN_ID='1')
        subprocess.run(['bash', '-c', _RELEASE_DOCKER + 'export -f docker\nbash scripts/security/bind-platform-image.sh'],
                       cwd=work, env=environment, check=True)
        identity = json.loads((work / 'existing-image-identity.json').read_text())
        return (work / 'env').read_text(), identity, (work / 'requested-manifest.json').is_file()


def workflow(name):
    return yaml.load((ROOT / '.github/workflows' / name).read_text(), Loader=yaml.BaseLoader)


class StoreProfileWorkflowTests(unittest.TestCase):
    def test_derived_zarr_worker_uses_serving_host_job_database(self):
        base = yaml.safe_load((ROOT / 'docker/cng/compose.yml').read_text())
        overlay = yaml.safe_load((ROOT / 'docker/cng/derived-zarr.yml').read_text())
        server_environment = dict(entry.split('=', 1) for entry in
                                  base['services']['honua-server']['environment'])
        worker = overlay['services']['zarr-worker']
        self.assertEqual(worker['environment']['ConnectionStrings__DefaultConnection'],
                         server_environment['ConnectionStrings__DefaultConnection'])
        self.assertEqual(worker['depends_on']['postgres']['condition'], 'service_healthy')
        self.assertIn('healthcheck', base['services']['postgres'])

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
        self.assertNotIn('--tag "${REGISTRY_GHCR}/${IMAGE_NAME}:latest"', text)

    def test_promote_server_tags_workflow_contract(self):
        doc = workflow('promote-server-tags.yml')
        inputs = doc['on']['workflow_dispatch']['inputs']
        self.assertEqual(
            set(inputs.keys()),
            {'server_aot_digest', 'release_version', 'channel', 'server_jit_digest', 'dry_run'},
        )
        self.assertEqual(inputs['dry_run']['default'], 'true')
        self.assertEqual(inputs['channel']['options'], ['rc', 'ga'])
        jobs = doc['jobs']
        self.assertEqual(jobs['authorize-publish']['uses'], './.github/workflows/publish-authorization.yml')
        promote = jobs['promote']
        self.assertEqual(promote['needs'], 'authorize-publish')
        self.assertEqual(promote['environment'], 'release-promote')
        self.assertEqual(
            promote['permissions'],
            {'contents': 'read', 'packages': 'write', 'attestations': 'read'},
        )
        text = (ROOT / '.github/workflows/promote-server-tags.yml').read_text()
        self.assertIn('gh attestation verify', text)
        self.assertNotIn('--prefer-index=false', text)
        for step in promote['steps']:
            uses = step.get('uses')
            if uses:
                self.assertRegex(uses, r'^[^@]+@[0-9a-f]{40}$')

    def test_promotion_accepts_the_server_images_of_their_own_build_workflows(self):
        for changes in ({}, {'AOT_SIGNER': _WORKFLOWS + 'nightly-container-build.yml@refs/heads/trunk'},
                        {'JIT_SIGNER': _NIGHTLY_SIGNER}, {'SERVER_JIT_DIGEST': ''}):
            with self.subTest(changes=changes):
                result = _verify_promotion(changes)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_promotion_refuses_another_signer_or_image_kind(self):
        aot = _image('native-aot')
        for name, changes in {
            'other workflow': {'AOT_SIGNER': _WORKFLOWS + 'install-images.yml@refs/heads/trunk'},
            'other branch': {'AOT_SIGNER': _WORKFLOWS + 'nightly-container-build.yml@refs/heads/feature'},
            'JIT signer for the AOT image': {'AOT_SIGNER': _BUNDLE_SIGNER},
            'JIT image from another workflow': {'JIT_SIGNER': _WORKFLOWS + 'worker-gdal-image.yml@refs/heads/trunk'},
            'JIT image as the AOT image': {'AOT_IMAGE': {'linux/amd64': _image('jit')}},
            'AOT image as the JIT image': {'JIT_IMAGE': aot},
            'function image': {'AOT_IMAGE': {'linux/amd64': _image('native-aot', store=None)}},
            'executor image': {'AOT_IMAGE': {'linux/amd64': _image('native-aot', runtime='compose-executor')}},
            'full store profile': {'JIT_IMAGE': _image('jit', store='full')},
            'one platform differs': {'AOT_IMAGE': {'linux/amd64': aot, 'linux/arm64': _image('jit')}},
            'no labels': {'AOT_IMAGE': {'linux/amd64': {'config': {}}}},
            'no platform': {'AOT_IMAGE': {}},
        }.items():
            with self.subTest(name):
                self.assertNotEqual(_verify_promotion(changes).returncode, 0)

    def test_release_bundle_reports_rc_budget(self):
        steps = workflow('release-bundle.yml')['jobs']['rc-image']['steps']
        verify = next(step for step in steps if step.get('name') == 'Verify RC JIT candidate before registry publication')
        self.assertIn('--release-stage rc', verify['run'])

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
        manifest = {'schemaVersion': 2, 'mediaType': manifest_type,
                    'config': {'mediaType': 'application/vnd.oci.image.config.v1+json',
                               'digest': 'sha256:' + 'c' * 64, 'size': 2}, 'layers': []}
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

    def test_release_scan_keeps_the_published_digest_in_the_vex_document(self):
        steps = workflow('release-security-assets.yml')['jobs']['assets']['steps']
        pull = next(step['run'] for step in steps
                    if step.get('name') == 'Pull the release image and bind its identity')
        vex = next(step['run'] for step in steps
                   if step.get('name') == 'Generate the release OpenVEX document')
        trivy = next(step for step in steps if step.get('name') == 'Scan with the release VEX applied')
        self.assertIn('bash scripts/security/bind-platform-image.sh', pull)
        self.assertIn('--image "$SCAN_IMAGE"', vex)
        self.assertIn('"$PLATFORM_REF" != "$SCAN_IMAGE"', vex)
        script = (ROOT / 'scripts/security/bind-platform-image.sh').read_text()
        persisted = script.split('>> "$GITHUB_ENV"', 1)[0].rsplit('{', 1)[1]
        self.assertEqual(['echo "REQUESTED_IMAGE=$requested"', 'echo "RESOLVED_IMAGE=$resolved"'],
                         [line.strip() for line in persisted.splitlines() if line.strip() and line.strip() != '}'])
        self.assertEqual(trivy['with']['image-ref'], '${{ env.RESOLVED_IMAGE }}')
        saved, identity, manifest = _run_release_pull()
        repository, platform_digest, requested_digest = _RELEASE_PULL_IDS
        self.assertIn('RESOLVED_IMAGE=' + repository + platform_digest, saved)
        self.assertIn('REQUESTED_IMAGE=' + repository + requested_digest, saved)
        self.assertNotIn('SCAN_IMAGE=', saved)
        self.assertEqual(repository + platform_digest, identity['image'])
        self.assertEqual(repository + requested_digest, identity['requestedImage'])
        self.assertTrue(manifest)

    def test_shell_free_consumers_use_native_probe_and_external_http(self):
        jobs = workflow('security-nightly.yml')['jobs']
        steps = next(job['steps'] for job in jobs.values()
                     if any(step.get('id') == 'runtime-security' for step in job.get('steps', [])))
        security = next(step['run'] for step in steps if step.get('id') == 'runtime-security')
        self.assertIn('/app/honua-healthcheck --security', security)
        self.assertNotIn(' sh -c ', security)
        self.assertNotIn(' whoami', security)
        start = next(step['run'] for step in steps if step.get('name') == 'Start container for runtime security analysis')
        self.assertIn('--read-only', start)
        self.assertIn('--cap-drop ALL', start)
        self.assertIn('--security-opt no-new-privileges:true', start)
        self.assertIn('--tmpfs /tmp/honua:rw,noexec,nosuid,size=256m,uid=1001,gid=1001,mode=750', start)
        self.assertIn('--tmpfs /var/lib/honua/storage:rw,noexec,nosuid,uid=1001,gid=1001,mode=750', start)
        self.assertNotRegex(start, r'--tmpfs\s+/tmp(?:\s|\\|$)')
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
        self.assertEqual(consumer['needs'], ['build', 'changes'])
        steps = consumer['steps']
        names = [step.get('name', '') for step in steps]
        verify = steps[names.index(verify_name)]
        self.assertGreater(names.index(verify_name), names.index('Execute import and independent vector export fidelity proofs'))
        self.assertNotIn('Publish pristine managed test outputs', names)
        self.assertIn('-p:HonuaStoreProfile=postgis', verify['run'])
        self.assertIn('StoreProfileWritePolicyTests', verify['run'])
        self.assertIn('RunConfiguration.TreatNoTestsAsError=true', verify['run'])
        self.assertEqual(verify['env']['HONUA_EXPECTED_STORE_PROFILE'], 'postgis')
        self.assertEqual(verify['if'], "${{ !cancelled() && steps.runtime-proofs-ready.outcome == 'success' }}")

    def test_store_measurement_keeps_native_compiles_hosted_and_a_read_only_profile_cache(self):
        jobs = workflow('store-image-size.yml')['jobs']
        job = jobs['measure']
        selector = jobs['runner-select']
        self.assertEqual(selector['uses'], './.github/workflows/advisory-runner-select.yml')
        self.assertEqual(selector['with']['hosted-runner'], 'ubuntu-24.04')
        self.assertEqual(job['needs'], 'runner-select')
        self.assertEqual(
            job['runs-on'],
            "${{ matrix.arch == 'arm64' && 'ubuntu-24.04-arm' || matrix.compilation == 'aot' && 'ubuntu-24.04' || (!github.event.pull_request || github.event.pull_request.head.repo.full_name == github.repository) && fromJSON(needs.runner-select.outputs.runner || '\"ubuntu-24.04\"') || 'ubuntu-latest' }}")
        self.assertIn('always() && !cancelled()', job['if'])
        admission = workflow('advisory-runner-select.yml')['jobs']['select']
        # honua-light hosts only offer the snap AWS CLI, which cannot start in the runner sandbox.
        self.assertEqual(admission['runs-on'], 'ubuntu-latest')
        budgets = re.fullmatch(
            r"\$\{\{ matrix.compilation == 'aot' && (\d+) \|\| (\d+) \}\}",
            job['timeout-minutes'])
        self.assertIsNotNone(budgets, 'Store builds must use separate AOT and JIT budgets')
        aot_minutes, jit_minutes = map(int, budgets.groups())
        nightly_aot = workflow('nightly-container-build.yml')['jobs']['build-aot']
        self.assertEqual(aot_minutes, int(nightly_aot['timeout-minutes']))
        self.assertGreater(aot_minutes, jit_minutes)
        self.assertGreater(jit_minutes, 0)
        self.assertLessEqual(jit_minutes, 30)
        build = next(step for step in job['steps'] if step.get('name') == 'Build serving image')
        self.assertEqual(
            build['with']['cache-from'],
            'type=registry,ref=ghcr.io/honua-io/honua-server/buildcache:${{ matrix.cache_scope }}')
        # Per-commit compiler layers are never reused; exporting them only
        # lengthened every measurement and filled the Actions cache quota.
        for step in job['steps']:
            self.assertNotIn('cache-to', step.get('with', {}), step.get('name'))

    def test_store_measurement_builder_keeps_its_cache_between_solves(self):
        steps = workflow('store-image-size.yml')['jobs']['measure']['steps']
        setup = next(step for step in steps if step.get('uses', '').startswith('docker/setup-buildx-action@'))
        config = setup.get('with', {}).get('buildkitd-config-inline', '')
        self.assertEqual([line.strip() for line in config.splitlines()], ['[worker.oci]', 'gc = false'])
        self.assertNotIn('cleanup', setup.get('with', {}))

    def test_store_script_tests_run_in_one_measurement_leg(self):
        job = workflow('store-image-size.yml')['jobs']['measure']
        legs = [(leg['profile'], leg['compilation']) for leg in job['strategy']['matrix']['include']]
        self.assertEqual(legs.count(('postgis', 'jit')), 1)
        tests = next(step for step in job['steps'] if step.get('name') == 'Test measurement and health probe')
        self.assertEqual(tests.get('if'), "matrix.profile == 'postgis' && matrix.compilation == 'jit'")
        self.assertNotIn('matrix.', tests['run'])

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

    def test_loaded_image_and_its_size_evidence_come_from_one_solve(self):
        steps = workflow('store-image-size.yml')['jobs']['measure']['steps']
        build = next(step for step in steps if step.get('name') == 'Build serving image')
        outputs = [line.strip() for line in build['with']['outputs'].splitlines() if line.strip()]
        self.assertEqual(outputs[0], 'type=docker')
        self.assertTrue(outputs[1].startswith('type=oci,dest=artifacts/image.oci.tar,'))
        self.assertNotIn('load', build['with'])
        writers = [step.get('name') for step in steps
                   if step.get('uses', '').startswith('docker/build-push-action@')
                   and 'image.oci.tar' in str(step.get('with', {}))]
        self.assertEqual(writers, ['Build serving image'])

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
        self.assertEqual(len(builds), 2)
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
            self.assertEqual(row['tag_suffix'], {'aot': '', 'jit': '-jit', 'jit-full': '-full'}[row['image_key']])
        build = steps[names.index('Build serving candidate by digest')]
        self.assertIn('HONUA_INCLUDE_ORACLE=false', build['with']['build-args'])
        verify = steps[names.index('Verify serving candidate before registry publication')]
        self.assertIn('--published', verify['run'])
        self.assertLess(names.index(verify['name']), names.index('Publish verified serving architecture tags'))
        self.assertNotIn('if', verify)
        self.assertEqual(verify['env']['IMAGE_TAGS'], '${{ steps.arch_tags.outputs.tags }}')
        manifests = workflow('deploy.yml')['jobs']['publish-manifests']['strategy']['matrix']['include']
        self.assertEqual([(row['tag_suffix'], row['compatibility_alias']) for row in manifests],
                         [('', '-aot'), ('-jit', ''), ('-full', '')])
        upload = steps[names.index('Upload exact published image sizes')]
        self.assertEqual(upload['if'], 'always()')
        self.assertEqual(upload['with']['if-no-files-found'], 'error')

    def test_tag_release_aot_is_blocking_default(self):
        jobs = workflow('deploy.yml')['jobs']
        self.assertNotIn('continue-on-error', jobs['build-and-push'])
        self.assertNotIn('continue-on-error', jobs['publish-manifests'])

    def test_deploy_trivy_sarif_filters_fixable_high_critical_and_archives_inventory(self):
        steps = workflow('deploy.yml')['jobs']['build-and-push']['steps']
        sarif_step = next(step for step in steps if '--format sarif' in step.get('run', ''))
        self.assertIn('--severity HIGH,CRITICAL', sarif_step['run'])
        self.assertIn('--ignore-unfixed', sarif_step['run'])
        inventory_step = next(step for step in steps if '--format json' in step.get('run', ''))
        self.assertEqual(inventory_step.get('if'), "always() && steps.scan_prep.outcome == 'success'")
        self.assertIn('--severity HIGH,CRITICAL', inventory_step['run'])
        self.assertNotIn('--ignore-unfixed', inventory_step['run'])
        self.assertNotIn('--ignorefile', inventory_step['run'])
        upload_step = next(step for step in steps if step.get('name') == 'Upload Trivy unfixed-inclusive inventory')
        self.assertEqual(upload_step['with']['name'], 'trivy-inventory-${{ matrix.image_key }}-${{ matrix.arch }}')
        self.assertEqual(upload_step['with']['path'], 'trivy-inventory-${{ matrix.image_key }}-${{ matrix.arch }}.json')

    def test_nightly_default_tags_and_customer_package_use_aot(self):
        nightly = workflow('nightly-container-build.yml')['jobs']
        executor = nightly['compose-executor']
        self.assertIn('manifest-aot', executor['needs'])
        self.assertNotIn('manifest-jit', executor['needs'])
        executor_text = json.dumps(executor)
        self.assertIn('needs.manifest-aot.outputs.image', executor_text)
        self.assertNotIn('needs.manifest-jit.outputs.image', executor_text)
        jit_meta = next(step for step in nightly['manifest-jit']['steps'] if step.get('id') == 'meta')
        bare = [line for line in jit_meta['with']['tags'].splitlines()
                if re.fullmatch(r'type=raw,value=(nightly|trunk)(-\$\{\{ needs\.[^}]+\}\})?\$\{\{ matrix\.store_suffix \}\}.*', line)]
        self.assertEqual(len(bare), 4)
        for line in bare:
            self.assertTrue(line.endswith(",enable=${{ matrix.store_suffix != '' }}"), line)
        jit_script = next(step['run'] for step in nightly['manifest-jit']['steps'] if step.get('id') == 'manifest')
        self.assertIn('subject_ref="${subject_name}:nightly-jit-${{ needs.select-candidate.outputs.sha7 }}"', jit_script)

    def test_nightly_aot_tags_publish_their_default_alias_in_one_index(self):
        job = workflow('nightly-container-build.yml')['jobs']['manifest-aot']
        script = next(step['run'] for step in job['steps'] if step.get('id') == 'manifest')
        mapping = script[script.index('repository='):script.index('destinations=')]
        create = script[script.index('destinations='):script.index('docker buildx imagetools create')]
        self.assertIn('"$tag" "$default_tag"', create)
        for tag, alias in [('nightly-aot', 'nightly'), ('trunk-aot', 'trunk'),
                           ('nightly-aot-20261117', 'nightly-20261117'), ('nightly-aot-abc1234', 'nightly-abc1234')]:
            with self.subTest(tag=tag):
                result = subprocess.run(['bash'], input=mapping + '\nprintf "%s" "$default_tag"',
                                        env={**os.environ, 'tag': 'ghcr.io/honua/server:' + tag},
                                        text=True, capture_output=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout, 'ghcr.io/honua/server:' + alias)
        result = subprocess.run(['bash'], input=mapping, env={**os.environ, 'tag': 'ghcr.io/honua/server:nightly-jit'},
                                text=True, capture_output=True)
        self.assertNotEqual(result.returncode, 0)

    def test_lifecycle_proves_fresh_managed_candidate_and_postgres_recovery(self):
        job = workflow('compose-release-lifecycle.yml')['jobs']['compose-release-lifecycle']
        steps = job['steps']
        self.assertNotIn('continue-on-error', job)
        candidate = next(step for step in steps if step.get('name') == 'Build production candidate image')
        self.assertEqual(candidate['with']['file'], 'docker/Dockerfile.aot')
        self.assertIn('buildcache:honua-aot-amd64', candidate['with']['cache-from'])
        managed_test = 'tests/integration/test_compose_managed_custody_lifecycle.py'
        partitioned_restore = ('tests/integration/test_compose_manual_rc1_rollback.py'
                               '::test_manual_database_restore_replaces_partitioned_schema')
        journey = next(step for step in steps if managed_test in step.get('run', ''))
        self.assertNotIn('if', journey)
        self.assertNotIn('continue-on-error', journey)
        self.assertIn('install pytest jsonschema', journey['run'])
        self.assertIn("docker image inspect --format '{{.Id}}' honua-lifecycle:candidate", journey['run'])
        self.assertIn(partitioned_restore, journey['run'])
        scripts = '\n'.join(step.get('run', '') for step in steps)
        self.assertNotIn('build-lifecycle-prior.sh', scripts)
        self.assertNotIn('HONUA_DEPLOYMENT_CONFIGURATION_ROOT', scripts)
        self.assertNotIn('tests/integration/test_compose_release_lifecycle.py', scripts)
        scope = next(step for step in steps if step.get('name') == 'Report lifecycle qualification scope')
        self.assertIn('outside this qualification', scope['run'])

    def test_store_measurement_verifies_arm64_aot_as_primary(self):
        jobs = workflow('store-image-size.yml')['jobs']
        self.assertNotIn('measure-arm64', jobs, 'ARM64 measurement must reuse the parameterized measure matrix')
        job = jobs['measure']
        self.assertNotIn('continue-on-error', job)
        self.assertIn('matrix.arch', job['env']['IMAGE'])
        arm64_leg = next(
            row for row in job['strategy']['matrix']['include']
            if row.get('arch') == 'arm64' and row.get('compilation') == 'aot'
        )
        self.assertEqual(arm64_leg['profile'], 'postgis')
        self.assertEqual(arm64_leg['platform'], 'linux/arm64')
        self.assertEqual(arm64_leg['dockerfile'], 'docker/Dockerfile.aot')
        self.assertEqual(arm64_leg['cache_scope'], 'honua-aot-arm64')
        build = next(step for step in job['steps'] if step.get('name') == 'Build serving image')
        self.assertEqual(build['with']['platforms'], '${{ matrix.platform }}')
        smoke = next(step for step in job['steps'] if step.get('name') == 'Smoke import format support and rendering')
        self.assertIn('smoke-serving-formats.sh "$IMAGE"', smoke['run'])

    def test_store_measurement_does_not_mask_amd64_aot_failures(self):
        job = workflow('store-image-size.yml')['jobs']['measure']
        amd64_aot_leg = next(
            row for row in job['strategy']['matrix']['include']
            if row.get('arch') == 'amd64' and row.get('compilation') == 'aot'
        )
        self.assertEqual(amd64_aot_leg['profile'], 'postgis')
        self.assertEqual(amd64_aot_leg['dockerfile'], 'docker/Dockerfile.aot')
        self.assertNotIn('continue-on-error', job)

    def test_nightly_jit_tag_mapping_uses_existing_architecture_tags(self):
        job = workflow('nightly-container-build.yml')['jobs']['manifest-jit']
        script = next(step['run'] for step in job['steps'] if step.get('id') == 'manifest')
        start = script.index('repository=')
        mapping = script[start:script.index('esac', start) + len('esac')]
        for tag, source in [('nightly', 'nightly-jit'), ('trunk', 'trunk-jit'),
                            ('nightly-full', 'nightly-jit-full'), ('trunk-full', 'trunk-jit-full'),
                            ('nightly-abc1234-full', 'nightly-jit-abc1234-full'),
                            ('nightly-jit', 'nightly-jit'), ('trunk-jit-full', 'trunk-jit-full')]:
            with self.subTest(tag=tag):
                result = subprocess.run(['bash'], input=mapping + '\nprintf "%s" "$source_tag"',
                                        env={**os.environ, 'tag': 'ghcr.io/honua/server:' + tag},
                                        text=True, capture_output=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout, 'ghcr.io/honua/server:' + source)

    @staticmethod
    def _install_manifest_scripts(root: Path, retry_budget: int) -> None:
        library = root / 'scripts/ci/lib/retry-registry.sh'
        library.parent.mkdir(parents=True)
        source = (ROOT / 'scripts/ci/lib/retry-registry.sh').read_text(encoding='utf-8')
        library.write_text(source.replace('retry_budget_seconds=480', f'retry_budget_seconds={retry_budget}'),
                           encoding='utf-8')
        (root / 'scripts/ci/immutable-container-tags.py').write_text(
            'import sys\nprint(sys.stdin.read(), end="")\n', encoding='utf-8')

    @classmethod
    def _run_manifest_with_fake_docker(
            cls, script: str, tags: list[str], registry: FakeRegistry = FakeRegistry()
    ) -> tuple[subprocess.CompletedProcess[str], list[str], list[str]]:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            cls._install_manifest_scripts(root, registry.retry_budget)
            log, sleeps, attempts = root / 'docker.log', root / 'sleeps.log', root / 'attempts'
            attempts.write_text('0', encoding='utf-8')
            bin_dir = root / 'bin'
            bin_dir.mkdir()
            docker = bin_dir / 'docker'
            docker.write_text(
                '#!/usr/bin/env bash\nset -euo pipefail\nprintf "%s\\n" "$*" >> "$LOG"\n'
                'if [[ "$*" == *"$REFUSED"* ]]; then\n'
                '  n=$(( $(cat "$ATTEMPTS") + 1 )); printf "%s" "$n" > "$ATTEMPTS"\n'
                '  if [ "$n" -le "$FAILURES" ]; then echo "ERROR: $REGISTRY_ERROR" >&2; exit 7; fi\n'
                'fi\n'
                'if [[ "$*" == *"imagetools inspect"* ]]; then echo "sha256:read"; fi\n',
                encoding='utf-8',
            )
            docker.chmod(0o755)
            sleep = bin_dir / 'sleep'
            sleep.write_text('#!/usr/bin/env bash\nprintf "%s\\n" "$1" >> "$SLEEPS"\n', encoding='utf-8')
            sleep.chmod(0o755)
            env = {
                **os.environ, 'PATH': f"{bin_dir}:{os.environ['PATH']}", 'TAGS': '\n'.join(tags),
                'IMAGE_VERSION': '2026.1.0-nightly.gabc1234', 'RELEASE_VERSION': '2026.1.0-nightly.gabc1234',
                'CANDIDATE_SHA': 'a' * 40, 'REGISTRY_GHCR': 'ghcr.io', 'IMAGE_NAME_GHCR': 'honua-io/honua-server',
                'LOG': str(log), 'SLEEPS': str(sleeps), 'ATTEMPTS': str(attempts),
                'FAILURES': str(registry.failures), 'REGISTRY_ERROR': registry.error, 'REFUSED': registry.refused,
                'GITHUB_OUTPUT': str(root / 'output'), 'ECS_ONLY': 'false',
            }
            result = subprocess.run(['bash', '-c', script], cwd=root, env=env, text=True, capture_output=True)
            calls = log.read_text(encoding='utf-8').splitlines() if log.exists() else []
            delays = sleeps.read_text(encoding='utf-8').splitlines() if sleeps.exists() else []
            return result, calls, delays

    @staticmethod
    def _full_manifest_script():
        job = workflow('nightly-container-build.yml')['jobs']['manifest-jit']
        script = next(step['run'] for step in job['steps'] if step.get('id') == 'manifest')
        return script.replace('${{ matrix.store_suffix }}', '-full').replace(
            '${{ needs.select-candidate.outputs.sha7 }}', 'abc1234')

    def test_nightly_jit_manifest_fails_when_the_registry_keeps_failing(self):
        tags = ['docker.io/honuaio/honua-server:nightly-jit-abc1234-full']
        cases = [('unexpected status: 401 Unauthorized', 1, []),
                 ('sha256:ab429cd: unexpected status: 401 Unauthorized', 1, []),
                 ('sha256:ab-429-cd: unexpected status: 401 Unauthorized', 1, []),
                 ('unexpected status: 429 Too Many Requests', 5, ['15', '30', '60', '120'])]
        for error, attempts, waits in cases:
            with self.subTest(error=error):
                result, calls, delays = self._run_manifest_with_fake_docker(
                    self._full_manifest_script(), tags, FakeRegistry(99, error))
                self.assertEqual(result.returncode, 7, result.stdout + result.stderr)
                self.assertIn(error, result.stderr)
                self.assertEqual((len(calls), delays), (attempts, waits))

    def test_nightly_jit_manifest_stops_retrying_when_its_time_budget_is_spent(self):
        result, calls, delays = self._run_manifest_with_fake_docker(
            self._full_manifest_script(), ['docker.io/honuaio/honua-server:nightly-jit-abc1234-full'],
            FakeRegistry(failures=99, retry_budget=20))
        self.assertEqual((result.returncode, len(calls), delays), (7, 2, ['15']))

    def test_nightly_aot_manifests_retry_a_throttled_registry_and_stop_at_a_permanent_error(self):
        jobs = workflow('nightly-container-build.yml')['jobs']
        for job, tag in [('manifest-aot', 'nightly-aot-abc1234'), ('manifest-lambda-aot', 'nightly-lambda-aot-abc1234')]:
            script = next(step['run'] for step in jobs[job]['steps'] if step.get('id') == 'manifest').replace(
                '${{ needs.select-candidate.outputs.sha7 }}', 'abc1234')
            reference = f'ghcr.io/honua-io/honua-server:{tag}'
            for command, refused, earlier in [('create', f'{reference}-amd64', 0), ('inspect', f'inspect {reference}', 1)]:
                with self.subTest(job=job, command=command):
                    result, calls, delays = self._run_manifest_with_fake_docker(
                        script, [reference], FakeRegistry(refused=refused))
                    self.assertEqual((result.returncode, delays), (0, ['15', '30']), result.stderr)
                    self.assertEqual(sum(f'imagetools {command}' in call for call in calls), 3, calls)
                    result, calls, delays = self._run_manifest_with_fake_docker(
                        script, [reference], FakeRegistry(99, 'unexpected status: 401 Unauthorized', refused))
                    self.assertEqual((result.returncode, len(calls), delays), (7, earlier + 1, []), result.stderr)

    def test_nightly_manifests_take_the_retry_from_the_commit_of_their_own_workflow(self):
        jobs = workflow('nightly-container-build.yml')['jobs']
        for job in ('manifest-aot', 'manifest-lambda-aot', 'manifest-jit'):
            with self.subTest(job=job):
                refusal, checkout = jobs[job]['steps'][:2]
                self.assertIn('"${CANDIDATE_SHA}" != "${GITHUB_SHA}"', refusal['run'])
                self.assertEqual(checkout['with']['ref'], refusal['env']['CANDIDATE_SHA'])
                self.assertIn('scripts/ci/lib/retry-registry.sh', checkout['with']['sparse-checkout'].splitlines())

    def test_nightly_jit_manifest_batches_by_source_tag_and_retries_429(self):
        script = self._full_manifest_script()
        tags = [
            'ghcr.io/honua-io/honua-server:nightly-full', 'ghcr.io/honua-io/honua-server:nightly-jit-full',
            'docker.io/honuaio/honua-server:nightly-full', 'docker.io/honuaio/honua-server:nightly-jit-full',
            'docker.io/honuaio/honua-server:trunk-full', 'docker.io/honuaio/honua-server:trunk-jit-full',
            'docker.io/honuaio/honua-server:nightly-abc1234-full',
            'docker.io/honuaio/honua-server:nightly-jit-abc1234-full',
        ]
        result, calls, delays = self._run_manifest_with_fake_docker(script, tags)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        # 4 source_tag groups (ghcr nightly, docker nightly, docker trunk, docker sha7) + 2 retries on sha7
        self.assertEqual(len(calls), 6, calls)
        expected = [
            ('ghcr.io/honua-io/honua-server', 'nightly-full', 'nightly-jit-full', 'nightly-jit-full', 1),
            ('docker.io/honuaio/honua-server', 'nightly-full', 'nightly-jit-full', 'nightly-jit-full', 1),
            ('docker.io/honuaio/honua-server', 'trunk-full', 'trunk-jit-full', 'trunk-jit-full', 1),
            ('docker.io/honuaio/honua-server', 'nightly-abc1234-full', 'nightly-jit-abc1234-full',
             'nightly-jit-abc1234-full', 3),
        ]
        for repo, alias, primary, src, count in expected:
            needle = f'-t {repo}:{alias} -t {repo}:{primary}'
            suffix = f'{repo}:{src}-amd64 {repo}:{src}-arm64'
            self.assertEqual(sum(needle in c and c.endswith(suffix) for c in calls), count, calls)
        self.assertEqual(delays, ['15', '30'])

    def test_nightly_container_build_runs_candidate_aot_certification_tests(self):
        job = workflow('nightly-container-build.yml')['jobs']['candidate-aot-certification']
        self.assertIn('manifest-aot', job['needs'])
        run_step = next(step for step in job['steps'] if step.get('id') == 'run-tests')
        self.assertEqual(run_step['env']['HONUA_CANDIDATE_IMAGE'], '${{ needs.manifest-aot.outputs.image }}')
        self.assertIn('Category=CandidateCertification', run_step['run'])
        prove_step = next(step for step in job['steps'] if step.get('name') == 'Prove all candidate certification tests executed')
        self.assertIn('scripts/ci/assert-trx-executed.py', prove_step['run'])
        self.assertIn('--min-passed 5', prove_step['run'])
        self.assertIn('--max-skipped 0', prove_step['run'])

    def test_cite_evidence_report_runs_on_schedule_outside_quiet_window_and_on_release_tags(self):
        triggers = workflow('cite-evidence-report.yml')['on']
        self.assertIn('schedule', triggers)
        for entry in triggers['schedule']:
            minute, hour, *_ = entry['cron'].split()
            minutes_utc = int(hour) * 60 + int(minute)
            self.assertFalse(12 * 60 <= minutes_utc <= 13 * 60 + 15, f"cron {entry['cron']} falls in 12:00-13:15 UTC quiet window")
        self.assertIn('v*.*.*', triggers['push']['tags'])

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
