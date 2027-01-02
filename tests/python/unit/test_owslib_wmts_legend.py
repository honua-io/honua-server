# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import importlib
import io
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


def _make_png_bytes(size: tuple[int, int]) -> bytes:
    buf = io.BytesIO()
    Image.new("RGBA", size, (30, 100, 200, 255)).save(buf, format="PNG")
    return buf.getvalue()


def _load_wmts_module(monkeypatch: pytest.MonkeyPatch):
    monkeypatch.syspath_prepend(PYTHON_TESTS_ROOT)
    return importlib.import_module("owslib_client.test_wmts")


def _fake_wmts(style: dict[str, object]) -> SimpleNamespace:
    return SimpleNamespace(
        contents={"layer_a": SimpleNamespace(styles={"default": style})}
    )


def _run_legend_test(
    monkeypatch: pytest.MonkeyPatch,
    style: dict[str, object],
    size: tuple[int, int] = (32, 16),
) -> list[dict[str, object]]:
    mod = _load_wmts_module(monkeypatch)
    payload = _make_png_bytes(size)
    monkeypatch.setattr(mod, "openURL", lambda url, timeout=30: io.BytesIO(payload))
    collector = _RecordingCollector()
    wmts = _fake_wmts({"legend": "https://example.test/legend.png", "format": "image/png", **style})
    mod.test_ext_style_legend(wmts.contents, "layer_a", collector)
    return collector.records


def test_ext_style_legend_without_dimensions_records_undeclared_note(monkeypatch: pytest.MonkeyPatch) -> None:
    records = _run_legend_test(monkeypatch, {})
    assert len(records) == 1
    assert records[0]["cert_id"] == "NB-OWS-WMTS-CAP-05"
    assert records[0]["status"] == "pass"
    notes = str(records[0]["notes"])
    assert "None" not in notes
    assert "no LegendURL dimensions" in notes
    assert "32x16" in notes


@pytest.mark.parametrize(
    "style",
    [
        {"width": "32"},
        {"height": "16"},
        {"width": "32", "height": ""},
        {"width": "", "height": "16"},
    ],
)
def test_ext_style_legend_rejects_partial_dimensions(
    monkeypatch: pytest.MonkeyPatch,
    style: dict[str, object],
) -> None:
    with pytest.raises(AssertionError, match="width.*height"):
        _run_legend_test(monkeypatch, style)


@pytest.mark.parametrize(
    "style",
    [
        {"width": "0", "height": "16"},
        {"width": "32", "height": "-4"},
        {"width": "abc", "height": "16"},
        {"width": "32", "height": "xyz"},
        {"width": True, "height": "16"},
    ],
)
def test_ext_style_legend_rejects_invalid_dimensions(
    monkeypatch: pytest.MonkeyPatch,
    style: dict[str, object],
) -> None:
    with pytest.raises(AssertionError):
        _run_legend_test(monkeypatch, style)


def test_ext_style_legend_fails_on_mismatched_declared_dimensions(monkeypatch: pytest.MonkeyPatch) -> None:
    with pytest.raises(AssertionError, match="64.*64.*32.*16"):
        _run_legend_test(monkeypatch, {"width": "64", "height": "64"}, size=(32, 16))


def test_ext_style_legend_passes_on_matching_declared_dimensions(monkeypatch: pytest.MonkeyPatch) -> None:
    records = _run_legend_test(monkeypatch, {"width": "32", "height": "16"}, size=(32, 16))
    assert len(records) == 1
    assert records[0]["status"] == "pass"
    notes = str(records[0]["notes"])
    assert "32x16" in notes
    assert "matching" in notes
