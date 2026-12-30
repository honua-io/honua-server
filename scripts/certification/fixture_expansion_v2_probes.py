"""Live HTTP probe helpers and HS256 token minting for FIX2-* fixture runs."""
from __future__ import annotations

import base64
import hashlib
import hmac
import http.client
import json
import math
import re
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from typing import Any

LEAK_MARKERS = (
    "stack trace",
    "system.exception",
    "npgsql",
    "connection string",
    "postgres://",
    "password=",
    "traceback (most recent call last)",
)
DEFAULT_TIMEOUT_SECONDS = 15.0
DEFAULT_EDR_COLLECTION = "2000"
DEFAULT_EDITABLE_COLLECTION = "10"
DEFAULT_PMTILES_CANDIDATES = (
    "/api/v1/tiles/pmtiles/pmtiles/test_service/0/WebMercatorQuad.pmtiles",
    "/api/v1/tiles/pmtiles/pmtiles/t-public/test_service/0/WebMercatorQuad.pmtiles",
)
OIDC_ISSUER = "https://cert-auth.honua.test"
OIDC_AUDIENCE = "honua-client-compat"
TOKEN_LIFETIME_SECONDS = 300
EXPIRED_IAT_OFFSET_SECONDS = 600
EXPIRED_EXP_OFFSET_SECONDS = 60
MIN_BYTE_RANGE_END = 15
MAX_FULL_RANGE_COMPARE_BYTES = 1048576
WIRE_DRAIN_TIMEOUT_SECONDS = 0.5
HTTP_OK, HTTP_PARTIAL_CONTENT, HTTP_NOT_MODIFIED, HTTP_PRECONDITION_FAILED = 200, 206, 304, 412
EARTH_RADIUS_METERS = 6378137.0
VALID_3857_WKIDS = frozenset({3857, 102100})
DEFAULT_DEGREE_TOLERANCE, DEFAULT_METER_TOLERANCE = 1e-6, 0.5
MIN_STATUS_PARTS, COORD_PAIR_LEN = 2, 2
MAX_LON_DEG, MAX_LAT_DEG, MAX_MERCATOR_LAT_DEG = 180.0, 90.0, 85.06
UNBOUNDED_RECORD_REQUEST, PAST_EOF_OFFSET, UNSATISFIABLE_RANGE_START = 100000, 999999, 999999999
ANTIMERIDIAN_BBOX = (179.5, -10.0, 180.0, 10.0)
WFS_CRS02_BBOX_COORDS = (37.70, -122.50, 37.735, -122.455)
WFS_CRS02_BBOX_EXPECTED = ("alpha", "beta", "gamma")
LIM05_BBOX_QUERIES = ("not-a-bbox", "-123,40,-122,37", "-200,-95,200,95")
CONTENT_RANGE_RE = re.compile(r"^bytes (\d+)-(\d+)/(\d+)$")
UNSATISFIABLE_RANGE_RE = re.compile(r"^bytes \*/(\d+)$")
CANONICAL_SEED_POINTS: dict[str, tuple[float, float]] = {
    "alpha": (-122.4900, 37.7100), "beta": (-122.4750, 37.7200), "gamma": (-122.4600, 37.7300),
    "delta": (-122.4450, 37.7400), "epsilon": (-122.4300, 37.7500), "zeta": (-122.4150, 37.7600),
    "eta": (-122.4000, 37.7700), "theta": (-122.3850, 37.7800), "iota": (-122.3700, 37.7900),
}
CLIENT_ERROR_CASES = frozenset({"FIX2-CRS-04", "FIX2-LIM-02", "FIX2-LIM-04"})


@dataclass(frozen=True)
class ProbeRequest:
    method: str
    path: str
    headers: dict[str, str]
    body: bytes | None = None
    check_no_leak: bool = False


@dataclass(frozen=True)
class HttpResult:
    status: int
    headers: dict[str, str]
    body: str
    error: str | None
    raw_body: bytes = b""


@dataclass(frozen=True)
class RunSettings:
    base_url: str
    timeout: float
    api_key: str
    reader_token: str
    cross_tenant_token: str
    expired_token: str
    pmtiles_path: str
    edr_collection: str
    editable_collection: str


def _b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def mint_hs256_jwt(claims: dict[str, Any], signing_key: str) -> str:
    header = _b64url(json.dumps({"alg": "HS256", "typ": "JWT"}, separators=(",", ":")).encode("utf-8"))
    payload = _b64url(json.dumps(claims, separators=(",", ":")).encode("utf-8"))
    signing_input = f"{header}.{payload}".encode("ascii")
    sig = _b64url(hmac.new(signing_key.encode("utf-8"), signing_input, hashlib.sha256).digest())
    return f"{header}.{payload}.{sig}"


def _mint_role_token(signing_key: str, extra_claims: dict[str, Any], offsets: tuple[int, int]) -> str:
    now = int(time.time())
    claims = {
        "iss": OIDC_ISSUER,
        "aud": OIDC_AUDIENCE,
        "roles": ["viewer"],
        "iat": now + offsets[0],
        "exp": now + offsets[1],
        **extra_claims,
    }
    return mint_hs256_jwt(claims, signing_key)


def _derive_tokens(options: dict[str, Any]) -> tuple[str, str, str]:
    signing_key = str(options.get("oidc_signing_key", ""))
    reader = str(options.get("reader_token", ""))
    cross_tenant = str(options.get("cross_tenant_token", ""))
    expired = str(options.get("expired_token", ""))
    if signing_key and not reader:
        reader = _mint_role_token(signing_key, {"sub": "cert-reader"}, (0, TOKEN_LIFETIME_SECONDS))
    if signing_key and not cross_tenant:
        cross_tenant = _mint_role_token(signing_key, {"sub": "cert-tenant-a", "tenant": "tenant-a"}, (0, TOKEN_LIFETIME_SECONDS))
    if signing_key and not expired:
        expired = _mint_role_token(signing_key, {"sub": "cert-expired"}, (-EXPIRED_IAT_OFFSET_SECONDS, -EXPIRED_EXP_OFFSET_SECONDS))
    return reader, cross_tenant, expired


