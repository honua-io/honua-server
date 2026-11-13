#!/usr/bin/env python3
"""SDK rollover contracts using fake hosts; no SDK installation or .NET build."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
import socket
import struct
import threading
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import textwrap
import unittest

ROOT = Path(__file__).resolve().parents[3]
ACTION = (ROOT / '.github/actions/setup-dotnet-ci/action.yml').read_text(encoding='utf-8')


def step_script(name):
    block = ACTION.split('    - name: ' + name + '\n', 1)[1].split('    - name:', 1)[0]
    script = re.search(r'      run: \|\n((?:        [^\n]*\n|\n)+)', block).group(1)
    return textwrap.dedent(script)


def job(source, name):
    return re.search(r'^  ' + re.escape(name) + r':\n(.*?)(?=^  [\w-]+:|\Z)',
                     source, re.M | re.S).group(1)


def bash_path(path):
    if os.name != 'nt':
        return str(path)
    shell = Path(shutil.which('bash'))
    cygpath = shell.parent.parent / 'usr/bin/cygpath.exe'
    return subprocess.check_output([str(cygpath), '-u', str(path)], text=True).strip()


@contextmanager
def reset_installer_server(failures):
    attempts = []
    class InstallerHandler(BaseHTTPRequestHandler):
        def do_GET(self):
            attempts.append(self.path)
            if len(attempts) <= failures:
                self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER,
                                           struct.pack('ii', 1, 0))
                self.connection.close()
                return
            payload = b'printf "%s\\n" "$*" >> "${INSTALL_CALLS}"\n'
            self.send_response(200)
            self.send_header('Content-Length', str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

        def log_message(self, *_args):
            pass

    server = ThreadingHTTPServer(('127.0.0.1', 0), InstallerHandler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield server, attempts
    finally:
        server.shutdown()
        server.server_close()
        thread.join()


def redirect_curl(root, port):
    tools = root / 'tools'
    tools.mkdir()
    curl = tools / 'curl'
    curl.write_text('#!/usr/bin/env bash\n'
                    'args=()\nfor arg in "$@"; do\n'
                    '  if [[ "$arg" == https://dot.net/v1/dotnet-install.sh ]]; then\n'
                    '    args+=("http://127.0.0.1:' + str(port) + '/installer")\n'
                    '  else args+=("$arg"); fi\ndone\n'
                    'exec "${REAL_CURL}" "${args[@]}"\n', encoding='utf-8')
    curl.chmod(0o755)
    return tools


class ManagedSdkSelectionTests(unittest.TestCase):
    def test_target_runtimes_share_private_root_and_preserve_sdk_host(self):
        for target in ('net10.0', 'net11.0'):
            with self.subTest(target=target), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                tools = root / 'tools'
                tools.mkdir()
                curl = tools / 'curl'
                curl.write_text('''#!/usr/bin/env bash
set -eu
while [[ "$1" != --output ]]; do shift; done
cat > "$2" <<'INSTALLER'
printf '%s\\n' "$*" >> "${INSTALL_CALLS}"
exit "${INSTALL_EXIT:-0}"
INSTALLER
''', encoding='utf-8')
                curl.chmod(0o755)
                calls = root / 'calls'
                environment = dict(
                    CI_ACTION_PATH=bash_path(ROOT / '.github/actions/setup-dotnet-ci'),
                    RUNNER_TEMP=root.as_posix(), DOTNET_INSTALL_DIR=(root / 'private').as_posix(),
                    HonuaTargetFramework=target, INSTALL_CALLS=bash_path(calls),
                    PATH=tools.as_posix() + os.pathsep + os.environ['PATH'])
                result = self.run_script('Install managed target runtimes', root, **environment)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(calls.read_text().splitlines(), [
                    '--runtime ' + runtime + ' --channel ' + target[3:]
                    + ' --install-dir ' + bash_path(root / 'private')
                    + ' --skip-non-versioned-files --no-path'
                    for runtime in ('dotnet', 'aspnetcore')])
                self.assertFalse(list(root.glob('honua-dotnet-install.*.sh')))
                # A failed bootstrap must stop setup instead of masking missing runtimes.
                calls.unlink()
                result = self.run_script('Install managed target runtimes', root,
                                         **environment, INSTALL_EXIT='23')
                self.assertEqual(result.returncode, 23, result.stderr)
                self.assertEqual(len(calls.read_text().splitlines()), 1)
                self.assertFalse(list(root.glob('honua-dotnet-install.*.sh')))

    def test_runtime_download_retries_connection_resets_and_fails_closed(self):
        real_curl = shutil.which('curl')
        self.assertIsNotNone(real_curl)
        for failures in (2, 4):
            with self.subTest(failures=failures), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                calls = root / 'calls'
                with reset_installer_server(failures) as (server, attempts):
                    tools = redirect_curl(root, server.server_port)
                    result = self.run_script('Install managed target runtimes', root,
                        CI_ACTION_PATH=bash_path(ROOT / '.github/actions/setup-dotnet-ci'),
                        RUNNER_TEMP=root.as_posix(), DOTNET_INSTALL_DIR=(root / 'private').as_posix(),
                        HonuaTargetFramework='net10.0', INSTALL_CALLS=bash_path(calls),
                        REAL_CURL=bash_path(real_curl), NO_PROXY='127.0.0.1', no_proxy='127.0.0.1',
                        PATH=tools.as_posix() + os.pathsep + os.environ['PATH'])
                self.assertEqual(len(attempts), min(failures + 1, 4), result.stderr)
                if failures < 4:
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(len(calls.read_text().splitlines()), 2)
                else:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertFalse(calls.exists())
                self.assertFalse(list(root.glob('honua-dotnet-install.*.sh')))

    def test_runtime_setup_precedes_sdk_identity_and_only_runs_for_consumers(self):
        block = ACTION.split('    - name: Install managed target runtimes\n', 1)[1].split('    - name:', 1)[0]
        self.assertIn("if: inputs.artifact-sdk-version != ''", block)
        self.assertLess(ACTION.index('    - name: Setup .NET\n'),
                        ACTION.index('    - name: Install managed target runtimes\n'))
        self.assertLess(ACTION.index('    - name: Install managed target runtimes\n'),
                        ACTION.index('    - name: Record actual SDK identity\n'))

    def run_script(self, name, directory, **environment):
        env = dict(os.environ, **environment)
        # Shell startup hooks must not replace the fake hosts selected by the fixture.
        env.pop('BASH_ENV', None)
        script = directory / 'sdk-command.sh'
        script.write_bytes(step_script(name).encode('utf-8'))
        # Resolve PATH explicitly on Windows instead of System32's WSL launcher.
        shell = shutil.which('bash')
        if shell is None:
            self.fail('The workflow fixtures require Bash on PATH.')
        for key in ('RUNNER_TEMP', 'GITHUB_ENV', 'GITHUB_OUTPUT', 'DOTNET_INSTALL_DIR', 'DOTNET_ROOT'):
            if key in environment:
                env[key] = bash_path(environment[key])
        return subprocess.run([shell, '-e', script.as_posix()], env=env,
                              capture_output=True, text=True, timeout=30)

    def fake_host(self, folder, version):
        folder.mkdir(parents=True, exist_ok=True)
        path = folder / 'dotnet'
        path.write_bytes(('#!/usr/bin/env bash\nprintf "%s\\n" "' + version + '"\n').encode('utf-8'))
        path.chmod(0o755)

    def test_exact_pin_uses_private_install_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            env_file = root / 'job.env'
            result = self.run_script('Select exact managed producer SDK', root,
                EXPECTED_DOTNET_SDK='10.0.401', RUNNER_TEMP=root.as_posix(), GITHUB_ENV=env_file.as_posix())
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(env_file.read_text(), 'DOTNET_INSTALL_DIR=' + bash_path(root) + '/honua-managed-sdk/10.0.401\n')
            self.assertFalse((root / 'global.json').exists())

    def test_float_or_path_cannot_be_a_producer_sdk_pin(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for value in ('10.0.x', '../foreign', '10.0.401\nINJECTED=value', ''):
                result = self.run_script('Select exact managed producer SDK', root,
                    EXPECTED_DOTNET_SDK=value, RUNNER_TEMP=root.as_posix(), GITHUB_ENV=(root / 'job.env').as_posix())
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse((root / 'job.env').exists())

    def test_newer_host_is_rejected_instead_of_spoofing_identity(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fake_host(root / 'newer-host', '10.0.402')
            output = root / 'output'
            result = self.run_script('Record actual SDK identity', root,
                EXPECTED_DOTNET_SDK='10.0.401', GITHUB_OUTPUT=output.as_posix(),
                DOTNET_INSTALL_DIR=(root / 'private-host').as_posix(), DOTNET_ROOT=(root / 'private-host').as_posix(),
                PATH=(root / 'newer-host').as_posix() + os.pathsep + os.environ['PATH'])
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse(output.exists())
            self.assertIn('differs from managed producer', result.stderr)

    def test_private_producer_host_wins_over_newer_preinstalled_sdk(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fake_host(root / 'newer-host', '10.0.402')
            self.fake_host(root / 'private-host', '10.0.401')
            output = root / 'output'
            result = self.run_script('Record actual SDK identity', root,
                EXPECTED_DOTNET_SDK='10.0.401', GITHUB_OUTPUT=output.as_posix(),
                DOTNET_INSTALL_DIR=(root / 'private-host').as_posix(), DOTNET_ROOT=(root / 'private-host').as_posix(),
                PATH=os.pathsep.join(((root / 'private-host').as_posix(),
                                     (root / 'newer-host').as_posix(), os.environ['PATH'])))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(output.read_text(), 'version=10.0.401\n')

    def test_unpinned_producer_exports_actual_selected_version(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fake_host(root / 'host', '10.0.402')
            result = self.run_script('Record actual SDK identity', root,
                EXPECTED_DOTNET_SDK='', GITHUB_OUTPUT=(root / 'output').as_posix(),
                PATH=(root / 'host').as_posix() + os.pathsep + os.environ['PATH'])
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual((root / 'output').read_text(), 'version=10.0.402\n')

    def test_inherited_bash_startup_hook_cannot_override_fixture_shell(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fake_host(root / 'host', '10.0.402')
            startup = root / 'startup.sh'
            startup.write_bytes(b'echo unexpected-startup-hook >&2\nexit 99\n')
            result = self.run_script('Record actual SDK identity', root,
                EXPECTED_DOTNET_SDK='', GITHUB_OUTPUT=(root / 'output').as_posix(),
                BASH_ENV=bash_path(startup),
                PATH=(root / 'host').as_posix() + os.pathsep + os.environ['PATH'])
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual((root / 'output').read_text(), 'version=10.0.402\n')
            self.assertNotIn('unexpected-startup-hook', result.stderr)

    def test_all_managed_consumers_use_their_actual_producer_sdk(self):
        for workflow, producer, output, consumers in (
            ('pr-gate.yml', 'pr-gate', 'managed-sdk-version', ()),
            ('pr-gate.yml', 'server-test-producer', 'managed-sdk-version', ()),
            ('ci.yml', 'build', 'managed_sdk_version', ('dotnet-foundation-family-tests', 'server-tests', 'runtime-proofs')),
        ):
            source = (ROOT / '.github/workflows' / workflow).read_text(encoding='utf-8')
            body = job(source, producer)
            self.assertIn(output + ': ${{ steps.managed-sdk.outputs.dotnet-sdk-version }}', body)
            self.assertIn('id: managed-sdk', body)
            for consumer in consumers:
                body = job(source, consumer)
                self.assertIn('artifact-sdk-version: ${{ needs.' + producer + '.outputs.' + output + ' }}', body)
                self.assertLess(body.index('artifact-sdk-version:'), body.index('mode: consume'))
        source = (ROOT / '.github/workflows/pr-gate.yml').read_text(encoding='utf-8')
        consumer = job(source, 'affected-shard')
        for label, output in (('artifact-sdk-version', 'managed-sdk-version'),
                              ('producer-attempt', 'producer-attempt')):
            self.assertIn(
                label + ": ${{ steps.consumer-plan.outputs.producer == 'server' && "
                + 'needs.server-test-producer.outputs.' + output
                + ' || needs.pr-gate.outputs.' + output + ' }}', consumer)
        self.assertLess(consumer.index('id: consumer-plan'), consumer.index('artifact-sdk-version:'))
        self.assertLess(consumer.index('artifact-sdk-version:'), consumer.index('mode: consume'))
        self.assertIn('value: ${{ steps.sdk-identity.outputs.version }}', ACTION)
        self.assertNotIn('HONUA_SERVER_TEST_ARTIFACT_DOTNET_SDK', ACTION)

    def test_same_version_from_a_foreign_host_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fake_host(root / 'foreign-host', '10.0.401')
            (root / 'private-host').mkdir()
            result = self.run_script('Record actual SDK identity', root,
                EXPECTED_DOTNET_SDK='10.0.401', GITHUB_OUTPUT=(root / 'output').as_posix(),
                DOTNET_INSTALL_DIR=(root / 'private-host').as_posix(), DOTNET_ROOT=(root / 'private-host').as_posix(),
                PATH=(root / 'foreign-host').as_posix() + os.pathsep + os.environ['PATH'])
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('host/runtime paths differ', result.stderr)
            self.assertFalse((root / 'output').exists())


if __name__ == '__main__':
    unittest.main()
