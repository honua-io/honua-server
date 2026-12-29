# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import json
import sys
import types
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _featureserver_assertion_stubs import (
    FakeHttpClient,
    FakeResponse,
    load_feature_server_module,
    missing_module,
)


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


class _FakePoint:
    def __init__(self, lon: float = -122.4194, lat: float = 37.7749) -> None:
        self.lon = lon
        self.lat = lat

    def to_gsr_json(self) -> dict[str, object]:
        return {"x": self.lon, "y": self.lat, "spatialReference": {"wkid": 4326}}


class _FakeGeometryGenerator:
    def point(self, _name: str = "pt", lon: float | None = None, lat: float | None = None) -> _FakePoint:
        return _FakePoint(
            lon=-122.4194 if lon is None else lon,
            lat=37.7749 if lat is None else lat,
        )


def _extra_stubs() -> dict[str, types.ModuleType]:
    if missing_module("shapely.geometry", lambda: types.ModuleType("shapely.geometry")) is None:
        return {}
    shapely_mod = types.ModuleType("shapely")
    shapely_geom = types.ModuleType("shapely.geometry")
    shapely_geom.shape = lambda _g: types.SimpleNamespace(is_valid=True)
    shared_geom = types.ModuleType("shared.geometry")
    shared_geom.GeometryGenerator = _FakeGeometryGenerator
    return {
        "shapely": shapely_mod,
        "shapely.geometry": shapely_geom,
        "shared.geometry": shared_geom,
    }


