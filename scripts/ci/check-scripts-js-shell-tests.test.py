#!/usr/bin/env python3
"""Unit tests for check-scripts-js-shell-tests.py."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "scripts/ci/check-scripts-js-shell-tests.py"
SPEC = importlib.util.spec_from_file_location("check_scripts_js_shell_tests", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
CHECKER = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = CHECKER
SPEC.loader.exec_module(CHECKER)


def _write(path: Path, content: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content, encoding="utf-8")


def _write_allowlist(
    root: Path,
    non_test: dict[str, str] | None = None,
    unwired: dict[str, str] | None = None,
) -> Path:
    path = root / "allowlist.json"
    path.write_text(
        json.dumps({
            "schema": CHECKER.DEFAULT_SCHEMA,
            "non_test_files": non_test or {},
            "unwired_tests": unwired or {},
        }),
        encoding="utf-8",
    )
    return path


class CheckScriptsJsShellTests(unittest.TestCase):
    def test_wired_glob_and_allowlisted_pass(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _write(root / "scripts/ci/a.test.js", "import assert from 'node:assert'; assert.ok(true);\n")
            _write(root / "scripts/qual/b.test.mjs", "expect(1).toBe(1);\n")
            _write(root / "scripts/scale/scale-test.sh", "#!/bin/sh\necho load\n")
            _write(
                root / ".github/workflows/ci.yml",
                "node --test scripts/ci/a.test.js\nnode --test scripts/qual/*.test.mjs\n",
            )
            allow = _write_allowlist(root, non_test={"scripts/scale/scale-test.sh": "harness"})
            ok, lines = CHECKER.check_repo(root, allow)
            self.assertTrue(ok, "\n".join(lines))

    def test_unreferenced_test_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _write(root / "scripts/ci/orphan.test.js", "assert.ok(1);\n")
            _write(root / "scripts/scale/orphan-test.sh", "#!/bin/sh\nexit 1\n")
            _write(root / ".github/workflows/ci.yml", "paths: ['scripts/*.sh']\n# scripts/ci/orphan.test.js\n")
            allow = _write_allowlist(root)
            ok, lines = CHECKER.check_repo(root, allow)
            self.assertFalse(ok)
            output = "\n".join(lines)
            self.assertIn("scripts/ci/orphan.test.js", output)
            self.assertIn("scripts/scale/orphan-test.sh", output)

    def test_stale_allowlist_entry_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _write(root / "scripts/ci/a.test.js", "assert.ok(1);\n")
            _write(root / ".github/workflows/ci.yml", "node --test scripts/ci/a.test.js\n")
            allow = _write_allowlist(root, unwired={"scripts/ci/a.test.js": "old"})
            ok, lines = CHECKER.check_repo(root, allow)
            self.assertFalse(ok)
            self.assertIn("Stale unwired_tests", "\n".join(lines))

    def test_test_without_assertion_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _write(root / "scripts/ci/empty.test.js", "console.log('ran');\n")
            _write(root / ".github/workflows/ci.yml", "node --test scripts/ci/empty.test.js\n")
            allow = _write_allowlist(root)
            ok, lines = CHECKER.check_repo(root, allow)
            self.assertFalse(ok)
            self.assertIn("without an obvious assertion", "\n".join(lines))

    def test_live_repository_passes(self) -> None:
        ok, lines = CHECKER.check_repo(ROOT, ROOT / CHECKER.DEFAULT_ALLOWLIST)
        self.assertTrue(ok, "\n".join(lines))


if __name__ == "__main__":
    unittest.main()
