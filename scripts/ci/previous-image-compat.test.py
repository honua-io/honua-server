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

    def test_receipt_includes_contract_schema_identifier(self):
        status, receipt = self.execute(lambda _, receipt: receipt.update(copy.deepcopy(PASSING)))
        self.assertEqual(status, 0)
        self.assertEqual(receipt.get("schema"), "honua.previous-image-compatibility/v1")

    def test_nightly_fallback_marks_baseline_and_warns(self):
        evidence = {
            **copy.deepcopy(PASSING),
            "previous": {"source": "nightly", "image": gate.NIGHTLY_IMAGE, "revision": "a" * 40},
        }
        output = io.StringIO()
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(gate, "gather_evidence", side_effect=lambda _, receipt: receipt.update(evidence)), \
                mock.patch.object(gate, "git", return_value="0" * 40), contextlib.redirect_stdout(output):
            status = gate.execute(argparse.Namespace(output=Path(directory), base_ref="HEAD^1"))
            receipt = json.loads((Path(directory) / "receipt.json").read_text())
        self.assertEqual(status, 0)
        self.assertEqual(receipt.get("baseline"), "nightly-fallback")
        self.assertIn("WARNING", output.getvalue())
        self.assertIn("released-schemas.v1.json", output.getvalue())

    def test_pull_previous_pins_tag_to_repo_digest_when_available(self):
        digest = "ghcr.io/honua-io/honua-server@sha256:" + ("1" * 64)
        built = json.dumps([{
            "Config": {"Labels": {"org.opencontainers.image.revision": "a" * 40}},
            "RepoDigests": [digest],
        }])
        with mock.patch.object(gate, "docker", return_value=built):
            resolved = gate.pull_previous({"source": "nightly", "image": gate.NIGHTLY_IMAGE, "revision": None})
        self.assertEqual(resolved["image"], digest)

    def test_pull_previous_pins_registry_port_image_to_repo_digest(self):
        digest = "localhost:5000/honua-server@sha256:" + ("2" * 64)
        built = json.dumps([{
            "Config": {"Labels": {"org.opencontainers.image.revision": "a" * 40}},
            "RepoDigests": [digest],
        }])
        with mock.patch.object(gate, "docker", return_value=built):
            resolved = gate.pull_previous({"source": "r1", "image": "localhost:5000/honua-server:v1", "revision": None})
        self.assertEqual(resolved["image"], digest)

    def test_gather_evidence_loads_the_previous_seed_before_the_candidate_migration(self):
        order, seeds = [], []
        ok = mock.Mock(stdout="", stderr="", returncode=0)
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(gate, "added_migrations", return_value=["900_New.sql"]), \
                mock.patch.object(gate, "published_releases", create=True, return_value=[]), \
                mock.patch.object(gate, "file_at", create=True, side_effect=lambda revision, path: f"{path} at {revision}"), \
                mock.patch.object(gate, "pull_previous", return_value={"source": "r1", "image": "img", "revision": "a" * 40}), \
                mock.patch.object(gate, "free_port", side_effect=[15432, 18080]), \
                mock.patch.object(gate, "docker", return_value=""), \
                mock.patch.object(gate, "run", return_value=ok), \
                mock.patch.object(gate, "start_postgis", side_effect=lambda *a: order.append("postgis")), \
                mock.patch.object(gate, "migrate_with_previous", side_effect=lambda *a: order.append("migrate-previous") or ok), \
                mock.patch.object(gate, "psql", side_effect=lambda _, sql, **k: order.append("seed") or seeds.append(sql)), \
                mock.patch.object(gate, "migrate_with_candidate", side_effect=lambda *a: order.append("migrate-candidate")), \
                mock.patch.object(gate, "journal_of", return_value=[]), \
                mock.patch.object(gate, "start_previous", side_effect=lambda *a: order.append("start-previous")), \
                mock.patch.object(gate, "wait_until_ready", return_value=True), \
                mock.patch.object(gate, "smoke", return_value=PASSING["smoke"]):
            receipt = {}
            args = argparse.Namespace(base_ref="HEAD^1", candidate_dll=Path(directory) / "Honua.Server.dll", output=Path(directory))
            gate.gather_evidence(args, receipt)
        self.assertEqual(order, ["postgis", "migrate-previous", "seed", "migrate-candidate", "start-previous"])
        self.assertEqual(seeds, [f"{gate.SEED_SQL} at {'a' * 40}"])

    def test_missing_image_and_crashed_tools_fail(self):
        for error in (gate.Incompatible("no image"), subprocess.CalledProcessError(1, "docker", stderr="denied"),
                      subprocess.TimeoutExpired("docker", 5), FileNotFoundError("docker")):
            with self.subTest(error=error):
                self.assertEqual(self.execute(mock.Mock(side_effect=error))[0], 1)

    def test_previous_image_is_the_newest_release_or_the_nightly(self):
        self.assertEqual(gate.previous_reference({"releases": []})["image"], gate.NIGHTLY_IMAGE)
        releases = [{"release": name, "serverImage": f"image@{name}", "serverRevision": name} for name in ("a", "b")]
        self.assertEqual(gate.previous_reference({"releases": releases}), {"source": "b", "image": "image@b", "revision": "b"})

    def test_published_release_missing_from_the_list_fails(self):
        entry = {"release": "2026.1-rc.3", "serverImage": "i", "serverRevision": "a" * 40}
        cases = [([], ["2026.1-rc.3"], "2026.1-rc.3"), ([], ["2026.1"], "2026.1"), ([], ["2026.1-rc.10"], "2026.1-rc.10"),
                 ([entry], ["2026.1-rc.3", "2026.1"], "2026.1"), ([entry], ["2026.1-rc.3", "2026.1.1"], "2026.1.1"),
                 ([], ["2026.1-rc.2", "2026.1-rc.1", "honua-2026.1"], None), ([entry], ["2026.1-rc.3", "2026.1-rc.2"], None)]
        for releases, published, unlisted in cases:
            released = {"upgradeFloor": {"release": "2026.1-rc.3"}, "releases": releases}
            with self.subTest(published=published), mock.patch.object(gate, "published_releases", return_value=published, create=True), \
                    mock.patch.object(gate, "added_migrations", return_value=[]), mock.patch.object(gate.json, "loads", return_value=released), \
                    mock.patch.object(gate, "pull_previous", side_effect=RuntimeError("reached the image pull")):
                expected = (gate.Incompatible, f": {unlisted}$") if unlisted else (RuntimeError, "reached the image pull")
                with self.assertRaisesRegex(*expected):
                    gate.gather_evidence(argparse.Namespace(base_ref="HEAD^1"), {})

    def test_draft_releases_are_not_published(self):
        reply = io.StringIO(json.dumps([{"tag_name": "a", "draft": False}, {"tag_name": "b", "draft": True}]))
        with mock.patch.object(gate.urllib.request, "urlopen", return_value=reply):
            self.assertEqual(gate.published_releases(), ["a"])

    def test_the_upgrade_floor_is_a_release_name(self):
        released = json.loads((gate.REPO_ROOT / gate.RELEASED_SCHEMAS).read_text(encoding="utf-8"))
        self.assertIsNotNone(gate.release_order(released["upgradeFloor"]["release"]))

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
        self.assertFalse(gate.applies(["src/Honua.Server/Program.cs", "docs/README.md", gate.SEED_SQL]))

    def test_startup_failure_reports_the_typed_refusal(self):
        self.assertIn("900_New.sql", gate.startup_failure('x "schema_reader_incompatible: refused 900_New.sql" y'))


if __name__ == "__main__":
    unittest.main()
