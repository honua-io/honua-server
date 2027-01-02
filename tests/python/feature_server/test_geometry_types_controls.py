# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for FeatureServer geometry roundtrip and null-insert assertions."""
from __future__ import annotations

import pytest

from shared.geometry import GeometryGenerator
from shared.http_test_doubles import FakeHttpClient, FakeHttpResponse

from . import test_geometry_types


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS worker-reset fixture; these controls run in-process."""


def test_add_null_geometry_fails_when_server_rejects_insert() -> None:
    client = FakeHttpClient(
        post_responses=[
            FakeHttpResponse(
                200,
                {"addResults": [{"success": False, "error": {"code": 400, "description": "rejected"}}]},
            )
        ]
    )
    with pytest.raises(AssertionError):
        test_geometry_types.TestGeometryTypes().test_add_null_geometry(
            client, "svc", 1000
        )


def test_add_null_geometry_passes_when_insert_succeeds_and_stores_null() -> None:
    client = FakeHttpClient(
        post_responses=[FakeHttpResponse(200, {"addResults": [{"objectId": 5, "success": True}]})],
        get_responses=[FakeHttpResponse(200, {"features": [{"attributes": {"objectid": 5}, "geometry": None}]})],
    )
    test_geometry_types.TestGeometryTypes().test_add_null_geometry(
        client, "svc", 1000
    )


def test_roundtrip_fails_when_retrieved_geometry_changes_type() -> None:
    polygon_with_hole = GeometryGenerator().polygon_with_hole()
    client = FakeHttpClient(
        post_responses=[FakeHttpResponse(200, {"addResults": [{"objectId": 7, "success": True}]})],
        get_responses=[
            FakeHttpResponse(
                200,
                {
                    "type": "FeatureCollection",
                    "features": [{"type": "Feature", "geometry": {"type": "Point", "coordinates": [0.0, 0.0]}}],
                },
            )
        ],
    )
    with pytest.raises(AssertionError):
        test_geometry_types.TestGeometryTypes()._verify_geometry_roundtrip(
            client, "svc", 1000, polygon_with_hole
        )


def test_roundtrip_fails_when_hole_is_dropped() -> None:
    polygon_with_hole = GeometryGenerator().polygon_with_hole()
    outer_only = {"type": "Polygon", "coordinates": [polygon_with_hole.geojson["coordinates"][0]]}
    client = FakeHttpClient(
        post_responses=[FakeHttpResponse(200, {"addResults": [{"objectId": 8, "success": True}]})],
        get_responses=[
            FakeHttpResponse(
                200,
                {"type": "FeatureCollection", "features": [{"type": "Feature", "geometry": outer_only}]},
            )
        ],
    )
    with pytest.raises(AssertionError):
        test_geometry_types.TestGeometryTypes()._verify_geometry_roundtrip(
            client, "svc", 1000, polygon_with_hole
        )


def test_roundtrip_passes_for_equivalent_polygon_with_reversed_winding() -> None:
    polygon_with_hole = GeometryGenerator().polygon_with_hole()
    reversed_rings = {
        "type": "Polygon",
        "coordinates": [list(reversed(ring)) for ring in polygon_with_hole.geojson["coordinates"]],
    }
    client = FakeHttpClient(
        post_responses=[FakeHttpResponse(200, {"addResults": [{"objectId": 9, "success": True}]})],
        get_responses=[
            FakeHttpResponse(
                200,
                {"type": "FeatureCollection", "features": [{"type": "Feature", "geometry": reversed_rings}]},
            )
        ],
    )
    test_geometry_types.TestGeometryTypes()._verify_geometry_roundtrip(
        client, "svc", 1000, polygon_with_hole
    )


def _geometry_collection_client(add_result: dict[str, object]) -> FakeHttpClient:
    return FakeHttpClient(post_responses=[FakeHttpResponse(200, {"addResults": [add_result]})])


def test_geometry_collection_accepts_only_a_validation_rejection() -> None:
    suite = test_geometry_types.TestGeometryTypes()
    validation_rejection = {
        "success": False,
        "error": {"code": test_geometry_types.EDIT_VALIDATION_FAILED, "description": "Unsupported"},
    }
    suite.test_add_geometry_collection(
        _geometry_collection_client(validation_rejection), "svc", 1000, GeometryGenerator()
    )


@pytest.mark.parametrize(
    "add_result",
    [
        {"objectId": 10, "success": True},
        {"success": False, "error": {"code": 1000, "description": "Failed to add feature"}},
    ],
    ids=["accepted", "generic-failure"],
)
def test_geometry_collection_rejects_other_outcomes(add_result: dict[str, object]) -> None:
    suite = test_geometry_types.TestGeometryTypes()
    with pytest.raises(AssertionError):
        suite.test_add_geometry_collection(
            _geometry_collection_client(add_result), "svc", 1000, GeometryGenerator()
        )
