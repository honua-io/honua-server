#!/usr/bin/env python3
"""Unit tests for scripts/ci/normalize-sarif-locations.py."""

from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SCRIPT_PATH = Path(__file__).with_name("normalize-sarif-locations.py")
SPEC = importlib.util.spec_from_file_location("normalize_sarif_locations", SCRIPT_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC is not None and SPEC.loader is not None
SPEC.loader.exec_module(MODULE)

FALLBACK = "eng/security/supported-images.json"


def _make_result(rule_id: str, uri: str) -> dict:
    return {
        "ruleId": rule_id,
        "locations": [{"physicalLocation": {"artifactLocation": {"uri": uri, "uriBaseId": "ROOTPATH"}}}],
    }


def _artifact_uri(result: dict) -> str:
    return result["locations"][0]["physicalLocation"]["artifactLocation"]["uri"]


class NormalizeSarifLocationsTests(unittest.TestCase):
    def test_fills_empty_artifact_uri_and_preserves_existing_uri(self) -> None:
        sarif = {"version": "2.1.0", "runs": [{"results": [_make_result("CVE-1", ""), _make_result("CVE-2", "Dockerfile")]}]}
        normalized, updated = MODULE.normalize_sarif_document(sarif, FALLBACK)
        self.assertEqual(updated, 1)
        results = normalized["runs"][0]["results"]
        self.assertEqual(_artifact_uri(results[0]), FALLBACK)
        self.assertEqual(_artifact_uri(results[1]), "Dockerfile")

    def test_adds_default_location_when_locations_missing_or_empty(self) -> None:
        sarif = {"version": "2.1.0", "runs": [{"results": [{"ruleId": "CVE-3"}, {"ruleId": "CVE-4", "locations": []}]}]}
        normalized, updated = MODULE.normalize_sarif_document(sarif, FALLBACK)
        self.assertEqual(updated, 2)
        for result in normalized["runs"][0]["results"]:
            self.assertEqual(_artifact_uri(result), FALLBACK)

    def test_file_roundtrip_updates_in_place(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            sarif_path = Path(tmp) / "sbom.sarif"
            sarif_path.write_text(
                json.dumps({"version": "2.1.0", "runs": [{"results": [{"ruleId": "CVE-1", "locations": [{}]}]}]}),
                encoding="utf-8",
            )
            updated = MODULE.normalize_sarif_file(sarif_path, FALLBACK)
            self.assertEqual(updated, 1)
            reloaded = json.loads(sarif_path.read_text(encoding="utf-8"))
            self.assertEqual(_artifact_uri(reloaded["runs"][0]["results"][0]), FALLBACK)

    def test_rejects_blank_fallback_uri(self) -> None:
        with self.assertRaises(ValueError):
            MODULE.normalize_sarif_document({"runs": []}, "   ")


if __name__ == "__main__":
    unittest.main()
