from __future__ import annotations

import base64
import hashlib
import hmac
import http.server
import importlib.util
import json
import math
import sys
import tempfile
import threading
import time
import unittest
import urllib.parse
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
RUNNER_PATH = Path(__file__).with_name("run-fixture-expansion-v2.py")
SPEC = importlib.util.spec_from_file_location("run_fixture_expansion_v2", RUNNER_PATH)
assert SPEC is not None and SPEC.loader is not None
runner = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = runner
SPEC.loader.exec_module(runner)

VALID_SHA = "a" * 40
VALID_DIGEST = "sha256:" + "b" * 64
VALID_CUT = "2026-12-27T18:00:00Z"
SIGNING_KEY = "client-compat-certification-signing-key-2026-wave-1"
LIVE_ITEMS_ETAG = '"live-items-rev-7"'
BAD_REQUEST_TOKENS = ("crs=", "limit=-1", "bbox=not-a-bbox", "limit=1000000")
INVERTED_BBOX_TOKEN = "bbox=-123,40,-122,37"
OUT_OF_RANGE_BBOX_TOKEN = "bbox=-200,-95,200,95"
PMTILES_CANONICAL_PATH = "/api/v1/tiles/pmtiles/pmtiles/test_service/0/WebMercatorQuad.pmtiles"
EARTH_RADIUS_M = 6378137.0
SEED_POINTS = (
    ("alpha", -122.4900, 37.7100),
    ("beta", -122.4750, 37.7200),
    ("gamma", -122.4600, 37.7300),
    ("delta", -122.4450, 37.7400),
    ("epsilon", -122.4300, 37.7500),
    ("zeta", -122.4150, 37.7600),
    ("eta", -122.4000, 37.7700),
    ("theta", -122.3850, 37.7800),
    ("iota", -122.3700, 37.7900),
)
PMTILES_PAYLOAD = b"PMTiles\x03" + bytes(range(248))
MAX_RECORD_COUNT = 5


def _project_3857(lon: float, lat: float) -> tuple[float, float]:
    x = EARTH_RADIUS_M * math.radians(lon)
    y = EARTH_RADIUS_M * math.log(math.tan(math.pi / 4.0 + math.radians(lat) / 2.0))
    return x, y


def _verify_hs256_claims(auth_header: str) -> dict[str, Any] | None:
    if not auth_header.startswith("Bearer "):
        return None
    parts = auth_header.removeprefix("Bearer ").split(".")
    if len(parts) != 3:
        return None
    signing_input = f"{parts[0]}.{parts[1]}".encode("ascii")
    expected_sig = base64.urlsafe_b64encode(
        hmac.new(SIGNING_KEY.encode("utf-8"), signing_input, hashlib.sha256).digest()
    ).rstrip(b"=").decode("ascii")
    if not hmac.compare_digest(expected_sig, parts[2]):
        return None
    padded = parts[1] + "=" * (-len(parts[1]) % 4)
    claims = json.loads(base64.urlsafe_b64decode(padded))
    return claims if claims.get("exp", 0) > time.time() else None


def _seed_geojson_features(limit: int, axis_order: str = "lon-lat") -> list[dict[str, Any]]:
    rows = []
    for idx, (name, lon, lat) in enumerate(SEED_POINTS[:limit], start=1):
        coords = [lat, lon] if axis_order == "lat-lon" else [lon, lat]
        rows.append({
            "type": "Feature",
            "id": idx,
            "geometry": {"type": "Point", "coordinates": coords},
            "properties": {"name": name},
        })
    return rows


def _wfs_gml_body(
    axis_order: str = "lat-lon",
    points: tuple[tuple[str, float, float], ...] | None = None,
) -> bytes:
    selected = SEED_POINTS[:5] if points is None else points
    members = []
    for idx, (name, lon, lat) in enumerate(selected, start=1):
        first, second = (lon, lat) if axis_order == "lon-lat" else (lat, lon)
        members.append(
            f'<wfs:member><app:Feature gml:id="f_{idx}">'
            f'<app:name>{name}</app:name>'
            f'<gml:Point srsName="urn:ogc:def:crs:EPSG::4326">'
            f'<gml:pos srsDimension="2">{first} {second}</gml:pos>'
            f"</gml:Point></app:Feature></wfs:member>"
        )
    xml = (
        '<?xml version="1.0" encoding="UTF-8"?>'
        '<wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs/2.0" '
        'xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:app="https://honua.io/app">'
        + "".join(members)
        + "</wfs:FeatureCollection>"
    )
    return xml.encode("utf-8")


