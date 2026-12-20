#!/usr/bin/env python3
"""Offline unit tests for scripts/ci/warehouse-live-evidence.py and its schema/workflow."""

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

import yaml

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("warehouse-live-evidence.py")
SCHEMA_PATH = Path(__file__).with_name("warehouse-live-evidence.schema.json")
WORKFLOW_PATH = ROOT / ".github/workflows/warehouse-nightly.yml"

SPEC = importlib.util.spec_from_file_location("warehouse_live_evidence", SCRIPT)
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
    """Build a minimal vstest TRX XML document from (testName, outcome, output) tuples."""
    entries = []
    for name, outcome, output in results:
        out_xml = (
            f"<Output><ErrorInfo><Message>{output}</Message></ErrorInfo></Output>"
            if output
            else ""
        )
        entries.append(
            f'<UnitTestResult testName="{name}" outcome="{outcome}">{out_xml}</UnitTestResult>'
        )
    body = "\n".join(entries)
    return (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
        f"<Results>{body}</Results>"
        "</TestRun>"
    )


def build_valid_artifact(
    provider: str = "redshift",
    *,
    actual_engine: str | None = None,
    engine_version: str = "1.0.72000",
    region_or_sku: str = "us-west-2/dc2.large",
    fixture_revision: str = "fixture-rev-2026-12",
    auth_mode: str = "iam",
    extra_results: list[tuple[str, str, str]] | None = None,
    observed_at: datetime = OBSERVED,
    ttl_days: int = 7,
) -> dict:
    spec = MODULE.PROVIDERS[provider]
    live_cls = spec.live_classes[0]
    results = [(f"Honua.Tests.{live_cls}.{spec.live_sentinel}", "Passed", "")]
    if extra_results:
        results.extend(extra_results)
    with tempfile.TemporaryDirectory() as tmp:
        trx = Path(tmp) / f"{spec.project}.trx"
        trx.write_text(make_trx(results), encoding="utf-8")
        return MODULE.build_artifact(
            spec,
            trx,
            commit=COMMIT,
            env=FULL_ENV,
            run_url=RUN_URL,
            actual_engine=actual_engine or spec.expected_engine,
            engine_version=engine_version,
            region_or_sku=region_or_sku,
            fixture_revision=fixture_revision,
            auth_mode=auth_mode,
            observed_at=observed_at,
            ttl_days=ttl_days,
        )


class SchemaConsistencyTests(unittest.TestCase):
    def test_schema_matches_script_constants(self):
        schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
        self.assertEqual(schema["properties"]["contract"]["const"], MODULE.CONTRACT)
        self.assertEqual(tuple(schema["required"]), MODULE.REQUIRED_TOP_LEVEL_FIELDS)
        self.assertEqual(set(schema["properties"]["provider"]["enum"]), set(MODULE.PROVIDERS))
        self.assertEqual(
            set(schema["properties"]["evidenceStatus"]["enum"]), MODULE.ALLOWED_STATUSES
        )
        self.assertEqual(
            tuple(schema["properties"]["counts"]["required"]), MODULE.REQUIRED_COUNT_FIELDS
        )
        self.assertEqual(
            set(schema["properties"]["cases"]["items"]["properties"]["outcome"]["enum"]),
            MODULE.ALLOWED_OUTCOMES,
        )
        self.assertEqual(
            set(schema["properties"]["cases"]["items"]["properties"]["classification"]["enum"]),
            MODULE.ALLOWED_CLASSIFICATIONS,
        )


