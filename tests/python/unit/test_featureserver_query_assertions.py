# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import contextlib
import importlib
import json
import sys
import types
import unittest
from pathlib import Path
from unittest import mock

TESTS_PYTHON_ROOT = Path(__file__).resolve().parents[1]


class _FakeResponse:
    def __init__(self, status_code: int, payload: dict[str, object]) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = json.dumps(payload)
        self.content = self.text.encode("utf-8")
        self.headers = {"content-type": "application/json"}

    def json(self) -> dict[str, object]:
        return self._payload


class _FakeHttpClient:
    def __init__(self, responses: list[_FakeResponse]) -> None:
        self._responses = list(responses)
        self.calls: list[tuple[str, dict[str, object]]] = []

    def get(self, url: str, *, params: dict[str, object]) -> _FakeResponse:
        self.calls.append((url, params))
        return self._responses.pop(0)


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


class _StubMark:
    def __getattr__(self, _name: str):
        return _mark_decorator


def _mark_decorator(*args: object, **kwargs: object):
    if len(args) == 1 and callable(args[0]) and not kwargs:
        return args[0]
    return lambda fn: fn


class _Approx:
    def __init__(self, expected: float, abs: float = 1e-6) -> None:
        self._expected = expected
        self._abs = abs

    def __eq__(self, other: object) -> bool:
        return isinstance(other, (int, float)) and not isinstance(other, bool) and abs(other - self._expected) <= self._abs


def _stub_pytest_module() -> types.ModuleType:
    mod = types.ModuleType("pytest")
    mod.mark = _StubMark()
    mod.fixture = lambda *_a, **_kw: (lambda fn: fn)
    mod.approx = lambda expected, abs=1e-6: _Approx(expected, abs=abs)
    return mod


def _stub_httpx_module() -> types.ModuleType:
    mod = types.ModuleType("httpx")
    mod.Client = object
    mod.Response = object
    return mod


def _stub_pyproj_module() -> types.ModuleType:
    mod = types.ModuleType("pyproj")
    mod.Transformer = object
    return mod


def _stub_shapely_modules() -> dict[str, types.ModuleType]:
    shapely_mod = types.ModuleType("shapely")
    shapely_geom = types.ModuleType("shapely.geometry")
    shapely_geom.shape = lambda _g: types.SimpleNamespace(is_valid=True)
    return {"shapely": shapely_mod, "shapely.geometry": shapely_geom}


def _stub_shared_geometry() -> types.ModuleType:
    mod = types.ModuleType("shared.geometry")
    mod.GeometryGenerator = _FakeGeometryGenerator
    return mod


def _missing_module(name: str, factory) -> types.ModuleType | None:
    if name in sys.modules:
        return None
    try:
        importlib.import_module(name)
    except ModuleNotFoundError:
        return factory()
    return None


@contextlib.contextmanager
def _sys_path_front(entry: str):
    sys.path.insert(0, entry)
    try:
        yield
    finally:
        if entry in sys.path:
            sys.path.remove(entry)


@contextlib.contextmanager
def _load_module(module_name: str):
    stubs: dict[str, types.ModuleType] = {}
    for name, factory in (
        ("pytest", _stub_pytest_module),
        ("httpx", _stub_httpx_module),
        ("pyproj", _stub_pyproj_module),
    ):
        stub = _missing_module(name, factory)
        if stub is not None:
            stubs[name] = stub
    if _missing_module("shapely.geometry", lambda: types.ModuleType("shapely.geometry")) is not None:
        stubs.update(_stub_shapely_modules())
        stubs["shared.geometry"] = _stub_shared_geometry()

    with _sys_path_front(str(TESTS_PYTHON_ROOT)), mock.patch.dict(sys.modules, stubs):
        sys.modules.pop(module_name, None)
        yield importlib.import_module(module_name)


