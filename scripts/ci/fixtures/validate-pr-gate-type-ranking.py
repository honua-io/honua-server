#!/usr/bin/env python3
"""Regression tests for PR Gate js_typecheck lane and type-reference shard ranking (#11894)."""

from __future__ import annotations

import importlib.util
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]


def _load(name: str, rel: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / rel)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class PrGateGapTests(unittest.TestCase):
    def test_js_typecheck_lane_selects_only_js_and_shared_paths(self):
        lanes = _load("affected_ci_lanes_11894", "scripts/ci/affected-ci-lanes.py")
        self.assertTrue(lanes.select_pr_gate(["tests/js/feature-server/edits.test.ts"])["js_typecheck"])
        self.assertTrue(lanes.select_pr_gate(["tests/shared/client.ts"])["js_typecheck"])
        self.assertFalse(lanes.select_pr_gate(["src/Honua.Server/Program.cs"])["js_typecheck"])
        self.assertFalse(lanes.select_pr_gate(["docs/README.md"])["js_typecheck"])

    def test_feature_provider_binding_diff_selects_analytics_reporting_3_under_cap_6(self):
        selector = _load("compute_affected_shards_11894", "scripts/ci/compute-affected-shards.py")
        config = selector.load_config(ROOT / ".github/ci-shards.json")
        changed_files = [
            "src/Honua.Core/Core/Features/FeatureStore/Services/FeatureProviderBinding.cs",
        ]
        descriptor = {"run_all": True, "reason": "run_all", "shards": [s["name"] for s in config["shards"]]}
        type_hits = selector.count_type_reference_hits(ROOT, config, changed_files)
        self.assertIsNotNone(type_hits)
        self.assertGreater(type_hits.get("Server Features Analytics Studio Export and Reporting 3", 0), 0)

        inputs = selector.SelectionInputs(
            descriptor=descriptor,
            affected_projects=["ALL"],
            cap=6,
            test_class_hits={},
            type_reference_hits=type_hits,
        )
        result = selector.select(config, changed_files, inputs)
        self.assertIn("Server Features Analytics Studio Export and Reporting 3", result["shards"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
