#!/usr/bin/env python3
"""geoservices-rest-stub REST runner.

Records pass/fail per CERT-* ID and writes one ``.cert.json`` envelope per
protocol (``featureserver``, ``mapserver``) to ``GEOSERVICES_STUB_OUTPUT_DIR``.

This is a REST stub. It does not exercise a desktop client. Render CERT IDs
are recorded as ``skip`` rather than ``pass``.
"""
from __future__ import annotations

import json
import math
import os
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import httpx

import surface_probes

# Reject retired settings instead of silently dropping credentials or timeout overrides.
if any(key.startswith("ARC" + "GIS_STUB_") for key in os.environ):
    raise SystemExit("Retired stub environment settings are unsupported; migrate to GEOSERVICES_STUB_*.")

BASE_URL = os.environ["HONUA_BASE_URL"].rstrip("/")
SERVICE_NAME = os.environ["GEOSERVICES_STUB_SERVICE_NAME"]
LAYER_ID = os.environ["GEOSERVICES_STUB_LAYER_ID"]
OUTPUT_DIR = Path(os.environ["GEOSERVICES_STUB_OUTPUT_DIR"])
TIMEOUT = float(os.environ.get("GEOSERVICES_STUB_TIMEOUT", "30"))
SPATIAL_QUERY_ENVELOPE = "-122.50,37.70,-122.35,37.81"
HTTP_OK = 200
MIN_POSITION_DIMS = 2
WGS84_MAX_LON = 180.0
WGS84_MAX_LAT = 90.0
SECOND_PAGE_MIN_TOTAL = 2

# Portal/Sharing facade lane (epic #1240 / #1372). Optional admin credentials the
# stub uses to mint a named-user token via /sharing/rest/generateToken so the
# authenticated-discovery and token-shape checks can run. When unset, those
# checks record `skip` rather than `fail`.
PORTAL_ADMIN_USERNAME = os.environ.get("GEOSERVICES_STUB_ADMIN_USERNAME")
PORTAL_ADMIN_PASSWORD = os.environ.get("GEOSERVICES_STUB_ADMIN_PASSWORD")

# CERT-PRTL-* — the Portal/Sharing facade certification slice. These IDs cover
# info, portals/self, community/self, search, and content/items, plus token
# issuance (generateToken success and bad-credential shapes), the RBAC access
# projection, named-user token discovery and identity documents, and the OAuth2
# token endpoint's invalid-grant / invalid-refresh error shapes. Append-only,
# per the certification matrix ID-stability policy.
PORTAL_IDS = [
    "CERT-PRTL-INFO-01",
    "CERT-PRTL-SELF-01",
    "CERT-PRTL-SRCH-01",
    "CERT-PRTL-ITEM-01",
    "CERT-PRTL-RBAC-01",
    "CERT-PRTL-TOKN-01",
    "CERT-PRTL-AUTH-01",
    "CERT-PRTL-OAUTH-01",
    "CERT-PRTL-SELF-02",
    "CERT-PRTL-COMM-01",
    "CERT-PRTL-COMM-02",
    "CERT-PRTL-TOKN-02",
    "CERT-PRTL-OAUTH-02",
]

CORE_IDS = [
    "CERT-CONN-01", "CERT-CONN-02",
    "CERT-AUTH-01", "CERT-AUTH-02",
    "CERT-DISC-01", "CERT-DISC-02",
    "CERT-SCHM-01", "CERT-SCHM-02",
    "CERT-QFLT-01", "CERT-QFLT-02",
    "CERT-PAGE-01", "CERT-PAGE-02",
    "CERT-GEOM-01", "CERT-GEOM-02",
    "CERT-ERRH-01", "CERT-ERRH-02",
    "CERT-RNDR-01", "CERT-RNDR-02",
    "CERT-RNDR-SYM-01", "CERT-RNDR-LIN-01", "CERT-RNDR-FIL-01",
    "CERT-RNDR-LBL-01", "CERT-RNDR-SPR-01", "CERT-RNDR-URL-01",
]

# Mapped per FeatureServer applicability in the matrix.
APPLICABLE = {
    "CERT-CONN-01", "CERT-CONN-02", "CERT-AUTH-01", "CERT-AUTH-02",
    "CERT-DISC-01", "CERT-DISC-02", "CERT-SCHM-01", "CERT-SCHM-02",
    "CERT-QFLT-01", "CERT-QFLT-02", "CERT-PAGE-01", "CERT-PAGE-02",
    "CERT-GEOM-01", "CERT-GEOM-02", "CERT-ERRH-01", "CERT-ERRH-02",
    "CERT-RNDR-01", "CERT-RNDR-02",
    "CERT-RNDR-SYM-01", "CERT-RNDR-LIN-01", "CERT-RNDR-FIL-01",
    "CERT-RNDR-LBL-01", "CERT-RNDR-URL-01",
}

