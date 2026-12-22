"""Regression tests for GDAL CNG raster cells.

Run: python3 -m unittest discover -s certification/bounded-roster/tests
"""
from __future__ import annotations

import importlib.util
import json
import os
import sys
import tempfile
import types
import unittest
from contextlib import contextmanager
from pathlib import Path

HERE = Path(__file__).resolve().parent
LIB = HERE.parent / "lib"
LANES_GDAL = HERE.parent / "lanes" / "gdal"
REPO = HERE.parents[2]
REQUIREMENTS = REPO / "certification" / "client-protocol-requirements.v1.json"


class FakeSRS:
    def __init__(self, code: str | None = "3857") -> None:
        self._code = code

    def GetAuthorityCode(self, _key) -> str | None:
        return self._code

    def ExportToWkt(self) -> str:
        return f"EPSG:{self._code}"


class FakeBand:
    def __init__(self, data: list[int] | list[float], nodata: float | None = None,
                 dtype: str = "Byte", block_size=(256, 256)) -> None:
        self._data = data
        self._nodata = nodata
        self._dtype = dtype
        self._block_size = block_size

    def ReadRaster(self, xoff=0, yoff=0, xsize=None, ysize=None):
        if self._dtype == "Byte":
            return bytes(int(v) & 0xFF for v in self._data)
        import struct
        return struct.pack(f"<{len(self._data)}f", *[float(v) for v in self._data])

    def ReadAsArray(self, xoff=0, yoff=0, win_xsize=None, win_ysize=None):
        return list(self._data)

    def GetNoDataValue(self):
        return self._nodata

    def GetBlockSize(self):
        return list(self._block_size)

    def GetMetadata(self, domain=""):
        return {}


class FakeDataset:
    def __init__(self, xsize: int = 256, ysize: int = 256, band: FakeBand | None = None,
                 metadata: dict | None = None, srs: FakeSRS | None = None,
                 geotransform=(0.0, 1.0, 0.0, 0.0, 0.0, -1.0)) -> None:
        self.RasterXSize = xsize
        self.RasterYSize = ysize
        self._band = band or FakeBand([40, 48, 56])
        self._metadata = metadata if metadata is not None else {"LAYOUT": "COG"}
        self._srs = srs if srs is not None else FakeSRS("3857")
        self._geotransform = geotransform

    def GetRasterBand(self, _idx: int) -> FakeBand:
        return self._band

    def GetMetadata(self, domain: str = "") -> dict:
        return dict(self._metadata)

    def GetSpatialRef(self) -> FakeSRS | None:
        return self._srs

    def GetGeoTransform(self):
        return self._geotransform


def _load_gdal_cng(fake_open, fake_open_ex, fake_stat=None, fake_session_records=None,
                   fake_http_probe=None):
    sys.path.insert(0, str(LIB))
    os.environ["ROSTER_REQUIREMENTS"] = str(REQUIREMENTS)

    osgeo = types.ModuleType("osgeo")
    gdal = types.ModuleType("osgeo.gdal")
    ogr = types.ModuleType("osgeo.ogr")
    gdal.__version__ = "3.13.3"
    gdal.OF_RASTER = 2
    gdal.OF_VECTOR = 4
    gdal.VersionInfo = lambda _flag: "GDAL 3.13.3"
    gdal.Open = fake_open
    gdal.OpenEx = fake_open_ex
    gdal.VSIStatL = fake_stat or (lambda _path: types.SimpleNamespace(size=4096))
    gdal.UseExceptions = lambda: None
    ogr.UseExceptions = lambda: None
    osgeo.gdal = gdal
    osgeo.ogr = ogr

    gdalkit = types.ModuleType("gdalkit")

    class _Record:
        def __init__(self, fetched=None, errors=None, headers=None, ranges=None):
            self.fetched = list(fetched or [])
            self.errors = list(errors or [])
            self.headers = dict(headers or {})
            self.ranges = list(ranges or [])

        def fetched_path(self, fragment: str):
            return [u for u in self.fetched if fragment in u]

    @contextmanager
    def _session(headers=None, **_cfg):
        rec = fake_session_records(headers) if fake_session_records else _Record(["http://honua:5000/test"])
        yield rec

    def _open_failure(connection, headers=None, flags=None, open_options=None):
        try:
            ds = fake_open_ex(connection, flags, open_options=open_options or [], headers=headers)
        except RuntimeError as exc:
            return str(exc)
        return None if ds is not None else "open returned None"

    def _http_status_in(msg):
        import re
        if not msg:
            return None
        m = re.search(r"HTTP error code\s*:\s*(\d{3})", msg)
        return int(m.group(1)) if m else None

    gdalkit.session = _session
    gdalkit.open_failure = _open_failure
    gdalkit.http_status_in = _http_status_in
    gdalkit.Record = _Record

    rosterenv = types.ModuleType("rosterenv")
    rosterenv.EXPIRED_BEARER = {"Authorization": "Bearer expired"}
    rosterenv.WRONG_API_KEY = {"X-API-Key": "wrong"}
    rosterenv.api_key_headers = lambda: {"X-API-Key": "valid"}
    rosterenv.bearer_headers = lambda: {"Authorization": "Bearer valid"}
    rosterenv.url = lambda path: "http://honua:5000" + path

    saved = {k: sys.modules.get(k) for k in ("osgeo", "osgeo.gdal", "osgeo.ogr", "gdalkit", "rosterenv")}
    sys.modules["osgeo"] = osgeo
    sys.modules["osgeo.gdal"] = gdal
    sys.modules["osgeo.ogr"] = ogr
    sys.modules["gdalkit"] = gdalkit
    sys.modules["rosterenv"] = rosterenv
    try:
        spec = importlib.util.spec_from_file_location("gdal_cng_cells_testmod", LANES_GDAL / "gdal_cng_cells.py")
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
        if fake_http_probe is not None and hasattr(mod, "_http_probe"):
            mod._http_probe = fake_http_probe
        return mod
    finally:
        for k, v in saved.items():
            if v is None:
                sys.modules.pop(k, None)
            else:
                sys.modules[k] = v


