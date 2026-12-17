# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Day-1 GeoServices FeatureServer read, filter, render, and edit tests via headless PyQGIS 3.44.

Exercises QGIS's stock GSR feature-service provider against Honua's seeded
services and records certification evidence into the ``featureserver`` envelope.
"""

from __future__ import annotations

import json
import time
import uuid
from http import HTTPStatus

import httpx
import pytest

from .conftest import (
    EXPECTED_ACTIVE_COUNT,
    EXPECTED_ALPHA_X,
    EXPECTED_ALPHA_Y,
    EXPECTED_CRS_EPSG,
    EXPECTED_FIELD_NAMES,
    EXPECTED_TOTAL_FEATURES,
    GEO_TOLERANCE,
    CertificationEvidenceCollector,
    PyQgisCompatibilityRuntime,
)
from .day1_cert_helpers import count_non_transparent_pixels, render_with_custom_painter

pytestmark = [pytest.mark.integration, pytest.mark.pyqgis]

EDIT_SCRATCH_LAYER_ID = "10"
SF_BBOX = (-122.50, 37.70, -122.44, 37.74)
SCRATCH_POINT = (-122.42, 37.76)


def _clear_qgis_network_cache() -> None:
    """Clear Qt's in-process HTTP disk cache so post-edit reloads hit the server."""
    from qgis.core import QgsNetworkAccessManager

    cache = QgsNetworkAccessManager.instance().cache()
    if cache is not None:
        cache.clear()


def _make_featureserver_layer(layer_url: str, name: str = "honua_fs_day1"):
    from qgis.core import QgsVectorLayer

    return QgsVectorLayer(f"url='{layer_url}'", name, "arcgisfeatureserver")


def _feature_layer_url(pyqgis_runtime: PyQgisCompatibilityRuntime, layer_id: str | None = None) -> str:
    resolved_layer = pyqgis_runtime.collection_id if layer_id is None else layer_id
    return (
        f"{pyqgis_runtime.base_url}/rest/services/"
        f"{pyqgis_runtime.service_id}/FeatureServer/{resolved_layer}"
    )


def _apply_edits(layer_url: str, payload: dict[str, str]) -> dict:
    resp = httpx.post(
        f"{layer_url}/applyEdits",
        data={"f": "json", **payload},
        timeout=30.0,
    )
    assert resp.status_code == HTTPStatus.OK, (
        f"applyEdits returned {resp.status_code}: {resp.text[:300]}"
    )
    body = resp.json()
    assert "error" not in body, f"applyEdits returned GeoServices error: {body}"
    return body


def _cleanup_featureserver_record(layer_url: str, object_id: int) -> None:
    try:
        httpx.post(
            f"{layer_url}/applyEdits",
            data={"f": "json", "deletes": str(object_id)},
            timeout=30.0,
        )
    except httpx.HTTPError:
        pass


def _find_feature_by_name(layer, expected_name: str):
    return [feat for feat in layer.getFeatures() if feat["name"] == expected_name]


def _run_native_qgis_edit_roundtrip(layer_url: str, marker: str, updated: str) -> str:
    from qgis.core import QgsFeature, QgsGeometry, QgsPointXY

    layer = _make_featureserver_layer(layer_url, "honua_fs_edit_native")
    assert layer.isValid(), layer.error().message()
    created_oid: int | None = None
    try:
        assert layer.startEditing(), "Expected startEditing() to open edit buffer."
        feature = QgsFeature(layer.fields())
        feature.setGeometry(QgsGeometry.fromPointXY(QgsPointXY(*SCRATCH_POINT)))
        feature.setAttribute("name", marker)
        assert layer.addFeature(feature), "Failed to stage feature insert."
        assert layer.commitChanges(), f"Insert commit failed: {layer.commitErrors()}"

        _clear_qgis_network_cache()
        reloaded = _make_featureserver_layer(layer_url, "honua_fs_reload_insert")
        matches = _find_feature_by_name(reloaded, marker)
        assert len(matches) == 1, f"Expected 1 inserted feature {marker!r}, got {len(matches)}"
        created_oid = int(matches[0]["objectid"])

        name_idx = reloaded.fields().indexOf("name")
        assert reloaded.startEditing(), "Expected startEditing() for update."
        assert reloaded.changeAttributeValue(matches[0].id(), name_idx, updated)
        assert reloaded.commitChanges(), f"Update commit failed: {reloaded.commitErrors()}"

        _clear_qgis_network_cache()
        verified = _make_featureserver_layer(layer_url, "honua_fs_reload_update")
        updated_matches = _find_feature_by_name(verified, updated)
        assert len(updated_matches) == 1, f"Expected updated feature {updated!r} after reload."

        assert verified.startEditing(), "Expected startEditing() for delete."
        assert verified.deleteFeature(updated_matches[0].id())
        assert verified.commitChanges(), f"Delete commit failed: {verified.commitErrors()}"
        created_oid = None
        return "native-qgis-edit"
    finally:
        if created_oid is not None:
            _cleanup_featureserver_record(layer_url, created_oid)