class TestQueryAssertions(unittest.TestCase):
    def test_output_and_pagination_reject_errors_and_empty_results(self) -> None:
        with _load_module("feature_server.test_query") as mod:
            error_resp = _FakeResponse(200, {"error": {"code": 500, "message": "boom"}})
            empty_resp = _FakeResponse(200, {"features": []})
            with self.assertRaises(AssertionError):
                mod.TestQueryOutput().test_query_out_fields_all(_FakeHttpClient([error_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryOutput().test_query_out_fields_all(_FakeHttpClient([empty_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryPagination().test_query_result_record_count(_FakeHttpClient([empty_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryGeometry().test_query_geometries_valid(_FakeHttpClient([empty_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryGeometry().test_query_gsr_geometry_format(_FakeHttpClient([empty_resp]), "svc", 1000)

    def test_result_offset_handles_zero_objectid_without_falsy_fallback(self) -> None:
        page1 = _FakeResponse(
            200,
            {"features": [{"attributes": {"OBJECTID": 0, "id": 99}}, {"attributes": {"OBJECTID": 1, "id": 98}}]},
        )
        overlap = _FakeResponse(
            200,
            {"features": [{"attributes": {"OBJECTID": 0, "id": 77}}, {"attributes": {"OBJECTID": 2, "id": 76}}]},
        )
        disjoint = _FakeResponse(
            200,
            {"features": [{"attributes": {"OBJECTID": 2, "id": 99}}, {"attributes": {"OBJECTID": 3, "id": 98}}]},
        )

        with _load_module("feature_server.test_query") as mod:
            with self.assertRaises(AssertionError):
                mod.TestQueryPagination().test_query_result_offset(_FakeHttpClient([page1, overlap]), "svc", 1000)
            mod.TestQueryPagination().test_query_result_offset(_FakeHttpClient([page1, disjoint]), "svc", 1000)


class TestQueryAdvancedAssertions(unittest.TestCase):
    def test_order_by_tests_reject_ignored_sorting_and_short_results(self) -> None:
        insertion_names = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "lambda"]
        insertion_features = [{"attributes": {"name": n, "count": i + 1, "status": "active" if i % 2 == 0 else "inactive"}} for i, n in enumerate(insertion_names)]
        single_feature = [{"attributes": {"name": "alpha", "count": 1, "status": "active"}}]

        with _load_module("feature_server.test_query_advanced") as mod:
            order_tests = mod.TestQueryOrderBy()
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_asc(_FakeHttpClient([_FakeResponse(200, {"features": insertion_features})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_asc(_FakeHttpClient([_FakeResponse(200, {"features": single_feature})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_desc(_FakeHttpClient([_FakeResponse(200, {"features": insertion_features})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                order_tests.test_query_order_by_multiple_fields(_FakeHttpClient([_FakeResponse(200, {"features": insertion_features})]), "svc", 1000)

    def test_out_sr_3857_rejects_unprojected_wgs84_coordinates(self) -> None:
        unprojected = {
            "spatialReference": {"wkid": 3857},
            "features": [{"attributes": {"name": "alpha"}, "geometry": {"x": -122.4194, "y": 37.7749}}],
        }
        with _load_module("feature_server.test_query_advanced") as mod:
            with self.assertRaises(AssertionError):
                mod.TestQuerySpatialReference().test_query_out_sr_3857(
                    _FakeHttpClient([_FakeResponse(200, unprojected)]), "svc", 1000
                )

    def test_out_sr_4326_rejects_missing_spatial_reference(self) -> None:
        missing_sr = {"features": [{"attributes": {"name": "alpha"}, "geometry": {"x": -122.4194, "y": 37.7749}}]}
        with _load_module("feature_server.test_query_advanced") as mod:
            with self.assertRaises(AssertionError):
                mod.TestQuerySpatialReference().test_query_out_sr_4326(
                    _FakeHttpClient([_FakeResponse(200, missing_sr)]), "svc", 1000
                )

    def test_special_outputs_reject_missing_requested_keys(self) -> None:
        with _load_module("feature_server.test_query_advanced") as mod:
            special = mod.TestQuerySpecialOutputs()
            with self.assertRaises(AssertionError):
                special.test_query_return_extent_only(_FakeHttpClient([_FakeResponse(200, {"features": []})]), "svc", 1000)
            with self.assertRaises(AssertionError):
                special.test_query_return_ids_only(_FakeHttpClient([_FakeResponse(200, {"objectIdFieldName": "objectid"})]), "svc", 1000)

            centroid_client = _FakeHttpClient([
                _FakeResponse(200, {"id": 1500, "geometryType": "esriGeometryPolygon"}),
                _FakeResponse(200, {"features": [{"attributes": {"name": "centroid_polygon"}, "geometry": {"rings": []}}]}),
                _FakeResponse(200, {"error": {"code": 404}}),
            ])
            with self.assertRaises(AssertionError):
                special.test_query_return_centroid(centroid_client, _FakePostGIS(), "worker_gw0", "svc", 1000)

    def test_format_json_and_distinct_reject_errors_and_duplicates(self) -> None:
        error_resp = _FakeResponse(200, {"error": {"code": 500, "message": "err"}})
        duplicate_distinct = _FakeResponse(
            200,
            {
                "features": [
                    {"attributes": {"status": "active"}},
                    {"attributes": {"status": "active"}},
                    {"attributes": {"status": "inactive"}},
                ]
            },
        )
        with _load_module("feature_server.test_query_advanced") as mod:
            with self.assertRaises(AssertionError):
                mod.TestQueryFormats().test_query_format_json(_FakeHttpClient([error_resp]), "svc", 1000)
            with self.assertRaises(AssertionError):
                mod.TestQueryDistinct().test_query_return_distinct_values(_FakeHttpClient([duplicate_distinct]), "svc", 1000)


class TestQueryMatrixDistanceAssertions(unittest.TestCase):
    def test_distance_matrix_rejects_unit_invariant_counts(self) -> None:
        all_nine = _FakeResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(9)]})
        with _load_module("feature_server.test_query_matrix") as mod:
            client = _FakeHttpClient([all_nine])
            with self.assertRaises(AssertionError):
                mod.TestSpatialRelMatrix().test_query_spatial_rel_distance(
                    client, "svc", 1000, _FakeGeometryGenerator(), "withinDistance", "esriSRUnit_Foot"
                )
            sent_geom = json.loads(client.calls[0][1]["geometry"])
            self.assertNotEqual((sent_geom["x"], sent_geom["y"]), (-122.4194, 37.7749))

    def test_distance_matrix_passes_for_expected_per_unit_counts(self) -> None:
        with _load_module("feature_server.test_query_matrix") as mod:
            matrix = mod.TestSpatialRelMatrix()
            for unit, expected_within in (
                ("esriSRUnit_Foot", 0),
                ("esriSRUnit_Meter", 1),
                ("esriSRUnit_Kilometer", 6),
                ("esriSRUnit_StatuteMile", 8),
            ):
                within_resp = _FakeResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(expected_within)]})
                beyond_resp = _FakeResponse(200, {"features": [{"attributes": {"objectid": i}} for i in range(9 - expected_within)]})
                matrix.test_query_spatial_rel_distance(_FakeHttpClient([within_resp]), "svc", 1000, _FakeGeometryGenerator(), "withinDistance", unit)
                matrix.test_query_spatial_rel_distance(_FakeHttpClient([beyond_resp]), "svc", 1000, _FakeGeometryGenerator(), "beyondDistance", unit)


if __name__ == "__main__":
    unittest.main()
