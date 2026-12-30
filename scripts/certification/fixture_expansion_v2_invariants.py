"""Pure payload and header invariant validators for FIX2-* live probes."""
from __future__ import annotations

import json
import math
import re
import xml.etree.ElementTree as ET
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
HTTP_OK = 200
EARTH_RADIUS_METERS = 6378137.0
VALID_3857_WKIDS = frozenset({3857, 102100})
DEFAULT_DEGREE_TOLERANCE, DEFAULT_METER_TOLERANCE = 1e-6, 0.5
COORD_PAIR_LEN = 2
MAX_LON_DEG, MAX_LAT_DEG, MAX_MERCATOR_LAT_DEG = 180.0, 90.0, 85.06
UNBOUNDED_RECORD_REQUEST, PAST_EOF_OFFSET, UNSATISFIABLE_RANGE_START = 100000, 999999, 999999999
ANTIMERIDIAN_BBOX = (179.5, -10.0, 180.0, 10.0)
WFS_CRS02_BBOX_COORDS = (37.70, -122.50, 37.735, -122.455)
WFS_CRS02_BBOX_EXPECTED = ("alpha", "beta", "gamma")
CONTENT_RANGE_RE = re.compile(r"^bytes (\d+)-(\d+)/(\d+)$")
UNSATISFIABLE_RANGE_RE = re.compile(r"^bytes \*/(\d+)$")
CANONICAL_SEED_POINTS: dict[str, tuple[float, float]] = {
    "alpha": (-122.4900, 37.7100), "beta": (-122.4750, 37.7200), "gamma": (-122.4600, 37.7300),
    "delta": (-122.4450, 37.7400), "epsilon": (-122.4300, 37.7500), "zeta": (-122.4150, 37.7600),
    "eta": (-122.4000, 37.7700), "theta": (-122.3850, 37.7800), "iota": (-122.3700, 37.7900),
}
CLIENT_ERROR_CASES = frozenset({"FIX2-CRS-04", "FIX2-LIM-02", "FIX2-LIM-04"})


def check_leak(body: str) -> str | None:
    lowered = body.lower()
    leaked = [marker for marker in LEAK_MARKERS if marker in lowered]
    return f"denial response leaked internal markers: {leaked}" if leaked else None


def is_finite_number(value: Any) -> bool:
    return not isinstance(value, bool) and isinstance(value, (int, float)) and math.isfinite(value)


def is_plain_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def case_tolerance(case: dict[str, Any], default: float) -> float:
    tol = (case.get("expectedResult") or {}).get("tolerance")
    return float(tol["value"]) if isinstance(tol, dict) and is_finite_number(tol.get("value")) else default


def parse_json_object(body: str) -> tuple[dict[str, Any] | None, str | None]:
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
        if not isinstance(coords, list) or len(coords) < COORD_PAIR_LEN or not (is_finite_number(coords[0]) and is_finite_number(coords[1])):
            return [], "GeoJSON point feature has invalid coordinates"
        props = feat.get("properties") if isinstance(feat.get("properties"), dict) else {}
        name = props.get("name") if isinstance(props.get("name"), str) else None
        points.append((name, (float(coords[0]), float(coords[1]))))
    return points, None


def _check_crs01(case: dict[str, Any], res: Any) -> str | None:
    payload, err = parse_json_object(res.body)
    if err or payload is None:
        return err
    features = payload.get("features")
    if payload.get("type") != "FeatureCollection" or not isinstance(features, list) or not features:
        return "FIX2-CRS-01 requires a non-empty GeoJSON FeatureCollection"
    points, parse_err = _extract_geojson_points(features)
    if parse_err or not points:
        return parse_err or "FIX2-CRS-01 returned no point geometries"
    tol = case_tolerance(case, DEFAULT_DEGREE_TOLERANCE)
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


def parse_crs02_positions(case: dict[str, Any], res: Any) -> tuple[list[tuple[float, float]], str | None]:
    try:
        positions, err = _parse_gml_positions(ET.fromstring(res.body))
    except (ET.ParseError, ValueError) as exc:
        return [], f"FIX2-CRS-02 invalid GML XML/coordinates: {exc}"
    if err or not positions:
        return [], err or "FIX2-CRS-02 returned no gml:pos coordinates"
    tol = case_tolerance(case, DEFAULT_DEGREE_TOLERANCE)
    for lat, lon in positions:
        if not (-MAX_LAT_DEG <= lat <= MAX_LAT_DEG and -MAX_LON_DEG <= lon <= MAX_LON_DEG) or not _matches_canonical_lon_lat((lon, lat), None, tol):
            return [], f"EPSG:4326 gml:pos [{lat}, {lon}] does not match canonical [lat, lon] fixture within {tol} deg"
    return positions, None


