"""GA capability probe definitions, fixture exceptions, and validators for Native AOT parity."""

from __future__ import annotations

import json
import urllib.parse
import xml.etree.ElementTree as ElementTree
from collections.abc import Callable
from dataclasses import dataclass

from feature_response_checks import Verdict, parse_json_object

PARITY_ADMIN_KEY = "AotParityAdminPassword123!"
PARITY_SCIM_TOKEN = "AotParityScimBearerToken0123456789ABCDEF"

_JSON_HEADERS: tuple[tuple[str, str], ...] = (("Content-Type", "application/json"),)
_FORM_HEADERS: tuple[tuple[str, str], ...] = (("Content-Type", "application/x-www-form-urlencoded"),)
_SSE_JSON_HEADERS: tuple[tuple[str, str], ...] = (
    ("Content-Type", "application/json"),
    ("Accept", "text/event-stream"),
)
_BATCH_RECORDS = urllib.parse.quote(
    json.dumps({"records": [{"attributes": {"OBJECTID": 1, "SingleLine": "Harbor City"}}]})
)
_DATE_BIN = urllib.parse.quote('{"calendarBin":{"unit":"month"}}')
_PORTAL_TOKEN_BODY = urllib.parse.urlencode(
    {"username": "admin", "password": PARITY_ADMIN_KEY, "client": "requestip", "f": "json"}
).encode("utf-8")
_SPEC_VALIDATE_BODY = b'{"text":"grammar \\"v1.0\\""}'
_SPEC_APPLY_BODY = b'{"grammarVersion":"grammar/1.0","processFamilyVersion":"family/1.0","nodes":[]}'


@dataclass(frozen=True)
class GaCapabilityRow:
    """One authenticated, licensed GA capability probe expecting HTTP 200."""

    name: str
    method: str
    path_template: str
    validator: str
    capability: str
    body: bytes | None = None
    headers: tuple[tuple[str, str], ...] = ()


