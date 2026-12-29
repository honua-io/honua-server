"""Customer package contract: immutable images, local secrets and executor isolation."""
import base64
import hmac
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import compose_quickstart
from package_quickstart import package
from compose_quickstart import ALL_SECRET_KEYS, initialize, read_secret
from quickstart_testing import EXECUTOR, PACKAGE_IMAGES, ROOT, SERVER, WORKER, QuickstartFixture
# CI discovers this module only; the Console package tests run with it.
from test_console_edge_quickstart import ConsoleEdgeTests  # noqa: F401
from test_console_package_quickstart import ConsolePackageTests  # noqa: F401
from test_console_quickstart import ConsoleLifecycleTests  # noqa: F401
from test_compose_deploy_guide import ComposeDeployGuideTests  # noqa: F401
from test_shipped_images import ShippedImageTests  # noqa: F401


class ComposeQuickstartTests(QuickstartFixture, unittest.TestCase):
    def test_packaged_scene_output_uses_writable_persistent_storage(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, result.returncode, 'Packaged Compose must render scene storage')
            services = json.loads(result.stdout)['services']
            for name in ('honua', 'compose-manager'):
                with self.subTest(service=name):
                    honua = services[name]
                    output = Path(honua['environment']['SceneGeneration__OutputRoot'])
                    self.assertTrue(honua['read_only'])
                    storage = next(volume for volume in honua['volumes']
                                   if volume.get('target') == '/var/lib/honua/storage')
                    self.assertEqual(storage['type'], 'volume')
                    self.assertFalse(storage.get('read_only', False))
                    self.assertTrue(output.is_relative_to(storage['target']))

    def test_package_includes_default_offline_datum_grid_build_context(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            postgres = json.loads(result.stdout)['services']['postgres']
            self.assertEqual('missing', postgres['pull_policy'])
            self.assertEqual('ghcr.io/honua-io/honua-server@sha256:10d8f32e441cd6cc2304caafd1d0423d993ddcce5d0198cfd9d23f8ddcbc6822', postgres['build']['args']['BASE_IMAGE'])
            for name in ('Dockerfile', 'grids.txt', 'fetch-grids.sh'):
                self.assertEqual((ROOT / 'docker/proj-grids' / name).read_bytes(),
                                 (path / 'docker/proj-grids' / name).read_bytes())

    def test_package_explains_human_session_approval_instead_of_approver_api_keys(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            package(path, PACKAGE_IMAGES, '2026.1-rc.2')
            readme = (path / 'README.md').read_text()
            self.assertIn('interactive browser session (password or OIDC)', readme)
            self.assertIn('Do not give that password to an agent', readme)
            self.assertIn('requester may approve', readme)
            self.assertNotIn('approver API keys', readme)
            self.assertNotIn('Self approval is refused', readme)

    def test_materialization_timeout_is_forwarded_from_dotenv(self):
        for selected, expected in (('', '300'), ('900', '900')):
            with self.subTest(selected=selected), tempfile.TemporaryDirectory() as directory:
                path = self.prepare(directory)
                if selected:
                    env_file = path / '.env'
                    env_file.write_text(env_file.read_text() + f'LayerPublishing__MaterializationTimeoutSeconds={selected}\n')
                result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                        cwd=path, env=self.compose_env(path), capture_output=True, text=True)
                self.assertEqual(0, result.returncode, 'Packaged Compose must render materialization settings')
                serving = json.loads(result.stdout)['services']['honua']
                self.assertEqual(expected, serving['environment'].get('LayerPublishing__MaterializationTimeoutSeconds'))

    def test_duplicate_environment_keys_normalize_without_losing_custom_settings(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            env_file = path / '.env'
            files = self.compose_env(path)['COMPOSE_FILE']
            env_file.write_text(env_file.read_text() + f'COMPOSE_FILE={files}\nCUSTOM_SETTING=first\n# keep this note\nCUSTOM_SETTING=last\n')

            values = initialize(path)

            self.assertEqual('last', values['CUSTOM_SETTING'])
            self.assertIn('# keep this note\n', env_file.read_text())
            for key in ('COMPOSE_FILE', 'CUSTOM_SETTING'):
                self.assertEqual(1, sum(line.startswith(key + '=') for line in env_file.read_text().splitlines()))

    def test_environment_callers_share_duplicate_and_value_parsing(self):
        for caller in ('initialize', 'update_environment'):
            with self.subTest(caller=caller), tempfile.TemporaryDirectory() as directory:
                path = self.prepare(directory)
                env_file = path / '.env'
                source = env_file.read_text() + '\n# customer settings\nCUSTOM_SETTING=first\nCUSTOM_SETTING=last=kept\nEMPTY_SETTING=\n'
                env_file.write_text(source)

                with patch('compose_quickstart.parse_environment',
                           wraps=compose_quickstart.parse_environment) as parser:
                    if caller == 'initialize':
                        values = initialize(path)
                        self.assertEqual('last=kept', values['CUSTOM_SETTING'])
                        self.assertEqual('', values['EMPTY_SETTING'])
                    else:
                        compose_quickstart.update_environment(env_file, {'NEW_SETTING': 'added'})
                    parser.assert_any_call(source.splitlines())
                    self.assertEqual(2 if caller == 'initialize' else 1, parser.call_count)

                rewritten = env_file.read_text()
                self.assertIn('\n# customer settings\n', rewritten)
                self.assertIn('CUSTOM_SETTING=last=kept\n', rewritten)
                self.assertIn('EMPTY_SETTING=\n', rewritten)
                self.assertEqual(1, sum(line.startswith('CUSTOM_SETTING=') for line in rewritten.splitlines()))

    def test_parse_environment_ignores_whitespace_and_indented_comments(self):
        lines = [
            '',
            '   ',
            '\t  ',
            '# top-level comment',
            '  # indented comment',
            '\t# tabbed comment',
            'FIRST=one',
            '  SECOND=two=kept',
            'EMPTY=',
        ]
        self.assertEqual(
            {'FIRST': 'one', 'SECOND': 'two=kept', 'EMPTY': ''},
            compose_quickstart.parse_environment(lines),
        )

    def test_parse_environment_rejects_malformed_line_without_leaking_contents(self):
        canary = 'secret-canary-token-without-equals'
        with self.assertRaises(ValueError) as context:
            compose_quickstart.parse_environment(['GOOD=1', '   ', '  # note', canary])
        message = str(context.exception)
        self.assertIn('4', message)
        self.assertNotIn(canary, message)

        empty_key = '=secret-canary-empty-key'
        with self.assertRaises(ValueError) as empty_context:
            compose_quickstart.parse_environment(['GOOD=1', empty_key])
        empty_message = str(empty_context.exception)
        self.assertIn('2', empty_message)
        self.assertNotIn(empty_key, empty_message)

    def test_initialize_and_update_preserve_whitespace_and_indented_comments(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            env_file = path / '.env'
            env_file.write_text(env_file.read_text() + '   \n  # indented operator note\nCUSTOM_SETTING=kept\n')

            values = initialize(path)
            self.assertEqual('kept', values['CUSTOM_SETTING'])

            compose_quickstart.update_environment(env_file, {'EXTRA_SETTING': 'added'})
            rewritten = env_file.read_text()
            self.assertIn('\n   \n  # indented operator note\n', rewritten)
            self.assertIn('CUSTOM_SETTING=kept\n', rewritten)
            self.assertIn('EXTRA_SETTING=added\n', rewritten)

    def test_main_reports_malformed_dotenv_line_number_without_leaking_value(self):
        canary = 'private-malformed-token-9f8e7d'
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            env_file = path / '.env'
            existing_lines = env_file.read_text().splitlines()
            expected_line = len(existing_lines) + 2
            env_file.write_text('\n'.join(existing_lines + ['   ', canary]) + '\n')

            result = subprocess.run(
                [sys.executable, str(path / 'quickstart.py'), '--directory', str(path), '--init-only'],
                capture_output=True, text=True,
            )
            self.assertEqual(1, result.returncode)
            self.assertIn(str(expected_line), result.stderr)
            self.assertNotIn(canary, result.stderr)
            self.assertNotIn(canary, result.stdout)

    def test_missing_required_image_pin_is_rejected_before_writing_package(self):
        for missing in PACKAGE_IMAGES:
            with self.subTest(missing=missing), tempfile.TemporaryDirectory() as directory:
                images = {name: image for name, image in PACKAGE_IMAGES.items() if name != missing}
                with self.assertRaisesRegex(ValueError, 'requires server, executor and worker'):
                    package(Path(directory), images, 'test')
                self.assertEqual([], list(Path(directory).iterdir()))

    def test_executor_receives_the_customer_compose_file_list(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            (path / 'customer.yaml').write_text('services:\n  honua:\n    environment:\n      CUSTOMER_SETTING: preserved\n')
            files = 'compose.yaml:compose.executor.yaml:customer.yaml:compose.executor.image.yaml'
            env = dict(self.compose_env(path), COMPOSE_FILE=files)
            result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=env, capture_output=True, text=True)
            self.assertEqual(0, result.returncode, 'Customer overrides must render')
            services = json.loads(result.stdout)['services']
            self.assertEqual('preserved', services['honua']['environment']['CUSTOMER_SETTING'])
            self.assertEqual(files, services['compose-executor']['environment'].get(
                'ControlPlane__ComposeExecutor__ComposeFileList'))

    def test_manager_request_budget_covers_compose_restart_readback(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, result.returncode, 'Packaged Compose must render')
            manager = json.loads(result.stdout)['services']['compose-manager']
            self.assertEqual('00:10:00', manager['environment'].get('Limits__Connections__RequestTimeout'))

    def secrets_of(self, path):
        return {key: read_secret(path, key) for key in ALL_SECRET_KEYS}

    def rc1_env(self, path):
        """The .env an rc.1 quickstart.py left behind: every secret is a Compose variable."""
        lines = (path / '.env').read_text().splitlines()
        lines += [f'{key}={value}' for key, value in self.secrets_of(path).items()]
        for key in ALL_SECRET_KEYS:
            (path / 'secrets' / key.lower()).unlink()
        (path / '.env').write_text('\n'.join(lines) + '\n')
        return dict(line.split('=', 1) for line in lines)

    def test_workflow_view_default_is_forwarded_to_serving_and_management_servers(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            for selected, expected in (('', 'default'), ('configure', 'configure')):
                with self.subTest(selected=selected):
                    env = dict(self.compose_env(path), HONUA_MCP_DEFAULT_VIEW=selected)
                    result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                            cwd=path, env=env, capture_output=True, text=True)
                    self.assertEqual(0, result.returncode, 'Packaged Compose must render')
                    services = json.loads(result.stdout)['services']
                    for service in ('honua', 'compose-manager'):
                        self.assertEqual(expected, services[service]['environment'].get('Mcp__WorkflowViews__DefaultView'))

    def test_audit_keys_are_local_persistent_and_bound_to_the_correct_process(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            values = self.secrets_of(path)
            names = ('HONUA_AUDIT_CHAIN_KEY', 'HONUA_MANAGER_AUDIT_CHAIN_KEY')
            for name in names:
                self.assertGreaterEqual(len(base64.b64decode(values[name], validate=True)), 32)
            self.assertFalse(hmac.compare_digest(values[names[0]], values[names[1]]))
            before = (path / '.env').read_bytes()
            initialize(path)
            self.assertTrue(hmac.compare_digest(before, (path / '.env').read_bytes()),
                            'Restart must preserve settings')
            self.assertEqual(values, self.secrets_of(path), 'Restart must preserve audit keys and credentials')
            result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, result.returncode, 'Audit keys must be wired into the packaged Compose install')
            config = json.loads(result.stdout)
            services = config['services']
            for service, name in (('honua', names[0]), ('compose-manager', names[1])):
                self.assertEqual('/run/secrets/' + name.lower(),
                                 services[service]['environment']['HONUA_SECRET_FILE__AuditLog__ChainVerification__Key'])
                self.assertIn(name.lower(), [entry['source'] for entry in services[service]['secrets']])
                self.assertEqual(str(path / 'secrets' / name.lower()), config['secrets'][name.lower()]['file'])
            self.assertEqual('/run/secrets/honua_admin_password', services['compose-executor']['environment'][
                'HONUA_SECRET_FILE__ControlPlane__ComposeExecutor__VersionProbeApiKey'])
            self.assertEqual(['honua_admin_password'], [entry['source'] for entry in services['compose-executor']['secrets']])

    def test_compose_config_never_prints_a_secret(self):
        # Agents run these to inspect an install; none may reveal a credential.
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            env_text = (path / '.env').read_text()
            for key in ALL_SECRET_KEYS:
                self.assertNotIn(key + '=', env_text, 'Secrets must not be Compose interpolation variables')
                self.assertEqual(0o640, (path / 'secrets' / key.lower()).stat().st_mode & 0o777)
            values = self.secrets_of(path)
            for command, must_render in ((['config'], True), (['config', '--environment'], True),
                                         (['config', '--format', 'json'], True),
                                         # Some Compose versions refuse these for this package; whatever they
                                         # print must still be secret-free.
                                         (['config', '--no-interpolate'], False), (['config', '--variables'], False)):
                with self.subTest(command=' '.join(command)):
                    result = subprocess.run(['docker', 'compose', *command], cwd=path, env=self.compose_env(path),
                                            capture_output=True, text=True)
                    if must_render:
                        self.assertEqual(0, result.returncode, 'The package must render')
                    output = result.stdout + result.stderr
                    leaked = [key for key, value in values.items() if value in output]
                    self.assertEqual([], leaked, 'docker compose config printed a secret')

    def loader(self, directory):
        """The rendered secret-loading entrypoint, a probe child, and planted secret files."""
        path = self.prepare(directory)
        result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                cwd=path, env=self.compose_env(path), capture_output=True, text=True)
        services = json.loads(result.stdout)['services']
        for name in ('honua', 'compose-manager', 'compose-executor'):
            self.assertEqual(['/app/honua-entrypoint'], services[name]['entrypoint'])
            self.assertEqual(['/app/Honua.Server'], services[name]['command'])
        self.assertEqual(services['honua']['entrypoint'], services['compose-manager']['entrypoint'])
        binary = str(Path(directory) / 'honua-entrypoint')
        self.assertIsNotNone(shutil.which('cc'))
        subprocess.run(['cc', '-Wall', '-Wextra', '-Werror',
                        str(ROOT / 'docker/runtime/secret-entrypoint.c'), '-o', binary], check=True)
        entrypoint = [binary]
        files = Path(directory) / 'run'
        files.mkdir()
        planted = {'admin': 'planted-admin-' + os.urandom(8).hex(), 'db': 'planted-db-' + os.urandom(8).hex()}
        (files / 'admin').write_text(planted['admin'])
        (files / 'db').write_text(planted['db'] + '\n')
        (files / 'empty').write_text('')
        env = {'PATH': os.environ['PATH'], 'ConnectionStrings__DefaultConnection': 'Host=postgres;Username=honua',
               'HONUA_DATABASE_PASSWORD_FILE': str(files / 'db'),
               'HONUA_SECRET_FILE__HONUA_ADMIN_PASSWORD': str(files / 'admin'),
               'HONUA_SECRET_FILE__AuditLog__ChainVerification__Key': str(files / 'admin')}
        probe = [sys.executable, '-c', 'import json, os; print(json.dumps(dict(os.environ)))']
        return [*entrypoint, *probe], env, files, planted

    def test_entrypoint_loads_secret_files_into_settings(self):
        with tempfile.TemporaryDirectory() as directory:
            command, env, _, planted = self.loader(directory)
            loaded = subprocess.run(command, env=env, capture_output=True, text=True)
            self.assertEqual(0, loaded.returncode)
            child = json.loads(loaded.stdout)
            self.assertTrue(child['HONUA_ADMIN_PASSWORD'] == planted['admin'])
            self.assertTrue(child['AuditLog__ChainVerification__Key'] == planted['admin'])
            self.assertTrue(child['ConnectionStrings__DefaultConnection']
                            == 'Host=postgres;Username=honua;Password=' + planted['db'])
            self.assertFalse([name for name in child if 'SECRET_FILE' in name or 'PASSWORD_FILE' in name])

    def test_entrypoint_never_traces_a_secret_even_when_tracing_is_requested(self):
        with tempfile.TemporaryDirectory() as directory:
            command, env, files, planted = self.loader(directory)
            (files / 'trace.sh').write_text('set -x\n')
            for case, extra in (('SHELLOPTS', {'SHELLOPTS': 'xtrace'}),
                                ('set -x before the loader', {'BASH_ENV': str(files / 'trace.sh')}),
                                ('both', {'SHELLOPTS': 'xtrace', 'BASH_ENV': str(files / 'trace.sh'),
                                          'BASH_XTRACEFD': '1'})):
                with self.subTest(case=case):
                    traced = subprocess.run(command, env=dict(env, **extra), capture_output=True, text=True)
                    self.assertEqual(0, traced.returncode)
                    child = json.loads(traced.stdout.splitlines()[-1])
                    self.assertTrue(child['HONUA_ADMIN_PASSWORD'] == planted['admin'], 'The loader must still work')
                    # Only the child's own environment dump may carry the values.
                    shell_output = '\n'.join(traced.stdout.splitlines()[:-1]) + traced.stderr
                    self.assertFalse(any(value in shell_output for value in planted.values()),
                                     'Shell tracing printed a loaded secret (value withheld)')

    def test_entrypoint_refuses_a_missing_or_empty_secret_file(self):
        with tempfile.TemporaryDirectory() as directory:
            command, env, files, _ = self.loader(directory)
            for broken in (files / 'missing', files / 'empty'):
                with self.subTest(case=broken.name):
                    refused = subprocess.run(command, capture_output=True, text=True,
                                             env=dict(env, HONUA_SECRET_FILE__HONUA_ADMIN_PASSWORD=str(broken)))
                    self.assertNotEqual(0, refused.returncode, 'A missing or empty secret must stop startup')
                    self.assertEqual('', refused.stdout, 'The server must not start')

    def test_entrypoint_refuses_a_missing_or_empty_database_password_file(self):
        with tempfile.TemporaryDirectory() as directory:
            command, env, files, _ = self.loader(directory)
            for broken in (files / 'missing', files / 'empty'):
                with self.subTest(case=broken.name):
                    refused = subprocess.run(command, capture_output=True, text=True,
                                             env=dict(env, HONUA_DATABASE_PASSWORD_FILE=str(broken)))
                    self.assertNotEqual(0, refused.returncode, 'A missing or empty database password must stop startup')
                    self.assertEqual('', refused.stdout, 'The server must not start')

    def test_rc1_env_secrets_migrate_into_files_unchanged(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            manifest = (path / 'managed-keys.json').read_bytes()
            legacy = self.rc1_env(path)
            initialize(path)
            self.assertEqual({key: legacy[key] for key in ALL_SECRET_KEYS}, self.secrets_of(path),
                             'Migration must keep every secret value')
            migrated = (path / '.env').read_text()
            for key in ALL_SECRET_KEYS:
                self.assertNotIn(key + '=', migrated)
            settings = {key: value for key, value in legacy.items() if key not in ALL_SECRET_KEYS}
            self.assertEqual(settings, dict(line.split('=', 1) for line in migrated.splitlines()),
                             'Migration must keep every non-secret setting')
            self.assertEqual(manifest, (path / 'managed-keys.json').read_bytes())
            self.assertEqual(0o640, (path / '.env').stat().st_mode & 0o777)
            before = (path / '.env').read_bytes()
            initialize(path)
            self.assertEqual(before, (path / '.env').read_bytes(), 'Migration must be idempotent')
            self.assertEqual({key: legacy[key] for key in ALL_SECRET_KEYS}, self.secrets_of(path))

    def test_interrupted_migration_resumes_and_conflicts_are_refused(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            legacy = self.rc1_env(path)
            # Files written but .env not yet rewritten: the next run finishes the migration.
            for key in ALL_SECRET_KEYS:
                (path / 'secrets' / key.lower()).write_text(legacy[key])
            initialize(path)
            self.assertNotIn('POSTGRES_PASSWORD=', (path / '.env').read_text())
            self.assertEqual(legacy['POSTGRES_PASSWORD'], read_secret(path, 'POSTGRES_PASSWORD'))
            (path / '.env').write_text((path / '.env').read_text() + 'POSTGRES_PASSWORD=' + 'f' * 64 + '\n')
            before = (path / '.env').read_bytes()
            with self.assertRaises(ValueError):
                initialize(path)
            self.assertEqual(before, (path / '.env').read_bytes(), 'A conflict must not change the install')
            self.assertEqual(legacy['POSTGRES_PASSWORD'], read_secret(path, 'POSTGRES_PASSWORD'))

    def test_migration_waits_for_compose_files_that_read_secret_files(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            legacy = self.rc1_env(path)
            # rc.1 compose files still interpolate the secrets; removing them from .env would break them.
            compose = (path / 'compose.yaml').read_text()
            (path / 'compose.yaml').write_text(compose.replace(
                'POSTGRES_PASSWORD_FILE: /run/secrets/postgres_password', 'POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:?Required}'))
            before = (path / '.env').read_bytes()
            with self.assertRaises(ValueError):
                initialize(path)
            self.assertEqual(before, (path / '.env').read_bytes())
            self.assertFalse((path / 'secrets/postgres_password').exists())
            self.assertEqual(legacy['POSTGRES_PASSWORD'], dict(
                line.split('=', 1) for line in before.decode().splitlines())['POSTGRES_PASSWORD'])

    def test_existing_invalid_audit_key_is_refused_without_replacing_credentials(self):
        for invalid in ('', 'invalid-value', base64.b64encode(bytes(16)).decode('ascii')):
            for location in ('secrets file', 'rc.1 .env'):
                with self.subTest(case='invalid audit key', location=location), tempfile.TemporaryDirectory() as directory:
                    path = self.prepare(directory)
                    if location == 'rc.1 .env':
                        self.rc1_env(path)
                        env_file = path / '.env'
                        env_file.write_text(re.sub(r'(?m)^HONUA_AUDIT_CHAIN_KEY=.*$', 'HONUA_AUDIT_CHAIN_KEY=' + invalid,
                                                   env_file.read_text()))
                        saved = env_file
                    else:
                        saved = path / 'secrets/honua_audit_chain_key'
                        saved.write_text(invalid)
                    before = saved.read_bytes()
                    with self.assertRaises(ValueError):
                        initialize(path)
                    self.assertTrue(hmac.compare_digest(before, saved.read_bytes()), 'Invalid saved keys must not be overwritten')
                    if location == 'rc.1 .env':
                        self.assertFalse((path / 'secrets/postgres_password').exists(), 'Refusal must precede migration')

    def test_private_secrets_can_be_initialized_with_only_required_capabilities(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            command = ['docker', 'compose']
            try:
                result = subprocess.run(command + ['run', '--rm', '--no-deps', 'secrets-init'],
                                        cwd=path, env=self.compose_env(path), capture_output=True, text=True)
                self.assertEqual(0, result.returncode, 'Secret init must traverse the private install group')
                for key in ALL_SECRET_KEYS:
                    secret = (path / 'secrets' / key.lower()).stat()
                    # The containers read through gid 1001; the installing user keeps ownership.
                    self.assertEqual((1001, 0o640, os.getuid()), (secret.st_gid, secret.st_mode & 0o777, secret.st_uid))
                self.assertTrue(read_secret(path, 'HONUA_MANAGER_ADMIN_PASSWORD'), 'The operator can still read it')
            finally:
                subprocess.run(command + ['down'], cwd=path, env=self.compose_env(path), capture_output=True)

    def test_package_starts_executor_by_default_with_separate_identity_and_scoped_mounts(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            result = subprocess.run(['docker', 'compose', '--project-directory', str(path),
                                     'config', '--format', 'json'], cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, result.returncode, 'Package must render without exposing credentials')
            services = json.loads(result.stdout)['services']
            executor = services['compose-executor']
            self.assertEqual(EXECUTOR, executor['image'])
            self.assertEqual('1002:1001', executor['user'])
            self.assertTrue(executor['read_only'])
            self.assertEqual(['ALL'], executor['cap_drop'])
            self.assertFalse(executor.get('ports'))
            self.assertFalse(executor.get('profiles'))
            self.assertEqual('honua', executor['environment']['ControlPlane__ComposeExecutor__ServiceName'])
            self.assertEqual(str(path), executor['environment']['ControlPlane__ComposeExecutor__ProjectDirectory'])
            for name in ('honua', 'compose-manager'):
                self.assertFalse(any(v.get('source') == '/var/run/docker.sock'
                                     for v in services[name].get('volumes', [])))
            self.assertFalse(any(v['target'] == '/run/honua-compose' for v in services['honua']['volumes']))
            self.assertEqual(SERVER, services['compose-manager']['image'])
            self.assertEqual('true', services['compose-manager']['environment']['ControlPlane__DeployTargets__0__RequiresApproval'])
            self.assertEqual('/run/secrets/honua_admin_password',
                             services['honua']['environment']['HONUA_SECRET_FILE__HONUA_ADMIN_PASSWORD'])
            self.assertEqual('/run/secrets/honua_manager_admin_password',
                             services['compose-manager']['environment']['HONUA_SECRET_FILE__HONUA_ADMIN_PASSWORD'])
            self.assertFalse(hmac.compare_digest(read_secret(path, 'HONUA_ADMIN_PASSWORD'),
                                                 read_secret(path, 'HONUA_MANAGER_ADMIN_PASSWORD')),
                             'Serving and management credentials must differ')
            serving = {entry['source'] for entry in services['honua']['secrets']}
            self.assertFalse(serving & {entry['source'] for entry in services['compose-manager']['secrets']}, 'The serving container must not mount manager secrets')
            self.assertEqual(self.compose_env(path)['COMPOSE_FILE'],
                             executor['environment']['ControlPlane__ComposeExecutor__ComposeFileList'])

    def test_credentials_are_local_distinct_and_stable_on_restart(self):
        with tempfile.TemporaryDirectory() as first, tempfile.TemporaryDirectory() as second:
            a, b = self.prepare(first), self.prepare(second)
            before = self.secrets_of(a)
            initialize(a)
            self.assertEqual(before, self.secrets_of(a), 'Restart must preserve saved credentials')
            other = self.secrets_of(b)
            self.assertFalse(any(hmac.compare_digest(before[key], other[key]) for key in ALL_SECRET_KEYS),
                             'Installations must not share saved credentials')
            self.assertEqual(0, (a / '.env').stat().st_mode & 0o007)
            self.assertEqual(0, (a / 'managed-keys.json').stat().st_mode & 0o077)
            self.assertFalse((a / 'secrets/keyring.pfx').exists())
            for key in ALL_SECRET_KEYS:
                self.assertEqual(0, (a / 'secrets' / key.lower()).stat().st_mode & 0o007)
            self.assertEqual(len(ALL_SECRET_KEYS), len(set(before.values())))
            values = dict(line.split('=', 1) for line in (a / '.env').read_text().splitlines())
            self.assertEqual(EXECUTOR, values['HONUA_EXECUTOR_IMAGE'])

    def test_missing_or_reused_managed_keys_refuse_before_generating_secrets(self):
        prefix = 'Operations__SecretChannel__'
        multi_region_key_id = 'mrk-' + 'a' * 32
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            package(path, PACKAGE_IMAGES, 'test')
            for settings in ({prefix + 'KeyRingProvider': ''}, {prefix + 'AwsKmsKeyArn': ''},
                             {prefix + 'AwsKmsConnectionKeyArn': os.environ[prefix + 'AwsKmsKeyArn']},
                             {prefix + 'AwsKmsKeyArn': f'arn:aws:kms:us-east-1:123456789012:key/{multi_region_key_id}',
                              prefix + 'AwsKmsConnectionKeyArn':
                                  f'arn:aws:kms:us-west-2:123456789012:key/{multi_region_key_id}'}):
                with self.subTest(settings=list(settings)), patch.dict(os.environ, settings):
                    with self.assertRaises(ValueError):
                        initialize(path)
                    self.assertFalse((path / 'managed-keys.json').exists())
                    self.assertFalse((path / '.env').exists())
                    self.assertFalse((path / 'secrets/postgres_password').exists())

    def test_replacement_or_missing_manifest_refuses_to_change_an_install(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            before = (path / '.env').read_bytes()
            key = 'Operations__SecretChannel__AwsKmsKeyArn'
            with patch.dict(os.environ, {key: os.environ[key][:-1] + '0'}):
                with self.assertRaisesRegex(ValueError, 'differ'):
                    initialize(path)
            (path / 'managed-keys.json').unlink()
            with self.assertRaisesRegex(ValueError, 'no managed key manifest'):
                initialize(path)
            self.assertEqual(before, (path / '.env').read_bytes())
            self.assertFalse((path / 'managed-keys.json').exists())

    def test_vault_install_persists_references_and_accepts_a_new_workload_role(self):
        prefix = 'Operations__SecretChannel__'
        settings = {prefix + key: value for key, value in {
            'KeyRingProvider': 'VaultTransit', 'VaultAddress': 'https://vault.example.com',
            'VaultTransitKey': 'ring', 'VaultTransitConnectionKey': 'connections',
            'VaultRole': 'serving', 'VaultJwtFile': '/run/honua/identity/token',
        }.items()}
        with tempfile.TemporaryDirectory() as directory, patch.dict(os.environ, settings):
            path = Path(directory)
            package(path, PACKAGE_IMAGES, 'test')
            (path / 'identity').mkdir()
            initialize(path)
            manifest = json.loads((path / 'managed-keys.json').read_text())
            self.assertEqual('connections', manifest['VaultTransitConnectionKey'])
            self.assertNotIn('VaultRole', manifest)
            self.assertNotIn('HONUA_IDENTITY_DIRECTORY', manifest)
            self.assertIn(f'HONUA_IDENTITY_DIRECTORY={path / "identity"}\n', (path / '.env').read_text())
            with patch.dict(os.environ, {prefix + 'VaultRole': 'restored'}):
                initialize(path)
            self.assertEqual(manifest, json.loads((path / 'managed-keys.json').read_text()))
            self.assertIn(prefix + 'VaultRole=restored', (path / '.env').read_text())

    def test_projected_identity_is_bound_from_saved_settings_for_host_and_executor(self):
        prefix = compose_quickstart.KEY_PREFIX
        aws = {'AWS_ROLE_ARN': 'arn:aws:iam::123456789012:role/honua',
               'AWS_WEB_IDENTITY_TOKEN_FILE': '/run/honua/identity/token'}
        vault = {prefix + key: value for key, value in {
            'KeyRingProvider': 'VaultTransit', 'VaultAddress': 'https://vault.example.com',
            'VaultTransitKey': 'ring', 'VaultTransitConnectionKey': 'connections', 'VaultRole': 'serving',
        }.items()}
        clean = {'PATH': os.environ['PATH']}
        for settings in (aws, vault):
            with self.subTest(provider=settings.get(prefix + 'KeyRingProvider', 'AwsKms')), \
                    tempfile.TemporaryDirectory() as directory:
                parent = Path(directory).resolve()
                path, identity = parent / 'install', parent / 'projected identity'
                identity.mkdir()
                (identity / 'token').write_text('private-test-token')
                package(path, PACKAGE_IMAGES, 'test')
                with patch.dict(os.environ, dict(settings, HONUA_IDENTITY_DIRECTORY=str(identity))):
                    initialize(path)
                saved = (path / '.env').read_text()
                self.assertIn(f'HONUA_IDENTITY_DIRECTORY={identity}\n', saved)
                self.assertNotIn('private-test-token', saved)
                with patch.dict(os.environ, clean, clear=True), patch.object(sys, 'argv', ['quickstart', '--directory', str(path)]), \
                        patch('compose_quickstart.subprocess.call', return_value=0) as start:
                    self.assertEqual(0, compose_quickstart.main())
                    self.assertEqual(str(identity), start.call_args.kwargs['env']['HONUA_IDENTITY_DIRECTORY'])
                self.assert_projected_identity_render(path, identity, clean)

    def assert_projected_identity_render(self, path, identity, env):
        command = ['docker', 'compose', '--project-directory', str(path), '--project-name', 'identity-test']
        for name in ('compose.yaml', 'compose.executor.yaml', 'compose.executor.image.yaml'):
            command.extend(('-f', str(path / name)))
        result = subprocess.run(command + ['config', '--format', 'json'], cwd=path.parent, env=env, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, 'Executor must render from the saved installation settings')
        self.assertNotIn('private-test-token', result.stdout)
        services = json.loads(result.stdout)['services']
        for name in ('honua', 'compose-manager'):
            mount = next(item for item in services[name]['volumes'] if item['target'] == '/run/honua/identity')
            self.assertEqual(('bind', str(identity), True), (mount['type'], mount['source'], mount['read_only']))

    def test_invalid_projected_identity_is_refused_before_initialization(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            package(path, PACKAGE_IMAGES, 'test')
            for identity in ('relative/path', str(path / 'absent'), str(path / 'bad:$PATH\nCOMPOSE_FILE=elsewhere')):
                with self.subTest(identity=identity), patch.dict(os.environ, {'HONUA_IDENTITY_DIRECTORY': identity}):
                    with self.assertRaisesRegex(ValueError, 'HONUA_IDENTITY_DIRECTORY'):
                        initialize(path)
                    self.assertFalse((path / '.env').exists())
                    self.assertFalse((path / 'managed-keys.json').exists())

    def test_package_ships_the_agent_guide_from_its_docs_page(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            package(path, PACKAGE_IMAGES, '2026.1-rc.2')
            guide = (path / 'AGENTS.md').read_text()
            page = (Path(__file__).resolve().parents[2]
                    / 'docs/guides/connect/working-with-ai-agents.md').read_text()
            begin, end = '<!-- agent-guide:begin -->\n', '<!-- agent-guide:end -->'
            self.assertIn(begin, page)
            self.assertEqual(page.split(begin, 1)[1].split(end, 1)[0].strip() + '\n', guide,
                             'The packaged guide must be the published docs page text, not a fork')
            for rule in ('docker compose config --environment', '--no-interpolate', 'configure',
                         'never approve a proposal, including one you filed', 'honua_propose_rollback', 'deploymentRevision'):
                self.assertIn(rule, guide)
            self.assertNotIn('](', guide, 'Relative docs links do not resolve inside the package')
            self.assertIn('AGENTS.md', (path / 'README.md').read_text())

    def test_upgrade_guides_include_executor_image_pin_matching_compose_executor(self):
        executor_compose = (ROOT / 'docs/get-started/compose.executor.yaml').read_text()
        self.assertIn('image: ${HONUA_EXECUTOR_IMAGE:?', executor_compose)
        self.assertIn('image: ${HONUA_RELEASE_IMAGE:?', executor_compose)

        agent_guide = (ROOT / 'docs/guides/connect/working-with-ai-agents.md').read_text()
        upgrade_section = re.search(
            r'^## 5\. Upgrades and rollback\n(.*?)(?=^## |\Z)', agent_guide, re.S | re.M
        ).group(1)
        self.assertIn('restarts the manager\n   and executor with the new release', upgrade_section)
        quickstart_doc = (ROOT / 'docs/get-started/quickstart.md').read_text()
        convergence = re.search(r'For convergence to a later release,.*?\n\n', quickstart_doc, re.S).group(0)
        ops_compose = (ROOT / 'skills/honua-ops/references/compose.md').read_text()

        required_pins = (
            'HONUA_RELEASE_IMAGE',
            'HONUA_EXECUTOR_IMAGE',
            'HONUA_RELEASE_WORKER_IMAGE',
            'HONUA_RELEASE_VERSION',
        )
        with tempfile.TemporaryDirectory() as directory:
            readme = (self.prepare(directory) / 'README.md').read_text()
            for name, text in (('agent-guide', upgrade_section), ('quickstart', convergence),
                               ('ops-compose', ops_compose), ('package-readme', readme)):
                with self.subTest(doc=name):
                    for pin in required_pins:
                        self.assertIn(pin, text)

    def test_upgrade_pins_update_manager_and_executor_without_changing_serving_image(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            next_server = 'ghcr.io/honua-io/honua-server@sha256:' + '9' * 64
            next_executor = 'ghcr.io/honua-io/honua-compose-executor@sha256:' + '8' * 64
            next_worker = 'ghcr.io/honua-io/honua-worker@sha256:' + '7' * 64
            compose_quickstart.update_environment(path / '.env', {
                'HONUA_RELEASE_IMAGE': next_server,
                'HONUA_EXECUTOR_IMAGE': next_executor,
                'HONUA_RELEASE_WORKER_IMAGE': next_worker,
                'HONUA_RELEASE_VERSION': '2026.2.0',
            })
            values = initialize(path)
            self.assertEqual(next_server, values['HONUA_RELEASE_IMAGE'])
            self.assertEqual(next_executor, values['HONUA_EXECUTOR_IMAGE'])
            result = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            services = json.loads(result.stdout)['services']
            self.assertEqual(next_server, services['compose-manager']['image'])
            self.assertEqual(next_executor, services['compose-executor']['image'])
            self.assertEqual(SERVER, services['honua']['image'])

    def test_mutable_image_references_are_rejected_before_writing_package(self):
        for images in (('ghcr.io/honua-io/honua-server:latest', EXECUTOR, WORKER),
                       (SERVER, 'ghcr.io/honua-io/honua-compose-executor:nightly', WORKER),
                       (SERVER, EXECUTOR, 'ghcr.io/honua-io/honua-worker:nightly')):
            with tempfile.TemporaryDirectory() as directory:
                with self.assertRaises(ValueError):
                    package(Path(directory), dict(zip(('server', 'executor', 'worker'), images, strict=True)), '2026.1-rc.2')
                self.assertEqual([], list(Path(directory).iterdir()))


if __name__ == '__main__':
    unittest.main()
