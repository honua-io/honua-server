"""Published names of the fixture layers the OGC service lanes request.

WMS, WMTS and WFS name a layer ``<service>:<layer>``. Each protected layer mirrors the
public one in a service that refuses anonymous callers.
"""
from __future__ import annotations

WFS_TYPE = "test_service:Test_Layer"
WFS_PROTECTED_TYPE = "cert_auth_vector:Authenticated_Test_Layer"
MAP_LAYER = "browser_compat:Browser_Points"
MAP_PROTECTED_LAYER = "cert_auth_raster:Authenticated_Browser_Points"
