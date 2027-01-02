from __future__ import annotations

import json
import subprocess
import sys
import types
import unittest
import unittest.mock
from argparse import Namespace
from pathlib import Path

from cog_metadata import gdal_cog_metadata, rio_cogeo_metadata

GDALINFO_OUTPUT = Path(__file__).parent / "fixtures" / "gdalinfo-3.8.4-honua-cog.json"
EXPECTED_BOUNDS = (-20037508.342789244, 0.0, 0.0, 20037508.342789244)
DEFAULT_WKT2 = (
    'PROJCRS["WGS 84 / Pseudo-Mercator",'
    'BASEGEOGCRS["WGS 84",DATUM["World Geodetic System 1984",ID["EPSG",6326]],ID["EPSG",4326]],'
    'ID["EPSG",3857]]'
)


class FakeCrs:
    def __init__(self, value: str):
        self._value = value

    def to_string(self) -> str:
        return self._value


class FakeTileGrid:
    shape = (256, 256)
    _samples = {(0, 0): 0.0, (0, 255): 255.0, (255, 0): 130560.0, (255, 255): 130815.0, (3, 7): -9999.0}

    def __getitem__(self, key):
        return self._samples[key]

    def __ne__(self, other):
        return []


class FakeCogDataset:
    driver = "GTiff"
    crs = FakeCrs("EPSG:3857")
    count = 1
    width = 256
    height = 256
    nodata = -9999.0
    bounds = Namespace(left=EXPECTED_BOUNDS[0], bottom=EXPECTED_BOUNDS[1], right=EXPECTED_BOUNDS[2], top=EXPECTED_BOUNDS[3])

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False

    def read(self, _band):
        return FakeTileGrid()

    def overviews(self, _band):
        return []


def gdal_cog_info(**overrides):
    """What `gdalinfo -json` of GDAL 3.8.4 prints for the COG that Honua writes."""
    return json.loads(GDALINFO_OUTPUT.read_text(encoding="utf-8")) | overrides


def rio_cogeo_info(**overrides):
    defaults = {
        "crs": "EPSG:3857", "width": 256, "height": 256, "bands": 1, "nodata": -9999.0,
        "bounds": EXPECTED_BOUNDS, "ifd_count": 1,
    }
    defaults.update(overrides)
    return Namespace(
        COG=True,
        COG_errors=None,
        Profile=Namespace(Width=defaults["width"], Height=defaults["height"], Bands=defaults["bands"], Nodata=defaults["nodata"]),
        GEO=Namespace(CRS=defaults["crs"], BoundingBox=defaults["bounds"]),
        IFD=[Namespace(Level=level) for level in range(defaults["ifd_count"])],
    )


def run_validate_cog(module, run_args, gdal_or_spec):
    if isinstance(gdal_or_spec, str):
        gdal_stdout, cog_info_result = gdal_or_spec, None
    else:
        gdal_stdout, cog_info_result = gdal_or_spec
    run_args.consumer_evidence = {
        "cog": {"observed_transfer": {"requests": 8, "range_requests": 8, "full_object_downloads": 0, "transferred_bytes": 82_420}},
    }
    numpy_mod, rasterio_mod = types.ModuleType("numpy"), types.ModuleType("rasterio")
    numpy_mod.count_nonzero = lambda diff: len(diff)
    rasterio_mod.open = lambda _path: FakeCogDataset()
    rio_cogeo_mod = types.ModuleType("rio_cogeo.cogeo")
    rio_cogeo_mod.cog_validate = lambda _path, strict=True: (True, [], [])
    rio_cogeo_mod.cog_info = lambda _path, strict=True: rio_cogeo_info() if cog_info_result is None else cog_info_result
    stubs = {
        "numpy": numpy_mod, "rasterio": rasterio_mod,
        "rio_cogeo": types.ModuleType("rio_cogeo"), "rio_cogeo.cogeo": rio_cogeo_mod,
    }

    def fake_run(*command):
        stdout = gdal_stdout if "-json" in command else "GDAL 3.8.4, released 2024/02/08"
        return subprocess.CompletedProcess(command, 0, stdout, "")

    with unittest.mock.patch.dict(sys.modules, stubs), \
            unittest.mock.patch.object(module, "_expected_transcoded_tile", return_value=FakeTileGrid()), \
            unittest.mock.patch.object(module, "_run", fake_run):
        rows = module.validate_cog(Path("honua.cog.tif"), run_args)
    return rows, module._normalize_observations(rows, run_args)


class CogMetadataExtractorTests(unittest.TestCase):
    def test_gdal_bounds_keep_the_precision_of_the_file(self):
        info = gdal_cog_info()
        self.assertEqual([-20037508.343, 20037508.343], info["cornerCoordinates"]["upperLeft"])
        self.assertEqual(list(EXPECTED_BOUNDS), gdal_cog_metadata(info)["bounds"])

    def test_gdal_bounds_include_every_corner_of_a_rotated_raster(self):
        info = gdal_cog_info(size=[10, 20], geoTransform=[100.0, 1.0, 2.0, 50.0, 3.0, -1.0])
        self.assertEqual([100.0, 30.0, 150.0, 80.0], gdal_cog_metadata(info)["bounds"])

    def test_gdal_bounds_are_missing_without_a_geotransform(self):
        info = gdal_cog_info()
        del info["geoTransform"]
        self.assertNotIn("bounds", gdal_cog_metadata(info))

    def test_gdal_cog_metadata_parses_crs_variants_and_rejects_invalid_payloads(self):
        self.assertEqual("EPSG:3857", gdal_cog_metadata(gdal_cog_info())["crs"])
        wkt1 = 'PROJCS["WGS 84",GEOGCS["WGS 84",AUTHORITY["EPSG","4326"]],AUTHORITY["EPSG","3857"]]'
        self.assertEqual("EPSG:3857", gdal_cog_metadata(gdal_cog_info(coordinateSystem={"wkt": wkt1}))["crs"])
        self.assertEqual("EPSG:3857", gdal_cog_metadata(gdal_cog_info(coordinateSystem={}, stac={"proj:epsg": 3857}))["crs"])
        projjson = {"id": {"authority": "EPSG", "code": 3857}}
        self.assertEqual("EPSG:3857", gdal_cog_metadata(gdal_cog_info(coordinateSystem={"projjson": projjson}))["crs"])
        for bad in ([], {"driverShortName": "PNG", "bands": [{}]}, {"driverShortName": "GTiff", "bands": []}):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    gdal_cog_metadata(bad)

    def test_rio_cogeo_metadata_accepts_model_and_dict_shapes(self):
        model_observed = rio_cogeo_metadata(rio_cogeo_info(crs=DEFAULT_WKT2))
        self.assertEqual("EPSG:3857", model_observed["crs"])
        self.assertEqual([256, 256], model_observed["dimensions"])
        self.assertEqual(0, model_observed["overview_count"])
        dict_observed = rio_cogeo_metadata({
            "Profile": {"Width": 256, "Height": 256, "Bands": 1, "NoData": -9999.0},
            "GEO": {"CRS": "EPSG:3857", "BoundingBox": list(EXPECTED_BOUNDS)},
            "IFD": [{"Level": 0}, {"Level": 1}],
        })
        self.assertEqual(1, dict_observed["overview_count"])
        self.assertEqual(-9999.0, dict_observed["nodata"])


if __name__ == "__main__":
    unittest.main()