GA_CAPABILITY_ROWS: tuple[GaCapabilityRow, ...] = (
    GaCapabilityRow("cap_manifest", "GET", "/api/v1/capabilities/manifest", "capability_manifest", "discovery.capability-manifest"),
    GaCapabilityRow("cap_admin_connections", "GET", "/api/v1/admin/connections", "admin_connections", "admin.control-plane"),
    GaCapabilityRow("cap_geoservices_root", "GET", "/rest/services", "services_directory", "serve.geoservices-root"),
    GaCapabilityRow("cap_geometry_server", "GET", "/rest/services/Utilities/Geometry/GeometryServer", "geometry_service_info", "serve.geoservices-geometry-service"),
    GaCapabilityRow("cap_ogc_records", "GET", "/ogc/records", "landing_page", "serve.ogc-api-records"),
    GaCapabilityRow("cap_sensorthings", "GET", "/sta/v1.1", "service_document", "serve.sensorthings"),
    GaCapabilityRow("cap_ogc_styles", "GET", "/ogc/styles", "styles_list", "styling.ogc-api-styles"),
    GaCapabilityRow("cap_portal_sharing", "GET", "/sharing/rest", "sharing_root", "identity.portal-sharing"),
    GaCapabilityRow("cap_raster_colormaps", "GET", "/api/v1/raster/colormaps", "colormaps_list", "raster.cloud-cog-serving"),
    GaCapabilityRow("cap_vector_tilejson", "GET", "/tiles/{layer}/tile.json", "tilejson_document", "serve.vector-tiles"),
    GaCapabilityRow("cap_vectortileserver", "GET", "/rest/services/cng-ogc/VectorTileServer?f=json", "vectortileserver_info", "serve.geoservices-vectortileserver"),
    GaCapabilityRow("cap_temporal_extent", "GET", "/rest/services/{svc}/FeatureServer/{layer}/temporalExtent", "temporal_extent", "temporal.extent-discovery"),
    GaCapabilityRow("cap_printing_tools", "GET", "/rest/services/Utilities/PrintingTools/GPServer/Export%20Web%20Map%20Task", "print_service_info", "printing.pdf-output"),
    GaCapabilityRow("cap_portal_token", "POST", "/sharing/rest/generateToken", "portal_token", "identity.portal-token", _PORTAL_TOKEN_BODY, _FORM_HEADERS),
    GaCapabilityRow("cap_geocodeserver", "GET", "/rest/services/GeocodeServer?f=json", "geocode_service_info", "serve.geoservices-geocodeserver"),
    GaCapabilityRow("cap_geocoding_forward", "GET", "/rest/services/GeocodeServer/findAddressCandidates?singleLine=Harbor+City&f=json", "geocode_candidates", "geocoding.forward"),
    GaCapabilityRow("cap_geocoding_reverse", "GET", "/rest/services/GeocodeServer/reverseGeocode?location=-122.4194,37.7749&f=json", "geocode_reverse", "geocoding.reverse"),
    GaCapabilityRow("cap_geocoding_batch", "GET", f"/rest/services/GeocodeServer/geocodeAddresses?f=json&addresses={_BATCH_RECORDS}", "geocode_batch", "geocoding.batch"),
    GaCapabilityRow("cap_analytics_buffer", "POST", "/rest/services/{svc}/FeatureServer/{layer}/queryBufferAggregate", "analytics_feature_collection", "analytics.buffer-aggregate", b'{"distance":1000}', _JSON_HEADERS),
    GaCapabilityRow("cap_analytics_clustering", "POST", "/rest/services/{svc}/FeatureServer/{layer}/queryClusters", "analytics_feature_collection", "analytics.clustering", b'{"eps":50000,"minPoints":2}', _JSON_HEADERS),
    GaCapabilityRow("cap_analytics_density", "POST", "/rest/services/{svc}/FeatureServer/{layer}/queryDensity", "analytics_feature_collection", "analytics.density", b'{"cellSize":50000}', _JSON_HEADERS),
    GaCapabilityRow("cap_analytics_spatial_join", "POST", "/rest/services/{svc}/FeatureServer/{layer}/spatialJoin", "analytics_feature_collection", "analytics.spatial-join", b'{"joinLayerId":1001}', _JSON_HEADERS),
    GaCapabilityRow("cap_featureserver_edits", "POST", "/rest/services/{svc}/FeatureServer/{layer}/applyEdits", "apply_edits_result", "editing.featureserver-edits", b"{}", _JSON_HEADERS),
    GaCapabilityRow("cap_enrichment_catalog", "GET", "/api/enrich/catalog", "enrichment_catalog", "enrichment.datasets"),
    GaCapabilityRow("cap_identity_saml", "GET", "/saml/metadata", "saml_metadata_xml", "identity.saml"),
    GaCapabilityRow("cap_identity_scim", "GET", "/scim/v2/ServiceProviderConfig", "scim_config", "identity.scim", None, (("Authorization", f"Bearer {PARITY_SCIM_TOKEN}"),)),
    GaCapabilityRow("cap_routing_solve", "GET", "/rest/services/Routing/NAServer/Route/solve?stops=-122.4194,37.7749;-122.2711,37.8044&f=json", "routing_solve", "routing.solve"),
    GaCapabilityRow("cap_styling_auto_suggest", "GET", "/rest/services/{svc}/FeatureServer/{layer}/generateRenderer", "generated_renderer", "styling.auto-suggest"),
    GaCapabilityRow("cap_temporal_histogram", "GET", f"/rest/services/{{svc}}/FeatureServer/{{layer}}/queryDateBins?binField=observed_at&f=json&bin={_DATE_BIN}", "date_bins", "temporal.histogram"),
    GaCapabilityRow("cap_spec_apply", "POST", "/v1/spec/apply", "spec_apply_sse", "ai.spec-apply", _SPEC_APPLY_BODY, _SSE_JSON_HEADERS),
    GaCapabilityRow("cap_spec_artifacts", "POST", "/v1/spec/validate", "spec_validate", "ai.spec-artifacts", _SPEC_VALIDATE_BODY, _JSON_HEADERS),
    GaCapabilityRow("cap_analytics_content", "GET", "/api/v1/analysis/content/definitions", "analysis_content", "analytics.content"),
    GaCapabilityRow("cap_fieldops_forms", "GET", "/api/v1/admin/forms", "json_array", "fieldops.forms"),
    GaCapabilityRow("cap_import_file", "GET", "/api/v1/admin/import/formats", "import_formats", "import.file"),
    GaCapabilityRow("cap_import_geoservices", "GET", "/api/v1/admin/import/geoservices/jobs", "import_jobs", "import.geoservices"),
    GaCapabilityRow("cap_ops_observability", "GET", "/api/v1/metrics/health", "metrics_health", "ops.observability"),
    GaCapabilityRow("cap_temporal_filtering", "GET", "/api/v1/temporal/services/{svc}/layers/{layer}/capabilities", "temporal_capabilities", "temporal.filtering"),
)