def check_crs02_bbox_selection(positions: list[tuple[float, float]], tol: float) -> str | None:
    min_lat, min_lon, max_lat, max_lon = WFS_CRS02_BBOX_COORDS
    for lat, lon in positions:
        if not (min_lat - tol <= lat <= max_lat + tol and min_lon - tol <= lon <= max_lon + tol):
            return f"EPSG:4326 BBOX returned out-of-box gml:pos [{lat}, {lon}]"
    for name in WFS_CRS02_BBOX_EXPECTED:
        elon, elat = CANONICAL_SEED_POINTS[name]
        if not any(abs(lat - elat) <= tol and abs(lon - elon) <= tol for lat, lon in positions):
            return f"EPSG:4326 lat-first BBOX missed expected seed point {name!r}"
    return None


def check_projected_point(point: tuple[float, float], name: str | None, tol: float) -> str | None:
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


def _check_crs03(case: dict[str, Any], res: Any) -> str | None:
    payload, err = parse_json_object(res.body)
    if err or payload is None:
        return err
    sr = payload.get("spatialReference")
    sr_ids = {sr.get("wkid"), sr.get("latestWkid")} if isinstance(sr, dict) else set()
    features = payload.get("features")
    if not (sr_ids & VALID_3857_WKIDS) or not isinstance(features, list) or not features:
        return "FIX2-CRS-03 requires EPSG:3857 spatialReference and non-empty features"
    tol = case_tolerance(case, DEFAULT_METER_TOLERANCE)
    checked = 0
    for feat in features:
        geom = feat.get("geometry") if isinstance(feat, dict) else None
        if not isinstance(geom, dict) or not (is_finite_number(geom.get("x")) and is_finite_number(geom.get("y"))):
            continue
        attrs = feat.get("attributes") if isinstance(feat.get("attributes"), dict) else {}
        pt_err = check_projected_point((float(geom["x"]), float(geom["y"])), attrs.get("name") if isinstance(attrs.get("name"), str) else None, tol)
        if pt_err:
            return pt_err
        checked += 1
    return None if checked > 0 else "FIX2-CRS-03 returned no projected point geometries"


def check_client_error_body(res: Any) -> str | None:
    if not res.body.strip():
        return "client error response body must not be empty"
    leak = check_leak(res.body)
    if leak:
        return leak
    parsed, _ = parse_json_object(res.body)
    if parsed and (parsed.get("type") in ("FeatureCollection", "Coverage") or isinstance(parsed.get("features"), list)):
        return "client error response silently returned a feature/coverage payload"
    return None


def _check_lim03(res: Any) -> str | None:
    payload, err = parse_json_object(res.body)
    if err or payload is None:
        return err
    if payload.get("type") != "FeatureCollection" or payload.get("features") != []:
        return "FIX2-LIM-03 requires an empty GeoJSON FeatureCollection"
    matched = payload.get("numberMatched")
    if not is_plain_int(payload.get("numberReturned")) or payload["numberReturned"] != 0:
        return "FIX2-LIM-03 requires numberReturned == 0"
    if not is_plain_int(matched) or not (0 <= matched < PAST_EOF_OFFSET):
        return f"FIX2-LIM-03 requires valid non-negative numberMatched, got {matched!r}"
    links = payload.get("links")
    if not isinstance(links, list) or any(isinstance(link, dict) and link.get("rel") == "next" for link in links):
        return "FIX2-LIM-03 requires links array with no next link"
    return None


def _check_http04(res: Any) -> str | None:
    match = UNSATISFIABLE_RANGE_RE.fullmatch(res.headers.get("content-range", "").strip())
    if not match or not (0 < int(match.group(1)) < UNSATISFIABLE_RANGE_START):
        return f"FIX2-HTTP-04 requires valid Content-Range 'bytes */<len>', got {res.headers.get('content-range')!r}"
    return check_leak(res.body)


