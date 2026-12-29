"""Probe definitions, response validators, and reflection-error scanning for NativeAOT parity."""

from __future__ import annotations

import json
import re
import xml.etree.ElementTree as ElementTree
from collections.abc import Callable
from dataclasses import dataclass, field
from http import HTTPStatus
from pathlib import Path

from aot_ga_capability_probes import GA_CAPABILITY_ROWS
from feature_response_checks import (
    Verdict,
    check_entity,
    check_feature_collection,
    check_feature_query_json,
    check_feature_query_pbf,
    check_single_feature_collection,
    parse_json_object,
)
from map_image_check import check_map_image
from parquet_feature_check import check_feature_query_parquet

SCHEMA_VERSION = "honua.eval.aot-runtime-parity.v1"
BINARY_VALIDATORS = frozenset({"feature_query_pbf", "feature_query_parquet", "png_image"})
ERROR_ENVELOPE_KEYS = frozenset(
    {"error", "title", "detail", "code", "message", "status", "type"}
)
REFLECTION_ERROR_RE = re.compile(
    r"NotSupportedException|MissingMetadataException"
    r"|JsonSerializerIsReflectionEnabledByDefault"
    r"|Reflection-based serialization has been disabled"
    r"|\bIL2\d{3}\b|\bIL3\d{3}\b"
)
UNHANDLED_EXCEPTION_RE = re.compile(
    r"unhandled exception|BackgroundService failed|Process terminated"
    r"|Database unavailable for \{RequestPath\}"
    r"|No database connection became free in this server's pool for \{RequestPath\}"
    r"|did not answer in time for \{RequestPath\}"
    r"|\"@l\":\"Fatal\"",
    re.IGNORECASE,
)


@dataclass(frozen=True)
class ParityConfig:
    """Configuration for a NativeAOT runtime parity verification run."""

    base_url: str | None = None
    image: str | None = None
    container_name: str | None = None
    log_file: Path | None = None
    service_id: str = "cng"
    map_service_id: str = "cng-map"
    layer_id: str = "1000"
    wms_layer_name: str = "cng-map:cng-features"
    timeout: float = 15.0
    boot_timeout: float = 120.0
    postgis_image: str = "postgis/postgis:16-3.4"
    api_key: str | None = None
    mcp_api_key: str | None = None
    scorecard: Path | None = None


@dataclass(frozen=True)
class ProbeSpec:
    """Definition of a single HTTP parity probe."""

    name: str
    category: str
    method: str
    path: str
    expected_status: int | tuple[int, ...]
    validator: str
    body: bytes | None = None
    headers: dict[str, str] = field(default_factory=dict)
    capabilities: tuple[str, ...] = ()


@dataclass(frozen=True)
class HttpReply:
    """Captured HTTP response and timing metadata."""

    status: int
    headers: dict[str, str]
    body: bytes
    latency_ms: float
    error: str | None = None


@dataclass(frozen=True)
class ProbeResult:
    """Outcome of executing and validating one probe."""

    name: str
    category: str
    method: str
    path: str
    status_code: int
    expected_status: int | tuple[int, ...]
    latency_ms: float
    passed: bool
    detail: str


def build_probes(cfg: ParityConfig) -> list[ProbeSpec]:
    """Build the ordered health, protocol, capability, and error-path probe suite."""
    return (
        _health_discovery_probes()
        + _geoservices_and_ogc_api_probes(cfg)
        + _ogc_classic_odata_mcp_probes(cfg)
        + _ga_capability_probes(cfg)
        + _error_path_probes()
    )


def _health_discovery_probes() -> list[ProbeSpec]:
    return [
        ProbeSpec("health_live", "health", "GET", "/healthz/live", 200, "non_empty", capabilities=("ops.health",)),
        ProbeSpec("health_ready", "health", "GET", "/healthz/ready", 200, "ready_text", capabilities=("ops.health",)),
        ProbeSpec("openapi", "discovery", "GET", "/openapi.json", 200, "openapi_document"),
        ProbeSpec("conformance", "discovery", "GET", "/ogc/features/conformance", 200, "conformance_list", capabilities=("serve.ogc-api-features",)),
    ]


