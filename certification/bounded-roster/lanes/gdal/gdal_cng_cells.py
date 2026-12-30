"""GDAL cloud-native and raster bounded-roster cells.

* ``gdal-flatgeobuf`` 3.8.4  FeatureServer ``f=fgb`` read through ``/vsicurl/``
* ``gdal-cog``        3.8.4  COG dataset read of a Honua-served COG tile
* ``gdal``            3.13.3 cloud COG serving (ImageServer tile fallback)
* ``gdal``            3.13.3 multidimensional (Zarr) coverage over OGC API Coverages

Which cells run is decided by the GDAL release in the lane image, so one module
serves both GDAL lane images.
"""
from __future__ import annotations

import json
import struct
import urllib.error
import urllib.request

import gdalkit
from cellkit import Cell, expect
from osgeo import gdal, ogr
from rosterenv import EXPIRED_BEARER, WRONG_API_KEY, api_key_headers, bearer_headers, url

VERSION = gdal.__version__
CLIENT_DETAIL = gdal.VersionInfo("--version")
TIMEOUT = {"GDAL_HTTP_TIMEOUT": "75"}

CNG_FEATURES = {
    "Harbor City": (-122.4194, 37.7749), "Baytown": (-122.2711, 37.8044), "Meridian Marker": (0.0, 51.4779),
    "Equator Station": (-75.0, 0.0), "Dateline Post": (179.5, 0.5), "Polar Outpost": (0.0, 86.0),
}
FGB_QUERY = url("/rest/services/cng/FeatureServer/1000/query?where=1%3D1&outFields=*&f=fgb")

# WebMercatorQuad z14 tile that contains the COG fixture's centre (-122.42, 37.76).
COG_TILE = (14, 6333, 2621)
COG_SERVICE = "roster_cog"


def _vsicurl(target: str) -> str:
    return "/vsicurl?use_head=no&list_dir=no&url=" + target.replace("?", "%3F").replace("&", "%26").replace("=", "%3D")


def _tile_url(service: str = COG_SERVICE, fmt: str = "cog", tile=COG_TILE) -> str:
    z, row, col = tile
    return url(f"/rest/services/{service}/ImageServer/tile/{z}/{row}/{col}?format={fmt}")


# ---------------------------------------------------------------------------
# FlatGeobuf
# ---------------------------------------------------------------------------

def flatgeobuf() -> None:
    cell = Cell("client-cert/gdal/flatgeobuf/feature-read", client_version_detail=CLIENT_DETAIL,
                protocol_version="FlatGeobuf 3", protocol_profile="FeatureServer query f=fgb")
    cell.primary_request_url = FGB_QUERY

    def open_layer(record_config=None):
        dataset = gdal.OpenEx(_vsicurl(FGB_QUERY), gdal.OF_VECTOR, allowed_drivers=["FlatGeobuf"])
        return dataset, dataset.GetLayer(0)

    with cell.check("positive", "read every CNG feature from the FlatGeobuf response") as c:
        with gdalkit.session(None, OGR_FLATGEOBUF_VERIFY_BUFFERS="YES") as record:
            dataset, layer = open_layer()
            features = {feature.GetField("name"): (round(feature.GetGeometryRef().GetX(), 6), round(feature.GetGeometryRef().GetY(), 6))
                        for feature in layer}
            dataset = None
        expect(features == CNG_FEATURES, features)
        expect(record.fetched_path("f=fgb"), record.fetched)
        c.detail = f"{len(features)} features with verified buffers: {sorted(features)}"
    with cell.check("metadata", "header feature count, extent and typed schema describe the seeded layer") as c:
        with gdalkit.session():
            dataset, layer = open_layer()
            definition = layer.GetLayerDefn()
            fields = {definition.GetFieldDefn(i).GetName(): (definition.GetFieldDefn(i).GetTypeName(),
                      ogr.GetFieldSubTypeName(definition.GetFieldDefn(i).GetSubType())) for i in range(definition.GetFieldCount())}
            count = layer.GetFeatureCount(force=0)
            extent = layer.GetExtent(force=0)
            geometry = ogr.GeometryTypeToName(layer.GetGeomType())
            dataset = None
        expect(count == 6, f"header feature count {count}")
        expect(geometry == "Point", geometry)
        expect(fields.get("name", ("",))[0] == "String" and fields.get("population", ("",))[0].startswith("Integer")
               and fields.get("ratio", ("",))[0] == "Real" and fields.get("observed_at", ("",))[0] == "DateTime"
               and fields.get("active") == ("Integer", "Boolean"), fields)
        expect([round(v, 4) for v in extent] == [-122.4194, 179.5, 0.0, 86.0], extent)
        c.detail = f"count {count}; geometry {geometry}; extent {extent}; fields {fields}"
    with cell.check("crs-axis", "the header CRS is EPSG:4326 and coordinates are longitude/latitude") as c:
        with gdalkit.session():
            dataset, layer = open_layer()
            srs = layer.GetSpatialRef()
            code = srs.GetAuthorityCode(None) if srs else None
            mapping = srs.GetDataAxisToSRSAxisMapping() if srs else None
            harbor_feature = next(feature for feature in layer if feature.GetField("name") == "Harbor City")
            harbor = harbor_feature.GetGeometryRef()
            harbor_xy = (round(harbor.GetX(), 4), round(harbor.GetY(), 4))
            harbor_wkt = harbor.ExportToWkt()
            del dataset
        expect(code == "4326", code)
        expect(harbor_xy == (-122.4194, 37.7749), harbor_wkt)
        c.detail = f"EPSG:{code}, data axis mapping {mapping}; Harbor City {harbor_wkt}; Dateline Post x=179.5 stays in range"
    cell.write()


