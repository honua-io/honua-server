import copy
import datetime as dt
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock


ROOT = Path(__file__).resolve().parents[3]


def load_script(name: str):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), ROOT / f"scripts/ci/{name}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


MODULE = load_script("generate-capability-matrix")
PROJECTION = load_script("generate-capability-projection")


def cell(pair: tuple[str, str], run_date: str, extra: dict | None = None) -> dict:
    lane, protocol = pair
    return {"clientLane": lane, "protocols": [protocol], "runDate": run_date, "state": "proven", **(extra or {})}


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
        cells, anchor = self.load("2026-07-20T00:00:00Z", [cell(("cli", "wfs"), "2026-07-17T00:00:00Z")])
        self.assertEqual(dt.datetime(2026, 7, 20, tzinfo=dt.timezone.utc), anchor)
        self.assertEqual(
            {"state": "fresh", "ageDays": 3, "runDate": "2026-07-17T00:00:00Z"},
            MODULE.interop_freshness(cells[("cli", "wfs")], anchor),
        )

    def test_the_newest_run_is_fresh_though_the_matrix_anchor_has_whole_seconds(self):
        anchor = dt.datetime(2026, 12, 30, 16, 24, 27, tzinfo=dt.timezone.utc)
        newest = cell(("desktop-qgis", "ogc-features"), "2026-12-30T16:24:27.814203+00:00")
        self.assertEqual({"state": "fresh", "ageDays": 0}, {
            key: value for key, value in MODULE.interop_freshness(newest, anchor).items() if key != "runDate"})
        later = cell(("desktop-qgis", "ogc-features"), "2026-12-30T16:24:28+00:00")
        self.assertEqual("stale", MODULE.interop_freshness(later, anchor)["state"])

    def test_failing_stale_and_unproven_cells_are_stale(self):
        documents = [cell(("js", "wms"), "2026-07-20T00:00:00Z", {"state": state}) for state in ("failing", "stale", "unproven")]
        for document in documents:
            with self.subTest(state=document["state"]):
                cells, anchor = self.load("2026-07-20T00:00:00Z", [document])
                self.assertEqual("stale", MODULE.interop_freshness(cells[("js", "wms")], anchor)["state"])

    def test_whole_protocol_cell_wins_over_a_case_scoped_cell(self):
        scoped = cell(("desktop-rustgis", "featureserver"), "2026-07-20T00:00:00Z", {"state": "unproven", "cases": ["CERT-AUTH-02"]})
        whole = cell(("desktop-rustgis", "featureserver"), "2026-07-19T00:00:00Z")
        for order in ([scoped, whole], [whole, scoped]):
            with self.subTest(first=order[0].get("cases")):
                cells, _ = self.load("2026-07-20T00:00:00Z", order)
                self.assertNotIn("cases", cells[("desktop-rustgis", "featureserver")])

    def test_case_scoped_cell_stands_in_when_it_is_the_only_one(self):
        scoped = cell(("geoservices-rest-stub", "geoservices-root"), "2026-07-20T00:00:00Z", {"cases": ["CERT-DIRECTORY-01"]})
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