def _geoservices_and_ogc_api_probes(cfg: ParityConfig) -> list[ProbeSpec]:
    fs = f"/rest/services/{cfg.service_id}/FeatureServer/{cfg.layer_id}/query?where=1%3D1&outFields=*"
    ms = (
        f"/rest/services/{cfg.map_service_id}/MapServer/export"
        "?bbox=-180,-90,180,90&bboxSR=4326&size=256,256&format=png&f=image"
    )
    json_hdr = {"Content-Type": "application/json"}
    return [
        ProbeSpec("featureserver_json", "geoservices", "GET", f"{fs}&f=json", 200, "feature_query_json", capabilities=("serve.geoservices-featureserver",)),
        ProbeSpec("featureserver_pbf", "geoservices", "GET", f"{fs}&f=pbf", 200, "feature_query_pbf", capabilities=("serve.geoservices-featureserver",)),
        ProbeSpec("featureserver_geojson", "geoservices", "GET", f"{fs}&f=geojson", 200, "feature_collection", capabilities=("serve.geoservices-featureserver",)),
        ProbeSpec("featureserver_parquet", "geoservices", "GET", f"{fs}&f=parquet", 200, "feature_query_parquet", capabilities=("serve.geoservices-featureserver",)),
        ProbeSpec("mapserver_png_export", "geoservices", "GET", ms, 200, "png_image", capabilities=("serve.geoservices-mapserver",)),
        ProbeSpec("ogc_api_features", "ogc_api", "GET", "/ogc/features/collections", 200, "collection_list", capabilities=("serve.ogc-api-features",)),
        ProbeSpec("ogc_api_tiles", "ogc_api", "GET", "/ogc/tiles/tileMatrixSets", 200, "tile_matrix_set_list", capabilities=("serve.ogc-api-tiles",)),
        ProbeSpec("ogc_api_maps", "ogc_api", "GET", "/ogc/maps", 200, "landing_page", capabilities=("serve.ogc-api-maps",)),
        ProbeSpec("ogc_api_coverages", "ogc_api", "GET", "/ogc/coverages", 200, "landing_page"),
        ProbeSpec("stac_search", "stac", "POST", "/stac/search", 200, "single_feature_collection", b'{"limit":1}', json_hdr, ("serve.stac",)),
    ]


def _ogc_classic_odata_mcp_probes(cfg: ParityConfig) -> list[ProbeSpec]:
    ms = cfg.map_service_id
    wms_map = (
        f"/rest/services/{ms}/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap"
        f"&LAYERS={cfg.wms_layer_name}&STYLES=&CRS=EPSG:4326&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&FORMAT=image/png"
    )
    mcp_body = b'{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'
    mcp_hdr = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    if cfg.mcp_api_key:
        mcp_hdr["X-API-Key"] = cfg.mcp_api_key
    return [
        ProbeSpec("wfs_20", "ogc_classic", "GET", "/wfs?service=WFS&version=2.0.0&request=GetCapabilities", 200, "capabilities_document", capabilities=("serve.wfs",)),
        ProbeSpec("wms_130", "ogc_classic", "GET", f"/rest/services/{ms}/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities", 200, "capabilities_document", capabilities=("serve.wms",)),
        ProbeSpec("wms_get_map", "ogc_classic", "GET", wms_map, 200, "png_image", capabilities=("serve.wms",)),
        ProbeSpec("wmts", "ogc_classic", "GET", f"/rest/services/{ms}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities", 200, "capabilities_document", capabilities=("serve.wms",)),
        ProbeSpec("wcs_20", "ogc_classic", "GET", f"/ogc/services/{ms}/wcs?SERVICE=WCS&VERSION=2.0.1&REQUEST=GetCapabilities", 200, "capabilities_document", capabilities=("serve.wcs",)),
        ProbeSpec("ogc_weak_etag_304", "ogc_api", "GET", f"/ogc/features/collections/{cfg.layer_id}/items?limit=1", 304, "conditional_weak_etag_304", capabilities=("serve.ogc-api-features",)),
        ProbeSpec("odata", "odata", "GET", "/odata", 200, "service_document", capabilities=("serve.odata",)),
        ProbeSpec("odata_conditional", "odata", "GET", f"/odata/Layers({cfg.layer_id})/Features(1)", 304, "conditional_etag_304", capabilities=("serve.odata",)),
        ProbeSpec("oidc_oauth_callback", "auth", "GET", "/sharing/rest/oauth2/callback", 200, "bad_request_body", capabilities=("identity.oidc",)),
        ProbeSpec("mcp_tools_list", "mcp", "POST", "/mcp", 200, "mcp_tools", mcp_body, mcp_hdr, ("ai.mcp-discovery",)),
    ]


def _ga_capability_probes(cfg: ParityConfig) -> list[ProbeSpec]:
    json_hdr = {"Content-Type": "application/json"}
    probes: list[ProbeSpec] = []
    for name, method, template, status, validator, capability in GA_CAPABILITY_ROWS:
        path = template.format(svc=cfg.service_id, layer=cfg.layer_id)
        body = b"{}" if method == "POST" else None
        headers = json_hdr if method == "POST" else {}
        probes.append(ProbeSpec(name, "ga_capability", method, path, status, validator, body, headers, (capability,)))
    return probes