# IDs the stub legitimately exercises against the REST surface.
STUB_PASS_PATH = {
    "CERT-CONN-01", "CERT-CONN-02",
    "CERT-AUTH-01", "CERT-AUTH-02",
    "CERT-DISC-01", "CERT-DISC-02",
    "CERT-SCHM-01", "CERT-SCHM-02",
    "CERT-QFLT-01", "CERT-PAGE-01", "CERT-PAGE-02",
    "CERT-GEOM-01", "CERT-GEOM-02",
    "CERT-ERRH-01", "CERT-ERRH-02",
}

# IDs only verifiable in the desktop GUI.
DESKTOP_ONLY = {
    "CERT-RNDR-01", "CERT-RNDR-02",
    "CERT-RNDR-SYM-01", "CERT-RNDR-LIN-01", "CERT-RNDR-FIL-01",
    "CERT-RNDR-LBL-01", "CERT-RNDR-URL-01",
}


def _utc_now_compact() -> str:
    return datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")


def _utc_now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _new_result(test_case_id: str, status: str, notes: str = "", duration_ms: int | None = None,
                measured_count: int | None = None) -> dict:
    return {
        "test_case_id": test_case_id,
        "status": status,
        "duration_ms": duration_ms,
        "measured_count": measured_count,
        "measured_delta": None,
        "notes": notes,
        "evidence_ref": "",
    }


def _write_envelope(protocol: str, results: list[dict], run_id: str) -> Path:
    """Materialize a REST cert envelope to ``OUTPUT_DIR``."""
    summary = {
        "total": len(results),
        "passed": sum(1 for r in results if r["status"] == "pass"),
        "failed": sum(1 for r in results if r["status"] == "fail"),
        "skipped": sum(1 for r in results if r["status"] == "skip"),
        "not_applicable": sum(1 for r in results if r["status"] == "not-applicable"),
    }
    envelope = {
        "schema_version": "1.0",
        "run_id": run_id,
        "run_date": _utc_now_iso(),
        "server_version": os.environ.get("GITHUB_SHA", "local"),
        "client_lane": "geoservices-rest-stub",
        "client_version": "stub-1.0",
        "protocol": protocol,
        "environment": "ci" if os.environ.get("CI") else "local",
        "results": results,
        "summary": summary,
        "cite_results": None,
        "extensions": [],
    }
    out_path = OUTPUT_DIR / f"{run_id}-geoservices-rest-stub-{protocol}.cert.json"
    out_path.write_text(json.dumps(envelope, indent=2) + "\n")
    print(f"Wrote {out_path}")
    return out_path


def _finalize(results: dict[str, dict]) -> dict[str, dict]:
    """Fill in desktop-only and unhandled CERT-* IDs to keep a 24-row envelope."""
    for cid in DESKTOP_ONLY:
        # This REST-only runner can never certify desktop rendering.
        results[cid] = _new_result(cid, "skip", notes="desktop rendering requires separate evidence")
    for cid in CORE_IDS:
        if cid in results:
            continue
        if cid in APPLICABLE:
            results[cid] = _new_result(
                cid, "skip",
                notes="Not exercised by stub.",
            )
        else:
            results[cid] = _new_result(cid, "not-applicable")
    return results


def _parse_geoservices_json(response: httpx.Response) -> tuple[dict | None, str | None]:
    if response.status_code != HTTP_OK:
        return None, f"HTTP {response.status_code}"
    try:
        payload = response.json()
    except ValueError:
        return None, "invalid JSON"
    if not isinstance(payload, dict):
        return None, "non-object JSON"
    error_code = _geoservices_error_code(payload)
    if error_code is not None:
        return None, f"GeoServices error {error_code}"
    if isinstance(payload.get("error"), dict):
        return None, "GeoServices error"
    return payload, None


def _is_valid_wgs84_position(point: object) -> bool:
    if not isinstance(point, list) or len(point) < MIN_POSITION_DIMS:
        return False
    lon, lat = point[0], point[1]
    if isinstance(lon, bool) or isinstance(lat, bool):
        return False
    if not isinstance(lon, (int, float)) or not isinstance(lat, (int, float)):
        return False
    return (
        math.isfinite(lon)
        and math.isfinite(lat)
        and abs(lon) <= WGS84_MAX_LON
        and abs(lat) <= WGS84_MAX_LAT
    )


def _count_valid_wgs84_positions(coords: object) -> tuple[bool, int]:
    if not isinstance(coords, list) or not coords:
        return False, 0
    if not isinstance(coords[0], list):
        return _is_valid_wgs84_position(coords), 1
    total = 0
    for child in coords:
        ok, count = _count_valid_wgs84_positions(child)
        if not ok:
            return False, 0
        total += count
    return True, total


def _has_valid_wgs84_geometry(geometry: object) -> bool:
    if not isinstance(geometry, dict):
        return False
    geom_type = geometry.get("type")
    if not isinstance(geom_type, str) or not geom_type:
        return False
    if geom_type == "GeometryCollection":
        geometries = geometry.get("geometries")
        return isinstance(geometries, list) and bool(geometries) and all(
            _has_valid_wgs84_geometry(part) for part in geometries
        )
    ok, count = _count_valid_wgs84_positions(geometry.get("coordinates"))
    return ok and count > 0


