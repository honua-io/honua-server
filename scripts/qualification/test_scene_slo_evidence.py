"""Unit tests for the scene SLO contract and evidence recording/verification CLI."""
from __future__ import annotations

import copy
import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))

import record_scene_slo_evidence as slo

CONTRACT_PATH = ROOT / "eng/telemetry/scene-slo-scenarios.v1.json"
METRIC_CONTRACT_PATH = ROOT / "eng/telemetry/metric-name-contract.v1.json"


def _passing_observations(contract: dict, profile: str = "local", topology: str = "single_node") -> dict:
    scenarios = []
    for scenario in contract["scenarios"]:
        budgets = scenario["budgets"][profile]
        measurements = {}
        for metric_key, budget_key, operator in slo.BUDGET_RULES:
            limit = budgets[budget_key]
            if operator == "<=":
                measurements[metric_key] = 0.0 if limit == 0 else round(limit * 0.5, 6)
            else:
                measurements[metric_key] = min(1.0, round(limit + 0.05, 6)) if metric_key == "cacheHitRatio" else round(limit * 1.2, 6)
        scenarios.append({
            "id": scenario["id"],
            "corpusId": scenario["corpus"]["id"],
            "measurements": measurements,
        })

    return {
        "schema": slo.OBSERVATIONS_SCHEMA,
        "provenance": {
            "serverRevision": "a" * 40,
            "serverImageDigest": "sha256:" + "b" * 64,
            "clientRevision": "cesiumjs-1.124.0",
            "corpusDigest": "c" * 64,
            "profile": profile,
            "topology": topology,
            "startedAt": "2026-12-27T01:00:00Z",
            "endedAt": "2026-12-27T01:15:00Z",
        },
        "scenarios": scenarios,
    }


class SceneSloEvidenceTests(unittest.TestCase):
    def setUp(self) -> None:
        self.contract_bytes = CONTRACT_PATH.read_bytes()
        self.contract = json.loads(self.contract_bytes.decode("utf-8"))
        self.metric_contract = json.loads(METRIC_CONTRACT_PATH.read_text(encoding="utf-8"))

    def test_committed_contract_is_valid_and_matches_metric_contract_and_fixtures(self) -> None:
        errors = slo.validate_contract(self.contract, ROOT, self.metric_contract)
        self.assertEqual(errors, [])
        self.assertEqual(
            [s["id"] for s in self.contract["scenarios"]],
            list(slo.REQUIRED_SCENARIO_IDS),
        )

    def test_record_and_check_pass_for_local_and_s3_profiles(self) -> None:
        for profile, topology in (("local", "single_node"), ("s3", "multi_replica")):
            with self.subTest(profile=profile):
                observations = _passing_observations(self.contract, profile=profile, topology=topology)
                obs_bytes = json.dumps(observations).encode("utf-8")
                receipt, errors = slo.record_evidence((self.contract, self.contract_bytes), (observations, obs_bytes))
                self.assertEqual(errors, [])
                self.assertEqual(receipt["status"], "passed")
                self.assertEqual(receipt["summary"]["passedScenarios"], 7)
                self.assertEqual(receipt["trackingIssue"], "honua-io/honua-release#1801")
                self.assertEqual(slo.check_evidence(self.contract, self.contract_bytes, receipt), [])

    def test_missing_scenario_fails_closed(self) -> None:
        observations = _passing_observations(self.contract)
        observations["scenarios"].pop()
        receipt, errors = slo.record_evidence(
            (self.contract, self.contract_bytes), (observations, json.dumps(observations).encode("utf-8"))
        )
        self.assertEqual(receipt["status"], "failed")
        self.assertTrue(any("quantized_mesh_terrain" in err for err in errors))
        self.assertEqual(receipt["summary"]["passedScenarios"], 6)

    def test_budget_breach_fails_closed(self) -> None:
        observations = _passing_observations(self.contract, profile="s3")
        deep = next(s for s in observations["scenarios"] if s["id"] == "deep_nested_traversal")
        deep["measurements"]["readAmplificationRatio"] = 2.5
        receipt, errors = slo.record_evidence(
            (self.contract, self.contract_bytes), (observations, json.dumps(observations).encode("utf-8"))
        )
        self.assertEqual(receipt["status"], "failed")
        self.assertTrue(any("maxReadAmplificationRatio" in err for err in errors))

    def test_null_or_boolean_measurement_never_coerces_to_zero(self) -> None:
        for bad_value in (None, True, -1.0, "10"):
            with self.subTest(bad_value=bad_value):
                observations = _passing_observations(self.contract)
                observations["scenarios"][0]["measurements"]["errorRate"] = bad_value
                receipt, errors = slo.record_evidence(
                    (self.contract, self.contract_bytes), (observations, json.dumps(observations).encode("utf-8"))
                )
                self.assertEqual(receipt["status"], "failed")
                self.assertTrue(any("errorRate" in err for err in errors))

    def test_invalid_provenance_fails_closed(self) -> None:
        observations = _passing_observations(self.contract)
        observations["provenance"]["serverRevision"] = "not-a-sha"
        observations["provenance"]["endedAt"] = "2026-12-27T00:30:00Z"
        receipt, errors = slo.record_evidence(
            (self.contract, self.contract_bytes), (observations, json.dumps(observations).encode("utf-8"))
        )
        self.assertEqual(receipt["status"], "failed")
        self.assertTrue(any("serverRevision" in err for err in errors))
        self.assertTrue(any("endedAt" in err for err in errors))

    def test_tampered_receipt_verdict_is_caught_by_check(self) -> None:
        observations = _passing_observations(self.contract)
        receipt, errors = slo.record_evidence(
            (self.contract, self.contract_bytes), (observations, json.dumps(observations).encode("utf-8"))
        )
        self.assertEqual(errors, [])

        tampered = copy.deepcopy(receipt)
        tampered["scenarios"][0]["checks"]["p95LatencyMs"]["observed"] = 999999
        check_errors = slo.check_evidence(self.contract, self.contract_bytes, tampered)
        self.assertTrue(any("maxP95LatencyMs" in err for err in check_errors))

    def test_cli_end_to_end_validate_template_record_check(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            self.assertEqual(
                slo.main(["validate-contract", "--contract", str(CONTRACT_PATH), "--metric-contract", str(METRIC_CONTRACT_PATH), "--repo-root", str(ROOT)]),
                0,
            )

            template_path = tmp_path / "template.json"
            self.assertEqual(
                slo.main(["init-template", "--contract", str(CONTRACT_PATH), "--profile", "local", "--out", str(template_path)]),
                0,
            )
            # An unfilled template has null measurements and must fail closed.
            receipt_fail = tmp_path / "fail.json"
            self.assertEqual(
                slo.main(["record", "--contract", str(CONTRACT_PATH), "--observations", str(template_path), "--out", str(receipt_fail)]),
                1,
            )

            obs_path = tmp_path / "obs.json"
            obs_path.write_text(json.dumps(_passing_observations(self.contract)), encoding="utf-8")
            receipt_ok = tmp_path / "ok.json"
            self.assertEqual(
                slo.main(["record", "--contract", str(CONTRACT_PATH), "--observations", str(obs_path), "--out", str(receipt_ok)]),
                0,
            )
            self.assertEqual(
                slo.main(["check", "--contract", str(CONTRACT_PATH), "--evidence", str(receipt_ok)]),
                0,
            )


if __name__ == "__main__":
    unittest.main()
