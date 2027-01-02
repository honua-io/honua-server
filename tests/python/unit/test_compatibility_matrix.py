import importlib.util
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location("compatibility_matrix", ROOT / "scripts/client-compat/compatibility_matrix.py")
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader
SPEC.loader.exec_module(MODULE)

CONFIG = {
    "freshnessDays": 14,
    "implementations": [
        {"lane": "cli", "protocols": ["odata"], "id": "odata-client", "name": "OData client", "kind": "library", "independent": True},
        {"lane": "desktop", "name": "Desktop", "kind": "desktop client", "independent": True},
        {"lane": "cli", "name": "CLI", "kind": "library", "independent": True},
        {"lane": "probe", "name": "Probe", "kind": "first-party probe", "independent": False},
    ],
    "rows": [
        {"family": "GSR", "resource": "FeatureServer", "protocols": ["featureserver"]},
        {"family": "GSR", "resource": "GPServer", "protocols": ["gpserver"]},
        {"family": "GSR", "resource": "Token sign-in", "protocols": ["portal", "featureserver"], "cases": ["CERT-AUTH-02"]},
        {"family": "OData", "resource": "OData", "protocols": ["odata"]},
    ],
}


def envelope(pair, run_date, results):
    lane, protocol = pair
    statuses = [status for _, status in results]
    return {
        "client_lane": lane, "protocol": protocol, "run_date": run_date, "client_version": "1.0", "server_commit": "abc",
        "summary": {"passed": statuses.count("pass"), "failed": statuses.count("fail"), "skipped": statuses.count("skip")},
        "results": [{"test_case_id": case, "status": status} for case, status in results],
    }


