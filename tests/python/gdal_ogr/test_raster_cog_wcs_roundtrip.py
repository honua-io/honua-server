# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""GDAL raster round-trip tests for WCS 2.0 subset/interpolation, ImageServer GeoTIFF, and /vsicurl/ COG."""

from __future__ import annotations

import json
import os
import urllib.error
import urllib.parse
import urllib.request
from http import HTTPStatus
from pathlib import Path

import pytest

from .test_wcs_read import (
    BROWSER_COMPAT_BOUNDS,
    BROWSER_COMPAT_PIXEL,
    SEEDED_RASTER_DIM,
    TEST_SERVICE_BOUNDS,
    TEST_SERVICE_PIXEL,
    ExpectedGeoTiff,
    WcsFixtureTarget,
    assert_valid_geotiff_info,
    http_status,
    resolve_wcs_target,
)

pytestmark = [pytest.mark.integration, pytest.mark.gdal]

COG_ARTIFACT_PATH = "/api/v1/rasters/cog/cog/0/1.tif"
SUBSET_DIM = 32
CENTER_WINDOW_INSET = 0.25
TIFF_MAGICS = (b"II*\x00", b"MM\x00*", b"II+\x00", b"MM\x00+")
TIFF_MAGIC_LEN = 4


def _download_geotiff(url: str, dest: Path) -> Path:
    """Download a dynamic GeoTIFF response over HTTP GET and verify TIFF framing."""
    try:
        with urllib.request.urlopen(url, timeout=60) as resp:
            status, content_type, body = resp.status, resp.headers.get("Content-Type", ""), resp.read()
    except urllib.error.HTTPError as exc:
        body = exc.read()
        pytest.fail(f"GET {url} returned HTTP {exc.code}: {body[:200]!r}")

    assert status == HTTPStatus.OK, f"GET {url} returned HTTP {status} (expected {HTTPStatus.OK})."
    assert body, f"GET {url} returned an empty response body."
    is_tiff = "tiff" in content_type.lower() or body[:TIFF_MAGIC_LEN] in TIFF_MAGICS
    assert is_tiff, f"GET {url} did not return TIFF data (Content-Type={content_type!r}, head={body[:16]!r})."
    dest.write_bytes(body)
    return dest


def _imageserver_available(base_url: str, service: str) -> bool:
    """Return True when the ImageServer metadata endpoint answers 200 without a GeoServices error."""
    meta_url = f"{base_url}/rest/services/{service}/ImageServer?f=json"
    try:
        with urllib.request.urlopen(meta_url, timeout=20) as resp:
            status, raw_body = resp.status, resp.read()
    except (urllib.error.HTTPError, urllib.error.URLError):
        return False
    if status != HTTPStatus.OK:
        return False
    try:
        payload = json.loads(raw_body.decode("utf-8", errors="replace"))
    except ValueError:
        return False
    return isinstance(payload, dict) and "error" not in payload


def _wcs_subset_getcoverage_url(base_url: str, target: WcsFixtureTarget) -> str:
    lon_min, lon_max = target.subset_lon
    lat_min, lat_max = target.subset_lat
    params = [
        ("SERVICE", "WCS"),
        ("VERSION", "2.0.1"),
        ("REQUEST", "GetCoverage"),
        ("COVERAGEID", target.coverage),
        ("FORMAT", "image/tiff"),
        ("SUBSET", f"Long({lon_min},{lon_max})"),
        ("SUBSET", f"Lat({lat_min},{lat_max})"),
        ("SCALESIZE", f"x({SUBSET_DIM}),y({SUBSET_DIM})"),
        ("INTERPOLATION", "bilinear"),
    ]
    return f"{base_url}/ogc/wcs/{target.service}?{urllib.parse.urlencode(params)}"


def _center_window_bounds(
    full_bounds: tuple[float, float, float, float],
) -> tuple[float, float, float, float]:
    min_x, min_y, max_x, max_y = full_bounds
    dx = (max_x - min_x) * CENTER_WINDOW_INSET
    dy = (max_y - min_y) * CENTER_WINDOW_INSET
    return (round(min_x + dx, 6), round(min_y + dy, 6), round(max_x - dx, 6), round(max_y - dy, 6))


def _resolve_imageserver_export(
    base_url: str,
) -> tuple[str, float, tuple[float, float, float, float]]:
    service = os.getenv("HONUA_GDAL_GEOSERVICES_SERVICE") or os.getenv("HONUA_GDAL_SERVICE_ID", "test_service")
    if not _imageserver_available(base_url, service):
        pytest.fail(f"ImageServer metadata at {base_url}/rest/services/{service}/ImageServer?f=json unavailable.")

    if service == "browser_compat":
        full_bounds, expected = BROWSER_COMPAT_BOUNDS, BROWSER_COMPAT_PIXEL
    else:
        full_bounds, expected = TEST_SERVICE_BOUNDS, TEST_SERVICE_PIXEL
    bounds = _center_window_bounds(full_bounds)
    bbox = ",".join(str(coord) for coord in bounds)
    query = urllib.parse.urlencode({
        "bbox": bbox,
        "bboxSR": "4326",
        "imageSR": "4326",
        "size": f"{SUBSET_DIM},{SUBSET_DIM}",
        "format": "tiff",
        "f": "image",
    })
    return f"{base_url}/rest/services/{service}/ImageServer/exportImage?{query}", expected, bounds


def _top_left_window_bounds(
    full_bounds: tuple[float, float, float, float],
    window_dim: int,
    full_dim: int,
) -> tuple[float, float, float, float]:
    min_x, min_y, max_x, max_y = full_bounds
    ratio = window_dim / full_dim
    return (
        min_x,
        max_y - (max_y - min_y) * ratio,
        min_x + (max_x - min_x) * ratio,
        max_y,
    )


