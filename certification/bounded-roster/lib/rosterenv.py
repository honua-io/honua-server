"""Shared lane inputs: the candidate base URL, fixture layer names and auth profile.

The auth profile is the client-compat fixture's (``docker/client-compat/compose.yml``
and ``tests/python/shared/cert_auth.py``): an admin API key and a deterministic
HS256 OIDC issuer. Both are test-fixture values configured on the candidate
container, not deployment credentials. Receipts never carry them; the wire log
records only the credential scheme.
"""
from __future__ import annotations

import os
import sys

sys.path.insert(0, "/roster")

from shared.cert_auth import AuthCredentials, AuthMode  # noqa: E402

BASE_URL = os.environ.get("ROSTER_BASE_URL", "http://honua:5000").rstrip("/")
CREDENTIALS = AuthCredentials.from_environment()

WRONG_API_KEY = CREDENTIALS.negative_headers("wrong-api-key")
EXPIRED_BEARER = CREDENTIALS.negative_headers("expired-oidc-bearer")

# WMS, WMTS and WFS name a layer <service>:<layer>. Each protected layer mirrors the
# public one in a service that refuses anonymous callers.
WFS_TYPE = "test_service:Test_Layer"
WFS_PROTECTED_TYPE = "cert_auth_vector:Authenticated_Test_Layer"
MAP_LAYER = "browser_compat:Browser_Points"
MAP_PROTECTED_LAYER = "cert_auth_raster:Authenticated_Browser_Points"


def api_key_headers() -> dict[str, str]:
    return CREDENTIALS.headers(AuthMode.API_KEY)


def bearer_headers() -> dict[str, str]:
    return CREDENTIALS.headers(AuthMode.OIDC_BEARER)


def url(path: str) -> str:
    return BASE_URL + path
