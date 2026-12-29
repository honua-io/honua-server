#!/usr/bin/env python3
"""Offline unit tests for scripts/ci/verify-aot-runtime-parity.py."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import threading
import unittest
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest import mock

CI_DIR = str(Path(__file__).resolve().parent)
if CI_DIR not in sys.path:
    sys.path.insert(0, CI_DIR)

from feature_response_samples import (  # noqa: E402
    GEOSERVICES_ERROR,
    MAP_IMAGE,
    feature_query_sample,
    single_feature_collection,
)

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
    mcp_tool: dict[str, object] = field(default_factory=lambda: {"name": "list_layers", "inputSchema": {"type": "object"}})
    keyed_paths: list[str] = field(default_factory=list)


def _make_handler(state: FakeServerState):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: object) -> None:
            return

        def do_GET(self) -> None:
            if_none_match = self.headers.get("If-None-Match")
            self._record_key()
            self._reply(_route_get(self.path, state, if_none_match))

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length) if length > 0 else b""
            ctype = self.headers.get("Content-Type", "")
            self._record_key()
            request = PostRequest(self.path, ctype, raw, self.headers.get("X-API-Key"))
            status, out_ctype, body = _route_post(request, state)
            self._reply((status, out_ctype, body, None))

        def _record_key(self) -> None:
            if self.headers.get("X-API-Key"):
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


def _route_conditional(
    path: str, state: FakeServerState, if_none_match: str | None
) -> tuple[int, str, bytes, str | None] | None:
    if path.startswith("/ogc/features/collections/1000/items"):
        etag = 'W/"ogc-1000-v1"'
        if if_none_match == etag:
            return 304, "application/geo+json", b"", etag
        return 200, *_conditional_answer(state, single_feature_collection()), etag
    if path == "/odata/Layers(1000)/Features(1)":
        etag = '"odata-1000-1"'
        if if_none_match == etag:
            return 304, "application/json", b"", etag
        return 200, *_conditional_answer(state, ("application/json", ODATA_ENTITY)), etag
    return None


_STATIC_OK_ROUTES: dict[str, tuple[str, bytes]] = {
    "/healthz/live": ("text/plain", b"Healthy"),
    "/healthz/ready": ("text/plain", b"Ready"),
    "/openapi.json": ("application/json", b'{"openapi":"3.0.3","paths":{"/":{}}}'),
    "/ogc/features/conformance": ("application/json", b'{"conformsTo":["core"]}'),
    "/ogc/features/collections": ("application/json", b'{"collections":[{"id":"1000"}]}'),
    "/ogc/tiles/tileMatrixSets": ("application/json", b'{"tileMatrixSets":[{"id":"WebMercatorQuad"}]}'),
    "/ogc/maps": ("application/json", b'{"links":[{"rel":"self"}]}'),
    "/ogc/coverages": ("application/json", b'{"links":[{"rel":"self"}]}'),
    "/ogc/records": ("application/json", b'{"links":[{"rel":"self"}]}'),
    "/ogc/styles": ("application/json", b'{"links":[{"rel":"self"}]}'),
    "/sta/v1.1": ("application/json", b'{"value":[{"name":"Things"}]}'),
    "/api/v1/capabilities/manifest": ("application/json", b'{"capabilities":[{"key":"ops.health"}]}'),
    "/api/v1/raster/colormaps": ("application/json", b'{"colormaps":["viridis"]}'),
    "/tiles/1000/tile.json": ("application/json", b'{"tilejson":"3.0.0"}'),
    "/rest/services": ("application/json", b'{"folders":[],"services":[{"name":"cng","type":"FeatureServer"}]}'),
    "/rest/services/Utilities/Geometry/GeometryServer": ("application/json", b'{"serviceDescription":"Honua Geometry Service","maxBufferCount":1000}'),
    "/sharing/rest": ("application/json", b'{"isPortal":true}'),
    "/rest/services/cng/FeatureServer/1000/temporalExtent": ("application/json", b'{"extent":[0,1]}'),
    "/rest/services/Utilities/PrintingTools/GPServer/Export%20Web%20Map%20Task": ("application/json", b'{"parameters":[{"name":"Web_Map_as_JSON"}]}'),
}

_PREFIX_ERROR_ROUTES: tuple[tuple[tuple[str, ...], int, bytes], ...] = (
    (("/api/v1/admin/", "/api/v1/analysis/", "/api/v1/metrics/", "/api/v1/temporal/"), 401, b'{"title":"Unauthorized","status":401}'),
    (("/api/enrich/", "/saml/", "/scim/v2/", "/rest/services/Routing/NAServer/"), 402, b'{"title":"Payment Required","status":402}'),
    (("/rest/services/GeocodeServer", "/sharing/rest/generateToken"), 400, b'{"title":"Bad Request","status":400}'),
)


def _route_get(
    path: str, state: FakeServerState, if_none_match: str | None = None
) -> tuple[int, str, bytes, str | None]:
    conditional = _route_conditional(path, state, if_none_match)
    if conditional is not None:
        return conditional
    if state.error_body_marker and state.error_body_marker in path:
        return 200, *GEOSERVICES_ERROR, None
    if path in _STATIC_OK_ROUTES:
        return 200, *_STATIC_OK_ROUTES[path], None
    if path == "/odata":
        return (500, "application/json", b'{"error":"internal"}', None) if state.fail_odata_500 else (200, "application/json", b'{"value":[{"name":"Layers"}]}', None)
    if path == "/sharing/rest/oauth2/callback":
        body = json.dumps({"error": {"code": state.callback_error_code, "message": "missing code"}}).encode()
        return 200, "application/json", body, None
    if path == "/stac/search?bbox=invalid":
        return 400, "application/json", b'{"title":"Bad Request","status":400}', None
    return *_route_get_extended(path, state), None


def _route_prefix_error(path: str) -> tuple[int, str, bytes] | None:
    return next(((status, "application/json", body) for prefixes, status, body in _PREFIX_ERROR_ROUTES if path.startswith(prefixes)), None)


def _route_get_extended(path: str, state: FakeServerState) -> tuple[int, str, bytes]:
    if "/FeatureServer/" in path:
        return _route_featureserver(path) if "/query?" in path else (402, "application/json", b'{"title":"Payment Required","status":402}')
    if "/MapServer/export" in path:
        return 200, "image/png", b"NOT_A_PNG_PAYLOAD" if state.corrupt_png else MAP_IMAGE[1]
    if "/WMS?" in path and "REQUEST=GetMap" in path:
        return 200, *MAP_IMAGE
    if any(token in path for token in ("/WMS?", "/WMTS?", "/wcs?")) or path.startswith("/wfs?"):
        return 200, "application/xml", b'<wfs:WFS_Capabilities xmlns:wfs="http://www.opengis.net/wfs/2.0"/>'
    if prefixed := _route_prefix_error(path):
        return prefixed
    if "nonexistent-aot-probe-collection" in path:
        msg = (b'{"error":"System.NotSupportedException: JsonSerializerIsReflectionEnabledByDefault"}'
               if state.leak_reflection_in_error else b'{"code":"NotFound","description":"missing"}')
        return 404, "application/json", msg
    return 404, "application/json", b'{"error":"not found"}'


def _route_featureserver(path: str) -> tuple[int, str, bytes]:
    return 200, *feature_query_sample(path)


@dataclass(frozen=True)
class PostRequest:
    """Captured POST request inputs for fake server routing."""

    path: str
    content_type: str
    body: bytes
    api_key: str | None


def _route_post(req: PostRequest, state: FakeServerState) -> tuple[int, str, bytes]:
    if req.path == "/mcp":
        if "text/plain" in req.content_type:
            return 415, "application/json", b'{"title":"Unsupported Media Type","status":415}'
        tools = [] if state.mcp_tools_need_key and req.api_key != state.mcp_tools_need_key else [state.mcp_tool]
        payload = json.dumps({"jsonrpc": "2.0", "id": 1, "result": {"tools": tools}}).encode()
        if state.mcp_sse_response:
            sse = b"event: message\ndata: " + payload + b"\n\n"
            return 200, "text/event-stream", sse
        return 200, "application/json", payload
    if req.path == "/stac/search":
        if "text/plain" in req.content_type:
            return 415, "application/json", b'{"title":"Unsupported Media Type","status":415}'
        if req.body.startswith(b"{invalid"):
            return 400, "application/json", b'{"title":"Bad Request","status":400}'
        return 200, *single_feature_collection()
    if req.path.startswith("/v1/spec/"):
        return 401, "application/json", b'{"title":"Unauthorized","status":401}'
    if "/FeatureServer/" in req.path or req.path.startswith("/elevation/"):
        return 402, "application/json", b'{"title":"Payment Required","status":402}'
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
        cfg = self.mod.ParityConfig(base_url=self._start_server(state), log_file=self.log_path)
        return self.mod.run_parity_suite(cfg)

    def _start_server(self, state: FakeServerState) -> str:
        server = ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(state))
        thread = threading.Thread(target=server.serve_forever, args=(0.02,), daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        port = server.server_address[1]
        return f"http://127.0.0.1:{port}"

    def test_happy_path_emits_valid_scorecard_and_exits_zero(self) -> None:
        base_url = self._start_server(FakeServerState())
        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "parity.json"
            code = self.mod.main(
                ["--base-url", base_url, "--log-file", str(self.log_path), "--scorecard", str(scorecard_path)]
            )
            self.assertEqual(code, 0)
            data = json.loads(scorecard_path.read_text(encoding="utf-8"))
        self.assertEqual(data["schema"], "honua.eval.aot-runtime-parity.v1")
        self.assertTrue(data["summary"]["passed"])
        self.assertEqual(data["summary"]["failed_probes"], 0)
        self.assertEqual(data["summary"]["reflection_error_count"], 0)
        self.assertTrue(data["gates"]["all_probes_passed"])
        self.assertTrue(data["gates"]["zero_reflection_errors"])
        self.assertGreaterEqual(data["summary"]["total_probes"], 20)

    def test_reflection_error_in_container_log_fails_gate(self) -> None:
        base_url = self._start_server(FakeServerState())
        with tempfile.TemporaryDirectory() as tmp:
            log_path = Path(tmp) / "container.stderr.log"
            log_path.write_text(
                "info: started\n"
                "fail: System.NotSupportedException: JsonSerializerIsReflectionEnabledByDefault\n"
                "warn: IL3050 dynamic code failure\n",
                encoding="utf-8",
            )
            cfg = self.mod.ParityConfig(base_url=base_url, log_file=log_path)
            scorecard = self.mod.run_parity_suite(cfg)
        self.assertFalse(scorecard["summary"]["passed"])
        self.assertFalse(scorecard["gates"]["zero_reflection_errors"])
        self.assertEqual(scorecard["summary"]["reflection_error_count"], 2)

    def test_invalid_png_magic_fails_mapserver_probe(self) -> None:
        scorecard = self._run_suite(FakeServerState(corrupt_png=True))
        self.assertFalse(scorecard["summary"]["passed"])
        failed = [p for p in scorecard["probes"] if not p["passed"]]
        self.assertEqual([p["name"] for p in failed], ["mapserver_png_export"])
        self.assertIn("PNG magic", failed[0]["detail"])

    def test_http_500_fails_parity_gate(self) -> None:
        base_url = self._start_server(FakeServerState(fail_odata_500=True))
        code = self.mod.main(["--base-url", base_url, "--log-file", str(self.log_path)])
        self.assertEqual(code, 1)

    def test_reflection_leak_in_error_body_is_caught(self) -> None:
        scorecard = self._run_suite(FakeServerState(leak_reflection_in_error=True))
        self.assertFalse(scorecard["summary"]["passed"])
        self.assertFalse(scorecard["gates"]["zero_reflection_errors"])
        self.assertGreaterEqual(scorecard["summary"]["reflection_error_count"], 1)

    def test_mcp_sse_event_framed_response_passes_parity(self) -> None:
        scorecard = self._run_suite(FakeServerState(mcp_sse_response=True))
        self.assertTrue(scorecard["summary"]["passed"])
        mcp_probe = next(p for p in scorecard["probes"] if p["name"] == "mcp_tools_list")
        self.assertTrue(mcp_probe["passed"])
        self.assertIn("1 tools", mcp_probe["detail"])

    def test_mcp_probe_fails_without_tools_or_without_a_complete_descriptor(self) -> None:
        for state in (
            FakeServerState(mcp_tools_need_key="key"),
            FakeServerState(mcp_tool={"name": "list_layers"}),
            FakeServerState(mcp_tool={"name": "", "inputSchema": {}}),
        ):
            with self.subTest(state=state):
                scorecard = self._run_suite(state)
                self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], ["mcp_tools_list"])

    def test_only_the_mcp_probe_signs_in_to_a_container_the_suite_starts(self) -> None:
        state = FakeServerState(mcp_tools_need_key=self.mod.PARITY_ADMIN_KEY)
        session = mock.Mock(base_url=self._start_server(state))
        with mock.patch.object(self.mod, "start_container_stack", return_value=session) as start, \
                mock.patch.object(self.mod, "stop_container_stack", return_value="Application started"):
            scorecard = self.mod.run_parity_suite(self.mod.ParityConfig(image="server:candidate"))
        self.assertIn(f"HONUA_ADMIN_PASSWORD={state.mcp_tools_need_key}", start.call_args.args[2].environment)
        self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], [])
        self.assertEqual(state.keyed_paths, ["/mcp"])

    def test_error_body_with_http_200_fails_only_the_affected_probe(self) -> None:
        for marker, probe_name in (
            ("f=json", "featureserver_json"),
            ("f=geojson", "featureserver_geojson"),
            ("f=pbf", "featureserver_pbf"),
            ("f=parquet", "featureserver_parquet"),
            ("/MapServer/export", "mapserver_png_export"),
            ("/ogc/maps", "ogc_api_maps"),
        ):
            with self.subTest(probe=probe_name):
                scorecard = self._run_suite(FakeServerState(error_body_marker=marker))
                self.assertFalse(scorecard["summary"]["passed"])
                self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], [probe_name])

    def test_oauth_callback_must_refuse_the_request_as_malformed(self) -> None:
        for code in (404, 500):
            with self.subTest(code=code):
                scorecard = self._run_suite(FakeServerState(callback_error_code=code))
                self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], ["oidc_oauth_callback"])

    def test_error_body_with_an_etag_fails_the_conditional_probes(self) -> None:
        scorecard = self._run_suite(FakeServerState(error_in_conditional_body=True))
        self.assertEqual(
            [p["name"] for p in scorecard["probes"] if not p["passed"]], ["ogc_weak_etag_304", "odata_conditional"])

    def test_service_exception_report_is_not_a_capabilities_document(self) -> None:
        report = b'<ServiceExceptionReport xmlns="http://www.opengis.net/ogc"/>'
        self.assertFalse(self.mod.validate_reply(
            self.mod.ProbeSpec("wms_130", "ogc_classic", "GET", "/", 200, "capabilities_document"),
            self.mod.HttpReply(200, {"content-type": "text/xml"}, report, 1.0),
        )[0])

    def test_unhandled_exception_in_log_is_counted_apart_from_reflection_errors(self) -> None:
        for line in (
            '{"@mt":"Unhandled exception in {RequestPath} [CorrelationId: {CorrelationId}]: {ErrorMessage}",'
            '"@l":"Error","@x":"System.InvalidOperationException: boom"}',
            "Unhandled exception. System.InvalidOperationException: boom",
            '{"@mt":"Connection id: An unhandled exception was thrown by the application.","@l":"Error"}',
            '{"@mt":"Database unavailable for {RequestPath} [CorrelationId: {CorrelationId}]","@l":"Warning"}',
            '{"@mt":"No database connection became free in this server\'s pool for {RequestPath} '
            '[CorrelationId: {CorrelationId}]","@l":"Warning"}',
            '{"@mt":"The database accepted the connection but did not answer in time for {RequestPath} '
            '[CorrelationId: {CorrelationId}]","@l":"Warning"}',
            '{"@mt":"Host terminated","@l":"Fatal"}',
            "Process terminated. Assertion failed.",
            '{"@mt":"BackgroundService failed","@l":"Error","@x":"System.InvalidOperationException: boom"}',
        ):
            with self.subTest(line=line):
                self.log_path.write_text(f'{{"@mt":"Application started"}}\n{line}\n{line}\n', encoding="utf-8")
                scorecard = self._run_suite(FakeServerState())
                self.assertEqual(scorecard["summary"]["unhandled_exceptions"], 2)
                self.assertEqual(scorecard["summary"]["reflection_error_count"], 0)
                self.assertFalse(scorecard["gates"]["zero_unhandled_exceptions"])
                self.assertFalse(scorecard["summary"]["passed"])

    def test_unreadable_log_fails_instead_of_counting_zero_exceptions(self) -> None:
        for prepare in (lambda: self.log_path.write_text("", encoding="utf-8"), self.log_path.unlink):
            prepare()
            scorecard = self._run_suite(FakeServerState())
            self.assertIsNone(scorecard["summary"]["unhandled_exceptions"])
            self.assertFalse(scorecard["summary"]["passed"])

    def test_scan_reflection_errors_detects_all_required_patterns(self) -> None:
        sample = (
            "System.NotSupportedException: boom\nMissingMetadataException in type Foo\n"
            "JsonSerializerIsReflectionEnabledByDefault was false\nwarning IL2026 trim issue\n"
            "warning IL3050 aot issue\nbenign info line"
        )
        self.assertEqual(len(self.mod.scan_reflection_errors(sample)), 5)


if __name__ == "__main__":
    unittest.main()