@pytest.mark.client_seed
@pytest.mark.gdal_evidence("wcs", "read")
def test_wcs_subset_and_scalesize_geotiff(request, ogr_run, tmp_path: Path) -> None:
    """WCS 2.0 GetCoverage with SUBSET, SCALESIZE, and INTERPOLATION=bilinear returns a subsetted GeoTIFF.

    The seeded coverage holds a constant pixel value, so this test verifies subset bounds,
    output dimensions, pixel resolution, and acceptance of INTERPOLATION=bilinear rather than
    distinguishing bilinear from nearest-neighbor resampling values.
    """
    base_url = request.getfixturevalue("base_url")
    target = resolve_wcs_target(base_url)
    raw_tif = _download_geotiff(_wcs_subset_getcoverage_url(base_url, target), tmp_path / "wcs-subset-raw.tif")
    output_tif = tmp_path / "wcs-subset-scalesize.tif"

    ogr_run(["gdal_translate", "-of", "GTiff", str(raw_tif), str(output_tif)], timeout=60.0).assert_success(
        "gdal_translate failed on WCS 2.0 SUBSET + SCALESIZE GeoTIFF"
    )
    info = json.loads(ogr_run(["gdalinfo", "-json", "-mm", str(output_tif)]).assert_success().stdout)
    expected = ExpectedGeoTiff(
        size=[SUBSET_DIM, SUBSET_DIM],
        pixel_value=target.expected_pixel,
        bounds=target.subset_bounds,
        bounds_tolerance=target.source_cell_size,
    )
    assert_valid_geotiff_info(info, expected)
    request.getfixturevalue("evidence_collector").record(
        "test_wcs_subset_and_scalesize_geotiff", "wcs", "read", "pass"
    )


@pytest.mark.client_seed
@pytest.mark.gdal_evidence("imageserver", "read")
def test_imageserver_export_geotiff_via_gdalinfo(request, ogr_run, tmp_path: Path) -> None:
    """gdalinfo reads Honua ImageServer exportImage GeoTIFF with north-up transform and CRS."""
    base_url = request.getfixturevalue("base_url")
    export_url, expected_pixel, expected_bounds = _resolve_imageserver_export(base_url)
    raw_tif = _download_geotiff(export_url, tmp_path / "imageserver-export-raw.tif")
    output_tif = tmp_path / "imageserver-export.tif"

    ogr_run(["gdal_translate", "-of", "GTiff", str(raw_tif), str(output_tif)], timeout=60.0).assert_success(
        "gdal_translate failed on ImageServer exportImage GeoTIFF"
    )
    info = json.loads(ogr_run(["gdalinfo", "-json", "-mm", str(output_tif)]).assert_success().stdout)
    expected = ExpectedGeoTiff(
        size=[SUBSET_DIM, SUBSET_DIM],
        pixel_value=expected_pixel,
        bounds=expected_bounds,
    )
    assert_valid_geotiff_info(info, expected)
    request.getfixturevalue("evidence_collector").record(
        "test_imageserver_export_geotiff_via_gdalinfo", "imageserver", "read", "pass"
    )


def _assert_cog_window(cog_url: str, ogr_run, tmp_path: Path) -> None:
    window_tif = tmp_path / "cog-window.tif"
    ogr_run(
        [
            "gdal_translate",
            "--config", "GDAL_DISABLE_READDIR_ON_OPEN", "EMPTY_DIR",
            "-of", "GTiff",
            "-srcwin", "0", "0", str(SUBSET_DIM), str(SUBSET_DIM),
            f"/vsicurl/{cog_url}",
            str(window_tif),
        ],
        timeout=60.0,
    ).assert_success("Windowed gdal_translate failed on /vsicurl/ COG")

    window_info = json.loads(ogr_run(["gdalinfo", "-json", "-mm", str(window_tif)]).assert_success().stdout)
    window_expected = ExpectedGeoTiff(
        size=[SUBSET_DIM, SUBSET_DIM],
        pixel_value=TEST_SERVICE_PIXEL,
        bounds=_top_left_window_bounds(TEST_SERVICE_BOUNDS, SUBSET_DIM, SEEDED_RASTER_DIM),
    )
    assert_valid_geotiff_info(window_info, window_expected)


@pytest.mark.client_seed
@pytest.mark.gdal_evidence("cog", "read")
def test_published_cog_vsicurl_roundtrip(request, ogr_run, tmp_path: Path) -> None:
    """gdalinfo + windowed gdal_translate read the published COG over /vsicurl/."""
    base_url = request.getfixturevalue("base_url")
    cog_url = f"{base_url}{COG_ARTIFACT_PATH}"
    head_status = http_status(cog_url, method="HEAD")

    assert head_status == HTTPStatus.OK, f"HEAD {cog_url} returned {head_status} (expected {HTTPStatus.OK})."

    info_res = ogr_run(
        [
            "gdalinfo", "-json", "-mm",
            "--config", "GDAL_DISABLE_READDIR_ON_OPEN", "EMPTY_DIR",
            f"/vsicurl/{cog_url}",
        ],
        timeout=60.0,
    ).assert_success("gdalinfo could not open published COG over /vsicurl/")
    full_expected = ExpectedGeoTiff(
        size=[SEEDED_RASTER_DIM, SEEDED_RASTER_DIM],
        pixel_value=TEST_SERVICE_PIXEL,
        bounds=TEST_SERVICE_BOUNDS,
    )
    assert_valid_geotiff_info(json.loads(info_res.stdout), full_expected)
    _assert_cog_window(cog_url, ogr_run, tmp_path)
    request.getfixturevalue("evidence_collector").record(
        "test_published_cog_vsicurl_roundtrip", "cog", "read", "pass"
    )
