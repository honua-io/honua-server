"""Fake Honua HTTP server for offline NativeAOT runtime parity unit tests."""

from __future__ import annotations

import json
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler

from feature_response_samples import (
    GEOSERVICES_ERROR,
    MAP_IMAGE,
    feature_query_sample,
    single_feature_collection,
)

ODATA_ENTITY = json.dumps({
    "ObjectId": 1,
    "Geometry": {"type": "Point", "coordinates": [-122.4194, 37.7749]},
    **json.loads(single_feature_collection()[1])["features"][0]["properties"],
}).encode()

_ANALYTICS_FC = (
    b'{"type":"FeatureCollection","features":[{"type":"Feature",'
    b'"geometry":{"type":"Point","coordinates":[0,0]},"properties":{"clusterId":1}}]}'
)
_SAML_XML = (
    b'<?xml version="1.0" encoding="utf-8"?>'
    b'<EntityDescriptor entityID="https://aot-parity.honua.test/saml" '
    b'xmlns="urn:oasis:names:tc:SAML:2.0:metadata"/>'
)
_SPEC_SSE = (
    b'id: 1\nevent: ApplyStarted\ndata: {"kind":"ApplyStarted"}\n\n'
    b'id: 2\nevent: ApplyCompleted\ndata: {"kind":"ApplyCompleted","summary":{"totalNodes":0,'
    b'"cachedNodes":0,"ranNodes":0,"failedNodes":0,"skippedNodes":0,"totalDurationMs":0,"cancelled":false}}\n\n'
)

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
    "/ogc/styles": ("application/json", b'{"styles":[{"id":"res-cng-1000"}]}'),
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
    "/api/enrich/catalog": ("application/json", b'{"datasets":[]}'),
    "/saml/metadata": ("application/samlmetadata+xml", _SAML_XML),
    "/rest/services/cng/FeatureServer/1000/generateRenderer": ("application/json", b'{"type":"simple","symbol":{"type":"esriSMS"}}'),
    "/api/v1/analysis/content/definitions": ("application/json", b'{"items":[],"totalCount":0}'),
    "/api/v1/admin/forms": ("application/json", b"[]"),
    "/api/v1/admin/import/formats": ("application/json", b'{"supportedExtensions":[".geojson"]}'),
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


@dataclass(frozen=True)
class GetRequest:
    """Captured GET request inputs for fake server routing."""

    path: str
    if_none_match: str | None = None
    api_key: str | None = None
    auth_header: str | None = None


@dataclass(frozen=True)
class PostRequest:
    """Captured POST request inputs for fake server routing."""

    path: str
    content_type: str
    body: bytes
    api_key: str | None
    accept: str = ""


def make_handler(state: FakeServerState):
    """Build an HTTP request handler bound to mutable fault-injection state."""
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
        if req.if_none_match == etag:
            return 304, "application/geo+json", b"", etag
        return 200, *_conditional_answer(state, single_feature_collection()), etag
    if req.path == "/odata/Layers(1000)/Features(1)":
        etag = '"odata-1000-1"'
        if req.if_none_match == etag:
            return 304, "application/json", b"", etag
        return 200, *_conditional_answer(state, ("application/json", ODATA_ENTITY)), etag
    return None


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
        body = json.dumps({"error": {"code": state.callback_error_code, "message": "missing code"}}).encode()
        return 200, "application/json", body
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
        body = b"NOT_A_PNG_PAYLOAD" if state.corrupt_png else MAP_IMAGE[1]
        return 200, "image/png", body
    if "/WMS?" in path and "REQUEST=GetMap" in path:
        return 200, *MAP_IMAGE
    if any(token in path for token in ("/WMS?", "/WMTS?", "/wcs?")) or path.startswith("/wfs?"):
        return 200, "application/xml", b'<wfs:WFS_Capabilities xmlns:wfs="http://www.opengis.net/wfs/2.0"/>'
    if "nonexistent-aot-probe-collection" in path:
        if state.leak_reflection_in_error:
            msg = b'{"error":"System.NotSupportedException: JsonSerializerIsReflectionEnabledByDefault"}'
            return 404, "application/json", msg
        return 404, "application/json", b'{"code":"NotFound","description":"missing"}'
    return 404, "application/json", b'{"error":"not found"}'


def _route_post_mcp(req: PostRequest, state: FakeServerState) -> tuple[int, str, bytes]:
    if "text/plain" in req.content_type:
        return 415, "application/json", b'{"title":"Unsupported Media Type","status":415}'
    tools = [] if state.mcp_tools_need_key and req.api_key != state.mcp_tools_need_key else [state.mcp_tool]
    payload = json.dumps({"jsonrpc": "2.0", "id": 1, "result": {"tools": tools}}).encode()
    if state.mcp_sse_response:
        return 200, "text/event-stream", b"event: message\ndata: " + payload + b"\n\n"
    return 200, "application/json", payload


def _route_post_spec(req: PostRequest, state: FakeServerState) -> tuple[int, str, bytes]:
    if state.admin_key and req.api_key != state.admin_key:
        return 401, "application/json", b'{"title":"Unauthorized","status":401}'
    if req.path == "/v1/spec/validate":
        return 200, "application/json", b'{"isValid":true,"diagnostics":[]}'
    if "text/event-stream" in req.accept:
        return 200, "text/event-stream", _SPEC_SSE
    return 400, "application/json", b'{"code":"accept-required"}'


def _route_post(req: PostRequest, state: FakeServerState) -> tuple[int, str, bytes]:
    if req.path == "/mcp":
        return _route_post_mcp(req, state)
    if req.path == "/stac/search":
        if "text/plain" in req.content_type:
            return 415, "application/json", b'{"title":"Unsupported Media Type","status":415}'
        if req.body.startswith(b"{invalid"):
            return 400, "application/json", b'{"title":"Bad Request","status":400}'
        return 200, *single_feature_collection()
    if req.path.startswith("/v1/spec/"):
        return _route_post_spec(req, state)
    if req.path == "/sharing/rest/generateToken":
        return 200, "application/json", b'{"token":"tok-1","expires":999999}'
    if req.path.endswith("/applyEdits"):
        return 200, "application/json", b'{"addResults":[],"updateResults":[],"deleteResults":[],"success":true}'
    if "/FeatureServer/" in req.path:
        return 200, "application/geo+json", _ANALYTICS_FC
    return 404, "application/json", b'{"error":"not found"}'
