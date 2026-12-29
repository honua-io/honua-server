# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""GDAL interoperability with the seeded WCS 2.0.1 raster."""

from __future__ import annotations

import json
import os
import urllib.error
import urllib.request
from dataclasses import dataclass
from http import HTTPStatus

import pytest

GEOTRANSFORM_LENGTH = 6
SEEDED_RASTER_DIM = 64
BROWSER_COMPAT_PIXEL = 180.0
TEST_SERVICE_PIXEL = 128.0
BROWSER_COMPAT_BOUNDS = (-122.45, 37.73, -122.38, 37.80)
TEST_SERVICE_BOUNDS = (-122.5, 37.7, -122.35, 37.84)
DEFAULT_BOUNDS_TOLERANCE = 1e-5
DEFAULT_SCALE_TOLERANCE = 1e-7
DEFAULT_SKEW_TOLERANCE = 1e-9


@dataclass(frozen=True)
class ExpectedGeoTiff:
    size: list[int]
    pixel_value: float
    bounds: tuple[float, float, float, float]
    bounds_tolerance: tuple[float, float] = (DEFAULT_BOUNDS_TOLERANCE, DEFAULT_BOUNDS_TOLERANCE)


@dataclass(frozen=True)
class WcsFixtureTarget:
    service: str
    coverage: str
    expected_pixel: float
    full_bounds: tuple[float, float, float, float]
    subset_lon: tuple[float, float]
    subset_lat: tuple[float, float]

    @property
    def subset_bounds(self) -> tuple[float, float, float, float]:
        return (self.subset_lon[0], self.subset_lat[0], self.subset_lon[1], self.subset_lat[1])

    @property
    def source_cell_size(self) -> tuple[float, float]:
        min_x, min_y, max_x, max_y = self.full_bounds
        return ((max_x - min_x) / SEEDED_RASTER_DIM, (max_y - min_y) / SEEDED_RASTER_DIM)


def http_status(url: str, method: str = "GET") -> int:
    req = urllib.request.Request(url, method=method)
    try:
        with urllib.request.urlopen(req, timeout=20) as resp:
            return resp.status
    except urllib.error.HTTPError as exc:
        return exc.code


def resolve_wcs_target(base_url: str) -> WcsFixtureTarget:
    configured = os.getenv("HONUA_GDAL_WCS_SERVICE")
    if configured:
        return WcsFixtureTarget(
            service=configured,
            coverage="coverage_2000",
            expected_pixel=BROWSER_COMPAT_PIXEL,
            full_bounds=BROWSER_COMPAT_BOUNDS,
            subset_lon=(-122.44, -122.40),
            subset_lat=(37.75, 37.78),
        )
    fallback_url = f"{base_url}/ogc/wcs/svc-test-service-image?SERVICE=WCS&VERSION=2.0.1&REQUEST=GetCapabilities"
    if http_status(fallback_url) == HTTPStatus.OK:
        return WcsFixtureTarget(
            service="svc-test-service-image",
            coverage="coverage_0",
            expected_pixel=TEST_SERVICE_PIXEL,
            full_bounds=TEST_SERVICE_BOUNDS,
            subset_lon=(-122.48, -122.38),
            subset_lat=(37.72, 37.82),
        )
    pytest.fail("No seeded WCS coverage: HONUA_GDAL_WCS_SERVICE is unset and svc-test-service-image is unavailable")


