from __future__ import annotations

from cellkit import expect
from qgis.core import QgsRasterLayer

PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
GEOGRAPHIC_CRS_IDS = ("EPSG:4326", "OGC:CRS84")
BROWSER_BOUNDS_4326 = (-122.45, 37.73, -122.38, 37.80)
EXTENT_TOLERANCE_DEG = 0.05


def assert_ows_negative(recorder, data_fragments: tuple[str, ...]) -> str:
    exchanges = list(recorder.exchanges)
    summary = [(i.method, i.url, i.status, i.content_type) for i in exchanges]
    expect(exchanges and all(i.status is not None and 200 <= i.status < 500 for i in exchanges),
           f"unexpected HTTP failure or timeout in negative check: {summary}")
    data = [i for i in exchanges if any(f in i.url.lower() for f in data_fragments)]
    if data:
        expect(all(i.status in (400, 404) for i in data), f"expected 400/404, got {summary}")
        return str([(i.method, i.status) for i in data])
    caps = [i for i in exchanges if "request=getcapabilities" in i.url.lower()]
    expect(caps and all(i.status in (400, 404) or (i.status == 200 and "xml" in (i.content_type or "").lower())
                        for i in caps), f"expected 400/404 or XML GetCapabilities, got {summary}")
    return f"{[(i.method, i.status) for i in caps]} (GetCapabilities only; client refused locally)"


def assert_wfs_probe_refusal(probe: dict) -> tuple[str, int | None]:
    status = probe.get("status")
    body = probe.get("body") or ""
    ctype = (probe.get("content_type") or "").lower()
    valid_exception = status == 200 and "xml" in ctype and "ExceptionReport" in body
    expect(status in (400, 404) or valid_exception, f"unexpected DescribeFeatureType refusal: {probe}")
    return ("GET", status)


def fetch_wfs_describe_probe(wfs_url: str) -> dict:
    from qgis.core import QgsBlockingNetworkRequest
    from qgis.PyQt.QtCore import QUrl
    from qgis.PyQt.QtNetwork import QNetworkRequest as Request
    probe_url = wfs_url + "?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES=honua:no_such_type"
    blocking = QgsBlockingNetworkRequest()
    blocking.get(Request(QUrl(probe_url)))
    reply = blocking.reply()
    return {
        "url": probe_url,
        "status": reply.attribute(Request.HttpStatusCodeAttribute),
        "content_type": bytes(reply.rawHeader(b"Content-Type")).decode("latin-1") or None,
        "body": bytes(reply.content()).decode("utf-8", "replace")[:500],
    }


def assert_map_crs(layer: QgsRasterLayer) -> str:
    expect(layer.isValid(), layer.error().summary()[:200])
    authid, ext = layer.crs().authid(), layer.extent()
    expect(authid in GEOGRAPHIC_CRS_IDS, f"unexpected CRS {authid}")
    actual = (ext.xMinimum(), ext.yMinimum(), ext.xMaximum(), ext.yMaximum())
    matches = all(abs(a - b) <= EXTENT_TOLERANCE_DEG for a, b in zip(actual, BROWSER_BOUNDS_4326))
    expect(matches and ext.xMinimum() < ext.xMaximum() and ext.yMinimum() < ext.yMaximum(),
           f"extent {ext.toString()} does not match fixture bounds {BROWSER_BOUNDS_4326}")
    return f"crs {authid}; extent {ext.toString(4)}"


def assert_map_png(layer: QgsRasterLayer, map_url: str) -> str:
    from qgis.core import QgsBlockingNetworkRequest
    from qgis.PyQt.QtCore import QUrl
    from qgis.PyQt.QtNetwork import QNetworkRequest as Request
    expect(layer.isValid() and layer.bandCount() > 0, f"invalid or bandless layer: {layer.error().summary()[:200]}")
    blocking = QgsBlockingNetworkRequest()
    expect(blocking.get(Request(QUrl(map_url))) == QgsBlockingNetworkRequest.NoError, blocking.errorMessage())
    reply = blocking.reply()
    expect(reply.attribute(Request.HttpStatusCodeAttribute) == 200, f"{map_url} returned non-200")
    content_type = bytes(reply.rawHeader(b"Content-Type")).decode("latin-1")
    payload, media = bytes(reply.content()), content_type.split(";", 1)[0].strip().lower()
    expect(media == "image/png" and payload.startswith(PNG_SIGNATURE), f"{map_url} returned {content_type!r}")
    return f"bands {layer.bandCount()}; {map_url} -> {media} ({len(payload)} bytes)"