class TestQueryAssertions(unittest.TestCase):
    def test_output_and_pagination_reject_errors_and_empty_results(self) -> None:
        with load_feature_server_module("feature_server.test_query", _extra_stubs()) as mod:
            error_resp = FakeResponse(200, {"error": {"code": 500, "message": "boom"}})
            empty_resp = FakeResponse(200, {"features": []})
            with self.assertRaises(AssertionError):
                mod.TestQueryOutput().test_query_out_fields_all(FakeHttpClient(get_responses=[error_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryOutput().test_query_out_fields_all(FakeHttpClient(get_responses=[empty_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryPagination().test_query_result_record_count(
                    FakeHttpClient(get_responses=[empty_resp]), "svc", 1000
                )
            with self.assertRaises(AssertionError):
                mod.TestQueryGeometry().test_query_geometries_valid(FakeHttpClient(get_responses=[empty_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryGeometry().test_query_gsr_geometry_format(
                    FakeHttpClient(get_responses=[empty_resp]), "svc", 1000
                )

    def test_result_offset_handles_zero_objectid_without_falsy_fallback(self) -> None:
        page1 = FakeResponse(
            200,
            {"features": [{"attributes": {"OBJECTID": 0, "id": 99}}, {"attributes": {"OBJECTID": 1, "id": 98}}]},
        )
        overlap = FakeResponse(
            200,
            {"features": [{"attributes": {"OBJECTID": 0, "id": 77}}, {"attributes": {"OBJECTID": 2, "id": 76}}]},
        )
        disjoint = FakeResponse(
            200,
            {"features": [{"attributes": {"OBJECTID": 2, "id": 99}}, {"attributes": {"OBJECTID": 3, "id": 98}}]},
        )

        with load_feature_server_module("feature_server.test_query", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestQueryPagination().test_query_result_offset(
                    FakeHttpClient(get_responses=[page1, overlap]), "svc", 1000
                )
            mod.TestQueryPagination().test_query_result_offset(
                FakeHttpClient(get_responses=[page1, disjoint]), "svc", 1000
            )


class TestQueryAdvancedAssertions(unittest.TestCase):
    def test_order_by_tests_reject_ignored_sorting_and_short_results(self) -> None:
        names = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "lambda"]
        insertion = [
            {"attributes": {"name": name, "count": idx + 1, "status": "active" if idx % 2 == 0 else "inactive"}}
            for idx, name in enumerate(names)
        ]
        single = [{"attributes": {"name": "alpha", "count": 1, "status": "active"}}]

        with load_feature_server_module("feature_server.test_query_advanced", _extra_stubs()) as mod:
            order_tests = mod.TestQueryOrderBy()
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_asc(FakeHttpClient(get_responses=[FakeResponse(200, {"features": insertion})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_asc(FakeHttpClient(get_responses=[FakeResponse(200, {"features": single})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_desc(FakeHttpClient(get_responses=[FakeResponse(200, {"features": insertion})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_multiple_fields(FakeHttpClient(get_responses=[FakeResponse(200, {"features": insertion})]), "svc", 1000)

    def test_out_sr_tests_reject_missing_sr_and_unprojected_coords(self) -> None:
        unprojected = {
            "spatialReference": {"wkid": 3857},
            "features": [{"attributes": {"name": "alpha"}, "geometry": {"x": -122.4194, "y": 37.7749}}],
        }
        missing_sr = {"features": [{"attributes": {"name": "alpha"}, "geometry": {"x": -122.4194, "y": 37.7749}}]}
        with load_feature_server_module("feature_server.test_query_advanced", _extra_stubs()) as mod:
            sr_tests = mod.TestQuerySpatialReference()
            with self.assertRaises(AssertionError):
                sr_tests.test_query_out_sr_3857(FakeHttpClient(get_responses=[FakeResponse(200, unprojected)]), "svc", 1000)
            with self.assertRaises(AssertionError):
                sr_tests.test_query_out_sr_4326(FakeHttpClient(get_responses=[FakeResponse(200, missing_sr)]), "svc", 1000)

    def test_special_outputs_reject_missing_requested_keys(self) -> None:
        with load_feature_server_module("feature_server.test_query_advanced", _extra_stubs()) as mod:
            special = mod.TestQuerySpecialOutputs()
            with self.assertRaises(AssertionError):
                special.test_query_return_extent_only(FakeHttpClient(get_responses=[FakeResponse(200, {"features": []})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                special.test_query_return_ids_only(FakeHttpClient(get_responses=[FakeResponse(200, {"objectIdFieldName": "objectid"})]), "svc", 1000)

            layer = mod._PolygonCentroidLayer(_FakeTestData(), "svc", 1500)
            centroid_client = FakeHttpClient(
                get_responses=[
                    FakeResponse(200, {"id": 1500, "geometryType": "esriGeometryPolygon"}),
                    FakeResponse(200, {"features": [{"attributes": {"name": "centroid_polygon"}, "geometry": {"rings": []}}]}),
                    FakeResponse(200, {"error": {"code": 404}}),
                ]
            )
            with self.assertRaises(AssertionError):
                special.test_query_return_centroid(centroid_client, layer)

    def test_format_json_and_distinct_reject_errors_and_duplicates(self) -> None:
        error_resp = FakeResponse(200, {"error": {"code": 500, "message": "err"}})
        duplicate_distinct = FakeResponse(
            200,
            {
                "features": [
                    {"attributes": {"status": "active"}},
                    {"attributes": {"status": "active"}},
                    {"attributes": {"status": "inactive"}},
                ]
            },
        )
        with load_feature_server_module("feature_server.test_query_advanced", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestQueryFormats().test_query_format_json(FakeHttpClient(get_responses=[error_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryDistinct().test_query_return_distinct_values(
                    FakeHttpClient(get_responses=[duplicate_distinct]), "svc", 1000
                )


class TestQueryMatrixDistanceAssertions(unittest.TestCase):
    def test_distance_matrix_rejects_unit_invariant_counts(self) -> None:
        all_nine = FakeResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(9)]})
        with load_feature_server_module("feature_server.test_query_matrix", _extra_stubs()) as mod:
            client = FakeHttpClient(get_responses=[all_nine])
            with self.assertRaises(AssertionError):
                mod.TestSpatialRelMatrix().test_query_spatial_rel_distance(
                    client, "svc", 1000, _FakeGeometryGenerator(), "withinDistance", "esriSRUnit_Foot"
                )
            sent_geom = json.loads(client.get_calls[0][1]["geometry"])
            self.assertNotEqual((sent_geom["x"], sent_geom["y"]), (-122.4194, 37.7749))

    def test_distance_matrix_passes_for_expected_per_unit_counts(self) -> None:
        with load_feature_server_module("feature_server.test_query_matrix", _extra_stubs()) as mod:
            matrix = mod.TestSpatialRelMatrix()
            for unit, expected_within in (
                ("esriSRUnit_Foot", 0),
                ("esriSRUnit_Meter", 1),
                ("esriSRUnit_Kilometer", 6),
                ("esriSRUnit_StatuteMile", 8),
            ):
                within_resp = FakeResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(expected_within)]})
                beyond_resp = FakeResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(9 - expected_within)]})
                matrix.test_query_spatial_rel_distance(
                    FakeHttpClient(get_responses=[within_resp]), "svc", 1000, _FakeGeometryGenerator(), "withinDistance", unit
                )
                matrix.test_query_spatial_rel_distance(
                    FakeHttpClient(get_responses=[beyond_resp]), "svc", 1000, _FakeGeometryGenerator(), "beyondDistance", unit
                )


if __name__ == "__main__":
    unittest.main()
