from __future__ import annotations

import copy
import json
import subprocess
import tempfile
import unittest
from pathlib import Path

from scripts.conformance.geozarr import validate_geozarr_profile as validator


REPO_ROOT = Path(__file__).resolve().parents[3]
PROFILE_PATH = REPO_ROOT / validator.PROFILE_RELATIVE_PATH


def _load() -> dict:
    return json.loads(PROFILE_PATH.read_text(encoding="utf-8"))


def _restamp(document: dict) -> dict:
    return {
        **document,
        "profileRevision": validator.canonical_json_digest(document["profile"]),
    }


class GeoZarrProfileTests(unittest.TestCase):
    def test_repo_profile_valid(self) -> None:
        doc = _load()
        self.assertEqual([], validator.validate(doc, REPO_ROOT))
        self.assertFalse(doc["profile"]["qualificationBoundary"]["claimsConformance"])
        self.assertFalse(
            doc["profile"]["qualificationBoundary"]["includedInFrozenCngDenominator"]
        )

    def test_tampered_profile_revision_fails_closed(self) -> None:
        doc = _load()
        doc["profile"]["specification"]["ogcDocumentId"] = "99-999"
        problems = validator.validate(doc, REPO_ROOT)
        self.assertTrue(any("profileRevision drift" in p for p in problems), problems)

    def test_premature_conformance_claim_fails_closed(self) -> None:
        doc = _load()
        doc["profile"]["qualificationBoundary"]["claimsConformance"] = True
        problems = validator.validate(_restamp(doc), REPO_ROOT)
        self.assertTrue(
            any("claimsConformance cannot be true while facets are incomplete" in p for p in problems),
            problems,
        )
        for mode in ("proposed", "diagnostic"):
            all_done = _load()
            all_done["profile"]["qualificationBoundary"]["claimsConformance"] = True
            all_done["profile"]["conformanceCell"]["mode"] = mode
            for facet in all_done["profile"]["requiredFacets"]:
                facet["status"] = "implemented"
            problems_done = validator.validate(_restamp(all_done), REPO_ROOT)
            self.assertTrue(
                any(f"conformanceCell.mode is {mode!r}" in p for p in problems_done),
                problems_done,
            )

    def test_frozen_cng_denominator_mutation_fails_closed(self) -> None:
        doc = _load()
        doc["profile"]["qualificationBoundary"]["includedInFrozenCngDenominator"] = True
        problems = validator.validate(_restamp(doc), REPO_ROOT)
        self.assertTrue(
            any("includedInFrozenCngDenominator must be false" in p for p in problems),
            problems,
        )

    def test_unknown_capability_and_missing_gap_fail_closed(self) -> None:
        doc = _load()
        doc["profile"]["qualificationBoundary"]["capabilityKey"] = "raster.nope"
        doc["profile"]["requiredFacets"][0]["currentGap"] = ""
        problems = validator.validate(_restamp(doc), REPO_ROOT)
        self.assertTrue(any("unknown qualificationBoundary.capabilityKey" in p for p in problems), problems)
        self.assertTrue(any("requires currentGap" in p for p in problems), problems)

    def test_duplicate_check_and_silent_fallback_fail_closed(self) -> None:
        doc = _load()
        dup = copy.deepcopy(doc["profile"]["conformanceCell"]["checks"][0])
        dup["noSilentFallback"] = False
        doc["profile"]["conformanceCell"]["checks"].append(dup)
        doc["profile"]["conformanceCell"]["checks"] = [
            c for c in doc["profile"]["conformanceCell"]["checks"] if c["facet"] != "tile-matrix-set"
        ]
        problems = validator.validate(_restamp(doc), REPO_ROOT)
        self.assertTrue(any("duplicate conformance check id" in p for p in problems), problems)
        self.assertTrue(any("noSilentFallback must be true" in p for p in problems), problems)
        self.assertTrue(any("missing checks for facets" in p for p in problems), problems)

    def test_cli_exit_codes(self) -> None:
        script = REPO_ROOT / "scripts/conformance/geozarr/validate_geozarr_profile.py"
        ok = subprocess.run(
            ["python3", str(script)], check=False, capture_output=True, text=True
        )
        self.assertEqual(0, ok.returncode, ok.stderr)
        with tempfile.TemporaryDirectory() as tmp:
            bad_path = Path(tmp) / "bad.json"
            doc = _load()
            doc["profileRevision"] = "sha256:" + "0" * 64
            bad_path.write_text(json.dumps(doc), encoding="utf-8")
            bad = subprocess.run(
                ["python3", str(script), "--profile", str(bad_path)],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(1, bad.returncode)
            self.assertIn("profileRevision drift", bad.stderr)


if __name__ == "__main__":
    unittest.main()
