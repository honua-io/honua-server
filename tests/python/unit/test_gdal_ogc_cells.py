"""Regression tests for GDAL OGC bounded-roster cells (WFS and WCS).

Run: python3 -m unittest discover -s tests/python/unit -p test_gdal_ogc_cells.py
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
from dataclasses import dataclass
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
ROSTER = REPO / "certification" / "bounded-roster"
LIB = ROSTER / "lib"
LANES_GDAL = ROSTER / "lanes" / "gdal"
REQUIREMENTS = REPO / "certification" / "client-protocol-requirements.v1.json"


@dataclass
class _OgcStubConfig:
    open_ex: object
    open_failure: object
    wcs_open: object
    fetched_urls: list[str]
    http_probe: object = None


class _FakeGeometry:
    def __init__(self, point: tuple[float, float]) -> None:
        self._point = point

    def GetX(self) -> float:
        return self._point[0]

    def GetY(self) -> float:
        return self._point[1]


class _FakeFeature:
    def __init__(self, row: tuple[int, str, str, tuple[float, float] | None]) -> None:
        fid, name, status, point = row
        self._fid = fid
        self._fields = {"name": name, "status": status}
        self._geometry = None if point is None else _FakeGeometry(point)

    def GetFID(self) -> int:
        return self._fid

    def GetField(self, name: str):
        return self._fields[name]

    def GetGeometryRef(self):
        return self._geometry


class _FakeFieldDefn:
    def __init__(self, name: str, type_name: str) -> None:
        self._name = name
        self._type_name = type_name

    def GetName(self) -> str:
        return self._name

    def GetTypeName(self) -> str:
        return self._type_name


class _FakeLayerDefn:
    def __init__(self) -> None:
        self._fields = [_FakeFieldDefn("name", "String"), _FakeFieldDefn("count", "Integer")]

    def GetFieldCount(self) -> int:
        return len(self._fields)

    def GetFieldDefn(self, index: int) -> _FakeFieldDefn:
        return self._fields[index]


class _FakeSRS:
    def __init__(self, code: str = "4326") -> None:
        self._code = code

    def GetAuthorityCode(self, _key) -> str:
        return self._code


class _FakeVectorLayer:
    def __init__(self, name: str, features: list[_FakeFeature]) -> None:
        self._name = name
        self._features = features
        self._bbox: tuple[float, float, float, float] | None = None

    def GetName(self) -> str:
        return self._name

    def ResetReading(self) -> None:
        return None

    def SetSpatialFilterRect(self, *bounds: float) -> None:
        self._bbox = (bounds[0], bounds[1], bounds[2], bounds[3])

    def GetSpatialRef(self) -> _FakeSRS:
        return _FakeSRS("4326")

    def GetExtent(self) -> tuple[float, float, float, float]:
        return (-122.49, -122.37, 37.71, 37.79)

    def GetLayerDefn(self) -> _FakeLayerDefn:
        return _FakeLayerDefn()

    def GetGeomType(self) -> int:
        return 1

    def __iter__(self):
        for feature in self._features:
            if self._bbox is None:
                yield feature
                continue
            geom = feature.GetGeometryRef()
            if geom is None:
                continue
            xmin, ymin, xmax, ymax = self._bbox
            if xmin <= geom.GetX() <= xmax and ymin <= geom.GetY() <= ymax:
                yield feature


class _FakeVectorDataset:
    def __init__(self, layers: list[_FakeVectorLayer]) -> None:
        self._layers = layers

    def GetLayerCount(self) -> int:
        return len(self._layers)

    def GetLayer(self, index: int) -> _FakeVectorLayer:
        return self._layers[index]

    def GetLayerByName(self, name: str) -> _FakeVectorLayer | None:
        for layer in self._layers:
            if layer.GetName() == name:
                return layer
        return None


class _FakeRasterBand:
    DataType = 1

    def ComputeRasterMinMax(self, *_args) -> tuple[float, float]:
        return (180.0, 180.0)

    def ReadRaster(self, *_args) -> bytes:
        return bytes([180] * 16)


class _FakeRasterDataset:
    RasterXSize = 64
    RasterYSize = 64

    def GetRasterBand(self, _index: int) -> _FakeRasterBand:
        return _FakeRasterBand()

    def GetGeoTransform(self) -> tuple[float, ...]:
        return (-122.45, 0.00109375, 0.0, 37.8, 0.0, -0.00109375)

    def GetSpatialRef(self) -> _FakeSRS:
        return _FakeSRS("4326")


def _build_osgeo_stubs(open_ex) -> dict[str, types.ModuleType]:
    osgeo = types.ModuleType("osgeo")
    gdal = types.ModuleType("osgeo.gdal")
    ogr = types.ModuleType("osgeo.ogr")
    osr = types.ModuleType("osgeo.osr")
    gdal.OF_RASTER = 2
    gdal.OF_VECTOR = 4
    gdal.VersionInfo = lambda _flag: "GDAL 3.8.4"
    gdal.OpenEx = open_ex
    gdal.GetDataTypeName = lambda _dtype: "Byte"
    gdal.UseExceptions = lambda: None
    ogr.UseExceptions = lambda: None
    ogr.GeometryTypeToName = lambda _gtype: "Point"
    osgeo.gdal = gdal
    osgeo.ogr = ogr
    osgeo.osr = osr
    return {"osgeo": osgeo, "osgeo.gdal": gdal, "osgeo.ogr": ogr, "osgeo.osr": osr}


def _load_real_http_status_in() -> object:
    spec = importlib.util.spec_from_file_location("gdalkit_real_helper", LIB / "gdalkit.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    try:
        spec.loader.exec_module(module)
        return module.http_status_in
    finally:
        sys.modules.pop(spec.name, None)


def _build_roster_stubs(cfg: _OgcStubConfig, http_status_in) -> dict[str, types.ModuleType]:
    @contextmanager
    def fake_session(_headers=None, **_cfg):
        class _Record:
            def __init__(self) -> None:
                self.fetched = list(cfg.fetched_urls)

            def fetched_path(self, fragment: str) -> list[str]:
                return [item for item in self.fetched if fragment in item]

        yield _Record()

    gdalkit = types.ModuleType("gdalkit")
    gdalkit.session = fake_session
    gdalkit.open_failure = cfg.open_failure
    gdalkit.http_status_in = http_status_in
    gdalkit.wcs_open = cfg.wcs_open

    rosterenv = types.ModuleType("rosterenv")
    rosterenv.WFS_TYPE = "honua:test_layer"
    rosterenv.WFS_PROTECTED_TYPE = "honua:protected_layer"
    rosterenv.EXPIRED_BEARER = {"Authorization": "Bearer expired"}
    rosterenv.WRONG_API_KEY = {"X-API-Key": "wrong"}
    rosterenv.api_key_headers = lambda: {"X-API-Key": "valid"}
    rosterenv.bearer_headers = lambda: {"Authorization": "Bearer valid"}
    rosterenv.url = lambda path: "http://honua:5000" + path
    return {"gdalkit": gdalkit, "rosterenv": rosterenv}


def _load_and_run(cell_fn_name: str, cfg: _OgcStubConfig) -> dict[str, dict]:
    sys.path.insert(0, str(LIB))
    os.environ["ROSTER_REQUIREMENTS"] = str(REQUIREMENTS)
    osgeo_modules = _build_osgeo_stubs(cfg.open_ex)
    saved = {key: sys.modules.get(key) for key in (*osgeo_modules, "gdalkit", "rosterenv")}
    sys.modules.update(osgeo_modules)
    try:
        sys.modules.update(_build_roster_stubs(cfg, _load_real_http_status_in()))
        with tempfile.TemporaryDirectory() as tmp:
            os.environ["ROSTER_OBSERVATIONS"] = tmp
            spec = importlib.util.spec_from_file_location("gdal_ogc_cells_testmod", LANES_GDAL / "gdal_ogc_cells.py")
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            if cfg.http_probe is not None:
                mod._http_probe = cfg.http_probe
            getattr(mod, cell_fn_name)()
            files = list(Path(tmp).glob("*.json"))
            assert len(files) == 1
            obs = json.loads(files[0].read_text(encoding="utf-8"))
            return {check["facet"]: check for check in obs["checks"]}
    finally:
        for key, value in saved.items():
            if value is None:
                sys.modules.pop(key, None)
            else:
                sys.modules[key] = value


def _wfs_fixture_features() -> list[_FakeFeature]:
    rows = [
        (1, "alpha", "active", (-122.49, 37.71)), (2, "beta", "inactive", (-122.475, 37.72)),
        (3, "gamma", "active", (-122.46, 37.73)), (4, "delta", "inactive", (-122.445, 37.74)),
        (5, "epsilon", "active", (-122.43, 37.75)), (6, "zeta", "inactive", (-122.415, 37.76)),
        (7, "eta", "active", (-122.40, 37.77)), (8, "theta", "inactive", (-122.385, 37.78)),
        (9, "iota", "active", (-122.37, 37.79)), (10, "lambda", "inactive", None),
    ]
    return [_FakeFeature(row) for row in rows]


class WfsNegativeFacetTests(unittest.TestCase):
    """WFS negative must issue a real unknown-typename request and require 4xx OWS ExceptionReport."""

    def _run_wfs(self, status: int, body: bytes) -> tuple[dict[str, dict], list[str]]:
        public_layer = _FakeVectorLayer("honua:test_layer", _wfs_fixture_features())
        fetched = [
            "http://honua:5000/wfs?REQUEST=DescribeFeatureType",
            "http://honua:5000/wfs?REQUEST=GetFeature&BBOX=37.715,-122.47,37.745,-122.44",
        ]
        probed_urls: list[str] = []

        def http_probe_fn(target: str, _headers=None):
            probed_urls.append(target)
            return status, {"content-type": "application/xml"}, body

        cfg = _OgcStubConfig(
            open_ex=lambda _conn, *_a, **_kw: _FakeVectorDataset([public_layer]),
            open_failure=lambda *_a, **_kw: None,
            wcs_open=lambda _c: _FakeRasterDataset(),
            fetched_urls=fetched,
            http_probe=http_probe_fn,
        )
        return _load_and_run("wfs_operation", cfg), probed_urls

    def test_rejects_http_200_500_and_non_ows_4xx_for_unknown_typename(self):
        cases = (
            (200, b'<wfs:FeatureCollection numberReturned="0"/>'),
            (200, b'<ows:ExceptionReport><ows:Exception exceptionCode="InvalidParameterValue"/></ows:ExceptionReport>'),
            (500, b'<ows:ExceptionReport><ows:Exception exceptionCode="NoApplicableCode"/></ows:ExceptionReport>'),
            (400, b"bad request without ows report"),
        )
        for status, body in cases:
            with self.subTest(status=status, body=body):
                checks, probed = self._run_wfs(status, body)
                self.assertEqual(checks["negative"]["outcome"], "fail", checks["negative"])
                self.assertTrue(any("REQUEST=GetFeature" in target and "TYPENAMES=honua:no_such_type" in target for target in probed), probed)

    def test_accepts_4xx_ows_exception_report_for_unknown_typename(self):
        report = b'<ows:ExceptionReport><ows:Exception exceptionCode="InvalidParameterValue">Unknown feature type</ows:Exception></ows:ExceptionReport>'
        for status in (400, 404):
            with self.subTest(status=status):
                checks, probed = self._run_wfs(status, report)
                self.assertEqual(checks["negative"]["outcome"], "pass", checks["negative"])
                self.assertTrue(any("REQUEST=GetFeature" in target and "TYPENAMES=honua:no_such_type" in target for target in probed), probed)


class WcsNegativeAndAuthFacetTests(unittest.TestCase):
    """WCS negative rejects 5xx/timeouts; WCS auth rejects 403/5xx on valid credentials."""

    def _run_wcs(self, unknown_response: str | None, valid_cred_response: str | None) -> dict[str, dict]:
        fetched = [
            "http://honua:5000/ogc/wcs/svc-browser-compat-image?REQUEST=GetCoverage&SUBSET=x(-122.45,-122.40)&Format=image/tiff",
        ]
        valid_headers = ({"X-API-Key": "valid"}, {"Authorization": "Bearer valid"})

        def open_failure_fn(conn, headers=None, **_kw):
            if "coverage_999999" in conn:
                return unknown_response
            if "svc-cert-auth-raster-image" in conn:
                return valid_cred_response if headers in valid_headers else "HTTP error code : 401"
            return None

        cfg = _OgcStubConfig(
            open_ex=lambda *_a, **_kw: _FakeRasterDataset(),
            open_failure=open_failure_fn,
            wcs_open=lambda _c: _FakeRasterDataset(),
            fetched_urls=fetched,
        )
        return _load_and_run("wcs_operation", cfg)

    def test_wcs_negative_rejects_500_timeout_and_opened(self):
        for bad_response in (None, "HTTP error code : 500", "HTTP error code : 502", "Operation timed out"):
            with self.subTest(bad_response=bad_response):
                checks = self._run_wcs(bad_response, "No coverages in WCS capabilities")
                self.assertEqual(checks["negative"]["outcome"], "fail", checks["negative"])

    def test_wcs_negative_accepts_400_404_and_ows_exception_report(self):
        for refusal in (
            "HTTP error code : 400",
            "HTTP error code : 404",
            "<ows:ExceptionReport><ows:Exception exceptionCode=\"NoSuchCoverage\"/></ows:ExceptionReport>",
        ):
            with self.subTest(refusal=refusal):
                checks = self._run_wcs(refusal, "No coverages in WCS capabilities")
                self.assertEqual(checks["negative"]["outcome"], "pass", checks["negative"])

    def test_wcs_auth_rejects_403_500_timeout_and_unknown_errors_for_valid_credentials(self):
        bad_outcomes = (
            "HTTP error code : 403",
            "HTTP error code : 500",
            "Operation timed out",
            "Connection reset by peer",
            "Empty reply from server",
            "Malformed Result",
            "open returned None",
        )
        for bad_auth in bad_outcomes:
            with self.subTest(bad_auth=bad_auth):
                checks = self._run_wcs("HTTP error code : 404", bad_auth)
                self.assertEqual(checks["auth"]["outcome"], "fail", checks["auth"])

    def test_wcs_auth_accepts_opened_or_empty_capabilities_for_valid_credentials(self):
        for admitted in (None, "No coverages in WCS capabilities"):
            with self.subTest(admitted=admitted):
                checks = self._run_wcs("HTTP error code : 404", admitted)
                self.assertEqual(checks["auth"]["outcome"], "pass", checks["auth"])


if __name__ == "__main__":
    unittest.main()