def _run_apply_edits_with_qgis_reload(layer_url: str, marker: str, updated: str) -> str:
    created_oid: int | None = None
    try:
        lon, lat = SCRATCH_POINT
        adds = [{"geometry": {"x": lon, "y": lat}, "attributes": {"name": marker}}]
        add_result = _apply_edits(layer_url, {"adds": json.dumps(adds)})
        add_rows = add_result.get("addResults") or []
        assert len(add_rows) == 1 and add_rows[0].get("success"), f"Add failed: {add_result}"
        created_oid = int(add_rows[0]["objectId"])

        _clear_qgis_network_cache()
        after_add = _make_featureserver_layer(layer_url, "honua_fs_verify_add")
        assert after_add.isValid(), after_add.error().message()
        assert len(_find_feature_by_name(after_add, marker)) == 1

        updates = [{"attributes": {"objectid": created_oid, "name": updated}}]
        upd_result = _apply_edits(layer_url, {"updates": json.dumps(updates)})
        upd_rows = upd_result.get("updateResults") or []
        assert len(upd_rows) == 1 and upd_rows[0].get("success"), f"Update failed: {upd_result}"

        _clear_qgis_network_cache()
        after_upd = _make_featureserver_layer(layer_url, "honua_fs_verify_upd")
        assert after_upd.isValid(), after_upd.error().message()
        assert len(_find_feature_by_name(after_upd, updated)) == 1

        del_result = _apply_edits(layer_url, {"deletes": str(created_oid)})
        del_rows = del_result.get("deleteResults") or []
        assert len(del_rows) == 1 and del_rows[0].get("success"), f"Delete failed: {del_result}"
        created_oid = None

        _clear_qgis_network_cache()
        after_del = _make_featureserver_layer(layer_url, "honua_fs_verify_del")
        assert after_del.isValid(), after_del.error().message()
        assert not _find_feature_by_name(after_del, updated)
        return "applyEdits-with-qgis-reload"
    finally:
        if created_oid is not None:
            _cleanup_featureserver_record(layer_url, created_oid)


