#!/usr/bin/env python3
"""Verify the CI layer execution proof TRX receipt step against eng/gp-operation-matrix.v1.json."""

from __future__ import annotations

import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
CI_WORKFLOW = ROOT / ".github/workflows/ci.yml"
GP_MATRIX = ROOT / "eng/gp-operation-matrix.v1.json"
STEP_NAME = "Prove the layer execution cases ran, not skipped"
EXPECTED_SIX_TESTS = (
    "HonuaLayerSource_RealCatalogFilterBboxAndFields_PublishesExactProjectedSelection",
    "HonuaLayerSource_AdvertisedCrsDiffersFromStorage_UsesCanonicalStoragePrecedence",
    "GeoServicesSource_PagedFilteredFixture_PublishesEverySelectedFeatureExactlyOnce",
    "GeoServicesSource_WellFormedWrongFixtureOutput_FailsSemanticOracle",
    "HonuaLayerSink_AppendThenKeyedUpsert_ReadsExactCommittedGeometryAttributesAndReceipts",
    "HonuaLayerSink_FailingRow_RollsBackKeyedUpdateAndAllInsertedRows",
)


def load_receipt_step_script() -> str:
    workflow = yaml.safe_load(CI_WORKFLOW.read_text(encoding="utf-8"))
    steps = workflow["jobs"]["runtime-proofs"]["steps"]
    for step in steps:
        if isinstance(step, dict) and step.get("name") == STEP_NAME:
            return str(step["run"])
    raise AssertionError(f"Missing step {STEP_NAME!r} in {CI_WORKFLOW}")


def build_trx(results: list[tuple[str, str]]) -> str:
    entries = "".join(
        f'<UnitTestResult testName="{name}" outcome="{outcome}" />'
        for name, outcome in results
    )
    return f'<?xml version="1.0" encoding="utf-8"?><TestRun><Results>{entries}</Results></TestRun>\n'


def run_receipt_step(
    trx_entries: list[tuple[str, str]],
    matrix_doc: dict | None = None,
) -> subprocess.CompletedProcess[str]:
    script = load_receipt_step_script()
    with tempfile.TemporaryDirectory() as tmp:
        workspace = Path(tmp)
        trx_path = workspace / "artifacts/test-results/layer-execution-proof.trx"
        trx_path.parent.mkdir(parents=True)
        trx_path.write_text(build_trx(trx_entries), encoding="utf-8")

        matrix_path = workspace / "eng/gp-operation-matrix.v1.json"
        matrix_path.parent.mkdir(parents=True)
        if matrix_doc is None:
            matrix_path.write_text(GP_MATRIX.read_text(encoding="utf-8"), encoding="utf-8")
        else:
            matrix_path.write_text(json.dumps(matrix_doc), encoding="utf-8")

        summary_path = workspace / "step-summary.md"
        env = dict(os.environ, GITHUB_STEP_SUMMARY=str(summary_path))
        return subprocess.run(
            ["bash", "-c", script],
            cwd=workspace,
            env=env,
            capture_output=True,
            text=True,
        )


class LayerExecutionProofReceiptTests(unittest.TestCase):
    def test_valid_trx_cites_all_six_proven_layer_execution_tests(self) -> None:
        entries = [(name.replace("_", " "), "Passed") for name in EXPECTED_SIX_TESTS]
        result = run_receipt_step(entries)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("matrix cites 6 layer execution receipt(s)", result.stdout)

    def test_missing_or_renamed_geoservices_proof_test_fails_step(self) -> None:
        for omitted in (
            "GeoServicesSource_PagedFilteredFixture_PublishesEverySelectedFeatureExactlyOnce",
            "GeoServicesSource_WellFormedWrongFixtureOutput_FailsSemanticOracle",
        ):
            with self.subTest(omitted=omitted):
                entries = [
                    (
                        "GeoServicesSource RenamedPlaceholder" if name == omitted else name.replace("_", " "),
                        "Passed",
                    )
                    for name in EXPECTED_SIX_TESTS
                ]
                result = run_receipt_step(entries)
                self.assertNotEqual(0, result.returncode, f"step should fail when {omitted} is missing")
                self.assertIn(omitted, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
