#!/usr/bin/env python3
"""Verify the CI layer execution proof TRX receipt step against eng/gp-operation-matrix.v1.json."""

from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
CI_WORKFLOW = ROOT / ".github/workflows/ci.yml"
GP_MATRIX = ROOT / "eng/gp-operation-matrix.v1.json"
LAYER_PROOF_DOC = ROOT / "tests/dotnet/Honua.Server.Tests/Features/Geoprocessing/Execution/LayerExecutionProof.md"
STEP_NAME = "Prove the layer execution cases ran, not skipped"
EXPECTED_PROOF_CLASSES = (
    "LayerSourceExecutionProofTests",
    "GeoServicesSourceExecutionProofTests",
    "LayerSinkExecutionProofTests",
)
PROOF_PATH_RE = re.compile(r"/Execution/(LayerSource|GeoServicesSource|LayerSink)ExecutionProofTests\.cs$")
PROOF_CLASS_RE = re.compile(r"\b\w+ExecutionProofTests\b")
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


def load_layer_process_ids_by_class() -> dict[str, str]:
    matrix = json.loads(GP_MATRIX.read_text(encoding="utf-8"))
    by_class: dict[str, str] = {}
    for op in matrix["operations"]:
        if op.get("status") != "proven":
            continue
        for evidence in op.get("evidence", []):
            path = str(evidence.get("path", ""))
            if PROOF_PATH_RE.search(path):
                by_class[Path(path).stem] = str(op["processId"])
    return by_class


def rewrite_operation_evidence_paths(process_id: str, new_path: str) -> dict:
    matrix = json.loads(GP_MATRIX.read_text(encoding="utf-8"))
    row = next(op for op in matrix["operations"] if op.get("processId") == process_id)
    for evidence in row.get("evidence", []):
        evidence["path"] = new_path
    return matrix


def downgrade_operation(process_id: str) -> dict:
    matrix = json.loads(GP_MATRIX.read_text(encoding="utf-8"))
    row = next(op for op in matrix["operations"] if op.get("processId") == process_id)
    row["status"] = "partially-proven"
    return matrix


def remove_operation(process_id: str) -> dict:
    matrix = json.loads(GP_MATRIX.read_text(encoding="utf-8"))
    matrix["operations"] = [op for op in matrix["operations"] if op.get("processId") != process_id]
    return matrix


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

    def test_proven_layer_row_yielding_zero_receipts_fails_step(self) -> None:
        entries = [(name.replace("_", " "), "Passed") for name in EXPECTED_SIX_TESTS]
        unmatched = "tests/dotnet/Honua.Server.Tests/Features/Geoprocessing/Execution/RenamedProofTests.cs"
        process_ids = load_layer_process_ids_by_class()
        self.assertEqual(set(EXPECTED_PROOF_CLASSES), set(process_ids))
        for process_id in process_ids.values():
            with self.subTest(process_id=process_id):
                matrix = rewrite_operation_evidence_paths(process_id, unmatched)
                result = run_receipt_step(entries, matrix_doc=matrix)
                self.assertNotEqual(0, result.returncode, f"step should fail when {process_id} yields 0 receipts")
                self.assertIn(process_id, result.stdout + result.stderr)

    def test_downgraded_layer_row_is_allowed_to_yield_zero_receipts(self) -> None:
        entries = [(name.replace("_", " "), "Passed") for name in EXPECTED_SIX_TESTS]
        geoservices_process_id = load_layer_process_ids_by_class()["GeoServicesSourceExecutionProofTests"]
        matrix = downgrade_operation(geoservices_process_id)
        result = run_receipt_step(entries, matrix_doc=matrix)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertIn("matrix cites 4 layer execution receipt(s)", result.stdout)

    def test_missing_layer_row_fails_step(self) -> None:
        entries = [(name.replace("_", " "), "Passed") for name in EXPECTED_SIX_TESTS]
        geoservices_process_id = load_layer_process_ids_by_class()["GeoServicesSourceExecutionProofTests"]
        matrix = remove_operation(geoservices_process_id)
        result = run_receipt_step(entries, matrix_doc=matrix)
        self.assertNotEqual(0, result.returncode, "step should fail when a layer row disappears from the matrix")
        self.assertIn(geoservices_process_id, result.stdout + result.stderr)

    def test_layer_execution_proof_doc_names_current_geoservices_class_and_tests(self) -> None:
        doc = LAYER_PROOF_DOC.read_text(encoding="utf-8")
        referenced_classes = set(PROOF_CLASS_RE.findall(doc))
        self.assertEqual(set(EXPECTED_PROOF_CLASSES), referenced_classes)
        self.assertIn(
            "GeoServicesSourceExecutionProofTests.GeoServicesSource_PagedFilteredFixture_PublishesEverySelectedFeatureExactlyOnce",
            doc,
        )
        self.assertIn("GeoServicesSource_WellFormedWrongFixtureOutput_FailsSemanticOracle", doc)


if __name__ == "__main__":
    unittest.main()