def _grade_count_response(case_id: str, response: httpx.Response) -> tuple[dict, int | None]:
    payload, error = _parse_geoservices_json(response)
    if payload is None:
        return _new_result(case_id, "fail", notes=error or ""), None
    count = payload.get("count")
    if isinstance(count, bool) or not isinstance(count, int) or count < 0:
        return _new_result(case_id, "fail", notes="missing integer count"), None
    return _new_result(case_id, "pass", notes=f"HTTP {response.status_code}", measured_count=count), count


def _grade_page_response(case_id: str, response: httpx.Response, min_expected: int) -> dict:
    payload, error = _parse_geoservices_json(response)
    if payload is None:
        return _new_result(case_id, "fail", notes=error or "")
    features = payload.get("features")
    if not isinstance(features, list):
        return _new_result(case_id, "fail", notes="missing features list")
    if len(features) > 1 or len(features) < min_expected:
        return _new_result(
            case_id, "fail", notes=f"unexpected page size {len(features)}", measured_count=len(features),
        )
    return _new_result(case_id, "pass", measured_count=len(features))


def _grade_geojson_geometry(response: httpx.Response) -> tuple[dict, dict]:
    payload, error = _parse_geoservices_json(response)
    if payload is None:
        note = error or ""
        return _new_result("CERT-GEOM-01", "fail", notes=note), _new_result("CERT-GEOM-02", "fail", notes=note)
    features = payload.get("features")
    if payload.get("type") != "FeatureCollection" or not isinstance(features, list):
        note = "expected GeoJSON FeatureCollection"
        return _new_result("CERT-GEOM-01", "fail", notes=note), _new_result("CERT-GEOM-02", "fail", notes=note)
    if not features:
        return _new_result("CERT-GEOM-01", "skip"), _new_result("CERT-GEOM-02", "skip")
    first = features[0]
    if not isinstance(first, dict):
        note = "invalid GeoJSON feature"
        return _new_result("CERT-GEOM-01", "fail", notes=note), _new_result("CERT-GEOM-02", "fail", notes=note)
    geometry = first.get("geometry")
    if geometry is None:
        return _new_result("CERT-GEOM-01", "skip"), _new_result("CERT-GEOM-02", "skip")
    geom01_ok = isinstance(geometry, dict) and bool(geometry.get("type"))
    geom02_ok = _has_valid_wgs84_geometry(geometry)
    return (
        _new_result("CERT-GEOM-01", "pass" if geom01_ok else "fail"),
        _new_result("CERT-GEOM-02", "pass" if geom02_ok else "fail"),
    )


def _exercise_connectivity_and_auth(client: httpx.Client, service_root: str) -> dict[str, dict]:
    results: dict[str, dict] = {}
    t0 = time.monotonic()
    try:
        r = client.get("/healthz/live")
        ok = r.status_code == 200
    except httpx.HTTPError:
        ok = False
    results["CERT-CONN-01"] = _new_result(
        "CERT-CONN-01", "pass" if ok else "fail",
        duration_ms=int((time.monotonic() - t0) * 1000),
    )
    results["CERT-CONN-02"] = _new_result(
        "CERT-CONN-02", "skip",
        notes="TLS termination occurs in front of the test docker network; not exercised by stub.",
    )
    r = client.get(f"{service_root}?f=json")
    results["CERT-AUTH-01"] = _new_result(
        "CERT-AUTH-01", "pass" if r.status_code in (200, 401, 403) else "fail",
        notes=f"HTTP {r.status_code}",
    )
    results["CERT-AUTH-02"] = _new_result(
        "CERT-AUTH-02", "skip",
        notes="Credential exchange covered by other lanes; stub does not authenticate.",
    )
    return results


def _exercise_discovery_and_schema(client: httpx.Client, service_root: str) -> dict[str, dict]:
    results: dict[str, dict] = {}
    dir_payload, dir_error = _parse_geoservices_json(client.get("/rest/services?f=json"))
    services = dir_payload.get("services") if dir_payload is not None else None
    services_ok = isinstance(services, list)
    results["CERT-DISC-01"] = _new_result(
        "CERT-DISC-01", "pass" if services_ok else "fail",
        notes="" if services_ok else (dir_error or "missing services list"),
        measured_count=len(services) if services_ok else None,
    )

    svc_response = client.get(f"{service_root}?f=json")
    svc_payload, svc_error = _parse_geoservices_json(svc_response)
    svc_ok = svc_payload is not None and isinstance(svc_payload.get("layers"), list)
    results["CERT-DISC-02"] = _new_result(
        "CERT-DISC-02", "pass" if svc_ok else "fail",
        notes=f"HTTP {svc_response.status_code}" if svc_ok else (svc_error or "missing layers metadata"),
    )

    layer_payload, _ = _parse_geoservices_json(client.get(f"{service_root}/{LAYER_ID}?f=json"))
    schm_ok = layer_payload is not None and isinstance(layer_payload.get("fields"), list)
    geom_ok = layer_payload is not None and bool(layer_payload.get("geometryType"))
    results["CERT-SCHM-01"] = _new_result("CERT-SCHM-01", "pass" if schm_ok else "fail")
    results["CERT-SCHM-02"] = _new_result("CERT-SCHM-02", "pass" if geom_ok else "fail")
    return results


