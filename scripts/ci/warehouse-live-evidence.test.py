#!/usr/bin/env python3
"""Offline unit tests for scripts/ci/warehouse-live-evidence.py emitter, schema, and workflow."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("warehouse-live-evidence.py")
SCHEMA_PATH = Path(__file__).with_name("warehouse-live-attestation.schema.json")
WORKFLOW_PATH = ROOT / ".github/workflows/warehouse-nightly.yml"

SPEC = importlib.util.spec_from_file_location("warehouse_live_evidence", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

COMMIT = "a" * 40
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
    entries = []
    for name, outcome, output in results:
        out_xml = f"<Output><ErrorInfo><Message>{output}</Message></ErrorInfo></Output>" if output else ""
        entries.append(f'<UnitTestResult testName="{name}" outcome="{outcome}">{out_xml}</UnitTestResult>')
    return (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
        f"<Results>{''.join(entries)}</Results></TestRun>"
    )


def build_valid_artifact(provider: str = "redshift", overrides: dict | None = None) -> dict:
    opts = overrides or {}
    spec = MODULE.PROVIDERS[provider]
    results = [(f"Honua.Tests.{spec.live_classes[0]}.{spec.live_sentinel}", "Passed", "")]
    if opts.get("extra_results"):
        results.extend(opts["extra_results"])
    with tempfile.TemporaryDirectory() as tmp:
        trx = Path(tmp) / f"{spec.project}.trx"
        trx.write_text(make_trx(results), encoding="utf-8")
        return MODULE.build_artifact(spec, trx, {
            "commit": COMMIT,
            "env": FULL_ENV,
            "run_url": RUN_URL,
            "actual_engine": opts.get("actual_engine") or spec.expected_engine,
            "engine_version": opts.get("engine_version", "1.0.72000"),
            "region_or_sku": opts.get("region_or_sku", "us-west-2/dc2.large"),
            "fixture_revision": opts.get("fixture_revision", "fixture-rev-2026-12"),
            "auth_mode": opts.get("auth_mode", "iam"),
            "observed_at": opts.get("observed_at", OBSERVED),
            "ttl_days": opts.get("ttl_days", 7),
        })


class SchemaConsistencyTests(unittest.TestCase):
    def test_schema_matches_script_constants(self):
        schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
        self.assertEqual(schema["properties"]["contract"]["const"], MODULE.CONTRACT)
        self.assertEqual(tuple(schema["required"]), MODULE.REQUIRED_TOP_LEVEL_FIELDS)
        self.assertEqual(set(schema["properties"]["provider"]["enum"]), set(MODULE.PROVIDERS))
        self.assertEqual(set(schema["properties"]["evidenceStatus"]["enum"]), MODULE.ALLOWED_STATUSES)
        self.assertEqual(tuple(schema["properties"]["counts"]["required"]), MODULE.REQUIRED_COUNT_FIELDS)
        self.assertEqual(set(schema["properties"]["cases"]["items"]["properties"]["outcome"]["enum"]), MODULE.ALLOWED_OUTCOMES)
        self.assertEqual(
            set(schema["properties"]["cases"]["items"]["properties"]["classification"]["enum"]),
            MODULE.ALLOWED_CLASSIFICATIONS,
        )


class EmitTests(unittest.TestCase):
    def test_emit_valid_real_warehouse_for_all_providers_and_never_leaks_secrets(self):
        for provider in MODULE.PROVIDERS:
            with self.subTest(provider=provider):
                extra = [("Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.Query_ReturnsRows", "Passed", "")] if provider == "redshift" else []
                artifact = build_valid_artifact(provider, {"extra_results": extra})
                self.assertEqual(artifact["evidenceStatus"], "real-warehouse")
                self.assertEqual(artifact["executedLiveCases"], 1)
                serialized = json.dumps(artifact) + MODULE.render_step_summary(artifact)
                for secret_val in FULL_ENV.values():
                    self.assertNotIn(secret_val, serialized)
                self.assertEqual(MODULE.validate_artifact(artifact, {"expected_provider": provider, "expected_commit": COMMIT, "now": NOW}), [])

    def test_emit_not_configured_reports_zero_live_cases(self):
        spec = MODULE.PROVIDERS["redshift"]
        trx_text = make_trx([
            (f"Honua.Db.Redshift.Tests.RedshiftLiveIntegrationTests.{spec.live_sentinel}", "NotExecuted", "missing-credential:HONUA_REDSHIFT_TEST_CONNECTION"),
            ("Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.Query_ReturnsRows", "Passed", ""),
            ("Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.Filter_ByBbox", "Passed", ""),
        ])
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Redshift.Tests.trx"
            trx.write_text(trx_text, encoding="utf-8")
            artifact = MODULE.build_artifact(spec, trx, {"commit": COMMIT, "env": {}, "observed_at": OBSERVED})
        self.assertEqual(artifact["evidenceStatus"], "not-configured")
        self.assertEqual(artifact["executedLiveCases"], 0)
        self.assertEqual(artifact["counts"]["standInPassed"], 2)
        errors = MODULE.validate_artifact(artifact, {"now": NOW})
        self.assertTrue(any("not-configured" in e for e in errors))
        self.assertTrue(any("executedLiveCases is 0" in e for e in errors))

    def test_emit_rejects_missing_and_malformed_trx(self):
        spec = MODULE.PROVIDERS["snowflake"]
        with tempfile.TemporaryDirectory() as tmp:
            with self.assertRaisesRegex(MODULE.EvidenceError, "No TRX exists"):
                MODULE.build_artifact(spec, Path(tmp) / "missing.trx", {"commit": COMMIT, "env": {}})
            broken = Path(tmp) / "broken.trx"
            broken.write_text("<TestRun><broken", encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "not parseable TRX XML"):
                MODULE.build_artifact(spec, broken, {"commit": COMMIT, "env": {}})

    def test_emit_rejects_missing_or_duplicate_sentinel(self):
        spec = MODULE.PROVIDERS["snowflake"]
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Snowflake.Tests.trx"
            trx.write_text(make_trx([("Honua.Db.Snowflake.Tests.OtherTest", "Passed", "")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "was not discovered"):
                MODULE.build_artifact(spec, trx, {"commit": COMMIT, "env": FULL_ENV})
            name = f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{spec.live_sentinel}"
            trx.write_text(make_trx([(name, "Passed", ""), (name, "Passed", "")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "matched multiple"):
                MODULE.build_artifact(spec, trx, {"commit": COMMIT, "env": FULL_ENV})

    def test_emit_rejects_early_return_and_missing_marker_and_failed_sentinel(self):
        with tempfile.TemporaryDirectory() as tmp:
            db = MODULE.PROVIDERS["databricks"]
            trx = Path(tmp) / "db.trx"
            trx.write_text(make_trx([(f"Honua.Db.Databricks.Tests.DatabricksLiveIntegrationTests.{db.live_sentinel}", "Passed", "")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "despite missing credentials"):
                MODULE.build_artifact(db, trx, {"commit": COMMIT, "env": {}})
            sf = MODULE.PROVIDERS["snowflake"]
            trx.write_text(make_trx([(f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{sf.live_sentinel}", "NotExecuted", "other")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "missing-credential:"):
                MODULE.build_artifact(sf, trx, {"commit": COMMIT, "env": {}})
            ss = MODULE.PROVIDERS["sqlserver"]
            trx.write_text(make_trx([(f"Honua.Db.SqlServer.Tests.SqlServerFeatureStoreIntegrationTests.{ss.live_sentinel}", "Failed", "")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "did not pass"):
                MODULE.build_artifact(ss, trx, {"commit": COMMIT, "env": FULL_ENV})

    def test_emit_rejects_bad_commit_and_ttl(self):
        spec = MODULE.PROVIDERS["snowflake"]
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "sf.trx"
            trx.write_text(make_trx([(f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{spec.live_sentinel}", "Passed", "")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "40-character hex SHA"):
                MODULE.build_artifact(spec, trx, {"commit": "not-a-sha", "env": FULL_ENV})
            with self.assertRaisesRegex(MODULE.EvidenceError, "ttl-days must be >= 1"):
                MODULE.build_artifact(spec, trx, {"commit": COMMIT, "env": FULL_ENV, "ttl_days": 0})


class WorkflowWiringTests(unittest.TestCase):
    def test_warehouse_nightly_matches_provider_specs_and_invokes_script(self):
        workflow = yaml.load(WORKFLOW_PATH.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        job = workflow["jobs"]["warehouse"]
        includes = job["strategy"]["matrix"]["include"]
        self.assertEqual({entry["provider"] for entry in includes}, set(MODULE.PROVIDERS))
        for entry in includes:
            spec = MODULE.PROVIDERS[entry["provider"]]
            self.assertEqual(entry["project"], spec.project)
            self.assertEqual(entry["engine"], spec.expected_engine)
            self.assertEqual(entry["live_test"], spec.live_sentinel)
        steps = {step.get("id") or step.get("name"): step for step in job["steps"]}
        self.assertIn("scripts/ci/warehouse-live-evidence.py emit", steps["evidence"]["run"])
        self.assertIn("scripts/ci/warehouse-live-evidence.py validate", steps["evidence"]["run"])
        self.assertEqual(steps["Upload warehouse test results"]["with"]["path"], "artifacts/test-results/")


if __name__ == "__main__":
    unittest.main()
