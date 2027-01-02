"""Regression tests for GDAL CNG raster cells.

Run: python3 -m unittest discover -s tests/python/unit -p test_gdal_cng_cells.py
"""
from __future__ import annotations

import importlib.util
import json
import os
import re
import struct
import sys
import tempfile
import types
import unittest
from contextlib import contextmanager
from dataclasses import dataclass, field, replace
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
ROSTER = REPO / "certification" / "bounded-roster"
LIB = ROSTER / "lib"
LANES_GDAL = ROSTER / "lanes" / "gdal"
REQUIREMENTS = REPO / "certification" / "client-protocol-requirements.v1.json"


@dataclass
class FakeBandSpec:
    data: list[int] | list[float]
    nodata: float | None = None
    dtype: str = "Byte"
    block_size: tuple[int, int] = (256, 256)


@dataclass
class FakeDatasetSpec:
    size: tuple[int, int] = (256, 256)
    band: FakeBandSpec = field(default_factory=lambda: FakeBandSpec([40, 48, 56]))
    metadata: dict = field(default_factory=lambda: {"LAYOUT": "COG"})
    srs_code: str | None = "3857"
    geotransform: tuple[float, ...] = (0.0, 1.0, 0.0, 0.0, 0.0, -1.0)


@dataclass
class StubConfig:
    open_fn: object
    probe_fn: object


class FakeSRS:
    def __init__(self, code: str | None = "3857") -> None:
        self._code = code

    def GetAuthorityCode(self, _key) -> str | None:
        return self._code

    def ExportToWkt(self) -> str:
        return f"EPSG:{self._code}"


class FakeBand:
    def __init__(self, spec: FakeBandSpec) -> None:
        self._spec = spec

    def ReadRaster(self, *_args):
        if self._spec.dtype == "Byte":
            return bytes(int(v) & 0xFF for v in self._spec.data)
        return struct.pack(f"<{len(self._spec.data)}f", *[float(v) for v in self._spec.data])

    def GetNoDataValue(self):
        return self._spec.nodata

    def GetBlockSize(self):
        return list(self._spec.block_size)

    def GetMetadata(self, _domain: str = "") -> dict:
        return {}


class FakeDataset:
    def __init__(self, spec: FakeDatasetSpec) -> None:
        self.RasterXSize, self.RasterYSize = spec.size
        self._band = FakeBand(spec.band)
        self._spec = spec

    def GetRasterBand(self, _idx: int) -> FakeBand:
        return self._band

    def GetMetadata(self, _domain: str = "") -> dict:
        return dict(self._spec.metadata)

    def GetSpatialRef(self) -> FakeSRS | None:
        return FakeSRS(self._spec.srs_code)

    def GetGeoTransform(self) -> tuple[float, ...]:
        return self._spec.geotransform


def _build_stub_modules(cfg: StubConfig) -> dict[str, types.ModuleType]:
    osgeo = types.ModuleType("osgeo")
    gdal = types.ModuleType("osgeo.gdal")
    ogr = types.ModuleType("osgeo.ogr")
    gdal.__version__ = "3.13.3"
    gdal.OF_RASTER = 2
    gdal.OF_VECTOR = 4
    gdal.VersionInfo = lambda _flag: "GDAL 3.13.3"
    gdal.Open = cfg.open_fn
    gdal.OpenEx = cfg.open_fn
    gdal.VSIStatL = lambda _path: types.SimpleNamespace(size=4096)
    gdal.UseExceptions = lambda: None
    ogr.UseExceptions = lambda: None
    osgeo.gdal = gdal
    osgeo.ogr = ogr

    gdalkit = types.ModuleType("gdalkit")
    gdalkit.session = _fake_session
    gdalkit.open_failure = lambda conn, headers=None, **_kw: _fake_open_failure(cfg.open_fn, conn, headers)
    gdalkit.http_status_in = _fake_http_status_in

    rosterenv = types.ModuleType("rosterenv")
    rosterenv.EXPIRED_BEARER = {"Authorization": "Bearer expired"}
    rosterenv.WRONG_API_KEY = {"X-API-Key": "wrong"}
    rosterenv.api_key_headers = lambda: {"X-API-Key": "valid"}
    rosterenv.bearer_headers = lambda: {"Authorization": "Bearer valid"}
    rosterenv.url = lambda path: "http://honua:5000" + path
    return {"osgeo": osgeo, "osgeo.gdal": gdal, "osgeo.ogr": ogr, "gdalkit": gdalkit, "rosterenv": rosterenv}


_ACTIVE_HEADERS = None


