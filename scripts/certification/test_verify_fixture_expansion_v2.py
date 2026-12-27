from __future__ import annotations

import copy
import importlib.util
import json
import subprocess
import tempfile
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = Path(__file__).with_name("verify-fixture-expansion-v2.py")
SPEC = importlib.util.spec_from_file_location("verify_fixture_expansion_v2", SCRIPT_PATH)
assert SPEC is not None and SPEC.loader is not None
verifier = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(verifier)

EXPANSION_PATH = REPO_ROOT / verifier.EXPANSION_RELATIVE_PATH


def _load_manifest() -> dict:
    return json.loads(EXPANSION_PATH.read_text(encoding="utf-8"))


def _restamp(manifest: dict) -> dict:
    return {
        **manifest,
        "specRevision": verifier.canonical_json_digest(manifest["spec"]),
    }


def _root_with_matrix(tmp: str, change) -> Path:
    """A repository copy holding the frozen fixture and a capability matrix that `change` edited."""
    root = Path(tmp)
    v1_path = root / verifier.V1_MANIFEST_RELATIVE_PATH
    v1_path.parent.mkdir(parents=True)
    v1_path.write_text((REPO_ROOT / verifier.V1_MANIFEST_RELATIVE_PATH).read_text(encoding="utf-8"))
    matrix = json.loads((REPO_ROOT / verifier.CAPABILITY_MATRIX_RELATIVE_PATH).read_text(encoding="utf-8"))
    for row in matrix["capabilities"]:
        change(row["maturity"])
    (root / verifier.CAPABILITY_MATRIX_RELATIVE_PATH).write_text(json.dumps(matrix))
    return root