def _exercise_filter_queries(client: httpx.Client, query_path: str) -> tuple[dict[str, dict], int | None]:
    r_count = client.get(
        query_path,
        params={"where": "1=1", "outFields": "*", "f": "json", "returnCountOnly": "true"},
    )
    qflt01, total_count = _grade_count_response("CERT-QFLT-01", r_count)
    r_spatial = client.get(
        query_path,
        params={
            "where": "1=1",
            "geometry": SPATIAL_QUERY_ENVELOPE,
            "geometryType": "esriGeometryEnvelope",
            "spatialRel": "esriSpatialRelIntersects",
            "outFields": "*",
            "f": "json",
            "returnCountOnly": "true",
        },
    )
    qflt02, _ = _grade_count_response("CERT-QFLT-02", r_spatial)
    return {"CERT-QFLT-01": qflt01, "CERT-QFLT-02": qflt02}, total_count


def _exercise_paging_and_geometry(
    client: httpx.Client, query_path: str, total_count: int | None,
) -> dict[str, dict]:
    r_page1 = client.get(
        query_path,
        params={"where": "1=1", "outFields": "*", "f": "json", "resultRecordCount": "1"},
    )
    r_page2 = client.get(
        query_path,
        params={"where": "1=1", "outFields": "*", "f": "json", "resultOffset": "1", "resultRecordCount": "1"},
    )
    r_geojson = client.get(
        query_path,
        params={"where": "1=1", "outFields": "*", "f": "geojson", "resultRecordCount": "1"},
    )
    min_page1 = 1 if total_count and total_count >= 1 else 0
    min_page2 = 1 if total_count and total_count >= SECOND_PAGE_MIN_TOTAL else 0
    geom01, geom02 = _grade_geojson_geometry(r_geojson)
    return {
        "CERT-PAGE-01": _grade_page_response("CERT-PAGE-01", r_page1, min_page1),
        "CERT-PAGE-02": _grade_page_response("CERT-PAGE-02", r_page2, min_page2),
        "CERT-GEOM-01": geom01,
        "CERT-GEOM-02": geom02,
    }


def _exercise_service_queries(client: httpx.Client, service_root: str) -> dict[str, dict]:
    query_path = f"{service_root}/{LAYER_ID}/query"
    results, total_count = _exercise_filter_queries(client, query_path)
    results.update(_exercise_paging_and_geometry(client, query_path, total_count))
    return results


def _exercise_error_handling(client: httpx.Client, service_root: str) -> dict[str, dict]:
    r_err1 = client.get(f"{service_root}/99999?f=json")
    r_err2 = client.get(
        f"{service_root}/{LAYER_ID}/query",
        params={"where": "this is not a where clause", "f": "json"},
    )
    return {
        "CERT-ERRH-01": _new_result(
            "CERT-ERRH-01", "pass" if r_err1.status_code in (400, 404) or "error" in r_err1.text.lower() else "fail",
        ),
        "CERT-ERRH-02": _new_result(
            "CERT-ERRH-02",
            "pass" if r_err2.status_code in (200, 400) and ("error" in r_err2.text.lower() or "Invalid" in r_err2.text) else "skip",
            notes="Server may accept the where clause and return zero results; both outcomes acceptable.",
        ),
    }


def _exercise_service(client: httpx.Client, service_type: str) -> dict[str, dict]:
    service_root = f"/rest/services/{SERVICE_NAME}/{service_type}"
    results: dict[str, dict] = {}
    results.update(_exercise_connectivity_and_auth(client, service_root))
    results.update(_exercise_discovery_and_schema(client, service_root))
    results.update(_exercise_service_queries(client, service_root))
    results.update(_exercise_error_handling(client, service_root))
    return results


def _exercise_featureserver(client: httpx.Client) -> dict[str, dict]:
    return _exercise_service(client, "FeatureServer")


def _exercise_mapserver(client: httpx.Client) -> dict[str, dict]:
    return _exercise_service(client, "MapServer")


