import datetime as dt
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location(
    "generate_capability_matrix", ROOT / "scripts/ci/generate-capability-matrix.py"
)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader
SPEC.loader.exec_module(MODULE)



def cell(lane: str, protocol: str, run_date: str, state: str = "proven", cases: list[str] | None = None) -> dict:
    document = {"clientLane": lane, "protocols": [protocol], "runDate": run_date, "state": state}
    if cases:
        document["cases"] = cases
    return document


class InteropEvidenceFreshnessTests(unittest.TestCase):
    def load(self, as_of: str, cells: list[dict]):
        with tempfile.TemporaryDirectory() as raw:
            path = Path(raw) / "compatibility-matrix.v1.json"
            rows = [{"cells": {str(index): document}} for index, document in enumerate(cells)]
            path.write_text(json.dumps({"asOf": as_of, "rows": rows}), encoding="utf-8")
            return MODULE.load_interop_evidence(path)

    def test_missing_matrix_leaves_every_pair_unknown(self):
        cells, anchor = MODULE.load_interop_evidence(Path("/nonexistent/compatibility-matrix.v1.json"))
        self.assertEqual(({}, None), (cells, anchor))
        self.assertEqual("unknown", MODULE.interop_freshness(None, anchor)["state"])

    def test_proven_cell_is_fresh_and_aged_from_the_matrix_anchor(self):
        cells, anchor = self.load("2026-07-20T00:00:00Z", [cell("cli", "wfs", "2026-07-17T00:00:00Z")])
        self.assertEqual(dt.datetime(2026, 7, 20, tzinfo=dt.timezone.utc), anchor)
        self.assertEqual(
            {"state": "fresh", "ageDays": 3, "runDate": "2026-07-17T00:00:00Z"},
            MODULE.interop_freshness(cells[("cli", "wfs")], anchor),
        )

    def test_failing_stale_and_unproven_cells_are_stale(self):
        documents = [cell("js", "wms", "2026-07-20T00:00:00Z", state) for state in ("failing", "stale", "unproven")]
        for document in documents:
            with self.subTest(state=document["state"]):
                cells, anchor = self.load("2026-07-20T00:00:00Z", [document])
                self.assertEqual("stale", MODULE.interop_freshness(cells[("js", "wms")], anchor)["state"])

    def test_whole_protocol_cell_wins_over_a_case_scoped_cell(self):
        scoped = cell("desktop-rustgis", "featureserver", "2026-07-20T00:00:00Z", "unproven", ["CERT-AUTH-02"])
        whole = cell("desktop-rustgis", "featureserver", "2026-07-19T00:00:00Z")
        for order in ([scoped, whole], [whole, scoped]):
            with self.subTest(first=order[0].get("cases")):
                cells, _ = self.load("2026-07-20T00:00:00Z", order)
                self.assertNotIn("cases", cells[("desktop-rustgis", "featureserver")])

    def test_case_scoped_cell_stands_in_when_it_is_the_only_one(self):
        scoped = cell("geoservices-rest-stub", "geoservices-root", "2026-07-20T00:00:00Z", cases=["CERT-DIRECTORY-01"])
        cells, anchor = self.load("2026-07-20T00:00:00Z", [scoped])
        self.assertEqual("fresh", MODULE.interop_freshness(cells[("geoservices-rest-stub", "geoservices-root")], anchor)["state"])


class CustomerAlertingLifecycleTests(unittest.TestCase):
    def test_committed_keys_and_matrix_keep_every_alerting_claim_preview(self):
        # Operator ruling 2026-09-04 (release#268): qualification evidence is
        # retained, but section 7.3 conditional GA is not pursued in 2026.1.
        for name in ("capability-keys.v1.json", "capability-matrix.v1.json"):
            with self.subTest(artifact=name):
                artifact = MODULE.load_json(ROOT / "docs/gis/data" / name)
                alerting = [
                    row for row in artifact["capabilities"]
                    if row["category"] in ("Alerts", "Channels")
                ]
                self.assertTrue(alerting, "customer alerting must remain represented")
                self.assertEqual(
                    [row["key"] for row in alerting if row.get("status") != "preview"],
                    [],
                    "a GA claim requires reviewed promotion receipts, not more proving tests",
                )


class PreviewLifecycleEvidenceTests(unittest.TestCase):
    def assert_preview_evidence(self, key):
        matrix = json.loads((ROOT / "docs/gis/data/capability-matrix.v1.json").read_text())
        capability = next(row for row in matrix["capabilities"] if row["key"] == key)
        self.assertGreater(capability["entryCount"], 0)
        self.assertEqual({"preview": capability["entryCount"]}, capability["maturity"])
        self.assertEqual("preview", capability["status"])
        catalog = json.loads((ROOT / "docs/gis/data/feature-catalog.json").read_text())
        entries = [row for row in catalog["entries"] if row.get("capability") == key]
        self.assertTrue(entries)
        self.assertTrue(all(row["maturity"] == "preview" for row in entries))

    def test_imageserver_is_ga(self):
        # GA in 2026.1 (2026-10-24 operator ruling); no longer Preview evidence.
        matrix = json.loads((ROOT / "docs/gis/data/capability-matrix.v1.json").read_text())
        capability = next(row for row in matrix["capabilities"] if row["key"] == "serve.geoservices-imageserver")
        self.assertGreater(capability["entryCount"], 0)
        # The ImageServer WMTS routes stay Preview with WMTS; everything else is implemented.
        self.assertNotEqual("preview", capability["status"])
        self.assertGreater(capability["maturity"]["implemented"], 0)
        self.assertEqual(set(capability["maturity"]) - {"implemented", "preview"}, set())
        catalog = json.loads((ROOT / "docs/gis/data/feature-catalog.json").read_text())
        entries = [row for row in catalog["entries"] if row.get("capability") == "serve.geoservices-imageserver"]
        self.assertTrue(entries)
        self.assertTrue(all(row["maturity"] == "implemented"
                            for row in entries if "/WMTS" not in row["route"].upper()))
        self.assertTrue(all(row["maturity"] == "preview"
                            for row in entries if "/WMTS" in row["route"].upper()))

    def test_wmts_is_preview(self):
        self.assert_preview_evidence("serve.wmts")

    def test_edr_remains_preview(self):
        self.assert_preview_evidence("serve.ogc-api-edr")

    def test_coverages_is_preview(self):
        self.assert_preview_evidence("serve.ogc-api-coverages")


class InternalLifecycleEvidenceTests(unittest.TestCase):
    def test_issue_5406_multi_tenancy_is_internal_and_excluded_from_public_counts(self):
        matrix = json.loads((ROOT / "docs/gis/data/capability-matrix.v1.json").read_text())
        capability = next(
            row for row in matrix["capabilities"] if row["key"] == "admin.multi-tenancy"
        )
        self.assertGreater(capability["entryCount"], 0)
        self.assertEqual({"internal": capability["entryCount"]}, capability["maturity"])
        self.assertEqual("internal", capability["status"])

        catalog = json.loads((ROOT / "docs/gis/data/feature-catalog.json").read_text())
        entries = [
            row for row in catalog["entries"] if row.get("capability") == "admin.multi-tenancy"
        ]
        self.assertTrue(entries)
        self.assertTrue(all(row["maturity"] == "internal" for row in entries))


if __name__ == "__main__":
    unittest.main()
