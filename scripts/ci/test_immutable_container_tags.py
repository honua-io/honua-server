"""Offline coverage for immutable candidate image publication."""
import contextlib
import io
import subprocess
import tempfile
import textwrap
import importlib.util
import json
import itertools
import os
import re
import sys
from pathlib import Path
import unittest
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location('immutable_container_tags', Path(__file__).with_name('immutable-container-tags.py'))


class ImmutableTagsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.module = importlib.util.module_from_spec(SPEC)
        SPEC.loader.exec_module(cls.module)

    def setUp(self):
        profile = patch.object(self.module, 'supports_full_variant', return_value=True)
        profile.start()
        self.addCleanup(profile.stop)
        layout = patch.object(self.module, 'uses_jit_default', return_value=True)
        layout.start()
        self.addCleanup(layout.stop)
        sleep = patch.object(self.module.time, 'sleep')
        sleep.start()
        self.addCleanup(sleep.stop)

    def query(self, *results):
        digest = 'sha256:' + 'a' * 64
        runs = [subprocess.CompletedProcess([], bool(error), '' if error else digest, error) for error in results]
        with patch.object(self.module.subprocess, 'run', side_effect=runs) as run, \
             patch.object(self.module.time, 'sleep') as sleep, contextlib.redirect_stderr(io.StringIO()):
            try:
                outcome = self.module.inspect('docker.io/honua/server:tag')
            except RuntimeError as error:
                outcome = str(error)
        return outcome, run.call_count, [call.args[0] for call in sleep.call_args_list]

    def test_a_throttled_registry_is_asked_again(self):
        throttled = 'failed to do request: HEAD manifest: 429 Too Many Requests'
        self.assertEqual(self.query(throttled, throttled, ''), ('sha256:' + 'a' * 64, 3, [10, 20]))
        outcome, attempts, waits = self.query(*[throttled] * 4)
        self.assertIn(throttled, outcome)
        self.assertEqual((attempts, waits), (4, [10, 20, 40]))

    def test_an_absent_tag_or_a_refused_login_is_asked_once(self):
        self.assertEqual(self.query('docker.io/honua/server:tag: not found'), (None, 1, []))
        for refused in ('unexpected status: 401 Unauthorized', 'server:nightly-429-500: unexpected status: 401 Unauthorized'):
            with self.subTest(refused=refused):
                outcome, attempts, waits = self.query(refused)
                self.assertIn('401', outcome)
                self.assertEqual((attempts, waits), (1, []))

    def test_labels_are_read_again_after_throttling_and_a_lasting_refusal_is_an_error(self):
        throttled = subprocess.CompletedProcess([], 1, '', 'unexpected status from HEAD request to https://registry.example/v2: 503 Service Unavailable')
        labels = json.dumps({'config': {'Labels': {self.module.VERSION_LABEL: '2026.1.0'}}})
        read = subprocess.CompletedProcess([], 0, labels, '')
        with contextlib.redirect_stderr(io.StringIO()):
            with patch.object(self.module.subprocess, 'run', side_effect=[throttled, read]):
                self.assertEqual(self.module.image_labels('image@digest', self.module.VERSION_LABEL), {'2026.1.0'})
            with patch.object(self.module.subprocess, 'run', side_effect=[throttled] * 4), self.assertRaises(RuntimeError):
                self.module.image_labels('image@digest', self.module.VERSION_LABEL)

    def test_legacy_candidate_does_not_require_full_variant_tags(self):
        with patch.object(self.module, 'supports_full_variant', return_value=False), patch.object(
            self.module, 'inspect', side_effect=lambda reference: None if '-full' in reference else 'sha256:' + 'a' * 64
        ):
            self.assertEqual(self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), ''),
                             (True, True))

    def test_jit_default_completion_uses_aot_arch_tags_and_full_default_manifest(self):
        observed = []
        with patch.object(self.module, 'inspect', side_effect=lambda tag: observed.append(tag) or 'sha256:' + 'a' * 64):
            self.assertEqual(self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), ''), (True, True))
        self.assertIn('ghcr.io/honua/server:nightly-aot-abcdef0-amd64', observed)
        self.assertIn('ghcr.io/honua/server:nightly-abcdef0-full', observed)
        self.assertNotIn('ghcr.io/honua/server:nightly-abcdef0-amd64', observed)

    def test_legacy_layout_keeps_original_architecture_tags(self):
        observed = []
        with patch.object(self.module, 'uses_jit_default', return_value=False), patch.object(
            self.module, 'inspect', side_effect=lambda tag: observed.append(tag) or 'sha256:' + 'a' * 64
        ):
            self.assertEqual(self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), ''), (True, True))
        self.assertIn('ghcr.io/honua/server:nightly-abcdef0-amd64', observed)
        self.assertNotIn('ghcr.io/honua/server:nightly-aot-abcdef0-amd64', observed)

    def test_ecs_only_checks_aot_arches_aliases_and_compose_evidence(self):
        repositories = ('ghcr.io/honua/server', 'docker.io/honua/server')
        sha = 'a' * 40
        observed = []
        digest = 'sha256:' + 'a' * 64
        with patch.object(self.module, 'inspect', side_effect=lambda tag: observed.append(tag) or digest):
            tags = [self.module.ecs_publication_tags(repository, sha) for repository in repositories]
            self.assertEqual(self.module.check_publication(tags, '', ''), (True, False))
        suffixes = ('nightly-aaaaaaa', 'nightly-aot-aaaaaaa', 'nightly-aot-aaaaaaa-amd64', 'nightly-aot-aaaaaaa-arm64')
        self.assertEqual(set(observed), {f'{repository}:{suffix}' for repository in repositories for suffix in suffixes}
                         | {'ghcr.io/honua/server:nightly-compose-executor-aaaaaaa'})

    def test_candidate_tags_carry_the_release_version_beside_the_nightly_tags(self):
        sha = 'a' * 40
        tags = self.module.ecs_publication_tags('ghcr.io/honua/server', sha, 'aaaaaaa-2026.1.0-rc.3')
        self.assertEqual(tags, ['ghcr.io/honua/server:nightly-aaaaaaa-2026.1.0-rc.3',
                                'ghcr.io/honua/server:nightly-aot-aaaaaaa-2026.1.0-rc.3',
                                'ghcr.io/honua/server:nightly-compose-executor-aaaaaaa-2026.1.0-rc.3',
                                'ghcr.io/honua/server:nightly-aot-aaaaaaa-2026.1.0-rc.3-amd64',
                                'ghcr.io/honua/server:nightly-aot-aaaaaaa-2026.1.0-rc.3-arm64'])
        self.assertTrue(all(self.module.is_immutable(tag, sha) for tag in tags))
        nightly = set(self.module.ecs_publication_tags('ghcr.io/honua/server', sha))
        self.assertFalse(nightly & set(tags))

    def test_an_existing_candidate_with_its_version_is_reused_not_rebuilt(self):
        tags = [self.module.ecs_publication_tags('ghcr.io/honua/server', 'a' * 40, 'aaaaaaa-2026.1.0-rc.3')]
        with patch.object(self.module, 'inspect', return_value='sha256:' + 'a' * 64), \
             patch.object(self.module, 'image_labels', return_value={'2026.1.0-rc.3'}):
            self.assertEqual(self.module.check_publication(tags, '2026.1.0-rc.3', ''), (True, False))
        with patch.object(self.module, 'inspect', return_value=None):
            self.assertEqual(self.module.check_publication(tags, '2026.1.0-rc.3', ''), (False, False))

    def test_tag_keys_must_name_the_sha(self):
        sha = 'a' * 40
        for key in ('', 'aaaaaaa', 'aaaaaaa-2026.1.0-rc.3'):
            self.assertTrue(self.module.valid_tag_key(key, sha), key)
        for key in ('bbbbbbb-2026.1.0', 'aaaaaaa-', 'aaaaaaa-1.0/../x', 'aaaaaaa-1.0+meta'):
            self.assertFalse(self.module.valid_tag_key(key, sha), key)

    def test_ecs_only_partial_retry_keeps_release_version_check(self):
        missing = 'ghcr.io/honua/server:nightly-compose-executor-aaaaaaa'
        with patch.object(self.module, 'inspect', side_effect=lambda tag: None if tag == missing else 'sha256:' + 'a' * 64), \
             patch.object(self.module, 'image_labels', return_value={'2026.1.0-rc.2'}):
            tags = [self.module.ecs_publication_tags('ghcr.io/honua/server', 'a' * 40)]
            self.assertEqual(self.module.check_publication(tags, '2026.1.0-rc.2', ''), (False, True))
            with self.assertRaisesRegex(ValueError, 'new SHA'):
                self.module.check_publication(tags, '', '2026.1.0-nightly.gaaaaaaa')

    def test_reused_ecs_tags_must_match_the_full_revision(self):
        sha = 'a' * 40
        digest = 'sha256:' + 'b' * 64
        tags = [self.module.ecs_publication_tags('ghcr.io/honua/server', sha)]
        for revisions in ({sha}, {sha, None}, {sha[:7] + 'b' * 33}):
            with self.subTest(revisions=revisions), patch.object(self.module, 'inspect', return_value=digest), \
                 patch.object(self.module, 'image_labels', return_value=revisions) as labels:
                if revisions == {sha}:
                    self.assertEqual(self.module.check_publication(tags, '', '', revision=sha), (True, False))
                else:
                    with self.assertRaisesRegex(ValueError, 'source revision'):
                        self.module.check_publication(tags, '', '', revision=sha)
                labels.assert_called_with('ghcr.io/honua/server@' + digest, self.module.REVISION_LABEL)

    def test_cli_filter_and_digest_lookup_work_without_a_git_repository(self):
        script = Path(__file__).with_name('immutable-container-tags.py').resolve()
        with tempfile.TemporaryDirectory() as directory:
            stub = Path(directory) / 'docker'
            stub.write_text('#!/bin/sh\nprintf "manifest unknown\\n" >&2\nexit 1\n')
            stub.chmod(0o755)
            environment = {**os.environ, 'PATH': directory + os.pathsep + os.environ['PATH']}
            for arguments, tags, expected in [([], 'ghcr.io/honua/server:latest\n', 'ghcr.io/honua/server:latest'),
                    (['--tag', 'ghcr.io/honua/server:nightly-aaaaaaa'], '', '')]:
                with self.subTest(arguments=arguments):
                    result = subprocess.run([sys.executable, str(script), '--sha', 'a' * 40, *arguments],
                        cwd=directory, env=environment, input=tags, text=True, capture_output=True, timeout=10)
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(result.stdout.strip(), expected)

    def test_dev_images_are_never_candidates(self):
        sha = 'abcdef0' + 'a' * 33
        dev = 'ghcr.io/honua-io/honua-server:dev-abcdef0'
        with patch.object(self.module, 'inspect', return_value=None) as inspected:
            with self.assertRaisesRegex(ValueError, 'never release candidates'):
                self.module.filter_tags(['ghcr.io/honua-io/honua-server:nightly-aot-abcdef0', dev], sha, '')
            inspected.assert_not_called()
        for tag in (dev, 'ghcr.io/honua-io/honua-server:dev-abcdef0-arm64'):
            args = ['immutable-container-tags.py', '--sha', sha, '--tag', tag]
            with self.subTest(tag), patch.object(sys, 'argv', args), \
                    patch.object(self.module, 'inspect', return_value='sha256:' + 'b' * 64), \
                    contextlib.redirect_stderr(io.StringIO()) as stderr:
                self.assertEqual(self.module.main(), 1)
                self.assertIn('never release candidates', stderr.getvalue())
        self.assertFalse(self.module.is_dev_tag('ghcr.io/honua-io/honua-server:nightly-aot-abcdef0'))

    def test_ecs_digest_lookup_checks_the_revision_of_the_digest_it_returns(self):
        tag = 'ghcr.io/honua/server:nightly-aot-aaaaaaa'
        digest = 'sha256:' + 'b' * 64
        args = ['immutable-container-tags.py', '--sha', 'a' * 40, '--ecs-only', '--tag', tag]
        with patch.object(sys, 'argv', args), patch.object(self.module, 'inspect', return_value=digest), \
             patch.object(self.module, 'image_labels', return_value={'b' * 40}) as labels, \
             contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(self.module.main(), 1)
            labels.assert_called_once_with('ghcr.io/honua/server@' + digest, self.module.REVISION_LABEL)

    def test_existing_sha_tags_are_preserved_but_floating_tags_can_move(self):
        tags = ['ghcr.io/honua-io/honua-server:nightly-abcdef0',
                'ghcr.io/honua-io/honua-server:nightly-lambda-aot-abcdef0-amd64',
                'ghcr.io/honua-io/honua-server:nightly-compose-executor-abcdef0',
                'ghcr.io/honua-io/honua-server:nightly']
        with patch.object(self.module, 'inspect', return_value='sha256:' + 'a' * 64):
            self.assertEqual(self.module.filter_tags(tags, 'abcdef0' + 'a' * 33, ''), tags[-1:])

    def test_absent_sha_tags_can_be_created(self):
        tags = ['ghcr.io/honua-io/honua-server:nightly-jit-abcdef0-arm64']
        with patch.object(self.module, 'inspect', return_value=None):
            self.assertEqual(self.module.filter_tags(tags, 'abcdef0' + 'a' * 33, ''), tags)

    def test_explicit_release_mismatch_requires_new_sha(self):
        with patch.object(self.module, 'inspect', return_value='sha256:' + 'a' * 64), \
             patch.object(self.module, 'image_labels', return_value={'2026.1.0-nightly.gabcdef0'}):
            with self.assertRaisesRegex(ValueError, 'new SHA'):
                self.module.filter_tags(['ghcr.io/honua/server:nightly-abcdef0'], 'abcdef0' + 'a' * 33, '2026.1.0-rc.2')

    def test_matching_release_preserves_existing_digest(self):
        with patch.object(self.module, 'inspect', return_value='sha256:' + 'a' * 64), \
             patch.object(self.module, 'image_labels', return_value={'2026.1.0-rc.2'}):
            self.assertEqual(self.module.filter_tags(['ghcr.io/honua/server:nightly-abcdef0'], 'abcdef0' + 'a' * 33, '2026.1.0-rc.2'), [])

    def test_auth_and_network_errors_are_not_treated_as_absence(self):
        for message in ('unauthorized', '403 Forbidden', 'TLS handshake timeout', 'no such host'):
            with self.subTest(message=message), patch.object(self.module.subprocess, 'run') as run:
                run.return_value.returncode = 1
                run.return_value.stderr = message
                with self.assertRaises(RuntimeError):
                    self.module.inspect('ghcr.io/honua/server:nightly-abcdef0')

    def test_complete_registry_publication_does_not_depend_on_run_success_or_ref(self):
        with patch.object(self.module, 'inspect', return_value='sha256:' + 'a' * 64):
            self.assertTrue(self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), '')[0])
        with patch.object(self.module, 'inspect', side_effect=itertools.chain([None], itertools.repeat('sha256:' + 'a' * 64))):
            self.assertFalse(self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), '')[0])

    def test_missing_tag_is_distinct_from_inspection_failure(self):
        with patch.object(self.module.subprocess, 'run') as run:
            run.return_value.returncode = 1
            run.return_value.stderr = 'ERROR: ghcr.io/honua/server:nightly-abcdef0: not found'
            self.assertIsNone(self.module.inspect('ghcr.io/honua/server:nightly-abcdef0'))

    def test_explicit_release_checks_partial_publication_too(self):
        with patch.object(self.module, 'inspect', side_effect=[None, 'sha256:' + 'a' * 64]), \
             patch.object(self.module, 'image_labels', return_value={'2026.1.0-nightly.gabcdef0'}):
            with self.assertRaisesRegex(ValueError, 'new SHA'):
                self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), '2026.1.0-rc.2')

    def test_partial_publication_is_reported_for_safe_legacy_handoffs(self):
        with patch.object(self.module, 'inspect', side_effect=itertools.chain([None], itertools.repeat('sha256:' + 'a' * 64))):
            self.assertEqual(self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), ''), (False, True))

    def test_missing_default_full_manifest_is_partial_publication(self):
        missing = 'ghcr.io/honua/server:nightly-abcdef0-full'
        with patch.object(self.module, 'inspect', side_effect=lambda tag: None if tag == missing else 'sha256:' + 'a' * 64):
            self.assertEqual(self.module.publication_state(self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33), ''), (False, True))

    def test_missing_full_variant_is_partial_publication(self):
        repository = 'ghcr.io/honua/server'
        for suffix in ('', '-amd64', '-arm64'):
            missing = f'{repository}:nightly-jit-abcdef0-full{suffix}'
            with self.subTest(tag=missing), patch.object(
                self.module, 'inspect', side_effect=lambda reference: None if reference == missing else 'sha256:' + 'a' * 64
            ):
                self.assertEqual(
                    self.module.publication_state(self.module.publication_tags(repository, 'abcdef0' + 'a' * 33), ''),
                    (False, True))

    def test_scheduled_partial_retry_cannot_mix_rc_and_nightly_images(self):
        with patch.object(self.module, 'inspect', side_effect=itertools.cycle([None] + ['sha256:' + 'a' * 64] * 11)), \
             patch.object(self.module, 'image_labels', return_value={'2026.1.0-rc.2'}):
            with self.assertRaisesRegex(ValueError, 'new SHA'):
                tags = [self.module.publication_tags('ghcr.io/honua/server', 'abcdef0' + 'a' * 33)]
                self.module.check_publication(tags, '', '2026.1.0-nightly.gabcdef0')

    def test_every_platform_must_report_requested_version(self):
        with patch.object(self.module.subprocess, 'run') as run:
            run.return_value.returncode = 0
            run.return_value.stdout = json.dumps({
                'linux/amd64': {'config': {'Labels': {self.module.VERSION_LABEL: '2026.1.0-rc.2'}}},
                'linux/arm64': {'config': {'Labels': {}}}})
            self.assertEqual(self.module.image_labels('image@digest', self.module.VERSION_LABEL), {'2026.1.0-rc.2', None})

    def test_cron_skips_a_sha_with_only_ecs_rc_tags(self):
        sha = 'abcdef0' + 'a' * 33
        repository = 'ghcr.io/honua/server'
        ecs_tags = self.module.ecs_publication_tags(repository, sha)
        args = ['immutable-container-tags.py', '--sha', sha, '--already-imaged', repository,
                '--expected-version', '2026.1.0-nightly.gabcdef0']
        with patch.object(self.module, 'inspect', side_effect=lambda tag: 'sha256:' + 'a' * 64 if tag in ecs_tags else None), \
             patch.object(self.module, 'image_labels', return_value={'2026.1.0-rc.2'}):
            for flags, code in ((['--scheduled'], 0), ([], 1),
                                (['--scheduled', '--release-version', '2026.1.0-rc.3'], 1)):
                with self.subTest(flags=flags), patch.object(sys, 'argv', args + flags), \
                     patch('builtins.print') as output:
                    self.assertEqual(self.module.main(), code)
                    if code == 0:
                        output.assert_any_call('skip_publish=1')
                    else:
                        self.assertTrue(all(call.args != ('skip_publish=1',) for call in output.call_args_list))

    def test_every_job_that_runs_the_guard_has_the_guard_on_disk(self):
        workflow = (Path(__file__).resolve().parents[2] / '.github/workflows/nightly-container-build.yml').read_text()
        jobs = re.split(r'\n  (?=[a-z][a-z0-9-]*:\n)', workflow.split('\njobs:\n', 1)[1])
        for block in jobs:
            name = block.split(':', 1)[0]
            if 'scripts/ci/immutable-container-tags.py' not in block:
                continue
            with self.subTest(job=name):
                if '--already-imaged' in block:
                    self.assertIn('fetch-depth: 0', block)
                self.assertTrue('actions/checkout@' in block,
                                f'{name} runs the immutable-tag guard without checking it out')

    def test_workflow_guards_every_publication_path_and_serializes_same_sha(self):
        root = Path(__file__).resolve().parents[2]
        workflow = (root / '.github/workflows/nightly-container-build.yml').read_text()
        self.assertIn("steps.route.outputs.publish == 'true' && steps.existing.outputs.imaged != '1'", workflow)
        self.assertLess(workflow.index('name: Check immutable candidate images'),
                        workflow.index('name: Require the bot GitHub App'))
        self.assertIn('nightly-container-build.yml/runs?head_sha=${CANDIDATE_SHA}&per_page=100', workflow)
        self.assertNotIn('select(.status == \"completed\" and .conclusion == \"success\"', workflow)
        for job in ('build-aot', 'build-lambda-aot', 'build-jit', 'manifest-aot',
                    'manifest-lambda-aot', 'manifest-jit', 'compose-executor'):
            with self.subTest(job=job):
                block = re.split(r'\n  [a-z][a-z0-9-]*:', workflow.split('\n  ' + job + ':\n', 1)[1], maxsplit=1)[0]
                self.assertIn('concurrency:', block)
                self.assertIn('group: nightly-publish-${{ needs.select-candidate.outputs.sha }}', block)
        self.assertEqual(workflow.count('| python3 scripts/ci/promote-verified-image.py'), 3)
        self.assertEqual(workflow.count('scripts/ci/immutable-container-tags.py --sha "$CANDIDATE_SHA" --release-version "$RELEASE_VERSION")"'), 4)
        self.assertIn('tags: ${{ steps.immutable_tags.outputs.tags }}', workflow)
        self.assertIn("if: steps.existing_executor.outputs.digest == ''", workflow)
        self.assertIn('digest=${EXISTING_DIGEST:-$BUILT_DIGEST}', workflow)
        self.assertIn('subject_ref="${subject_name}:nightly-aot-${{ needs.select-candidate.outputs.sha7 }}"', workflow)
        self.assertIn('subject_ref="${subject_name}:nightly-jit-${{ needs.select-candidate.outputs.sha7 }}"', workflow)
        self.assertIn('subject_ref="${subject_name}:nightly-lambda-aot-${{ needs.select-candidate.outputs.sha7 }}"', workflow)
        # Existing Git candidate refs are accepted only when their full SHA matches.
        self.assertIn('if [ "${existing}" != "${CANDIDATE_SHA}" ]; then', workflow)
        self.assertIn('if [ "$PARTIAL_PUBLICATION" = 1 ]; then', workflow)
        self.assertIn('contents/scripts/ci/immutable-container-tags.py?ref=${CANDIDATE_SHA}', workflow)


