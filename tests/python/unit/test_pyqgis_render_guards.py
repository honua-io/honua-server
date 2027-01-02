# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import importlib
import io
import sys
import types
from pathlib import Path
from types import SimpleNamespace

import pytest
from PIL import Image

PYTHON_TESTS_ROOT = str(Path(__file__).resolve().parents[1])


class _RecordingCollector:
    def __init__(self) -> None:
        self.records: list[dict[str, object]] = []

    def record(self, cert_id: str, status: str, **kwargs: object) -> None:
        self.records.append({"cert_id": cert_id, "status": status, **kwargs})


class _FakeScanLine:
    def __init__(self, data: bytes) -> None:
        self._data = data

    def setsize(self, size: int) -> None:
        assert size == len(self._data)

    def __bytes__(self) -> bytes:
        return self._data


class _FakeQImage:
    Format_RGBA8888 = 1

    def __init__(self) -> None:
        self._image: Image.Image | None = None

    def loadFromData(self, data: bytes, fmt: str) -> bool:
        try:
            self._image = Image.open(io.BytesIO(bytes(data)))
            self._image.load()
            return True
        except Exception:
            self._image = None
            return False

    def isNull(self) -> bool:
        return self._image is None

    def convertToFormat(self, fmt: int) -> _FakeQImage:
        out = _FakeQImage()
        if self._image is not None:
            out._image = self._image.convert("RGBA")
        return out

    def width(self) -> int:
        return 0 if self._image is None else self._image.width

    def height(self) -> int:
        return 0 if self._image is None else self._image.height

    def constScanLine(self, y: int) -> _FakeScanLine:
        assert self._image is not None
        row = self._image.crop((0, y, self._image.width, y + 1)).tobytes()
        return _FakeScanLine(row)


def _install_fake_qt(monkeypatch: pytest.MonkeyPatch) -> None:
    qgis_mod = types.ModuleType("qgis")
    pyqt_mod = types.ModuleType("qgis.PyQt")
    qtcore_mod = types.ModuleType("qgis.PyQt.QtCore")
    qtgui_mod = types.ModuleType("qgis.PyQt.QtGui")
    qtcore_mod.QByteArray = lambda raw: bytes(raw)
    qtgui_mod.QImage = _FakeQImage
    monkeypatch.setitem(sys.modules, "qgis", qgis_mod)
    monkeypatch.setitem(sys.modules, "qgis.PyQt", pyqt_mod)
    monkeypatch.setitem(sys.modules, "qgis.PyQt.QtCore", qtcore_mod)
    monkeypatch.setitem(sys.modules, "qgis.PyQt.QtGui", qtgui_mod)


def _png_bytes(fill: tuple[int, int, int, int], square: tuple[int, int, int, int] | None = None) -> bytes:
    image = Image.new("RGBA", (256, 256), fill)
    if square is not None:
        for y in range(40, 60):
            for x in range(40, 60):
                image.putpixel((x, y), square)
    buf = io.BytesIO()
    image.save(buf, format="PNG")
    return buf.getvalue()


def _load_render_module(monkeypatch: pytest.MonkeyPatch):
    _install_fake_qt(monkeypatch)
    monkeypatch.syspath_prepend(PYTHON_TESTS_ROOT)
    return importlib.import_module("pyqgis.test_render_path")


def _fake_layer() -> SimpleNamespace:
    return SimpleNamespace(
        isValid=lambda: True,
        reload=lambda: None,
        error=lambda: SimpleNamespace(message=lambda: ""),
    )


@pytest.mark.parametrize(
    "fill",
    [
        (255, 255, 255, 255),
        (0, 0, 0, 0),
    ],
)
def test_headless_render_fails_on_blank_png(
    monkeypatch: pytest.MonkeyPatch,
    fill: tuple[int, int, int, int],
) -> None:
    mod = _load_render_module(monkeypatch)
    monkeypatch.setattr(mod, "make_oapif_layer", lambda base_url, cid: _fake_layer())
    monkeypatch.setattr(mod, "render_layer_headless", lambda layer: _png_bytes(fill))
    evidence = _RecordingCollector()

    with pytest.raises(AssertionError):
        mod.TestRenderPath().test_headless_render(None, "http://example.test", "0", evidence)

    assert evidence.records == []


