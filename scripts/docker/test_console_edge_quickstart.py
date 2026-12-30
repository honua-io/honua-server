"""Console in the customer package: the HTTPS edge, its Compose service and its settings."""
import ipaddress
import json
import os
import stat
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import compose_quickstart
from compose_quickstart import CONSOLE_RELOAD_MARKER, initialize, read_secret
from package_quickstart import CONSOLE_WEB_IMAGE
from quickstart_testing import SERVER, QuickstartFixture


class ConsoleEdgeTests(QuickstartFixture, unittest.TestCase):
    def test_console_edge_is_read_only_and_serves_the_local_bundle(self):
        with tempfile.TemporaryDirectory() as directory:
            path, rendered, _ = self.packaged_console_install(Path(directory))
            console = rendered['services']['console']
            self.assertEqual(CONSOLE_WEB_IMAGE, console['image'])
            port = console['ports'][0]
            self.assertEqual(('8443', '127.0.0.1', '18083'), (str(port['target']), port['host_ip'], str(port['published'])))
            mounts = {volume['target']: volume for volume in console['volumes']}
            self.assertEqual(str(path / 'console'), mounts['/srv/console']['source'])
            self.assertEqual(str(path / 'console.config.json'), mounts['/etc/honua-console/config.json']['source'])
            self.assertEqual(str(path / 'console.version.json'), mounts['/etc/honua-console/version.json']['source'])
            self.assertEqual(0o644, stat.S_IMODE((path / 'console.version.json').stat().st_mode))
            self.assertTrue(all(volume.get('read_only') for volume in console['volumes']))
            self.assertEqual({'console_tls_certificate', 'console_tls_key'},
                             {secret['source'] for secret in console['secrets']})
            self.assertTrue(console['read_only'])
            self.assertEqual(['ALL'], console['cap_drop'])

    def test_server_trusts_forwarded_headers_only_from_the_edge(self):
        with tempfile.TemporaryDirectory() as directory:
            _, rendered, _ = self.packaged_console_install(Path(directory))
            services = rendered['services']
            self.assertEqual(['console-edge'], list(services['console']['networks']))
            edge = services['console']['networks']['console-edge']['ipv4_address']
            honua = services['honua']
            self.assertEqual({'default', 'console-edge'}, set(honua['networks']))
            server_edge = honua['networks']['console-edge']['ipv4_address']
            self.assertNotEqual(edge, server_edge, 'The server must never take the edge address')
            subnet = ipaddress.ip_network(rendered['networks']['console-edge']['ipam']['config'][0]['subnet'])
            self.assertTrue({ipaddress.ip_address(edge), ipaddress.ip_address(server_edge)} <= set(subnet.hosts()))
            self.assertEqual('true', honua['environment']['ForwardedHeaders__Enabled'])
            self.assertEqual(edge, honua['environment']['ForwardedHeaders__KnownProxies__0'])
            self.assertEqual('https://localhost:18083/admin/auth/callback', honua['environment']['Oidc__AdminAuthCallbackUri'])
            self.assertEqual('https://localhost:18083/console/', honua['environment']['Mcp__ApprovalConsoleUrl'])
            for name, service in services.items():
                if name not in ('console', 'honua'):
                    self.assertNotIn('console-edge', service.get('networks', {}), name)

    def test_manager_console_edge_serves_the_manager_on_its_own_host(self):
        with tempfile.TemporaryDirectory() as directory:
            path, rendered, _ = self.packaged_console_install(Path(directory))
            services = rendered['services']
            edge = services['console-manager']
            self.assertEqual(CONSOLE_WEB_IMAGE, edge['image'])
            port = edge['ports'][0]
            self.assertEqual(('8444', '127.0.0.1', '18084'), (str(port['target']), port['host_ip'], str(port['published'])))
            self.assertEqual({volume['target']: volume['source'] for volume in services['console']['volumes']},
                             {volume['target']: volume['source'] for volume in edge['volumes']})
            self.assertTrue(edge['read_only'])
            self.assertEqual(['manager-edge'], list(edge['networks']))
            self.assertIn('compose-manager', edge['depends_on'])
            self.assertNotIn(read_secret(path, 'HONUA_MANAGER_ADMIN_PASSWORD'), json.dumps(rendered))

    def test_manager_trusts_forwarded_headers_only_from_its_edge(self):
        with tempfile.TemporaryDirectory() as directory:
            _, rendered, _ = self.packaged_console_install(Path(directory))
            services = rendered['services']
            edge = services['console-manager']['networks']['manager-edge']['ipv4_address']
            manager = services['compose-manager']
            self.assertEqual({'default', 'manager-edge'}, set(manager['networks']))
            server_edge = manager['networks']['manager-edge']['ipv4_address']
            self.assertNotEqual(edge, server_edge, 'The manager must never take the edge address')
            subnet = ipaddress.ip_network(rendered['networks']['manager-edge']['ipam']['config'][0]['subnet'])
            self.assertTrue({ipaddress.ip_address(edge), ipaddress.ip_address(server_edge)} <= set(subnet.hosts()))
            console_subnet = ipaddress.ip_network(rendered['networks']['console-edge']['ipam']['config'][0]['subnet'])
            self.assertFalse(subnet.overlaps(console_subnet))
            env = manager['environment']
            self.assertEqual('true', env['ForwardedHeaders__Enabled'])
            self.assertEqual(edge, env['ForwardedHeaders__KnownProxies__0'])
            self.assertEqual('https://127.0.0.1:18084', env['HONUA_ADMIN_UI_CORS_ORIGINS'])
            self.assertEqual('https://127.0.0.1:18084/admin/auth/callback', env['Oidc__AdminAuthCallbackUri'])
            self.assertEqual('https://127.0.0.1:18084/console/', env['Mcp__ApprovalConsoleUrl'])
            for name, service in services.items():
                if name not in ('console-manager', 'compose-manager'):
                    self.assertNotIn('manager-edge', service.get('networks', {}), name)

    def test_each_edge_canonicalizes_to_its_own_cookie_host(self):
        with tempfile.TemporaryDirectory() as directory:
            path, _, _ = self.packaged_console_install(Path(directory))
            edge_config = (path / 'console.nginx.conf').read_text()
            # Session cookies are per host, not per port: the two edges must never share one.
            self.assertIn('"~^8443:127\\.0\\.0\\.1(?<serving_port>:[0-9]+)?$" "localhost$serving_port";', edge_config)
            self.assertIn('"~^8444:localhost(?<manager_port>:[0-9]+)?$" "127.0.0.1$manager_port";', edge_config)
            self.assertIn('8444 http://compose-manager:8080;', edge_config)
            self.assertIn('default http://honua:8080;', edge_config)

    def test_proxied_responses_hide_duplicate_upstream_security_headers(self):
        with tempfile.TemporaryDirectory() as directory:
            path, _, _ = self.packaged_console_install(Path(directory))
            edge_config = (path / 'console.nginx.conf').read_text()
            proxy_block = edge_config.split('location / {', 1)[1].split('}', 1)[0]
            self.assertIn('proxy_hide_header X-Content-Type-Options;', proxy_block)
            self.assertIn('proxy_hide_header Referrer-Policy;', proxy_block)

    def test_console_advertises_the_https_edge_for_generated_map_urls(self):
        with tempfile.TemporaryDirectory() as directory:
            path, rendered, _ = self.packaged_console_install(Path(directory))
            self.assertEqual('https://localhost:18083',
                             rendered['services']['honua']['environment']['PUBLIC_BASE_URL'])
            env_file = path / '.env'
            env_file.write_text(env_file.read_text().replace('HONUA_CONSOLE_PORT=18083', 'HONUA_CONSOLE_PORT=28443'))
            custom = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, custom.returncode, custom.stderr)
            self.assertEqual('https://localhost:28443',
                             json.loads(custom.stdout)['services']['honua']['environment']['PUBLIC_BASE_URL'])

    def test_console_allows_its_https_origin_for_browser_mcp_requests(self):
        with tempfile.TemporaryDirectory() as directory:
            path, rendered, _ = self.packaged_console_install(Path(directory))
            env = rendered['services']['honua']['environment']
            self.assertEqual('http://localhost:18080', env['Cors__AllowedOrigins__0'])
            self.assertEqual('https://localhost:18083', env.get('HONUA_ADMIN_UI_CORS_ORIGINS'))

            # A customer adding Cors__AllowedOrigins__1 (e.g. first-map.md) must not clobber the Console origin,
            # and changing HONUA_CONSOLE_PORT must update the allowed Console origin.
            env_file = path / '.env'
            env_file.write_text(env_file.read_text().replace('HONUA_CONSOLE_PORT=18083', 'HONUA_CONSOLE_PORT=28443'))
            (path / 'customer.yaml').write_text('services:\n  honua:\n    environment:\n'
                                                '      Cors__AllowedOrigins__1: http://localhost:3000\n')
            custom = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                    cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, custom.returncode, custom.stderr)
            custom_env = json.loads(custom.stdout)['services']['honua']['environment']
            self.assertEqual('http://localhost:3000', custom_env['Cors__AllowedOrigins__1'])
            self.assertEqual('https://localhost:28443', custom_env.get('HONUA_ADMIN_UI_CORS_ORIGINS'))

            # A customer with a different public Console origin can override it cleanly.
            (path / 'customer.yaml').write_text('services:\n  honua:\n    environment:\n'
                                                '      HONUA_ADMIN_UI_CORS_ORIGINS: https://maps.example.com\n')
            overridden = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                        cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, overridden.returncode, overridden.stderr)
            self.assertEqual('https://maps.example.com',
                             json.loads(overridden.stdout)['services']['honua']['environment'].get('HONUA_ADMIN_UI_CORS_ORIGINS'))

    def test_customer_public_origin_overrides_the_console_default(self):
        with tempfile.TemporaryDirectory() as directory:
            path, _, _ = self.packaged_console_install(Path(directory))
            (path / 'customer.yaml').write_text('services:\n  honua:\n    environment:\n'
                                                '      PUBLIC_BASE_URL: https://maps.example.com\n')
            rendered = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                      cwd=path, env=self.compose_env(path), capture_output=True, text=True)
            self.assertEqual(0, rendered.returncode, rendered.stderr)
            self.assertEqual('https://maps.example.com',
                             json.loads(rendered.stdout)['services']['honua']['environment']['PUBLIC_BASE_URL'])

    def test_console_profile_preserves_customer_and_executor_files(self):
        with tempfile.TemporaryDirectory() as directory:
            path, rendered, _ = self.packaged_console_install(Path(directory))
            services = rendered['services']
            self.assertIn('compose-manager', services)
            self.assertEqual(SERVER, services['honua']['image'])
            self.assertEqual('preserved', services['honua']['environment']['CUSTOMER_SETTING'])
            self.assertEqual('true', services['honua']['environment']['Studio__EndUserAuthorization__Enabled'])
            files = self.compose_env(path)['COMPOSE_FILE']
            # The overlay goes before customer files so their overrides win.
            self.assertEqual('compose.yaml:compose.executor.yaml:compose.console.yaml:customer.yaml:compose.executor.image.yaml', files)
            self.assertEqual(files, services['compose-executor']['environment']['ControlPlane__ComposeExecutor__ComposeFileList'])
            self.assertEqual(1, sum(line.startswith('COMPOSE_FILE=') for line in (path / '.env').read_text().splitlines()))
            self.assertNotIn(read_secret(path, 'HONUA_ADMIN_PASSWORD'), json.dumps(rendered))

    def test_console_files_settings_and_certificate(self):
        with tempfile.TemporaryDirectory() as directory:
            path, _, _ = self.packaged_console_install(Path(directory))
            modes = {name: (path / name).stat().st_mode & 0o777
                     for name in ('compose.console.yaml', 'console.nginx.conf', 'secrets/console_tls_key')}
            self.assertEqual({'compose.console.yaml': 0o640, 'console.nginx.conf': 0o644, 'secrets/console_tls_key': 0o640}, modes)
            edge_config = (path / 'console.nginx.conf').read_text()
            # Console loads ES modules; the stock MIME table would send them as octet-stream.
            self.assertIn(r'location ~ ^/console/.+\.(mjs|cjs)$ {', edge_config)
            self.assertIn('default_type text/javascript;', edge_config)
            self.assertEqual(dict(apiBaseUrl='/', v4Enabled=True,
                                  auth=dict(mode='builtin', authority=None, clientId=None, scopes=[])),
                             json.loads((path / 'console.config.json').read_text()))
            certificate = subprocess.run(['openssl', 'x509', '-in', str(path / 'secrets/console_tls_certificate'),
                                          '-noout', '-ext', 'subjectAltName'], capture_output=True, text=True)
            self.assertIn('DNS:localhost', certificate.stdout)
            self.assertIn('IP Address:127.0.0.1', certificate.stdout)

    def test_enabling_console_twice_preserves_the_install(self):
        with tempfile.TemporaryDirectory() as directory:
            path, _, _ = self.packaged_console_install(Path(directory))
            saved_env = (path / '.env').read_bytes()
            saved_key = (path / 'secrets/console_tls_key').read_bytes()

            initialize(path, ('console',))

            self.assertEqual(saved_env, (path / '.env').read_bytes())
            self.assertEqual(saved_key, (path / 'secrets/console_tls_key').read_bytes(), 'The local certificate must persist')

    def test_console_oidc_settings_reach_the_public_configuration_only(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare_console(Path(directory))
            env_file = path / '.env'
            env_file.write_text(env_file.read_text() + 'HONUA_CONSOLE_AUTH_MODE=oidc\n'
                                'HONUA_CONSOLE_OIDC_AUTHORITY=https://identity.example/realms/honua\n'
                                'HONUA_CONSOLE_OIDC_CLIENT_ID=honua-console\n')

            initialize(path)

            self.assertEqual(dict(mode='oidc', authority='https://identity.example/realms/honua',
                                  clientId='honua-console', scopes=['openid']),
                             json.loads((path / 'console.config.json').read_text())['auth'])

    def test_invalid_console_sign_in_settings_fail_before_changing_install(self):
        cases = ('HONUA_CONSOLE_AUTH_MODE=password\n',
                 'HONUA_CONSOLE_AUTH_MODE=oidc\nHONUA_CONSOLE_OIDC_CLIENT_ID=c\n',
                 'HONUA_CONSOLE_AUTH_MODE=oidc\nHONUA_CONSOLE_OIDC_AUTHORITY=http://identity.example\nHONUA_CONSOLE_OIDC_CLIENT_ID=c\n',
                 'HONUA_CONSOLE_AUTH_MODE=oidc\nHONUA_CONSOLE_OIDC_AUTHORITY=https://identity.example\n')
        for case in cases:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as directory:
                path = self.prepare_console(Path(directory))
                env_file = path / '.env'
                env_file.write_text(env_file.read_text() + case)
                saved = env_file.read_bytes(), (path / 'console.config.json').read_bytes()

                with self.assertRaisesRegex(ValueError, 'HONUA_CONSOLE'):
                    initialize(path)

                self.assertEqual(saved, (env_file.read_bytes(), (path / 'console.config.json').read_bytes()))

    def test_console_port_shared_with_another_listener_fails_before_changing_install(self):
        for case in ('HONUA_MANAGER_CONSOLE_PORT=18083\n', 'HONUA_CONSOLE_PORT=18082\n'):
            with self.subTest(case=case), tempfile.TemporaryDirectory() as directory:
                path = self.prepare_console(Path(directory))
                env_file = path / '.env'
                env_file.write_text(env_file.read_text() + case)
                saved = env_file.read_bytes()

                with self.assertRaisesRegex(ValueError, 'distinct ports'):
                    initialize(path)

                self.assertEqual(saved, env_file.read_bytes())

    def test_console_compose_file_edit_survives_restart(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'install'
            self.package_console(path, self.console_bundle(Path(directory)))
            initialize(path)
            files = initialize(path, ('console',))['COMPOSE_FILE']
            env_file = path / '.env'
            self.assertEqual(1, sum(line.startswith('COMPOSE_FILE=') for line in env_file.read_text().splitlines()))
            edited = files.replace(':compose.executor.image.yaml', ':extra.yaml:compose.executor.image.yaml')
            env_file.write_text(env_file.read_text().replace(f'COMPOSE_FILE={files}', f'COMPOSE_FILE={edited}'))
            (path / 'extra.yaml').write_text('services:\n  honua:\n    environment:\n      EXTRA_SETTING: retained\n')

            self.assertEqual(edited, initialize(path)['COMPOSE_FILE'])
            rendered = subprocess.run(['docker', 'compose', 'config', '--format', 'json'],
                                     cwd=path, env=self.compose_env(path), capture_output=True, text=True)

            self.assertEqual(0, rendered.returncode)
            self.assertEqual('retained', json.loads(rendered.stdout)['services']['honua']['environment']['EXTRA_SETTING'])

    def test_console_activation_preserves_private_project_group(self):
        groups = [group for group in os.getgroups() if group != os.getegid()]
        if not groups:
            self.skipTest('A supplementary group is needed to test group preservation')
        project_group = groups[0]
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'install'
            self.package_console(path, self.console_bundle(Path(directory)))
            initialize(path)
            os.chown(path, -1, project_group)
            env_file = path / '.env'
            os.chown(env_file, -1, project_group)
            saved = env_file.read_text()
            env_file.write_text(saved.replace(f'HONUA_PROJECT_GID={os.getegid()}', f'HONUA_PROJECT_GID={project_group}'))

            values = initialize(path, ('console',))

            self.assertEqual(str(project_group), values['HONUA_PROJECT_GID'])
            self.assertEqual(project_group, env_file.stat().st_gid)

    def test_console_without_packaged_bundle_fails_before_changing_install(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            saved = (path / '.env').read_bytes()

            with self.assertRaisesRegex(ValueError, 'released Console bundle'):
                initialize(path, ('console',))

            self.assertEqual(saved, (path / '.env').read_bytes())
            self.assertFalse((path / 'console.config.json').exists())

    def test_console_without_packaged_version_file_fails_before_changing_install(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'install'
            self.package_console(path, self.console_bundle(Path(directory)))
            initialize(path)
            (path / 'console.version.json').unlink()
            saved = (path / '.env').read_bytes()

            with self.assertRaisesRegex(ValueError, 'released Console bundle'):
                initialize(path, ('console',))

            self.assertEqual(saved, (path / '.env').read_bytes())
            self.assertFalse((path / 'console.config.json').exists())

    def test_invalid_console_web_pin_fails_before_changing_install(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare_console(Path(directory))
            env_file = path / '.env'
            env_file.write_text('\n'.join(line for line in env_file.read_text().splitlines()
                                          if not line.startswith(('COMPOSE_PROFILES=', 'HONUA_CONSOLE_WEB_IMAGE='))) + '\n')
            saved = env_file.read_bytes()
            lock_file = path / 'images.json'
            lock = json.loads(lock_file.read_text())
            for pin in (None, 42, 'nginxinc/nginx-unprivileged:latest'):
                with self.subTest(pin=pin):
                    lock_file.write_text(json.dumps(dict(lock, consoleWeb=pin)))
                    with self.assertRaisesRegex(ValueError, 'immutable Console web image'):
                        initialize(path, ('console',))
                    self.assertEqual(saved, env_file.read_bytes())

    def test_saved_mutable_console_web_pin_is_rejected_on_restart(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare(directory)
            env_file = path / '.env'
            env_file.write_text(env_file.read_text() + 'HONUA_CONSOLE_WEB_IMAGE=nginxinc/nginx-unprivileged:latest\n')
            saved = env_file.read_bytes()

            with self.assertRaisesRegex(ValueError, 'HONUA_CONSOLE_WEB_IMAGE must be an immutable'):
                initialize(path)

            self.assertEqual(saved, env_file.read_bytes())

    def test_secrets_init_includes_console_tls_key_and_edges_depend_on_it(self):
        with tempfile.TemporaryDirectory() as directory:
            _, rendered, _ = self.packaged_console_install(Path(directory))
            services = rendered['services']
            secrets_init_command = ' '.join(services['secrets-init']['command'])
            self.assertIn('/secrets/console_tls_key', secrets_init_command)
            for service in ('console', 'console-manager'):
                self.assertEqual('service_completed_successfully',
                                 services[service]['depends_on'].get('secrets-init', {}).get('condition'))

    def test_certificate_renewal_runs_secrets_init_before_recreating_edges(self):
        with tempfile.TemporaryDirectory() as directory:
            path = self.prepare_console(Path(directory))
            subprocess.run(['openssl', 'req', '-x509', '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:prime256v1',
                            '-nodes', '-subj', '/CN=localhost', '-days', '1',
                            '-keyout', str(path / 'secrets/console_tls_key'),
                            '-out', str(path / 'secrets/console_tls_certificate')],
                           check=True, capture_output=True)
            marker = path / CONSOLE_RELOAD_MARKER
            calls = []

            def compose(command, **_):
                calls.append(command)
                return outcomes.pop(0)

            argv = ['quickstart.py', '--directory', str(path)]
            outcomes = [0, 1]
            with patch('compose_quickstart.subprocess.call', side_effect=compose), patch.object(sys, 'argv', argv):
                self.assertEqual(1, compose_quickstart.main())
            self.assertEqual([
                ['docker', 'compose', 'up', '-d', '--wait', '--wait-timeout', '180'],
                ['docker', 'compose', 'run', '--rm', '--no-deps', 'secrets-init'],
            ], calls)
            self.assertTrue(marker.exists(), 'A failed secrets-init must keep the edge restart pending')

            calls.clear()
            outcomes = [0, 0, 0]
            with patch('compose_quickstart.subprocess.call', side_effect=compose), patch.object(sys, 'argv', argv):
                self.assertEqual(0, compose_quickstart.main())
            self.assertEqual([
                ['docker', 'compose', 'up', '-d', '--wait', '--wait-timeout', '180'],
                ['docker', 'compose', 'run', '--rm', '--no-deps', 'secrets-init'],
                ['docker', 'compose', 'up', '-d', '--wait', '--wait-timeout', '180',
                 '--force-recreate', '--no-deps', 'console', 'console-manager'],
            ], calls)
            self.assertFalse(marker.exists())


if __name__ == '__main__':
    unittest.main()