class BuildMatrixTests(unittest.TestCase):
    def build(self, *envelopes):
        with tempfile.TemporaryDirectory() as raw:
            for index, document in enumerate(envelopes):
                (Path(raw) / f"{index}.cert.json").write_text(json.dumps(document), encoding="utf-8")
            return MODULE.build_matrix(CONFIG, [Path(raw)], [])

    def row(self, matrix, resource):
        return next(row for row in matrix["rows"] if row["resource"] == resource)

    def test_independent_pass_proves_a_row_and_a_row_without_runs_is_unproven(self):
        matrix = self.build(envelope(("desktop", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass")]))
        self.assertEqual(["Desktop"], self.row(matrix, "FeatureServer")["provenBy"])
        self.assertEqual("unproven", self.row(matrix, "GPServer")["status"])
        self.assertEqual("2026-07-20T00:00:00Z", matrix["asOf"])

    def test_first_party_probe_never_proves_a_row(self):
        matrix = self.build(envelope(("probe", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass")]))
        row = self.row(matrix, "FeatureServer")
        self.assertEqual(("unproven", []), (row["status"], row["provenBy"]))
        self.assertEqual("proven", row["cells"]["probe"]["state"])

    def test_any_failed_case_makes_the_row_failing(self):
        matrix = self.build(
            envelope(("desktop", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass")]),
            envelope(("cli", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass"), ("CERT-QFLT-02", "fail")]),
        )
        self.assertEqual("failing", self.row(matrix, "FeatureServer")["status"])

    def test_run_older_than_the_window_is_stale(self):
        matrix = self.build(
            envelope(("desktop", "featureserver"), "2026-07-01T00:00:00Z", [("CERT-QFLT-01", "pass")]),
            envelope(("cli", "odata"), "2026-07-20T00:00:00Z", [("CERT-CONN-01", "pass")]),
        )
        row = self.row(matrix, "FeatureServer")
        self.assertEqual(("unproven", "stale"), (row["status"], row["cells"]["desktop"]["state"]))

    def test_case_scoped_row_counts_only_its_cases(self):
        matrix = self.build(envelope(("desktop", "featureserver"), "2026-07-20T00:00:00Z",
                                     [("CERT-QFLT-01", "pass"), ("CERT-AUTH-02", "pass")]))
        cell = self.row(matrix, "Token sign-in")["cells"]["desktop"]
        self.assertEqual((1, 0, "proven"), (cell["passed"], cell["failed"], cell["state"]))
        without = self.build(envelope(("desktop", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass")]))
        self.assertEqual({}, self.row(without, "Token sign-in")["cells"])

    def test_protocol_scoped_implementation_claims_its_lane_for_that_protocol_only(self):
        matrix = self.build(
            envelope(("cli", "odata"), "2026-07-20T00:00:00Z", [("CERT-CONN-01", "pass")]),
            envelope(("cli", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass")]),
        )
        self.assertEqual(["OData client"], self.row(matrix, "OData")["provenBy"])
        self.assertEqual(["CLI"], self.row(matrix, "FeatureServer")["provenBy"])

    def test_a_failure_under_one_protocol_alias_is_not_hidden_by_a_pass_under_another(self):
        config_rows = CONFIG["rows"]
        CONFIG["rows"] = [{"family": "GSR", "resource": "ImageServer", "protocols": ["image-server", "imageserver"]}]
        try:
            matrix = self.build(
                envelope(("desktop", "image-server"), "2026-07-20T00:00:00Z", [("CERT-RNDR-01", "fail")]),
                envelope(("desktop", "imageserver"), "2026-07-20T00:00:00Z", [("CERT-RNDR-01", "pass")]),
            )
        finally:
            CONFIG["rows"] = config_rows
        cell = self.row(matrix, "ImageServer")["cells"]["desktop"]
        self.assertEqual(("failing", ["image-server", "imageserver"]), (cell["state"], cell["protocols"]))

    def test_a_later_skip_does_not_replace_a_pass_for_a_scoped_case(self):
        matrix = self.build(
            envelope(("desktop", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-AUTH-02", "pass")]),
            envelope(("desktop", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-AUTH-02", "skip")]),
        )
        self.assertEqual("proven", self.row(matrix, "Token sign-in")["cells"]["desktop"]["state"])

    def test_unknown_lane_and_unclaimed_protocol_are_refused(self):
        with self.assertRaises(SystemExit):
            self.build(envelope(("unknown", "featureserver"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass")]))
        with self.assertRaises(SystemExit):
            self.build(envelope(("desktop", "wfs"), "2026-07-20T00:00:00Z", [("CERT-QFLT-01", "pass")]))

    def test_future_dated_run_is_refused(self):
        with self.assertRaises(SystemExit):
            self.build(envelope(("desktop", "featureserver"), "2999-01-01T00:00:00Z", [("CERT-QFLT-01", "pass")]))


class CommittedMatrixTests(unittest.TestCase):
    def test_public_page_matches_the_committed_matrix(self):
        self.assertEqual(0, MODULE.main(["render", "--check"]))

    def test_rustgis_geoservices_root_proves_services_directory_row(self):
        config = MODULE.load_json(MODULE.CONFIG)
        with tempfile.TemporaryDirectory() as raw:
            envelopes = (
                envelope(("desktop-rustgis", "geoservices-root"), "2026-07-20T00:00:00Z",
                         [("CERT-CONN-01", "pass"), ("CERT-DISC-01", "pass")]),
                envelope(("desktop-qgis", "vectortileserver"), "2026-07-20T00:00:00Z",
                         [("CERT-CONN-01", "pass")]),
            )
            for index, document in enumerate(envelopes):
                (Path(raw) / f"{index}.cert.json").write_text(json.dumps(document), encoding="utf-8")
            matrix = MODULE.build_matrix(config, [Path(raw)], [])
        directory = next(row for row in matrix["rows"] if row["resource"] == "Services directory")
        self.assertEqual(("proven", ["RustGIS"]), (directory["status"], directory["provenBy"]))
        vts = next(row for row in matrix["rows"] if row["resource"] == "VectorTileServer")
        self.assertEqual(("proven", ["QGIS (PyQGIS)"]), (vts["status"], vts["provenBy"]))


class NewestRunPaginationTests(unittest.TestCase):
    @staticmethod
    def _workflow_run(run_id: int, created_at: str) -> dict:
        return {
            "databaseId": run_id,
            "displayTitle": f"CI full #{run_id}",
            "status": "completed",
            "headSha": f"{run_id:010d}",
            "createdAt": created_at,
            "url": f"https://example.invalid/runs/{run_id}",
        }

    def test_newest_run_finds_evidence_artifact_on_second_page(self):
        source = {"workflow": "ci.yml", "runTitlePrefix": "CI full", "artifactPattern": "-evidence-cli-odata"}
        runs = [self._workflow_run(202, "2026-07-20T00:00:00Z"), self._workflow_run(101, "2026-07-19T00:00:00Z")]
        page1 = {
            "total_count": 105,
            "artifacts": [{"name": f"server-test-results-{i}", "expired": False} for i in range(100)],
        }
        page2 = {
            "total_count": 105,
            "artifacts": [
                {"name": "server-test-results-100", "expired": False},
                {"name": "expired-evidence-cli-odata", "expired": True},
                {"name": "ci-evidence-cli-odata", "expired": False},
            ],
        }
        older_page = {"total_count": 1, "artifacts": [{"name": "older-evidence-cli-odata", "expired": False}]}
        api_calls: list[tuple[str, ...]] = []

        def fake_gh(*args: str) -> str:
            if args[:2] == ("run", "list"):
                return json.dumps(runs)
            if args[0] == "api":
                api_calls.append(args)
                pages = [page1, page2] if "/runs/202/artifacts" in args[-1] else [older_page]
                return json.dumps(pages if "--paginate" in args and "--slurp" in args else pages[0])
            raise AssertionError(f"unexpected gh call: {args}")

        with mock.patch.object(MODULE, "gh", side_effect=fake_gh):
            selected = MODULE.newest_run(source)

        self.assertIsNotNone(selected)
        self.assertEqual((202, ["ci-evidence-cli-odata"]), (selected["databaseId"], selected["artifacts"]))
        self.assertEqual(1, len(api_calls))
        self.assertIn("--paginate", api_calls[0])
        self.assertIn("--slurp", api_calls[0])

    def test_run_artifacts_rejects_non_list_paginated_payload(self):
        with mock.patch.object(MODULE, "gh", return_value=json.dumps({"total_count": 0, "artifacts": []})):
            with self.assertRaises(ValueError):
                MODULE.run_artifacts(202)


if __name__ == "__main__":
    unittest.main()
