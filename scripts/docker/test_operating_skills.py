"""Ensure the quickstart carries the canonical agent files with verifiable bytes."""
import hashlib
import importlib.util
import os
import re
from pathlib import Path
import shlex
import shutil
import subprocess
import tempfile
import tarfile
import sys
import unittest

from compose_quickstart import KEY_PREFIX
from package_quickstart import ROOT, package
from quickstart_testing import QuickstartFixture

LINK_CHECK_SPEC = importlib.util.spec_from_file_location(
    'doc_links', ROOT / 'scripts/ci/check-doc-links.py')
DOC_LINKS = importlib.util.module_from_spec(LINK_CHECK_SPEC)
LINK_CHECK_SPEC.loader.exec_module(DOC_LINKS)


def skill_link_errors(skill_root, install_root=ROOT):
    _, relative_errors, _ = DOC_LINKS.check_relative_links(str(skill_root), str(install_root), set())
    references = []
    for path in skill_root.rglob('*.md'):
        for url in DOC_LINKS.RUNTIME_DOCS_URL_RE.findall(path.read_text()):
            references.append({'url': url.rstrip(DOC_LINKS.URL_TRAILING_TRIM)})
    manifest = {'references': list({entry['url']: entry for entry in references}.values())}
    _, docs_errors, _, _ = DOC_LINKS.check_manifest(
        manifest, str(ROOT), str(ROOT / 'docs'), {})
    return relative_errors + docs_errors


IMAGE = 'ghcr.io/honua-io/honua-server@sha256:' + 'a' * 64