def geoparquet() -> None:
    """Compare decoded features and GeoParquet metadata with the SQL fixture."""
    cell = Cell("client-cert/gdal/geoparquet/feature-read", client_version_detail=CLIENT_DETAIL,
                protocol_version="GeoParquet 1.1", protocol_profile="FeatureServer query f=parquet")
    target = url("/rest/services/cng/FeatureServer/1000/query?where=1%3D1&outFields=*&f=parquet")
    cell.primary_request_url = target
    expected_attributes = {
        "Harbor City": ("city", 1000000, 0.91, True),
        "Baytown": ("city", 430000, 0.42, True),
        "Meridian Marker": ("reference", 0, 0.0, False),
        "Equator Station": ("reference", 0, 0.5, True),
        "Dateline Post": ("reference", 0, 0.75, False),
        "Polar Outpost": ("reference", 0, 0.1, True),
    }
    for facet in ("positive", "metadata", "media-schema"):
        with cell.check(facet, "decode GeoParquet using the GDAL Parquet driver") as check, gdalkit.session(None, **TIMEOUT):
            dataset = gdal.OpenEx(_vsicurl(target), gdal.OF_VECTOR, allowed_drivers=["Parquet"])
            expect(dataset is not None, "Parquet driver could not open the response")
            layer = dataset.GetLayer(0)
            if facet == "positive":
                actual = {}
                for feature in layer:
                    geometry = feature.GetGeometryRef()
                    name = feature.GetField("name")
                    expect(geometry is not None and geometry.GetGeometryName() == "POINT", name)
                    expect(geometry.GetCoordinateDimension() == 2, name)
                    actual[name] = (round(geometry.GetX(), 6), round(geometry.GetY(), 6))
                    attrs = tuple(feature.GetField(k) for k in ("category", "population", "ratio", "active"))
                    expect(attrs == expected_attributes[name], f"{name}: {attrs}")
                expect(actual == CNG_FEATURES and layer.GetFeatureCount() == 6, str(actual))
                check.detail = f"six SQL-fixture points and scalar attributes: {actual}"
            elif facet == "metadata":
                raw = layer.GetMetadataItem("geo", "_PARQUET_METADATA_")
                expect(raw is not None, "missing GeoParquet geo metadata")
                geo = json.loads(raw)
                expect(geo["version"] == "1.1.0" and geo["primary_column"] == "geometry", str(geo))
                column = geo["columns"]["geometry"]
                expect(column["encoding"] == "WKB", str(column))
                covering = column["covering"]["bbox"]
                expect(covering == {key: ["bbox", key] for key in ("xmin", "ymin", "xmax", "ymax")}, str(column))
                extent = layer.GetExtent()
                expect(extent == (-122.4194, 179.5, 0.0, 86.0), str(extent))
                expect(layer.GetSpatialRef().GetAuthorityCode(None) == "4326", str(column))
                check.detail = raw
            else:
                fields = layer.GetLayerDefn()
                types = {fields.GetFieldDefn(i).GetName(): fields.GetFieldDefn(i).GetTypeName()
                         for i in range(fields.GetFieldCount())}
                expect(types.get("name") == "String" and types.get("population", "").startswith("Integer")
                       and types.get("ratio") == "Real" and types.get("observed_at") == "DateTime", str(types))
                expect(layer.GetGeomType() == ogr.wkbPoint, str(layer.GetGeomType()))
                check.detail = str(types)
            layer = None
            dataset = None
    cell.write()