def _featureserver_projected_body(offset_m: float = 0.0) -> bytes:
    features = []
    for idx, (name, lon, lat) in enumerate(SEED_POINTS, start=1):
        x, y = _project_3857(lon, lat)
        features.append({
            "attributes": {"objectid": idx, "name": name},
            "geometry": {"x": x + offset_m, "y": y},
        })
    payload = {
        "spatialReference": {"wkid": 102100, "latestWkid": 3857},
        "features": features,
        "exceededTransferLimit": False,
    }
    return json.dumps(payload).encode("utf-8")


def _featureserver_limited_body(faults: dict[str, Any]) -> bytes:
    count = MAX_RECORD_COUNT + 1 if faults.get("exceed_max_record_count") else MAX_RECORD_COUNT
    features = [
        {"attributes": {"objectid": idx, "name": name}, "geometry": {"x": lon, "y": lat}}
        for idx, (name, lon, lat) in enumerate(SEED_POINTS[:count], start=1)
    ]
    payload: dict[str, Any] = {"features": features}
    if not faults.get("omit_transfer_limit"):
        payload["exceededTransferLimit"] = not faults.get("false_transfer_limit", False)
    return json.dumps(payload).encode("utf-8")


def _feature_content_etag(feature: dict[str, Any]) -> str:
    canonical = json.dumps(feature, sort_keys=True, separators=(",", ":")).encode("utf-8")
    return f'"{hashlib.sha256(canonical).hexdigest()[:16]}"'


