#!/usr/bin/env python3
"""Unit tests for check-vendored-contracts.py."""
from __future__ import annotations

import datetime as dt
import hashlib
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("check-vendored-contracts.py")
SPEC = importlib.util.spec_from_file_location("check_vendored_contracts", SCRIPT)
assert SPEC and SPEC.loader
MOD = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MOD
SPEC.loader.exec_module(MOD)

SAMPLE_SHA = "a" * 40


def digest(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def write_fixture(root: Path, *, pinned_at: str = "2026-12-20", max_age: int = 90) -> Path:
    contract = root / "contracts/sample.json"
    contract.parent.mkdir(parents=True, exist_ok=True)
    contract.write_text('{"ok":true}\n', encoding="utf-8")
    manifest = root / "manifest.json"
    manifest.write_text(json.dumps({
        "schema": MOD.SCHEMA,
        "groups": [{
            "id": "sample",
            "producerRepository": "honua-io/example",
            "sourceSha": SAMPLE_SHA,
            "pinnedAt": pinned_at,
            "maxAgeDays": max_age,
            "trackedRoots": ["contracts"],
            "files": [{"path": "contracts/sample.json", "owner": "producer", "sha256": digest('{"ok":true}\n')}],
        }],
    }), encoding="utf-8")
    return manifest


class CheckVendoredContractsTests(unittest.TestCase):
    def test_clean_manifest_passes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            manifest = write_fixture(root)
            result = MOD.verify_with_staleness(root, manifest, dt.date(2026, 12, 22))
            self.assertEqual(result, (1, 1, []))

    def test_single_byte_tamper_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            manifest = write_fixture(root)
            (root / "contracts/sample.json").write_text('{"ok":false}\n', encoding="utf-8")
            _, _, errors = MOD.verify_checksums(root, manifest, dt.date(2026, 12, 22))
            self.assertTrue(any("checksum drift" in e for e in errors), errors)

    def test_missing_file_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            manifest = write_fixture(root)
            (root / "contracts/sample.json").unlink()
            _, _, errors = MOD.verify_checksums(root, manifest, dt.date(2026, 12, 22))
            self.assertTrue(any("missing file" in e for e in errors), errors)

    def test_unmanifested_file_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            manifest = write_fixture(root)
            (root / "contracts/extra.json").write_text("{}\n", encoding="utf-8")
            _, _, errors = MOD.verify_checksums(root, manifest, dt.date(2026, 12, 22))
            self.assertTrue(any("unmanifested file" in e for e in errors), errors)

    def test_path_traversal_and_absolute_paths_rejected(self) -> None:
        for bad in ("../escape.json", "/etc/passwd", "contracts\\sample.json", "contracts/../contracts/sample.json"):
            with self.assertRaises(ValueError, msg=bad):
                MOD.parse_safe_relpath(bad, "test")

    def test_future_and_stale_dates_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            future = write_fixture(root, pinned_at="2027-01-01")
            _, _, errors = MOD.verify_checksums(root, future, dt.date(2026, 12, 22))
            self.assertTrue(any("in the future" in e for e in errors), errors)
            stale = write_fixture(root, pinned_at="2026-01-01", max_age=30)
            _, _, errors = MOD.verify_with_staleness(root, stale, dt.date(2026, 12, 22))
            self.assertTrue(any("exceeds maxAgeDays" in e for e in errors), errors)

    def test_malformed_or_missing_manifest_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            with self.assertRaises(ValueError):
                MOD.verify_checksums(root, root / "missing.json")
            bad = root / "bad.json"
            bad.write_text('{"schema":"wrong","groups":[]}', encoding="utf-8")
            with self.assertRaises(ValueError):
                MOD.verify_checksums(root, bad)

    def test_real_repository_manifest_passes(self) -> None:
        self.assertEqual(MOD.main([]), 0)


if __name__ == "__main__":
    unittest.main(verbosity=2)