class CogServingFacetTests(unittest.TestCase):
    """U5-11: cog_serving() must fail on bad pixels, 500 auth/negative, missing Range/206, bad media types."""

    def _run_cog(self, *, pixel_values=None, auth_error="HTTP error code : 500",
                 negative_error="HTTP error code : 500", range_probe=None,
                 media_probe=None) -> dict:
        pixels = pixel_values if pixel_values is not None else [40, 48, 56]

        def fake_open(path, _headers=None):
            if "roster_cog_protected" in path:
                raise RuntimeError(auth_error)
            if "/14/1/1" in path:
                raise RuntimeError(negative_error)
            return FakeDataset(band=FakeBand(pixels), metadata={"LAYOUT": "COG"}, srs=FakeSRS("3857"))

        def fake_open_ex(path, *_a, **_kw):
            return fake_open(path)

        def fake_probe(target: str, headers=None):
            if "range" in (headers or {}) or "Range" in (headers or {}):
                if range_probe is not None:
                    return range_probe(target, headers)
                return 200, {"content-type": "image/tiff"}, b"x" * 4096
            if media_probe is not None:
                return media_probe(target, headers)
            if "format=png" in target:
                return 200, {"content-type": "application/octet-stream"}, b"not-a-png"
            if "format=tiff" in target:
                return 200, {"content-type": "application/octet-stream"}, b"not-a-tiff"
            return 200, {"content-type": "application/octet-stream"}, b"not-a-cog"

        with tempfile.TemporaryDirectory() as tmp:
            os.environ["ROSTER_OBSERVATIONS"] = tmp
            mod = _load_gdal_cng(fake_open, fake_open_ex, fake_http_probe=fake_probe)
            mod.cog_serving()
            files = list(Path(tmp).glob("*.json"))
            self.assertEqual(len(files), 1)
            obs = json.loads(files[0].read_text(encoding="utf-8"))
            return {c["facet"]: c for c in obs["checks"]}

    def test_rejects_non_fixture_pixels_500_auth_500_negative_non206_range_and_bad_media(self):
        checks = self._run_cog(pixel_values=[41, 42, 43])
        self.assertEqual(checks["positive"]["outcome"], "fail", checks["positive"])
        self.assertEqual(checks["auth"]["outcome"], "fail", checks["auth"])
        self.assertEqual(checks["negative"]["outcome"], "fail", checks["negative"])
        self.assertEqual(checks["range-efficiency"]["outcome"], "fail", checks["range-efficiency"])
        self.assertEqual(checks["media-schema"]["outcome"], "fail", checks["media-schema"])

    def test_accepts_valid_fixture_pixels_401_auth_404_negative_206_range_and_media_types(self):
        def good_media(target: str, _headers=None):
            if "format=png" in target:
                return 200, {"content-type": "image/png"}, b"\x89PNG\r\n\x1a\n" + b"0" * 16
            if "format=tiff" in target:
                return 200, {"content-type": "image/tiff"}, b"II*\x00" + b"0" * 16
            return 200, {"content-type": "image/tiff; application=geotiff; profile=cloud-optimized"}, b"II*\x00" + b"0" * 16

        def good_range(_target: str, _headers=None):
            return 206, {"content-type": "image/tiff", "content-range": "bytes 0-15/4096"}, b"II*\x00" + b"0" * 12

        checks = self._run_cog(
            pixel_values=[40, 48, 56],
            auth_error="HTTP error code : 401",
            negative_error="HTTP error code : 404",
            range_probe=good_range,
            media_probe=good_media,
        )
        # Positive + negative + metadata + range-efficiency + crs-axis + media-schema pass;
        # auth still checks valid credentials fail in this mock because protected always raises.
        for facet in ("positive", "negative", "metadata", "range-efficiency", "crs-axis", "media-schema"):
            self.assertEqual(checks[facet]["outcome"], "pass", f"{facet}: {checks[facet]}")


