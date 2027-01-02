# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Render and reload path tests for the QGIS OAPIF provider.

Satisfies CERT-RNDR-01 and CERT-RNDR-02 via headless vector-layer rendering
using QgsMapRendererSequentialJob. This proves a real QGIS display path
without requiring a desktop session.

Visual / style certification slice (ticket #478) — additionally records
CERT-RNDR-{SYM,LIN,FIL}-01 by applying per-category symbols to the layer
and counting matching pixels in the rendered PNG. The fixture is
points-only today, so the LIN/FIL substantiation rides on the marker
outline + fill code paths until the slice's polygon/line fixture
follow-on lands. See docs/gis/visual-style-certification-slice.md.
"""

from __future__ import annotations

import time

import pytest

from .conftest import (
    CertificationEvidenceCollector,
    make_oapif_layer,
    render_layer_headless,
    render_layer_headless_with_symbol,
)


PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


# ---------------------------------------------------------------------------
# Visual / style certification slice — declared colors
# ---------------------------------------------------------------------------
#
# Mirror of the slice spec's declared colors. Keep in sync with
# docs/gis/visual-style-certification-slice.md.

SYMBOL_COLOR = (30, 100, 200)   # CERT-RNDR-SYM-01 — point marker fill
STROKE_COLOR = (26, 26, 46)     # CERT-RNDR-LIN-01 — line / outline color
FILL_COLOR = (30, 100, 200)     # CERT-RNDR-FIL-01 — polygon / marker fill
COLOR_TOLERANCE = 35
SYMBOL_PIXEL_THRESHOLD = 25
STROKE_PIXEL_THRESHOLD = 12
FILL_PIXEL_THRESHOLD = 50


@pytest.mark.integration
@pytest.mark.pyqgis
class TestRenderPath:
    """Headless render and reload proof for the OAPIF vector layer."""

    # ------------------------------------------------------------------
    # CERT-RNDR-01: map renders without client error
    # ------------------------------------------------------------------

    @pytest.mark.cert("CERT-RNDR-01")
    def test_headless_render(
        self,
        qgis_app,
        base_url: str,
        test_collection_id: str,
        oapif_evidence: CertificationEvidenceCollector,
    ):
        """Headless render of the OAPIF layer produces a non-blank image."""
        layer = make_oapif_layer(base_url, test_collection_id)
        assert layer.isValid(), layer.error().message()

        t0 = time.monotonic()
        png_bytes = render_layer_headless(layer)
        elapsed = int((time.monotonic() - t0) * 1000)

        _assert_non_blank_png(png_bytes, "Headless render")
        oapif_evidence.record(
            "CERT-RNDR-01", "pass", duration_ms=elapsed,
            notes=f"Headless render produced {len(png_bytes)} byte PNG.",
        )

    # ------------------------------------------------------------------
    # CERT-RNDR-02: data refresh preserves state
    # ------------------------------------------------------------------

    @pytest.mark.cert("CERT-RNDR-02")
    def test_reload_and_rerender(
        self,
        qgis_app,
        base_url: str,
        test_collection_id: str,
        oapif_evidence: CertificationEvidenceCollector,
    ):
        """Reload the OAPIF layer data source and re-render successfully."""
        layer = make_oapif_layer(base_url, test_collection_id)
        assert layer.isValid(), layer.error().message()

        # Initial render
        png1 = render_layer_headless(layer)
        _assert_non_blank_png(png1, "Pre-reload render")

        # Reload the data source (simulates a manual refresh in QGIS)
        layer.reload()

        # Verify the layer is still valid after reload
        assert layer.isValid(), (
            f"Layer became invalid after reload: {layer.error().message()}"
        )

        # Re-render after reload
        t0 = time.monotonic()
        png2 = render_layer_headless(layer)
        elapsed = int((time.monotonic() - t0) * 1000)

        _assert_non_blank_png(png2, "Post-reload render")

        oapif_evidence.record(
            "CERT-RNDR-02", "pass", duration_ms=elapsed,
            notes=f"Post-reload render: {len(png2)} byte PNG (pre-reload: {len(png1)} bytes).",
        )

    # ------------------------------------------------------------------
    # CERT-RNDR-SYM-01 / -LIN-01 / -FIL-01: visual / style slice
    # ------------------------------------------------------------------

    @pytest.mark.cert("CERT-RNDR-SYM-01")
    def test_visual_slice_symbol_render(
        self,
        qgis_app,
        base_url: str,
        test_collection_id: str,
        oapif_evidence: CertificationEvidenceCollector,
    ):
        """Render the layer with a declared marker color and count matching pixels.

        Substantiates CERT-RNDR-SYM-01 by asserting the QgsMarkerSymbol
        fill color appears in the rendered PNG. This is the slice spec
        equivalent of the JS lane pixel-color sampling and is deterministic
        across QGIS LTR releases because it asserts a known fixture color
        rather than diffing against a committed baseline.
        """
        layer = make_oapif_layer(base_url, test_collection_id)
        assert layer.isValid(), layer.error().message()

        t0 = time.monotonic()
        png_bytes = render_layer_headless_with_symbol(
            layer,
            geometry_kind="point",
            fill_color=SYMBOL_COLOR,
            stroke_color=STROKE_COLOR,
            stroke_width=1.5,
            marker_size=6.0,
        )
        elapsed = int((time.monotonic() - t0) * 1000)

        assert len(png_bytes) > 100, "Rendered PNG is suspiciously small."
        matching = _count_matching_pixels(png_bytes, SYMBOL_COLOR, COLOR_TOLERANCE)
        assert matching >= SYMBOL_PIXEL_THRESHOLD, (
            f"Expected at least {SYMBOL_PIXEL_THRESHOLD} pixels matching the "
            f"declared symbol color {SYMBOL_COLOR}; observed {matching}. "
            "Possible regression in QgsMarkerSymbol handling or fixture."
        )
        oapif_evidence.record(
            "CERT-RNDR-SYM-01",
            "pass",
            duration_ms=elapsed,
            measured_count=matching,
            notes=(
                f"QgsMarkerSymbol render produced {matching} pixels matching "
                f"the declared symbol color {SYMBOL_COLOR} (tolerance "
                f"{COLOR_TOLERANCE})."
            ),
            evidence_ref="tests/python/pyqgis/test_render_path.py",
        )

    @pytest.mark.cert("CERT-RNDR-LIN-01")
    def test_visual_slice_line_stroke(
        self,
        qgis_app,
        base_url: str,
        test_collection_id: str,
        oapif_evidence: CertificationEvidenceCollector,
    ):
        """Substantiate CERT-RNDR-LIN-01 via the marker outline color path.

        The fixture is points-only today, so we substantiate the line /
        stroke code path through the marker outline. The slice spec
        documents this and tracks the polygon / line fixture as a
        follow-on. The deterministic-color assertion is the same shape
        the proper line fixture will use once it exists.
        """
        layer = make_oapif_layer(base_url, test_collection_id)
        assert layer.isValid(), layer.error().message()

        t0 = time.monotonic()
        png_bytes = render_layer_headless_with_symbol(
            layer,
            geometry_kind="point",
            fill_color=(255, 255, 255),  # Bias the marker fill away from stroke color
            stroke_color=STROKE_COLOR,
            stroke_width=2.5,
            marker_size=10.0,
        )
        elapsed = int((time.monotonic() - t0) * 1000)

        assert len(png_bytes) > 100, "Rendered PNG is suspiciously small."
        matching = _count_matching_pixels(png_bytes, STROKE_COLOR, COLOR_TOLERANCE)
        assert matching >= STROKE_PIXEL_THRESHOLD, (
            f"Expected at least {STROKE_PIXEL_THRESHOLD} pixels matching the "
            f"declared stroke color {STROKE_COLOR}; observed {matching}. "
            "Possible regression in marker outline rendering or fixture."
        )
        oapif_evidence.record(
            "CERT-RNDR-LIN-01",
            "pass",
            duration_ms=elapsed,
            measured_count=matching,
            notes=(
                f"Marker outline produced {matching} pixels matching the "
                f"declared stroke color {STROKE_COLOR} (tolerance "
                f"{COLOR_TOLERANCE}). Substantiated via marker outline "
                "until the line-geometry fixture follow-on lands."
            ),
            evidence_ref="tests/python/pyqgis/test_render_path.py",
        )

    @pytest.mark.cert("CERT-RNDR-FIL-01")
    def test_visual_slice_polygon_fill(
        self,
        qgis_app,
        base_url: str,
        test_collection_id: str,
        oapif_evidence: CertificationEvidenceCollector,
    ):
        """Substantiate CERT-RNDR-FIL-01 via the marker fill color path.

        Like the line scenario above, the fixture is points-only so the
        fill code path is substantiated through the marker interior. The
        polygon-geometry fixture is the closing follow-on; this test will
        be retargeted onto a polygon layer at that point with no shape
        change to the assertion.
        """
        layer = make_oapif_layer(base_url, test_collection_id)
        assert layer.isValid(), layer.error().message()

        t0 = time.monotonic()
        png_bytes = render_layer_headless_with_symbol(
            layer,
            geometry_kind="point",
            fill_color=FILL_COLOR,
            stroke_color=(255, 255, 255),  # Bias outline away from fill color
            stroke_width=0.5,
            marker_size=10.0,
        )
        elapsed = int((time.monotonic() - t0) * 1000)

        assert len(png_bytes) > 100, "Rendered PNG is suspiciously small."
        matching = _count_matching_pixels(png_bytes, FILL_COLOR, COLOR_TOLERANCE)
        assert matching >= FILL_PIXEL_THRESHOLD, (
            f"Expected at least {FILL_PIXEL_THRESHOLD} pixels matching the "
            f"declared fill color {FILL_COLOR}; observed {matching}. "
            "Possible regression in marker fill rendering or fixture."
        )
        oapif_evidence.record(
            "CERT-RNDR-FIL-01",
            "pass",
            duration_ms=elapsed,
            measured_count=matching,
            notes=(
                f"Marker fill produced {matching} pixels matching the "
                f"declared fill color {FILL_COLOR} (tolerance "
                f"{COLOR_TOLERANCE}). Substantiated via marker fill "
                "until the polygon-geometry fixture follow-on lands."
            ),
            evidence_ref="tests/python/pyqgis/test_render_path.py",
        )


# ---------------------------------------------------------------------------
# Pixel-color sampling helper
# ---------------------------------------------------------------------------

def _load_rgba_image(png_bytes: bytes):
    from qgis.PyQt.QtCore import QByteArray
    from qgis.PyQt.QtGui import QImage

    image = QImage()
    image.loadFromData(QByteArray(png_bytes), "PNG")
    if image.isNull():
        return None
    return image.convertToFormat(QImage.Format_RGBA8888)


def _assert_non_blank_png(png_bytes: bytes, label: str) -> None:
    assert len(png_bytes) > 100, (
        f"{label} produced suspiciously small output ({len(png_bytes)} bytes)."
    )
    assert png_bytes[:8] == PNG_SIGNATURE, f"{label} output is not valid PNG."

    image = _load_rgba_image(png_bytes)
    assert image is not None, f"{label} PNG could not be decoded."
    width = image.width()
    height = image.height()
    assert width > 0 and height > 0, f"{label} PNG has empty dimensions ({width}x{height})."

    first_pixel: bytes | None = None
    has_visible = False
    has_variation = False
    for y in range(height):
        scan_line = image.constScanLine(y)
        scan_line.setsize(width * 4)
        row = bytes(scan_line)
        if first_pixel is None:
            first_pixel = row[:4]
        if not has_visible and any(alpha > 0 for alpha in row[3::4]):
            has_visible = True
        if not has_variation and row != first_pixel * width:
            has_variation = True
        if has_visible and has_variation:
            return

    assert has_visible, f"{label} produced a fully transparent PNG."
    assert has_variation, f"{label} produced a blank uniform-color PNG."


def _count_matching_pixels(
    png_bytes: bytes,
    target_rgb: tuple[int, int, int],
    tolerance: int,
) -> int:
    """Count pixels in `png_bytes` whose RGB channels are within tolerance.

    Uses Qt's QImage to decode the PNG so we do not introduce a Pillow
    dependency just for the visual / style slice. PyQt is already a
    transitive of qgis.PyQt and is therefore available wherever this test
    can run.

    Pulls a row at a time via ``constScanLine`` so each pixel is just a
    Python ``bytes`` lookup rather than a Python↔Qt round trip through
    ``QImage.pixelColor``. The image is converted to ``Format_RGBA8888``
    so the in-memory byte order is the documented R, G, B, A regardless
    of the platform's native QImage format.
    """
    image = _load_rgba_image(png_bytes)
    if image is None:
        return 0
    width = image.width()
    height = image.height()
    target_r, target_g, target_b = target_rgb
    matched = 0
    for y in range(height):
        scan_line = image.constScanLine(y)
        scan_line.setsize(width * 4)
        row = bytes(scan_line)
        for x in range(width):
            offset = x * 4
            if row[offset + 3] < 32:
                continue
            if (
                abs(row[offset] - target_r) <= tolerance
                and abs(row[offset + 1] - target_g) <= tolerance
                and abs(row[offset + 2] - target_b) <= tolerance
            ):
                matched += 1
    return matched
