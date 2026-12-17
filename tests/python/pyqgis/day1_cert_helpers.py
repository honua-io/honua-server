# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Certification evidence collectors and routing helpers for Day-1 PyQGIS protocols."""

from __future__ import annotations

from pathlib import Path
from typing import Any

import pytest

DAY1_PROTOCOL_VERSIONS = {
    "wms": "1.3.0",
    "wmts": "1.0.0",
    "mvt": "1.0",
    "featureserver": "1.0",
    "mapserver": "1.0",
    "vectortileserver": "1.0",
}

_extra_evidence: dict[str, Any] = {}


def get_or_create_extra_evidence(pyqgis_runtime, qgis_version: str, protocol: str):
    """Return or lazily construct a session collector for a Day-1 protocol."""
    from .conftest import CertificationEvidenceCollector

    collector = _extra_evidence.get(protocol)
    if collector is None:
        collector = CertificationEvidenceCollector(pyqgis_runtime, qgis_version, protocol)
        _extra_evidence[protocol] = collector
    return collector


def resolve_protocol_collector(item: pytest.Item):
    """Resolve an evidence collector from a ``@pytest.mark.cert_protocol`` marker."""
    marker = item.get_closest_marker("cert_protocol")
    if marker and marker.args:
        return _extra_evidence.get(str(marker.args[0]))
    return None


def write_extra_envelopes(results_dir: Path, run_id: str, suffix: str) -> None:
    """Persist ``.cert.json`` envelopes for any Day-1 collectors with records."""
    for protocol, collector in sorted(_extra_evidence.items()):
        if collector.has_records:
            path = results_dir / f"{run_id}-desktop-qgis-{protocol}{suffix}.cert.json"
            collector.write_envelope(path)


@pytest.fixture(scope="session")
def wms_evidence(pyqgis_runtime, qgis_version: str):
    """Session-scoped WMS certification evidence collector."""
    return get_or_create_extra_evidence(pyqgis_runtime, qgis_version, "wms")


@pytest.fixture(scope="session")
def wmts_evidence(pyqgis_runtime, qgis_version: str):
    """Session-scoped WMTS certification evidence collector."""
    return get_or_create_extra_evidence(pyqgis_runtime, qgis_version, "wmts")


@pytest.fixture(scope="session")
def mvt_evidence(pyqgis_runtime, qgis_version: str):
    """Session-scoped MVT / VectorTileServer certification evidence collector."""
    return get_or_create_extra_evidence(pyqgis_runtime, qgis_version, "mvt")


@pytest.fixture(scope="session")
def featureserver_evidence(pyqgis_runtime, qgis_version: str):
    """Session-scoped GeoServices FeatureServer certification evidence collector."""
    return get_or_create_extra_evidence(pyqgis_runtime, qgis_version, "featureserver")


@pytest.fixture(scope="session")
def mapserver_evidence(pyqgis_runtime, qgis_version: str):
    """Session-scoped GeoServices MapServer certification evidence collector."""
    return get_or_create_extra_evidence(pyqgis_runtime, qgis_version, "mapserver")


RENDER_SIZE_PX = 256
RGBA_CHANNELS = 4
ADD_TO_LEGEND = False


def build_map_settings(layer, target_crs_id: str, size: int = RENDER_SIZE_PX):
    from qgis.core import (
        QgsCoordinateReferenceSystem,
        QgsCoordinateTransform,
        QgsMapSettings,
        QgsProject,
    )
    from qgis.PyQt.QtCore import QSize

    project = QgsProject.instance()
    target_crs = QgsCoordinateReferenceSystem(target_crs_id)
    extent = layer.extent()
    if layer.crs().isValid() and layer.crs() != target_crs:
        xform = QgsCoordinateTransform(layer.crs(), target_crs, project)
        extent = xform.transformBoundingBox(extent)
    settings = QgsMapSettings()
    settings.setDestinationCrs(target_crs)
    settings.setLayers([layer])
    settings.setOutputSize(QSize(size, size))
    settings.setExtent(extent)
    return settings


def render_with_custom_painter(layer, target_crs_id: str = "EPSG:4326"):
    from qgis.core import QgsMapRendererCustomPainterJob, QgsProject
    from qgis.PyQt.QtCore import Qt
    from qgis.PyQt.QtGui import QImage, QPainter

    project = QgsProject.instance()
    project.addMapLayer(layer, ADD_TO_LEGEND)
    try:
        settings = build_map_settings(layer, target_crs_id)
        image = QImage(RENDER_SIZE_PX, RENDER_SIZE_PX, QImage.Format_ARGB32_Premultiplied)
        image.fill(Qt.transparent)
        painter = QPainter(image)
        try:
            job = QgsMapRendererCustomPainterJob(settings, painter)
            job.start()
            job.waitForFinished()
            assert not job.errors(), f"Render job reported errors: {job.errors()}"
        finally:
            painter.end()
        return image
    finally:
        project.takeMapLayer(layer)


def count_non_transparent_pixels(image) -> int:
    from qgis.PyQt.QtGui import QImage

    rgba = image.convertToFormat(QImage.Format_RGBA8888)
    width, height = rgba.width(), rgba.height()
    drawn = 0
    for y in range(height):
        scan_line = rgba.constScanLine(y)
        scan_line.setsize(width * RGBA_CHANNELS)
        row = bytes(scan_line)
        drawn += sum(1 for alpha in row[3::RGBA_CHANNELS] if alpha > 0)
    return drawn


@pytest.fixture(scope="session")
def vectortileserver_evidence(pyqgis_runtime, qgis_version: str):
    """Session-scoped GeoServices VectorTileServer certification evidence collector."""
    return get_or_create_extra_evidence(pyqgis_runtime, qgis_version, "vectortileserver")