class VerifyFixtureExpansionV2Tests(unittest.TestCase):
    def test_a_new_operation_at_a_known_maturity_is_no_drift(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _root_with_matrix(
                tmp, lambda maturity: maturity.update({level: count + 1 for level, count in maturity.items()})
            )
            self.assertEqual([], verifier.verify(_load_manifest(), root))

    def test_a_capability_with_another_maturity_is_drift(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = _root_with_matrix(tmp, lambda maturity: maturity.update(deprecated=1))
            problems = verifier.verify(_load_manifest(), root)
        self.assertTrue(any("owningCapabilityMaturity drift" in p for p in problems), problems)

    def test_repo_manifest_passes(self) -> None:
        manifest = _load_manifest()
        problems = verifier.verify(manifest, REPO_ROOT)
        self.assertEqual([], problems)
        families = {c["family"] for c in manifest["spec"]["cases"]}
        self.assertEqual(verifier.REQUIRED_FAMILIES, families)

    def test_tampered_spec_revision_fails_closed(self) -> None:
        manifest = _load_manifest()
        manifest["spec"]["cases"][0]["description"] += " drift"
        problems = verifier.verify(manifest, REPO_ROOT)
        self.assertTrue(any("specRevision drift" in p for p in problems), problems)

    def test_base_v1_revision_drift_and_unfrozen_status_fail_closed(self) -> None:
        manifest = _load_manifest()
        manifest["baseFixture"]["fixtureRevision"] = "sha256:" + "0" * 64
        problems = verifier.verify(manifest, REPO_ROOT)
        self.assertTrue(
            any("baseFixture.fixtureRevision drift" in p for p in problems), problems
        )

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            v1_path = root / verifier.V1_MANIFEST_RELATIVE_PATH
            v1_path.parent.mkdir(parents=True)
            v1 = json.loads((REPO_ROOT / verifier.V1_MANIFEST_RELATIVE_PATH).read_text())
            v1["status"] = "draft"
            v1_path.write_text(json.dumps(v1), encoding="utf-8")
            cm_path = root / verifier.CAPABILITY_MATRIX_RELATIVE_PATH
            cm_path.write_text(
                (REPO_ROOT / verifier.CAPABILITY_MATRIX_RELATIVE_PATH).read_text(),
                encoding="utf-8",
            )
            problems = verifier.verify(_load_manifest(), root)
            self.assertTrue(
                any("must remain 'frozen'" in p for p in problems), problems
            )

    def test_missing_scenario_family_fails_closed(self) -> None:
        manifest = _load_manifest()
        manifest["spec"]["scenarioFamilies"] = [
            f for f in manifest["spec"]["scenarioFamilies"] if f["id"] != "recovery"
        ]
        manifest["spec"]["cases"] = [
            c for c in manifest["spec"]["cases"] if c["family"] != "recovery"
        ]
        problems = verifier.verify(_restamp(manifest), REPO_ROOT)
        self.assertTrue(
            any("missing required scenario families" in p for p in problems), problems
        )

    def test_case_id_collision_with_v1_and_duplicates_fail_closed(self) -> None:
        v1 = json.loads((REPO_ROOT / verifier.V1_MANIFEST_RELATIVE_PATH).read_text())
        v1_id = v1["cases"][0]["id"]
        manifest = _load_manifest()
        manifest["spec"]["cases"][0]["id"] = v1_id
        manifest["spec"]["cases"].append(copy.deepcopy(manifest["spec"]["cases"][1]))
        problems = verifier.verify(_restamp(manifest), REPO_ROOT)
        self.assertTrue(any("collides with frozen v1" in p for p in problems), problems)
        self.assertTrue(any("duplicate case id" in p for p in problems), problems)

    def test_unknown_capability_and_maturity_inflation_fail_closed(self) -> None:
        manifest = _load_manifest()
        manifest["spec"]["cases"][0]["owningCapabilityKey"] = "serve.nonexistent"
        manifest["spec"]["cases"][1]["owningCapabilityMaturity"] = ["supported"]
        manifest["spec"]["cases"][2]["promotesMaturity"] = True
        problems = verifier.verify(_restamp(manifest), REPO_ROOT)
        self.assertTrue(any("unknown capability key" in p for p in problems), problems)
        self.assertTrue(
            any("owningCapabilityMaturity drift" in p for p in problems), problems
        )
        self.assertTrue(
            any("promotesMaturity must be false" in p for p in problems), problems
        )

    def test_protocol_overlap_and_ungoverned_na_reason_fail_closed(self) -> None:
        manifest = _load_manifest()
        case = manifest["spec"]["cases"][0]
        proto = case["applicableProtocols"][0]
        case["notApplicableProtocols"][proto] = "made-up-reason"
        manifest["spec"]["cases"][1]["applicableProtocols"] = []
        problems = verifier.verify(_restamp(manifest), REPO_ROOT)
        self.assertTrue(any("ungoverned N/A reason" in p for p in problems), problems)
        self.assertTrue(any("both applicable and N/A" in p for p in problems), problems)
        self.assertTrue(
            any("applicableProtocols must be non-empty" in p for p in problems), problems
        )

    def test_negative_tolerance_and_promotion_guard_fail_closed(self) -> None:
        manifest = _load_manifest()
        manifest["spec"]["cases"][0]["expectedResult"]["tolerance"]["value"] = -0.1
        manifest["spec"]["promotionGuard"]["mayPromoteDeferredCapabilities"] = True
        manifest["spec"]["promotionGuard"]["retroactivelyModifiesV1Denominator"] = True
        manifest["spec"]["promotionGuard"]["deferredCapabilities"]["copc"][
            "promotionPermittedByFixture"
        ] = True
        problems = verifier.verify(_restamp(manifest), REPO_ROOT)
        self.assertTrue(any("finite and non-negative" in p for p in problems), problems)
        self.assertTrue(
            any("mayPromoteDeferredCapabilities must be false" in p for p in problems),
            problems,
        )
        self.assertTrue(
            any(
                "retroactivelyModifiesV1Denominator must be false" in p
                for p in problems
            ),
            problems,
        )
        self.assertTrue(
            any("promotionPermittedByFixture=false" in p for p in problems), problems
        )

    def test_cli_exit_codes(self) -> None:
        ok = subprocess.run(
            ["python3", str(SCRIPT_PATH)],
            check=False,
            capture_output=True,
            text=True,
        )
        self.assertEqual(0, ok.returncode, ok.stderr)
        self.assertIn("OK", ok.stdout)

        with tempfile.TemporaryDirectory() as tmp:
            drifted = Path(tmp) / "bad.json"
            manifest = _load_manifest()
            manifest["specRevision"] = "sha256:" + "f" * 64
            drifted.write_text(json.dumps(manifest), encoding="utf-8")
            bad = subprocess.run(
                ["python3", str(SCRIPT_PATH), "--manifest", str(drifted)],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(1, bad.returncode)
            self.assertIn("specRevision drift", bad.stderr)

    def test_scene3d_facet_matrix_enforces_required_facets_and_azure_exclusion(self) -> None:
        manifest = _load_manifest()
        self.assertEqual(len(manifest["spec"]["cases"]), 49)
        matrix = manifest["spec"]["scene3dFacetMatrix"]
        matrix["storageBackends"].append("azure")
        matrix["servingFormats"].remove("unclassified")
        matrix["profilePresencePromotesMaturity"] = True
        matrix["excludedStorageBackends"]["azure"]["ownerIssue"] = "https://example.invalid/wrong"
        problems = verifier.verify(_restamp(manifest), REPO_ROOT)
        self.assertTrue(any("must not include azure" in p for p in problems), problems)
        self.assertTrue(any("servingFormats missing required facets" in p for p in problems), problems)
        self.assertTrue(any("profilePresencePromotesMaturity must be false" in p for p in problems), problems)
        self.assertTrue(any("issues/3456" in p for p in problems), problems)


if __name__ == "__main__":
    unittest.main()