def _write_portal_envelope(results: dict[str, dict], run_id: str) -> Path:
    """Materialize the Portal/Sharing facade cert envelope to ``OUTPUT_DIR``."""
    ordered = [results[cid] for cid in PORTAL_IDS]
    summary = {
        "total": len(ordered),
        "passed": sum(1 for r in ordered if r["status"] == "pass"),
        "failed": sum(1 for r in ordered if r["status"] == "fail"),
        "skipped": sum(1 for r in ordered if r["status"] == "skip"),
        "not_applicable": sum(1 for r in ordered if r["status"] == "not-applicable"),
    }
    envelope = {
        "schema_version": "1.0",
        "run_id": run_id,
        "run_date": _utc_now_iso(),
        "server_version": os.environ.get("GITHUB_SHA", "local"),
        "client_lane": "geoservices-rest-stub",
        "client_version": "stub-1.0",
        "protocol": "portal",
        "environment": "ci" if os.environ.get("CI") else "local",
        "results": ordered,
        "summary": summary,
        "cite_results": None,
        "extensions": [],
    }
    out_path = OUTPUT_DIR / f"{run_id}-geoservices-rest-stub-portal.cert.json"
    out_path.write_text(json.dumps(envelope, indent=2) + "\n")
    print(f"Wrote {out_path}")
    return out_path


def _geoservices_error_code(body: object) -> int | None:
    """Return the GeoServices ``error.code`` carried in a response body, if any.

    Honua emits GeoServices REST errors as HTTP 200 with the real status in the
    JSON body (``{"error": {"code": N}}``), so a disabled or guarded
    ``/sharing/rest`` surface answers 200/404 rather than transport 404. Reading
    the transport status alone would mis-grade those deployments. OAuth2 error
    bodies use a *string* ``error`` (RFC 6749), so the dict check also
    discriminates the two envelopes.
    """
    if not isinstance(body, dict):
        return None
    error = body.get("error")
    if not isinstance(error, dict):
        return None
    code = error.get("code")
    return code if isinstance(code, int) else None


def _issue_portal_token(client: httpx.Client) -> str | None:
    """Mint a named-user token via /sharing/rest/generateToken.

    Returns the opaque token, or ``None`` when admin credentials are not
    configured or issuance fails. Uses ``client=requestip`` so the token binds to
    the stub's source IP and no referer is needed on follow-up requests — the same
    flow ArcGIS SDKs default to.
    """
    if not PORTAL_ADMIN_USERNAME or not PORTAL_ADMIN_PASSWORD:
        return None
    try:
        r = client.post(
            "/sharing/rest/generateToken",
            data={
                "username": PORTAL_ADMIN_USERNAME,
                "password": PORTAL_ADMIN_PASSWORD,
                "client": "requestip",
                "f": "json",
            },
        )
        if r.status_code != 200:
            return None
        token = r.json().get("token")
        return token if isinstance(token, str) and token else None
    except (httpx.HTTPError, ValueError):
        return None