class MockFixtureServer:
    def __init__(self, faults: dict[str, Any] | None = None) -> None:
        self.faults = dict(faults or {})
        self.lock = threading.Lock()
        self.next_oid = 2
        self.idempotency_map: dict[str, dict[str, Any]] = {}
        self.editable_items: list[dict[str, Any]] = [{
            "type": "Feature",
            "id": 1,
            "geometry": {"type": "Point", "coordinates": [-122.42, 37.76]},
            "properties": {"name": "a"},
        }]
        self.edit_etag = _feature_content_etag(self.editable_items[0])

    def handle(
        self, handler: http.server.BaseHTTPRequestHandler, body: bytes
    ) -> tuple[int, dict[str, str], bytes]:
        headers = {k: v for k, v in handler.headers.items()}
        path = handler.path
        if path.startswith("/api/v1/admin/services"):
            return self._admin(headers)
        if path.startswith("/edr/"):
            return self._edr(path)
        if path == PMTILES_CANONICAL_PATH:
            return self._pmtiles(headers)
        if path.startswith("/ogc/features/collections/10/"):
            return self._editable_ogc(handler, headers, body)
        if path.startswith("/rest/services/test_service/FeatureServer/10/applyEdits"):
            return self._apply_edits(headers, body)
        if path.startswith("/ogc/services/test_service/wfs"):
            return self._wfs(path)
        if path.startswith("/rest/services/test_service/FeatureServer/0"):
            return self._featureserver_zero(path)
        return self._ogc_zero(handler.command, path, headers)

    def _admin(self, headers: dict[str, str]) -> tuple[int, dict[str, str], bytes]:
        if self.faults.get("leak_admin"):
            return 401, {}, b"System.Exception: Npgsql connection string leaked"
        if self.faults.get("echo_credential") and "Authorization" in headers:
            leaked = headers["Authorization"].encode("utf-8")
            return 401, {}, b'{"title":"Invalid token ' + leaked + b'"}'
        claims = _verify_hs256_claims(headers.get("Authorization", ""))
        if claims is None:
            return 401, {}, b'{"title":"Unauthorized","status":401}'
        return 403, {}, b'{"title":"Forbidden","status":403}'

    def _edr(self, path: str) -> tuple[int, dict[str, str], bytes]:
        if not path.startswith("/edr/collections/2000/"):
            return 404, {}, b'{"title":"Not Found","status":404}'
        return 400, {}, b'{"title":"Bad Request","status":400}'

    def _pmtiles(self, headers: dict[str, str]) -> tuple[int, dict[str, str], bytes]:
        total = len(PMTILES_PAYLOAD)
        rng = headers.get("Range", "")
        if "999999999" in rng:
            hdrs = {} if self.faults.get("missing_416_range") else {"Content-Range": f"bytes */{total}"}
            return 416, hdrs, b""
        if rng.startswith("bytes="):
            start_s, end_s = rng.removeprefix("bytes=").split("-", 1)
            start, end = int(start_s), int(end_s)
            chunk = PMTILES_PAYLOAD[start : end + 1]
            if self.faults.get("bad_range_slice"):
                chunk = b"X" * len(chunk)
            if self.faults.get("truncate_range"):
                chunk = chunk[:4]
            hdrs = {"Content-Type": "application/octet-stream"}
            if not self.faults.get("missing_206_range"):
                hdrs["Content-Range"] = f"bytes {start}-{end}/{total}"
            return 206, hdrs, chunk
        return 200, {"Content-Type": "application/octet-stream"}, PMTILES_PAYLOAD

    def _wfs(self, path: str) -> tuple[int, dict[str, str], bytes]:
        axis_order = "lon-lat" if self.faults.get("swap_crs02") else "lat-lon"
        query = urllib.parse.parse_qs(urllib.parse.urlsplit(path).query)
        bbox_raw = (query.get("BBOX") or query.get("bbox") or [None])[0]
        points: tuple[tuple[str, float, float], ...] | None = None
        if bbox_raw:
            nums = [float(part) for part in bbox_raw.split(",")[:4]]
            if self.faults.get("lon_first_crs02_bbox"):
                min_lon, min_lat, max_lon, max_lat = nums
            else:
                min_lat, min_lon, max_lat, max_lon = nums
            points = tuple(
                row for row in SEED_POINTS
                if min_lat <= row[2] <= max_lat and min_lon <= row[1] <= max_lon
            )
        return 200, {"Content-Type": "application/gml+xml; version=3.2"}, _wfs_gml_body(axis_order, points)

    def _featureserver_zero(self, path: str) -> tuple[int, dict[str, str], bytes]:
        if "/query" not in path:
            if self.faults.get("missing_layer_metadata"):
                return 500, {"Content-Type": "application/json"}, b'{"error":"metadata unavailable"}'
            body = json.dumps({"id": 0, "maxRecordCount": MAX_RECORD_COUNT}).encode("utf-8")
            return 200, {"Content-Type": "application/json"}, body
        if "returnCountOnly=true" in path:
            if self.faults.get("missing_layer_count"):
                return 500, {"Content-Type": "application/json"}, b'{"error":"count unavailable"}'
            return 200, {"Content-Type": "application/json"}, json.dumps({"count": len(SEED_POINTS)}).encode("utf-8")
        if "outSR=3857" in path:
            offset = float(self.faults.get("crs03_offset_m", 0.0))
            return 200, {"Content-Type": "application/json"}, _featureserver_projected_body(offset)
        return 200, {"Content-Type": "application/json"}, _featureserver_limited_body(self.faults)

    def _ogc_collection_payload(self, features: list[dict[str, Any]], matched: int, links: list[dict[str, Any]]) -> bytes:
        return json.dumps({
            "type": "FeatureCollection",
            "features": features,
            "numberMatched": matched,
            "numberReturned": len(features),
            "links": links,
        }).encode("utf-8")

    def _ogc_zero(
        self, command: str, path: str, headers: dict[str, str]
    ) -> tuple[int, dict[str, str], bytes]:
        if INVERTED_BBOX_TOKEN in path and not self.faults.get("accept_inverted_bbox"):
            return 400, {"Content-Type": "application/problem+json"}, b'{"title":"Invalid bbox","status":400}'
        if OUT_OF_RANGE_BBOX_TOKEN in path and not self.faults.get("accept_out_of_range_bbox"):
            return 400, {"Content-Type": "application/problem+json"}, b'{"title":"Out of range bbox","status":400}'
        if any(token in path for token in BAD_REQUEST_TOKENS):
            return 400, {"Content-Type": "application/problem+json"}, b'{"title":"Bad Request","status":400}'
        if headers.get("If-None-Match") == LIVE_ITEMS_ETAG:
            body = b'{"unexpected":true}' if self.faults.get("nonempty_304") else b""
            return 304, {"ETag": LIVE_ITEMS_ETAG}, body
        if "offset=999999" in path:
            links = [{"rel": "next", "href": "/next"}] if self.faults.get("lim03_next_link") else []
            return 200, {"Content-Type": "application/geo+json"}, self._ogc_collection_payload([], len(SEED_POINTS), links)
        if "bbox=179.5" in path:
            feats = _seed_geojson_features(1) if self.faults.get("wrap_crs05") else []
            return 200, {"Content-Type": "application/geo+json"}, self._ogc_collection_payload(feats, len(feats), [])
        limit = 1 if "limit=1" in path else 5
        axis_order = "lat-lon" if self.faults.get("swap_crs01") else "lon-lat"
        feats = _seed_geojson_features(limit, axis_order=axis_order)
        hdrs = {"Content-Type": "application/geo+json", "ETag": LIVE_ITEMS_ETAG}
        if command == "GET" and self.faults.get("head_etag_only"):
            hdrs.pop("ETag", None)
        if command == "HEAD" and self.faults.get("head_etag_mismatch"):
            hdrs["ETag"] = '"different-head-etag"'
        return 200, hdrs, self._ogc_collection_payload(feats, len(SEED_POINTS), [])

    def _editable_ogc(
        self, handler: http.server.BaseHTTPRequestHandler, headers: dict[str, str], body: bytes
    ) -> tuple[int, dict[str, str], bytes]:
        command, path = handler.command, handler.path
        with self.lock:
            if command == "GET" and "/items/" not in path:
                matched = len(self.editable_items) + (1 if self.faults.get("truncate_editable_snapshot") else 0)
                payload = self._ogc_collection_payload(list(self.editable_items), matched, [])
                return 200, {"Content-Type": "application/geo+json", "ETag": LIVE_ITEMS_ETAG}, payload
            if command == "GET" and path.endswith("/items/1"):
                return 200, {"Content-Type": "application/geo+json", "ETag": self.edit_etag}, json.dumps(self.editable_items[0]).encode("utf-8")
            if command == "PUT" and path.endswith("/items/1"):
                return self._handle_editable_put(headers, body)
        return 404, {}, b'{"title":"Not Found"}'

    def _handle_editable_put(
        self, headers: dict[str, str], body: bytes
    ) -> tuple[int, dict[str, str], bytes]:
        parsed = json.loads(body.decode("utf-8"))
        if headers.get("If-Match") != self.edit_etag:
            if self.faults.get("mutate_on_412"):
                self.editable_items[0] = parsed
                self.edit_etag = _feature_content_etag(parsed)
            return 412, {}, b'{"title":"Precondition Failed"}'
        if parsed.get("type") != "Feature" or "properties" not in parsed:
            return 400, {}, b'{"title":"Invalid Feature"}'
        if self.faults.get("drop_put_write"):
            return 200, {}, b'{"status":"updated"}'
        self.editable_items[0] = parsed
        self.edit_etag = _feature_content_etag(parsed)
        return 200, {"ETag": self.edit_etag}, b'{"status":"updated"}'

    def _apply_edits(
        self, headers: dict[str, str], body: bytes
    ) -> tuple[int, dict[str, str], bytes]:
        parsed = json.loads(body.decode("utf-8"))
        deletes = parsed.get("deletes") or []
        if deletes:
            with self.lock:
                delete_ids = {str(oid) for oid in deletes}
                self.editable_items = [item for item in self.editable_items if str(item.get("id")) not in delete_ids]
                resp = {"deleteResults": [{"objectId": oid, "success": True} for oid in deletes]}
                return 200, {"Content-Type": "application/json"}, json.dumps(resp).encode("utf-8")
        adds = parsed.get("adds") or []
        has_invalid = any("rings" in (item.get("geometry") or {}) for item in adds)
        with self.lock:
            if has_invalid:
                if self.faults.get("partial_rollback"):
                    self._insert_add(adds[0])
                return 400, {"Content-Type": "application/json"}, b'{"title":"Invalid geometry"}'
            key = headers.get("Idempotency-Key", "")
            if key and key in self.idempotency_map and not self.faults.get("duplicate_retry"):
                return 200, {"Content-Type": "application/json"}, json.dumps(self.idempotency_map[key]).encode("utf-8")
            results = [{"objectId": self._insert_add(item), "success": True} for item in adds]
            resp = {"addResults": results}
            if key:
                self.idempotency_map[key] = resp
            return 200, {"Content-Type": "application/json"}, json.dumps(resp).encode("utf-8")

    def _insert_add(self, item: dict[str, Any]) -> int:
        oid = self.next_oid
        self.next_oid += 1
        geom = item.get("geometry") or {}
        self.editable_items.append({
            "type": "Feature",
            "id": oid,
            "geometry": {"type": "Point", "coordinates": [geom.get("x", 0.0), geom.get("y", 0.0)]},
            "properties": dict(item.get("attributes") or {}),
        })
        return oid