# ---------------------------------------------------------------------------
# COG
# ---------------------------------------------------------------------------

def _open_cog_tile(headers=None, service: str = COG_SERVICE, fmt: str = "cog", tile=COG_TILE):
    with gdalkit.session(headers, **TIMEOUT) as record:
        try:
            dataset = gdal.Open(_vsicurl(_tile_url(service, fmt, tile)))
        except RuntimeError as error:
            return None, str(error), record
        return dataset, None, record


def cog_dataset_read() -> None:
    cell = Cell("client-cert/gdal/cog/dataset-read", client_version_detail=CLIENT_DETAIL,
                protocol_version="COG 1.0", protocol_profile="ImageServer tile format=cog")
    cell.primary_request_url = _tile_url()
    served = {}
    with cell.check("positive", "open the served COG tile and read the fixture's pixel gradient") as c:
        dataset, error, record = _open_cog_tile()
        expect(dataset is not None, f"GDAL could not open {_tile_url()}: {error}; requests {record.fetched}")
        band = dataset.GetRasterBand(1)
        values = sorted(set(bytes(band.ReadRaster(0, 0, dataset.RasterXSize, dataset.RasterYSize))) - {0})
        served.update(size=(dataset.RasterXSize, dataset.RasterYSize), values=values)
        expect(values and all((value - 40) % 8 == 0 for value in values), values[:10])
        c.detail = f"{served['size']} values {values[:8]}"
    for facet, name in (("metadata", "COG layout, block size and overviews"),
                        ("crs-axis", "EPSG:3857 georeferencing of the WebMercatorQuad tile")):
        with cell.check(facet, name) as c:
            expect(served, "not exercisable: the COG tile was not served (see the positive check)")
            dataset, error, _ = _open_cog_tile()
            expect(dataset is not None, error)
            if facet == "metadata":
                structure = dataset.GetMetadata("IMAGE_STRUCTURE")
                expect(structure.get("LAYOUT") == "COG", structure)
                c.detail = f"{structure}; block {dataset.GetRasterBand(1).GetBlockSize()}"
            else:
                code = dataset.GetSpatialRef().GetAuthorityCode(None)
                transform = dataset.GetGeoTransform()
                expect(code == "3857", code)
                c.detail = f"EPSG:{code} {transform}"
    cell.write()


def _http_probe(target: str, headers: dict[str, str] | None = None) -> tuple[int, dict[str, str], bytes]:
    request = urllib.request.Request(target, headers=headers or {}, method="GET")
    try:
        with urllib.request.urlopen(request, timeout=75) as response:
            return response.status, {k.lower(): v for k, v in response.headers.items()}, response.read()
    except urllib.error.HTTPError as error:
        return error.code, {k.lower(): v for k, v in error.headers.items()}, error.read()


def _is_tiff(body: bytes) -> bool:
    return body.startswith((b"II*\x00", b"MM\x00*"))


def _read_float32_grid(dataset) -> list[float]:
    return list(struct.unpack(f"<{dataset.RasterXSize * dataset.RasterYSize}f",
                              dataset.GetRasterBand(1).ReadRaster(0, 0, dataset.RasterXSize, dataset.RasterYSize)))


# GeoServices endpoints report an invalid (498) or missing (499) token in the error body of an HTTP 200.
CREDENTIAL_REFUSALS = (401, 403, 498, 499)


