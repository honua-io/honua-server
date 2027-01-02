"""Regression tests for failure handling in initialize-gp-output-store.sh."""
from __future__ import annotations

import os
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "scripts/operations/initialize-gp-output-store.sh"


def _write_executable(path: Path, body: str) -> None:
    path.write_text(body, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR)


class InitializeGpOutputStoreTests(unittest.TestCase):
    def _base_args(self, root: Path) -> list[str]:
        return [
            "--root-path", str(root),
            "--store-reference", "gp-outputs",
            "--persistence-class", "shared-persistent",
            "--backup-identity", "qualification-backup",
            "--backup-store-references", "gp-outputs",
            "--max-inline-artifact-bytes", "1024",
        ]

    def _run_with_fake_bin(self, root: Path, fake_bin: Path) -> subprocess.CompletedProcess[str]:
        env = {**os.environ, "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}"}
        return subprocess.run(["bash", str(SCRIPT), *self._base_args(root)], env=env, capture_output=True, text=True, timeout=10)

    def _run_with_ulimit_zero(self, root: Path, fake_bin: Path) -> subprocess.CompletedProcess[str]:
        env = {**os.environ, "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}"}
        quoted = " ".join(f"'{a}'" for a in self._base_args(root))
        cmd = ["bash", "-c", f"ulimit -f 0; exec bash '{SCRIPT}' {quoted}"]
        return subprocess.run(cmd, env=env, capture_output=True, text=True, timeout=10)

    def test_failing_sha256sum_exits_nonzero_and_leaves_no_marker(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "store"
            fake_bin = Path(tmp) / "bin"
            root.mkdir()
            fake_bin.mkdir()
            _write_executable(fake_bin / "sha256sum", "#!/bin/sh\nexit 1\n")

            proc = self._run_with_fake_bin(root, fake_bin)
            self.assertNotEqual(0, proc.returncode)
            self.assertFalse((root / ".honua-gp-store.json").exists())

    def test_malformed_sha256sum_output_exits_nonzero_and_leaves_no_marker(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "store"
            fake_bin = Path(tmp) / "bin"
            root.mkdir()
            fake_bin.mkdir()
            _write_executable(fake_bin / "sha256sum", "#!/bin/sh\necho 'not-a-digest -'\n")

            proc = self._run_with_fake_bin(root, fake_bin)
            self.assertNotEqual(0, proc.returncode)
            self.assertFalse((root / ".honua-gp-store.json").exists())

    def test_failed_marker_write_exits_nonzero_and_leaves_no_empty_marker(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "store"
            fake_bin = Path(tmp) / "bin"
            root.mkdir()
            fake_bin.mkdir()

            proc = self._run_with_ulimit_zero(root, fake_bin)
            self.assertNotEqual(0, proc.returncode)
            self.assertFalse((root / ".honua-gp-store.json").exists())

    def test_failed_marker_link_exits_nonzero_and_cleans_temp_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "store"
            fake_bin = Path(tmp) / "bin"
            root.mkdir()
            fake_bin.mkdir()
            _write_executable(fake_bin / "ln", "#!/bin/sh\necho 'operation not supported' >&2\nexit 1\n")

            proc = self._run_with_fake_bin(root, fake_bin)
            self.assertNotEqual(0, proc.returncode)
            self.assertIn("operation not supported", proc.stderr)
            self.assertNotIn("already exists", proc.stderr)
            self.assertEqual([], list(root.iterdir()))

    def test_existing_marker_is_preserved(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "store"
            fake_bin = Path(tmp) / "bin"
            root.mkdir()
            fake_bin.mkdir()
            marker = root / ".honua-gp-store.json"
            marker.write_text('{"existing":true}\n', encoding="utf-8")

            proc = self._run_with_fake_bin(root, fake_bin)
            self.assertNotEqual(0, proc.returncode)
            self.assertIn("already exists", proc.stderr)
            self.assertNotIn("Unable to link", proc.stderr)
            self.assertEqual('{"existing":true}\n', marker.read_text(encoding="utf-8"))
            self.assertEqual([marker], list(root.iterdir()))


if __name__ == "__main__":
    unittest.main()
