#!/usr/bin/env python3
"""Unit tests for the CoverageJSON 1.0 conformance validator and evidence contract."""

from __future__ import annotations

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
import validate_coveragejson as mod  # noqa: E402

SOURCE_SHA = "a" * 40
PRODUCER_SHA = "b" * 40
IMAGE_DIGEST = "sha256:" + ("c" * 64)
CUT_AT = "2026-12-20T00:00:00Z"


def valid_point_series(lon: float = -122.4, lat: float = 37.8, val: float = 12.5) -> dict:
    return {
        "type": "Coverage",
        "domain": {
            "type": "Domain",
            "domainType": "PointSeries",
            "axes": {
                "x": {"values": [lon]},
                "y": {"values": [lat]},
                "t": {"values": ["2026-05-01T00:00:00Z"]},
            },
            "referencing": [
                {
                    "coordinates": ["x", "y"],
                    "system": {
                        "type": "GeographicCRS",
                        "id": "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
                    },
                },
                {
                    "coordinates": ["t"],
                    "system": {
                        "type": "TemporalRS",
                        "calendar": "Gregorian",
                    },
                },
            ],
        },
        "parameters": {
            "band_1": {
                "type": "Parameter",
                "description": {"en": "Coverage band 1"},
                "observedProperty": {"label": {"en": "band_1"}},
            }
        },
        "ranges": {
            "band_1": {
                "type": "NdArray",
                "dataType": "float",
                "axisNames": ["t"],
                "shape": [1],
                "values": [val],
            }
        },
    }


def valid_multipoint_collection() -> dict:
    return {
        "type": "CoverageCollection",
        "domainType": "PointSeries",
        "parameters": {
            "band_1": {
                "type": "Parameter",
                "description": {"en": "Coverage band 1"},
                "observedProperty": {"label": {"en": "band_1"}},
            }
        },
        "coverages": [
            valid_point_series(-122.4, 37.8, 10.0),
            valid_point_series(-122.3, 37.7, 11.0),
        ],
    }


def valid_grid_cube() -> dict:
    return {
        "type": "Coverage",
        "domain": {
            "type": "Domain",
            "domainType": "Grid",
            "axes": {
                "x": {"values": [-122.45, -122.35]},
                "y": {"values": [37.75, 37.85]},
                "t": {"values": ["2026-05-01T00:00:00Z"]},
            },
            "referencing": [
                {
                    "coordinates": ["x", "y"],
                    "system": {
                        "type": "GeographicCRS",
                        "id": "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
                    },
                },
                {
                    "coordinates": ["t"],
                    "system": {
                        "type": "TemporalRS",
                        "calendar": "Gregorian",
                    },
                },
            ],
        },
        "parameters": {
            "band_1": {
                "type": "Parameter",
                "description": {"en": "Coverage band 1"},
                "observedProperty": {"label": {"en": "band_1"}},
            }
        },
        "ranges": {
            "band_1": {
                "type": "NdArray",
                "dataType": "float",
                "axisNames": ["y", "x"],
                "shape": [2, 2],
                "values": [1.0, 2.0, None, 4.0],
            }
        },
    }


class _EdrStubHandler(BaseHTTPRequestHandler):
    routes: dict[str, tuple[int, str, bytes]] = {}
    seen_auth_headers: list[str | None] = []

    def do_GET(self) -> None:  # noqa: N802
        self.__class__.seen_auth_headers.append(self.headers.get("Authorization"))
        if "/position" in self.path and "MULTIPOINT" in self.path:
            key = "multipoint"
        elif "/position" in self.path:
            key = "position"
        elif "/cube" in self.path:
            key = "cube"
        else:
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
        self.assertEqual(len(pin["sources"]["specification"]["commit_sha"]), 40)
        self.assertEqual(len(pin["governed_tests"]), 3)

    def test_validate_pin_rejects_non_full_sha(self) -> None:
        pin = copy.deepcopy(mod.load_pin())
        pin["sources"]["validator"]["commit_sha"] = "abc1234"
        with self.assertRaisesRegex(ValueError, "40-char SHA"):
            mod.validate_pin(pin)

    def test_validate_pin_rejects_duplicate_test_ids(self) -> None:
        pin = copy.deepcopy(mod.load_pin())
        pin["governed_tests"].append(copy.deepcopy(pin["governed_tests"][0]))
        with self.assertRaisesRegex(ValueError, "duplicate governed test_id"):
            mod.validate_pin(pin)

    def test_validate_pin_rejects_non_nightly_tier(self) -> None:
        pin = copy.deepcopy(mod.load_pin())
        pin["required_tier"] = "pr"
        with self.assertRaisesRegex(ValueError, "nightly"):
            mod.validate_pin(pin)


