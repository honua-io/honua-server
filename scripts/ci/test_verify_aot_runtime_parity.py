#!/usr/bin/env python3
"""Offline unit tests for scripts/ci/verify-aot-runtime-parity.py."""

from __future__ import annotations

import importlib.util, json, sys, tempfile, threading, unittest
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest import mock

CI_DIR = str(Path(__file__).resolve().parent)
if CI_DIR not in sys.path:
    sys.path.insert(0, CI_DIR)

from feature_response_samples import GEOSERVICES_ERROR, MAP_IMAGE, feature_query_sample, single_feature_collection  # noqa: E402

def _load_module():
    path = Path(__file__).with_name("verify-aot-runtime-parity.py")
    spec = importlib.util.spec_from_file_location("verify_aot_runtime_parity", path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


ODATA_ENTITY = json.dumps({
    "ObjectId": 1,
    "Geometry": {"type": "Point", "coordinates": [-122.4194, 37.7749]},
    **json.loads(single_feature_collection()[1])["features"][0]["properties"],
}).encode()

_ANALYTICS_FC = b'{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"clusterId":1}}]}'
_SAML_XML = b'<?xml version="1.0" encoding="utf-8"?><EntityDescriptor entityID="https://aot-parity.honua.test/saml" xmlns="urn:oasis:names:tc:SAML:2.0:metadata"/>'
_SPEC_SSE = b'id: 1\nevent: ApplyStarted\ndata: {"kind":"ApplyStarted"}\n\nid: 2\nevent: ApplyCompleted\ndata: {"kind":"ApplyCompleted"}\n\n'


@dataclass
class FakeServerState:
    """Mutable fault-injection switches for the fake Honua HTTP server."""

    corrupt_png: bool = False
    fail_odata_500: bool = False
    leak_reflection_in_error: bool = False
    mcp_sse_response: bool = False
    error_body_marker: str | None = None
    callback_error_code: int = 400
    error_in_conditional_body: bool = False
    mcp_tools_need_key: str | None = None
    admin_key: str | None = None
    mcp_tool: dict[str, object] = field(default_factory=lambda: {"name": "list_layers", "inputSchema": {"type": "object"}})
    keyed_paths: list[str] = field(default_factory=list)


def _make_handler(state: FakeServerState):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: object) -> None:
            return

        def do_GET(self) -> None:
            api_key = self.headers.get("X-API-Key")
            self._record_key(api_key)
            req = GetRequest(self.path, self.headers.get("If-None-Match"), api_key, self.headers.get("Authorization"))
            self._reply(_route_get(req, state))

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length) if length > 0 else b""
            api_key = self.headers.get("X-API-Key")
            self._record_key(api_key)
            req = PostRequest(self.path, self.headers.get("Content-Type", ""), raw, api_key, self.headers.get("Accept", ""))
            status, out_ctype, body = _route_post(req, state)
            self._reply((status, out_ctype, body, None))

        def _record_key(self, api_key: str | None) -> None:
            if api_key:
                state.keyed_paths.append(self.path)

        def _reply(self, response: tuple[int, str, bytes, str | None]) -> None:
            status, ctype, body, etag = response
            self.send_response(status)
            self.send_header("Content-Type", ctype)
            if etag:
                self.send_header("ETag", etag)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    return Handler


def _conditional_answer(state: FakeServerState, served: tuple[str, bytes]) -> tuple[str, bytes]:
    return GEOSERVICES_ERROR if state.error_in_conditional_body else served


def _route_conditional(req: GetRequest, state: FakeServerState) -> tuple[int, str, bytes, str | None] | None:
    if req.path.startswith("/ogc/features/collections/1000/items"):
        etag = 'W/"ogc-1000-v1"'
        return (304, "application/geo+json", b"", etag) if req.if_none_match == etag else (200, *_conditional_answer(state, single_feature_collection()), etag)
    if req.path == "/odata/Layers(1000)/Features(1)":
        etag = '"odata-1000-1"'
        return (304, "application/json", b"", etag) if req.if_none_match == etag else (200, *_conditional_answer(state, ("application/json", ODATA_ENTITY)), etag)
    return None