@pytest.mark.cert("CERT-CONN-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_vector_layer_connects_and_loads(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """QGIS GSR feature-service provider connects and loads the fixture layer."""
    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_conn")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"

    featureserver_evidence.record(
        "CERT-CONN-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        notes="GSR feature-service provider connected and loaded layer.",
    )


@pytest.mark.cert("CERT-DISC-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_discovery_reports_feature_count_and_extent(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """FeatureServer layer exposes the expected feature count and non-empty extent."""
    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_disc")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"
    count = layer.featureCount()
    assert count == EXPECTED_TOTAL_FEATURES
    assert not layer.extent().isEmpty(), "FeatureServer layer extent is empty."

    featureserver_evidence.record(
        "CERT-DISC-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        measured_count=count,
        notes=f"FeatureServer layer discovered with {count} features and extent {layer.extent().toString()}.",
    )


@pytest.mark.cert("CERT-SCHM-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_schema_reports_fixture_fields(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """FeatureServer layer schema includes every expected fixture attribute field."""
    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_schm")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"
    field_names = {f.name().lower() for f in layer.fields()}
    # QGIS 3.44's GSR feature provider omits DateOnly fields (event_date).
    expected_gsr_fields = EXPECTED_FIELD_NAMES - {"event_date"}
    missing = expected_gsr_fields - field_names
    assert not missing, f"Missing FeatureServer fields: {sorted(missing)} (got {sorted(field_names)})"

    featureserver_evidence.record(
        "CERT-SCHM-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        measured_count=len(field_names),
        notes=f"All {len(expected_gsr_fields)} expected fixture fields present.",
    )


@pytest.mark.cert("CERT-SCHM-02")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_schema_reports_point_geometry(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """FeatureServer layer reports Point geometry type."""
    from qgis.core import QgsWkbTypes

    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_geom_type")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"
    geom_type = layer.geometryType()
    assert geom_type == QgsWkbTypes.GeometryType.PointGeometry, f"Expected Point geometry, got {geom_type}"

    featureserver_evidence.record(
        "CERT-SCHM-02",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        notes=f"Geometry type: {QgsWkbTypes.geometryDisplayString(geom_type)}.",
    )


@pytest.mark.cert("CERT-QFLT-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_vector_layer_read_and_filters(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """QgsVectorLayer loads FeatureServer via the GSR provider and filters by attribute."""
    from qgis.core import QgsFeatureRequest

    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime))
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"
    assert layer.featureCount() == EXPECTED_TOTAL_FEATURES

    attr_req = QgsFeatureRequest().setFilterExpression('"active" = true')
    active_count = len(list(layer.getFeatures(attr_req)))
    assert active_count == EXPECTED_ACTIVE_COUNT

    featureserver_evidence.record(
        "CERT-QFLT-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        measured_count=active_count,
        notes=f"FeatureServer read={EXPECTED_TOTAL_FEATURES}, active={active_count}.",
    )


@pytest.mark.cert("CERT-QFLT-02")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_spatial_bbox_filter_returns_subset(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """FeatureServer spatial rectangle filter returns the expected feature subset."""
    from qgis.core import QgsFeatureRequest, QgsRectangle

    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_bbox")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"

    spatial_req = QgsFeatureRequest().setFilterRect(QgsRectangle(*SF_BBOX))
    spatial_count = len(list(layer.getFeatures(spatial_req)))
    assert 0 < spatial_count < EXPECTED_TOTAL_FEATURES

    featureserver_evidence.record(
        "CERT-QFLT-02",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        measured_count=spatial_count,
        notes=f"FeatureServer bbox filter returned {spatial_count} of {EXPECTED_TOTAL_FEATURES} features.",
    )


@pytest.mark.cert("CERT-GEOM-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_anchor_coordinates_match_fixture(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """Anchor feature coordinates returned via FeatureServer match the fixture within tolerance."""
    from qgis.core import QgsFeatureRequest

    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_anchor")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"

    matches = list(layer.getFeatures(QgsFeatureRequest().setFilterExpression("\"name\" = 'alpha'")))
    assert len(matches) == 1, f"Expected 1 alpha feature, got {len(matches)}"
    geom = matches[0].geometry()
    assert not geom.isNull(), "Alpha feature has null geometry."
    point = geom.asPoint()
    max_delta = max(abs(point.x() - EXPECTED_ALPHA_X), abs(point.y() - EXPECTED_ALPHA_Y))
    assert max_delta <= GEO_TOLERANCE, (
        f"Coordinate delta {max_delta} exceeded {GEO_TOLERANCE}: ({point.x()}, {point.y()})"
    )

    featureserver_evidence.record(
        "CERT-GEOM-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        measured_delta=max_delta,
        notes=f"Alpha at ({point.x()}, {point.y()}), delta={max_delta}.",
    )


@pytest.mark.cert("CERT-GEOM-02")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_layer_crs_matches_fixture(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """FeatureServer layer CRS matches EPSG:4326."""
    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_crs")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"
    auth_id = layer.crs().authid()
    assert auth_id in {f"EPSG:{EXPECTED_CRS_EPSG}", "OGC:CRS84"}, f"Unexpected CRS: {auth_id}"

    featureserver_evidence.record(
        "CERT-GEOM-02",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        notes=f"FeatureServer CRS: {auth_id}.",
    )


@pytest.mark.cert("CERT-ERRH-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_unknown_layer_is_rejected(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """Opening an unknown FeatureServer layer id produces an invalid QGIS layer."""
    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime, "999999"), "honua_fs_missing")
    assert not layer.isValid(), "Expected unknown FeatureServer layer 999999 to be invalid."

    featureserver_evidence.record(
        "CERT-ERRH-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        notes="Unknown FeatureServer layer id cleanly reported invalid by QGIS provider.",
    )


@pytest.mark.cert("CERT-RNDR-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_layer_renders_headless_png(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """Headless QGIS render of the FeatureServer vector layer draws visible pixels with zero errors."""
    started = time.monotonic()
    layer = _make_featureserver_layer(_feature_layer_url(pyqgis_runtime), "honua_fs_render")
    assert layer.isValid(), f"FeatureServer layer invalid: {layer.error().message()}"
    image = render_with_custom_painter(layer, "EPSG:3857")
    drawn = count_non_transparent_pixels(image)
    assert drawn > 0, "FeatureServer render via QgsMapRendererCustomPainterJob produced a blank image."

    featureserver_evidence.record(
        "CERT-RNDR-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        measured_count=drawn,
        notes=f"FeatureServer render drew {drawn} non-transparent pixels with zero errors.",
    )


@pytest.mark.cert("CERT-EDIT-01")
@pytest.mark.cert_protocol("featureserver")
def test_featureserver_round_trip_edit_on_scratch_layer(
    qgis_app,
    pyqgis_runtime: PyQgisCompatibilityRuntime,
    featureserver_evidence: CertificationEvidenceCollector,
) -> None:
    """Verify FeatureServer edit round-trip and clean restoration via QGIS reload."""
    started = time.monotonic()
    layer_url = _feature_layer_url(pyqgis_runtime, EDIT_SCRATCH_LAYER_ID)
    probe = _make_featureserver_layer(layer_url, "honua_fs_edit_probe")
    assert probe.isValid(), f"Scratch layer invalid: {probe.error().message()}"

    token = uuid.uuid4().hex[:8]
    marker = f"pyqgis-day1-add-{token}"
    updated = f"pyqgis-day1-upd-{token}"

    if probe.startEditing():
        probe.rollBack()
        mode = _run_native_qgis_edit_roundtrip(layer_url, marker, updated)
    else:
        mode = _run_apply_edits_with_qgis_reload(layer_url, marker, updated)

    featureserver_evidence.record(
        "CERT-EDIT-01",
        "pass",
        duration_ms=int((time.monotonic() - started) * 1000),
        notes=f"FeatureServer edit round-trip verified and restored ({mode}).",
    )
