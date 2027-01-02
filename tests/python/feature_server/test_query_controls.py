# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for FeatureServer query, sorting, projection, and distance assertions."""
from __future__ import annotations

import json

import pytest

from shared.geometry import GeometryGenerator
from shared.http_test_doubles import FakeHttpClient, FakeHttpResponse

from . import test_query, test_query_advanced, test_query_matrix
from ._polygon_centroid_layer import PolygonCentroidLayer


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS worker-reset fixture; these controls run in-process."""


class _FakeConnection:
    def execute(self, _sql: str, _params: object = None) -> None:
        pass

    def commit(self) -> None:
        pass

    def __enter__(self) -> _FakeConnection:
        return self

    def __exit__(self, *_args: object) -> None:
        pass


class _FakePostGIS:
    def get_connection(self, _schema: str | None = None) -> _FakeConnection:
        return _FakeConnection()

    def seed_metadata_v2_snapshot(self, schema: str | None = None) -> None:
        del schema


class _FakeTestData:
    def __init__(self) -> None:
        self.fixture = _FakePostGIS()
        self.schema = "worker_gw0"


def test_output_and_pagination_reject_errors_and_empty_results() -> None:
    error_resp = FakeHttpResponse(200, {"error": {"code": 500, "message": "boom"}})
    empty_resp = FakeHttpResponse(200, {"features": []})
    with pytest.raises(AssertionError):
        test_query.TestQueryOutput().test_query_out_fields_all(FakeHttpClient(get_responses=[error_resp]), "svc", 1000)
    with pytest.raises(AssertionError):
        test_query.TestQueryOutput().test_query_out_fields_all(FakeHttpClient(get_responses=[empty_resp]), "svc", 1000)
    with pytest.raises(AssertionError):
        test_query.TestQueryPagination().test_query_result_record_count(
            FakeHttpClient(get_responses=[empty_resp]), "svc", 1000
        )
    with pytest.raises(AssertionError):
        test_query.TestQueryGeometry().test_query_geometries_valid(
            FakeHttpClient(get_responses=[empty_resp]), "svc", 1000
        )
    with pytest.raises(AssertionError):
        test_query.TestQueryGeometry().test_query_gsr_geometry_format(
            FakeHttpClient(get_responses=[empty_resp]), "svc", 1000
        )


def test_result_offset_handles_zero_objectid_without_falsy_fallback() -> None:
    page1 = FakeHttpResponse(
        200,
        {"features": [{"attributes": {"OBJECTID": 0, "id": 99}}, {"attributes": {"OBJECTID": 1, "id": 98}}]},
    )
    overlap = FakeHttpResponse(
        200,
        {"features": [{"attributes": {"OBJECTID": 0, "id": 77}}, {"attributes": {"OBJECTID": 2, "id": 76}}]},
    )
    disjoint = FakeHttpResponse(
        200,
        {"features": [{"attributes": {"OBJECTID": 2, "id": 99}}, {"attributes": {"OBJECTID": 3, "id": 98}}]},
    )
    with pytest.raises(AssertionError):
        test_query.TestQueryPagination().test_query_result_offset(
            FakeHttpClient(get_responses=[page1, overlap]), "svc", 1000
        )
    test_query.TestQueryPagination().test_query_result_offset(
        FakeHttpClient(get_responses=[page1, disjoint]), "svc", 1000
    )


def test_order_by_tests_reject_ignored_sorting_and_short_results() -> None:
    names = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "lambda"]
    insertion = [
        {"attributes": {"name": name, "count": idx + 1, "status": "active" if idx % 2 == 0 else "inactive"}}
        for idx, name in enumerate(names)
    ]
    single = [{"attributes": {"name": "alpha", "count": 1, "status": "active"}}]
    order_tests = test_query_advanced.TestQueryOrderBy()
    with pytest.raises(AssertionError):
        order_tests.test_query_order_by_asc(FakeHttpClient(get_responses=[FakeHttpResponse(200, {"features": insertion})]), "svc", 1000)
    with pytest.raises(AssertionError):
        order_tests.test_query_order_by_asc(FakeHttpClient(get_responses=[FakeHttpResponse(200, {"features": single})]), "svc", 1000)
    with pytest.raises(AssertionError):
        order_tests.test_query_order_by_desc(FakeHttpClient(get_responses=[FakeHttpResponse(200, {"features": insertion})]), "svc", 1000)
    with pytest.raises(AssertionError):
        order_tests.test_query_order_by_multiple_fields(FakeHttpClient(get_responses=[FakeHttpResponse(200, {"features": insertion})]), "svc", 1000)


def test_out_sr_tests_reject_missing_sr_and_unprojected_coords() -> None:
    unprojected = {
        "spatialReference": {"wkid": 3857},
        "features": [{"attributes": {"name": "alpha"}, "geometry": {"x": -122.4194, "y": 37.7749}}],
    }
    missing_sr = {"features": [{"attributes": {"name": "alpha"}, "geometry": {"x": -122.4194, "y": 37.7749}}]}
    sr_tests = test_query_advanced.TestQuerySpatialReference()
    with pytest.raises(AssertionError):
        sr_tests.test_query_out_sr_3857(FakeHttpClient(get_responses=[FakeHttpResponse(200, unprojected)]), "svc", 1000)
    with pytest.raises(AssertionError):
        sr_tests.test_query_out_sr_4326(FakeHttpClient(get_responses=[FakeHttpResponse(200, missing_sr)]), "svc", 1000)


def test_special_outputs_reject_missing_requested_keys() -> None:
    special = test_query_advanced.TestQuerySpecialOutputs()
    with pytest.raises(AssertionError):
        special.test_query_return_extent_only(FakeHttpClient(get_responses=[FakeHttpResponse(200, {"count": 10})]), "svc", 1000)
    declared_world_extent = {"extent": {"xmin": -180.0, "ymin": -90.0, "xmax": 180.0, "ymax": 90.0}}
    with pytest.raises(AssertionError):
        special.test_query_return_extent_only(FakeHttpClient(get_responses=[FakeHttpResponse(200, declared_world_extent)]), "svc", 1000)
    seeded_extent = {"extent": {"xmin": -122.4194, "ymin": 37.7749, "xmax": -122.3794, "ymax": 37.8149}}
    special.test_query_return_extent_only(FakeHttpClient(get_responses=[FakeHttpResponse(200, seeded_extent)]), "svc", 1000)
    with pytest.raises(AssertionError):
        special.test_query_return_ids_only(FakeHttpClient(get_responses=[FakeHttpResponse(200, {"objectIdFieldName": "objectid"})]), "svc", 1000)

    layer = PolygonCentroidLayer(_FakeTestData(), "svc", 1500)
    centroid_client = FakeHttpClient(
        get_responses=[
            FakeHttpResponse(200, {"features": [{"attributes": {"name": "centroid_polygon"}, "geometry": {"rings": []}}]}),
        ]
    )
    with pytest.raises(AssertionError):
        special.test_query_return_centroid(centroid_client, layer)


def test_format_json_and_distinct_reject_errors_and_duplicates() -> None:
    error_resp = FakeHttpResponse(200, {"error": {"code": 500, "message": "err"}})
    duplicate_distinct = FakeHttpResponse(
        200,
        {
            "features": [
                {"attributes": {"status": "active"}},
                {"attributes": {"status": "active"}},
                {"attributes": {"status": "inactive"}},
            ]
        },
    )
    with pytest.raises(AssertionError):
        test_query_advanced.TestQueryFormats().test_query_format_json(
            FakeHttpClient(get_responses=[error_resp]), "svc", 1000
        )
    with pytest.raises(AssertionError):
        test_query_advanced.TestQueryDistinct().test_query_return_distinct_values(
            FakeHttpClient(get_responses=[duplicate_distinct]), "svc", 1000
        )


def test_distance_matrix_rejects_unit_invariant_counts() -> None:
    all_nine = FakeHttpResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(9)]})
    client = FakeHttpClient(get_responses=[all_nine])
    with pytest.raises(AssertionError):
        test_query_matrix.TestSpatialRelMatrix().test_query_spatial_rel_distance(
            client, "svc", 1000, GeometryGenerator(), "withinDistance", "esriSRUnit_Foot"
        )
    sent_geom = json.loads(client.get_calls[0][1]["geometry"])
    assert (sent_geom["x"], sent_geom["y"]) != (-122.4194, 37.7749)


@pytest.mark.parametrize(
    "unit,expected_within",
    [
        ("esriSRUnit_Foot", 0),
        ("esriSRUnit_Meter", 1),
        ("esriSRUnit_Kilometer", 6),
        ("esriSRUnit_StatuteMile", 8),
    ],
)
def test_distance_matrix_passes_for_expected_per_unit_counts(unit: str, expected_within: int) -> None:
    matrix = test_query_matrix.TestSpatialRelMatrix()
    within_resp = FakeHttpResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(expected_within)]})
    beyond_resp = FakeHttpResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(9 - expected_within)]})
    matrix.test_query_spatial_rel_distance(
        FakeHttpClient(get_responses=[within_resp]), "svc", 1000, GeometryGenerator(), "withinDistance", unit
    )
    matrix.test_query_spatial_rel_distance(
        FakeHttpClient(get_responses=[beyond_resp]), "svc", 1000, GeometryGenerator(), "beyondDistance", unit
    )
