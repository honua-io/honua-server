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
FIXTURES_PATH = TESTS_PYTHON_ROOT.parent / "fixtures" / "geometry-fixtures.json"
FIXTURE_GEOMETRIES = json.loads(FIXTURES_PATH.read_text(encoding="utf-8"))["geometries"]


class _FakeResponse:
    def __init__(self, status_code: int, payload: dict[str, object]) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = str(payload)
        self.content = self.text.encode("utf-8")
        self.headers = {"content-type": "application/json"}

    def json(self) -> dict[str, object]:
        return self._payload


class _FakeHttpClient:
    def __init__(
        self,
        post_responses: list[_FakeResponse],
        get_responses: list[_FakeResponse] | None = None,
    ) -> None:
        self._post_responses = list(post_responses)
        self._get_responses = list(get_responses or [])

    def post(self, _url: str, *, data: dict[str, object]) -> _FakeResponse:
        del data
        return self._post_responses.pop(0)

    def get(self, _url: str, *, params: dict[str, object]) -> _FakeResponse:
        del params
        return self._get_responses.pop(0)


def _canonicalize_ring(ring: list[list[float]]) -> list[list[float]]:
    points = [list(pt) for pt in ring]
    if len(points) > 1 and points[0] == points[-1]:
        open_ring = points[:-1]
    else:
        open_ring = points
    forward = _rotate_to_min(open_ring)
    backward = _rotate_to_min(list(reversed(open_ring)))
    chosen = min(forward, backward)
    return chosen + [chosen[0]]


def _rotate_to_min(points: list[list[float]]) -> list[list[float]]:
    min_index = min(range(len(points)), key=lambda idx: tuple(points[idx]))
    return points[min_index:] + points[:min_index]


def _canonicalize_coords(geom_type: str, coords: object) -> object:
    if geom_type == "Polygon":
        exterior = _canonicalize_ring(coords[0])
        holes = sorted((_canonicalize_ring(ring) for ring in coords[1:]), key=lambda r: tuple(map(tuple, r)))
        return [exterior, *holes]
    if geom_type == "MultiPolygon":
        polys = [_canonicalize_coords("Polygon", poly) for poly in coords]
        return sorted(polys, key=lambda p: tuple(tuple(map(tuple, r)) for r in p))
    return coords


def _coords_close(left: object, right: object, tolerance: float) -> bool:
    if isinstance(left, (int, float)) and isinstance(right, (int, float)):
        return abs(float(left) - float(right)) <= tolerance
    if isinstance(left, list) and isinstance(right, list) and len(left) == len(right):
        return all(_coords_close(a, b, tolerance) for a, b in zip(left, right))
    return left == right


class _FakeShape:
    def __init__(self, geojson: dict[str, object], normalized: bool = False) -> None:
        self._geojson = geojson
        self.geom_type = str(geojson["type"])
        self.is_valid = True
        self.wkt = json.dumps(geojson)
        self._normalized = normalized

    def normalize(self) -> _FakeShape:
        if "coordinates" not in self._geojson:
            return _FakeShape(self._geojson, normalized=True)
        normalized_coords = _canonicalize_coords(self.geom_type, self._geojson["coordinates"])
        return _FakeShape({"type": self.geom_type, "coordinates": normalized_coords}, normalized=True)

    def equals_exact(self, other: _FakeShape, tolerance: float = 0.0) -> bool:
        if self.geom_type != other.geom_type:
            return False
        return _coords_close(self._geojson.get("coordinates"), other._geojson.get("coordinates"), tolerance)


class _FakeTestGeometry:
    def __init__(self, key: str) -> None:
        fixture = FIXTURE_GEOMETRIES[key]
        self.name = fixture["defaultName"]
        self.geojson = fixture["geojson"]
        self.geometry_type = fixture["geometryType"]

    def to_gsr_json(self) -> dict[str, object]:
        if self.geometry_type == "Point":
            x, y = self.geojson["coordinates"]
            return {"x": x, "y": y, "spatialReference": {"wkid": 4326}}
        if self.geometry_type == "Polygon":
            return {"rings": self.geojson["coordinates"], "spatialReference": {"wkid": 4326}}
        return {"x": -122.4194, "y": 37.7749, "spatialReference": {"wkid": 4326}}


class _FakeGeometryGenerator:
    def polygon_with_hole(self) -> _FakeTestGeometry:
        return _FakeTestGeometry("polygonWithHole")

    def geometry_collection(self) -> _FakeTestGeometry:
        return _FakeTestGeometry("geometryCollection")


class _StubMark:
    def __getattr__(self, _name: str):
        return _mark_decorator


def _mark_decorator(*args: object, **kwargs: object):
    if len(args) == 1 and callable(args[0]) and not kwargs:
        return args[0]
    return lambda fn: fn


def _stub_pytest_module() -> types.ModuleType:
    mod = types.ModuleType("pytest")
    mod.mark = _StubMark()
    mod.fixture = lambda *_a, **_kw: (lambda fn: fn)
    mod.skip = lambda msg="": (_ for _ in ()).throw(unittest.SkipTest(msg))
    return mod


def _stub_httpx_module() -> types.ModuleType:
    mod = types.ModuleType("httpx")
    mod.Client = object
    mod.Response = object
    return mod


def _stub_shapely_modules() -> dict[str, types.ModuleType]:
    shapely_mod = types.ModuleType("shapely")
    shapely_geom = types.ModuleType("shapely.geometry")
    shapely_geom.shape = lambda geojson: _FakeShape(geojson)
    return {"shapely": shapely_mod, "shapely.geometry": shapely_geom}


