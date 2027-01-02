#!/usr/bin/env python3
"""Offline unit tests for scripts/ci/generate-capability-projection.py."""
from __future__ import annotations

import importlib.util
import sys
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("generate-capability-projection.py")
spec = importlib.util.spec_from_file_location("generate_capability_projection", SCRIPT)
assert spec is not None and spec.loader is not None
mod = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = mod
spec.loader.exec_module(mod)


class CapabilityProjectionTests(unittest.TestCase):
    def test_projection_covers_all_canonical_keys_and_manifest_ids(self) -> None:
        projection = mod.build_projection()
        keys_doc = mod.load_json(mod.KEYS_PATH)
        crosswalk_doc = mod.load_json(mod.CROSSWALK_PATH)

        self.assertEqual(projection["schemaVersion"], "1.0.0")
        self.assertEqual(len(projection["capabilities"]), len(keys_doc["capabilities"]))
        self.assertEqual(len(projection["manifestProjection"]), len(crosswalk_doc["entries"]))
        self.assertEqual(
            projection["summary"]["capabilityCount"], len(projection["capabilities"])
        )
        self.assertEqual(
            projection["summary"]["manifestIdCount"], len(projection["manifestProjection"])
        )

    def test_release_maturity_and_opt_in_policy_match_registry_rules(self) -> None:
        projection = mod.build_projection()
        by_key = {cap["key"]: cap for cap in projection["capabilities"]}
        by_mid = {entry["manifestId"]: entry for entry in projection["manifestProjection"]}

        self.assertEqual(by_key["serve.geoservices-imageserver"]["releaseMaturity"], "ga")
        self.assertTrue(by_key["serve.geoservices-imageserver"]["certificationPolicy"]["required"])
        self.assertEqual(by_key["serve.geoservices-imageserver"]["certificationPolicy"]["minProvingTests"], 5)
        self.assertEqual(by_key["serve.geoservices-imageserver"]["certificationPolicy"]["minSecurityTests"], 1)

        self.assertEqual(by_key["serve.wmts"]["releaseMaturity"], "preview")
        self.assertFalse(by_key["serve.wmts"]["certificationPolicy"]["required"])
        self.assertFalse(by_mid["serve.wmts"]["optInRequired"])

        self.assertEqual(by_key["import.geoserver"]["releaseMaturity"], "preview")
        self.assertEqual(by_key["demo.showcase"]["releaseMaturity"], "experimental")
        self.assertEqual(by_key["admin.multi-tenancy"]["releaseMaturity"], "internal")

        self.assertEqual(by_mid["edit.geoservices-version-tokens"]["resolution"], "declared-gap")
        self.assertEqual(by_mid["edit.geoservices-version-tokens"]["releaseMaturity"], "planned")
        self.assertFalse(by_mid["edit.geoservices-version-tokens"]["certificationRequired"])

        self.assertFalse(by_mid["collaboration.feature-locks"]["optInRequired"])
        self.assertEqual(by_mid["collaboration.feature-locks"]["capabilityKey"], "collaboration.map-sessions")
        self.assertEqual(by_mid["collaboration.feature-locks"]["releaseMaturity"], "experimental")
        self.assertTrue(by_mid["scene.catalog"]["optInRequired"])

    def test_operation_capability_ids_are_bound_to_their_capability_keys(self) -> None:
        projection = mod.build_projection()
        by_mid = {entry["manifestId"]: entry for entry in projection["manifestProjection"]}
        by_key = {cap["key"]: cap for cap in projection["capabilities"]}

        for manifest_id in ("operations.proposals", "ops.findings", "ops.autonomy", "deploy.rollback"):
            self.assertIn(manifest_id, by_mid)
            self.assertEqual(by_mid[manifest_id]["releaseMaturity"], "ga")
        self.assertEqual(
            [binding["manifestId"] for binding in by_key["operations.proposals"]["manifestBindings"]],
            ["operations.proposals"],
        )

    def test_derive_release_maturity_prefers_most_conservative_axis(self) -> None:
        self.assertEqual(
            mod.derive_release_maturity({"key": "x"}, None, []),
            "ga",
        )
        self.assertEqual(
            mod.derive_release_maturity({"key": "x"}, "preview", [{"registryMaturity": "implemented"}]),
            "preview",
        )
        self.assertEqual(
            mod.derive_release_maturity(
                {"key": "x", "status": "preview"},
                "experimental",
                [{"registryMaturity": "implemented"}],
            ),
            "experimental",
        )

    def test_committed_projection_matches_fresh_generation(self) -> None:
        self.assertEqual(mod.main(["--check"]), 0)


if __name__ == "__main__":
    unittest.main()