def _error_path_probes() -> list[ProbeSpec]:
    return [
        ProbeSpec("error_400_bad_request", "error_path", "GET", "/stac/search?bbox=invalid", 400, "error_envelope"),
        ProbeSpec("error_401_unauthorized", "error_path", "GET", "/api/v1/admin/connections", 401, "error_envelope", capabilities=("admin.control-plane",)),
        ProbeSpec("error_404_not_found", "error_path", "GET", "/ogc/features/collections/nonexistent-aot-probe-collection", 404, "error_envelope"),
        ProbeSpec("error_415_unsupported_media", "error_path", "POST", "/mcp", 415, "error_envelope", b"plain-text-payload", {"Content-Type": "text/plain"}),
    ]


def validate_reply(spec: ProbeSpec, reply: HttpReply) -> Verdict:
    """Validate an HTTP probe reply against status and payload invariants."""
    if reply.error:
        return False, f"transport error: {reply.error}"
    expected = spec.expected_status
    matched = reply.status in expected if isinstance(expected, tuple) else reply.status == expected
    if not matched:
        return False, f"expected HTTP {expected}, got {reply.status}"
    validator_fn = VALIDATORS.get(spec.validator)
    if validator_fn is None:
        return False, f"unknown validator: {spec.validator}"
    return validator_fn(reply.headers.get("content-type", ""), reply.body)


def _check_non_empty(_content_type: str, body: bytes) -> Verdict:
    return (True, "ok") if body.strip() else (False, "empty response body")


def check_ready(_content_type: str, body: bytes) -> Verdict:
    """Accept only the readiness text."""
    text = body.decode("utf-8", errors="replace")
    if text.strip().lower() != "ready":
        return False, f"readiness body is not 'Ready': {text[:80]}"
    return True, "ok"


def check_json_list(member: str) -> Callable[[str, bytes], Verdict]:
    """Build a check that accepts only a JSON object whose member is a non-empty list."""
    return _json_member_check(member, list)


def _json_member_check(member: str, member_type: type) -> Callable[[str, bytes], Verdict]:
    def check(_content_type: str, body: bytes) -> Verdict:
        try:
            value = parse_json_object(body).get(member)
        except ValueError as exc:
            return False, str(exc)
        if not isinstance(value, member_type) or not value:
            return False, f"missing or empty {member!r} {member_type.__name__}"
        return True, "ok"

    return check


def _check_capabilities(_content_type: str, body: bytes) -> Verdict:
    try:
        root_name = ElementTree.fromstring(body).tag.rpartition("}")[2]
    except ElementTree.ParseError as exc:
        return False, f"response is not XML: {exc}"
    return (True, "ok") if root_name.endswith("Capabilities") else (False, f"not a capabilities document: {root_name}")


def _extract_mcp_json_text(text: str) -> str:
    if text.startswith(("{", "[")):
        return text
    data_lines = [
        line[5:].strip()
        for line in text.splitlines()
        if line.startswith("data:") and line[5:].strip()
    ]
    return "\n".join(data_lines) if data_lines else text


def _check_mcp_tools(_content_type: str, body: bytes) -> Verdict:
    raw_text = body.decode("utf-8", errors="replace").strip()
    json_text = _extract_mcp_json_text(raw_text)
    try:
        parsed = json.loads(json_text)
    except json.JSONDecodeError as exc:
        return False, f"invalid MCP JSON-RPC response: {exc}"
    result = parsed.get("result") if isinstance(parsed, dict) else None
    tools = result.get("tools") if isinstance(result, dict) else None
    if not isinstance(tools, list):
        return False, "MCP tools/list result missing tools list"
    if not tools:
        return False, "MCP tools/list returned no tools; an anonymous caller is offered none"
    if not all(_is_tool_descriptor(tool) for tool in tools):
        return False, "an MCP tool lacks its name or input schema"
    return True, f"ok ({len(tools)} tools)"


def _is_tool_descriptor(tool: object) -> bool:
    return isinstance(tool, dict) and bool(tool.get("name")) and isinstance(tool.get("inputSchema"), dict)


def _check_error_envelope(_content_type: str, body: bytes) -> Verdict:
    text = body.decode("utf-8", errors="replace")
    if scan_reflection_errors(text):
        return False, "reflection/AOT error leaked in error response body"
    try:
        parsed = json.loads(text)
    except json.JSONDecodeError as exc:
        return False, f"error path did not return valid JSON: {exc}"
    if not isinstance(parsed, dict) or not ERROR_ENVELOPE_KEYS.intersection(parsed.keys()):
        return False, "missing structured JSON error envelope"
    return True, "ok"