class EcsOnlyWorkflowTests(unittest.TestCase):
    root = Path(__file__).resolve().parents[2]
    workflow_path = '.github/workflows/nightly-container-build.yml'
    workflow = (root / workflow_path).read_text()

    def step_script(self, name):
        step = self.workflow.split(f'      - name: {name}\n', 1)[1]
        body = step.split('        run: |\n', 1)[1]
        return textwrap.dedent(re.split(r'\n(?= {0,8}\S)', body, maxsplit=1)[0])

    def test_ecs_scope_guards_jobs_and_mirrors_only_aot_base_images(self):
        for job in ('build-lambda-aot', 'manifest-lambda-aot', 'build-jit', 'manifest-jit'):
            block = self.workflow.split(f'\n  {job}:\n', 1)[1]
            block = re.split(r'\n  [a-z][a-z0-9-]*:', block, maxsplit=1)[0]
            self.assertRegex(block, r'(?m)^    if: .*!inputs\.ecs_only')
        self.assertIn("(!inputs.ecs_only || needs.select-candidate.outputs.publish == 'true')", self.workflow)
        aot_job = self.workflow.split('\n  build-aot:\n', 1)[1].split('\n  build-lambda-aot:\n', 1)[0]
        consumed = set(re.findall(r'env\.BASE_REPO \}\}:([\w.-]+)', aot_job))
        output = subprocess.check_output(['bash', 'scripts/ci/base-image-mirrors.sh', '--ecs-only'],
                                         cwd=self.root, text=True)
        mirrored = {line.split('\t', 1)[0] for line in output.splitlines()}
        self.assertTrue(consumed)
        self.assertEqual(mirrored, consumed)
        subprocess.run(['bash', 'scripts/ci/base-image-mirrors.sh', '--verify', self.workflow_path],
                       cwd=self.root, check=True, capture_output=True)

    def test_quickstart_can_publish_after_aot_manifest_reuse(self):
        executor = self.workflow.split('\n  compose-executor:\n', 1)[1]
        executor = re.split(r'\n  [a-z][a-z0-9-]*:', executor, maxsplit=1)[0]
        condition = re.search(r'(?m)^    if: (.+)$', executor).group(1)
        self.assertIn('!cancelled()', condition)
        self.assertIn("needs.manifest-aot.result == 'success'", condition)

    def test_redirect_rejects_commits_without_the_input(self):
        script = self.step_script('Verify the selected commit supports ECS-only publication')
        with tempfile.TemporaryDirectory() as directory:
            subprocess.run(['git', 'init', '-q'], cwd=directory, check=True)
            workflow_path = Path(directory, self.workflow_path)
            workflow_path.parent.mkdir(parents=True)
            for supports_ecs, contents in ((False, 'name: old workflow\n'), (True, self.workflow)):
                with self.subTest(supports_ecs=supports_ecs):
                    workflow_path.write_text(contents)
                    subprocess.run(['git', 'add', '.'], cwd=directory, check=True)
                    subprocess.run(['git', '-c', 'user.name=Test', '-c', 'user.email=test@example.com',
                                    'commit', '-qm', 'workflow fixture'], cwd=directory, check=True)
                    result = subprocess.run(['bash', '-c', script], cwd=directory, capture_output=True, text=True,
                                            env={**os.environ, 'CANDIDATE_SHA': 'HEAD'})
                    self.assertEqual(result.returncode, 0 if supports_ecs else 1, result.stdout)

    def write_dispatch_stub(self, directory):
        stub = Path(directory, 'gh')
        stub.write_text("""#!/bin/bash
case "$1 $2" in
  "api --paginate") printf '%s\n' "$ACTIVE_RUNS" ;;
  "api repos/"*) printf '%s\n' "$CANDIDATE_SHA" ;;
  "workflow run") printf '%s\n' "$@" > "$RUNNER_TEMP/dispatch" ;;
  *) exit 2 ;;
esac
""")
        stub.chmod(0o755)

    def active_runs(self, *entries, status='in_progress'):
        return json.dumps({'workflow_runs': [
            {'head_branch': branch, 'display_title': title, 'event': 'workflow_dispatch',
             'head_repository': {'full_name': 'honua-io/honua-server'}, 'status': status}
            for branch, title in entries]})

    def test_redirect_forwards_scope_and_release_version_to_existing_candidate_tag(self):
        script = self.step_script('Tag the selected sha and re-dispatch this workflow at it')
        with tempfile.TemporaryDirectory() as directory:
            self.write_dispatch_stub(directory)
            environment = {**os.environ, 'PATH': directory + os.pathsep + os.environ['PATH'],
                           'RUNNER_TEMP': directory, 'GITHUB_STEP_SUMMARY': str(Path(directory, 'summary')),
                           'GITHUB_REPOSITORY': 'honua-io/honua-server', 'GITHUB_SHA': 'b' * 40,
                           'CANDIDATE_SHA': 'a' * 40, 'HANDOFF_TOKEN': 'fixture-token',
                           'PARTIAL_PUBLICATION': '0', 'RELEASE_VERSION': '2026.1.0-rc.2',
                           'ECS_ONLY': 'true', 'ACTIVE_RUNS': '{"workflow_runs":[]}'}
            result = subprocess.run(['bash', '-c', script], env=environment, capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr)
            dispatch = Path(directory, 'dispatch')
            self.assertEqual(dispatch.read_text().splitlines(), [
                'workflow', 'run', 'nightly-container-build.yml', '--repo', 'honua-io/honua-server',
                '--ref', 'nightly-candidate-aaaaaaa', '-f', 'release_version=2026.1.0-rc.2', '-f', 'ecs_only=true'])
            dispatch.unlink()
            result = subprocess.run(['bash', '-c', script],
                                    env={**environment, 'ACTIVE_RUNS': self.active_runs(
                                        ('trunk', 'Nightly Container Build · refs/heads/trunk')), 'RELEASE_VERSION': ''},
                                    capture_output=True, text=True)
            self.assertEqual(result.returncode, 1)
            self.assertFalse(dispatch.exists())
            full_request = {**environment, 'RELEASE_VERSION': '', 'ECS_ONLY': 'false'}
            tag = 'nightly-candidate-aaaaaaa'
            for title, status, exit_code in ((f'ECS-only candidate · refs/tags/{tag}', 'in_progress', 1),
                                             (f'Nightly Container Build · refs/tags/{tag}', 'in_progress', 0),
                                             ('Nightly Container Build', 'pending', 0)):
                with self.subTest(title=title):
                    result = subprocess.run(['bash', '-c', script],
                                            env={**full_request, 'ACTIVE_RUNS': self.active_runs(
                                                (tag, title), status=status)},
                                            capture_output=True, text=True)
                    self.assertEqual(result.returncode, exit_code, result.stderr)
                    self.assertFalse(dispatch.exists())
            proof = self.active_runs((tag, f'Nightly Container Build · refs/heads/{tag}'))
            result = subprocess.run(['bash', '-c', script], env={**full_request, 'ACTIVE_RUNS': proof},
                                    capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertTrue(dispatch.exists())

    def test_ecs_complete_tags_require_unexpired_official_quickstart_evidence(self):
        script = self.step_script('Check immutable candidate images in the registry')
        with tempfile.TemporaryDirectory() as directory:
            for command, contents in {
                'python3': '''#!/bin/bash
case "$1" in
  *test_immutable*) exit 0 ;;
  *immutable-container-tags*) printf 'imaged=1\\npartial=0\\n' ;;
  *) exit 2 ;;
esac
''',
                'gh': '''#!/bin/bash
case "$*" in
  *workflows/nightly-container-build.yml/runs*)
    printf '%s\\n' '{"workflow_runs":[{"id":11,"head_repository":{"full_name":"honua-io/honua-server"},"head_branch":"trunk","event":"schedule"}]}' ;;
  *runs/11/artifacts*) printf '%s\\n' "$FIXTURE_ARTIFACTS" ;;
  *) exit 2 ;;
esac
''',
            }.items():
                stub = Path(directory, command)
                stub.write_text(contents)
                stub.chmod(0o755)
            output = Path(directory, 'output')
            environment = {**os.environ, 'PATH': directory + os.pathsep + os.environ['PATH'],
                           'GITHUB_OUTPUT': str(output), 'GITHUB_REPOSITORY': 'honua-io/honua-server',
                           'GITHUB_EVENT_NAME': 'workflow_dispatch',
                           'CANDIDATE_SHA': 'a' * 40, 'RELEASE_VERSION': '', 'EXPECTED_VERSION': '',
                           'ECS_ONLY': 'true', 'TAG_KEY': 'aaaaaaa',
                           'REGISTRY_GHCR': 'ghcr.io', 'IMAGE_NAME_GHCR': 'honua-io/honua-server',
                           'IMAGE_NAME_DOCKERHUB': 'honuaio/honua-server'}
            for expired, expected in ((True, 'imaged=0\npartial=1\nreuse_aot=1'), (False, 'imaged=1\npartial=0')):
                with self.subTest(expired=expired):
                    output.write_text('')
                    artifacts = {'artifacts': [{'name': 'honua-compose-quickstart-aaaaaaa', 'expired': expired}]}
                    result = subprocess.run(['bash', '-c', script], capture_output=True, text=True,
                                            env={**environment, 'FIXTURE_ARTIFACTS': json.dumps(artifacts)})
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(output.read_text().strip(), expected)


class CandidateProfileTests(unittest.TestCase):
    def test_profile_detection_uses_the_candidate_tree_and_refuses_unknown_commits(self):
        module = importlib.util.module_from_spec(SPEC)
        SPEC.loader.exec_module(module)
        with tempfile.TemporaryDirectory() as directory, contextlib.chdir(directory):
            subprocess.run(['git', 'init', '-q'], check=True)
            subprocess.run(['git', 'config', 'user.name', 'Mike McDougall'], check=True)
            subprocess.run(['git', 'config', 'user.email', 'mike@honua.io'], check=True)
            profile = Path('eng/Honua.BuildProfiles.props')
            profile.parent.mkdir()
            profile.write_text('<Project/>')
            Path('Dockerfile').write_text('ENTRYPOINT ["dotnet", "Honua.Server.dll"]\n')
            nightly = Path('.github/workflows/nightly-container-build.yml')
            nightly.parent.mkdir(parents=True)
            nightly.write_text('type=raw,value=nightly-${{ needs.select-candidate.outputs.sha7 }}\n')
            subprocess.run(['git', 'add', '.'], check=True)
            subprocess.run(['git', 'commit', '-qm', 'base profile'], check=True)
            previous = subprocess.check_output(['git', 'rev-parse', 'HEAD'], text=True).strip()
            profile.write_text('<Project><PropertyGroup><HonuaStoreProfile>full</HonuaStoreProfile></PropertyGroup></Project>')
            subprocess.run(['git', 'add', '.'], check=True)
            subprocess.run(['git', 'commit', '-qm', 'store profile'], check=True)
            self.assertFalse(module.uses_jit_default(previous))
            nightly.write_text('type=raw,value=nightly-aot-${{ needs.select-candidate.outputs.sha7 }}\n')
            subprocess.run(['git', 'add', '.'], check=True)
            subprocess.run(['git', 'commit', '-qm', 'JIT default'], check=True)
            self.assertTrue(module.uses_jit_default('HEAD'))
            self.assertFalse(module.supports_full_variant(previous))
            self.assertTrue(module.supports_full_variant('HEAD'))
            with self.assertRaisesRegex(RuntimeError, 'Cannot read candidate'):
                module.supports_full_variant('0' * 40)


if __name__ == '__main__':
    unittest.main()
