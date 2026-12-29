# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import contextlib
import importlib
import sys
import types
import unittest
from pathlib import Path
from unittest import mock

TESTS_PYTHON_ROOT = Path(__file__).resolve().parents[1]
RENDER_SIZE_PX = 256
WMTS_CAPABILITIES_XML = """<?xml version="1.0" encoding="UTF-8"?>
<Capabilities xmlns="http://www.opengis.net/wmts/1.0"
              xmlns:ows="http://www.opengis.net/ows/1.1"
              version="1.0.0">
  <Contents>
    <Layer>
      <ows:Identifier>test_service:0</ows:Identifier>
      <Style isDefault="true">
        <ows:Identifier>default</ows:Identifier>
      </Style>
      <Format>image/png</Format>
      <TileMatrixSetLink>
        <TileMatrixSet>WebMercatorQuad</TileMatrixSet>
      </TileMatrixSetLink>
    </Layer>
  </Contents>
</Capabilities>
"""


class _FakeScanLine:
    def __init__(self, row: bytes) -> None:
        self._row = row
        self._size = len(row)

    def setsize(self, size: int) -> None:
        self._size = size

    def __bytes__(self) -> bytes:
        return self._row[: self._size]


class _FakeImage:
    def __init__(self, drawn_pixels: int, size: int = RENDER_SIZE_PX) -> None:
        self._width = size
        self._height = size
        self._drawn_pixels = drawn_pixels

    def isNull(self) -> bool:
        return False

    def width(self) -> int:
        return self._width

    def height(self) -> int:
        return self._height

    def convertToFormat(self, _fmt: object) -> _FakeImage:
        return self

    def constScanLine(self, y: int) -> _FakeScanLine:
        remaining = max(0, self._drawn_pixels - y * self._width)
        opaque = min(self._width, remaining)
        transparent = self._width - opaque
        return _FakeScanLine(b"\x1e\x64\xc8\xff" * opaque + b"\x00\x00\x00\x00" * transparent)


class _NullImage(_FakeImage):
    def isNull(self) -> bool:
        return True


class _FakeExtent:
    def isEmpty(self) -> bool:
        return False


class _FakeError:
    def message(self) -> str:
        return ""


class _FakeRasterLayer:
    def __init__(self, *_args: object) -> None:
        pass

    def isValid(self) -> bool:
        return True

    def extent(self) -> _FakeExtent:
        return _FakeExtent()

    def error(self) -> _FakeError:
        return _FakeError()


class _FakeCollector:
    def __init__(self) -> None:
        self.records: list[tuple[str, str, dict[str, object]]] = []

    def record(self, test_case_id: str, status: str, **kwargs: object) -> None:
        self.records.append((test_case_id, status, kwargs))


class _StubMark:
    def __getattr__(self, _name: str):
        return _mark_decorator


def _mark_decorator(*args: object, **kwargs: object):
    if len(args) == 1 and callable(args[0]) and not kwargs:
        return args[0]
    return lambda fn: fn


def _stub_pytest_module() -> types.ModuleType:
    mod = types.ModuleType("pytest")
    mod.mark = _StubMark()
    mod.fixture = lambda *_a, **_kw: (lambda fn: fn)
    mod.fail = lambda msg: (_ for _ in ()).throw(AssertionError(msg))
    return mod


def _stub_qgis_modules() -> dict[str, types.ModuleType]:
    qgis_mod = types.ModuleType("qgis")
    qgis_core = types.ModuleType("qgis.core")
    qgis_core.QgsRasterLayer = _FakeRasterLayer
    qgis_pyqt = types.ModuleType("qgis.PyQt")
    qgis_qtgui = types.ModuleType("qgis.PyQt.QtGui")
    qgis_qtgui.QImage = types.SimpleNamespace(Format_RGBA8888=17)
    return {
        "qgis": qgis_mod,
        "qgis.core": qgis_core,
        "qgis.PyQt": qgis_pyqt,
        "qgis.PyQt.QtGui": qgis_qtgui,
    }


def _missing_module(name: str, factory) -> types.ModuleType | None:
    if name in sys.modules:
        return None
    try:
        importlib.import_module(name)
    except ModuleNotFoundError:
        return factory()
    return None


def _stub_optional_modules() -> dict[str, types.ModuleType]:
    modules = _stub_qgis_modules()
    optional = (("pytest", _stub_pytest_module), ("httpx", lambda: types.ModuleType("httpx")))
    for name, factory in optional:
        stub = _missing_module(name, factory)
        if stub is not None:
            modules[name] = stub
    if "pyqgis.conftest" not in sys.modules:
        conftest = types.ModuleType("pyqgis.conftest")
        conftest.CertificationEvidenceCollector = object
        conftest.PyQgisCompatibilityRuntime = object
        modules["pyqgis.conftest"] = conftest
    return modules


@contextlib.contextmanager
def _sys_path_front(entry: str):
    sys.path.insert(0, entry)
    try:
        yield
    finally:
        sys.path.remove(entry)


class PyQgisWmtsRenderTests(unittest.TestCase):
    def _run_wmts_test(self, image: _FakeImage, collector: _FakeCollector) -> None:
        runtime = types.SimpleNamespace(base_url="http://honua.test", service_id="test_service")
        response = types.SimpleNamespace(status_code=200, text=WMTS_CAPABILITIES_XML)
        with contextlib.ExitStack() as stack:
            stack.enter_context(mock.patch.dict(sys.modules, _stub_optional_modules()))
            stack.enter_context(_sys_path_front(str(TESTS_PYTHON_ROOT)))
            sys.modules.pop("pyqgis.test_day1_raster_and_tiles", None)
            stack.callback(sys.modules.pop, "pyqgis.test_day1_raster_and_tiles", None)
            mod = importlib.import_module("pyqgis.test_day1_raster_and_tiles")
            stack.enter_context(mock.patch.object(mod.httpx, "get", return_value=response, create=True))
            stack.enter_context(mock.patch.object(mod, "render_with_custom_painter", return_value=image))
            mod.test_wmts_raster_layer_loads_and_renders(None, runtime, collector)

    def test_wmts_render_fails_on_transparent_image(self) -> None:
        collector = _FakeCollector()
        with self.assertRaises(AssertionError):
            self._run_wmts_test(_FakeImage(drawn_pixels=0), collector)
        self.assertEqual(collector.records, [])

    def test_wmts_render_fails_on_null_image(self) -> None:
        collector = _FakeCollector()
        with self.assertRaises(AssertionError):
            self._run_wmts_test(_NullImage(drawn_pixels=0), collector)
        self.assertEqual(collector.records, [])

    def test_wmts_render_passes_when_pixels_are_drawn(self) -> None:
        collector = _FakeCollector()
        self._run_wmts_test(_FakeImage(drawn_pixels=42), collector)
        self.assertEqual(len(collector.records), 1)
        case_id, status, kwargs = collector.records[0]
        self.assertEqual(case_id, "CERT-RNDR-01")
        self.assertEqual(status, "pass")
        self.assertEqual(kwargs.get("measured_count"), 42)
        self.assertIn("42", str(kwargs.get("notes", "")))


if __name__ == "__main__":
    unittest.main()