def test_headless_render_passes_on_non_blank_png(monkeypatch: pytest.MonkeyPatch) -> None:
    mod = _load_render_module(monkeypatch)
    monkeypatch.setattr(mod, "make_oapif_layer", lambda base_url, cid: _fake_layer())
    monkeypatch.setattr(
        mod,
        "render_layer_headless",
        lambda layer: _png_bytes((255, 255, 255, 255), square=(30, 100, 200, 255)),
    )
    evidence = _RecordingCollector()

    mod.TestRenderPath().test_headless_render(None, "http://example.test", "0", evidence)

    assert len(evidence.records) == 1
    assert evidence.records[0]["cert_id"] == "CERT-RNDR-01"
    assert evidence.records[0]["status"] == "pass"


@pytest.mark.parametrize(
    "first_png,second_png",
    [
        (b"NOT_A_PNG" * 20, _png_bytes((255, 255, 255, 255), square=(30, 100, 200, 255))),
        (_png_bytes((255, 255, 255, 255)), _png_bytes((255, 255, 255, 255), square=(30, 100, 200, 255))),
        (_png_bytes((255, 255, 255, 255), square=(30, 100, 200, 255)), _png_bytes((0, 0, 0, 0))),
    ],
)
def test_reload_and_rerender_rejects_invalid_or_blank_outputs(
    monkeypatch: pytest.MonkeyPatch,
    first_png: bytes,
    second_png: bytes,
) -> None:
    mod = _load_render_module(monkeypatch)
    outputs = iter([first_png, second_png])
    monkeypatch.setattr(mod, "make_oapif_layer", lambda base_url, cid: _fake_layer())
    monkeypatch.setattr(mod, "render_layer_headless", lambda layer: next(outputs))
    evidence = _RecordingCollector()

    with pytest.raises(AssertionError):
        mod.TestRenderPath().test_reload_and_rerender(None, "http://example.test", "0", evidence)

    assert evidence.records == []


def test_reload_and_rerender_passes_on_non_blank_pngs(monkeypatch: pytest.MonkeyPatch) -> None:
    mod = _load_render_module(monkeypatch)
    non_blank = _png_bytes((255, 255, 255, 255), square=(30, 100, 200, 255))
    monkeypatch.setattr(mod, "make_oapif_layer", lambda base_url, cid: _fake_layer())
    monkeypatch.setattr(mod, "render_layer_headless", lambda layer: non_blank)
    evidence = _RecordingCollector()

    mod.TestRenderPath().test_reload_and_rerender(None, "http://example.test", "0", evidence)

    assert len(evidence.records) == 1
    assert evidence.records[0]["cert_id"] == "CERT-RNDR-02"
    assert evidence.records[0]["status"] == "pass"


@pytest.mark.parametrize(
    "method_name,expected_color,cert_id",
    [
        ("test_visual_slice_line_stroke", (26, 26, 46, 255), "CERT-RNDR-LIN-01"),
        ("test_visual_slice_polygon_fill", (30, 100, 200, 255), "CERT-RNDR-FIL-01"),
    ],
)
def test_visual_slice_fails_instead_of_skipping_on_zero_matching_pixels(
    monkeypatch: pytest.MonkeyPatch,
    method_name: str,
    expected_color: tuple[int, int, int, int],
    cert_id: str,
) -> None:
    mod = _load_render_module(monkeypatch)
    blank = _png_bytes((255, 255, 255, 255))
    monkeypatch.setattr(mod, "make_oapif_layer", lambda base_url, cid: _fake_layer())
    monkeypatch.setattr(mod, "render_layer_headless_with_symbol", lambda *args, **kwargs: blank)
    evidence = _RecordingCollector()

    try:
        with pytest.raises(AssertionError):
            getattr(mod.TestRenderPath(), method_name)(None, "http://example.test", "0", evidence)
    except pytest.skip.Exception as exc:
        pytest.fail(f"{method_name} skipped instead of failing: {exc}")

    assert evidence.records == []

    colored = _png_bytes((255, 255, 255, 255), square=expected_color)
    monkeypatch.setattr(mod, "render_layer_headless_with_symbol", lambda *args, **kwargs: colored)
    getattr(mod.TestRenderPath(), method_name)(None, "http://example.test", "0", evidence)

    assert len(evidence.records) == 1
    assert evidence.records[0]["cert_id"] == cert_id
    assert evidence.records[0]["status"] == "pass"