# GA capabilities that require database extensions, binary raster/DEM/NetCDF assets, or
# completed job artifacts absent from the ephemeral PostGIS-only CNG parity container.
GA_CAPABILITY_FIXTURE_EXCEPTIONS: dict[str, str] = {
    "analytics.h3": "postgis/postgis:16-3.4 does not ship the h3-pg extension required by queryH3.",
    "analytics.line-of-sight": "CNG parity fixture seeds vector layers only; no DEM elevation coverage is mounted.",
    "analytics.reporting": "GET /api/v1/analysis/reports/{jobId} requires a completed analysis job artifact.",
    "analytics.slice": "CNG parity fixture seeds vector layers only; no DEM elevation coverage is mounted.",
    "analytics.sun-shadow": "CNG parity fixture seeds vector layers only; no DEM elevation coverage is mounted.",
    "analytics.viewshed": "CNG parity fixture seeds vector layers only; no DEM elevation coverage is mounted.",
    "raster.multidim-coverage": "CNG parity fixture has no S3/LocalStack NetCDF or Zarr multidimensional store.",
    "raster.terrain-rgb": "CNG parity fixture seeds vector layers only; no terrain-RGB elevation coverage is mounted.",
    "serve.elevation": "CNG parity fixture seeds vector layers only; no DEM elevation coverage is mounted.",
    "serve.geoservices-imageserver": "CNG parity fixture seeds vector layers only; no COG/ImageServer mosaic is published.",
    "serve.terrain-quantized-mesh": "CNG parity fixture seeds vector layers only; no quantized-mesh terrain dataset is mounted.",
}


def _read_json_member(body: bytes, member: str, member_type: type) -> tuple[bool, object, str]:
    try:
        value = parse_json_object(body).get(member)
    except ValueError as exc:
        return False, None, str(exc)
    if not isinstance(value, member_type):
        return False, None, f"missing or invalid {member!r} {member_type.__name__}"
    return True, value, "ok"


def check_nonempty_member(member: str, member_type: type) -> Callable[[str, bytes], Verdict]:
    """Build a check that accepts only a JSON object whose member is a non-empty value of member_type."""
    def check(_content_type: str, body: bytes) -> Verdict:
        ok, value, detail = _read_json_member(body, member, member_type)
        if not ok:
            return False, detail
        if not value:
            return False, f"empty {member!r} {member_type.__name__}"
        return True, "ok"

    return check


def check_present_member(member: str, member_type: type) -> Callable[[str, bytes], Verdict]:
    """Build a check that accepts only a JSON object whose member has member_type."""
    def check(_content_type: str, body: bytes) -> Verdict:
        ok, _value, detail = _read_json_member(body, member, member_type)
        return ok, detail

    return check


def _check_apply_edits(_content_type: str, body: bytes) -> Verdict:
    try:
        parsed = parse_json_object(body)
    except ValueError as exc:
        return False, str(exc)
    if parsed.get("success") is not True or not isinstance(parsed.get("addResults"), list):
        return False, "applyEdits reply missing success=true and addResults list"
    return True, "ok"


def _check_saml_metadata(_content_type: str, body: bytes) -> Verdict:
    try:
        root_name = ElementTree.fromstring(body).tag.rpartition("}")[2]
    except ElementTree.ParseError as exc:
        return False, f"SAML metadata is not XML: {exc}"
    return (True, "ok") if root_name == "EntityDescriptor" else (False, f"expected EntityDescriptor, got {root_name}")


def _check_spec_validate(_content_type: str, body: bytes) -> Verdict:
    try:
        parsed = parse_json_object(body)
    except ValueError as exc:
        return False, str(exc)
    if parsed.get("isValid") is not True or not isinstance(parsed.get("diagnostics"), list):
        return False, "spec validate reply missing isValid=true and diagnostics list"
    return True, "ok"


def _parse_sse_block(block: str) -> tuple[str | None, str]:
    event_name: str | None = None
    data_lines: list[str] = []
    for line in block.splitlines():
        if line.startswith("event:"):
            event_name = line[6:].strip()
        elif line.startswith("data:"):
            data_lines.append(line[5:].strip())
    return event_name, "\n".join(data_lines)


def _is_error_diagnostic(diagnostic: object) -> bool:
    if not isinstance(diagnostic, dict):
        return False
    severity = str(diagnostic.get("severity", "")).lower()
    return severity == "error" or diagnostic.get("code") == "spec-apply-unhandled"