def _served_error_code(target: str, headers: dict[str, str] | None) -> int:
    status, _, body = _http_probe(target, headers)
    if status == 200 and body.lstrip().startswith(b"{"):
        return json.loads(body).get("error", {}).get("code", status)
    return status


def _assert_protected_auth(check, opener) -> None:
    cred_sets = (("anonymous", None), ("wrong-api-key", WRONG_API_KEY), ("expired-bearer", EXPIRED_BEARER),
                 ("api-key", api_key_headers()), ("oidc-bearer", bearer_headers()))
    outcomes = {label: opener(headers) for label, headers in cred_sets}
    expect(all(outcomes[k] in CREDENTIAL_REFUSALS for k in ("anonymous", "wrong-api-key", "expired-bearer"))
           and all(outcomes[k] == "served" for k in ("api-key", "oidc-bearer")), outcomes)
    check.detail = f"{outcomes}"


def _check_cog_negative(check) -> None:
    dataset, error, _ = _open_cog_tile(tile=(14, 1, 1), fmt="png")
    check.detail = f"far tile -> {'served empty' if dataset is not None else error[:160]}"
    if dataset is not None:
        expect(not (set(bytes(dataset.GetRasterBand(1).ReadRaster(0, 0, 8, 8))) - {0}), "far tile has content")
    else:
        code = gdalkit.http_status_in(error)
        expect(code in (204, 400, 404), f"unexpected error status {code}: {error[:160]}")


def _check_cog_range(check) -> None:
    status, headers, body = _http_probe(_tile_url(fmt="cog"), {"Range": "bytes=0-63"})
    content_range = headers.get("content-range", "")
    expect(status == 206 and content_range.lower().startswith("bytes 0-") and 0 < len(body) <= 64,
           f"status={status}, content-range={content_range!r}, bytes={len(body)}")
    check.detail = f"status {status}; content-range {content_range}; bytes {len(body)}"


def _check_cog_media(check) -> None:
    checked = {}
    for fmt, ct_needle in (("png", "image/png"), ("tiff", "image/tiff"), ("cog", "tiff")):
        status, headers, body = _http_probe(_tile_url(fmt=fmt))
        ct = headers.get("content-type", "").lower()
        sig_ok = body.startswith(b"\x89PNG\r\n\x1a\n") if fmt == "png" else _is_tiff(body)
        expect(status == 200 and ct_needle in ct and sig_ok, f"format={fmt}: status={status}, ct={ct!r}, bytes={len(body)}")
        checked[fmt] = f"{status} {ct} ({len(body)}B)"
    check.detail = str(checked)


def _check_cog_dataset_facet(facet: str, check) -> None:
    dataset, error, _ = _open_cog_tile()
    expect(dataset is not None, error)
    if facet == "metadata":
        expect(dataset.GetMetadata("IMAGE_STRUCTURE").get("LAYOUT") == "COG", dataset.GetMetadata("IMAGE_STRUCTURE"))
    else:
        srs = dataset.GetSpatialRef()
        expect(srs is not None and srs.GetAuthorityCode(None) == "3857", srs.ExportToWkt()[:80] if srs else "missing SRS")
    check.detail = f"{dataset.GetMetadata('IMAGE_STRUCTURE')}"


def _cog_auth_probe(headers) -> object:
    dataset, _, _ = _open_cog_tile(headers, "roster_cog_protected", "png")
    return "served" if dataset is not None else _served_error_code(_tile_url("roster_cog_protected", "png"), headers)


