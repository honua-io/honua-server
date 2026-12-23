#!/usr/bin/env python3
"""Exercise migration admission against diverged git histories."""

from pathlib import Path
import subprocess
import hashlib
import json
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("check-migration-numbers.py")
SERVER = "src/Honua.Server/Migrations"
POSTGRES = "src/Honua.Db/Postgres/Migrations"


class MigrationNumberTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.git("init", "-q")
        self.add(SERVER, "001_Initial.sql")
        self.base = self.commit()
        self.git("branch", "trunk")

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.root, text=True).strip()

    def add(self, directory, name, content="SELECT 1;", claim=True):
        path = self.root / directory / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content)
        pin = self.root / "eng/schema/migration-hashes" / directory / (name + ".sha256")
        pin.parent.mkdir(parents=True, exist_ok=True)
        pin.write_text(hashlib.sha256(content.encode()).hexdigest() + "\n")
        if claim:
            marker = self.root / "eng/schema/migration-numbers" / directory / (name.split("_")[0] + ".txt")
            marker.parent.mkdir(parents=True, exist_ok=True)
            marker.write_text(f"{directory}/{name}\n")
            self.set_newest(f"{directory}/{name}")

    def set_newest(self, migration):
        self.write("eng/schema/migration-numbers/newest.txt", migration + "\n")

    def commit(self):
        self.git("add", "-A")
        self.git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "-qm", "fixture")
        return self.git("rev-parse", "HEAD")

    def check(self):
        return subprocess.run(
            ["python3", str(SCRIPT), "--base", self.base, "--head", "HEAD", "--trunk", "trunk"],
            cwd=self.root, capture_output=True, text=True,
        )

    def test_unique_new_number_passes(self):
        self.add(SERVER, "002_New.sql")
        self.commit()
        self.assertEqual(self.check().returncode, 0)

    def test_missing_number_claim_fails(self):
        self.add(SERVER, "002_New.sql", claim=False)
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("002.txt", result.stdout)

    def test_number_claim_cannot_be_deleted(self):
        (self.root / "eng/schema/migration-numbers" / SERVER / "001.txt").unlink()
        self.commit()
        self.assertIn("claims are immutable", self.check().stdout)

    def test_concurrent_admitted_migrations_conflict_when_first_lands(self):
        self.add(SERVER, "002_First.sql")
        first = self.commit()
        self.assertEqual(self.check().returncode, 0)
        self.git("checkout", "-q", "--detach", self.base)
        self.add(SERVER, "002_Second.sql")
        self.commit()
        self.assertEqual(self.check().returncode, 0)
        result = subprocess.run(["git", "merge", "--no-commit", "--no-ff", first], cwd=self.root,
                                capture_output=True, text=True,
                                env={**__import__("os").environ, "GIT_COMMITTER_NAME": "Fixture", "GIT_COMMITTER_EMAIL": "fixture@example.test"})
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("002.txt", self.git("diff", "--name-only", "--diff-filter=U"))

    def test_reserved_migration_lands_on_its_own_claim(self):
        marker = self.root / "eng/schema/migration-numbers" / SERVER / "003.txt"
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text(f"{SERVER}/003_Reserved.sql\n")
        self.base = self.commit()
        self.git("branch", "-f", "trunk", self.base)
        self.add(SERVER, "003_Reserved.sql")
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_reserved_number_without_sql_reports_the_claim_and_next_free_number(self):
        marker = self.root / "eng/schema/migration-numbers" / SERVER / "003.txt"
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text(f"{SERVER}/003_Reserved.sql\n")
        self.base = self.commit()
        self.git("branch", "-f", "trunk", self.base)
        self.add(SERVER, "003_Competing.sql", claim=False)
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("003.txt", result.stdout)
        self.assertIn("already used by", result.stdout)
        self.assertIn("next free number: 004", result.stdout)
        self.assertNotIn("claims are immutable", result.stdout)

    def test_cutover_reservation_blocks_reuse_before_old_pr_lands(self):
        marker = self.root / "eng/schema/migration-numbers" / SERVER / "002.txt"
        marker.write_text(f"{SERVER}/002_AlreadyOpen.sql\n")
        self.base = self.commit()
        self.git("branch", "-f", "trunk", self.base)
        self.add(SERVER, "002_Competing.sql")
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("claims are immutable", result.stdout)

    def test_atomic_cutover_forces_old_ledger_writers_to_resolve(self):
        ledger = self.root / "eng/schema/schema-migration-hashes.v1.json"
        ledger.write_text('{"old": "hash"}\n')
        old_base = self.commit()
        ledger.unlink()
        cutover = self.commit()
        self.git("checkout", "-q", "--detach", old_base)
        ledger.write_text('{"old": "hash", "new": "hash"}\n')
        self.commit()
        result = subprocess.run(["git", "-c", "user.name=Fixture", "-c",
                                 "user.email=fixture@example.test", "merge", "--no-commit",
                                 "--no-ff", cutover], cwd=self.root, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(str(ledger.relative_to(self.root)),
                      self.git("diff", "--name-only", "--diff-filter=U"))

    def test_paired_sql_and_pin_modification_fails(self):
        self.add(SERVER, "001_Initial.sql", "SELECT 2;")
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("hash pins are immutable", result.stdout)

    def test_existing_pin_deletion_fails(self):
        (self.root / "eng/schema/migration-hashes" / SERVER / "001_Initial.sql.sha256").unlink()
        self.commit()
        self.assertIn("hash pins are immutable", self.check().stdout)

    def test_existing_pin_replaced_with_symlink_fails(self):
        self.add(SERVER, "001_Initial.sql", "SELECT 2;")
        pin = self.root / "eng/schema/migration-hashes" / SERVER / "001_Initial.sql.sha256"
        target = pin.with_name("replacement.sha256")
        target.write_text(pin.read_text())
        pin.unlink()
        pin.symlink_to(target.name)
        self.commit()
        self.assertIn("hash pins are immutable", self.check().stdout)

    def test_existing_pin_rename_fails(self):
        pin = self.root / "eng/schema/migration-hashes" / SERVER / "001_Initial.sql.sha256"
        pin.rename(pin.with_name("001_Renamed.sql.sha256"))
        self.commit()
        self.assertIn("hash pins are immutable", self.check().stdout)

    def test_newer_trunk_pins_do_not_force_stale_branch_refresh(self):
        self.git("checkout", "-q", "trunk")
        self.add(SERVER, "002_Landed.sql")
        self.commit()
        self.git("checkout", "-q", "--detach", self.base)
        self.add(SERVER, "003_Pending.sql")
        self.commit()
        self.assertEqual(self.check().returncode, 0)

    def test_modified_pin_imported_from_newer_trunk_fails(self):
        self.git("checkout", "-q", "trunk")
        self.add(SERVER, "002_Landed.sql")
        self.commit()
        self.git("checkout", "-q", "--detach", self.base)
        self.add(SERVER, "002_Landed.sql", "SELECT 2;")
        self.commit()
        self.assertIn("hash pins are immutable", self.check().stdout)

    def test_provider_migration_may_share_the_newest_server_number(self):
        self.add(POSTGRES, "001_Raster.sql")
        self.commit()
        self.assertEqual(self.check().returncode, 0)

    def test_server_migration_cannot_share_the_newest_provider_number(self):
        self.add(POSTGRES, "002_Raster.sql")
        self.land_on_trunk()
        self.add(SERVER, "002_Late.sql")
        self.commit()
        self.assertIn("002_Late.sql: must sort after src/Honua.Db/Postgres/Migrations/002_Raster.sql", self.check().stdout)

    def test_migration_below_a_landed_number_fails_in_both_directories(self):
        self.add(SERVER, "005_Landed.sql")
        self.land_on_trunk()
        for directory in (SERVER, POSTGRES):
            with self.subTest(directory=directory):
                self.git("checkout", "-q", "--detach", self.base)
                self.add(directory, "003_Late.sql")
                self.commit()
                result = self.check()
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn("003_Late.sql: must sort after src/Honua.Server/Migrations/005_Landed.sql", result.stdout)
                self.assertIn("next free number: 006", result.stdout)

    def test_suggested_number_skips_reserved_ones(self):
        self.add(SERVER, "005_Landed.sql")
        self.write(f"eng/schema/migration-numbers/{SERVER}/006.txt", f"{SERVER}/006_Reserved.sql\n")
        self.land_on_trunk()
        self.add(SERVER, "003_Late.sql")
        self.commit()
        self.assertIn("next free number: 007", self.check().stdout)

    def test_new_migration_must_become_the_newest(self):
        self.add(SERVER, "002_New.sql")
        self.set_newest(f"{SERVER}/001_Initial.sql")
        self.commit()
        self.assertIn(f"newest.txt to exactly {SERVER}/002_New.sql", self.check().stdout)

    def test_concurrent_migrations_with_different_numbers_conflict_when_one_lands(self):
        self.add(SERVER, "003_Higher.sql")
        higher = self.commit()
        self.assertEqual(self.check().returncode, 0)
        self.git("checkout", "-q", "--detach", self.base)
        self.add(SERVER, "002_Lower.sql")
        self.commit()
        self.assertEqual(self.check().returncode, 0)
        result = subprocess.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test",
                                 "merge", "--no-commit", "--no-ff", higher], cwd=self.root, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.git("diff", "--name-only", "--diff-filter=U"), "eng/schema/migration-numbers/newest.txt")

    def test_duplicate_new_numbers_fail(self):
        for name in ("002_First.sql", "002_Second.sql", "003_Third.sql"):
            self.add(SERVER, name)
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("next free number: 004", result.stdout)

    def test_newer_trunk_collision_reports_next_after_all_pending_numbers(self):
        self.git("checkout", "-q", "trunk")
        self.add(SERVER, "002_Landed.sql")
        self.commit()
        self.git("checkout", "-q", "--detach", self.base)
        self.add(SERVER, "002_Pending.sql")
        self.add(SERVER, "004_AlsoPending.sql")
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("002_Landed.sql", result.stdout)
        self.assertIn("next free number: 005", result.stdout)

    def test_same_filename_on_diverged_trunk_is_also_a_collision(self):
        self.git("checkout", "-q", "trunk")
        self.add(SERVER, "002_New.sql", "SELECT 2;")
        self.commit()
        self.git("checkout", "-q", "--detach", self.base)
        self.add(SERVER, "002_New.sql", "SELECT 3;")
        self.commit()
        result = self.check()
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("next free number: 003", result.stdout)

    def land_on_trunk(self):
        self.base = self.commit()
        self.git("branch", "-f", "trunk")
        return self.base

    def write(self, path, content):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content)

    def record_release(self, revision):
        self.write("eng/schema/released-schemas.v1.json",
                   json.dumps({"releases": [{"release": "fixture-1", "serverRevision": revision,
                                              "serverImage": "ghcr.io/honua-io/honua-server@sha256:" + "a" * 64}]}))

    def add_contract(self, marker="migration=002_AddTitle.sql"):
        self.add(SERVER, "003_DropName.sql",
                 f"-- honua:contract-completes {marker}\nALTER TABLE layers DROP COLUMN name;")
        self.commit()

    def test_contract_step_completing_a_released_expand_passes(self):
        self.add(SERVER, "002_AddTitle.sql")
        self.record_release(self.land_on_trunk())
        self.land_on_trunk()
        self.add_contract()
        result = self.check()
        self.assertEqual(result.returncode, 0, result.stdout)

    def test_contract_step_completing_an_unreleased_expand_fails(self):
        self.record_release(self.base)
        self.add(SERVER, "002_AddTitle.sql")
        self.land_on_trunk()
        self.add_contract()
        result = self.check()
        self.assertEqual(result.returncode, 1)
        self.assertIn("002_AddTitle.sql is not in any release", result.stdout)

    def test_contract_step_fails_while_nothing_is_released(self):
        self.add(SERVER, "002_AddTitle.sql")
        self.land_on_trunk()
        self.add_contract()
        self.assertEqual(self.check().returncode, 1)

    def test_pull_request_cannot_declare_its_own_expand_released(self):
        self.add(SERVER, "002_AddTitle.sql")
        self.record_release(self.commit())
        self.add_contract()
        self.assertIn("is not in any release", self.check().stdout)

    def test_malformed_release_entry_fails(self):
        for content in ("not json", "{}", '{"releases": [{}]}', json.dumps({"releases": [{"release": "x", "serverRevision": self.base, "serverImage": "latest"}]})):
            with self.subTest(content=content):
                self.git("checkout", "-q", "--detach", self.base)
                self.write("eng/schema/released-schemas.v1.json", content)
                self.commit()
                self.assertIn("released-schemas.v1.json", self.check().stdout)

    def test_bad_release_entry_on_trunk_can_be_repaired(self):
        self.record_release("0" * 40)
        self.land_on_trunk()
        self.assertIn("must name a full trunk commit", self.check().stdout)
        self.write("eng/schema/released-schemas.v1.json", '{"releases": []}')
        self.commit()
        self.assertEqual(self.check().returncode, 0)

    def test_contract_marker_must_name_one_migration(self):
        for marker in ("", "migration=", "migration=../002_AddTitle.sql"):
            with self.subTest(marker=marker):
                self.git("checkout", "-q", "--detach", self.base)
                self.add_contract(marker)
                self.assertIn("names exactly one migration", self.check().stdout)

    def test_baseline_cannot_exempt_a_new_migration(self):
        baseline = "eng/schema/expand-contract-baseline.txt"
        self.write(baseline, f"{SERVER}/001\n")
        self.land_on_trunk()
        self.assertEqual(self.check().returncode, 0)
        self.write(baseline, f"{SERVER}/001\n{SERVER}/002\n")
        self.commit()
        self.assertIn("is frozen", self.check().stdout)


if __name__ == "__main__":
    unittest.main()