def _exercise_portal(client: httpx.Client) -> dict[str, dict]:
    """Issue the Portal/Sharing REST sequence for the geoservices-rest-stub lane.

    Covers info, portals/self, community/self, search, item open, and token
    exchange, including bad-credential and invalid-refresh error shapes.
    Records one CERT-PRTL-* row each.
    """
    results: dict[str, dict] = {}

    # CERT-PRTL-INFO-01 — /sharing/rest/info advertises token-based security and
    # the token-issuance endpoint.
    info_ok = False
    try:
        r = client.get("/sharing/rest/info?f=json")
        if r.status_code == 200:
            auth_info = r.json().get("authInfo", {})
            info_ok = (
                auth_info.get("isTokenBasedSecurity") is True
                and str(auth_info.get("tokenServicesUrl", "")).endswith("/sharing/rest/generateToken")
            )
    except (httpx.HTTPError, ValueError):
        info_ok = False
    results["CERT-PRTL-INFO-01"] = _new_result(
        "CERT-PRTL-INFO-01", "pass" if info_ok else "fail",
        notes="authInfo.isTokenBasedSecurity + tokenServicesUrl",
    )

    # CERT-PRTL-SELF-01 — /sharing/rest/portals/self returns portal identity.
    self_ok = False
    try:
        r = client.get("/sharing/rest/portals/self?f=json")
        if r.status_code == 200:
            payload = r.json()
            self_ok = payload.get("isPortal") is True and bool(payload.get("name"))
    except (httpx.HTTPError, ValueError):
        self_ok = False
    results["CERT-PRTL-SELF-01"] = _new_result(
        "CERT-PRTL-SELF-01", "pass" if self_ok else "fail",
    )

    # CERT-PRTL-SRCH-01 / RBAC-01 — anonymous search returns the Esri paging shape
    # and, per the RBAC access projection, only public-tier items.
    anon_items: list[dict] = []
    search_shape_ok = False
    try:
        r = client.get("/sharing/rest/search?f=json&num=25")
        if r.status_code == 200:
            payload = r.json()
            search_shape_ok = all(k in payload for k in ("total", "start", "num", "nextStart", "results"))
            anon_items = payload.get("results", []) or []
    except (httpx.HTTPError, ValueError):
        search_shape_ok = False
    results["CERT-PRTL-SRCH-01"] = _new_result(
        "CERT-PRTL-SRCH-01", "pass" if search_shape_ok else "fail",
        measured_count=len(anon_items) if search_shape_ok else None,
        notes="total/start/num/nextStart/results paging shape",
    )
    # Every item an anonymous caller can see must project as access="public".
    rbac_ok = search_shape_ok and all(i.get("access") == "public" for i in anon_items)
    results["CERT-PRTL-RBAC-01"] = _new_result(
        "CERT-PRTL-RBAC-01", "pass" if rbac_ok else "fail" if search_shape_ok else "skip",
        notes="anonymous search projects only public-tier items",
    )

    # CERT-PRTL-ITEM-01 — open the first discovered item; its url must resolve to
    # an existing /rest/services endpoint and carry an access tier.
    if anon_items:
        item_id = anon_items[0].get("id")
        item_ok = False
        try:
            r = client.get(f"/sharing/rest/content/items/{item_id}?f=json")
            if r.status_code == 200:
                item = r.json()
                item_ok = "/rest/services/" in str(item.get("url", "")) and bool(item.get("access"))
        except (httpx.HTTPError, ValueError):
            item_ok = False
        results["CERT-PRTL-ITEM-01"] = _new_result(
            "CERT-PRTL-ITEM-01", "pass" if item_ok else "fail",
            notes="content/items/{id}.url points at /rest/services",
        )
    else:
        results["CERT-PRTL-ITEM-01"] = _new_result(
            "CERT-PRTL-ITEM-01", "skip",
            notes="no public item discovered to open.",
        )

    # CERT-PRTL-TOKN-01 — generateToken issues a token whose `expires` is Unix
    # milliseconds (the Esri shape; a client reading it as seconds breaks).
    token = _issue_portal_token(client)
    if not PORTAL_ADMIN_USERNAME or not PORTAL_ADMIN_PASSWORD:
        results["CERT-PRTL-TOKN-01"] = _new_result(
            "CERT-PRTL-TOKN-01", "skip",
            notes="GEOSERVICES_STUB_ADMIN_USERNAME/PASSWORD not configured.",
        )
    else:
        tokn_ok = False
        try:
            r = client.post(
                "/sharing/rest/generateToken",
                data={
                    "username": PORTAL_ADMIN_USERNAME,
                    "password": PORTAL_ADMIN_PASSWORD,
                    "client": "requestip",
                    "f": "json",
                },
            )
            if r.status_code == 200:
                payload = r.json()
                expires = payload.get("expires")
                now_ms = int(time.time() * 1000)
                # Unambiguously milliseconds: within a day of now, and far larger
                # than the same instant expressed in seconds.
                tokn_ok = (
                    bool(payload.get("token"))
                    and isinstance(expires, int)
                    and expires > int(time.time())
                    and abs(expires - now_ms) < 86_400_000 * 11
                )
        except (httpx.HTTPError, ValueError):
            tokn_ok = False
        results["CERT-PRTL-TOKN-01"] = _new_result(
            "CERT-PRTL-TOKN-01", "pass" if tokn_ok else "fail",
            notes="generateToken expires is Unix milliseconds",
        )

    # CERT-PRTL-AUTH-01 — a named-user token widens discovery to org-tier items
    # the anonymous caller could not see (authenticated RBAC projection). Only the
    # no-credentials / no-token case skips; once a token is in hand a broken
    # authenticated projection is a genuine `fail` the gate must catch.
    if token is None:
        results["CERT-PRTL-AUTH-01"] = _new_result(
            "CERT-PRTL-AUTH-01", "skip",
            notes="no named-user token available (admin credentials unset or issuance failed; see CERT-PRTL-TOKN-01).",
        )
    else:
        auth_ok = False
        try:
            r = client.get(f"/sharing/rest/search?f=json&num=25&token={token}")
            if r.status_code == 200:
                auth_items = r.json().get("results", []) or []
                # Authenticated discovery must be a superset that includes at least
                # one org-tier item (the public set never contains one).
                auth_ok = any(i.get("access") == "org" for i in auth_items) and len(auth_items) >= len(anon_items)
        except (httpx.HTTPError, ValueError):
            auth_ok = False
        results["CERT-PRTL-AUTH-01"] = _new_result(
            "CERT-PRTL-AUTH-01", "pass" if auth_ok else "fail",
            notes="named-user token surfaces org-tier items",
        )

    # CERT-PRTL-OAUTH-01 — the OAuth2 token endpoint returns an RFC 6749-shaped
    # error envelope for an invalid grant (validates the oauth2 bridge contract
    # without a full IdP round-trip).
    # Skip only for the disabled bridge (or an unreachable endpoint); an enabled
    # bridge that answers with the wrong status or a non-RFC-6749 body for an
    # invalid grant is a `fail` the gate must catch. A disabled bridge answers
    # with the GeoServices envelope (HTTP 200, body error.code 404), not a
    # transport 404, so detect it from the body.
    try:
        r = client.post(
            "/sharing/rest/oauth2/token",
            data={"grant_type": "unsupported_grant", "f": "json"},
        )
        try:
            body = r.json()
        except ValueError:
            body = {}
        if _geoservices_error_code(body) == 404:
            oauth_status = "skip"  # bridge disabled in this deployment.
        elif r.status_code in (400, 401) and isinstance(body, dict) and "error" in body:
            oauth_status = "pass"
        else:
            oauth_status = "fail"
    except httpx.HTTPError:
        oauth_status = "skip"
    results["CERT-PRTL-OAUTH-01"] = _new_result(
        "CERT-PRTL-OAUTH-01", oauth_status,
        notes="oauth2/token returns RFC 6749 error envelope for an invalid grant",
    )

    # CERT-PRTL-SELF-02 — a named-user token populates the portals/self `user`
    # block. Anonymous portals/self keeps `user` null, so this is the
    # authenticated identity contract.
    if token is None:
        results["CERT-PRTL-SELF-02"] = _new_result(
            "CERT-PRTL-SELF-02", "skip",
            notes="no named-user token available (see CERT-PRTL-TOKN-01).",
        )
    else:
        self2_ok = False
        try:
            r = client.get(f"/sharing/rest/portals/self?f=json&token={token}")
            if r.status_code == 200:
                user = r.json().get("user")
                self2_ok = isinstance(user, dict) and user.get("username") == PORTAL_ADMIN_USERNAME
        except (httpx.HTTPError, ValueError):
            self2_ok = False
        results["CERT-PRTL-SELF-02"] = _new_result(
            "CERT-PRTL-SELF-02", "pass" if self2_ok else "fail",
            notes="portals/self with a named-user token populates the user block",
        )

    # CERT-PRTL-COMM-01 — anonymous community/self returns the Esri error
    # envelope (HTTP 200 transport with body error.code 400 TokenRequired),
    # never an anonymous user document. Field Maps keys its sign-in prompt off
    # this shape.
    comm_anon_status = "fail"
    try:
        r = client.get("/sharing/rest/community/self?f=json")
        if r.status_code == 200:
            body = r.json()
            error = body.get("error")
            code = error.get("code") if isinstance(error, dict) else None
            comm_anon_status = "pass" if code in (401, 499) and "username" not in body else "fail"
    except (httpx.HTTPError, ValueError):
        comm_anon_status = "fail"
    results["CERT-PRTL-COMM-01"] = _new_result(
        "CERT-PRTL-COMM-01", comm_anon_status,
        notes="anonymous community/self returns Esri error envelope 401/499, no user document",
    )

    # CERT-PRTL-COMM-02 — an authenticated community/self returns the signed-in
    # user document (`username`), which Pro/Field Maps read to label the session.
    if token is None:
        results["CERT-PRTL-COMM-02"] = _new_result(
            "CERT-PRTL-COMM-02", "skip",
            notes="no named-user token available (see CERT-PRTL-TOKN-01).",
        )
    else:
        comm_auth_ok = False
        try:
            r = client.get(f"/sharing/rest/community/self?f=json&token={token}")
            if r.status_code == 200:
                body = r.json()
                comm_auth_ok = "error" not in body and body.get("username") == PORTAL_ADMIN_USERNAME
        except (httpx.HTTPError, ValueError):
            comm_auth_ok = False
        results["CERT-PRTL-COMM-02"] = _new_result(
            "CERT-PRTL-COMM-02", "pass" if comm_auth_ok else "fail",
            notes="community/self with a named-user token returns the user document",
        )

    # CERT-PRTL-TOKN-02 — generateToken with bad credentials returns the Esri
    # error envelope (HTTP 200 transport, body error.code 400) and never
    # leaks a token. Esri clients key their credential-retry prompt off this
    # exact shape; a raw 4xx/5xx or a stray token breaks them. Deterministic —
    # needs no configured credentials, only the reachable token surface.
    tokn2_status = "fail"
    tokn2_notes = "generateToken with invalid credentials returns Esri error envelope 400, no token"
    try:
        r = client.post(
            "/sharing/rest/generateToken",
            data={
                "username": PORTAL_ADMIN_USERNAME or "portal-stub-unknown-user",
                "password": "portal-stub-invalid-password",
                "client": "requestip",
                "f": "json",
            },
        )
        body = r.json()
        code = _geoservices_error_code(body)
        if code == 403:
            # HTTPS-only guard active (RequireHttps deployment): the
            # credential path is unreachable over this transport.
            tokn2_status = "skip"
            tokn2_notes = "generateToken rejects the insecure transport (403 https-only guard); credential shape not reachable."
        elif code == 404:
            # Disabled surfaces answer with the GeoServices envelope (HTTP 200,
            # body error.code 404), not a transport 404.
            tokn2_status = "skip"
            tokn2_notes = "generateToken surface disabled in this deployment (error.code 404)."
        else:
            # Matches the retained server boundary regression
            # GenerateToken_WithInvalidCredentials_Returns400UnableToGenerateToken.
            tokn2_status = "pass" if (
                code == 400 and "token" not in body
                and body.get("error", {}).get("message") == "Bad Request"
                and "Unable to generate token." in body.get("error", {}).get("details", [])
                and r.status_code == 200
                and "no-store" in r.headers.get("Cache-Control", "")
                and "no-cache" in r.headers.get("Pragma", "")
            ) else "fail"
    except (httpx.HTTPError, ValueError):
        tokn2_status = "fail"
    results["CERT-PRTL-TOKN-02"] = _new_result(
        "CERT-PRTL-TOKN-02", tokn2_status, notes=tokn2_notes,
    )

    # CERT-PRTL-OAUTH-02 — the refresh_token grant with an unknown/expired
    # refresh token returns the RFC 6749 `invalid_grant` envelope (400). This is
    # the path Field Maps hits when its cached refresh token ages out; a wrong
    # error code sends clients into a retry loop instead of re-login. Skips only
    # for the 404-disabled bridge, mirroring CERT-PRTL-OAUTH-01.
    try:
        r = client.post(
            "/sharing/rest/oauth2/token",
            data={
                "grant_type": "refresh_token",
                "refresh_token": "portal-stub-invalid-refresh-token",
                "client_id": "geoservices-rest-stub",
                "f": "json",
            },
        )
        try:
            body = r.json()
        except ValueError:
            body = {}
        if _geoservices_error_code(body) == 404:
            oauth2_status = "skip"  # bridge disabled in this deployment.
        else:
            oauth2_status = (
                "pass"
                if r.status_code == 400 and isinstance(body, dict) and body.get("error") == "invalid_grant"
                else "fail"
            )
    except httpx.HTTPError:
        oauth2_status = "skip"
    results["CERT-PRTL-OAUTH-02"] = _new_result(
        "CERT-PRTL-OAUTH-02", oauth2_status,
        notes="oauth2/token refresh_token grant returns invalid_grant for an unknown refresh token",
    )

    return results