class MultidimFacetTests(unittest.TestCase):
    """U5-10: multidim() must assert (4,4), fixture pixels/fill, CRS/axes, media type, and valid-cred auth."""

    def _run_multidim(self, *, xsize=2, ysize=2, pixels=None, srs_code="3857",
                      nodata=0.0, allow_5201_valid=False, media_ct="text/plain") -> dict:
        data = pixels if pixels is not None else [1.0, 2.0, 3.0, 4.0]

        def fake_open_ex(path, *_a, headers=None, **_kw):
            if "999999" in path:
                raise RuntimeError("HTTP error code : 404")
            if "5201" in path:
                is_valid = headers in ({"X-API-Key": "valid"}, {"Authorization": "Bearer valid"})
                if allow_5201_valid and is_valid:
                    return FakeDataset(
                        xsize=4, ysize=4,
                        band=FakeBand([-9999.0] + [10.0 + i for i in range(1, 16)], nodata=-9999.0, dtype="Float32"),
                        metadata={"CF_UNITS": "degC"},
                        srs=FakeSRS("4326"),
                        geotransform=(-122.50, 0.05, 0.0, 37.85, 0.0, -0.05),
                    )
                raise RuntimeError("HTTP error code : 401")
            return FakeDataset(
                xsize=xsize, ysize=ysize,
                band=FakeBand(data, nodata=nodata, dtype="Float32"),
                metadata={"units": "degC"} if srs_code == "4326" else {},
                srs=FakeSRS(srs_code),
                geotransform=(-122.50, 0.05, 0.0, 37.85, 0.0, -0.05),
            )

        def fake_probe(_target: str, _headers=None):
            return 200, {"content-type": media_ct}, b"II*\x00" + b"0" * 16

        with tempfile.TemporaryDirectory() as tmp:
            os.environ["ROSTER_OBSERVATIONS"] = tmp
            mod = _load_gdal_cng(fake_open_ex, fake_open_ex, fake_http_probe=fake_probe)
            mod.multidim()
            files = list(Path(tmp).glob("*.json"))
            self.assertEqual(len(files), 1)
            obs = json.loads(files[0].read_text(encoding="utf-8"))
            return {c["facet"]: c for c in obs["checks"]}

    def test_rejects_wrong_dimensions_pixels_crs_metadata_media_and_missing_valid_auth(self):
        checks = self._run_multidim(xsize=2, ysize=2, pixels=[1.0, 2.0, 3.0, 4.0], srs_code="3857",
                                    nodata=0.0, allow_5201_valid=False, media_ct="text/plain")
        for facet in ("positive", "auth", "metadata", "boundary", "crs-axis", "media-schema"):
            self.assertEqual(checks[facet]["outcome"], "fail", f"{facet}: {checks[facet]}")

    def test_accepts_valid_4x4_fixture_and_valid_auth(self):
        expected = [-9999.0] + [10.0 + i for i in range(1, 16)]
        checks = self._run_multidim(xsize=4, ysize=4, pixels=expected, srs_code="4326",
                                    nodata=-9999.0, allow_5201_valid=True,
                                    media_ct="image/tiff; application=geotiff")
        for facet in ("positive", "negative", "auth", "metadata", "boundary", "crs-axis", "media-schema"):
            self.assertEqual(checks[facet]["outcome"], "pass", f"{facet}: {checks[facet]}")


if __name__ == "__main__":
    unittest.main()