class EmitTests(unittest.TestCase):
    def test_emit_valid_real_warehouse_for_all_providers_and_never_leaks_secrets(self):
        for provider, spec in MODULE.PROVIDERS.items():
            with self.subTest(provider=provider):
                extra = []
                if provider == "redshift":
                    extra.append(
                        (
                            "Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.Query_ReturnsRows",
                            "Passed",
                            "",
                        )
                    )
                artifact = build_valid_artifact(provider, extra_results=extra)
                self.assertEqual(artifact["contract"], MODULE.CONTRACT)
                self.assertEqual(artifact["evidenceStatus"], "real-warehouse")
                self.assertEqual(artifact["executedLiveCases"], 1)
                self.assertEqual(artifact["counts"]["passed"], 1)
                self.assertEqual(artifact["counts"]["failed"], 0)
                self.assertEqual(artifact["counts"]["skipped"], 0)
                self.assertEqual(artifact["missingCredentials"], [])
                if provider == "redshift":
                    self.assertEqual(artifact["counts"]["standInPassed"], 1)
                    self.assertEqual(artifact["counts"]["total"], 1)

                serialized = json.dumps(artifact) + MODULE.render_step_summary(artifact)
                for secret_val in FULL_ENV.values():
                    self.assertNotIn(secret_val, serialized)

                errors = MODULE.validate_artifact(
                    artifact,
                    expected_provider=provider,
                    expected_commit=COMMIT,
                    now=NOW,
                )
                self.assertEqual(errors, [])

    def test_emit_not_configured_reports_zero_live_cases_even_when_stand_in_passes(self):
        spec = MODULE.PROVIDERS["redshift"]
        trx_text = make_trx(
            [
                (
                    f"Honua.Db.Redshift.Tests.RedshiftLiveIntegrationTests.{spec.live_sentinel}",
                    "NotExecuted",
                    "missing-credential:HONUA_REDSHIFT_TEST_CONNECTION",
                ),
                (
                    "Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.Query_ReturnsRows",
                    "Passed",
                    "",
                ),
                (
                    "Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.Filter_ByBbox",
                    "Passed",
                    "",
                ),
            ]
        )
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Redshift.Tests.trx"
            trx.write_text(trx_text, encoding="utf-8")
            artifact = MODULE.build_artifact(
                spec, trx, commit=COMMIT, env={}, observed_at=OBSERVED
            )

        self.assertEqual(artifact["evidenceStatus"], "not-configured")
        self.assertEqual(artifact["actualEngine"], "none")
        self.assertEqual(artifact["executedLiveCases"], 0)
        self.assertEqual(artifact["missingCredentials"], ["HONUA_REDSHIFT_TEST_CONNECTION"])
        self.assertEqual(
            artifact["counts"],
            {
                "passed": 0,
                "failed": 0,
                "skipped": 1,
                "total": 1,
                "standInPassed": 2,
                "standInFailed": 0,
                "standInSkipped": 0,
            },
        )
        errors = MODULE.validate_artifact(artifact, now=NOW)
        self.assertTrue(any("not-configured" in e for e in errors))
        self.assertTrue(any("executedLiveCases is 0" in e for e in errors))

    def test_emit_rejects_missing_and_malformed_trx(self):
        spec = MODULE.PROVIDERS["snowflake"]
        with tempfile.TemporaryDirectory() as tmp:
            missing = Path(tmp) / "missing.trx"
            with self.assertRaisesRegex(MODULE.EvidenceError, "No TRX exists"):
                MODULE.build_artifact(spec, missing, commit=COMMIT, env={})

            broken = Path(tmp) / "broken.trx"
            broken.write_text("<TestRun><broken", encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "not parseable TRX XML"):
                MODULE.build_artifact(spec, broken, commit=COMMIT, env={})

    def test_emit_rejects_missing_or_duplicate_sentinel(self):
        spec = MODULE.PROVIDERS["snowflake"]
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Snowflake.Tests.trx"
            trx.write_text(
                make_trx([("Honua.Db.Snowflake.Tests.OtherTest", "Passed", "")]),
                encoding="utf-8",
            )
            with self.assertRaisesRegex(MODULE.EvidenceError, "was not discovered"):
                MODULE.build_artifact(spec, trx, commit=COMMIT, env=FULL_ENV)

            name = f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{spec.live_sentinel}"
            trx.write_text(
                make_trx([(name, "Passed", ""), (name, "Passed", "")]),
                encoding="utf-8",
            )
            with self.assertRaisesRegex(MODULE.EvidenceError, "matched multiple"):
                MODULE.build_artifact(spec, trx, commit=COMMIT, env=FULL_ENV)

    def test_emit_rejects_early_return_pass_without_credentials(self):
        spec = MODULE.PROVIDERS["databricks"]
        name = f"Honua.Db.Databricks.Tests.DatabricksLiveIntegrationTests.{spec.live_sentinel}"
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Databricks.Tests.trx"
            trx.write_text(make_trx([(name, "Passed", "")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "despite missing credentials"):
                MODULE.build_artifact(spec, trx, commit=COMMIT, env={})

    def test_emit_rejects_skip_without_missing_credential_marker(self):
        spec = MODULE.PROVIDERS["snowflake"]
        name = f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{spec.live_sentinel}"
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Snowflake.Tests.trx"
            trx.write_text(make_trx([(name, "NotExecuted", "some other skip reason")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "missing-credential:"):
                MODULE.build_artifact(spec, trx, commit=COMMIT, env={})

    def test_emit_rejects_configured_sentinel_not_passed(self):
        spec = MODULE.PROVIDERS["sqlserver"]
        name = f"Honua.Db.SqlServer.Tests.SqlServerFeatureStoreIntegrationTests.{spec.live_sentinel}"
        for outcome in ("NotExecuted", "Failed"):
            with self.subTest(outcome=outcome), tempfile.TemporaryDirectory() as tmp:
                trx = Path(tmp) / "Honua.SqlServer.Tests.trx"
                trx.write_text(make_trx([(name, outcome, "")]), encoding="utf-8")
                with self.assertRaisesRegex(MODULE.EvidenceError, "did not pass"):
                    MODULE.build_artifact(spec, trx, commit=COMMIT, env=FULL_ENV)

    def test_emit_rejects_bad_commit_and_ttl(self):
        spec = MODULE.PROVIDERS["snowflake"]
        name = f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{spec.live_sentinel}"
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Snowflake.Tests.trx"
            trx.write_text(make_trx([(name, "Passed", "")]), encoding="utf-8")
            with self.assertRaisesRegex(MODULE.EvidenceError, "40-character hex SHA"):
                MODULE.build_artifact(spec, trx, commit="not-a-sha", env=FULL_ENV)
            with self.assertRaisesRegex(MODULE.EvidenceError, "ttl-days must be >= 1"):
                MODULE.build_artifact(spec, trx, commit=COMMIT, env=FULL_ENV, ttl_days=0)


class ValidateTests(unittest.TestCase):
    def test_rejects_stale_and_expired_and_future_and_invalid_timestamps(self):
        stale = build_valid_artifact(observed_at=NOW - timedelta(days=8), ttl_days=30)
        errors = MODULE.validate_artifact(stale, max_age_days=7, now=NOW)
        self.assertTrue(any("stale" in e for e in errors))

        expired = build_valid_artifact(observed_at=NOW - timedelta(days=2), ttl_days=1)
        errors = MODULE.validate_artifact(expired, max_age_days=7, now=NOW)
        self.assertTrue(any("expired" in e for e in errors))

        future = build_valid_artifact(observed_at=NOW + timedelta(hours=1), ttl_days=7)
        errors = MODULE.validate_artifact(future, now=NOW)
        self.assertTrue(any("in the future" in e for e in errors))

        bad_order = build_valid_artifact()
        bad_order["expiresAt"] = bad_order["observedAt"]
        errors = MODULE.validate_artifact(bad_order, now=NOW)
        self.assertTrue(any("must be after observedAt" in e for e in errors))

        naive_ts = build_valid_artifact()
        naive_ts["observedAt"] = "2026-12-19T12:00:00"
        errors = MODULE.validate_artifact(naive_ts, now=NOW)
        self.assertTrue(any("timezone offset" in e for e in errors))

    def test_rejects_stand_in_and_engine_mismatch(self):
        for bad_engine in ("PostGIS 3.4", "PostgreSQL 16.2", "none", "Snowflake 8.10", "mock-redshift"):
            with self.subTest(bad_engine=bad_engine):
                art = build_valid_artifact("redshift", actual_engine=bad_engine)
                errors = MODULE.validate_artifact(art, now=NOW)
                self.assertTrue(errors, f"expected rejection for engine {bad_engine!r}")

        flagged = build_valid_artifact("redshift")
        flagged["standInUsed"] = True
        errors = MODULE.validate_artifact(flagged, now=NOW)
        self.assertTrue(any("standInUsed" in e for e in errors))

        contaminated = build_valid_artifact("redshift")
        contaminated["cases"].append(
            {
                "name": "Honua.Db.Redshift.Tests.RedshiftFeatureDataAccessIntegrationTests.FakeLive",
                "outcome": "Passed",
                "classification": "live",
            }
        )
        contaminated["counts"]["passed"] += 1
        contaminated["counts"]["total"] += 1
        contaminated["executedLiveCases"] += 1
        errors = MODULE.validate_artifact(contaminated, now=NOW)
        self.assertTrue(any("stand-in case" in e for e in errors))

    def test_rejects_incomplete_or_placeholder_metadata(self):
        for field in ("engineVersion", "regionOrSku", "fixtureRevision", "authMode"):
            for bad_value in (None, "", "   ", "unknown", "N/A", "TBD", "none"):
                with self.subTest(field=field, bad_value=bad_value):
                    art = build_valid_artifact()
                    art[field] = bad_value
                    errors = MODULE.validate_artifact(art, now=NOW)
                    self.assertTrue(any(field in e for e in errors))

        missing_key = build_valid_artifact()
        del missing_key["fixtureRevision"]
        errors = MODULE.validate_artifact(missing_key, now=NOW)
        self.assertTrue(any("missing required fields" in e for e in errors))

        extra_key = build_valid_artifact()
        extra_key["unexpected"] = True
        errors = MODULE.validate_artifact(extra_key, now=NOW)
        self.assertTrue(any("unexpected fields" in e for e in errors))

    def test_rejects_zero_execution_failed_and_mismatched_counts(self):
        zero_exec = build_valid_artifact()
        zero_exec["executedLiveCases"] = 0
        errors = MODULE.validate_artifact(zero_exec, now=NOW)
        self.assertTrue(any("executedLiveCases is 0" in e for e in errors))

        bool_count = build_valid_artifact()
        bool_count["executedLiveCases"] = True
        errors = MODULE.validate_artifact(bool_count, now=NOW)
        self.assertTrue(any("non-negative integer" in e for e in errors))

        failed_case = build_valid_artifact(
            extra_results=[("Honua.Db.Redshift.Tests.RedshiftLiveIntegrationTests.Extra", "Failed", "")]
        )
        errors = MODULE.validate_artifact(failed_case, now=NOW)
        self.assertTrue(any("counts.failed is 1" in e for e in errors))

        tampered = build_valid_artifact()
        tampered["counts"]["passed"] = 5
        tampered["counts"]["total"] = 5
        tampered["executedLiveCases"] = 5
        errors = MODULE.validate_artifact(tampered, now=NOW)
        self.assertTrue(any("counts do not match live entries" in e for e in errors))

        missing_sentinel = copy.deepcopy(build_valid_artifact())
        missing_sentinel["cases"] = [
            {"name": "Honua.Db.Redshift.Tests.RedshiftLiveIntegrationTests.Other", "outcome": "Passed", "classification": "live"}
        ]
        errors = MODULE.validate_artifact(missing_sentinel, now=NOW)
        self.assertTrue(any("live sentinel" in e and "missing" in e for e in errors))

    def test_rejects_mismatched_expectations_and_contract(self):
        art = build_valid_artifact("snowflake")
        self.assertTrue(
            any("expected provider" in e for e in MODULE.validate_artifact(art, expected_provider="redshift", now=NOW))
        )
        self.assertTrue(
            any("expected commit" in e for e in MODULE.validate_artifact(art, expected_commit=OTHER_COMMIT, now=NOW))
        )
        self.assertTrue(
            any("expected engine" in e for e in MODULE.validate_artifact(art, expected_engine="8.99", now=NOW))
        )
        bad_contract = copy.deepcopy(art)
        bad_contract["contract"] = "honua.other/v1"
        self.assertTrue(any("contract" in e for e in MODULE.validate_artifact(bad_contract, now=NOW)))

    def test_allows_azure_sql_for_sqlserver(self):
        art = build_valid_artifact("sqlserver", actual_engine="Azure SQL Database")
        self.assertEqual(MODULE.validate_artifact(art, now=NOW), [])


class CliTests(unittest.TestCase):
    def test_cli_emit_and_validate_round_trip(self):
        spec = MODULE.PROVIDERS["snowflake"]
        sentinel = f"Honua.Db.Snowflake.Tests.SnowflakeFeatureStoreIntegrationTests.{spec.live_sentinel}"
        with tempfile.TemporaryDirectory() as tmp:
            trx = Path(tmp) / "Honua.Snowflake.Tests.trx"
            trx.write_text(make_trx([(sentinel, "Passed", "")]), encoding="utf-8")
            artifact_path = Path(tmp) / "snowflake-live-evidence.json"
            summary_path = Path(tmp) / "summary.md"
            gh_output_path = Path(tmp) / "github_output.txt"

            env = {**os.environ, "HONUA_SNOWFLAKE_TEST_CONNECTION": "secret-conn"}
            emit_res = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "emit",
                    "--provider",
                    "snowflake",
                    "--trx",
                    str(trx),
                    "--output",
                    str(artifact_path),
                    "--commit",
                    COMMIT,
                    "--run-url",
                    RUN_URL,
                    "--engine-version",
                    "8.44.0",
                    "--region-or-sku",
                    "aws-us-east-1/STANDARD",
                    "--fixture-revision",
                    "rev-1",
                    "--auth-mode",
                    "key-pair",
                    "--observed-at",
                    "2026-12-19T12:00:00Z",
                    "--summary-out",
                    str(summary_path),
                    "--github-output",
                    str(gh_output_path),
                ],
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(emit_res.returncode, 0, emit_res.stderr)
            self.assertIn("evidence_status=real-warehouse", gh_output_path.read_text(encoding="utf-8"))
            self.assertIn("executed_live_cases=1", gh_output_path.read_text(encoding="utf-8"))
            self.assertNotIn("secret-conn", artifact_path.read_text(encoding="utf-8"))
            self.assertNotIn("secret-conn", summary_path.read_text(encoding="utf-8"))

            val_ok = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "validate",
                    "--artifact",
                    str(artifact_path),
                    "--expected-provider",
                    "snowflake",
                    "--expected-commit",
                    COMMIT,
                    "--now",
                    "2026-12-19T14:00:00Z",
                    "--format",
                    "json",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(val_ok.returncode, 0, val_ok.stderr)
            self.assertEqual(json.loads(val_ok.stdout), {"valid": True, "errors": []})

            val_stale = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "validate",
                    "--artifact",
                    str(artifact_path),
                    "--now",
                    "2027-01-01T00:00:00Z",
                    "--format",
                    "json",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(val_stale.returncode, 1)
            payload = json.loads(val_stale.stdout)
            self.assertFalse(payload["valid"])
            self.assertTrue(any("stale" in e for e in payload["errors"]))
            self.assertTrue(any("expired" in e for e in payload["errors"]))

    def test_cli_validate_missing_and_invalid_json(self):
        with tempfile.TemporaryDirectory() as tmp:
            missing = Path(tmp) / "nope.json"
            res = subprocess.run(
                [sys.executable, str(SCRIPT), "validate", "--artifact", str(missing), "--format", "json"],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 1)
            self.assertIn("does not exist", json.loads(res.stdout)["errors"][0])

            bad = Path(tmp) / "bad.json"
            bad.write_text("{not-json", encoding="utf-8")
            res2 = subprocess.run(
                [sys.executable, str(SCRIPT), "validate", "--artifact", str(bad), "--format", "json"],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res2.returncode, 1)
            self.assertIn("not valid JSON", json.loads(res2.stdout)["errors"][0])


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
        evidence_step = steps["evidence"]
        self.assertIn("scripts/ci/warehouse-live-evidence.py emit", evidence_step["run"])
        self.assertIn("scripts/ci/warehouse-live-evidence.py validate", evidence_step["run"])
        upload_step = steps["Upload warehouse test results"]
        self.assertEqual(upload_step["with"]["path"], "artifacts/test-results/")


if __name__ == "__main__":
    unittest.main()