@contextmanager
def _fake_session(headers=None, **_cfg):
    global _ACTIVE_HEADERS
    previous = _ACTIVE_HEADERS
    _ACTIVE_HEADERS = headers
    try:
        yield types.SimpleNamespace(fetched=["http://honua:5000/test"], errors=[])
    finally:
        _ACTIVE_HEADERS = previous


def _fake_open_failure(open_fn, connection: str, headers=None) -> str | None:
    try:
        ds = open_fn(connection, headers=headers)
    except RuntimeError as exc:
        return str(exc)
    return None if ds is not None else "open returned None"


def _fake_http_status_in(message: str | None) -> int | None:
    match = re.search(r"HTTP error code\s*:\s*(\d{3})", message or "")
    return int(match.group(1)) if match else None


def _load_gdal_cng(cfg: StubConfig):
    sys.path.insert(0, str(LIB))
    os.environ["ROSTER_REQUIREMENTS"] = str(REQUIREMENTS)
    modules = _build_stub_modules(cfg)
    saved = {k: sys.modules.get(k) for k in modules}
    sys.modules.update(modules)
    try:
        spec = importlib.util.spec_from_file_location("gdal_cng_cells_testmod", LANES_GDAL / "gdal_cng_cells.py")
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
        mod._http_probe = cfg.probe_fn
        return mod
    finally:
        for k, v in saved.items():
            if v is None:
                sys.modules.pop(k, None)
            else:
                sys.modules[k] = v


def _run_cell(cfg: StubConfig, cell_fn_name: str) -> dict[str, dict]:
    with tempfile.TemporaryDirectory() as tmp:
        os.environ["ROSTER_OBSERVATIONS"] = tmp
        mod = _load_gdal_cng(cfg)
        getattr(mod, cell_fn_name)()
        files = list(Path(tmp).glob("*.json"))
        assert len(files) == 1
        obs = json.loads(files[0].read_text(encoding="utf-8"))
        return {c["facet"]: c for c in obs["checks"]}


class CogServingFacetTests(unittest.TestCase):
    """cog_serving() must fail on bad pixels, 500 auth/negative, missing Range/206, and bad media types."""

    def test_rejects_bad_pixels_500_auth_500_negative_non206_range_and_bad_media(self):
        def open_fn(path, *_a, **_kw):
            if "roster_cog_protected" in path or "/14/1/1" in path:
                raise RuntimeError("HTTP error code : 500")
            return FakeDataset(FakeDatasetSpec(band=FakeBandSpec([41, 42, 43])))

        def probe_fn(_target, _headers=None):
            return 200, {"content-type": "application/octet-stream"}, b"bad"

        checks = _run_cell(StubConfig(open_fn, probe_fn), "cog_serving")
        for facet in ("positive", "auth", "negative", "range-efficiency", "media-schema"):
            self.assertEqual(checks[facet]["outcome"], "fail", checks[facet])

    def test_accepts_valid_fixture_pixels_401_auth_404_negative_206_range_and_media_types(self):
        valid_headers = ({"X-API-Key": "valid"}, {"Authorization": "Bearer valid"})

        def open_fn(path, *_a, headers=None, **_kw):
            effective = headers if headers is not None else _ACTIVE_HEADERS
            if "roster_cog_protected" in path and effective not in valid_headers:
                raise RuntimeError("`/vsicurl?use_head=no&url=...' not recognized as being in a supported file format.")
            if "/14/1/1" in path:
                raise RuntimeError("HTTP error code : 404")
            return FakeDataset(FakeDatasetSpec(band=FakeBandSpec([40, 48, 56])))

        def probe_fn(target, headers=None):
            if "roster_cog_protected" in target:
                code = 498 if headers else 499
                return 200, {"content-type": "application/json"}, json.dumps({"error": {"code": code}}).encode()
            if headers and "Range" in headers:
                return 206, {"content-type": "image/tiff", "content-range": "bytes 0-15/4096"}, b"II*\x00" + b"0" * 12
            if "format=png" in target:
                return 200, {"content-type": "image/png"}, b"\x89PNG\r\n\x1a\n" + b"0" * 16
            if "format=tiff" in target:
                return 200, {"content-type": "image/tiff"}, b"II*\x00" + b"0" * 16
            return 200, {"content-type": "image/tiff; profile=cloud-optimized"}, b"II*\x00" + b"0" * 16

        checks = _run_cell(StubConfig(open_fn, probe_fn), "cog_serving")
        for facet in ("positive", "negative", "auth", "metadata", "range-efficiency", "crs-axis", "media-schema"):
            self.assertEqual(checks[facet]["outcome"], "pass", f"{facet}: {checks[facet]}")


