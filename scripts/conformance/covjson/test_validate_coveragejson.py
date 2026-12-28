#!/usr/bin/env python3
"""Unit tests for the CoverageJSON 1.0 conformance validator and evidence contract."""

from __future__ import annotations

import base64
import copy
import hashlib
import json
import os
import sys
import tempfile
import threading
import unittest
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import covjson_core as core  # noqa: E402
import validate_coveragejson as mod  # noqa: E402

SOURCE_SHA = "a" * 40
PRODUCER_SHA = "b" * 40
IMAGE_DIGEST = "sha256:" + ("c" * 64)
CUT_AT = "2026-12-20T00:00:00Z"


def valid_point_series(lon: float = -122.4, lat: float = 37.8, val: float = 12.5) -> dict:
    return {
        "type": "Coverage",
        "domain": {
            "type": "Domain", "domainType": "PointSeries",
            "axes": {"x": {"values": [lon]}, "y": {"values": [lat]}, "t": {"values": ["2026-05-01T00:00:00Z"]}},
            "referencing": [
                {"coordinates": ["x", "y"], "system": {"type": "GeographicCRS", "id": "http://www.opengis.net/def/crs/OGC/1.3/CRS84"}},
                {"coordinates": ["t"], "system": {"type": "TemporalRS", "calendar": "Gregorian"}},
            ],
        },
        "parameters": {"band_1": {"type": "Parameter", "description": {"en": "Coverage band 1"}, "observedProperty": {"label": {"en": "band_1"}}}},
        "ranges": {"band_1": {"type": "NdArray", "dataType": "float", "axisNames": ["t"], "shape": [1], "values": [val]}},
    }


def valid_multipoint_collection() -> dict:
    return {
        "type": "CoverageCollection", "domainType": "PointSeries",
        "parameters": {"band_1": {"type": "Parameter", "description": {"en": "Coverage band 1"}, "observedProperty": {"label": {"en": "band_1"}}}},
        "coverages": [valid_point_series(-122.4, 37.8, 10.0), valid_point_series(-122.3, 37.7, 11.0)],
    }


def valid_grid_cube() -> dict:
    return {
        "type": "Coverage",
        "domain": {
            "type": "Domain", "domainType": "Grid",
            "axes": {"x": {"values": [-122.45, -122.35]}, "y": {"values": [37.75, 37.85]}, "t": {"values": ["2026-05-01T00:00:00Z"]}},
            "referencing": [
                {"coordinates": ["x", "y"], "system": {"type": "GeographicCRS", "id": "http://www.opengis.net/def/crs/OGC/1.3/CRS84"}},
                {"coordinates": ["t"], "system": {"type": "TemporalRS", "calendar": "Gregorian"}},
            ],
        },
        "parameters": {"band_1": {"type": "Parameter", "description": {"en": "Coverage band 1"}, "observedProperty": {"label": {"en": "band_1"}}}},
        "ranges": {"band_1": {"type": "NdArray", "dataType": "float", "axisNames": ["y", "x"], "shape": [2, 2], "values": [1.0, 2.0, None, 4.0]}},
    }


class _EdrStubHandler(BaseHTTPRequestHandler):
    routes: dict[str, tuple[int, str, bytes]] = {}
    seen_auth_headers: list[str | None] = []

    def do_GET(self) -> None:  # noqa: N802
        self.__class__.seen_auth_headers.append(self.headers.get("Authorization"))
        key = "multipoint" if "/position" in self.path and "MULTIPOINT" in self.path else "position" if "/position" in self.path else "cube" if "/cube" in self.path else None
        if key is None:
            self.send_response(404)
            self.end_headers()
            return
        status, content_type, body = self.__class__.routes[key]
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, format: str, *args: object) -> None:  # noqa: A002
        return