def _check_auth_denial(probe: Any, res: Any) -> str | None:
    leak = check_leak(res.body)
    if leak:
        return leak
    auth_val = probe.headers.get("Authorization", "")
    raw_token = auth_val.removeprefix("Bearer ").strip() if auth_val.startswith("Bearer ") else ""
    for secret in (raw_token, probe.headers.get("X-API-Key", "").strip()):
        if secret and secret in res.body:
            return "denial response echoed caller credential"
    parsed, _ = parse_json_object(res.body)
    if parsed and (parsed.get("type") == "FeatureCollection" or isinstance(parsed.get("features"), list) or isinstance(parsed.get("services"), list)):
        return "denial response leaked protected resource payload"
    return None


def check_static_invariant(case: dict[str, Any], probe: Any, res: Any) -> str | None:
    checks = {
        "FIX2-CRS-01": lambda: _check_crs01(case, res),
        "FIX2-CRS-03": lambda: _check_crs03(case, res),
        "FIX2-LIM-03": lambda: _check_lim03(res),
        "FIX2-HTTP-04": lambda: _check_http04(res),
    }
    if case["id"] in checks:
        return checks[case["id"]]()
    if case["id"] in CLIENT_ERROR_CASES:
        return check_client_error_body(res)
    return _check_auth_denial(probe, res) if probe.check_no_leak else None


def validate_bbox_page(res: Any, tol: float) -> tuple[dict[str, Any] | None, str | None]:
    if res.error or res.status != HTTP_OK:
        return None, res.error or f"expected 200, got {res.status}"
    payload, err = parse_json_object(res.body)
    if err or payload is None:
        return None, err
    features = payload.get("features")
    if payload.get("type") != "FeatureCollection" or not isinstance(features, list):
        return None, "FIX2-CRS-05 requires a GeoJSON FeatureCollection"
    if not is_plain_int(payload.get("numberReturned")) or payload["numberReturned"] != len(features):
        return None, "FIX2-CRS-05 requires numberReturned matching returned features length"
    points, parse_err = _extract_geojson_points(features)
    if parse_err:
        return None, parse_err
    min_lon, min_lat, max_lon, max_lat = ANTIMERIDIAN_BBOX
    for _, (lon, lat) in points:
        if not (min_lon - tol <= lon <= max_lon + tol and min_lat - tol <= lat <= max_lat + tol):
            return None, f"antimeridian bbox returned out-of-bounds point [{lon}, {lat}]"
    return payload, None


def validate_limit_payload(payload: dict[str, Any], max_rec: int | None, total_count: int | None) -> str | None:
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


def compare_head_and_get(head_res: Any, get_res: Any) -> str | None:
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


def canonical_feature_snapshot(features: list[dict[str, Any]]) -> list[str]:
    return sorted(json.dumps(feat, sort_keys=True, separators=(",", ":")) for feat in features)


def mutate_feature_name(raw_body: bytes, marker: str) -> tuple[bytes, str | None]:
    payload, err = parse_json_object(raw_body.decode("utf-8", errors="replace"))
    if err or payload is None:
        return b"", f"editable feature payload invalid: {err}"
    props = payload.get("properties")
    if not isinstance(props, dict):
        return b"", "editable feature payload missing properties object"
    updated = {**payload, "properties": {**props, "name": marker}}
    return json.dumps(updated, separators=(",", ":")).encode("utf-8"), None


def read_feature_name(body: str) -> str | None:
    payload, _ = parse_json_object(body)
    props = payload.get("properties") if payload else None
    return props.get("name") if isinstance(props, dict) and isinstance(props.get("name"), str) else None


def parse_single_add_oid(res: Any, expected_codes: list[int]) -> tuple[Any, str | None]:
    if res.error or res.status not in expected_codes:
        return None, res.error or f"expected status in {expected_codes}, got {res.status}"
    payload, err = parse_json_object(res.body)
    if err or payload is None:
        return None, err
    add_results = payload.get("addResults")
    if not isinstance(add_results, list) or len(add_results) != 1 or not isinstance(add_results[0], dict):
        return None, "applyEdits response must include a single addResults entry"
    entry = add_results[0]
    return (entry["objectId"], None) if (entry.get("success") is True and entry.get("objectId") is not None) else (None, f"applyEdits add failed: {entry!r}")