def _empty_collection_stub(
    handler: http.server.BaseHTTPRequestHandler, body: bytes
) -> tuple[int, dict[str, str], bytes]:
    headers = {k: v for k, v in handler.headers.items()}
    path = handler.path
    if path.startswith("/api/v1/admin/services"):
        return MockFixtureServer()._admin(headers)
    if path.startswith("/edr/"):
        return 400, {}, b'{"title":"Bad Request","status":400}'
    if path == PMTILES_CANONICAL_PATH:
        rng = headers.get("Range", "")
        if "999999999" in rng:
            return 416, {}, b""
        return (206, {}, b"short") if rng else (200, {}, b"short")
    if any(token in path for token in BAD_REQUEST_TOKENS):
        return 400, {}, b'{"title":"Bad Request","status":400}'
    if handler.command == "POST" and b"rings" in body:
        return 400, {}, b'{"title":"Invalid geometry"}'
    if headers.get("If-None-Match") == LIVE_ITEMS_ETAG:
        return 304, {"ETag": LIVE_ITEMS_ETAG}, b""
    return 200, {"ETag": LIVE_ITEMS_ETAG}, b'{"type":"FeatureCollection","features":[]}'


def _make_handler(responder, head_body_mode: str = "omit"):
    class Handler(http.server.BaseHTTPRequestHandler):
        def _respond(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            body = self.rfile.read(length) if length > 0 else b""
            code, extra_headers, payload = responder(self, body)
            self.send_response(code)
            for key, val in extra_headers.items():
                self.send_header(key, val)
            if code != 304 or payload:
                self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            if self.command != "HEAD" or head_body_mode == "emit":
                self.wfile.write(payload)

        do_GET = _respond
        do_HEAD = _respond
        do_POST = _respond
        do_PUT = _respond

        def log_message(self, format: str, *args: object) -> None:
            return

    return Handler


class RunFixtureExpansionV2Tests(unittest.TestCase):
    def _start_server(
        self, responder, head_body_mode: str = "omit"
    ) -> tuple[http.server.ThreadingHTTPServer, str]:
        server = http.server.ThreadingHTTPServer(
            ("127.0.0.1", 0), _make_handler(responder, head_body_mode=head_body_mode)
        )
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.shutdown)
        self.addCleanup(server.server_close)
        port = server.server_address[1]
        return server, f"http://127.0.0.1:{port}"

    def _run_families(
        self,
        responder,
        families: set[str],
        extra_opts: dict[str, Any] | None = None,
    ) -> tuple[dict[str, Any], bool]:
        _, base_url = self._start_server(responder)
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        opts = {"families": families, "oidc_signing_key": SIGNING_KEY, **(extra_opts or {})}
        return runner.run_harness(REPO_ROOT, target, opts)

    def test_full_tranche2_run_and_verify_passes(self) -> None:
        mock = MockFixtureServer()
        _, base_url = self._start_server(mock.handle)
        with tempfile.TemporaryDirectory() as tmp:
            receipt_path = Path(tmp) / "receipt.json"
            rc = runner.main([
                "run",
                "--base-url", base_url,
                "--source-sha", VALID_SHA,
                "--image-digest", VALID_DIGEST,
                "--cut-at", VALID_CUT,
                "--oidc-signing-key", SIGNING_KEY,
                "--output", str(receipt_path),
            ])
            self.assertEqual(rc, 0)
            receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
            self.assertEqual(receipt["summary"]["total"], 24)
            self.assertEqual(receipt["summary"]["passed"], 24)
            self.assertEqual(receipt["summary"]["failed"], 0)
            verify_rc = runner.main([
                "verify",
                "--receipt", str(receipt_path),
                "--expected-source-sha", VALID_SHA,
                "--expected-image-digest", VALID_DIGEST,
                "--require-all-tranche2",
            ])
            self.assertEqual(verify_rc, 0)
            self.assertEqual(len(mock.editable_items), 1)
            self.assertEqual(mock.editable_items[0]["properties"]["name"], "a")

    def test_empty_collection_stub_fails_invariant_cases(self) -> None:
        _, base_url = self._start_server(_empty_collection_stub)
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        receipt, ok = runner.run_harness(REPO_ROOT, target, {"oidc_signing_key": SIGNING_KEY})
        self.assertFalse(ok)
        by_id = {row["id"]: row for row in receipt["results"]}
        must_fail = (
            "FIX2-CRS-01",
            "FIX2-CRS-02",
            "FIX2-CRS-03",
            "FIX2-CRS-05",
            "FIX2-LIM-01",
            "FIX2-LIM-03",
            "FIX2-HTTP-01",
            "FIX2-HTTP-02",
            "FIX2-HTTP-04",
            "FIX2-REC-01",
            "FIX2-REC-02",
        )
        for cid in must_fail:
            self.assertEqual(by_id[cid]["status"], "fail", f"{cid} unexpectedly passed: {by_id[cid]}")

    def test_crs_axis_order_and_reprojection_violations_fail(self) -> None:
        fault_cases = (
            ("FIX2-CRS-01", {"swap_crs01": True}),
            ("FIX2-CRS-02", {"swap_crs02": True}),
            ("FIX2-CRS-02", {"lon_first_crs02_bbox": True}),
            ("FIX2-CRS-03", {"crs03_offset_m": 2.0}),
            ("FIX2-CRS-05", {"wrap_crs05": True}),
        )
        for cid, faults in fault_cases:
            receipt, ok = self._run_families(MockFixtureServer(faults).handle, {"crs-axis"})
            by_id = {row["id"]: row for row in receipt["results"]}
            self.assertFalse(ok, f"{cid} with {faults}")
            self.assertEqual(by_id[cid]["status"], "fail", by_id[cid])

        overflow_err = runner.PROBES._check_projected_point((0.0, 1e12), None, 0.5)
        self.assertIsNotNone(overflow_err)

    def test_limits_invariants_reject_missing_truncation_and_next_link(self) -> None:
        fault_cases = (
            ("FIX2-LIM-01", {"omit_transfer_limit": True}),
            ("FIX2-LIM-01", {"false_transfer_limit": True}),
            ("FIX2-LIM-01", {"missing_layer_metadata": True}),
            ("FIX2-LIM-01", {"missing_layer_count": True}),
            ("FIX2-LIM-01", {"exceed_max_record_count": True}),
            ("FIX2-LIM-03", {"lim03_next_link": True}),
            ("FIX2-LIM-05", {"accept_inverted_bbox": True}),
            ("FIX2-LIM-05", {"accept_out_of_range_bbox": True}),
        )
        for cid, faults in fault_cases:
            receipt, ok = self._run_families(MockFixtureServer(faults).handle, {"limits"})
            by_id = {row["id"]: row for row in receipt["results"]}
            self.assertFalse(ok, f"{cid} with {faults}")
            self.assertEqual(by_id[cid]["status"], "fail", by_id[cid])

        no_meta_err = runner.PROBES._validate_limit_payload(
            {"features": [{}], "exceededTransferLimit": True}, None, None
        )
        self.assertIsNotNone(no_meta_err)

    def test_http_range_head_and_conditional_violations_fail(self) -> None:
        fault_cases = (
            ("FIX2-HTTP-01", {"missing_206_range": True}),
            ("FIX2-HTTP-01", {"truncate_range": True}),
            ("FIX2-HTTP-01", {"bad_range_slice": True}),
            ("FIX2-HTTP-02", {"head_etag_mismatch": True}),
            ("FIX2-HTTP-02", {"head_etag_only": True}),
            ("FIX2-HTTP-03", {"nonempty_304": True}),
            ("FIX2-HTTP-04", {"missing_416_range": True}),
            ("FIX2-HTTP-05", {"mutate_on_412": True}),
        )
        for cid, faults in fault_cases:
            receipt, ok = self._run_families(
                MockFixtureServer(faults).handle, {"range-conditional-http"}
            )
            by_id = {row["id"]: row for row in receipt["results"]}
            self.assertFalse(ok, f"{cid} with {faults}")
            self.assertEqual(by_id[cid]["status"], "fail", by_id[cid])

        _, base_url = self._start_server(MockFixtureServer().handle, head_body_mode="emit")
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        head_receipt, head_ok = runner.run_harness(
            REPO_ROOT, target, {"families": {"range-conditional-http"}, "oidc_signing_key": SIGNING_KEY}
        )
        self.assertFalse(head_ok)
        head_by_id = {row["id"]: row for row in head_receipt["results"]}
        self.assertEqual(head_by_id["FIX2-HTTP-02"]["status"], "fail", head_by_id["FIX2-HTTP-02"])

    def test_recovery_duplicate_retry_and_partial_rollback_fail(self) -> None:
        fault_cases = (
            ("FIX2-REC-01", {"duplicate_retry": True}),
            ("FIX2-REC-02", {"partial_rollback": True}),
            ("FIX2-REC-02", {"truncate_editable_snapshot": True}),
            ("FIX2-REC-03", {"drop_put_write": True}),
        )
        for cid, faults in fault_cases:
            receipt, ok = self._run_families(MockFixtureServer(faults).handle, {"recovery"})
            by_id = {row["id"]: row for row in receipt["results"]}
            self.assertFalse(ok, f"{cid} with {faults}")
            self.assertEqual(by_id[cid]["status"], "fail", by_id[cid])

    def test_missing_bearer_tokens_fails_explicitly(self) -> None:
        _, base_url = self._start_server(MockFixtureServer().handle)
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        receipt, ok = runner.run_harness(REPO_ROOT, target, {"families": {"auth-denial"}})
        self.assertFalse(ok)
        by_id = {row["id"]: row for row in receipt["results"]}
        for cid in ("FIX2-AUTH-03", "FIX2-AUTH-04", "FIX2-AUTH-05"):
            self.assertEqual(by_id[cid]["status"], "fail")
            self.assertIn("missing bearer token", by_id[cid]["error"])

    def test_denial_secret_leak_and_credential_echo_fail_closed(self) -> None:
        receipt, ok = self._run_families(
            MockFixtureServer({"leak_admin": True}).handle, {"auth-denial"}
        )
        self.assertFalse(ok)
        self.assertTrue(any("leaked internal markers" in (r["error"] or "") for r in receipt["results"]))

        echo_receipt, echo_ok = self._run_families(
            MockFixtureServer({"echo_credential": True}).handle, {"auth-denial"}
        )
        self.assertFalse(echo_ok)
        by_id = {row["id"]: row for row in echo_receipt["results"]}
        self.assertEqual(by_id["FIX2-AUTH-02"]["status"], "fail", by_id["FIX2-AUTH-02"])

    def test_tampered_receipt_digest_and_missing_tranche2_fail_closed(self) -> None:
        receipt, ok = self._run_families(MockFixtureServer().handle, {"crs-axis"})
        self.assertTrue(ok)
        problems = runner.verify_receipt(receipt, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("missing passing tranche-2 cases" in p for p in problems), problems)

        tampered = json.loads(json.dumps(receipt))
        tampered["results"][0]["statusCode"] = 201
        problems = runner.verify_receipt(tampered, REPO_ROOT)
        self.assertTrue(any("receiptDigest mismatch" in p for p in problems), problems)

    def test_invalid_candidate_identity_fails_closed(self) -> None:
        with self.assertRaises(ValueError):
            runner.validate_candidate(runner.CandidateTarget("ftp://bad", VALID_SHA, VALID_DIGEST, VALID_CUT))
        with self.assertRaises(ValueError):
            runner.validate_candidate(runner.CandidateTarget("http://127.0.0.1:5000", "short", VALID_DIGEST, VALID_CUT))
        with self.assertRaises(ValueError):
            runner.validate_candidate(runner.CandidateTarget("http://127.0.0.1:5000", VALID_SHA, "md5:bad", VALID_CUT))

    def test_http_call_handles_truncated_body_without_aborting(self) -> None:
        class TruncatedHandler(http.server.BaseHTTPRequestHandler):
            def do_GET(self) -> None:
                self.send_response(200)
                self.send_header("Content-Length", "500")
                self.end_headers()
                self.wfile.write(b"short")

            def log_message(self, format: str, *args: object) -> None:
                return

        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), TruncatedHandler)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.shutdown)
        self.addCleanup(server.server_close)
        base_url = f"http://127.0.0.1:{server.server_address[1]}"
        res = runner.PROBES.http_call(base_url, runner.PROBES.ProbeRequest("GET", "/truncated", {}), 5.0)
        self.assertEqual(res.status, 0)
        self.assertIsNotNone(res.error)