class CoverageJsonPinTests(unittest.TestCase):
    def test_checked_in_pin_is_valid(self) -> None:
        pin = mod.load_pin()
        self.assertEqual(pin["required_tier"], "nightly")
        self.assertEqual(len(pin["sources"]["validator"]["commit_sha"]), 40)
        self.assertEqual(len(pin["governed_tests"]), 3)

    def test_validate_pin_rejects_bad_sha_duplicate_and_non_nightly(self) -> None:
        bad_sha = copy.deepcopy(mod.load_pin())
        bad_sha["sources"]["validator"]["commit_sha"] = "abc1234"
        with self.assertRaisesRegex(ValueError, "40-char SHA"):
            mod.validate_pin(bad_sha)
        dup = copy.deepcopy(mod.load_pin())
        dup["governed_tests"].append(copy.deepcopy(dup["governed_tests"][0]))
        with self.assertRaisesRegex(ValueError, "duplicate governed test_id"):
            mod.validate_pin(dup)
        non_nightly = copy.deepcopy(mod.load_pin())
        non_nightly["required_tier"] = "pr"
        with self.assertRaisesRegex(ValueError, "nightly"):
            mod.validate_pin(non_nightly)


class CoverageJsonDocumentValidationTests(unittest.TestCase):
    def test_valid_documents_pass(self) -> None:
        self.assertEqual(mod.validate_coveragejson_document(valid_point_series(), {"expected_type": "Coverage", "expected_domain_type": "PointSeries"}), [])
        self.assertEqual(mod.validate_coveragejson_document(valid_multipoint_collection(), {"expected_type": "CoverageCollection", "expected_domain_type": "PointSeries"}), [])
        self.assertEqual(mod.validate_coveragejson_document(valid_grid_cube(), {"expected_type": "Coverage", "expected_domain_type": "Grid"}), [])

    def test_rejects_honua_schema_mismatches(self) -> None:
        label_doc = valid_point_series()
        label_doc["parameters"]["band_1"]["observedProperty"]["label"] = "band_1"
        self.assertIn("i18n_invalid", {e["code"] for e in mod.validate_coveragejson_document(label_doc)})
        desc_doc = valid_point_series()
        desc_doc["parameters"]["band_1"]["description"] = "Coverage band 1"
        self.assertTrue(any(e["path"].endswith(".description") and e["code"] == "i18n_invalid" for e in mod.validate_coveragejson_document(desc_doc)))
        cal_doc = valid_point_series()
        cal_doc["domain"]["referencing"][1]["system"] = {"type": "TemporalRS", "id": "http://www.opengis.net/def/uom/ISO-8601/0/Gregorian"}
        self.assertIn("temporal_rs_calendar_invalid", {e["code"] for e in mod.validate_coveragejson_document(cal_doc)})

    def test_rejects_structural_and_strict_json_errors(self) -> None:
        self.assertIn("domain_type_mismatch", {e["code"] for e in mod.validate_coveragejson_document(valid_grid_cube(), {"expected_type": "Coverage", "expected_domain_type": "PointSeries"})})
        shape_doc = valid_grid_cube()
        shape_doc["ranges"]["band_1"]["values"] = [1.0, 2.0]
        self.assertIn("ndarray_values_length_mismatch", {e["code"] for e in mod.validate_coveragejson_document(shape_doc)})
        bool_doc = valid_point_series()
        bool_doc["ranges"]["band_1"]["values"] = [True]
        self.assertIn("ndarray_value_type", {e["code"] for e in mod.validate_coveragejson_document(bool_doc)})
        coord_doc = valid_point_series()
        coord_doc["domain"]["referencing"][0]["coordinates"] = ["lon", "lat"]
        self.assertIn("referencing_coordinate_unknown", {e["code"] for e in mod.validate_coveragejson_document(coord_doc)})
        with self.assertRaisesRegex(ValueError, "duplicate JSON key"):
            mod.parse_strict_json('{"type":"Coverage","type":"Grid"}')
        with self.assertRaisesRegex(ValueError, "non-JSON numeric constant"):
            mod.parse_strict_json('{"values":[NaN]}')
        with self.assertRaisesRegex(ValueError, "malformed JSON"):
            mod.parse_strict_json('{"type": "Coverage"')


