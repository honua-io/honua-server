"""Live HTTP probe helpers and HS256 token minting for FIX2-* fixture runs."""
from __future__ import annotations

import base64
import hashlib
import hmac
import json
import time
import urllib.error
import urllib.request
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
HTTP_OK = 200
HTTP_PARTIAL_CONTENT = 206
HTTP_PRECONDITION_FAILED = 412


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
        cross_tenant = _mint_role_token(
            signing_key,
            {"sub": "cert-tenant-a", "tenant": "tenant-a"},
            (0, TOKEN_LIFETIME_SECONDS),
        )
    if signing_key and not expired:
        expired = _mint_role_token(
            signing_key,
            {"sub": "cert-expired"},
            (-EXPIRED_IAT_OFFSET_SECONDS, -EXPIRED_EXP_OFFSET_SECONDS),
        )
    return reader, cross_tenant, expired


def http_call(base_url: str, probe: ProbeRequest, timeout: float) -> HttpResult:
    url = f"{base_url.rstrip('/')}{probe.path}"
    req = urllib.request.Request(url, data=probe.body, headers=probe.headers, method=probe.method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            headers = {k.lower(): v for k, v in resp.headers.items()}
            return HttpResult(resp.status, headers, resp.read().decode("utf-8", errors="replace"), None)
    except urllib.error.HTTPError as err:
        headers = {k.lower(): v for k, v in err.headers.items()}
        return HttpResult(err.code, headers, err.read().decode("utf-8", errors="replace"), None)
    except (urllib.error.URLError, TimeoutError, OSError) as err:
        return HttpResult(0, {}, "", str(err))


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
    if error is None and probe.check_no_leak:
        error = _check_leak(res.body)
    return _result_row(case, probe, (res.status, error))


def _run_conditional_get(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    path = "/ogc/features/collections/0/items?limit=1"
    seed_res = http_call(settings.base_url, ProbeRequest("GET", path, {}), settings.timeout)
    etag = seed_res.headers.get("etag", "")
    if seed_res.error or seed_res.status != HTTP_OK or not etag:
        reason = seed_res.error or f"initial GET returned {seed_res.status} without ETag header"
        return _result_row(case, ProbeRequest("GET", path, {}), (seed_res.status, reason))
    replay = ProbeRequest("GET", path, {"If-None-Match": etag})
    return _evaluate_probe(case, replay, settings)


def _first_editable_item_id(settings: RunSettings, auth: dict[str, str]) -> tuple[Any, str | None]:
    list_path = f"/ogc/features/collections/{settings.editable_collection}/items?limit=1"
    list_res = http_call(settings.base_url, ProbeRequest("GET", list_path, auth), settings.timeout)
    if list_res.error or list_res.status != HTTP_OK:
        return None, list_res.error or f"editable collection listing returned {list_res.status}"
    features = json.loads(list_res.body).get("features") or []
    if not features:
        return None, f"no editable features in collection {settings.editable_collection}"
    return features[0].get("id"), None


def _fetch_editable_item(settings: RunSettings) -> tuple[str, str, bytes, str | None]:
    auth = {"X-API-Key": settings.api_key} if settings.api_key else {}
    item_id, list_err = _first_editable_item_id(settings, auth)
    if list_err:
        return "", "", b"", list_err
    item_path = f"/ogc/features/collections/{settings.editable_collection}/items/{item_id}"
    item_res = http_call(settings.base_url, ProbeRequest("GET", item_path, auth), settings.timeout)
    if item_res.error or item_res.status != HTTP_OK:
        return item_path, "", b"", item_res.error or f"editable item GET returned {item_res.status}"
    etag = item_res.headers.get("etag", "")
    if not etag:
        return item_path, "", b"", "editable item GET returned no ETag header"
    return item_path, etag, item_res.body.encode("utf-8"), None


def _run_stale_if_match(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    item_path, _, body, err = _fetch_editable_item(settings)
    if err:
        fallback = f"/ogc/features/collections/{settings.editable_collection}/items"
        return _result_row(case, ProbeRequest("PUT", item_path or fallback, {}), (0, err))
    headers = {"Content-Type": "application/geo+json", "If-Match": '"stale-etag-mismatch"'}
    if settings.api_key:
        headers["X-API-Key"] = settings.api_key
    return _evaluate_probe(case, ProbeRequest("PUT", item_path, headers, body), settings)


def _run_conflict_recovery(case: dict[str, Any], settings: RunSettings) -> dict[str, Any]:
    item_path, _, body, err = _fetch_editable_item(settings)
    if err:
        fallback = f"/ogc/features/collections/{settings.editable_collection}/items"
        return _result_row(case, ProbeRequest("PUT", item_path or fallback, {}), (0, err))
    base_hdr = {"Content-Type": "application/geo+json"}
    if settings.api_key:
        base_hdr["X-API-Key"] = settings.api_key
    stale_probe = ProbeRequest("PUT", item_path, {**base_hdr, "If-Match": '"stale-etag-mismatch"'}, body)
    stale_res = http_call(settings.base_url, stale_probe, settings.timeout)
    if stale_res.status != HTTP_PRECONDITION_FAILED:
        msg = f"expected initial stale PUT 412, got {stale_res.status}"
        return _result_row(case, ProbeRequest("PUT", item_path, base_hdr), (stale_res.status, msg))
    refreshed_path, fresh_etag, fresh_body, refresh_err = _fetch_editable_item(settings)
    if refresh_err:
        return _result_row(case, ProbeRequest("PUT", item_path, base_hdr), (0, refresh_err))
    retry_probe = ProbeRequest("PUT", refreshed_path, {**base_hdr, "If-Match": fresh_etag}, fresh_body)
    return _evaluate_probe(case, retry_probe, settings)


def _run_bearer_denial(
    case: dict[str, Any],
    probe_spec: tuple[str, str, str, bytes | None],
    settings: RunSettings,
) -> dict[str, Any]:
    method, path, token, body = probe_spec
    if not token:
        msg = f"missing bearer token for {case['id']} (supply token flag or --oidc-signing-key)"
        return _result_row(case, ProbeRequest(method, path, {}), (None, msg))
    headers = {"Authorization": f"Bearer {token}"}
    if body is not None:
        headers["Content-Type"] = "application/json"
    return _evaluate_probe(case, ProbeRequest(method, path, headers, body, check_no_leak=True), settings)


def static_probe_table(settings: RunSettings) -> dict[str, ProbeRequest]:
    auth = {"X-API-Key": settings.api_key} if settings.api_key else {}
    json_hdr = {**auth, "Content-Type": "application/json"}
    edit_col = settings.editable_collection
    return {
        "FIX2-CRS-01": ProbeRequest("GET", "/ogc/features/collections/0/items?limit=5", {}),
        "FIX2-CRS-02": ProbeRequest("GET", "/ogc/services/test_service/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=test_service:0&SRSNAME=urn:ogc:def:crs:EPSG::4326&COUNT=5", {}),
        "FIX2-CRS-03": ProbeRequest("GET", "/rest/services/test_service/FeatureServer/0/query?where=1%3D1&outSR=3857&f=json", {}),
        "FIX2-CRS-04": ProbeRequest("GET", "/ogc/features/collections/0/items?crs=http://www.opengis.net/def/crs/EPSG/0/999999", {}),
        "FIX2-CRS-05": ProbeRequest("GET", "/ogc/features/collections/0/items?bbox=179.5,-10,180.0,10&limit=5", {}),
        "FIX2-LIM-01": ProbeRequest("GET", "/rest/services/test_service/FeatureServer/0/query?where=1%3D1&resultRecordCount=100000&f=json", {}),
        "FIX2-LIM-02": ProbeRequest("GET", "/ogc/features/collections/0/items?limit=-1", {}),
        "FIX2-LIM-03": ProbeRequest("GET", "/ogc/features/collections/0/items?offset=999999&limit=10", {}),
        "FIX2-LIM-04": ProbeRequest("GET", f"/edr/collections/{settings.edr_collection}/cube?bbox=-180,-90,180,90&limit=1000000", {}),
        "FIX2-LIM-05": ProbeRequest("GET", "/ogc/features/collections/0/items?bbox=not-a-bbox", {}),
        "FIX2-HTTP-01": ProbeRequest("GET", settings.pmtiles_path, {"Range": f"bytes=0-{MIN_BYTE_RANGE_END}"}),
        "FIX2-HTTP-02": ProbeRequest("HEAD", "/ogc/features/collections/0/items?limit=1", {}),
        "FIX2-HTTP-04": ProbeRequest("GET", settings.pmtiles_path, {"Range": "bytes=999999999-1000000000"}),
        "FIX2-AUTH-01": ProbeRequest("GET", "/api/v1/admin/services", {}, check_no_leak=True),
        "FIX2-AUTH-02": ProbeRequest("GET", "/api/v1/admin/services", {"Authorization": "Bearer malformed.invalid.jwt"}, check_no_leak=True),
        "FIX2-AUTH-06": ProbeRequest("GET", "/api/v1/admin/services", {"X-API-Key": "invalid-key"}, check_no_leak=True),
        "FIX2-REC-01": ProbeRequest("POST", f"/rest/services/test_service/FeatureServer/{edit_col}/applyEdits", {**json_hdr, "Idempotency-Key": "fix2-rec-01"}, b'{"adds":[]}'),
        "FIX2-REC-02": ProbeRequest("POST", f"/rest/services/test_service/FeatureServer/{edit_col}/applyEdits", json_hdr, b'{"adds":[{"geometry":{"rings":[[[0,0],[1,1]]]}}]}'),
    }


def _execute_dynamic_case(case: dict[str, Any], settings: RunSettings) -> dict[str, Any] | None:
    cid = case["id"]
    if cid == "FIX2-HTTP-03":
        return _run_conditional_get(case, settings)
    if cid == "FIX2-HTTP-05":
        return _run_stale_if_match(case, settings)
    if cid == "FIX2-REC-03":
        return _run_conflict_recovery(case, settings)
    bearer_cases = {
        "FIX2-AUTH-03": ("GET", "/api/v1/admin/services", settings.expired_token, None),
        "FIX2-AUTH-04": ("POST", "/api/v1/admin/services", settings.reader_token, b"{}"),
        "FIX2-AUTH-05": ("GET", "/api/v1/admin/services/other-tenant", settings.cross_tenant_token, None),
    }
    if cid in bearer_cases:
        return _run_bearer_denial(case, bearer_cases[cid], settings)
    return None


def execute_case(
    case: dict[str, Any],
    probes: dict[str, ProbeRequest],
    settings: RunSettings,
) -> dict[str, Any]:
    dynamic = _execute_dynamic_case(case, settings)
    if dynamic is not None:
        return dynamic
    probe = probes.get(case["id"])
    if probe is None:
        return {
            "id": case["id"],
            "family": case["family"],
            "status": "not-implemented",
            "statusCode": None,
            "method": None,
            "path": None,
            "error": "no live HTTP probe registered for case",
        }
    return _evaluate_probe(case, probe, settings)