class MultidimFacetTests(unittest.TestCase):
    """multidim() must assert (4,4), north-up fixture pixels/fill, CRS/axes, media type, and valid-cred auth."""

    def test_rejects_wrong_dimensions_pixels_crs_metadata_media_and_missing_valid_auth(self):
        def open_fn(path, *_a, **_kw):
            if "999999" in path:
                raise RuntimeError("HTTP error code : 404")
            if "5201" in path:
                raise RuntimeError("HTTP error code : 401")
            return FakeDataset(FakeDatasetSpec(
                size=(2, 2),
                band=FakeBandSpec([1.0, 2.0, 3.0, 4.0], nodata=0.0, dtype="Float32"),
                metadata={},
                srs_code="3857",
            ))

        def probe_fn(_target, _headers=None):
            return 200, {"content-type": "text/plain"}, b"not-tiff"

        checks = _run_cell(StubConfig(open_fn, probe_fn), "multidim")
        for facet in ("positive", "auth", "metadata", "boundary", "crs-axis", "media-schema"):
            self.assertEqual(checks[facet]["outcome"], "fail", f"{facet}: {checks[facet]}")
        self.assertIn("not exercisable", checks["boundary"]["detail"])

    def test_accepts_valid_4x4_north_up_fixture_and_valid_auth(self):
        expected_north_up = [
            22.0, 23.0, 24.0, 25.0,
            18.0, 19.0, 20.0, 21.0,
            14.0, 15.0, 16.0, 17.0,
            -9999.0, 11.0, 12.0, 13.0,
        ]
        valid_spec = FakeDatasetSpec(
            size=(4, 4),
            band=FakeBandSpec(expected_north_up, nodata=-9999.0, dtype="Float32"),
            metadata={"TITLE": "Roster Zarr"},
            srs_code="4326",
            geotransform=(-122.50, 0.05, 0.0, 37.85, 0.0, -0.05),
        )

        def open_fn(path, *_a, headers=None, **_kw):
            if "999999" in path:
                raise RuntimeError("HTTP error code : 404")
            if "5201" in path and headers not in ({"X-API-Key": "valid"}, {"Authorization": "Bearer valid"}):
                raise RuntimeError("HTTP error code : 401")
            if "subset%3D" in path or "subset=" in path:
                return FakeDataset(replace(
                    valid_spec,
                    size=(2, 2),
                    band=FakeBandSpec([14.0, 15.0, -9999.0, 11.0], nodata=-9999.0, dtype="Float32"),
                ))
            if path.startswith("OGCAPI:"):
                return FakeDataset(replace(valid_spec, band=replace(valid_spec.band, nodata=None)))
            return FakeDataset(valid_spec)

        def probe_fn(target, _headers=None):
            if not target.endswith("?f=geotiff"):
                return 200, {"content-type": "application/prs.coverage+json"}, b"{}"
            return 200, {"content-type": "image/tiff"}, b"II*\x00" + b"0" * 16

        checks = _run_cell(StubConfig(open_fn, probe_fn), "multidim")
        for facet in ("positive", "negative", "auth", "metadata", "boundary", "crs-axis", "media-schema"):
            self.assertEqual(checks[facet]["outcome"], "pass", f"{facet}: {checks[facet]}")

    def test_multidim_boundary_requires_subset_request_and_rejects_unsubsetted_grid(self):
        expected_north_up = [
            22.0, 23.0, 24.0, 25.0,
            18.0, 19.0, 20.0, 21.0,
            14.0, 15.0, 16.0, 17.0,
            -9999.0, 11.0, 12.0, 13.0,
        ]
        valid_spec = FakeDatasetSpec(
            size=(4, 4),
            band=FakeBandSpec(expected_north_up, nodata=-9999.0, dtype="Float32"),
            metadata={"TITLE": "Roster Zarr"},
            srs_code="4326",
            geotransform=(-122.50, 0.05, 0.0, 37.85, 0.0, -0.05),
        )
        opened_paths: list[str] = []

        def open_fn(path, *_a, headers=None, **_kw):
            opened_paths.append(path)
            if "999999" in path:
                raise RuntimeError("HTTP error code : 404")
            if "5201" in path and headers not in ({"X-API-Key": "valid"}, {"Authorization": "Bearer valid"}):
                raise RuntimeError("HTTP error code : 401")
            return FakeDataset(valid_spec)

        def probe_fn(_target, _headers=None):
            return 200, {"content-type": "image/tiff"}, b"II*\x00" + b"0" * 16

        checks = _run_cell(StubConfig(open_fn, probe_fn), "multidim")
        self.assertTrue(
            any("subset%3D" in path or "subset=" in path for path in opened_paths),
            f"expected an edge subset request, got paths={opened_paths}",
        )
        self.assertEqual(checks["boundary"]["outcome"], "fail", checks["boundary"])


if __name__ == "__main__":
    unittest.main()