@dataclass(frozen=True)
class GetRequest:
    """Captured GET request inputs for fake server routing."""

    path: str
    if_none_match: str | None = None
    api_key: str | None = None
    auth_header: str | None = None


_STATIC_OK_ROUTES: dict[str, tuple[str, bytes]] = {
    "/healthz/live": ("text/plain", b"Healthy"), "/healthz/ready": ("text/plain", b"Ready"),
    "/openapi.json": ("application/json", b'{"openapi":"3.0.3","paths":{"/":{}}}'),
    "/ogc/features/conformance": ("application/json", b'{"conformsTo":["core"]}'),
    "/ogc/features/collections": ("application/json", b'{"collections":[{"id":"1000"}]}'),
    "/ogc/tiles/tileMatrixSets": ("application/json", b'{"tileMatrixSets":[{"id":"WebMercatorQuad"}]}'),
    "/ogc/maps": ("application/json", b'{"links":[{"rel":"self"}]}'), "/ogc/coverages": ("application/json", b'{"links":[{"rel":"self"}]}'),
    "/ogc/records": ("application/json", b'{"links":[{"rel":"self"}]}'), "/ogc/styles": ("application/json", b'{"styles":[{"id":"res-cng-1000"}]}'),
    "/api/v1/capabilities/manifest": ("application/json", b'{"capabilities":[{"key":"ops.health"}]}'),
    "/api/v1/raster/colormaps": ("application/json", b'{"colormaps":["viridis"]}'),
    "/tiles/1000/tile.json": ("application/json", b'{"tilejson":"3.0.0"}'),
    "/rest/services": ("application/json", b'{"folders":[],"services":[{"name":"cng","type":"FeatureServer"}]}'),
    "/rest/services/Utilities/Geometry/GeometryServer": ("application/json", b'{"serviceDescription":"Honua Geometry Service"}'),
    "/sharing/rest": ("application/json", b'{"isPortal":true}'),
    "/rest/services/cng-ogc/VectorTileServer?f=json": ("application/json", b'{"tiles":["tile/{z}/{y}/{x}.pbf"]}'),
    "/rest/services/cng/FeatureServer/1000/temporalExtent": ("application/json", b'{"startTimeField":"observed_at"}'),
    "/rest/services/Utilities/PrintingTools/GPServer/Export%20Web%20Map%20Task": ("application/json", b'{"parameters":[{"name":"Web_Map_as_JSON"}]}'),
    "/rest/services/GeocodeServer?f=json": ("application/json", b'{"serviceDescription":"Honua GeocodeServer"}'),
    "/api/enrich/catalog": ("application/json", b'{"datasets":[]}'), "/saml/metadata": ("application/samlmetadata+xml", _SAML_XML),
    "/rest/services/cng/FeatureServer/1000/generateRenderer": ("application/json", b'{"type":"simple","symbol":{"type":"esriSMS"}}'),
    "/api/v1/analysis/content/definitions": ("application/json", b'{"items":[],"totalCount":0}'),
    "/api/v1/admin/forms": ("application/json", b"[]"), "/api/v1/admin/import/formats": ("application/json", b'{"supportedExtensions":[".geojson"]}'),
    "/api/v1/admin/import/geoservices/jobs": ("application/json", b'{"jobs":[]}'),
    "/api/v1/metrics/health": ("application/json", b'{"status":"healthy"}'),
    "/api/v1/temporal/services/cng/layers/1000/capabilities": ("application/json", b'{"cursorKind":"Generation"}'),
}