def http_call(base_url: str, probe: ProbeRequest, timeout: float) -> HttpResult:
    url = f"{base_url.rstrip('/')}{probe.path}"
    req = urllib.request.Request(url, data=probe.body, headers=probe.headers, method=probe.method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            headers = {k.lower(): v for k, v in resp.headers.items()}
            raw = resp.read()
            return HttpResult(resp.status, headers, raw.decode("utf-8", errors="replace"), None, raw)
    except urllib.error.HTTPError as err:
        headers = {k.lower(): v for k, v in err.headers.items()}
        raw = err.read()
        return HttpResult(err.code, headers, raw.decode("utf-8", errors="replace"), None, raw)
    except (urllib.error.URLError, TimeoutError, OSError, http.client.HTTPException) as err:
        return HttpResult(0, {}, "", str(err), b"")


def _parse_wire_response(raw: bytes) -> HttpResult:
    head_bytes, sep, body_bytes = raw.partition(b"\r\n\r\n")
    if not sep:
        return HttpResult(0, {}, "", "incomplete HTTP response headers", raw)
    lines = head_bytes.decode("iso-8859-1", errors="replace").split("\r\n")
    parts = lines[0].split(" ", 2)
    if len(parts) < MIN_STATUS_PARTS or not parts[1].isdigit():
        return HttpResult(0, {}, "", f"malformed HTTP status line: {lines[0]!r}", body_bytes)
    headers = {k.strip().lower(): v.strip() for line in lines[1:] if ":" in line for k, v in [line.split(":", 1)]}
    return HttpResult(int(parts[1]), headers, body_bytes.decode("utf-8", errors="replace"), None, body_bytes)


def _drain_wire_bytes(sock: Any, timeout: float) -> bytes:
    buf = bytearray()
    while b"\r\n\r\n" not in buf and (chunk := sock.recv(4096)):
        buf.extend(chunk)
    sock.settimeout(min(timeout, WIRE_DRAIN_TIMEOUT_SECONDS))
    try:
        while chunk := sock.recv(4096):
            buf.extend(chunk)
    except TimeoutError:
        pass
    return bytes(buf)


def _http_call_raw_wire(base_url: str, probe: ProbeRequest, timeout: float) -> HttpResult:
    parsed = urllib.parse.urlsplit(f"{base_url.rstrip('/')}{probe.path}")
    conn_cls = http.client.HTTPSConnection if parsed.scheme == "https" else http.client.HTTPConnection
    path_with_query = f"{parsed.path or '/'}{f'?{parsed.query}' if parsed.query else ''}"
    conn = conn_cls(parsed.hostname or "", parsed.port, timeout=timeout)
    try:
        conn.request(probe.method, path_with_query, body=probe.body, headers={**probe.headers, "Connection": "close"})
        return _parse_wire_response(_drain_wire_bytes(conn.sock, timeout))
    except (OSError, http.client.HTTPException) as err:
        return HttpResult(0, {}, "", str(err), b"")
    finally:
        conn.close()


def resolve_pmtiles_path(base_url: str, configured: str, timeout: float) -> str:
    if configured:
        return configured
    for candidate in DEFAULT_PMTILES_CANDIDATES:
        res = http_call(base_url, ProbeRequest("HEAD", candidate, {}), timeout)
        if res.status in (HTTP_OK, HTTP_PARTIAL_CONTENT):
            return candidate
    return DEFAULT_PMTILES_CANDIDATES[0]


def build_settings(base_url: str, options: dict[str, Any]) -> RunSettings:
    timeout = float(options.get("timeout", DEFAULT_TIMEOUT_SECONDS))
    reader, cross_tenant, expired = _derive_tokens(options)
    pmtiles_path = resolve_pmtiles_path(base_url, str(options.get("pmtiles_path", "")), timeout)
    return RunSettings(
        base_url=base_url,
        timeout=timeout,
        api_key=str(options.get("api_key", "")),
        reader_token=reader,
        cross_tenant_token=cross_tenant,
        expired_token=expired,
        pmtiles_path=pmtiles_path,
        edr_collection=str(options.get("edr_collection", DEFAULT_EDR_COLLECTION)),
        editable_collection=str(options.get("editable_collection", DEFAULT_EDITABLE_COLLECTION)),
    )


def _check_leak(body: str) -> str | None:
    lowered = body.lower()
    leaked = [marker for marker in LEAK_MARKERS if marker in lowered]
    return f"denial response leaked internal markers: {leaked}" if leaked else None


def _is_finite_number(value: Any) -> bool:
    return not isinstance(value, bool) and isinstance(value, (int, float)) and math.isfinite(value)


def _is_plain_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _case_tolerance(case: dict[str, Any], default: float) -> float:
    tol = (case.get("expectedResult") or {}).get("tolerance")
    return float(tol["value"]) if isinstance(tol, dict) and _is_finite_number(tol.get("value")) else default


def _parse_json_object(body: str) -> tuple[dict[str, Any] | None, str | None]:
    try:
        parsed = json.loads(body)
    except json.JSONDecodeError as exc:
        return None, f"response body is not valid JSON: {exc}"
    return (parsed, None) if isinstance(parsed, dict) else (None, "response JSON must be an object")


def _project_wgs84_to_3857(lon: float, lat: float) -> tuple[float, float]:
    return (
        EARTH_RADIUS_METERS * math.radians(lon),
        EARTH_RADIUS_METERS * math.log(math.tan(math.pi / 4.0 + math.radians(lat) / 2.0)),
    )


def _inverse_3857_to_wgs84(x: float, y: float) -> tuple[float, float]:
    return (
        math.degrees(x / EARTH_RADIUS_METERS),
        math.degrees(2.0 * math.atan(math.exp(y / EARTH_RADIUS_METERS)) - math.pi / 2.0),
    )


def _matches_canonical_lon_lat(coord: tuple[float, float], name: str | None, tol: float) -> bool:
    lon, lat = coord
    candidates = [CANONICAL_SEED_POINTS[name]] if name in CANONICAL_SEED_POINTS else list(CANONICAL_SEED_POINTS.values())
    return any(abs(lon - elon) <= tol and abs(lat - elat) <= tol for elon, elat in candidates)


def _extract_geojson_points(features: list[Any]) -> tuple[list[tuple[str | None, tuple[float, float]]], str | None]:
    points: list[tuple[str | None, tuple[float, float]]] = []
    for feat in features:
        if not isinstance(feat, dict):
            return [], "GeoJSON feature entry must be an object"
        geom = feat.get("geometry")
        if geom is None:
            continue
        coords = geom.get("coordinates") if isinstance(geom, dict) else None
        if not isinstance(coords, list) or len(coords) < COORD_PAIR_LEN or not (_is_finite_number(coords[0]) and _is_finite_number(coords[1])):
            return [], "GeoJSON point feature has invalid coordinates"
        props = feat.get("properties") if isinstance(feat.get("properties"), dict) else {}
        name = props.get("name") if isinstance(props.get("name"), str) else None
        points.append((name, (float(coords[0]), float(coords[1]))))
    return points, None


def _check_crs01(case: dict[str, Any], res: HttpResult) -> str | None:
    payload, err = _parse_json_object(res.body)
    if err or payload is None:
        return err
    features = payload.get("features")
    if payload.get("type") != "FeatureCollection" or not isinstance(features, list) or not features:
        return "FIX2-CRS-01 requires a non-empty GeoJSON FeatureCollection"
    points, parse_err = _extract_geojson_points(features)
    if parse_err or not points:
        return parse_err or "FIX2-CRS-01 returned no point geometries"
    tol = _case_tolerance(case, DEFAULT_DEGREE_TOLERANCE)
    for name, (lon, lat) in points:
        if not (-MAX_LON_DEG <= lon <= MAX_LON_DEG and -MAX_LAT_DEG <= lat <= MAX_LAT_DEG) or not _matches_canonical_lon_lat((lon, lat), name, tol):
            return f"CRS84 coordinate [{lon}, {lat}] does not match canonical [lon, lat] fixture within {tol} deg"
    return None


def _parse_gml_positions(root: ET.Element) -> tuple[list[tuple[float, float]], str | None]:
    positions: list[tuple[float, float]] = []
    for elem in root.iter():
        srs = elem.attrib.get("srsName")
        if srs and ("4326" not in srs or "crs84" in srs.lower()):
            return [], f"WFS EPSG:4326 response carried unexpected srsName={srs!r}"
        if elem.tag.split("}")[-1] != "pos" or not elem.text:
            continue
        parts = elem.text.strip().split()
        if len(parts) < COORD_PAIR_LEN:
            return [], f"malformed gml:pos {elem.text!r}"
        positions.append((float(parts[0]), float(parts[1])))
    return positions, None


def _parse_crs02_positions(case: dict[str, Any], res: HttpResult) -> tuple[list[tuple[float, float]], str | None]:
    try:
        positions, err = _parse_gml_positions(ET.fromstring(res.body))
    except (ET.ParseError, ValueError) as exc:
        return [], f"FIX2-CRS-02 invalid GML XML/coordinates: {exc}"
    if err or not positions:
        return [], err or "FIX2-CRS-02 returned no gml:pos coordinates"
    tol = _case_tolerance(case, DEFAULT_DEGREE_TOLERANCE)
    for lat, lon in positions:
        if not (-MAX_LAT_DEG <= lat <= MAX_LAT_DEG and -MAX_LON_DEG <= lon <= MAX_LON_DEG) or not _matches_canonical_lon_lat((lon, lat), None, tol):
            return [], f"EPSG:4326 gml:pos [{lat}, {lon}] does not match canonical [lat, lon] fixture within {tol} deg"
    return positions, None


def _check_crs02_bbox_selection(positions: list[tuple[float, float]], tol: float) -> str | None:
    min_lat, min_lon, max_lat, max_lon = WFS_CRS02_BBOX_COORDS
    for lat, lon in positions:
        if not (min_lat - tol <= lat <= max_lat + tol and min_lon - tol <= lon <= max_lon + tol):
            return f"EPSG:4326 BBOX returned out-of-box gml:pos [{lat}, {lon}]"
    for name in WFS_CRS02_BBOX_EXPECTED:
        elon, elat = CANONICAL_SEED_POINTS[name]
        if not any(abs(lat - elat) <= tol and abs(lon - elon) <= tol for lat, lon in positions):
            return f"EPSG:4326 lat-first BBOX missed expected seed point {name!r}"
    return None


def _run_wfs_epsg4326_axis_order(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    base = "/ogc/services/test_service/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=test_service:0&SRSNAME=urn:ogc:def:crs:EPSG::4326"
    base_probe = ProbeRequest("GET", f"{base}&COUNT=5", {})
    base_res = http_call(settings.base_url, base_probe, settings.timeout)
    if base_res.error or base_res.status != HTTP_OK:
        return _result_row(case, base_probe, (base_res.status, base_res.error or f"expected 200, got {base_res.status}"))
    _, base_err = _parse_crs02_positions(case, base_res)
    if base_err:
        return _result_row(case, base_probe, (base_res.status, base_err))
    bbox_param = ",".join(str(v) for v in WFS_CRS02_BBOX_COORDS) + ",urn:ogc:def:crs:EPSG::4326"
    bbox_probe = ProbeRequest("GET", f"{base}&BBOX={bbox_param}&COUNT=5", {})
    bbox_res = http_call(settings.base_url, bbox_probe, settings.timeout)
    if bbox_res.error or bbox_res.status != HTTP_OK:
        return _result_row(case, bbox_probe, (bbox_res.status, bbox_res.error or f"expected 200 for lat-first BBOX, got {bbox_res.status}"))
    positions, pos_err = _parse_crs02_positions(case, bbox_res)
    if pos_err:
        return _result_row(case, bbox_probe, (bbox_res.status, pos_err))
    tol = _case_tolerance(case, DEFAULT_DEGREE_TOLERANCE)
    return _result_row(case, bbox_probe, (bbox_res.status, _check_crs02_bbox_selection(positions, tol)))


def _check_projected_point(point: tuple[float, float], name: str | None, tol: float) -> str | None:
    x, y = point
    try:
        inv_lon, inv_lat = _inverse_3857_to_wgs84(x, y)
    except (OverflowError, ValueError):
        return f"EPSG:3857 coordinate ({x}, {y}) overflowed inverse projection"
    if not (-MAX_LON_DEG <= inv_lon <= MAX_LON_DEG and -MAX_MERCATOR_LAT_DEG <= inv_lat <= MAX_MERCATOR_LAT_DEG):
        return f"EPSG:3857 coordinate ({x}, {y}) inverted outside WGS84 bounds"
    rt_x, rt_y = _project_wgs84_to_3857(inv_lon, inv_lat)
    if math.hypot(rt_x - x, rt_y - y) > tol:
        return f"EPSG:3857 round-trip drift exceeded {tol} m"
    candidates = [CANONICAL_SEED_POINTS[name]] if name in CANONICAL_SEED_POINTS else list(CANONICAL_SEED_POINTS.values())
    if not any(math.hypot(x - _project_wgs84_to_3857(elon, elat)[0], y - _project_wgs84_to_3857(elon, elat)[1]) <= tol for elon, elat in candidates):
        return f"EPSG:3857 coordinate ({x}, {y}) missed canonical fixture tolerance {tol} m"
    return None


def _check_crs03(case: dict[str, Any], res: HttpResult) -> str | None:
    payload, err = _parse_json_object(res.body)
    if err or payload is None:
        return err
    sr = payload.get("spatialReference")
    sr_ids = {sr.get("wkid"), sr.get("latestWkid")} if isinstance(sr, dict) else set()
    features = payload.get("features")
    if not (sr_ids & VALID_3857_WKIDS) or not isinstance(features, list) or not features:
        return "FIX2-CRS-03 requires EPSG:3857 spatialReference and non-empty features"
    tol = _case_tolerance(case, DEFAULT_METER_TOLERANCE)
    checked = 0
    for feat in features:
        geom = feat.get("geometry") if isinstance(feat, dict) else None
        if not isinstance(geom, dict) or not (_is_finite_number(geom.get("x")) and _is_finite_number(geom.get("y"))):
            continue
        attrs = feat.get("attributes") if isinstance(feat.get("attributes"), dict) else {}
        pt_err = _check_projected_point((float(geom["x"]), float(geom["y"])), attrs.get("name") if isinstance(attrs.get("name"), str) else None, tol)
        if pt_err:
            return pt_err
        checked += 1
    return None if checked > 0 else "FIX2-CRS-03 returned no projected point geometries"


def _check_client_error_body(res: HttpResult) -> str | None:
    if not res.body.strip():
        return "client error response body must not be empty"
    leak = _check_leak(res.body)
    if leak:
        return leak
    parsed, _ = _parse_json_object(res.body)
    if parsed and (parsed.get("type") in ("FeatureCollection", "Coverage") or isinstance(parsed.get("features"), list)):
        return "client error response silently returned a feature/coverage payload"
    return None


def _check_lim03(res: HttpResult) -> str | None:
    payload, err = _parse_json_object(res.body)
    if err or payload is None:
        return err
    if payload.get("type") != "FeatureCollection" or payload.get("features") != []:
        return "FIX2-LIM-03 requires an empty GeoJSON FeatureCollection"
    matched = payload.get("numberMatched")
    if not _is_plain_int(payload.get("numberReturned")) or payload["numberReturned"] != 0:
        return "FIX2-LIM-03 requires numberReturned == 0"
    if not _is_plain_int(matched) or not (0 <= matched < PAST_EOF_OFFSET):
        return f"FIX2-LIM-03 requires valid non-negative numberMatched, got {matched!r}"
    links = payload.get("links")
    if not isinstance(links, list) or any(isinstance(link, dict) and link.get("rel") == "next" for link in links):
        return "FIX2-LIM-03 requires links array with no next link"
    return None


def _check_http04(res: HttpResult) -> str | None:
    match = UNSATISFIABLE_RANGE_RE.fullmatch(res.headers.get("content-range", "").strip())
    if not match or not (0 < int(match.group(1)) < UNSATISFIABLE_RANGE_START):
        return f"FIX2-HTTP-04 requires valid Content-Range 'bytes */<len>', got {res.headers.get('content-range')!r}"
    return _check_leak(res.body)


def _check_auth_denial(probe: ProbeRequest, res: HttpResult) -> str | None:
    leak = _check_leak(res.body)
    if leak:
        return leak
    auth_val = probe.headers.get("Authorization", "")
    raw_token = auth_val.removeprefix("Bearer ").strip() if auth_val.startswith("Bearer ") else ""
    for secret in (raw_token, probe.headers.get("X-API-Key", "").strip()):
        if secret and secret in res.body:
            return "denial response echoed caller credential"
    parsed, _ = _parse_json_object(res.body)
    if parsed and (parsed.get("type") == "FeatureCollection" or isinstance(parsed.get("features"), list) or isinstance(parsed.get("services"), list)):
        return "denial response leaked protected resource payload"
    return None


def _check_static_invariant(case: dict[str, Any], probe: ProbeRequest, res: HttpResult) -> str | None:
    checks = {
        "FIX2-CRS-01": lambda: _check_crs01(case, res),
        "FIX2-CRS-03": lambda: _check_crs03(case, res),
        "FIX2-LIM-03": lambda: _check_lim03(res),
        "FIX2-HTTP-04": lambda: _check_http04(res),
    }
    if case["id"] in checks:
        return checks[case["id"]]()
    if case["id"] in CLIENT_ERROR_CASES:
        return _check_client_error_body(res)
    return _check_auth_denial(probe, res) if probe.check_no_leak else None


def _result_row(case: dict[str, Any], probe: ProbeRequest, outcome: tuple[int | None, str | None]) -> dict[str, Any]:
    status_code, error = outcome
    return {
        "id": case["id"],
        "family": case["family"],
        "status": "pass" if error is None else "fail",
        "statusCode": status_code,
        "method": probe.method,
        "path": probe.path,
        "error": error,
    }


def _evaluate_probe(case: dict[str, Any], probe: ProbeRequest, settings: RunSettings) -> dict[str, Any]:
    res = http_call(settings.base_url, probe, settings.timeout)
    expected_codes = case["expectedResult"].get("statusCodes") or []
    error = res.error
    if error is None and res.status not in expected_codes:
        error = f"expected status in {expected_codes}, got {res.status}"
    if error is None:
        error = _check_static_invariant(case, probe, res)
    return _result_row(case, probe, (res.status, error))


def _validate_bbox_page(res: HttpResult, tol: float) -> tuple[dict[str, Any] | None, str | None]:
    if res.error or res.status != HTTP_OK:
        return None, res.error or f"expected 200, got {res.status}"
    payload, err = _parse_json_object(res.body)
    if err or payload is None:
        return None, err
    features = payload.get("features")
    if payload.get("type") != "FeatureCollection" or not isinstance(features, list):
        return None, "FIX2-CRS-05 requires a GeoJSON FeatureCollection"
    if not _is_plain_int(payload.get("numberReturned")) or payload["numberReturned"] != len(features):
        return None, "FIX2-CRS-05 requires numberReturned matching returned features length"
    points, parse_err = _extract_geojson_points(features)
    if parse_err:
        return None, parse_err
    min_lon, min_lat, max_lon, max_lat = ANTIMERIDIAN_BBOX
    for _, (lon, lat) in points:
        if not (min_lon - tol <= lon <= max_lon + tol and min_lat - tol <= lat <= max_lat + tol):
            return None, f"antimeridian bbox returned out-of-bounds point [{lon}, {lat}]"
    return payload, None


def _run_antimeridian_bbox(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    probe = ProbeRequest("GET", "/ogc/features/collections/0/items?bbox=179.5,-10,180.0,10&limit=5", {})
    tol = _case_tolerance(case, DEFAULT_DEGREE_TOLERANCE)
    first = http_call(settings.base_url, probe, settings.timeout)
    p1, err = _validate_bbox_page(first, tol)
    if err or p1 is None:
        return _result_row(case, probe, (first.status, err))
    second = http_call(settings.base_url, probe, settings.timeout)
    p2, err2 = _validate_bbox_page(second, tol)
    if err2 or p2 is None:
        return _result_row(case, probe, (second.status, err2))
    same = p1["features"] == p2["features"] and p1.get("numberMatched") == p2.get("numberMatched")
    return _result_row(case, probe, (first.status, None if same else "antimeridian bbox responses were not deterministic"))


def _query_layer_limit_metadata(settings: RunSettings) -> tuple[int | None, int | None]:
    meta_res = http_call(settings.base_url, ProbeRequest("GET", "/rest/services/test_service/FeatureServer/0?f=json", {}), settings.timeout)
    meta, _ = _parse_json_object(meta_res.body) if meta_res.status == HTTP_OK else (None, None)
    max_rec = meta["maxRecordCount"] if meta and _is_plain_int(meta.get("maxRecordCount")) and meta["maxRecordCount"] > 0 else None
    cnt_res = http_call(settings.base_url, ProbeRequest("GET", "/rest/services/test_service/FeatureServer/0/query?where=1%3D1&returnCountOnly=true&f=json", {}), settings.timeout)
    cnt, _ = _parse_json_object(cnt_res.body) if cnt_res.status == HTTP_OK else (None, None)
    total = cnt["count"] if cnt and _is_plain_int(cnt.get("count")) and cnt["count"] >= 0 else None
    return max_rec, total


def _validate_limit_payload(payload: dict[str, Any], max_rec: int | None, total_count: int | None) -> str | None:
    features = payload.get("features")
    if payload.get("type") == "FeatureCollection" or not isinstance(features, list) or not (0 < len(features) < UNBOUNDED_RECORD_REQUEST):
        return "FIX2-LIM-01 requires a bounded non-empty GeoServices JSON feature list"
    exceeded = payload.get("exceededTransferLimit")
    if not isinstance(exceeded, bool):
        return "FIX2-LIM-01 requires boolean exceededTransferLimit"
    if max_rec is None:
        return "FIX2-LIM-01 could not read positive maxRecordCount from layer metadata"
    if total_count is None:
        return "FIX2-LIM-01 could not read total count from returnCountOnly=true"
    if len(features) > max_rec:
        return f"returned {len(features)} features exceeding maxRecordCount {max_rec}"
    if total_count > len(features) and not exceeded:
        return f"returned {len(features)} of {total_count} features without exceededTransferLimit=true"
    return None


def _run_malformed_bbox(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    expected_codes = case["expectedResult"].get("statusCodes") or []
    last_probe = ProbeRequest("GET", f"/ogc/features/collections/0/items?bbox={LIM05_BBOX_QUERIES[0]}", {})
    last_status = 0
    for bbox_val in LIM05_BBOX_QUERIES:
        last_probe = ProbeRequest("GET", f"/ogc/features/collections/0/items?bbox={bbox_val}", {})
        res = http_call(settings.base_url, last_probe, settings.timeout)
        last_status = res.status
        if res.error or res.status not in expected_codes:
            return _result_row(case, last_probe, (res.status, res.error or f"bbox={bbox_val}: expected status in {expected_codes}, got {res.status}"))
        body_err = _check_client_error_body(res)
        if body_err:
            return _result_row(case, last_probe, (res.status, f"bbox={bbox_val}: {body_err}"))
    return _result_row(case, last_probe, (last_status, None))


def _run_max_record_limit(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    probe = ProbeRequest("GET", f"/rest/services/test_service/FeatureServer/0/query?where=1%3D1&resultRecordCount={UNBOUNDED_RECORD_REQUEST}&f=json", {})
    res = http_call(settings.base_url, probe, settings.timeout)
    if res.error or res.status != HTTP_OK:
        return _result_row(case, probe, (res.status, res.error or f"expected 200, got {res.status}"))
    payload, err = _parse_json_object(res.body)
    if err or payload is None:
        return _result_row(case, probe, (res.status, err))
    max_rec, total_count = _query_layer_limit_metadata(settings)
    return _result_row(case, probe, (res.status, _validate_limit_payload(payload, max_rec, total_count)))


def _verify_range_slice(settings: RunSettings, chunk: bytes, total: int) -> str | None:
    if total <= MAX_FULL_RANGE_COMPARE_BYTES:
        full = http_call(settings.base_url, ProbeRequest("GET", settings.pmtiles_path, {}), settings.timeout)
        if full.error or full.status != HTTP_OK or len(full.raw_body) != total:
            return full.error or f"full artifact GET status={full.status} len={len(full.raw_body)} expected={total}"
        return None if full.raw_body[: len(chunk)] == chunk else "byte-range slice does not match full artifact"
    wider = http_call(settings.base_url, ProbeRequest("GET", settings.pmtiles_path, {"Range": f"bytes=0-{min(total - 1, MIN_BYTE_RANGE_END + 16)}"}), settings.timeout)
    if wider.error or wider.status != HTTP_PARTIAL_CONTENT:
        return wider.error or f"wider range GET returned {wider.status}"
    return None if wider.raw_body[: len(chunk)] == chunk else "byte-range slice does not match overlapping range"


def _run_byte_range(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    probe = ProbeRequest("GET", settings.pmtiles_path, {"Range": f"bytes=0-{MIN_BYTE_RANGE_END}"})
    res = http_call(settings.base_url, probe, settings.timeout)
    if res.error or res.status != HTTP_PARTIAL_CONTENT:
        return _result_row(case, probe, (res.status, res.error or f"expected 206, got {res.status}"))
    match = CONTENT_RANGE_RE.fullmatch(res.headers.get("content-range", "").strip())
    expected_len = MIN_BYTE_RANGE_END + 1
    if not match or (int(match.group(1)), int(match.group(2))) != (0, MIN_BYTE_RANGE_END) or int(match.group(3)) < expected_len:
        return _result_row(case, probe, (res.status, f"invalid Content-Range {res.headers.get('content-range')!r}"))
    if len(res.raw_body) != expected_len or (res.headers.get("content-length") not in (None, str(expected_len))):
        return _result_row(case, probe, (res.status, f"expected {expected_len} bytes, got len={len(res.raw_body)}"))
    return _result_row(case, probe, (res.status, _verify_range_slice(settings, res.raw_body, int(match.group(3)))))


def _compare_head_and_get(head_res: HttpResult, get_res: HttpResult) -> str | None:
    if len(head_res.raw_body) != 0:
        return f"HEAD returned non-empty body ({len(head_res.raw_body)} bytes)"
    get_ct = get_res.headers.get("content-type", "").split(";", 1)[0].strip().lower()
    head_ct = head_res.headers.get("content-type", "").split(";", 1)[0].strip().lower()
    if not get_ct or head_ct != get_ct:
        return f"HEAD Content-Type {head_ct!r} != GET {get_ct!r}"
    get_etag, head_etag = get_res.headers.get("etag", ""), head_res.headers.get("etag", "")
    if (get_etag or head_etag) and head_etag != get_etag:
        return f"HEAD ETag {head_etag!r} != GET {get_etag!r}"
    head_cl = head_res.headers.get("content-length")
    if head_cl is not None and head_cl != str(len(get_res.raw_body)):
        return f"HEAD Content-Length {head_cl!r} != GET body length {len(get_res.raw_body)}"
    return None if (head_etag or head_cl is not None) else "HEAD omitted both ETag and Content-Length metadata"


def _run_head_parity(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    path = "/ogc/features/collections/0/items?limit=1"
    get_res = http_call(settings.base_url, ProbeRequest("GET", path, {}), settings.timeout)
    if get_res.error or get_res.status != HTTP_OK or not get_res.raw_body:
        return _result_row(case, ProbeRequest("HEAD", path, {}), (get_res.status, get_res.error or f"baseline GET returned {get_res.status}"))
    head_probe = ProbeRequest("HEAD", path, {})
    head_res = _http_call_raw_wire(settings.base_url, head_probe, settings.timeout)
    if head_res.error or head_res.status != HTTP_OK:
        return _result_row(case, head_probe, (head_res.status, head_res.error or f"expected 200, got {head_res.status}"))
    return _result_row(case, head_probe, (head_res.status, _compare_head_and_get(head_res, get_res)))


def _run_conditional_get(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    path = "/ogc/features/collections/0/items?limit=1"
    seed_res = http_call(settings.base_url, ProbeRequest("GET", path, {}), settings.timeout)
    etag = seed_res.headers.get("etag", "")
    if seed_res.error or seed_res.status != HTTP_OK or not etag or not seed_res.raw_body:
        return _result_row(case, ProbeRequest("GET", path, {}), (seed_res.status, seed_res.error or f"initial GET returned {seed_res.status} without ETag/body"))
    replay = ProbeRequest("GET", path, {"If-None-Match": etag})
    res = _http_call_raw_wire(settings.base_url, replay, settings.timeout)
    if res.error or res.status != HTTP_NOT_MODIFIED or len(res.raw_body) != 0:
        return _result_row(case, replay, (res.status, res.error or f"304 check failed: status={res.status}, body_bytes={len(res.raw_body)}"))
    reply_etag = res.headers.get("etag", "")
    return _result_row(case, replay, (res.status, None if (not reply_etag or reply_etag == etag) else f"304 ETag {reply_etag!r} != {etag!r}"))


def _auth_headers(settings: RunSettings) -> dict[str, str]:
    return {"X-API-Key": settings.api_key} if settings.api_key else {}


def _snapshot_editable_collection(settings: RunSettings) -> tuple[list[dict[str, Any]], str | None]:
    path = f"/ogc/features/collections/{settings.editable_collection}/items?limit=1000"
    res = http_call(settings.base_url, ProbeRequest("GET", path, _auth_headers(settings)), settings.timeout)
    if res.error or res.status != HTTP_OK:
        return [], res.error or f"editable collection snapshot returned {res.status}"
    payload, err = _parse_json_object(res.body)
    if err or payload is None:
        return [], err
    features = payload.get("features")
    if payload.get("type") != "FeatureCollection" or not isinstance(features, list):
        return [], "editable collection snapshot did not return a GeoJSON FeatureCollection"
    if not _is_plain_int(payload.get("numberReturned")) or payload["numberReturned"] != len(features):
        return [], "editable collection snapshot missing matching numberReturned"
    matched = payload.get("numberMatched")
    if matched is not None and (not _is_plain_int(matched) or matched > len(features)):
        return [], f"editable collection snapshot truncated ({len(features)} of {matched} features)"
    return features, None


def _canonical_feature_snapshot(features: list[dict[str, Any]]) -> list[str]:
    return sorted(json.dumps(feat, sort_keys=True, separators=(",", ":")) for feat in features)


def _mutate_feature_name(raw_body: bytes, marker: str) -> tuple[bytes, str | None]:
    payload, err = _parse_json_object(raw_body.decode("utf-8", errors="replace"))
    if err or payload is None:
        return b"", f"editable feature payload invalid: {err}"
    props = payload.get("properties")
    if not isinstance(props, dict):
        return b"", "editable feature payload missing properties object"
    updated = {**payload, "properties": {**props, "name": marker}}
    return json.dumps(updated, separators=(",", ":")).encode("utf-8"), None


def _read_feature_name(body: str) -> str | None:
    payload, _ = _parse_json_object(body)
    props = payload.get("properties") if payload else None
    return props.get("name") if isinstance(props, dict) and isinstance(props.get("name"), str) else None


def _get_editable_item_by_path(item_path: str, settings: RunSettings) -> tuple[str, bytes, str | None]:
    item_res = http_call(settings.base_url, ProbeRequest("GET", item_path, _auth_headers(settings)), settings.timeout)
    if item_res.error or item_res.status != HTTP_OK:
        return "", b"", item_res.error or f"editable item GET returned {item_res.status}"
    etag = item_res.headers.get("etag", "")
    return (etag, item_res.raw_body, None) if etag else ("", b"", "editable item GET returned no ETag header")


def _fetch_editable_item(settings: RunSettings) -> tuple[str, str, bytes, str | None]:
    features, list_err = _snapshot_editable_collection(settings)
    if list_err or not features:
        return "", "", b"", list_err or f"no editable features in collection {settings.editable_collection}"
    item_path = f"/ogc/features/collections/{settings.editable_collection}/items/{features[0].get('id')}"
    etag, raw_body, item_err = _get_editable_item_by_path(item_path, settings)
    return item_path, etag, raw_body, item_err


def _run_stale_if_match(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    item_path, before_etag, before_body, err = _fetch_editable_item(settings)
    if err:
        return _result_row(case, ProbeRequest("PUT", item_path or f"/ogc/features/collections/{settings.editable_collection}/items", {}), (0, err))
    marker = f"fix2-http-05-stale-{uuid.uuid4().hex[:12]}"
    mutated_body, mut_err = _mutate_feature_name(before_body, marker)
    if mut_err:
        return _result_row(case, ProbeRequest("PUT", item_path, {}), (0, mut_err))
    headers = {**_auth_headers(settings), "Content-Type": "application/geo+json", "If-Match": '"stale-etag-mismatch"'}
    probe = ProbeRequest("PUT", item_path, headers, mutated_body)
    res = http_call(settings.base_url, probe, settings.timeout)
    if res.error or res.status != HTTP_PRECONDITION_FAILED:
        return _result_row(case, probe, (res.status, res.error or f"expected 412, got {res.status}"))
    after_res = http_call(settings.base_url, ProbeRequest("GET", item_path, _auth_headers(settings)), settings.timeout)
    if after_res.error or after_res.status != HTTP_OK:
        return _result_row(case, probe, (res.status, after_res.error or f"post-412 readback returned {after_res.status}"))
    unchanged = (
        after_res.headers.get("etag", "") == before_etag
        and after_res.raw_body == before_body
        and _read_feature_name(after_res.body) != marker
    )
    return _result_row(case, probe, (res.status, None if unchanged else "stale If-Match modified persisted feature state"))


def _parse_single_add_oid(res: HttpResult, expected_codes: list[int]) -> tuple[Any, str | None]:
    if res.error or res.status not in expected_codes:
        return None, res.error or f"expected status in {expected_codes}, got {res.status}"
    payload, err = _parse_json_object(res.body)
    if err or payload is None:
        return None, err
    add_results = payload.get("addResults")
    if not isinstance(add_results, list) or len(add_results) != 1 or not isinstance(add_results[0], dict):
        return None, "applyEdits response must include a single addResults entry"
    entry = add_results[0]
    return (entry["objectId"], None) if (entry.get("success") is True and entry.get("objectId") is not None) else (None, f"applyEdits add failed: {entry!r}")


def _delete_applied_feature(path: str, object_id: Any, settings: RunSettings) -> None:
    cleanup = ProbeRequest(
        "POST",
        path,
        {**_auth_headers(settings), "Content-Type": "application/json"},
        json.dumps({"deletes": [object_id]}).encode("utf-8"),
    )
    http_call(settings.base_url, cleanup, settings.timeout)


def _run_idempotent_retry(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    path = f"/rest/services/test_service/FeatureServer/{settings.editable_collection}/applyEdits"
    before, snap_err = _snapshot_editable_collection(settings)
    if snap_err:
        return _result_row(case, ProbeRequest("POST", path, {}), (0, snap_err))
    marker = f"fix2-rec-01-{uuid.uuid4().hex[:12]}"
    probe = ProbeRequest(
        "POST",
        path,
        {**_auth_headers(settings), "Content-Type": "application/json", "Idempotency-Key": marker},
        json.dumps({"adds": [{"attributes": {"name": marker}, "geometry": {"x": -122.42, "y": 37.76}}]}).encode("utf-8"),
    )
    expected_codes = case["expectedResult"].get("statusCodes") or []
    first_oid, err1 = _parse_single_add_oid(http_call(settings.base_url, probe, settings.timeout), expected_codes)
    if err1:
        return _result_row(case, probe, (0, f"initial applyEdits failed: {err1}"))
    try:
        retry_res = http_call(settings.base_url, probe, settings.timeout)
        retry_oid, err2 = _parse_single_add_oid(retry_res, expected_codes)
        if err2 or str(retry_oid) != str(first_oid):
            return _result_row(case, probe, (retry_res.status, err2 or f"retry created duplicate objectId {retry_oid} != {first_oid}"))
        after, after_err = _snapshot_editable_collection(settings)
        if after_err:
            return _result_row(case, probe, (retry_res.status, after_err))
        matches = [f for f in after if isinstance(f.get("properties"), dict) and f["properties"].get("name") == marker]
        ok = len(matches) == 1 and str(matches[0].get("id")) == str(first_oid) and len(after) == len(before) + 1
        return _result_row(case, probe, (retry_res.status, None if ok else f"post-retry readback mismatch: matched={len(matches)}, before={len(before)}, after={len(after)}"))
    finally:
        _delete_applied_feature(path, first_oid, settings)


def _run_rollback_preservation(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    path = f"/rest/services/test_service/FeatureServer/{settings.editable_collection}/applyEdits"
    before, snap_err = _snapshot_editable_collection(settings)
    if snap_err:
        return _result_row(case, ProbeRequest("POST", path, {}), (0, snap_err))
    body = json.dumps({
        "rollbackOnFailure": True,
        "adds": [
            {"attributes": {"name": "fix2-rec-02-rollback"}, "geometry": {"x": -122.42, "y": 37.76}},
            {"attributes": {"name": "fix2-rec-02-invalid"}, "geometry": {"rings": [[[0, 0], [1, 1]]]}},
        ],
    }).encode("utf-8")
    probe = ProbeRequest("POST", path, {**_auth_headers(settings), "Content-Type": "application/json"}, body)
    res = http_call(settings.base_url, probe, settings.timeout)
    expected_codes = case["expectedResult"].get("statusCodes") or []
    if res.error or res.status not in expected_codes:
        return _result_row(case, probe, (res.status, res.error or f"expected status in {expected_codes}, got {res.status}"))
    leak = _check_leak(res.body)
    if leak:
        return _result_row(case, probe, (res.status, leak))
    after, after_err = _snapshot_editable_collection(settings)
    if after_err:
        return _result_row(case, probe, (res.status, after_err))
    unchanged = _canonical_feature_snapshot(after) == _canonical_feature_snapshot(before)
    return _result_row(case, probe, (res.status, None if unchanged else "failed applyEdits left partial state changes"))


def _verify_converged_item(item_path: str, expected: tuple[str, str, HttpResult], settings: RunSettings) -> tuple[str, str | None]:
    expected_name, prev_etag, retry_res = expected
    after = http_call(settings.base_url, ProbeRequest("GET", item_path, _auth_headers(settings)), settings.timeout)
    if after.error or after.status != HTTP_OK:
        return "", after.error or f"post-retry readback returned {after.status}"
    if _read_feature_name(after.body) != expected_name:
        return "", f"post-retry readback did not persist expected name {expected_name!r}"
    after_etag = after.headers.get("etag", "")
    if not after_etag or after_etag == prev_etag:
        return after_etag, f"post-retry ETag {after_etag!r} did not advance from {prev_etag!r}"
    retry_etag = retry_res.headers.get("etag", "")
    if retry_etag and after_etag != retry_etag:
        return after_etag, f"post-retry ETag {after_etag!r} did not converge to {retry_etag!r}"
    return after_etag, None


def _run_conflict_recovery(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    item_path, before_etag, before_body, err = _fetch_editable_item(settings)
    if err:
        return _result_row(case, ProbeRequest("PUT", item_path or f"/ogc/features/collections/{settings.editable_collection}/items", {}), (0, err))
    base_hdr = {**_auth_headers(settings), "Content-Type": "application/geo+json"}
    stale_marker = f"fix2-rec-03-stale-{uuid.uuid4().hex[:12]}"
    stale_body, stale_err = _mutate_feature_name(before_body, stale_marker)
    if stale_err:
        return _result_row(case, ProbeRequest("PUT", item_path, base_hdr), (0, stale_err))
    stale_res = http_call(settings.base_url, ProbeRequest("PUT", item_path, {**base_hdr, "If-Match": '"stale-etag-mismatch"'}, stale_body), settings.timeout)
    if stale_res.status != HTTP_PRECONDITION_FAILED:
        return _result_row(case, ProbeRequest("PUT", item_path, base_hdr), (stale_res.status, f"expected initial stale PUT 412, got {stale_res.status}"))
    fresh_etag, fresh_body, refresh_err = _get_editable_item_by_path(item_path, settings)
    if refresh_err or fresh_etag != before_etag or _read_feature_name(fresh_body.decode("utf-8", errors="replace")) == stale_marker:
        return _result_row(case, ProbeRequest("PUT", item_path, base_hdr), (0, refresh_err or "stale 412 altered item state"))
    retry_marker = f"fix2-rec-03-retry-{uuid.uuid4().hex[:12]}"
    retry_body, retry_err = _mutate_feature_name(fresh_body, retry_marker)
    if retry_err:
        return _result_row(case, ProbeRequest("PUT", item_path, base_hdr), (0, retry_err))
    retry_probe = ProbeRequest("PUT", item_path, {**base_hdr, "If-Match": fresh_etag}, retry_body)
    retry_res = http_call(settings.base_url, retry_probe, settings.timeout)
    expected_codes = case["expectedResult"].get("statusCodes") or []
    if retry_res.error or retry_res.status not in expected_codes:
        return _result_row(case, retry_probe, (retry_res.status, retry_res.error or f"expected status in {expected_codes}, got {retry_res.status}"))
    after_etag, conv_err = _verify_converged_item(item_path, (retry_marker, fresh_etag, retry_res), settings)
    if conv_err is None and after_etag:
        http_call(settings.base_url, ProbeRequest("PUT", item_path, {**base_hdr, "If-Match": after_etag}, before_body), settings.timeout)
    return _result_row(case, retry_probe, (retry_res.status, conv_err))


def _run_bearer_denial(
    case: dict[str, Any],
    probe_spec: tuple[str, str, str, bytes | None],
    settings: RunSettings,
) -> dict[str, Any]:
    method, path, token, body = probe_spec
    if not token:
        return _result_row(case, ProbeRequest(method, path, {}), (None, f"missing bearer token for {case['id']} (supply token flag or --oidc-signing-key)"))
    headers = {"Authorization": f"Bearer {token}"}
    if body is not None:
        headers["Content-Type"] = "application/json"
    return _evaluate_probe(case, ProbeRequest(method, path, headers, body, check_no_leak=True), settings)


def static_probe_table(settings: RunSettings) -> dict[str, ProbeRequest]:
    return {
        "FIX2-CRS-01": ProbeRequest("GET", "/ogc/features/collections/0/items?limit=5", {}),
        "FIX2-CRS-03": ProbeRequest("GET", "/rest/services/test_service/FeatureServer/0/query?where=1%3D1&outSR=3857&f=json", {}),
        "FIX2-CRS-04": ProbeRequest("GET", "/ogc/features/collections/0/items?crs=http://www.opengis.net/def/crs/EPSG/0/999999", {}),
        "FIX2-LIM-02": ProbeRequest("GET", "/ogc/features/collections/0/items?limit=-1", {}),
        "FIX2-LIM-03": ProbeRequest("GET", f"/ogc/features/collections/0/items?offset={PAST_EOF_OFFSET}&limit=10", {}),
        "FIX2-LIM-04": ProbeRequest("GET", f"/edr/collections/{settings.edr_collection}/cube?bbox=-180,-90,180,90&limit=1000000", {}),
        "FIX2-HTTP-04": ProbeRequest("GET", settings.pmtiles_path, {"Range": f"bytes={UNSATISFIABLE_RANGE_START}-1000000000"}),
        "FIX2-AUTH-01": ProbeRequest("GET", "/api/v1/admin/services", {}, check_no_leak=True),
        "FIX2-AUTH-02": ProbeRequest("GET", "/api/v1/admin/services", {"Authorization": "Bearer malformed.invalid.jwt"}, check_no_leak=True),
        "FIX2-AUTH-06": ProbeRequest("GET", "/api/v1/admin/services", {"X-API-Key": "invalid-key"}, check_no_leak=True),
    }


def _execute_dynamic_case(case: dict[str, Any], settings: RunSettings) -> dict[str, Any] | None:
    handlers = {
        "FIX2-CRS-02": _run_wfs_epsg4326_axis_order, "FIX2-CRS-05": _run_antimeridian_bbox,
        "FIX2-LIM-01": _run_max_record_limit, "FIX2-LIM-05": _run_malformed_bbox,
        "FIX2-HTTP-01": _run_byte_range, "FIX2-HTTP-02": _run_head_parity,
        "FIX2-HTTP-03": _run_conditional_get, "FIX2-HTTP-05": _run_stale_if_match,
        "FIX2-REC-01": _run_idempotent_retry, "FIX2-REC-02": _run_rollback_preservation,
        "FIX2-REC-03": _run_conflict_recovery,
    }
    if case["id"] in handlers:
        return handlers[case["id"]](case, settings)
    bearer_cases = {
        "FIX2-AUTH-03": ("GET", "/api/v1/admin/services", settings.expired_token, None),
        "FIX2-AUTH-04": ("POST", "/api/v1/admin/services", settings.reader_token, b"{}"),
        "FIX2-AUTH-05": ("GET", "/api/v1/admin/services/other-tenant", settings.cross_tenant_token, None),
    }
    return _run_bearer_denial(case, bearer_cases[case["id"]], settings) if case["id"] in bearer_cases else None


def execute_case(case: dict[str, Any], probes: dict[str, ProbeRequest], settings: RunSettings) -> dict[str, Any]:
    dynamic = _execute_dynamic_case(case, settings)
    if dynamic is not None:
        return dynamic
    probe = probes.get(case["id"])
    if probe is None:
        return {"id": case["id"], "family": case["family"], "status": "not-implemented", "statusCode": None, "method": None, "path": None, "error": "no live HTTP probe registered for case"}
    return _evaluate_probe(case, probe, settings)
