# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for PyQGIS WMTS CERT-RNDR-01 non-transparent pixel assertions."""
from __future__ import annotations

from types import SimpleNamespace
from unittest.mock import patch

import pytest

from . import test_day1_raster_and_tiles
from .day1_cert_helpers import RENDER_SIZE_PX

pytestmark = pytest.mark.pyqgis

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


@pytest.fixture(scope="session", autouse=True)
def _write_cert_evidence():
    """Synthetic assertion controls must never emit live qualification evidence."""
    yield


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


def _make_qimage(drawn_pixels: int):
    from qgis.PyQt.QtCore import Qt
    from qgis.PyQt.QtGui import QColor, QImage

    image = QImage(RENDER_SIZE_PX, RENDER_SIZE_PX, QImage.Format_ARGB32_Premultiplied)
    image.fill(Qt.transparent)
    opaque = QColor(30, 100, 200, 255)
    for index in range(drawn_pixels):
        image.setPixelColor(index % RENDER_SIZE_PX, index // RENDER_SIZE_PX, opaque)
    return image


def _run_wmts_test(image: object, collector: _FakeCollector) -> None:
    runtime = SimpleNamespace(base_url="http://controlled.invalid", service_id="test_service")
    response = SimpleNamespace(status_code=200, text=WMTS_CAPABILITIES_XML)
    with patch("qgis.core.QgsRasterLayer", _FakeRasterLayer), patch.object(
        test_day1_raster_and_tiles.httpx, "get", return_value=response
    ), patch.object(
        test_day1_raster_and_tiles, "render_with_custom_painter", return_value=image
    ):
        test_day1_raster_and_tiles.test_wmts_raster_layer_loads_and_renders(
            None, runtime, collector
        )


def test_wmts_render_fails_on_transparent_image() -> None:
    collector = _FakeCollector()
    with pytest.raises(AssertionError, match="blank image"):
        _run_wmts_test(_make_qimage(drawn_pixels=0), collector)
    assert collector.records == []


def test_wmts_render_fails_on_null_image() -> None:
    from qgis.PyQt.QtGui import QImage

    collector = _FakeCollector()
    with pytest.raises(AssertionError, match="null QImage"):
        _run_wmts_test(QImage(), collector)
    assert collector.records == []


def test_wmts_render_passes_when_pixels_are_drawn() -> None:
    collector = _FakeCollector()
    _run_wmts_test(_make_qimage(drawn_pixels=42), collector)
    assert len(collector.records) == 1
    case_id, status, kwargs = collector.records[0]
    assert case_id == "CERT-RNDR-01"
    assert status == "pass"
    assert kwargs.get("measured_count") == 42
    assert "42" in str(kwargs.get("notes", ""))
