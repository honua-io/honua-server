# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _gdal_compat_assertion_stubs import RecordingCollector, load_gdal_module


def _geotiff_info(size: list[int], geo_transform: list[float], pixel_value: float) -> dict[str, object]:
    return {
        "driverShortName": "GTiff",
        "size": size,
        "geoTransform": geo_transform,
        "coordinateSystem": {"wkt": 'GEOGCRS["WGS 84",ID["EPSG",4326]]'},
        "bands": [{"computedMin": pixel_value, "computedMax": pixel_value}],
    }


def _fake_request(collector: RecordingCollector) -> object:
    fixtures = {"base_url": "http://honua.test", "evidence_collector": collector}
    return type("FakeRequest", (), {"getfixturevalue": lambda _self, name: fixtures[name]})()


class GeoTiffBoundsAssertionTests(unittest.TestCase):
    def test_accepts_whole_cell_snapped_wcs_subsets_for_both_targets(self) -> None:
        with load_gdal_module("gdal_ogr.test_wcs_read") as wcs_read:
            cases = [
                (
                    wcs_read.BROWSER_COMPAT_BOUNDS,
                    (-122.44, 37.75, -122.40, 37.78),
                    [-122.44015625, 0.04046875 / 32, 0.0, 37.7803125, 0.0, -0.030625 / 32],
                    wcs_read.BROWSER_COMPAT_PIXEL,
                ),
                (
                    wcs_read.TEST_SERVICE_BOUNDS,
                    (-122.48, 37.72, -122.38, 37.82),
                    [-122.48125, 0.103125 / 32, 0.0, 37.8203125, 0.0, -0.100625 / 32],
                    wcs_read.TEST_SERVICE_PIXEL,
                ),
            ]
            for full_bounds, subset_bounds, snapped_gt, pixel in cases:
                cell_x = (full_bounds[2] - full_bounds[0]) / wcs_read.SEEDED_RASTER_DIM
                cell_y = (full_bounds[3] - full_bounds[1]) / wcs_read.SEEDED_RASTER_DIM
                expected = wcs_read.ExpectedGeoTiff(
                    size=[32, 32],
                    pixel_value=pixel,
                    bounds=subset_bounds,
                    bounds_tolerance=(cell_x, cell_y),
                )
                with self.subTest(subset=subset_bounds):
                    wcs_read.assert_valid_geotiff_info(_geotiff_info([32, 32], snapped_gt, pixel), expected)

    def test_rejects_full_extent_wrong_origin_wrong_resolution_and_skew(self) -> None:
        with load_gdal_module("gdal_ogr.test_wcs_read") as wcs_read:
            expected = wcs_read.ExpectedGeoTiff(
                size=[32, 32],
                pixel_value=wcs_read.BROWSER_COMPAT_PIXEL,
                bounds=(-122.44, 37.75, -122.40, 37.78),
                bounds_tolerance=(0.07 / 64, 0.07 / 64),
            )
            bad_transforms = {
                "full_extent": [-122.45, 0.07 / 32, 0.0, 37.80, 0.0, -0.07 / 32],
                "shifted_west": [-122.445, 0.04 / 32, 0.0, 37.78, 0.0, -0.03 / 32],
                "shifted_north": [-122.44, 0.04 / 32, 0.0, 37.79, 0.0, -0.03 / 32],
                "wrong_x_scale": [-122.44, 0.06 / 32, 0.0, 37.78, 0.0, -0.03 / 32],
                "wrong_y_scale": [-122.44, 0.04 / 32, 0.0, 37.78, 0.0, -0.05 / 32],
                "nonzero_skew": [-122.44, 0.04 / 32, 0.001, 37.78, 0.0, -0.03 / 32],
            }
            for label, gt in bad_transforms.items():
                info = _geotiff_info([32, 32], gt, wcs_read.BROWSER_COMPAT_PIXEL)
                with self.subTest(case=label), self.assertRaises(AssertionError):
                    wcs_read.assert_valid_geotiff_info(info, expected)

    def test_wcs_subset_test_rejects_full_extent_and_accepts_snapped_subset(self) -> None:
        with load_gdal_module("gdal_ogr.conftest") as conftest, load_gdal_module(
            "gdal_ogr.test_raster_cog_wcs_roundtrip"
        ) as mod, tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            env = {"HONUA_GDAL_WCS_SERVICE": "svc-browser-compat-image"}

            def _run_case(gt: list[float]) -> list[tuple]:
                collector = RecordingCollector()
                info = _geotiff_info([32, 32], gt, 180.0)

                def _ogr_run(args: list[str], timeout: float = 30.0):
                    stdout = json.dumps(info) if args[0] == "gdalinfo" else ""
                    return conftest.OgrResult(args, 0, stdout, "")

                with mock.patch.dict(os.environ, env), mock.patch.object(
                    mod, "_download_geotiff", lambda _url, dest: dest
                ):
                    mod.test_wcs_subset_and_scalesize_geotiff(_fake_request(collector), _ogr_run, tmp_path)
                return collector.records

            with self.assertRaises(AssertionError):
                _run_case([-122.45, 0.07 / 32, 0.0, 37.80, 0.0, -0.07 / 32])

            records = _run_case([-122.44015625, 0.04046875 / 32, 0.0, 37.7803125, 0.0, -0.030625 / 32])
            self.assertEqual(len(records), 1)
            self.assertEqual(records[0][0], ("test_wcs_subset_and_scalesize_geotiff", "wcs", "read", "pass"))

    def test_imageserver_and_cog_roundtrip_enforce_geotransform_bounds(self) -> None:
        with load_gdal_module("gdal_ogr.conftest") as conftest, load_gdal_module(
            "gdal_ogr.test_raster_cog_wcs_roundtrip"
        ) as mod, tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            self._verify_imageserver_bounds(conftest, mod, tmp_path)
            self._verify_cog_window_bounds(conftest, mod, tmp_path)

    def _verify_imageserver_bounds(self, conftest, mod, tmp_path: Path) -> None:
        env = {"HONUA_GDAL_GEOSERVICES_SERVICE": "browser_compat"}

        def _run(gt: list[float]) -> list[tuple]:
            collector = RecordingCollector()
            info = _geotiff_info([64, 64], gt, 180.0)

            def _ogr_run(args: list[str], timeout: float = 30.0):
                stdout = json.dumps(info) if args[0] == "gdalinfo" else ""
                return conftest.OgrResult(args, 0, stdout, "")

            with mock.patch.dict(os.environ, env), mock.patch.object(
                mod, "_imageserver_available", lambda _b, _s: True
            ), mock.patch.object(mod, "_download_geotiff", lambda _url, dest: dest):
                mod.test_imageserver_export_geotiff_via_gdalinfo(_fake_request(collector), _ogr_run, tmp_path)
            return collector.records

        with self.assertRaises(AssertionError):
            _run([-122.50, 0.15 / 64, 0.0, 37.84, 0.0, -0.14 / 64])
        self.assertEqual(len(_run([-122.45, 0.07 / 64, 0.0, 37.80, 0.0, -0.07 / 64])), 1)

    def _verify_cog_window_bounds(self, conftest, mod, tmp_path: Path) -> None:
        full_info = _geotiff_info([64, 64], [-122.5, 0.15 / 64, 0.0, 37.84, 0.0, -0.14 / 64], 128.0)

        def _run(window_gt: list[float]) -> list[tuple]:
            collector = RecordingCollector()
            window_info = _geotiff_info([32, 32], window_gt, 128.0)
            infos = [full_info, window_info]

            def _ogr_run(args: list[str], timeout: float = 30.0):
                stdout = json.dumps(infos.pop(0)) if args[0] == "gdalinfo" else ""
                return conftest.OgrResult(args, 0, stdout, "")

            with mock.patch.object(mod, "http_status", lambda _u, method="GET": 200):
                mod.test_published_cog_vsicurl_roundtrip(_fake_request(collector), _ogr_run, tmp_path)
            return collector.records

        with self.assertRaises(AssertionError):
            _run([-122.5, 0.15 / 32, 0.0, 37.84, 0.0, -0.14 / 32])
        self.assertEqual(len(_run([-122.5, 0.15 / 64, 0.0, 37.84, 0.0, -0.14 / 64])), 1)


if __name__ == "__main__":
    unittest.main()