class SharedProjectionAndReleaseValidationTests(unittest.TestCase):
    def setUp(self):
        self.matrix = MODULE.build_matrix(MODULE.load_live_sources())

    def _cap(self, matrix: dict, key: str) -> dict:
        return next(row for row in matrix["capabilities"] if row["key"] == key)

    def test_generated_matrix_passes_fail_closed_release_validation(self):
        self.assertEqual(MODULE.validate_release_evidence(self.matrix), [])
        self.assertEqual(self.matrix["schemaVersion"], "1.3.0")
        self.assertEqual(len(self.matrix["manifestProjection"]), 55)
        wms = self._cap(self.matrix, "serve.wms")
        self.assertEqual(wms["releaseMaturity"], "ga")
        self.assertEqual(wms["certification"]["status"], "verified")
        self.assertTrue(wms["certification"]["required"])
        self.assertGreaterEqual(wms["securityTestCount"], 1)

    def test_missing_or_unknown_required_interop_cell_fails_release_validation(self):
        for state in ("unknown", "stale", "missing"):
            with self.subTest(state=state):
                broken = copy.deepcopy(self.matrix)
                wms = self._cap(broken, "serve.wms")
                wms["interop"][0]["freshness"] = {"state": state, "ageDays": None, "runDate": None}
                errors = MODULE.validate_release_evidence(broken)
                self.assertTrue(any("required interop cell" in err for err in errors), errors)

    def test_required_pair_that_reaches_no_capability_fails_release_validation(self):
        for lane, protocol in sorted(PROJECTION.load_required_interop_pairs()):
            with self.subTest(pair=f"{lane}/{protocol}"):
                incomplete = copy.deepcopy(self.matrix)
                for capability in incomplete["capabilities"]:
                    capability["interop"] = [
                        cell for cell in capability["interop"] if (cell["clientLane"], cell["protocol"]) != (lane, protocol)
                    ]
                errors = MODULE.validate_release_evidence(incomplete)
                self.assertTrue(any(f"{lane}/{protocol}" in error for error in errors), errors)

    def test_failing_required_client_lane_fails_release_validation(self):
        sources = MODULE.load_live_sources()
        cells, anchor = sources.interop_evidence
        for lane, protocol in sorted(PROJECTION.load_required_interop_pairs()):
            with self.subTest(pair=f"{lane}/{protocol}"):
                failing = {**cells, (lane, protocol): {**cells[(lane, protocol)], "state": "failing"}}
                matrix = MODULE.build_matrix(sources._replace(interop_evidence=(failing, anchor)))
                errors = MODULE.validate_release_evidence(matrix)
                self.assertTrue(any(f"required interop cell {lane}/{protocol}" in error for error in errors), errors)

    def test_empty_list_of_required_pairs_fails_release_validation(self):
        with mock.patch.object(MODULE, "load_json", return_value={"expected_pairs": []}):
            errors = MODULE.validate_release_evidence(self.matrix)
        self.assertTrue(any("names no required interop pair" in error for error in errors), errors)

    def test_projection_refuses_a_required_pair_without_a_crosswalk_row(self):
        keys = MODULE.load_json(PROJECTION.KEYS_PATH)
        keys["crosswalks"]["interop"] = [row for row in keys["crosswalks"]["interop"] if row["clientLane"] != "r-sf"]
        with self.assertRaisesRegex(RuntimeError, "r-sf/ogc-features, r-sf/wfs"):
            PROJECTION._index_crosswalk_expectations(keys, PROJECTION.load_required_interop_pairs())

    def test_missing_evidence_anchor_or_out_of_window_age_fails_release_validation(self):
        no_anchor = copy.deepcopy(self.matrix)
        no_anchor["evidenceFreshness"]["anchor"] = None
        self.assertTrue(any("evidenceFreshness.anchor" in err for err in MODULE.validate_release_evidence(no_anchor)))

        stale_age = copy.deepcopy(self.matrix)
        self._cap(stale_age, "serve.wms")["interop"][0]["freshness"]["ageDays"] = 99
        self.assertTrue(any("required interop cell" in err for err in MODULE.validate_release_evidence(stale_age)))

    def test_missing_proving_or_security_tests_fails_release_validation(self):
        low_proving = copy.deepcopy(self.matrix)
        self._cap(low_proving, "serve.wms")["provingTestCount"] = 4
        self.assertTrue(any("provingTestCount=4" in err for err in MODULE.validate_release_evidence(low_proving)))

        no_security = copy.deepcopy(self.matrix)
        self._cap(no_security, "serve.wms")["securityTestCount"] = 0
        self.assertTrue(any("securityTestCount=0" in err for err in MODULE.validate_release_evidence(no_security)))

    def test_missing_or_failing_cite_suite_fails_release_validation(self):
        missing_cite = copy.deepcopy(self.matrix)
        self._cap(missing_cite, "serve.wms")["cite"] = []
        self.assertTrue(any("required CITE suite 'WMS 1.3' is missing" in err for err in MODULE.validate_release_evidence(missing_cite)))

        failing_cite = copy.deepcopy(self.matrix)
        self._cap(failing_cite, "serve.wms")["cite"][0]["passRate"] = 99.5
        self.assertTrue(any("not 100% passing" in err for err in MODULE.validate_release_evidence(failing_cite)))

    def test_missing_or_invalid_parity_cell_fails_release_validation(self):
        missing_parity = copy.deepcopy(self.matrix)
        fs = self._cap(missing_parity, "serve.geoservices-featureserver")
        fs["parity"] = []
        fs["certification"]["axes"]["parity"]["missingServices"] = ["feature-server"]
        errors = MODULE.validate_release_evidence(missing_parity)
        self.assertTrue(any("parity service 'feature-server' is missing" in err for err in errors))

        stub_parity = copy.deepcopy(self.matrix)
        self._cap(stub_parity, "serve.geoservices-featureserver")["parity"][0]["parity"] = "stub"
        self.assertTrue(any("invalid parity 'stub'" in err for err in MODULE.validate_release_evidence(stub_parity)))

    def test_non_ga_status_or_known_gap_binding_on_ga_fails_release_validation(self):
        internal_ga = copy.deepcopy(self.matrix)
        self._cap(internal_ga, "serve.wms")["status"] = "internal"
        self.assertTrue(any("non-GA status 'internal'" in err for err in MODULE.validate_release_evidence(internal_ga)))

        gap_binding = copy.deepcopy(self.matrix)
        img = self._cap(gap_binding, "serve.geoservices-imageserver")
        img["manifestBindings"][0]["implementationStatus"] = "known-gap"
        self.assertTrue(any("known-gap manifest binding" in err for err in MODULE.validate_release_evidence(gap_binding)))

        opt_in_binding = copy.deepcopy(self.matrix)
        self._cap(opt_in_binding, "serve.geoservices-imageserver")["manifestBindings"][0]["optInRequired"] = True
        self.assertTrue(any("not default-on GA" in err for err in MODULE.validate_release_evidence(opt_in_binding)))

    def test_build_matrix_flags_missing_cite_suite_instead_of_silently_dropping_it(self):
        sources = MODULE.load_live_sources()
        reduced_cite = {k: v for k, v in sources.cite_suites.items() if k != "WMS 1.3"}
        rebuilt = MODULE.build_matrix(sources._replace(cite_suites=reduced_cite))
        wms = self._cap(rebuilt, "serve.wms")
        self.assertEqual(wms["certification"]["status"], "missing")
        self.assertIn("cite:WMS 1.3:missing", wms["certification"]["missingCells"])
        self.assertTrue(any("WMS 1.3" in err for err in MODULE.validate_release_evidence(rebuilt)))

    def test_supported_capability_without_a_route_must_name_proving_tests(self):
        grpc = self._cap(self.matrix, "serve.grpc")
        self.assertEqual(grpc["provingTestCount"], len(grpc["noSurface"]["provingTests"]))
        self.assertGreater(grpc["provingTestCount"], 0)

        for key in ("serve.grpc", "format.geoparquet"):
            unproven = copy.deepcopy(self.matrix)
            self._cap(unproven, key)["provingTestCount"] = 0
            self.assertIn(
                f"{key}: supported capability without a catalogued route names no proving tests",
                MODULE.validate_release_evidence(unproven),
            )

    def test_preview_and_infrastructure_owned_capabilities_need_no_proving_tests(self):
        for key in ("alerts.dwell", "dr.failover"):
            self.assertEqual(self._cap(self.matrix, key)["provingTestCount"], 0)
        self.assertEqual(MODULE.validate_release_evidence(self.matrix), [])

    def test_zero_ga_capabilities_and_manifest_projection_drift_fail_closed(self):
        zero_ga = copy.deepcopy(self.matrix)
        for cap in zero_ga["capabilities"]:
            cap["maturity"] = {"preview": 1}
            cap["releaseMaturity"] = "preview"
            cap["status"] = "preview"
        self.assertTrue(any("zero advertised GA" in err for err in MODULE.validate_release_evidence(zero_ga)))

        drifted = copy.deepcopy(self.matrix)
        img_entry = next(e for e in drifted["manifestProjection"] if e["manifestId"] == "serve.geoservices-imageserver")
        img_entry["releaseMaturity"] = "preview"
        self.assertTrue(any("releaseMaturity drift" in err for err in MODULE.validate_release_evidence(drifted)))

    def test_cli_validate_release_exits_nonzero_on_broken_matrix(self):
        broken = copy.deepcopy(self.matrix)
        self._cap(broken, "serve.wms")["interop"][0]["freshness"]["state"] = "unknown"
        with tempfile.TemporaryDirectory() as raw:
            broken_path = Path(raw) / "broken.json"
            broken_path.write_text(json.dumps(broken), encoding="utf-8")
            valid_path = Path(raw) / "valid.json"
            valid_path.write_text(json.dumps(self.matrix), encoding="utf-8")
            self.assertEqual(MODULE.main(["--validate-release", "--matrix", str(broken_path)]), 1)
            self.assertEqual(MODULE.main(["--validate-release", "--matrix", str(valid_path)]), 0)
        self.assertEqual(MODULE.main(["--validate-release"]), 0)


if __name__ == "__main__":
    unittest.main()
