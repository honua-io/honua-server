# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Engine helpers shared by the RustGIS journeys."""

from __future__ import annotations

import io
import time
from contextlib import contextmanager
from typing import Any, Iterator

import rustgis
from PIL import Image, ImageChops

from shared import canonical_fixture
from shared.cert_envelope import CertificationEvidenceCollector

RENDER_SIZE_PX = 256

#: A layer that drew nothing differs from the empty page by antialiasing noise only.
MIN_RENDERED_PIXELS = 20

#: The cases a drawn service substantiates: the client lists it, then draws it.
DRAWN_CASES = ("CERT-DISC-01", "CERT-RNDR-01")


def layers_named(listing: dict[str, Any]) -> dict[str, dict[str, Any]]:
    """``service.layers`` entries keyed by the layer name the engine adds them by."""
    return {str(entry["name"]): entry for entry in listing.get("layers", [])}


def add_feature_layer(session: rustgis.Session, url: str, layer: str, **params: Any) -> rustgis.Layer:
    result = session.run("service.add", url=url, layer=layer, **params)
    assert isinstance(result.get("layer"), int), f"service.add added no feature layer: {result!r}"
    return session.layer(result["layer"])


def _render(session: rustgis.Session) -> Image.Image:
    png = session.to_png(width=RENDER_SIZE_PX, height=RENDER_SIZE_PX)
    return Image.open(io.BytesIO(png)).convert("RGB")


def _hide_all_layers(session: rustgis.Session) -> None:
    for index, _ in enumerate(session.run("map.tiles")):
        session.run("map.setTiles", index=index, visible=False)
    for layer in session:
        layer.visible = False


def _show_all_layers(session: rustgis.Session) -> None:
    for index, _ in enumerate(session.run("map.tiles")):
        session.run("map.setTiles", index=index, visible=True)
    for layer in session:
        layer.visible = True


def rendered_pixels(session: rustgis.Session, extent: tuple[float, float, float, float]) -> int:
    """Pixels the engine's map drew differently with Honua's layers shown than hidden."""
    session.zoom_to(extent)
    shown = _render(session)
    _hide_all_layers(session)
    hidden = _render(session)
    _show_all_layers(session)
    unchanged_pixels = ImageChops.difference(shown, hidden).convert("L").histogram()[0]
    return RENDER_SIZE_PX * RENDER_SIZE_PX - unchanged_pixels


def anchor_delta(collection: dict[str, Any]) -> float:
    """Largest ordinate distance between the fixture anchor and the client's copy of it."""
    anchor = next(
        feature for feature in collection["features"]
        if feature["properties"].get("name") == canonical_fixture.ANCHOR_NAME
    )
    lon, lat = anchor["geometry"]["coordinates"][:2]
    return max(abs(lon - canonical_fixture.ANCHOR_LON), abs(lat - canonical_fixture.ANCHOR_LAT))


@contextmanager
def journey(
    collector: CertificationEvidenceCollector,
    case_id: str,
    request_url: str,
) -> Iterator[dict[str, Any]]:
    """Time one journey and record it as a pass with whatever the body measured, or as a fail."""
    measured: dict[str, Any] = {}
    started = time.monotonic()
    try:
        yield measured
    except Exception as error:
        collector.record(
            case_id,
            "fail",
            duration_ms=int((time.monotonic() - started) * 1000),
            request_url=request_url,
            notes=str(error)[:500],
        )
        raise
    collector.record(
        case_id,
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        request_url=request_url,
        **measured,
    )