class CoverageJsonLiveSuiteAndEvidenceTests(unittest.TestCase):
    def _serve(self, routes: dict[str, tuple[int, str, bytes]]) -> tuple[ThreadingHTTPServer, str]:
        handler = type("BoundHandler", (_EdrStubHandler,), {"routes": routes, "seen_auth_headers": []})
        server = ThreadingHTTPServer(("127.0.0.1", 0), handler)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.shutdown)
        self.addCleanup(server.server_close)
        host, port = server.server_address
        return server, f"http://{host}:{port}"

    def _valid_routes(self) -> dict[str, tuple[int, str, bytes]]:
        return {
            "position": (200, "application/prs.coveragejson+json", json.dumps(valid_point_series()).encode()),
            "multipoint": (200, "application/prs.coveragejson+json; charset=utf-8", json.dumps(valid_multipoint_collection()).encode()),
            "cube": (200, "application/prs.coveragejson+json", json.dumps(valid_grid_cube()).encode()),
        }

    def _run_suite(self, base_url: str, output_dir: Path, extra: dict | None = None) -> tuple[dict, dict, bool]:
        cfg = {
            "base_url": base_url, "collection_id": "1",
            "point_coords": "POINT(-122.4 37.8)", "multipoint_coords": "MULTIPOINT((-122.4 37.8),(-122.3 37.7))",
            "cube_bbox": "-122.5,37.7,-122.3,37.9", "output_dir": output_dir,
            "candidate_source_sha": SOURCE_SHA, "producer_source_sha": PRODUCER_SHA,
            "image_digest": IMAGE_DIGEST, "candidate_cut_at": CUT_AT,
        }
        if extra:
            cfg.update(extra)
        return mod.run_live_suite(cfg)

    def test_live_suite_emits_verifiable_evidence_without_leaking_token(self) -> None:
        server, base_url = self._serve(self._valid_routes())
        secret = "super-secret-edr-token-value"
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            with mock.patch.dict(os.environ, {"TEST_EDR_TOKEN": secret}, clear=False):
                raw_results, evidence, passed = self._run_suite(base_url, out, {"auth_token_env": "TEST_EDR_TOKEN"})
            self.assertTrue(passed)
            self.assertEqual(raw_results["result"], "pass")
            self.assertTrue(all(h == f"Bearer {secret}" for h in server.RequestHandlerClass.seen_auth_headers))  # type: ignore[attr-defined]
            for file_path in out.rglob("*"):
                if file_path.is_file():
                    self.assertNotIn(secret, file_path.read_text(encoding="utf-8"))
            with self.assertRaisesRegex(ValueError, "non-certifying"):
                mod.verify_evidence(out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json")
            verified = mod.verify_evidence(out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json", {"expected_source_sha": SOURCE_SHA, "expected_producer_sha": PRODUCER_SHA, "expected_image_digest": IMAGE_DIGEST, "max_age_seconds": 300, "allow_builtin_only": True})
            self.assertTrue(verified["verified"])
            self.assertEqual(verified["test_count"], 3)

    def test_live_suite_fails_closed_on_honua_schema_mismatch(self) -> None:
        mismatch = valid_point_series()
        mismatch["parameters"]["band_1"]["observedProperty"]["label"] = "band_1"
        mismatch["domain"]["referencing"][1]["system"] = {"type": "TemporalRS", "id": "http://www.opengis.net/def/uom/ISO-8601/0/Gregorian"}
        routes = self._valid_routes()
        routes["position"] = (200, "application/prs.coveragejson+json", json.dumps(mismatch).encode())
        _, base_url = self._serve(routes)
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            raw_results, evidence, passed = self._run_suite(base_url, out)
            self.assertFalse(passed)
            self.assertEqual(raw_results["failed_tests"], 1)
            self.assertEqual(evidence["receipt"]["facets"], {"media-schema": "fail"})
            with self.assertRaisesRegex(ValueError, "verdict is fail"):
                mod.verify_evidence(out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json", {"allow_builtin_only": True})
            self.assertEqual(mod.verify_evidence(out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json", {"allow_failed_verdict": True, "allow_builtin_only": True})["result"], "fail")

    def test_verifier_rejects_tampering_partial_and_stale(self) -> None:
        _, base_url = self._serve(self._valid_routes())
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            _, evidence, _ = self._run_suite(base_url, out)
            ev_path, raw_path = out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json"
            with self.assertRaisesRegex(ValueError, "stale"):
                mod.verify_evidence(ev_path, raw_path, {"max_age_seconds": 3600, "now": datetime.now(timezone.utc) + timedelta(hours=48), "allow_builtin_only": True})
            ev_bad = copy.deepcopy(evidence)
            del ev_bad["evidence_digest"]
            ev_path.write_text(json.dumps(ev_bad), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "missing or invalid"):
                mod.verify_evidence(ev_path, raw_path)
            ev_bad["evidence_digest"] = "sha256:" + ("0" * 64)
            ev_path.write_text(json.dumps(ev_bad), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "evidence_digest mismatch"):
                mod.verify_evidence(ev_path, raw_path)
            raw_resp = out / "raw" / "covjson10.edr.cube.grid_subset.response.json"
            raw_resp.write_text(raw_resp.read_text(encoding="utf-8") + " ", encoding="utf-8")
            ev_path.write_text(json.dumps(evidence), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "raw response digest mismatch"):
                mod.verify_evidence(ev_path, raw_path, {"allow_builtin_only": True})

    def test_verifier_rejects_partial_execution(self) -> None:
        _, base_url = self._serve(self._valid_routes())
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            _, evidence, _ = self._run_suite(base_url, out)
            ev_path, raw_path = out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json"
            raw_obj = json.loads(raw_path.read_text(encoding="utf-8"))
            raw_obj["tests"] = raw_obj["tests"][:2]
            raw_bytes = json.dumps(raw_obj, sort_keys=True).encode("utf-8")
            raw_path.write_bytes(raw_bytes)
            new_raw_digest = f"sha256:{hashlib.sha256(raw_bytes).hexdigest()}"
            evidence["raw_results_sha256"] = new_raw_digest
            evidence["receipt"]["payload_base64"] = base64.b64encode(core.canonical_json_bytes({"raw_results_sha256": new_raw_digest, "tests": []})).decode("ascii")
            evidence["evidence_digest"] = core.sha256_prefixed(core.canonical_json_bytes(evidence["receipt"]))
            ev_path.write_text(json.dumps(evidence), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "partial execution"):
                mod.verify_evidence(ev_path, raw_path, {"allow_builtin_only": True})

    def test_rejects_json_null_and_cli_accepts_negative_bbox(self) -> None:
        null_routes = {k: (200, "application/prs.coveragejson+json", b"null") for k in ("position", "multipoint", "cube")}
        _, null_url = self._serve(null_routes)
        with tempfile.TemporaryDirectory() as tmp:
            raw, _, passed = self._run_suite(null_url, Path(tmp) / "null_out")
            self.assertFalse(passed)
            self.assertEqual(raw["failed_tests"], 3)
            self.assertTrue(all(t["errors"][0]["code"] == "root_not_object" for t in raw["tests"]))
        _, ok_url = self._serve(self._valid_routes())
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "cli_out"
            rc = mod.main([
                "run", "--base-url", ok_url, "--collection-id", "1",
                "--point-coords", "POINT(-122.4 37.8)", "--multipoint-coords", "MULTIPOINT((-122.4 37.8),(-122.3 37.7))",
                "--cube-bbox=-122.5,37.7,-122.3,37.9", "--candidate-source-sha", SOURCE_SHA,
                "--producer-source-sha", PRODUCER_SHA, "--image-digest", IMAGE_DIGEST,
                "--candidate-cut-at", CUT_AT, "--output-dir", str(out),
            ])
            self.assertEqual(rc, 0)
            self.assertEqual(json.loads((out / "coveragejson-raw-results.json").read_text(encoding="utf-8"))["validator_commit_sha"], None)


    def _cli_run(self, base_url: str, out: Path, *extra: str) -> int:
        return mod.main([
            "run", "--base-url", base_url, "--collection-id", "1",
            "--point-coords", "POINT(-122.4 37.8)", "--multipoint-coords", "MULTIPOINT((-122.4 37.8),(-122.3 37.7))",
            "--cube-bbox=-122.5,37.7,-122.3,37.9", "--candidate-source-sha", SOURCE_SHA,
            "--producer-source-sha", PRODUCER_SHA, "--image-digest", IMAGE_DIGEST,
            "--candidate-cut-at", CUT_AT, "--output-dir", str(out), *extra,
        ])

    def test_nightly_dispatch_binds_the_exact_producer_run_into_the_receipt(self) -> None:
        _, ok_url = self._serve(self._valid_routes())
        dispatch = "nightly-certification-40367649673-1"
        env = {
            "GITHUB_EVENT_NAME": "workflow_dispatch", "GITHUB_REPOSITORY": "honua-io/honua-server",
            "GITHUB_WORKFLOW_REF": "honua-io/honua-server/.github/workflows/"
                                   "coveragejson-conformance-nightly.yml@refs/heads/trunk",
            "GITHUB_RUN_ID": "987654321", "GITHUB_RUN_ATTEMPT": "2",
        }
        with tempfile.TemporaryDirectory() as tmp, mock.patch.dict(os.environ, env, clear=False):
            out = Path(tmp) / "dispatched"
            self.assertEqual(self._cli_run(ok_url, out, "--nightly-dispatch-id", dispatch), 0)
            evidence = json.loads((out / "coveragejson-evidence.json").read_text(encoding="utf-8"))
        self.assertEqual(evidence["receipt"]["identity"]["producer_run"], {
            "repository": "honua-io/honua-server", "workflow": "coveragejson-conformance-nightly.yml",
            "run_id": 987654321, "run_attempt": 2, "dispatch_id": dispatch,
        })

    def test_nightly_dispatch_from_another_workflow_fails_before_any_request(self) -> None:
        server, ok_url = self._serve(self._valid_routes())
        env = {
            "GITHUB_EVENT_NAME": "workflow_dispatch", "GITHUB_REPOSITORY": "honua-io/honua-server",
            "GITHUB_WORKFLOW_REF": "honua-io/honua-server/.github/workflows/cng-conformance.yml@refs/heads/trunk",
            "GITHUB_RUN_ID": "987654321", "GITHUB_RUN_ATTEMPT": "2",
        }
        with tempfile.TemporaryDirectory() as tmp, mock.patch.dict(os.environ, env, clear=False):
            out = Path(tmp) / "refused"
            self.assertEqual(self._cli_run(ok_url, out, "--nightly-dispatch-id", "nightly-certification-1-1"), 1)
            self.assertFalse((out / "coveragejson-evidence.json").exists())
        self.assertEqual(server.RequestHandlerClass.seen_auth_headers, [])  # type: ignore[attr-defined]

    def test_workflow_declares_and_plumbs_the_nightly_dispatch_id(self) -> None:
        workflow = (Path(__file__).resolve().parents[3] / ".github" / "workflows"
                    / "coveragejson-conformance-nightly.yml").read_text(encoding="utf-8")
        dispatch = workflow.split("workflow_dispatch:", 1)[1].split("workflow_call:", 1)[0]
        call = workflow.split("workflow_call:", 1)[1].split("permissions:", 1)[0]
        self.assertIn("      nightly_dispatch_id:\n", dispatch)
        self.assertIn("      nightly_dispatch_id:\n", call)
        self.assertIn("run-name: ${{ inputs.nightly_dispatch_id && format('CoverageJSON 1.0 Conformance (Nightly) [{0}]'",
                      workflow)
        self.assertIn('ARGS+=(--nightly-dispatch-id "$NIGHTLY_DISPATCH_ID")', workflow)
        self.assertIn("validate_coveragejson.py not-run", workflow)

    def test_not_run_emits_evidence_and_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "unwired"
            rc = mod.main(["not-run", "--output-dir", str(out), "--reason", "no live target"])
            self.assertEqual(rc, 1)
            evidence = json.loads((out / "coveragejson-evidence.json").read_text(encoding="utf-8"))
        self.assertEqual(evidence["executionStatus"], "not-run")
        self.assertEqual(evidence["result"], "not-run")
        self.assertFalse(evidence["passed"])
        self.assertEqual(evidence["reason"], "no live target")

if __name__ == "__main__":
    unittest.main()