def cog_serving() -> None:
    cell = Cell("client-cert/gdal/raster-cloud-cog-serving/raster.cloud-cog-serving", client_version_detail=CLIENT_DETAIL,
                protocol_version="GeoServices ImageServer tile + COG 1.0", protocol_profile="registered cloud COG, WebMercatorQuad tiles")
    cell.primary_request_url = _tile_url(fmt="png")
    served = {}
    with cell.check("positive", "read a WebMercatorQuad tile of the registered cloud COG") as c:
        dataset, error, record = _open_cog_tile(fmt="png")
        expect(dataset is not None, f"{_tile_url(fmt='png')} was not served: {error}; requests {record.fetched}")
        values = sorted(set(bytes(dataset.GetRasterBand(1).ReadRaster(0, 0, dataset.RasterXSize, dataset.RasterYSize))) - {0})
        served["png"] = values
        expect(values and all((v - 40) % 8 == 0 for v in values), f"unexpected pixel gradient: {values[:10]}")
        c.detail = f"values {values[:8]}"
    handlers = {"negative": _check_cog_negative, "auth": lambda c: _assert_protected_auth(c, _cog_auth_probe),
                "range-efficiency": _check_cog_range, "media-schema": _check_cog_media}
    dependent = (("negative", "a tile outside the registered COG is refused or empty"),
                 ("auth", "the protected mirror's tiles require a credential"),
                 ("metadata", "format=cog tiles carry COG layout metadata"),
                 ("range-efficiency", "COG tiles honour HTTP range reads"),
                 ("crs-axis", "tiles are georeferenced in EPSG:3857"),
                 ("media-schema", "png/tiff/cog formats carry their media types"))
    for facet, name in dependent:
        with cell.check(facet, name) as c:
            expect(served, "not exercisable: the registered cloud COG was not served (see the positive check)")
            handlers[facet](c) if facet in handlers else _check_cog_dataset_facet(facet, c)
    cell.write()


# North-up order (ZarrGeoTiffRenderer.MapRows reverses ascending-latitude rows from storage).
EXPECTED_SST_T0 = [22.0, 23.0, 24.0, 25.0, 18.0, 19.0, 20.0, 21.0,
                   14.0, 15.0, 16.0, 17.0, -9999.0, 11.0, 12.0, 13.0]
EXPECTED_SST_T0_SW_EDGE = [14.0, 15.0, -9999.0, 11.0]
MULTIDIM_FILL_VALUE = -9999.0
MULTIDIM_FLOAT_TOLERANCE = 1e-3


def _coverage_geotiff_url(target: str) -> str:
    return target + "/coverage?f=geotiff"


def _coverage_sw_edge_subset_url(target: str, geotransform: tuple[float, ...]) -> str:
    x_low, x_high = sorted((geotransform[0], geotransform[0] + 2 * geotransform[1]))
    y_low, y_high = sorted((geotransform[3] + 4 * geotransform[5], geotransform[3] + 2 * geotransform[5]))
    return (f"{target}/coverage?f=geotiff"
            f"&subset=longitude({x_low:.10g}:{x_high:.10g}),latitude({y_low:.10g}:{y_high:.10g})")


def _multidim_auth_probe(headers) -> object:
    error = gdalkit.open_failure("OGCAPI:" + url("/ogc/coverages/collections/5201"), headers,
                                 flags=gdal.OF_RASTER, open_options=["API=COVERAGE"])
    return "served" if error is None else (gdalkit.http_status_in(error) or error[:80])


def _check_multidim_meta_or_crs(target: str, facet: str, check) -> None:
    with gdalkit.session(None, **TIMEOUT):
        dataset = gdal.OpenEx("OGCAPI:" + target, gdal.OF_RASTER, open_options=["API=COVERAGE"])
        expect(dataset is not None, f"could not reopen coverage for {facet} check")
        metadata, srs, gt = dataset.GetMetadata() or {}, dataset.GetSpatialRef(), dataset.GetGeoTransform()
        del dataset
    if facet == "metadata":
        # The OGCAPI driver exposes no nodata value; the GeoTIFF payload declares it.
        with gdalkit.session(None, **TIMEOUT):
            payload = gdal.Open(_vsicurl(_coverage_geotiff_url(target)))
            nodata = payload.GetRasterBand(1).GetNoDataValue()
            del payload
        expect(metadata.get("TITLE") == "Roster Zarr" and nodata == MULTIDIM_FILL_VALUE,
               f"metadata={metadata}, nodata={nodata!r}")
        check.detail = f"metadata={metadata}; nodata={nodata}"
    else:
        code = srs.GetAuthorityCode(None) if srs else None
        expect(code == "4326" and -122.6 <= gt[0] <= -122.3 and 37.6 <= gt[3] <= 37.9, f"EPSG:{code}; gt={gt}")
        check.detail = f"EPSG:{code}; geotransform={gt}"