class CoverageJsonDocumentValidationTests(unittest.TestCase):
    def test_valid_point_series_passes(self) -> None:
        errors = mod.validate_coveragejson_document(
            valid_point_series(),
            expected_type="Coverage",
            expected_domain_type="PointSeries",
        )
        self.assertEqual(errors, [])

    def test_valid_multipoint_collection_passes(self) -> None:
        errors = mod.validate_coveragejson_document(
            valid_multipoint_collection(),
            expected_type="CoverageCollection",
            expected_domain_type="PointSeries",
        )
        self.assertEqual(errors, [])

    def test_valid_grid_cube_passes(self) -> None:
        errors = mod.validate_coveragejson_document(
            valid_grid_cube(),
            expected_type="Coverage",
            expected_domain_type="Grid",
        )
        self.assertEqual(errors, [])

    def test_rejects_plain_string_observed_property_label(self) -> None:
        doc = valid_point_series()
        doc["parameters"]["band_1"]["observedProperty"]["label"] = "band_1"
        errors = mod.validate_coveragejson_document(doc, expected_type="Coverage", expected_domain_type="PointSeries")
        codes = {e["code"] for e in errors}
        self.assertIn("i18n_invalid", codes)

    def test_rejects_plain_string_parameter_description(self) -> None:
        doc = valid_point_series()
        doc["parameters"]["band_1"]["description"] = "Coverage band 1"
        errors = mod.validate_coveragejson_document(doc)
        self.assertTrue(any(e["path"].endswith(".description") and e["code"] == "i18n_invalid" for e in errors))

    def test_rejects_temporal_rs_missing_calendar(self) -> None:
        doc = valid_point_series()
        doc["domain"]["referencing"][1]["system"] = {
            "type": "TemporalRS",
            "id": "http://www.opengis.net/def/uom/ISO-8601/0/Gregorian",
        }
        errors = mod.validate_coveragejson_document(doc)
        self.assertIn("temporal_rs_calendar_invalid", {e["code"] for e in errors})

    def test_rejects_domain_type_mismatch(self) -> None:
        errors = mod.validate_coveragejson_document(
            valid_grid_cube(),
            expected_type="Coverage",
            expected_domain_type="PointSeries",
        )
        self.assertIn("domain_type_mismatch", {e["code"] for e in errors})

    def test_rejects_ndarray_shape_value_mismatch(self) -> None:
        doc = valid_grid_cube()
        doc["ranges"]["band_1"]["values"] = [1.0, 2.0]
        errors = mod.validate_coveragejson_document(doc)
        self.assertIn("ndarray_values_length_mismatch", {e["code"] for e in errors})

    def test_rejects_boolean_in_float_values(self) -> None:
        doc = valid_point_series()
        doc["ranges"]["band_1"]["values"] = [True]
        errors = mod.validate_coveragejson_document(doc)
        self.assertIn("ndarray_value_type", {e["code"] for e in errors})

    def test_rejects_unknown_referencing_coordinate(self) -> None:
        doc = valid_point_series()
        doc["domain"]["referencing"][0]["coordinates"] = ["lon", "lat"]
        errors = mod.validate_coveragejson_document(doc)
        self.assertIn("referencing_coordinate_unknown", {e["code"] for e in errors})

    def test_strict_json_rejects_duplicate_keys_and_nan(self) -> None:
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
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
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

    def _run_suite(self, base_url: str, output_dir: Path, **kwargs: object) -> tuple[dict, dict, bool]:
        return mod.run_live_suite(
            base_url=base_url,
            collection_id="1",
            point_coords="POINT(-122.4 37.8)",
            multipoint_coords="MULTIPOINT((-122.4 37.8),(-122.3 37.7))",
            cube_bbox="-122.5,37.7,-122.3,37.9",
            output_dir=output_dir,
            candidate_source_sha=SOURCE_SHA,
            producer_source_sha=PRODUCER_SHA,
            image_digest=IMAGE_DIGEST,
            candidate_cut_at=CUT_AT,
            **kwargs,  # type: ignore[arg-type]
        )

    def test_live_suite_emits_verifiable_evidence_without_leaking_token(self) -> None:
        server, base_url = self._serve(self._valid_routes())
        secret = "super-secret-edr-token-value"
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            with mock.patch.dict(os.environ, {"TEST_EDR_TOKEN": secret}, clear=False):
                raw_results, evidence, passed = self._run_suite(base_url, out, auth_token_env="TEST_EDR_TOKEN")

            self.assertTrue(passed)
            self.assertEqual(raw_results["result"], "pass")
            self.assertEqual(evidence["receipt"]["result"], "pass")
            self.assertTrue(all(h == f"Bearer {secret}" for h in server.RequestHandlerClass.seen_auth_headers))  # type: ignore[attr-defined]
            for file_path in out.rglob("*"):
                if file_path.is_file():
                    self.assertNotIn(secret, file_path.read_text(encoding="utf-8"))

            verified = mod.verify_evidence(
                out / "coveragejson-evidence.json",
                out / "coveragejson-raw-results.json",
                expected_source_sha=SOURCE_SHA,
                expected_producer_sha=PRODUCER_SHA,
                expected_image_digest=IMAGE_DIGEST,
                max_age_seconds=300,
            )
            self.assertTrue(verified["verified"])
            self.assertEqual(verified["test_count"], 3)

    def test_live_suite_fails_closed_on_current_honua_schema_mismatch(self) -> None:
        mismatch = valid_point_series()
        mismatch["parameters"]["band_1"]["observedProperty"]["label"] = "band_1"
        mismatch["domain"]["referencing"][1]["system"] = {
            "type": "TemporalRS",
            "id": "http://www.opengis.net/def/uom/ISO-8601/0/Gregorian",
        }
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
                mod.verify_evidence(out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json")
            diag = mod.verify_evidence(
                out / "coveragejson-evidence.json",
                out / "coveragejson-raw-results.json",
                allow_failed_verdict=True,
            )
            self.assertEqual(diag["result"], "fail")

    def test_verifier_rejects_missing_and_tampered_digest(self) -> None:
        _, base_url = self._serve(self._valid_routes())
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            self._run_suite(base_url, out)
            ev_path = out / "coveragejson-evidence.json"
            raw_path = out / "coveragejson-raw-results.json"

            ev = json.loads(ev_path.read_text(encoding="utf-8"))
            del ev["evidence_digest"]
            ev_path.write_text(json.dumps(ev), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "evidence_digest is missing or invalid"):
                mod.verify_evidence(ev_path, raw_path)

            ev["evidence_digest"] = "sha256:" + ("0" * 64)
            ev_path.write_text(json.dumps(ev), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "evidence_digest mismatch"):
                mod.verify_evidence(ev_path, raw_path)

    def test_verifier_rejects_tampered_raw_response_file(self) -> None:
        _, base_url = self._serve(self._valid_routes())
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            self._run_suite(base_url, out)
            raw_resp = out / "raw" / "covjson10.edr.cube.grid_subset.response.json"
            raw_resp.write_text(raw_resp.read_text(encoding="utf-8") + " ", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "raw response digest mismatch"):
                mod.verify_evidence(out / "coveragejson-evidence.json", out / "coveragejson-raw-results.json")

    def test_verifier_rejects_partial_execution_and_stale_evidence(self) -> None:
        _, base_url = self._serve(self._valid_routes())
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "out"
            _, evidence, _ = self._run_suite(base_url, out)
            ev_path = out / "coveragejson-evidence.json"
            raw_path = out / "coveragejson-raw-results.json"

            future = datetime.now(timezone.utc) + timedelta(hours=48)
            with self.assertRaisesRegex(ValueError, "stale"):
                mod.verify_evidence(ev_path, raw_path, max_age_seconds=3600, now=future)

            raw_obj = json.loads(raw_path.read_text(encoding="utf-8"))
            raw_obj["tests"] = raw_obj["tests"][:2]
            raw_bytes = json.dumps(raw_obj, sort_keys=True).encode("utf-8")
            raw_path.write_bytes(raw_bytes)
            new_raw_digest = f"sha256:{hashlib.sha256(raw_bytes).hexdigest()}"
            evidence["raw_results_sha256"] = new_raw_digest
            evidence["receipt"]["payload_base64"] = mod.base64.b64encode(
                mod.canonical_json_bytes({"raw_results_sha256": new_raw_digest, "tests": []})
            ).decode("ascii")
            evidence["evidence_digest"] = mod._compute_receipt_digest(evidence["receipt"])
            ev_path.write_text(json.dumps(evidence), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "partial execution"):
                mod.verify_evidence(ev_path, raw_path)


if __name__ == "__main__":
    unittest.main()