def _resign_receipt(receipt: dict) -> dict:
    body = {k: v for k, v in receipt.items() if k != "receiptDigest"}
    return {**body, "receiptDigest": runner.VERIFIER.canonical_json_digest(body)}


class VerifyFixtureExpansionV2ReceiptTests(unittest.TestCase):
    def _build_valid_receipt(self) -> dict:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(MockFixtureServer().handle))
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.shutdown)
        self.addCleanup(server.server_close)
        base_url = f"http://127.0.0.1:{server.server_address[1]}"
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        receipt, ok = runner.run_harness(REPO_ROOT, target, {"oidc_signing_key": SIGNING_KEY})
        self.assertTrue(ok)
        return receipt

    def test_verify_rejects_wrong_manifest_id(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["manifestId"] = "honua.client-certification-fixture-expansion/v999"
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("manifestId" in p for p in problems), problems)

    def test_verify_rejects_duplicate_result_ids(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["results"].append(dict(receipt["results"][0]))
        receipt["summary"]["total"] = len(receipt["results"])
        receipt["summary"]["passed"] = len(receipt["results"])
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("duplicate" in p.lower() for p in problems), problems)

    def test_verify_rejects_unknown_result_ids(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["results"].append({
            "id": "FIX2-FAKE-99",
            "family": "crs-axis",
            "status": "pass",
            "statusCode": 200,
            "method": "GET",
            "path": "/fake",
            "error": None,
        })
        receipt["summary"]["total"] = len(receipt["results"])
        receipt["summary"]["passed"] = len(receipt["results"])
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("unknown" in p.lower() for p in problems), problems)

    def test_verify_rejects_mismatched_summary_families_and_row_family(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["summary"]["families"] = ["crs-axis"]
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("summary.families" in p for p in problems), problems)

        wrong_row = self._build_valid_receipt()
        wrong_row["results"][0]["family"] = "limits"
        wrong_row["summary"]["families"] = sorted({row["family"] for row in wrong_row["results"]})
        tampered_row = _resign_receipt(wrong_row)
        row_problems = runner.verify_receipt(tampered_row, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("family" in p for p in row_problems), row_problems)

    def test_verify_enforces_generated_at_not_before_cut_at(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["generatedAt"] = "2026-12-27T17:59:59Z"
        before_cut = _resign_receipt(receipt)
        problems = runner.verify_receipt(before_cut, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("generatedAt" in p for p in problems), problems)

        receipt["generatedAt"] = "2026-12-27T19:00:00+02:00"
        offset_before_cut = _resign_receipt(receipt)
        offset_problems = runner.verify_receipt(offset_before_cut, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("generatedAt" in p for p in offset_problems), offset_problems)

        receipt["generatedAt"] = VALID_CUT
        at_cut = _resign_receipt(receipt)
        self.assertEqual(runner.verify_receipt(at_cut, REPO_ROOT, {"require_all_tranche2": True}), [])

        receipt["generatedAt"] = "2026-12-27T18:00:00"
        naive_ts = _resign_receipt(receipt)
        naive_problems = runner.verify_receipt(naive_ts, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("generatedAt" in p for p in naive_problems), naive_problems)

    def test_verify_cli_supports_expected_cut_at(self) -> None:
        receipt = self._build_valid_receipt()
        with tempfile.TemporaryDirectory() as tmp:
            receipt_path = Path(tmp) / "receipt.json"
            receipt_path.write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
            ok_rc = runner.main([
                "verify",
                "--receipt", str(receipt_path),
                "--expected-source-sha", VALID_SHA,
                "--expected-image-digest", VALID_DIGEST,
                "--expected-cut-at", VALID_CUT,
                "--require-all-tranche2",
            ])
            self.assertEqual(ok_rc, 0)
            bad_rc = runner.main([
                "verify",
                "--receipt", str(receipt_path),
                "--expected-cut-at", "2026-12-27T19:00:00Z",
                "--require-all-tranche2",
            ])
            self.assertEqual(bad_rc, 1)


if __name__ == "__main__":
    unittest.main()