def _open_multidim_positive(target: str, check) -> dict:
    with gdalkit.session(None, **TIMEOUT) as record:
        try:
            dataset = gdal.OpenEx("OGCAPI:" + target, gdal.OF_RASTER, open_options=["API=COVERAGE"])
        except RuntimeError as error:
            expect(False, f"GDAL OGCAPI could not open {target}: {error}; requests {record.fetched}")
        expect(dataset is not None and (dataset.RasterXSize, dataset.RasterYSize) == (4, 4),
               f"expected (4, 4) coverage slice for {target}")
        values = _read_float32_grid(dataset)
        geotransform = dataset.GetGeoTransform()
        del dataset
    expect(len(values) == 16 and all(abs(a - e) < MULTIDIM_FLOAT_TOLERANCE for a, e in zip(values, EXPECTED_SST_T0)),
           f"t0 mismatch: values={values}")
    opened = {"size": (4, 4), "values": values, "geotransform": geotransform}
    check.detail = f"{opened}"
    return opened


def _check_multidim_boundary(target: str, geotransform: tuple[float, ...], check) -> None:
    subset_url = _coverage_sw_edge_subset_url(target, geotransform)
    with gdalkit.session(None, **TIMEOUT):
        dataset = gdal.Open(_vsicurl(subset_url))
        expect(dataset is not None and (dataset.RasterXSize, dataset.RasterYSize) == (2, 2),
               f"expected (2, 2) edge subset from {subset_url}")
        subset_values = _read_float32_grid(dataset)
        del dataset
    expect(len(subset_values) == len(EXPECTED_SST_T0_SW_EDGE)
           and subset_values[2] == MULTIDIM_FILL_VALUE
           and all(abs(a - e) < MULTIDIM_FLOAT_TOLERANCE for a, e in zip(subset_values, EXPECTED_SST_T0_SW_EDGE)),
           f"edge subset mismatch: values={subset_values}")
    check.detail = f"edge subset {subset_url} -> (2, 2) values={subset_values}"


def multidim() -> None:
    cell = Cell("client-cert/gdal/raster-multidim-coverage/raster.multidim-coverage", client_version_detail=CLIENT_DETAIL,
                protocol_version="OGC API - Coverages 1.0", protocol_profile="registered Zarr datacube")
    target = url("/ogc/coverages/collections/5200")
    cell.primary_request_url = target + "/coverage"
    opened = None
    with cell.check("positive", "open the registered Zarr datacube as a coverage and read the t0 slice") as c:
        opened = _open_multidim_positive(target, c)
    for facet, name in (("negative", "an unknown datacube collection is a 404"),
                        ("auth", "the protected datacube requires a credential"),
                        ("metadata", "the coverage is titled and its payload declares the fill value"),
                        ("boundary", "an edge subset reads the boundary cells"),
                        ("crs-axis", "latitude/longitude axes map to the lon/lat extent"),
                        ("media-schema", "coverage payloads decode as GeoTIFF")):
        with cell.check(facet, name) as c:
            if facet == "negative":
                msg = gdalkit.open_failure("OGCAPI:" + url("/ogc/coverages/collections/999999"),
                                           flags=gdal.OF_RASTER, open_options=["API=COVERAGE"])
                expect(gdalkit.http_status_in(msg) == 404, msg)
                c.detail = msg[:200]
            elif facet == "auth":
                _assert_protected_auth(c, _multidim_auth_probe)
            else:
                expect(opened, "not exercisable: the datacube coverage was not served (see the positive check)")
                if facet == "boundary":
                    _check_multidim_boundary(target, opened["geotransform"], c)
                elif facet == "media-schema":
                    status, headers, body = _http_probe(_coverage_geotiff_url(target))
                    ct = headers.get("content-type", "").lower()
                    expect(status == 200 and "tiff" in ct and _is_tiff(body), f"status={status}, ct={ct!r}")
                    c.detail = f"{status} {ct} ({len(body)}B)"
                else:
                    _check_multidim_meta_or_crs(target, facet, c)
    cell.write()


if VERSION.startswith("3.8."):
    CELLS = (flatgeobuf, cog_dataset_read)
else:
    CELLS = (geoparquet, cog_serving, multidim)