def _validate_apply_completed_json(payload: str) -> Verdict:
    try:
        parsed = json.loads(payload)
    except json.JSONDecodeError as exc:
        return False, f"spec apply ApplyCompleted payload is not valid JSON: {exc}"
    if not isinstance(parsed, dict):
        return False, "spec apply ApplyCompleted payload is not a JSON object"
    if _is_error_diagnostic(parsed.get("diagnostic")):
        code = parsed["diagnostic"].get("code") or parsed["diagnostic"].get("severity")
        return False, f"spec apply completed with error diagnostic: {code}"
    summary = parsed.get("summary")
    if not isinstance(summary, dict):
        return False, "spec apply ApplyCompleted payload missing summary object"
    failed_nodes = summary.get("failedNodes")
    if not isinstance(failed_nodes, int) or isinstance(failed_nodes, bool) or failed_nodes != 0:
        return False, f"spec apply reported failedNodes={failed_nodes!r}"
    if summary.get("cancelled") is True:
        return False, "spec apply reported cancelled=true"
    return True, "ok"


def _check_spec_apply_sse(_content_type: str, body: bytes) -> Verdict:
    blocks = body.decode("utf-8", errors="replace").replace("\r\n", "\n").split("\n\n")
    completed = [data for event, data in (_parse_sse_block(b) for b in blocks) if event == "ApplyCompleted"]
    if not completed:
        return False, "spec apply SSE stream missing ApplyCompleted event"
    return _validate_apply_completed_json(completed[-1])


def _check_json_array(_content_type: str, body: bytes) -> Verdict:
    try:
        parsed = json.loads(body.decode("utf-8", errors="replace"))
    except json.JSONDecodeError as exc:
        return False, f"response is not valid JSON: {exc}"
    return (True, "ok") if isinstance(parsed, list) else (False, "response JSON is not an array")


def _check_analytics_feature_collection(_content_type: str, body: bytes) -> Verdict:
    try:
        parsed = parse_json_object(body)
    except ValueError as exc:
        return False, str(exc)
    features = parsed.get("features")
    if parsed.get("type") != "FeatureCollection" or not isinstance(features, list) or not features:
        return False, "analytics reply missing non-empty FeatureCollection"
    return True, f"ok ({len(features)} features)"


def _check_admin_connections(_content_type: str, body: bytes) -> Verdict:
    try:
        parsed = parse_json_object(body)
    except ValueError as exc:
        return False, str(exc)
    if parsed.get("success") is not True or not isinstance(parsed.get("data"), list):
        return False, "admin connections reply missing success=true and data list"
    return True, "ok"


GA_CAPABILITY_VALIDATORS: dict[str, Callable[[str, bytes], Verdict]] = {
    "capability_manifest": check_nonempty_member("capabilities", list),
    "admin_connections": _check_admin_connections,
    "services_directory": check_nonempty_member("services", list),
    "geometry_service_info": check_nonempty_member("serviceDescription", str),
    "styles_list": check_nonempty_member("styles", list),
    "sharing_root": check_present_member("isPortal", bool),
    "colormaps_list": check_nonempty_member("colormaps", list),
    "tilejson_document": check_nonempty_member("tilejson", str),
    "vectortileserver_info": check_nonempty_member("tiles", list),
    "temporal_extent": check_nonempty_member("startTimeField", str),
    "print_service_info": check_nonempty_member("parameters", list),
    "portal_token": check_nonempty_member("token", str),
    "geocode_service_info": check_nonempty_member("serviceDescription", str),
    "geocode_candidates": check_nonempty_member("candidates", list),
    "geocode_reverse": check_nonempty_member("address", dict),
    "geocode_batch": check_nonempty_member("locations", list),
    "analytics_feature_collection": _check_analytics_feature_collection,
    "apply_edits_result": _check_apply_edits,
    "enrichment_catalog": check_present_member("datasets", list),
    "saml_metadata_xml": _check_saml_metadata,
    "scim_config": check_nonempty_member("schemas", list),
    "routing_solve": check_nonempty_member("routes", dict),
    "generated_renderer": check_nonempty_member("symbol", dict),
    "date_bins": check_nonempty_member("fields", list),
    "spec_apply_sse": _check_spec_apply_sse,
    "spec_validate": _check_spec_validate,
    "analysis_content": check_present_member("items", list),
    "json_array": _check_json_array,
    "import_formats": check_nonempty_member("supportedExtensions", list),
    "import_jobs": check_present_member("jobs", list),
    "metrics_health": check_nonempty_member("status", str),
    "temporal_capabilities": check_nonempty_member("cursorKind", str),
}