def _assert_geotransform_bounds(gt: list[float], expected: ExpectedGeoTiff) -> None:
    width, height = expected.size
    min_x, min_y, max_x, max_y = expected.bounds
    tol_x, tol_y = expected.bounds_tolerance

    expected_dx = (max_x - min_x) / width
    expected_dy = -(max_y - min_y) / height
    scale_tol_x = max(DEFAULT_SCALE_TOLERANCE, 2.0 * tol_x / width)
    scale_tol_y = max(DEFAULT_SCALE_TOLERANCE, 2.0 * tol_y / height)

    assert gt[2] == pytest.approx(0.0, abs=DEFAULT_SKEW_TOLERANCE), f"Expected zero x skew, got {gt[2]}"
    assert gt[4] == pytest.approx(0.0, abs=DEFAULT_SKEW_TOLERANCE), f"Expected zero y skew, got {gt[4]}"
    assert gt[0] == pytest.approx(min_x, abs=tol_x), f"Expected geoTransform[0] near {min_x}, got {gt[0]}"
    assert gt[3] == pytest.approx(max_y, abs=tol_y), f"Expected geoTransform[3] near {max_y}, got {gt[3]}"
    assert gt[1] == pytest.approx(expected_dx, abs=scale_tol_x), (
        f"Expected geoTransform[1] near {expected_dx}, got {gt[1]}"
    )
    assert gt[5] == pytest.approx(expected_dy, abs=scale_tol_y), (
        f"Expected geoTransform[5] near {expected_dy}, got {gt[5]}"
    )

    actual_east = gt[0] + width * gt[1]
    actual_south = gt[3] + height * gt[5]
    assert actual_east == pytest.approx(max_x, abs=tol_x), f"Expected east bound near {max_x}, got {actual_east}"
    assert actual_south == pytest.approx(min_y, abs=tol_y), f"Expected south bound near {min_y}, got {actual_south}"


def assert_valid_geotiff_info(info: dict, expected: ExpectedGeoTiff) -> None:
    assert info["driverShortName"] == "GTiff", f"Expected GTiff, got {info.get('driverShortName')}"
    assert info["size"] == expected.size, f"Expected size {expected.size}, got {info.get('size')}"

    gt = info.get("geoTransform")
    assert isinstance(gt, list) and len(gt) == GEOTRANSFORM_LENGTH, f"Invalid geoTransform: {gt}"
    assert gt[1] > 0, f"Expected positive west-to-east pixel width, got {gt[1]}"
    assert gt[5] < 0, f"Expected negative north-up pixel height (geoTransform[5] < 0), got {gt[5]}"
    _assert_geotransform_bounds(gt, expected)

    wkt = (info.get("coordinateSystem") or {}).get("wkt", "")
    assert wkt and ("4326" in wkt or "WGS 84" in wkt), f"Missing WGS84/EPSG:4326 CRS WKT: {wkt[:120]}"

    bands = info.get("bands") or []
    assert len(bands) >= 1, "GeoTIFF has no raster bands."
    band = bands[0]
    assert (band["computedMin"], band["computedMax"]) == (expected.pixel_value, expected.pixel_value), (
        f"Expected band stats ({expected.pixel_value}, {expected.pixel_value}), "
        f"got ({band.get('computedMin')}, {band.get('computedMax')})"
    )


@pytest.mark.integration
@pytest.mark.gdal
@pytest.mark.client_seed
@pytest.mark.gdal_evidence("wcs", "read")
def test_wcs_reads_seeded_pixels(request, ogr_run, tmp_path):
    base_url = request.getfixturevalue("base_url")
    target = resolve_wcs_target(base_url)
    connection = f"WCS:{base_url}/ogc/wcs/{target.service}?version=2.0.1&coverage={target.coverage}"
    cache = tmp_path / "wcs-cache"
    cache.mkdir()
    raster = tmp_path / "coverage.tif"
    ogr_run([
        "gdal_translate", "-oo", f"CACHE={cache}", "-of", "GTiff", connection, str(raster),
    ], timeout=60.0).assert_success("gdal_translate failed on WCS 2.0 coverage")

    result = ogr_run(["gdalinfo", "-json", "-mm", str(raster)]).assert_success()
    expected = ExpectedGeoTiff(
        size=[SEEDED_RASTER_DIM, SEEDED_RASTER_DIM],
        pixel_value=target.expected_pixel,
        bounds=target.full_bounds,
    )
    assert_valid_geotiff_info(json.loads(result.stdout), expected)
    evidence_collector = request.getfixturevalue("evidence_collector")
    evidence_collector.record("test_wcs_reads_seeded_pixels", "wcs", "read", "pass")
