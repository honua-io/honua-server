"""Fail-closed rules of the bounded-roster receipt emitter and cell kit.

Run: python3 -m unittest discover -s certification/bounded-roster/tests
"""
from __future__ import annotations

import base64
import copy
import hashlib
import importlib.util
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
LIB = HERE.parent / "lib"
REPO = HERE.parents[2]
REQUIREMENTS = REPO / "certification" / "client-protocol-requirements.v1.json"
VERIFIER = REPO / "scripts" / "certification" / "verify-client-certification-receipts.py"
sys.path.insert(0, str(LIB))


def load(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


emit = load("emit_receipts", LIB / "emit_receipts.py")
verifier = load("verify_client_certification_receipts", VERIFIER)
TEST_ID = "client-cert/pystac-client/stac/serve.stac"
SOURCE_SHA = "a" * 40
PRODUCER_SHA = "b" * 40
DIGEST = "sha256:" + "c" * 64
CUT_AT = "2026-09-16T20:00:00Z"


def observation(status: str = "pass", **overrides) -> dict:
    exercised = overrides.get(
        "exercised_capabilities",
        ["positive", "negative", "auth", "pagination", "limit", "media-schema"],
    )
    default_checks = [{"facet": f, "name": f, "outcome": "pass", "detail": ""} for f in exercised]
    value = {
        "schema": "honua.bounded-roster-observation/v1", "test_case_id": TEST_ID,
        "canonical_client": "PySTAC-Client", "client_lane": "py-pystac",
        "client_version": "pystac=1.15.2;pystac-client=0.9.0", "client_version_detail": "pystac==1.15.2",
        "surface": "stac", "operation": "serve.stac", "protocol_version": "STAC API 1.0.0",
        "protocol_profile": "core", "started_at": "2026-09-16T21:00:00.000000Z",
        "finished_at": "2026-09-16T21:00:10.000000Z", "duration_ms": 10000, "status": status,
        "exercised_capabilities": exercised,
        "summary": "all checks passed", "primary_request_url": "http://honua:5000/stac/search", "checks": default_checks,
    }
    value.update(overrides)
    return value


def wire_line(at: str, url: str, status: int = 200) -> dict:
    return {"at": at, "completed_at": at, "client_address": "172.0.0.9", "method": "GET", "url": url,
            "user_agent": "python-requests", "credential": None, "range": None, "accept": "*/*",
            "request_content_type": None, "status": status, "content_type": "application/json",
            "content_range": None, "response_bytes": 10, "roster_asset": False}


_DELETE = object()


class EmitterTests(unittest.TestCase):
    def build(self, observations: list[dict], wire: list[dict], options: dict | None = None) -> tuple[dict, dict]:
        opts = options or {}
        candidate_overrides = opts.get("candidate_overrides")
        requirements_override = opts.get("requirements_override")
        with tempfile.TemporaryDirectory() as directory:
            run = Path(directory)
            (run / "observations" / "lanes").mkdir(parents=True)
            (run / "wire").mkdir()
            for index, value in enumerate(observations):
                (run / "observations" / f"{index}.json").write_text(json.dumps(value), encoding="utf-8")
            (run / "wire" / "wire.jsonl").write_text("".join(json.dumps(line) + "\n" for line in wire), encoding="utf-8")
            for name, identity in opts.get("lane_identities", {}).items():
                (run / "observations" / "lanes" / f"{name}.json").write_text(json.dumps(identity), encoding="utf-8")
            candidate = {
                "run_id": "roster-test",
                "release": "2026.1",
                "source_sha": SOURCE_SHA,
                "index_digest": DIGEST,
                "cut_at": CUT_AT,
                "durable_uri_base": "https://example.invalid/receipts/",
            }
            if candidate_overrides:
                for key, val in candidate_overrides.items():
                    if val is _DELETE:
                        candidate.pop(key, None)
                    else:
                        candidate[key] = val
            (run / "candidate.json").write_text(json.dumps(candidate), encoding="utf-8")
            (run / "fixture.json").write_text("{}", encoding="utf-8")
            (run / "lanes.json").write_text(json.dumps({"by_client_lane": opts.get("client_lanes", {})}), encoding="utf-8")
            requirements = (
                requirements_override
                if requirements_override is not None
                else json.loads(REQUIREMENTS.read_text(encoding="utf-8"))
            )
            return emit.build(run, requirements, PRODUCER_SHA)

    def only_result(self, receipts: dict) -> tuple[dict, dict]:
        self.assertEqual(1, len(receipts))
        envelope = next(iter(receipts.values()))
        self.assertEqual(1, len(envelope["results"]))
        return envelope, envelope["results"][0]

    def test_a_pass_backed_by_wire_exchanges_is_emitted_with_the_governed_join_keys(self):
        receipts, joins = self.build([observation()], [
            wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac"),
            wire_line("2026-09-16T21:00:02+00:00", "http://honua:5000/stac/search?limit=3")])
        envelope, result = self.only_result(receipts)
        self.assertEqual("pass", result["status"])
        self.assertEqual("http://honua:5000/stac/search?limit=3", result["request_url"])
        self.assertEqual(SOURCE_SHA, envelope["server_commit"])
        self.assertEqual(DIGEST, envelope["image_digest"])
        self.assertEqual(PRODUCER_SHA, envelope["producer_source_sha"])
        self.assertEqual("py-pystac", envelope["runner_lane"])
        self.assertEqual(f"docker/cng/seed.sql@{SOURCE_SHA}", envelope["fixture_revision"])
        self.assertEqual("local-docker", envelope["deployment_target"])
        self.assertEqual(2, joins[TEST_ID]["exchanges"])

    def test_adjacent_cells_cannot_lend_traffic_even_one_microsecond_away(self):
        for timestamp in ("2026-09-16T20:59:59.999999Z", "2026-09-16T21:00:10.000001Z"):
            with self.subTest(timestamp=timestamp):
                receipts, joins = self.build([observation()], [
                    wire_line(timestamp, "http://honua:5000/stac/search")])
                _, result = self.only_result(receipts)
                self.assertEqual("fail", result["status"])
                self.assertEqual(0, joins[TEST_ID]["exchanges"])

    def test_response_completed_after_the_cell_cannot_certify_it(self):
        line = wire_line("2026-09-16T21:00:09Z", "http://honua:5000/stac/search")
        line["completed_at"] = "2026-09-16T21:00:10.000001Z"
        receipts, _ = self.build([observation()], [line])
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])

    def test_a_claimed_pass_with_no_exchange_in_its_window_is_rewritten_to_fail(self):
        receipts, _ = self.build([observation()], [
            wire_line("2026-09-16T20:00:00+00:00", "http://honua:5000/stac/search")])
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])
        self.assertIn("no candidate-bound exchange", result["notes"])

    def test_credential_bearing_urls_are_never_chosen_and_a_pass_without_a_clean_url_fails(self):
        receipts, _ = self.build([observation()], [
            wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search?token=%3Credacted%3E")])
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])
        self.assertIn("no publishable request URL", result["notes"])

    def test_roster_asset_exchanges_do_not_count_as_client_evidence(self):
        asset = wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/__roster/index.html")
        asset["roster_asset"] = True
        receipts, _ = self.build([observation()], [asset])
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])

    def test_a_failing_cell_stays_failed_even_with_exchanges(self):
        receipts, _ = self.build([observation("fail", summary="failed checks auth")], [
            wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search")])
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])

    def test_gdal_and_gdal_ogr_cells_on_one_lane_get_separate_envelopes(self):
        base = dict(client_lane="gdal", client_version="3.8.4", surface="ogc", client_version_detail="GDAL 3.8.4",
                    protocol_version="1", protocol_profile="p", primary_request_url="http://honua:5000/ogc/features",
                    exercised_capabilities=["positive"])
        receipts, _ = self.build([
            observation(test_case_id="client-cert/gdal-ogr/ogc/OGC-OP-WFS-2-0", canonical_client="GDAL/OGR", **base),
            observation(test_case_id="client-cert/gdal/ogc/OGC-OP-WCS-2-0-COVERAGE", canonical_client="GDAL", **base),
        ], [wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/ogc/features")])
        clients = sorted(envelope["client_id"] for envelope in receipts.values())
        self.assertEqual(["GDAL", "GDAL/OGR"], clients)
        for envelope in receipts.values():
            self.assertEqual({envelope["client_id"]}, {result["performed_by"] for result in envelope["results"]})

    def test_every_lane_receipt_carries_the_identity_of_the_image_that_ran_it(self):
        gdal = dict(canonical_client="GDAL", client_lane="gdal", surface="ogc", protocol_version="1",
                    protocol_profile="p", exercised_capabilities=["positive"])
        request = {**wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/ogc/wcs/roads"), "user_agent": "GDAL/3"}
        cases = {
            "gdal-3.8.4": observation(test_case_id="client-cert/gdal/ogc/OGC-OP-WCS-2-0-COVERAGE", client_version="3.8.4",
                                      client_version_detail="GDAL 3.8.4", primary_request_url=request["url"], **gdal),
            "gdal-3.13.3": observation(test_case_id="client-cert/gdal/raster-multidim-coverage/raster.multidim-coverage",
                                       client_version="3.13.3", client_version_detail="GDAL 3.13.3",
                                       primary_request_url=request["url"], **gdal),
            "python": observation(),
        }
        identities = {name: {"lane": name, "cells": [name]} for name in cases}
        lanes = {name: {"lane": name, "image": f"honua-roster/{name}"} for name in cases}
        options = {"lane_identities": identities, "client_lanes": {
            "py-pystac": lanes["python"],
            "gdal": {"by_client_version": {"3.8.4": lanes["gdal-3.8.4"], "3.13.3": lanes["gdal-3.13.3"]}}}}
        for lane, cell in cases.items():
            with self.subTest(lane=lane):
                receipts, _ = self.build([cell], [request], options)
                envelope, _ = self.only_result(receipts)
                client = envelope["honua_evidence"]["client"]
                self.assertEqual(lanes[lane], client["lane"])
                self.assertEqual(identities[lane], client["lane_identity"])

    def test_an_ungoverned_test_id_is_refused(self):
        with self.assertRaises(SystemExit):
            self.build([observation(test_case_id="client-cert/pystac-client/stac/not-governed")], [])

    def _assert_v2_identity(self, identity: dict, row: dict, req_revision: str) -> None:
        self.assertEqual(row["maturity"], identity["maturity"])
        self.assertEqual(row["required_tier"], identity["required_tier"])
        self.assertEqual(req_revision, identity["requirements_revision"])
        self.assertEqual(CUT_AT, identity["candidate_cut_at"])
        self.assertEqual({"run_id": "roster-test"}, identity["producer_run"])
        self.assertEqual(SOURCE_SHA, identity["source_sha"])
        self.assertEqual(PRODUCER_SHA, identity["producer_source_sha"])
        self.assertEqual(DIGEST, identity["image_digest"])
        self.assertEqual(row["fixture_revision"].replace("{source_sha}", SOURCE_SHA), identity["fixture_revision"])
        self.assertEqual(row["contract_revision"], identity["contract_revision"])
        self.assertEqual(row["auth_policy_revision"], identity["auth_policy_revision"])

    def test_emits_v2_receipt_and_digest_and_stays_admissible_by_client_interop_verifier(self):
        receipts, _ = self.build([observation()], [
            wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search?limit=3")])
        _, result = self.only_result(receipts)
        requirements = json.loads(REQUIREMENTS.read_text(encoding="utf-8"))
        row = next(r for r in requirements["requirements"] if TEST_ID in (r.get("test_ids") or ()))

        v2 = result["evidence_receipt"]
        self.assertEqual("honua.certification-evidence-receipt/v2", v2["schema"])
        self.assertEqual("pass", v2["result"])
        self.assertEqual({facet: "pass" for facet in row["scenario_facets"]}, v2["facets"])
        self._assert_v2_identity(v2["identity"], row, requirements["requirements_source_denominator_revision"])
        expected_digest = "sha256:" + hashlib.sha256(emit.canonical_bytes(v2)).hexdigest()
        self.assertEqual(expected_digest, result["evidence_digest"])
        payload = json.loads(base64.b64decode(v2["payload_base64"]))
        self.assertEqual(TEST_ID, payload["test_case_id"])
        self.assertEqual("http://honua:5000/stac/search?limit=3", payload["request_url"])

        candidate = {
            "source_sha": SOURCE_SHA, "image_digest": DIGEST,
            "cut_at": verifier.parse_timestamp(CUT_AT, "cut_at"), "producer_source_sha": PRODUCER_SHA,
        }
        admitted, rejected = verifier.admit_receipts(requirements, list(receipts.items()), candidate)
        self.assertEqual({}, rejected)
        self.assertEqual(1, len(admitted))

    def test_v2_digest_changes_when_governed_context_changes(self):
        base_wire = [wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search")]
        receipts_a, _ = self.build([observation()], base_wire)
        _, res_a = self.only_result(receipts_a)

        for field, value in (
            ("maturity", "preview"),
            ("required_tier", "release"),
            ("requirements_source_denominator_revision", "2026-09-16-complete.14"),
        ):
            with self.subTest(field=field):
                reqs = copy.deepcopy(json.loads(REQUIREMENTS.read_text(encoding="utf-8")))
                if field == "requirements_source_denominator_revision":
                    reqs[field] = value
                else:
                    row = next(r for r in reqs["requirements"] if TEST_ID in (r.get("test_ids") or ()))
                    row[field] = value
                receipts_b, _ = self.build([observation()], base_wire, {"requirements_override": reqs})
                _, res_b = self.only_result(receipts_b)
                self.assertNotEqual(res_a["evidence_digest"], res_b["evidence_digest"])

    def test_rewritten_fail_marks_v2_receipt_and_all_facets_fail(self):
        receipts, _ = self.build([observation()], [])
        _, result = self.only_result(receipts)
        v2 = result["evidence_receipt"]
        self.assertEqual("fail", v2["result"])
        self.assertTrue(all(outcome == "fail" for outcome in v2["facets"].values()))

    def test_missing_or_invalid_requirement_context_fails_closed(self):
        base_wire = [wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search")]
        for field in ("maturity", "required_tier", "contract_revision", "auth_policy_revision"):
            with self.subTest(missing_row_field=field):
                reqs = copy.deepcopy(json.loads(REQUIREMENTS.read_text(encoding="utf-8")))
                row = next(r for r in reqs["requirements"] if TEST_ID in (r.get("test_ids") or ()))
                row[field] = ""
                with self.assertRaises(ValueError):
                    self.build([observation()], base_wire, {"requirements_override": reqs})

        for bad_rev in ("", "   ", "bad revision with spaces", None):
            with self.subTest(bad_rev=bad_rev):
                reqs = copy.deepcopy(json.loads(REQUIREMENTS.read_text(encoding="utf-8")))
                reqs["requirements_source_denominator_revision"] = bad_rev
                with self.assertRaises(ValueError):
                    self.build([observation()], base_wire, {"requirements_override": reqs})

        for bad_cut in (_DELETE, "", "2026-09-16T20:00:00", "2026-09-16T22:00:00Z"):
            with self.subTest(bad_cut=bad_cut):
                with self.assertRaises(ValueError):
                    self.build(
                        [observation()],
                        base_wire,
                        {"candidate_overrides": {"cut_at": bad_cut}},
                    )

        with self.assertRaises(ValueError):
            self.build([observation(status="unknown")], base_wire)

        with self.assertRaises(ValueError):
            self.build(
                [observation(started_at="2026-09-16T21:00:10.000000Z", finished_at="2026-09-16T21:00:00.000000Z")],
                [],
            )

    def test_status_is_recomputed_from_checks_and_governed_facets(self):
        base_wire = [wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search")]
        # Claimed pass with empty checks must fail.
        receipts, _ = self.build([observation("pass", checks=[])], base_wire)
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])

        # Claimed pass with a failed check must fail.
        facets = ["positive", "negative", "auth", "pagination", "limit", "media-schema"]
        checks = [{"facet": f, "name": f, "outcome": "pass", "detail": ""} for f in facets]
        checks[0]["outcome"] = "fail"
        receipts, _ = self.build([observation("pass", checks=checks)], base_wire)
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])

        # Claimed pass missing a required facet must fail.
        receipts, _ = self.build([observation("pass", checks=checks[1:])], base_wire)
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])

        # Non-object check entries (e.g. null) must fail cleanly instead of raising AttributeError.
        receipts, _ = self.build([observation("pass", checks=[None])], base_wire)
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])
        self.assertIn("invalid-check:NoneType", result["notes"])

    def test_wire_join_rejects_unrelated_endpoint_error_only_and_missing_user_agent(self):
        facets = ["positive", "negative", "auth", "pagination", "limit", "media-schema"]
        passing_checks = [{"facet": f, "name": f, "outcome": "pass", "detail": ""} for f in facets]
        # Unrelated endpoint in window cannot substantiate /stac/search.
        receipts, _ = self.build(
            [observation("pass", checks=passing_checks)],
            [wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/healthz/ready", 200)],
        )
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])
        self.assertIn("no publishable request URL for the claimed resource", result["notes"])

        # Only 404/401 error exchanges cannot substantiate a pass.
        receipts, _ = self.build(
            [observation("pass", checks=passing_checks)],
            [
                wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search", 404),
                wire_line("2026-09-16T21:00:02+00:00", "http://honua:5000/stac/search", 401),
            ],
        )
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])

        # Missing user_agent cannot substantiate a pass.
        no_ua = wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search", 200)
        no_ua["user_agent"] = ""
        receipts, joins = self.build([observation("pass", checks=passing_checks)], [no_ua])
        _, result = self.only_result(receipts)
        self.assertEqual("fail", result["status"])
        self.assertEqual(0, joins[TEST_ID]["exchanges"])

    def test_wire_join_rejects_successful_requests_sent_by_another_client(self):
        probe = wire_line("2026-09-16T21:00:01+00:00", "http://honua:5000/stac/search")
        for user_agent in ("Python-urllib/3.12", "curl/8.10.1", "GDAL/3.13.3"):
            with self.subTest(user_agent=user_agent):
                receipts, joins = self.build([observation()], [{**probe, "user_agent": user_agent}])
                _, result = self.only_result(receipts)
                self.assertEqual("fail", result["status"])
                self.assertEqual(0, joins[TEST_ID]["exchanges"])

    def test_request_url_must_lie_below_the_claimed_collection_or_service(self):
        tiles = "http://honua:5000/ogc/tiles/collections/2000/tiles/WebMercatorQuad/14/"
        service = "http://honua:5000/rest/services/roads/MapServer/WMTS/"
        terrain = "http://honua:5000/terrain/5100/"
        cases = (
            (tiles + "6331/2621", tiles + "6332/2622", True),
            (tiles + "6331/2621", tiles.replace("2000", "2001") + "6331/2621", False),
            (tiles + "6331/2621", "http://honua:5000/ogc/tiles/collections", False),
            (service + "1.0.0/roads/14/1/2", service + "1.0.0/WMTSCapabilities.xml", True),
            (service + "1.0.0/roads/14/1/2", service.replace("roads", "parcels") + "1.0.0/WMTSCapabilities.xml", False),
            (terrain + "tile.json", terrain + "14/1/2.png", True),
            (terrain + "tile.json", terrain.replace("5100", "5101") + "tile.json", False),
        )
        for claimed, requested, accepted in cases:
            with self.subTest(claimed=claimed, requested=requested):
                chosen = emit.choose_request_url({"primary_request_url": claimed}, [{"url": requested, "status": 200}])
                self.assertEqual(requested if accepted else None, chosen)

    def test_every_governed_roster_client_has_a_user_agent_identity(self):
        requirements = json.loads(REQUIREMENTS.read_text(encoding="utf-8"))
        roster_clients = {row["canonical_client"] for row in requirements["requirements"]
                          if any(test_id.startswith("client-cert/") for test_id in row.get("test_ids") or ())}
        self.assertEqual(set(), roster_clients - set(emit.CLIENT_USER_AGENTS))


class CellKitTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        os.environ["ROSTER_REQUIREMENTS"] = str(REQUIREMENTS)
        os.environ["ROSTER_OBSERVATIONS"] = self.directory.name
        self.cellkit = load("cellkit", LIB / "cellkit.py")

    def tearDown(self):
        self.directory.cleanup()

    def written(self, cell) -> dict:
        return json.loads(cell.write().read_text(encoding="utf-8"))

    def test_a_governed_facet_without_a_check_fails_the_cell(self):
        cell = self.cellkit.Cell(TEST_ID, client_version_detail="x", protocol_version="1", protocol_profile="p")
        with cell.check("positive", "ok"):
            pass
        result = self.written(cell)
        self.assertEqual("fail", result["status"])
        self.assertIn("governed facets not exercised", result["summary"])
        self.assertEqual(["positive"], result["exercised_capabilities"])

    def test_an_exception_fails_only_its_check_and_the_cell(self):
        cell = self.cellkit.Cell(TEST_ID, client_version_detail="x", protocol_version="1", protocol_profile="p")
        for facet in cell.requirement["scenario_facets"]:
            with cell.check(facet, facet):
                if facet == "auth":
                    raise RuntimeError("401 was not returned")
        result = self.written(cell)
        self.assertEqual("fail", result["status"])
        self.assertEqual(["auth:auth"], [f"{c['facet']}:{c['name']}" for c in result["checks"] if c["outcome"] == "fail"])

    def test_every_governed_facet_passing_is_a_pass(self):
        cell = self.cellkit.Cell(TEST_ID, client_version_detail="x", protocol_version="1", protocol_profile="p")
        for facet in cell.requirement["scenario_facets"]:
            with cell.check(facet, facet):
                pass
        self.assertEqual("pass", self.written(cell)["status"])

    def test_an_ungoverned_facet_is_a_harness_error(self):
        cell = self.cellkit.Cell(TEST_ID, client_version_detail="x", protocol_version="1", protocol_profile="p")
        with self.assertRaises(ValueError):
            with cell.check("range-efficiency", "not governed for STAC"):
                pass


if __name__ == "__main__":
    unittest.main()