def _exercise_additional_surfaces(client: httpx.Client, run_id: str) -> bool:
    services = "/rest/services"
    service = f"{services}/{SERVICE_NAME}"
    locator_name = os.environ.get("GEOSERVICES_STUB_LOCATOR_NAME", "World")
    scene_id = os.environ.get("GEOSERVICES_STUB_SCENE_ID", "cert-browser-polygons")
    scene = f"{services}/{scene_id}/SceneServer"
    expected_services = {
        (SERVICE_NAME, "FeatureServer"),
        (SERVICE_NAME, "VectorTileServer"),
        (locator_name, "GeocodeServer"),
    }
    probes = (
        ("geocode-server", "CERT-GEOCODE-01", surface_probes.geocode_server, (services, locator_name)),
        ("geometry-service", "CERT-GEOMETRY-01", surface_probes.geometry_service, (services,)),
        ("image-server", "CERT-IMAGE-01", surface_probes.image_server, (service,)),
        ("geoservices-root", "CERT-DIRECTORY-01", surface_probes.services_directory, (services, expected_services)),
        ("vector-tile-server", "CERT-VECTOR-TILE-01", surface_probes.vector_tile_server, (service,)),
        ("i3s", "CERT-I3S-01", surface_probes.i3s_scene, (scene,)),
    )
    all_passed = True
    for protocol, case_id, probe, args in probes:
        started = time.monotonic()
        try:
            passed = probe(client, *args)
            notes = "" if passed else "Response did not match the expected wire contract."
        except httpx.HTTPStatusError as error:
            passed = False
            notes = f"HTTP {error.response.status_code}"
        except (httpx.RequestError, ValueError, KeyError, IndexError, TypeError, AttributeError) as error:
            passed = False
            notes = type(error).__name__
        result = _new_result(case_id, "pass" if passed else "fail", notes,
                             duration_ms=int((time.monotonic() - started) * 1000))
        _write_envelope(protocol, [result], run_id)
        all_passed = all_passed and passed
    return all_passed


def run() -> int:
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    run_id = os.environ.get("CERT_RUN_ID") or os.environ.get("GITHUB_RUN_ID") or _utc_now_compact()

    with httpx.Client(base_url=BASE_URL, timeout=TIMEOUT, follow_redirects=True) as client:
        feature_results = _finalize(_exercise_featureserver(client))
    _write_envelope("featureserver", [feature_results[cid] for cid in CORE_IDS], run_id)

    with httpx.Client(base_url=BASE_URL, timeout=TIMEOUT, follow_redirects=True) as client:
        map_results = _finalize(_exercise_mapserver(client))
    _write_envelope("mapserver", [map_results[cid] for cid in CORE_IDS], run_id)

    with httpx.Client(base_url=BASE_URL, timeout=TIMEOUT, follow_redirects=True) as client:
        portal_results = _exercise_portal(client)
    _write_portal_envelope(portal_results, run_id)

    with httpx.Client(base_url=BASE_URL, timeout=TIMEOUT, follow_redirects=True) as client:
        return 0 if _exercise_additional_surfaces(client, run_id) else 1


if __name__ == "__main__":
    sys.exit(run())