_ADMIN_GATED_PREFIXES = ("/sta/v1.1", "/api/v1/admin/", "/api/v1/analysis/", "/api/v1/metrics/", "/api/v1/temporal/")
_SUBSTRING_OK_ROUTES: tuple[tuple[str, str, bytes], ...] = (
    ("/queryDateBins?", "application/json", b'{"fields":[{"name":"boundary"}],"features":[]}'),
    ("/GeocodeServer/findAddressCandidates?", "application/json", b'{"candidates":[{"address":"100 Harbor Way"}]}'),
    ("/GeocodeServer/reverseGeocode?", "application/json", b'{"address":{"Match_addr":"100 Harbor Way"}}'),
    ("/GeocodeServer/geocodeAddresses?", "application/json", b'{"locations":[{"resultId":1}]}'),
    ("/NAServer/Route/solve?", "application/json", b'{"routes":{"features":[{"attributes":{}}]}}'),
)


def _route_auth_get(req: GetRequest, state: FakeServerState) -> tuple[int, str, bytes] | None:
    if req.path == "/api/v1/admin/connections":
        if not req.api_key or (state.admin_key and req.api_key != state.admin_key):
            return 401, "application/json", b'{"title":"Unauthorized","status":401}'
        return 200, "application/json", b'{"success":true,"data":[{"connectionId":"c1"}]}'
    if state.admin_key and req.path.startswith(_ADMIN_GATED_PREFIXES) and req.api_key != state.admin_key:
        return 401, "application/json", b'{"title":"Unauthorized","status":401}'
    if req.path == "/scim/v2/ServiceProviderConfig":
        if not (req.auth_header or "").startswith("Bearer "):
            return 401, "application/json", b'{"status":"401"}'
        return 200, "application/json", b'{"schemas":["urn:ietf:params:scim:schemas:core:2.0:ServiceProviderConfig"]}'
    return None


def _route_get(req: GetRequest, state: FakeServerState) -> tuple[int, str, bytes, str | None]:
    if conditional := _route_conditional(req, state):
        return conditional
    if state.error_body_marker and state.error_body_marker in req.path:
        return 200, *GEOSERVICES_ERROR, None
    if auth_reply := _route_auth_get(req, state):
        return *auth_reply, None
    if req.path == "/sta/v1.1":
        return 200, "application/json", b'{"value":[{"name":"Things"}]}', None
    if req.path in _STATIC_OK_ROUTES:
        return 200, *_STATIC_OK_ROUTES[req.path], None
    return *_route_get_extended(req.path, state), None


def _route_get_extended(path: str, state: FakeServerState) -> tuple[int, str, bytes]:
    if path == "/odata":
        return (500, "application/json", b'{"error":"internal"}') if state.fail_odata_500 else (200, "application/json", b'{"value":[{"name":"Layers"}]}')
    if path == "/sharing/rest/oauth2/callback":
        return 200, "application/json", json.dumps({"error": {"code": state.callback_error_code, "message": "missing code"}}).encode()
    if path == "/stac/search?bbox=invalid":
        return 400, "application/json", b'{"title":"Bad Request","status":400}'
    if "/FeatureServer/" in path and "/query?" in path:
        return 200, *feature_query_sample(path)
    for token, ctype, body in _SUBSTRING_OK_ROUTES:
        if token in path:
            return 200, ctype, body
    return _route_get_media_or_not_found(path, state)


def _route_get_media_or_not_found(path: str, state: FakeServerState) -> tuple[int, str, bytes]:
    if "/MapServer/export" in path:
        return 200, "image/png", b"NOT_A_PNG_PAYLOAD" if state.corrupt_png else MAP_IMAGE[1]
    if "/WMS?" in path and "REQUEST=GetMap" in path:
        return 200, *MAP_IMAGE
    if any(token in path for token in ("/WMS?", "/WMTS?", "/wcs?")) or path.startswith("/wfs?"):
        return 200, "application/xml", b'<wfs:WFS_Capabilities xmlns:wfs="http://www.opengis.net/wfs/2.0"/>'
    if "nonexistent-aot-probe-collection" in path:
        msg = (b'{"error":"System.NotSupportedException: JsonSerializerIsReflectionEnabledByDefault"}'
               if state.leak_reflection_in_error else b'{"code":"NotFound","description":"missing"}')
        return 404, "application/json", msg
    return 404, "application/json", b'{"error":"not found"}'


