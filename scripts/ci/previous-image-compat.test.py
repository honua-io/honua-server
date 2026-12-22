#!/usr/bin/env python3
"""Offline tests for previous-image-compat.py: everything short of a completed smoke is red."""

import argparse
import contextlib
import copy
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest import mock

SCRIPT = Path(__file__).with_name("previous-image-compat.py")
SPEC = importlib.util.spec_from_file_location("previous_image_compat", SCRIPT)
gate = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(gate)

PASSING = {
    "added_migrations": ["900_New.sql"],
    "journal": ["Honua.Server.Migrations.001_Initial.sql", "Honua.Server.Migrations.900_New.sql"],
    "journal_after": ["Honua.Server.Migrations.001_Initial.sql", "Honua.Server.Migrations.900_New.sql"],
    "ready": True,
    "startup": "ready",
    "smoke": {"count_before": 3, "written": True, "count_after": 4, "read_back": 1},
}


class PreviousImageCompatTests(unittest.TestCase):
    def shortfall(self, **changes):
        evidence = copy.deepcopy(PASSING)
        for key, value in changes.items():
            target = evidence["smoke"] if key in evidence["smoke"] else evidence
            target[key] = value
        return gate.judge(evidence)

    def test_complete_smoke_passes(self):
        self.assertIsNone(self.shortfall())

    def test_every_gap_in_the_evidence_fails(self):
        gaps = [{"added_migrations": ["901_Unapplied.sql"]}, {"ready": False, "startup": "exited"},
                {"journal_after": []}, {"count_before": None}, {"count_before": 0}, {"written": False},
                {"count_after": 3}, {"count_after": None}, {"read_back": 0}, {"read_back": None}]
        for gap in gaps:
            with self.subTest(gap=gap):
                self.assertIsNotNone(self.shortfall(**gap))

    def execute(self, gather):
        with tempfile.TemporaryDirectory() as directory, mock.patch.object(gate, "gather_evidence", gather), \
                mock.patch.object(gate, "git", return_value="0" * 40), contextlib.redirect_stdout(io.StringIO()):
            status = gate.execute(argparse.Namespace(output=Path(directory), base_ref="HEAD^1"))
            return status, json.loads((Path(directory) / "receipt.json").read_text())

    def test_only_complete_evidence_exits_zero(self):
        self.assertEqual(self.execute(lambda _, receipt: receipt.update(copy.deepcopy(PASSING)))[0], 0)
        status, receipt = self.execute(lambda _, receipt: None)
        self.assertEqual((status, receipt["outcome"]), (1, "incompatible"))

    def test_missing_image_and_crashed_tools_fail(self):
        for error in (gate.Incompatible("no image"), subprocess.CalledProcessError(1, "docker", stderr="denied"),
                      subprocess.TimeoutExpired("docker", 5), FileNotFoundError("docker")):
            with self.subTest(error=error):
                self.assertEqual(self.execute(mock.Mock(side_effect=error))[0], 1)

    def test_previous_image_is_the_newest_release_or_the_nightly(self):
        self.assertEqual(gate.previous_reference({"releases": []})["image"], gate.NIGHTLY_IMAGE)
        releases = [{"release": name, "serverImage": f"image@{name}", "serverRevision": name} for name in ("a", "b")]
        self.assertEqual(gate.previous_reference({"releases": releases}), {"source": "b", "image": "image@b", "revision": "b"})

    def test_image_built_from_another_commit_fails(self):
        built = json.dumps([{"Config": {"Labels": {"org.opencontainers.image.revision": "a" * 40}}}])
        with mock.patch.object(gate, "docker", return_value=built):
            self.assertEqual(gate.pull_previous({"image": "i", "revision": None})["revision"], "a" * 40)
            with self.assertRaises(gate.Incompatible):
                gate.pull_previous({"image": "i", "revision": "b" * 40})
        with mock.patch.object(gate, "docker", return_value='[{"Config": {}}]'), self.assertRaises(gate.Incompatible):
            gate.pull_previous({"image": "i", "revision": None})

    def test_applies_to_migrations_in_both_roots(self):
        self.assertTrue(gate.applies(["src/Honua.Server/Migrations/900_New.sql"]))
        self.assertTrue(gate.applies(["src/Honua.Db/Postgres/Migrations/900_New.sql"]))
        self.assertFalse(gate.applies(["src/Honua.Server/Program.cs", "docs/README.md"]))

    def test_startup_failure_reports_the_typed_refusal(self):
        self.assertIn("900_New.sql", gate.startup_failure('x "schema_reader_incompatible: refused 900_New.sql" y'))


if __name__ == "__main__":
    unittest.main()