def _stub_shared_geometry() -> types.ModuleType:
    mod = types.ModuleType("shared.geometry")
    mod.GeometryGenerator = _FakeGeometryGenerator
    mod.TestGeometry = _FakeTestGeometry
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
def _load_geometry_types_module():
    stubs: dict[str, types.ModuleType] = {}
    for name, factory in (("pytest", _stub_pytest_module), ("httpx", _stub_httpx_module)):
        stub = _missing_module(name, factory)
        if stub is not None:
            stubs[name] = stub
    if _missing_module("shapely.geometry", lambda: types.ModuleType("shapely.geometry")) is not None:
        stubs.update(_stub_shapely_modules())
        stubs["shared.geometry"] = _stub_shared_geometry()

    with _sys_path_front(str(TESTS_PYTHON_ROOT)), mock.patch.dict(sys.modules, stubs):
        sys.modules.pop("feature_server.test_geometry_types", None)
        yield importlib.import_module("feature_server.test_geometry_types")


class GeometryTypesAssertionsTests(unittest.TestCase):
    def test_add_null_geometry_fails_when_server_rejects_insert(self) -> None:
        client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {"addResults": [{"success": False, "error": {"code": 400, "description": "rejected"}}]},
                )
            ]
        )

        with _load_geometry_types_module() as mod:
            with self.assertRaises(AssertionError):
                mod.TestGeometryTypes().test_add_null_geometry(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_add_null_geometry_passes_when_insert_succeeds_and_stores_null(self) -> None:
        client = _FakeHttpClient(
            post_responses=[_FakeResponse(200, {"addResults": [{"objectId": 5, "success": True}]})],
            get_responses=[_FakeResponse(200, {"features": [{"attributes": {"objectid": 5}, "geometry": None}]})],
        )

        with _load_geometry_types_module() as mod:
            mod.TestGeometryTypes().test_add_null_geometry(
                client, "svc", 1000, _FakeGeometryGenerator()
            )

    def test_roundtrip_fails_when_retrieved_geometry_changes_type(self) -> None:
        polygon_with_hole = _FakeGeometryGenerator().polygon_with_hole()
        client = _FakeHttpClient(
            post_responses=[_FakeResponse(200, {"addResults": [{"objectId": 7, "success": True}]})],
            get_responses=[
                _FakeResponse(
                    200,
                    {
                        "type": "FeatureCollection",
                        "features": [{"type": "Feature", "geometry": {"type": "Point", "coordinates": [0.0, 0.0]}}],
                    },
                )
            ],
        )

        with _load_geometry_types_module() as mod:
            with self.assertRaises(AssertionError):
                mod.TestGeometryTypes()._verify_geometry_roundtrip(
                    client, "svc", 1000, polygon_with_hole
                )

    def test_roundtrip_fails_when_hole_is_dropped_or_coordinates_shift(self) -> None:
        polygon_with_hole = _FakeGeometryGenerator().polygon_with_hole()
        outer_only = {
            "type": "Polygon",
            "coordinates": [polygon_with_hole.geojson["coordinates"][0]],
        }
        client = _FakeHttpClient(
            post_responses=[_FakeResponse(200, {"addResults": [{"objectId": 8, "success": True}]})],
            get_responses=[
                _FakeResponse(
                    200,
                    {
                        "type": "FeatureCollection",
                        "features": [{"type": "Feature", "geometry": outer_only}],
                    },
                )
            ],
        )

        with _load_geometry_types_module() as mod:
            with self.assertRaises(AssertionError):
                mod.TestGeometryTypes()._verify_geometry_roundtrip(
                    client, "svc", 1000, polygon_with_hole
                )

    def test_roundtrip_passes_for_equivalent_polygon_with_reversed_winding(self) -> None:
        polygon_with_hole = _FakeGeometryGenerator().polygon_with_hole()
        reversed_rings = {
            "type": "Polygon",
            "coordinates": [list(reversed(ring)) for ring in polygon_with_hole.geojson["coordinates"]],
        }
        client = _FakeHttpClient(
            post_responses=[_FakeResponse(200, {"addResults": [{"objectId": 9, "success": True}]})],
            get_responses=[
                _FakeResponse(
                    200,
                    {
                        "type": "FeatureCollection",
                        "features": [{"type": "Feature", "geometry": reversed_rings}],
                    },
                )
            ],
        )

        with _load_geometry_types_module() as mod:
            mod.TestGeometryTypes()._verify_geometry_roundtrip(
                client, "svc", 1000, polygon_with_hole
            )

    def test_geometry_collection_explicitly_requires_rejection_instead_of_skipping(self) -> None:
        rejected_client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {"addResults": [{"success": False, "error": {"code": 1000, "description": "Unsupported geometry"}}]},
                )
            ]
        )
        accepted_client = _FakeHttpClient(
            post_responses=[_FakeResponse(200, {"addResults": [{"objectId": 10, "success": True}]})],
            get_responses=[
                _FakeResponse(
                    200,
                    {
                        "type": "FeatureCollection",
                        "features": [
                            {"type": "Feature", "geometry": {"type": "Point", "coordinates": [-122.4194, 37.7749]}}
                        ],
                    },
                )
            ],
        )

        with _load_geometry_types_module() as mod:
            mod.TestGeometryTypes().test_add_geometry_collection(
                rejected_client, "svc", 1000, _FakeGeometryGenerator()
            )
            with self.assertRaises(AssertionError):
                mod.TestGeometryTypes().test_add_geometry_collection(
                    accepted_client, "svc", 1000, _FakeGeometryGenerator()
                )


if __name__ == "__main__":
    unittest.main()
