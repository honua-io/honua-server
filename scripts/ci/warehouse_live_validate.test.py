#!/usr/bin/env python3
"""Offline validation and CLI tests for scripts/ci/warehouse-live-evidence.py."""

from __future__ import annotations

import copy
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
SCRIPT = HERE / "warehouse-live-evidence.py"
SPEC = importlib.util.spec_from_file_location("warehouse_live_evidence_val_tests", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

COMMIT = "a" * 40
OTHER_COMMIT = "b" * 40
OBSERVED = datetime(2026, 12, 19, 12, 0, 0, tzinfo=timezone.utc)
NOW = OBSERVED + timedelta(hours=2)
RUN_URL = "https://github.com/honua-io/honua-server/actions/runs/123456"
FULL_ENV = {
    "HONUA_SNOWFLAKE_TEST_CONNECTION": "secret-snowflake-conn",
    "HONUA_REDSHIFT_TEST_CONNECTION": "secret-redshift-conn",
    "HONUA_TEST_DATABRICKS_HOST": "https://secret.cloud.databricks.com",
    "HONUA_TEST_DATABRICKS_WAREHOUSE": "secret-warehouse-id",
    "HONUA_TEST_DATABRICKS_TOKEN": "dapi-super-secret-token",
    "HONUA_TEST_DATABRICKS_TABLE": "main.default.points",
    "HONUA_SQLSERVER_TEST_CONNECTION": "secret-sqlserver-conn",
}


def make_trx(results: list[tuple[str, str, str]]) -> str:
    entries = [
        f'<UnitTestResult testName="{n}" outcome="{o}">'
        + (f"<Output><ErrorInfo><Message>{m}</Message></ErrorInfo></Output>" if m else "")
        + "</UnitTestResult>"
        for n, o, m in results
    ]
    return (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
        f"<Results>{''.join(entries)}</Results></TestRun>"
    )


def build_valid(provider: str = "redshift", overrides: dict | None = None) -> dict:
    opts = overrides or {}
    spec = MODULE.PROVIDERS[provider]
    results = [(f"Honua.Tests.{spec.live_classes[0]}.{spec.live_sentinel}", "Passed", "")]
    if opts.get("extra_results"):
        results.extend(opts["extra_results"])
    with tempfile.TemporaryDirectory() as tmp:
        trx = Path(tmp) / f"{spec.project}.trx"
        trx.write_text(make_trx(results), encoding="utf-8")
        return MODULE.build_artifact(spec, trx, {
            "commit": COMMIT, "env": FULL_ENV, "run_url": RUN_URL,
            "actual_engine": opts.get("actual_engine") or spec.expected_engine,
            "engine_version": opts.get("engine_version", "1.0.72000"),
            "region_or_sku": opts.get("region_or_sku", "us-west-2/dc2.large"),
            "fixture_revision": opts.get("fixture_revision", "fixture-rev-2026-12"),
            "auth_mode": opts.get("auth_mode", "iam"),
            "observed_at": opts.get("observed_at", OBSERVED),
            "ttl_days": opts.get("ttl_days", 7),
        })


class ValidateTests(unittest.TestCase):
    def test_rejects_stale_expired_future_and_invalid_timestamps(self):
        self.assertTrue(any("stale" in e for e in MODULE.validate_artifact(build_valid("redshift", {"observed_at": NOW - timedelta(days=8), "ttl_days": 30}), {"max_age_days": 7, "now": NOW})))
        self.assertTrue(any("expired" in e for e in MODULE.validate_artifact(build_valid("redshift", {"observed_at": NOW - timedelta(days=2), "ttl_days": 1}), {"max_age_days": 7, "now": NOW})))
        self.assertTrue(any("in the future" in e for e in MODULE.validate_artifact(build_valid("redshift", {"observed_at": NOW + timedelta(hours=1)}), {"now": NOW})))
        bad_order = build_valid()
        bad_order["expiresAt"] = bad_order["observedAt"]
        self.assertTrue(any("must be after observedAt" in e for e in MODULE.validate_artifact(bad_order, {"now": NOW})))
        naive = build_valid()
        naive["observedAt"] = "2026-12-19T12:00:00"
        self.assertTrue(any("timezone offset" in e for e in MODULE.validate_artifact(naive, {"now": NOW})))

    def test_rejects_stand_in_and_engine_mismatch(self):
        for bad_engine in ("PostGIS 3.4", "PostgreSQL 16.2", "none", "Snowflake 8.10", "mock-redshift"):
            with self.subTest(bad_engine=bad_engine):
                self.assertTrue(MODULE.validate_artifact(build_valid("redshift", {"actual_engine": bad_engine}), {"now": NOW}))
        flagged = build_valid("redshift")
        flagged["standInUsed"] = True
        self.assertTrue(any("standInUsed" in e for e in MODULE.validate_artifact(flagged, {"now": NOW})))
        contaminated = build_valid("redshift")
        contaminated["cases"].append({"name": "Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.FakeLive", "outcome": "Passed", "classification": "live"})
        contaminated["counts"]["passed"] += 1
        contaminated["counts"]["total"] += 1
        contaminated["executedLiveCases"] += 1
        self.assertTrue(any("stand-in case" in e for e in MODULE.validate_artifact(contaminated, {"now": NOW})))
        relabelled_live = build_valid("snowflake")
        relabelled_live["cases"].append({"name": "Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.Count_OnLiveSnowflakeTable_ReturnsRows", "outcome": "Failed", "classification": "stand-in"})
        relabelled_live["counts"]["standInFailed"] += 1
        self.assertTrue(any("live case" in e and "stand-in" in e for e in MODULE.validate_artifact(relabelled_live, {"now": NOW})))

    def test_rejects_incomplete_or_placeholder_metadata(self):
        for field in ("engineVersion", "regionOrSku", "fixtureRevision", "authMode"):
            for bad_value in (None, "", "   ", "unknown", "N/A", "TBD", "none"):
                with self.subTest(field=field, bad_value=bad_value):
                    art = build_valid()
                    art[field] = bad_value
                    self.assertTrue(any(field in e for e in MODULE.validate_artifact(art, {"now": NOW})))
        missing = build_valid()
        del missing["fixtureRevision"]
        self.assertTrue(any("missing required fields" in e for e in MODULE.validate_artifact(missing, {"now": NOW})))
        extra = build_valid()
        extra["unexpected"] = True
        self.assertTrue(any("unexpected fields" in e for e in MODULE.validate_artifact(extra, {"now": NOW})))

    def test_rejects_zero_execution_failed_and_mismatched_counts(self):
        zero = build_valid()
        zero["executedLiveCases"] = 0
        self.assertTrue(any("executedLiveCases is 0" in e for e in MODULE.validate_artifact(zero, {"now": NOW})))
        bool_cnt = build_valid()
        bool_cnt["executedLiveCases"] = True
        self.assertTrue(any("non-negative integer" in e for e in MODULE.validate_artifact(bool_cnt, {"now": NOW})))
        failed = build_valid("redshift", {"extra_results": [("Honua.Db.Redshift.Tests.RedshiftLiveIntegrationTests.Extra", "Failed", "")]})
        self.assertTrue(any("counts.failed is 1" in e for e in MODULE.validate_artifact(failed, {"now": NOW})))
        tampered = build_valid()
        tampered["counts"]["passed"], tampered["counts"]["total"], tampered["executedLiveCases"] = 5, 5, 5
        self.assertTrue(any("counts do not match live entries" in e for e in MODULE.validate_artifact(tampered, {"now": NOW})))
        no_sentinel = copy.deepcopy(build_valid())
        no_sentinel["cases"] = [{"name": "Honua.Db.Redshift.Tests.RedshiftLiveIntegrationTests.Other", "outcome": "Passed", "classification": "live"}]
        self.assertTrue(any("live sentinel" in e and "missing" in e for e in MODULE.validate_artifact(no_sentinel, {"now": NOW})))

    def test_rejects_mismatched_expectations_and_allows_azure_sql(self):
        art = build_valid("snowflake")
        self.assertTrue(any("expected provider" in e for e in MODULE.validate_artifact(art, {"expected_provider": "redshift", "now": NOW})))
        self.assertTrue(any("expected commit" in e for e in MODULE.validate_artifact(art, {"expected_commit": OTHER_COMMIT, "now": NOW})))
        self.assertTrue(any("expected engine" in e for e in MODULE.validate_artifact(art, {"expected_engine": "8.99", "now": NOW})))
        bad_contract = copy.deepcopy(art)
        bad_contract["contract"] = "honua.other/v1"
        self.assertTrue(any("contract" in e for e in MODULE.validate_artifact(bad_contract, {"now": NOW})))
        self.assertEqual(MODULE.validate_artifact(build_valid("sqlserver", {"actual_engine": "Azure SQL Database"}), {"now": NOW}), [])


class CliTests(unittest.TestCase):
    def _run(self, args: list[str], env: dict[str, str] | None = None) -> subprocess.CompletedProcess[str]:
        return subprocess.run([sys.executable, str(SCRIPT), *args], env=env, capture_output=True, text=True, check=False)

    def test_cli_emit_and_validate_round_trip(self):
        spec = MODULE.PROVIDERS["snowflake"]
        sentinel = f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{spec.live_sentinel}"
        with tempfile.TemporaryDirectory() as tmp:
            trx, art, summary, gh_out = Path(tmp) / "sf.trx", Path(tmp) / "out.json", Path(tmp) / "s.md", Path(tmp) / "gh.txt"
            trx.write_text(make_trx([(sentinel, "Passed", "")]), encoding="utf-8")
            res = self._run([
                "emit", "--provider", "snowflake", "--trx", str(trx), "--output", str(art), "--commit", COMMIT,
                "--run-url", RUN_URL, "--engine-version", "8.44.0", "--region-or-sku", "aws-us-east-1/STANDARD",
                "--fixture-revision", "rev-1", "--auth-mode", "key-pair", "--observed-at", "2026-12-19T12:00:00Z",
                "--summary-out", str(summary), "--github-output", str(gh_out),
            ], {**os.environ, "HONUA_SNOWFLAKE_TEST_CONNECTION": "secret-conn"})
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertIn("evidence_status=real-warehouse", gh_out.read_text(encoding="utf-8"))
            self.assertNotIn("secret-conn", art.read_text(encoding="utf-8") + summary.read_text(encoding="utf-8"))
            ok = self._run(["validate", "--artifact", str(art), "--expected-provider", "snowflake", "--expected-commit", COMMIT, "--now", "2026-12-19T14:00:00Z", "--format", "json"])
            self.assertEqual(ok.returncode, 0, ok.stderr)
            self.assertEqual(json.loads(ok.stdout), {"valid": True, "errors": []})
            stale = self._run(["validate", "--artifact", str(art), "--now", "2027-01-01T00:00:00Z", "--format", "json"])
            self.assertEqual(stale.returncode, 1)
            self.assertTrue(any("stale" in e for e in json.loads(stale.stdout)["errors"]))

    def test_cli_validate_missing_and_invalid_json(self):
        with tempfile.TemporaryDirectory() as tmp:
            res = self._run(["validate", "--artifact", str(Path(tmp) / "nope.json"), "--format", "json"])
            self.assertEqual(res.returncode, 1)
            self.assertIn("does not exist", json.loads(res.stdout)["errors"][0])
            bad = Path(tmp) / "bad.json"
            bad.write_text("{not-json", encoding="utf-8")
            res2 = self._run(["validate", "--artifact", str(bad), "--format", "json"])
            self.assertEqual(res2.returncode, 1)
            self.assertIn("not valid JSON", json.loads(res2.stdout)["errors"][0])


if __name__ == "__main__":
    unittest.main()
