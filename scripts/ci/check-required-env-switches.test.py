#!/usr/bin/env python3
"""Unit tests for check-required-env-switches.py."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "scripts/ci/check-required-env-switches.py"
SPEC = importlib.util.spec_from_file_location("check_required_env_switches", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
CHECKER = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = CHECKER
SPEC.loader.exec_module(CHECKER)


def _write(path: Path, content: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content, encoding="utf-8")


def _write_allowlist(root: Path, switches: dict[str, str] | None = None) -> Path:
    path = root / "allowlist.json"
    path.write_text(
        json.dumps({"schema": CHECKER.DEFAULT_SCHEMA, "unwired_switches": switches or {}}),
        encoding="utf-8",
    )
    return path


class CheckRequiredEnvSwitchesTests(unittest.TestCase):
    def test_resolves_literals_and_consts_and_ignores_skip_reason(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _write(
                root / "tests/dotnet/Sample/SampleTests.cs",
                'class S {\n'
                '  private const string Gate = "HONUA_TEST_SAMPLE";\n'
                '  [RequiredEnvironmentVariablesFact(Gate, "1", "HONUA_SAMPLE_DSN", skipReason: "MISSING_SKIP_VAR")]\n'
                '  void T() {}\n}\n',
            )
            _write(root / ".github/workflows/ci.yml", "HONUA_TEST_SAMPLE: '1'\n")
            allow = _write_allowlist(root, {"HONUA_SAMPLE_DSN": "live endpoint"})
            ok, lines = CHECKER.check_repo(root, allow)
            self.assertTrue(ok, "\n".join(lines))
            self.assertEqual(sorted(CHECKER.discover_switches(root)), ["HONUA_SAMPLE_DSN", "HONUA_TEST_SAMPLE"])

    def test_new_unwired_switch_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _write(
                root / "tests/dotnet/Sample/SampleTests.cs",
                '[RequiredEnvironmentFact("HONUA_ORPHAN_SWITCH")]\nvoid T() {}\n',
            )
            _write(root / ".github/workflows/ci.yml", "# HONUA_ORPHAN_SWITCH: '1'\necho ok\n")
            allow = _write_allowlist(root)
            ok, lines = CHECKER.check_repo(root, allow)
            self.assertFalse(ok)
            self.assertIn("HONUA_ORPHAN_SWITCH", "\n".join(lines))

    def test_stale_allowlist_entry_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            _write(
                root / "tests/dotnet/Sample/SampleTests.cs",
                '[RequiredEnvironmentFact("HONUA_WIRED_SWITCH")]\nvoid T() {}\n',
            )
            _write(root / ".github/workflows/ci.yml", "HONUA_WIRED_SWITCH: '1'\n")
            allow = _write_allowlist(root, {"HONUA_WIRED_SWITCH": "old"})
            ok, lines = CHECKER.check_repo(root, allow)
            self.assertFalse(ok)
            self.assertIn("Stale required-env-switches", "\n".join(lines))

    def test_live_repository_passes(self) -> None:
        ok, lines = CHECKER.check_repo(ROOT, ROOT / CHECKER.DEFAULT_ALLOWLIST)
        self.assertTrue(ok, "\n".join(lines))


if __name__ == "__main__":
    unittest.main()