class OperatingSkillsTests(unittest.TestCase):
    def test_package_preserves_every_skill_file_and_pins_agent_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
            destination = Path(directory)
            package(destination, dict(server=IMAGE, executor=IMAGE, worker=IMAGE), 'test')
            source_files = sorted(path for path in (ROOT / 'skills').rglob('*') if path.is_file())
            expected = {'AGENTS.md'}
            for source in source_files:
                relative = source.relative_to(ROOT)
                self.assertEqual(source.read_bytes(), (destination / relative).read_bytes())
                expected.add(relative.as_posix())
            actual = {}
            for line in (destination / 'agent-files.sha256').read_text().splitlines():
                digest, name = line.split('  ', 1)
                self.assertNotIn(name, actual)
                actual[name] = digest
                self.assertEqual(hashlib.sha256((destination / name).read_bytes()).hexdigest(), digest)
            self.assertEqual(expected, set(actual))
            self.assertEqual([], skill_link_errors(destination / 'skills', destination))
            result = subprocess.run(['sha256sum', '-c', 'agent-files.sha256'], cwd=destination,
                                    capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            changed = destination / 'skills/honua-services/SKILL.md'
            changed.write_bytes(changed.read_bytes() + b'changed\n')
            result = subprocess.run(['sha256sum', '-c', 'agent-files.sha256'], cwd=destination,
                                    capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)

    def test_documented_host_installs_preserve_all_packaged_skill_bytes(self):
        for document in ('docs/get-started/quickstart.md',
                         'docs/guides/connect/operating-skills.md',
                         'docs/guides/connect/working-with-ai-agents.md'):
            with self.subTest(document=document), tempfile.TemporaryDirectory() as directory:
                destination = Path(directory)
                package(destination, dict(server=IMAGE, executor=IMAGE, worker=IMAGE), 'test')
                commands = re.search(
                    r'```bash\n(mkdir -p \.claude/skills.*?)\n```',
                    (ROOT / document).read_text(), re.S).group(1)
                result = subprocess.run(['bash', '-eu', '-c', commands], cwd=destination,
                                        capture_output=True, text=True)
                self.assertEqual(0, result.returncode, result.stderr)
                for host in ('.claude', '.agents'):
                    installed = destination / host / 'skills'
                    sources = {path.relative_to(destination / 'skills'): path.read_bytes()
                               for path in (destination / 'skills').rglob('*') if path.is_file()}
                    copies = {path.relative_to(installed): path.read_bytes()
                              for path in installed.rglob('*') if path.is_file()}
                    self.assertEqual(sources, copies)
                    self.assertEqual([], skill_link_errors(installed, installed))

    def test_skill_relative_and_docs_links_resolve(self):
        self.assertEqual([], skill_link_errors(ROOT / 'skills'))

    def test_skill_links_reject_missing_files_and_anchors(self):
        targets = ('references/missing.md', '#missing',
                   'https://honua.io/docs/concepts/domain/missing/',
                   'https://honua.io/docs/concepts/domain/layer/#missing')
        for target in targets:
            with self.subTest(target=target), tempfile.TemporaryDirectory() as directory:
                skill_root = Path(directory)
                (skill_root / 'SKILL.md').write_text(f'# Skill\n[Reference]({target})\n')
                self.assertTrue(skill_link_errors(skill_root))

    def test_release_archive_preserves_skill_bytes_and_lock(self):
        with tempfile.TemporaryDirectory() as directory:
            destination = Path(directory) / 'quickstart'
            result = subprocess.run(
                [sys.executable, str(ROOT / 'scripts/docker/package_quickstart.py'),
                 '--server-image', IMAGE, '--executor-image', IMAGE,
                 '--worker-image', IMAGE, '--version', 'test', '--output', str(destination)],
                capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)
            with tarfile.open(destination.with_suffix('.tar.gz')) as archive:
                for path in (destination / 'skills').rglob('*'):
                    if path.is_file():
                        member = path.relative_to(destination).as_posix()
                        self.assertEqual(path.read_bytes(), archive.extractfile(member).read())
                self.assertEqual((destination / 'agent-files.sha256').read_bytes(),
                                 archive.extractfile('agent-files.sha256').read())


def skill_text(name):
    return (ROOT / 'skills' / name / 'SKILL.md').read_text()


def section(text, heading):
    return re.search(rf'^## {re.escape(heading)}\n(.*?)(?=^## |\Z)', text, re.S | re.M).group(1)


class InstallSkillTests(QuickstartFixture, unittest.TestCase):
    """Follows the install skill in a freshly extracted package, with Docker replaced by a recorder."""

    KEY_REFERENCES = {
        '<ARN of the key ring key>':
            'arn:aws:kms:us-west-2:123456789012:key/11111111-1111-4111-8111-111111111111',
        '<ARN of the saved connections key>':
            'arn:aws:kms:us-west-2:123456789012:key/22222222-2222-4222-8222-222222222222',
    }

    def setUp(self):
        super().setUp()
        self.skill = skill_text('honua-install')
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.install = self.root / 'install'
        self.docker_calls = self.root / 'docker-calls'
        self.console = self.console_bundle(self.root)
        self.package_console(self.install, self.console)

    def run_documented(self, command):
        tools = self.root / 'tools'
        tools.mkdir(exist_ok=True)
        docker = tools / 'docker'
        docker.write_text(f'#!/bin/sh\necho "$COMPOSE_PROFILES $*" >> {shlex.quote(str(self.docker_calls))}\n')
        docker.chmod(0o755)
        environment = {key: value for key, value in os.environ.items() if not key.startswith(KEY_PREFIX)}
        environment['PATH'] = f'{tools}{os.pathsep}{environment["PATH"]}'
        return subprocess.run(['bash', '-eu', '-c', command], cwd=self.install, env=environment,
                              capture_output=True, text=True)

    def documented_commands(self):
        block = re.search(r'```bash\n(.*?)```', self.skill, re.S).group(1)
        return [line.strip() for line in block.splitlines() if line.strip()]

    def write_documented_key_settings(self):
        settings = re.search(r'```dotenv\n(.*?)```', self.skill, re.S).group(1)
        for placeholder, reference in self.KEY_REFERENCES.items():
            self.assertIn(placeholder, settings)
            settings = settings.replace(placeholder, reference)
        (self.install / '.env').write_text(settings)

    def test_documented_steps_in_order_start_the_install_with_console(self):
        self.assertLess(self.skill.index('```dotenv'), self.skill.index('```bash'))
        initialize, start = self.documented_commands()
        self.assertIn('--init-only', initialize)
        without_keys = self.run_documented(initialize)
        self.assertEqual(1, without_keys.returncode)
        self.assertIn(KEY_PREFIX + 'KeyRingProvider', without_keys.stderr)

        self.write_documented_key_settings()
        for command in (initialize, start):
            result = self.run_documented(command)
            self.assertEqual(0, result.returncode, result.stderr)

        self.assertRegex(self.docker_calls.read_text(), r'^console compose up ')
        settings = (self.install / '.env').read_text()
        approvals = section(self.skill, 'Approvals')
        for setting, host in (('HONUA_CONSOLE_PORT', 'localhost'), ('HONUA_MANAGER_CONSOLE_PORT', '127.0.0.1')):
            port = re.search(rf'^{setting}=(\d+)$', settings, re.M).group(1)
            self.assertIn(f'https://{host}:{port}/console/', approvals)

    def test_listed_files_are_enough_to_restore_the_install(self):
        self.write_documented_key_settings()
        initialize, _ = self.documented_commands()
        self.assertEqual(0, self.run_documented(initialize).returncode)
        kept = re.findall(r'^- `([^`]+)`:', section(self.skill, 'Keep for a restore'), re.M)
        self.assertEqual({'.env', 'managed-keys.json', 'secrets/'}, set(kept))

        lost = self.root / 'lost'
        self.install.rename(lost)
        self.package_console(self.install, self.console)
        for name in kept:
            source, target = lost / name, self.install / name
            shutil.copytree(source, target) if source.is_dir() else shutil.copy2(source, target)

        result = self.run_documented(initialize)
        self.assertEqual(0, result.returncode, result.stderr)
        for saved in (lost / 'secrets').iterdir():
            self.assertEqual(saved.read_bytes(), (self.install / 'secrets' / saved.name).read_bytes())

    def test_restore_list_names_every_file_storage_volume_and_the_install_path(self):
        volumes = set()
        for compose in self.install.glob('compose*.yaml'):
            volumes.update(re.findall(r'^\s*- ([\w-]+):/var/lib/honua/storage$', compose.read_text(), re.M))
        self.assertEqual({'storage', 'compose-manager-storage'}, volumes)

        restore = section(self.skill, 'Keep for a restore')
        for volume in volumes:
            self.assertIn(f'`{volume}`', restore)
        self.assertIn('same absolute path', restore)


class SkillStepTests(unittest.TestCase):
    def test_wildfire_skill_names_the_source_of_each_id_before_using_it(self):
        skill = skill_text('honua-wildfire-burn-impact')
        steps = ('Features:GpuPacks:Enabled', '`honua_search_stac`', '`honua_start_process`', '`proposalId`',
                 'approve', 'honua://proposals/{proposalId}', '`executionOperationId`', 'honua://jobs/{jobId}',
                 '`honua_publish_result`')
        position = skill.index('# Wildfire')
        for step in steps:
            found = skill.find(step, position)
            self.assertNotEqual(-1, found, f'{step} is missing or comes too early')
            position = found

    def test_agent_guide_counts_and_lists_every_shipped_skill(self):
        shipped = sorted(path.parent.name for path in (ROOT / 'skills').glob('*/SKILL.md'))
        guide = section((ROOT / 'docs/guides/connect/working-with-ai-agents.md').read_text(), '7. Operating skills')
        number_words = ('zero', 'one', 'two', 'three', 'four', 'five', 'six', 'seven', 'eight', 'nine', 'ten')
        self.assertIn(f'contains {number_words[len(shipped)]} optional Agent Skills', guide)
        self.assertEqual(shipped, sorted(re.findall(r'^- `skills/([\w-]+)/SKILL\.md`:', guide, re.M)))

    def test_exports_skill_names_every_export_status(self):
        models = (ROOT / 'src/Honua.Server/Features/Admin/Exports/ExportAdminModels.cs').read_text()
        statuses = re.findall(r'public const string \w+ = "([a-z]+)";', models)
        self.assertIn('cancelled', statuses)
        polling = next(line for line in skill_text('honua-exports').splitlines() if 'Stop polling' in line)
        self.assertEqual([], [status for status in statuses if f'`{status}`' not in polling])

    def test_exports_skill_does_not_take_ready_alone_as_success(self):
        success = next(line for line in skill_text('honua-exports').splitlines() if 'succeeded only when' in line)
        for field in ('`status`', '`message`', '`currentVersion`'):
            self.assertIn(field, success.split('succeeded only when', 1)[1])


if __name__ == '__main__':
    unittest.main()