def _check_bad_request_body(content_type: str, body: bytes) -> Verdict:
    passed, detail = _check_error_envelope(content_type, body)
    if not passed:
        return passed, detail
    error = json.loads(body).get("error")
    code = error.get("code") if isinstance(error, dict) else None
    return (True, "ok") if code == HTTPStatus.BAD_REQUEST else (False, f"expected body code 400, got {code!r}")


def _check_aot_json_response(_content_type: str, body: bytes) -> Verdict:
    text = body.decode("utf-8", errors="replace")
    if scan_reflection_errors(text):
        return False, "reflection/AOT error leaked in response body"
    try:
        parsed = json.loads(text)
    except json.JSONDecodeError as exc:
        return False, f"response is not valid JSON: {exc}"
    return (True, "ok") if isinstance(parsed, dict) else (False, "response JSON is not an object")


def _check_json_success_object(_content_type: str, body: bytes) -> Verdict:
    text = body.decode("utf-8", errors="replace")
    if scan_reflection_errors(text):
        return False, "reflection/AOT error leaked in response body"
    try:
        parse_json_object(body)
    except ValueError as exc:
        return False, str(exc)
    return True, "ok"


def _check_aot_json_or_xml_response(content_type: str, body: bytes) -> Verdict:
    text = body.decode("utf-8", errors="replace")
    if scan_reflection_errors(text):
        return False, "reflection/AOT error leaked in response body"
    if "xml" in content_type.lower() or text.lstrip().startswith("<"):
        try:
            ElementTree.fromstring(body)
        except ElementTree.ParseError as exc:
            return False, f"response is not XML: {exc}"
        return True, "ok"
    return _check_aot_json_response(content_type, body)


def _check_json_key(member: str) -> Callable[[str, bytes], Verdict]:
    def check(_content_type: str, body: bytes) -> Verdict:
        try:
            parsed = parse_json_object(body)
        except ValueError as exc:
            return False, str(exc)
        return (True, "ok") if member in parsed else (False, f"missing {member!r} member")

    return check


VALIDATORS: dict[str, Callable[[str, bytes], Verdict]] = {
    "non_empty": _check_non_empty,
    "ready_text": check_ready,
    "openapi_document": _json_member_check("paths", dict),
    "conformance_list": check_json_list("conformsTo"),
    "collection_list": check_json_list("collections"),
    "tile_matrix_set_list": check_json_list("tileMatrixSets"),
    "landing_page": check_json_list("links"),
    "service_document": check_json_list("value"),
    "capability_manifest": check_json_list("capabilities"),
    "colormaps_list": check_json_list("colormaps"),
    "print_service_info": check_json_list("parameters"),
    "services_directory": check_json_list("services"),
    "geometry_service_info": _check_json_key("serviceDescription"),
    "sharing_root": _check_json_key("isPortal"),
    "tilejson_document": _check_json_key("tilejson"),
    "json_success_object": _check_json_success_object,
    "aot_json_response": _check_aot_json_response,
    "aot_json_or_xml_response": _check_aot_json_or_xml_response,
    "feature_query_json": check_feature_query_json,
    "feature_query_pbf": check_feature_query_pbf,
    "feature_collection": check_feature_collection,
    "single_feature_collection": check_single_feature_collection,
    "feature_query_parquet": check_feature_query_parquet,
    "png_image": check_map_image,
    "capabilities_document": _check_capabilities,
    "mcp_tools": _check_mcp_tools,
    "error_envelope": _check_error_envelope,
    "bad_request_body": _check_bad_request_body,
}

CONDITIONAL_BODY_CHECKS: dict[str, Callable[[str, bytes], Verdict]] = {
    "conditional_weak_etag_304": check_single_feature_collection,
    "conditional_etag_304": check_entity,
}


def scan_unhandled_exceptions(text: str) -> list[str]:
    """Return every log line that reports an unhandled exception, repeats included."""
    return [line.strip()[:300] for line in text.splitlines() if UNHANDLED_EXCEPTION_RE.search(line)]


def scan_reflection_errors(text: str) -> list[str]:
    """Return deduplicated lines matching NativeAOT/trimming reflection errors."""
    matches: list[str] = []
    seen: set[str] = set()
    for line in text.splitlines():
        stripped = line.strip()
        if stripped and REFLECTION_ERROR_RE.search(stripped) and stripped not in seen:
            seen.add(stripped)
            matches.append(stripped[:300])
    return matches
