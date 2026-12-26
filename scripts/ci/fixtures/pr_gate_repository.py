"""A small git repository for the fixtures of the local pre-PR check."""
from pathlib import Path
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / 'scripts/ci'))
from pr_gate_steps import git


class RepositoryFixture:
    """Mix into a unittest.TestCase."""

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name) / 'repository'
        self.scratch = Path(temporary.name) / 'scratch'
        self.scratch.mkdir()
        git(Path(temporary.name), 'init', '-q', str(self.root))
        self.git('config', 'user.name', 'Fixture')
        self.git('config', 'user.email', 'fixture@example.invalid')
        self.write('source.cs', 'base')
        self.commit()
        self.base = self.git('rev-parse', 'HEAD')

    def git(self, *args):
        return git(self.root, *args)

    def write(self, path, text):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text)

    def commit(self):
        self.git('add', '-A')
        self.git('commit', '-qm', 'fixture')
