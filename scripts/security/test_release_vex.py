#!/usr/bin/env python3
"""Direct negative and boundary tests for scripts/security/release_vex.py."""

import importlib.util
from pathlib import Path
import unittest

SCRIPT = Path(__file__).with_name("release_vex.py")
_SPEC = importlib.util.spec_from_file_location("release_vex_direct", SCRIPT)
rv = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(rv)

DIGEST_A = "a" * 64
DIGEST_B = "b" * 64
IMAGE_A = f"{rv.IMAGE_REPOSITORY}@sha256:{DIGEST_A}"
IMAGE_B = f"{rv.IMAGE_REPOSITORY}@sha256:{DIGEST_B}"
STATEMENT = {
    "vulnerability": "CVE-2026-12345",
    "packages": ["pkg:deb/ubuntu/libicu74@74.2-1ubuntu3.1"],
    "status": "not_affected",
    "justification": "vulnerable_code_not_present",
    "impactStatement": "The affected utility binary is never installed in this runtime image.",
    "evidence": "Package contents list only runtime shared libraries without the utility.",
    "reviewedAt": "2026-11-15",
}
SOURCE = {"schemaVersion": 1, "author": "maintainers", "statements": [STATEMENT]}


class ReleaseVexValidationTests(unittest.TestCase):
    def test_rejects_invalid_source_envelopes(self):
        bad_sources = (
            [],
            dict(SOURCE, schemaVersion=2),
            dict(SOURCE, author="   "),
            dict(SOURCE, statements={}),
            dict(SOURCE, statements=["not-an-object"]),
        )
        for bad in bad_sources:
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                rv.validate_vex_source(bad)

    def test_rejects_invalid_dates_short_explanations_empty_packages_and_duplicates(self):
        invalid_statements = (
            dict(STATEMENT, reviewedAt="2026/11/15"),
            dict(STATEMENT, reviewedAt="2026-1-5"),
            dict(STATEMENT, impactStatement=" " * 50),
            dict(STATEMENT, evidence="short explanation"),
            dict(STATEMENT, packages=[]),
        )
        for stmt in invalid_statements:
            with self.subTest(stmt=stmt), self.assertRaises(ValueError):
                rv.validate_vex_source(dict(SOURCE, statements=[stmt]))

        with self.assertRaisesRegex(ValueError, "Duplicate VEX decision"):
            rv.validate_vex_source(dict(SOURCE, statements=[STATEMENT, dict(STATEMENT)]))

    def test_accepts_ghsa_identifier(self):
        ghsa = dict(STATEMENT, vulnerability="GHSA-2345-6789-cfgh")
        self.assertEqual(len(rv.validate_vex_source(dict(SOURCE, statements=[ghsa]))), 1)


class ReleaseVexHelpersTests(unittest.TestCase):
    def test_extract_vex_purls_handles_subcomponents_fallback_and_blanks(self):
        stmt = {
            "products": [
                {"@id": "pkg:oci/ignored", "subcomponents": [{"@id": " pkg:deb/a@1 "}, {"@id": "  "}]},
                {"@id": " pkg:nuget/b@2 "},
                {"@id": ""},
            ]
        }
        self.assertEqual(rv.extract_vex_purls(stmt), ("pkg:deb/a@1", "pkg:nuget/b@2"))
        self.assertEqual(rv.extract_vex_purls({}), ())

    def test_oci_purl_validates_immutable_server_digest(self):
        self.assertEqual(
            rv.oci_purl(IMAGE_A),
            f"pkg:oci/honua-server@sha256%3A{DIGEST_A}?repository_url=ghcr.io%2Fhonua-io%2Fhonua-server",
        )
        for bad in (
            f"{rv.IMAGE_REPOSITORY}:latest",
            f"ghcr.io/honua-io/other@sha256:{DIGEST_A}",
            f"{rv.IMAGE_REPOSITORY}@sha256:{'a' * 63}",
        ):
            with self.subTest(image=bad), self.assertRaises(ValueError):
                rv.oci_purl(bad)

    def test_generate_openvex_rejects_bad_document_names_and_ignores_timestamp(self):
        for bad_name in ("", "../escape", "has space", "a/b"):
            with self.subTest(name=bad_name), self.assertRaisesRegex(ValueError, "Invalid VEX document name"):
                rv.generate_openvex(SOURCE, [IMAGE_A], "2026-11-15T00:00:00Z", bad_name)

        first = rv.generate_openvex(SOURCE, [IMAGE_A, IMAGE_B], "2026-11-15T00:00:00Z", "release-1")
        second = rv.generate_openvex(SOURCE, [IMAGE_A, IMAGE_B], "2026-11-16T00:00:00Z", "release-1")
        self.assertEqual(first["@id"], second["@id"])

    def test_generate_openvex_id_and_products_are_invariant_to_image_order(self):
        forward = rv.generate_openvex(SOURCE, [IMAGE_A, IMAGE_B], "2026-11-15T00:00:00Z", "release-1")
        reversed_order = rv.generate_openvex(SOURCE, [IMAGE_B, IMAGE_A], "2026-11-15T00:00:00Z", "release-1")
        self.assertEqual(forward["@id"], reversed_order["@id"])
        self.assertEqual(forward["statements"], reversed_order["statements"])
        product_ids = [p["@id"] for p in forward["statements"][0]["products"]]
        self.assertEqual(product_ids, [rv.oci_purl(IMAGE_A), rv.oci_purl(IMAGE_B)])

    def test_baseline_timestamp_and_document(self):
        empty = dict(SOURCE, statements=[])
        self.assertEqual(rv.baseline_timestamp(empty), rv.DEFAULT_BASELINE_TIMESTAMP)
        newer = dict(STATEMENT, vulnerability="CVE-2026-54321", reviewedAt="2026-12-01")
        multi = dict(SOURCE, statements=[STATEMENT, newer])
        self.assertEqual(rv.baseline_timestamp(multi), "2026-12-01T00:00:00Z")
        doc = rv.generate_baseline_openvex(multi)
        self.assertEqual(doc["timestamp"], "2026-12-01T00:00:00Z")
        self.assertEqual(doc["statements"][0]["products"], [{"@id": STATEMENT["packages"][0]}])


if __name__ == "__main__":
    unittest.main()