@dataclass(frozen=True)
class PostRequest:
    """Captured POST request inputs for fake server routing."""

    path: str
    content_type: str
    body: bytes
    api_key: str | None
    accept: str = ""


def _route_post_mcp(req: PostRequest, state: FakeServerState) -> tuple[int, str, bytes]:
    if "text/plain" in req.content_type:
        return 415, "application/json", b'{"title":"Unsupported Media Type","status":415}'
    tools = [] if state.mcp_tools_need_key and req.api_key != state.mcp_tools_need_key else [state.mcp_tool]
    payload = json.dumps({"jsonrpc": "2.0", "id": 1, "result": {"tools": tools}}).encode()
    return (200, "text/event-stream", b"event: message\ndata: " + payload + b"\n\n") if state.mcp_sse_response else (200, "application/json", payload)


def _route_post_spec(req: PostRequest, state: FakeServerState) -> tuple[int, str, bytes]:
    if state.admin_key and req.api_key != state.admin_key:
        return 401, "application/json", b'{"title":"Unauthorized","status":401}'
    if req.path == "/v1/spec/validate":
        return 200, "application/json", b'{"isValid":true,"diagnostics":[]}'
    return (200, "text/event-stream", _SPEC_SSE) if "text/event-stream" in req.accept else (400, "application/json", b'{"code":"accept-required"}')


def _route_post(req: PostRequest, state: FakeServerState) -> tuple[int, str, bytes]:
    if req.path == "/mcp":
        return _route_post_mcp(req, state)
    if req.path == "/stac/search":
        if "text/plain" in req.content_type:
            return 415, "application/json", b'{"title":"Unsupported Media Type","status":415}'
        return (400, "application/json", b'{"title":"Bad Request"}') if req.body.startswith(b"{invalid") else (200, *single_feature_collection())
    if req.path.startswith("/v1/spec/"):
        return _route_post_spec(req, state)
    if req.path == "/sharing/rest/generateToken":
        return 200, "application/json", b'{"token":"tok-1","expires":999999}'
    if req.path.endswith("/applyEdits"):
        return 200, "application/json", b'{"addResults":[],"updateResults":[],"deleteResults":[],"success":true}'
    if "/FeatureServer/" in req.path:
        return 200, "application/geo+json", _ANALYTICS_FC
    return 404, "application/json", b'{"error":"not found"}'


class VerifyAotRuntimeParityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.mod = _load_module()

    def setUp(self) -> None:
        log_directory = tempfile.TemporaryDirectory()
        self.addCleanup(log_directory.cleanup)
        self.log_path = Path(log_directory.name) / "container.log"
        self.log_path.write_text('{"@mt":"Application started"}\n', encoding="utf-8")

    def _run_suite(self, state: FakeServerState) -> dict[str, object]:
        cfg = self.mod.ParityConfig(base_url=self._start_server(state), log_file=self.log_path, ga_api_key="test-key")
        return self.mod.run_parity_suite(cfg)

    def _start_server(self, state: FakeServerState) -> str:
        server = ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(state))
        thread = threading.Thread(target=server.serve_forever, args=(0.02,), daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        return f"http://127.0.0.1:{server.server_address[1]}"

    def test_happy_path_emits_valid_scorecard_and_exits_zero(self) -> None:
        base_url = self._start_server(FakeServerState())
        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "parity.json"
            code = self.mod.main([
                "--base-url", base_url, "--log-file", str(self.log_path),
                "--api-key", "test-key", "--scorecard", str(scorecard_path),
            ])
            self.assertEqual(code, 0)
            data = json.loads(scorecard_path.read_text(encoding="utf-8"))
        self.assertEqual(data["schema"], "honua.eval.aot-runtime-parity.v1")
        self.assertTrue(data["summary"]["passed"] and data["gates"]["all_probes_passed"] and data["gates"]["zero_reflection_errors"])
        self.assertEqual((data["summary"]["failed_probes"], data["summary"]["reflection_error_count"]), (0, 0))
        self.assertGreaterEqual(data["summary"]["total_probes"], 50)

    def test_reflection_error_in_container_log_fails_gate(self) -> None:
        base_url = self._start_server(FakeServerState())
        with tempfile.TemporaryDirectory() as tmp:
            log_path = Path(tmp) / "container.stderr.log"
            log_path.write_text("info: started\nfail: System.NotSupportedException: JsonSerializerIsReflectionEnabledByDefault\nwarn: IL3050 dynamic code failure\n", encoding="utf-8")
            scorecard = self.mod.run_parity_suite(self.mod.ParityConfig(base_url=base_url, log_file=log_path, ga_api_key="test-key"))
        self.assertFalse(scorecard["summary"]["passed"] or scorecard["gates"]["zero_reflection_errors"])
        self.assertEqual(scorecard["summary"]["reflection_error_count"], 2)

    def test_invalid_png_magic_fails_mapserver_probe(self) -> None:
        failed = [p for p in self._run_suite(FakeServerState(corrupt_png=True))["probes"] if not p["passed"]]
        self.assertEqual([p["name"] for p in failed], ["mapserver_png_export"])
        self.assertIn("PNG magic", failed[0]["detail"])

    def test_http_500_fails_parity_gate(self) -> None:
        base_url = self._start_server(FakeServerState(fail_odata_500=True))
        self.assertEqual(self.mod.main(["--base-url", base_url, "--log-file", str(self.log_path), "--api-key", "test-key"]), 1)

    def test_reflection_leak_in_error_body_is_caught(self) -> None:
        scorecard = self._run_suite(FakeServerState(leak_reflection_in_error=True))
        self.assertFalse(scorecard["summary"]["passed"] or scorecard["gates"]["zero_reflection_errors"])
        self.assertGreaterEqual(scorecard["summary"]["reflection_error_count"], 1)

    def test_mcp_sse_event_framed_response_passes_parity(self) -> None:
        scorecard = self._run_suite(FakeServerState(mcp_sse_response=True))
        self.assertTrue(scorecard["summary"]["passed"])
        self.assertIn("1 tools", next(p for p in scorecard["probes"] if p["name"] == "mcp_tools_list")["detail"])

    def test_mcp_probe_fails_without_tools_or_without_a_complete_descriptor(self) -> None:
        for state in (FakeServerState(mcp_tools_need_key="key"), FakeServerState(mcp_tool={"name": "list_layers"}), FakeServerState(mcp_tool={"name": "", "inputSchema": {}})):
            with self.subTest(state=state):
                self.assertEqual([p["name"] for p in self._run_suite(state)["probes"] if not p["passed"]], ["mcp_tools_list"])

    def test_image_mode_grants_enterprise_and_signs_in_only_mcp_and_ga_probes(self) -> None:
        state = FakeServerState(mcp_tools_need_key=self.mod.PARITY_ADMIN_KEY, admin_key=self.mod.PARITY_ADMIN_KEY)
        session = mock.Mock(base_url=self._start_server(state))
        with mock.patch.object(self.mod, "start_container_stack", return_value=session) as start, \
                mock.patch.object(self.mod, "stop_container_stack", return_value="Application started"):
            scorecard = self.mod.run_parity_suite(self.mod.ParityConfig(image="server:candidate"))
        env = start.call_args.args[2].environment
        self.assertIn(f"HONUA_ADMIN_PASSWORD={self.mod.PARITY_ADMIN_KEY}", env)
        self.assertIn("Licensing__DevGrantEdition=Enterprise", env)
        self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], [])
        self.assertIn("/mcp", state.keyed_paths)
        self.assertIn("/sta/v1.1", state.keyed_paths)
        self.assertNotIn("/rest/services/cng/FeatureServer/1000/query?where=1%3D1&outFields=*&f=json", state.keyed_paths)

    def test_error_body_with_http_200_fails_only_the_affected_probe(self) -> None:
        cases = (
            ("f=json&bin=", "cap_temporal_histogram"), ("f=geojson", "featureserver_geojson"),
            ("f=pbf", "featureserver_pbf"), ("f=parquet", "featureserver_parquet"),
            ("/MapServer/export", "mapserver_png_export"), ("/ogc/maps", "ogc_api_maps"),
        )
        for marker, probe_name in cases:
            with self.subTest(probe=probe_name):
                self.assertEqual([p["name"] for p in self._run_suite(FakeServerState(error_body_marker=marker))["probes"] if not p["passed"]], [probe_name])

    def test_oauth_callback_must_refuse_the_request_as_malformed(self) -> None:
        for code in (404, 500):
            with self.subTest(code=code):
                self.assertEqual([p["name"] for p in self._run_suite(FakeServerState(callback_error_code=code))["probes"] if not p["passed"]], ["oidc_oauth_callback"])

    def test_error_body_with_an_etag_fails_the_conditional_probes(self) -> None:
        self.assertEqual([p["name"] for p in self._run_suite(FakeServerState(error_in_conditional_body=True))["probes"] if not p["passed"]], ["ogc_weak_etag_304", "odata_conditional"])

    def test_service_exception_report_is_not_a_capabilities_document(self) -> None:
        self.assertFalse(self.mod.validate_reply(
            self.mod.ProbeSpec("wms_130", "ogc_classic", "GET", "/", 200, "capabilities_document"),
            self.mod.HttpReply(200, {"content-type": "text/xml"}, b'<ServiceExceptionReport xmlns="http://www.opengis.net/ogc"/>', 1.0),
        )[0])

    def test_unhandled_exception_in_log_is_counted_apart_from_reflection_errors(self) -> None:
        lines = (
            '{"@mt":"Unhandled exception in {RequestPath}","@l":"Error","@x":"System.InvalidOperationException: boom"}',
            "Unhandled exception. System.InvalidOperationException: boom",
            '{"@mt":"Database unavailable for {RequestPath} [CorrelationId: {CorrelationId}]","@l":"Warning"}',
            '{"@mt":"Host terminated","@l":"Fatal"}', "Process terminated. Assertion failed.",
            '{"@mt":"BackgroundService failed","@l":"Error"}',
        )
        for line in lines:
            with self.subTest(line=line):
                self.log_path.write_text(f'{{"@mt":"Application started"}}\n{line}\n{line}\n', encoding="utf-8")
                scorecard = self._run_suite(FakeServerState())
                self.assertEqual((scorecard["summary"]["unhandled_exceptions"], scorecard["summary"]["reflection_error_count"]), (2, 0))
                self.assertFalse(scorecard["gates"]["zero_unhandled_exceptions"] or scorecard["summary"]["passed"])

    def test_unreadable_log_fails_instead_of_counting_zero_exceptions(self) -> None:
        for prepare in (lambda: self.log_path.write_text("", encoding="utf-8"), self.log_path.unlink):
            prepare()
            scorecard = self._run_suite(FakeServerState())
            self.assertIsNone(scorecard["summary"]["unhandled_exceptions"])
            self.assertFalse(scorecard["summary"]["passed"])

    def test_scan_reflection_errors_detects_all_required_patterns(self) -> None:
        sample = ("System.NotSupportedException: boom\nMissingMetadataException in type Foo\n"
                  "JsonSerializerIsReflectionEnabledByDefault was false\nwarning IL2026 trim issue\n"
                  "warning IL3050 aot issue\nbenign info line")
        self.assertEqual(len(self.mod.scan_reflection_errors(sample)), 5)


if __name__ == "__main__":
    unittest.main()
