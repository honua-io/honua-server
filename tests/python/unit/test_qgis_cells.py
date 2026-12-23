"""Temporary header file cleanup tests for the QGIS lane."""
import contextlib
import importlib
import os
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock


class _FakeCheck:
    detail = ""

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return True


class _FakeCell:
    primary_request_url = ""

    def check(self, *_args):
        return _FakeCheck()

    def write(self):
        pass


class _FakeError:
    def summary(self):
        return ""


class _FakeRecorder:
    gdal_fetched = []


def _make_layer_class():
    class _FakeLayer:
        def __init__(self, *_args):
            pass

        def isValid(self):
            return False

        def error(self):
            return _FakeError()

    return _FakeLayer


def _make_failing_layer_class(gdal_state: dict):
    class _FailingLayer:
        def __init__(self, *_args):
            if gdal_state.get("GDAL_HTTP_HEADER_FILE"):
                raise RuntimeError("boom")

        def isValid(self):
            return False

        def error(self):
            return _FakeError()

    return _FailingLayer


def _fake_qgis_modules(layer_cls) -> dict[str, types.ModuleType]:
    qgis_mod = types.ModuleType("qgis")
    qgis_core = types.ModuleType("qgis.core")
    for name in (
        "QgsFeature", "QgsFeatureRequest", "QgsGeometry", "QgsPointXY",
        "QgsRaster", "QgsRectangle", "QgsVectorLayer", "QgsVectorTileLayer", "QgsWkbTypes",
    ):
        setattr(qgis_core, name, lambda *_args, **_kwargs: None)
    qgis_core.Qgis = types.SimpleNamespace(version=lambda: "3.44.13")
    qgis_core.QgsRasterLayer = layer_cls
    qgis_pyqt = types.ModuleType("qgis.PyQt")
    qgis_qtcore = types.ModuleType("qgis.PyQt.QtCore")
    qgis_qtcore.QVariant = object
    return {
        "qgis": qgis_mod,
        "qgis.core": qgis_core,
        "qgis.PyQt": qgis_pyqt,
        "qgis.PyQt.QtCore": qgis_qtcore,
    }


def _fake_harness_modules(gdal_state: dict) -> dict[str, types.ModuleType]:
    qgiskit_mod = types.ModuleType("qgiskit")
    qgiskit_mod.recording = lambda: contextlib.nullcontext(_FakeRecorder())
    qgiskit_mod.render = lambda *_args: (0,)

    cellkit_mod = types.ModuleType("cellkit")
    cellkit_mod.Cell = _FakeCell
    cellkit_mod.expect = lambda *_args: None

    rosterenv_mod = types.ModuleType("rosterenv")
    rosterenv_mod.url = lambda path: "http://honua:5000" + path
    rosterenv_mod.WFS_TYPE = "service:layer"
    rosterenv_mod.WFS_PROTECTED_TYPE = "protected:layer"
    rosterenv_mod.MAP_LAYER = "service:layer"
    rosterenv_mod.MAP_PROTECTED_LAYER = "protected:layer"
    rosterenv_mod.EXPIRED_BEARER = {"Authorization": "Bearer expired"}
    rosterenv_mod.WRONG_API_KEY = {"X-API-Key": "wrong"}
    rosterenv_mod.api_key_headers = lambda: {"X-API-Key": "good"}
    rosterenv_mod.bearer_headers = lambda: {"Authorization": "Bearer good"}

    osgeo_mod = types.ModuleType("osgeo")
    gdal_mod = types.ModuleType("osgeo.gdal")
    gdal_mod.SetConfigOption = lambda k, v: gdal_state.__setitem__(k, v)
    osgeo_mod.gdal = gdal_mod
    return {
        "qgiskit": qgiskit_mod,
        "cellkit": cellkit_mod,
        "rosterenv": rosterenv_mod,
        "osgeo": osgeo_mod,
        "osgeo.gdal": gdal_mod,
    }


def _load_qgis_cells(modules: dict[str, types.ModuleType]):
    lane_dir = str(Path(__file__).resolve().parents[3] / "certification" / "bounded-roster" / "lanes" / "qgis")
    with mock.patch.dict(sys.modules, modules):
        sys.modules.pop("qgis_cells", None)
        sys.path.insert(0, lane_dir)
        try:
            mod = importlib.import_module("qgis_cells")
        finally:
            sys.path.remove(lane_dir)
        mod._cell = lambda *_args: _FakeCell()
        return mod


class QgisHeaderCleanupTests(unittest.TestCase):
    def test_maps_service_unlinks_header_temp_files(self) -> None:
        gdal_state: dict = {}
        self._assert_cleanup(_make_layer_class(), gdal_state)

    def test_maps_service_unlinks_header_temp_files_on_error(self) -> None:
        gdal_state: dict = {}
        self._assert_cleanup(_make_failing_layer_class(gdal_state), gdal_state)

    def _assert_cleanup(self, layer_cls, gdal_state: dict) -> None:
        modules = {**_fake_qgis_modules(layer_cls), **_fake_harness_modules(gdal_state)}
        mod = _load_qgis_cells(modules)
        seen_paths: list[str] = []
        orig_set = modules["osgeo.gdal"].SetConfigOption

        def _record_set(key: str, value: str | None) -> None:
            if key == "GDAL_HTTP_HEADER_FILE" and value:
                seen_paths.append(value)
            orig_set(key, value)

        modules["osgeo.gdal"].SetConfigOption = _record_set
        with tempfile.TemporaryDirectory() as tmp:
            with (
                mock.patch.dict(sys.modules, modules),
                mock.patch.dict(os.environ, {"TMPDIR": tmp}),
                mock.patch.object(tempfile, "tempdir", tmp),
            ):
                mod.maps_service()
            leftovers = list(Path(tmp).glob("*.headers"))
        self.assertGreaterEqual(len(seen_paths), 1, "expected at least one credential header file")
        self.assertEqual([], leftovers, f"header temp files leaked: {leftovers}")
        self.assertIsNone(gdal_state.get("GDAL_HTTP_HEADER_FILE"))
