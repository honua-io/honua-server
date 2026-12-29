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
    TESTS_PYTHON_ROOT,
    FakeHttpClient,
    FakeResponse,
    load_feature_server_module,
    missing_module,
)

FIXTURES_PATH = TESTS_PYTHON_ROOT.parent / "fixtures" / "geometry-fixtures.json"
FIXTURE_GEOMETRIES = json.loads(FIXTURES_PATH.read_text(encoding="utf-8"))["geometries"]


def _rotate_to_min(points: list[list[float]]) -> list[list[float]]:
    min_index = min(range(len(points)), key=lambda idx: tuple(points[idx]))
    return points[min_index:] + points[:min_index]


def _canonicalize_ring(ring: list[list[float]]) -> list[list[float]]:
    points = [list(pt) for pt in ring]
    open_ring = points[:-1] if len(points) > 1 and points[0] == points[-1] else points
    chosen = min(_rotate_to_min(open_ring), _rotate_to_min(list(reversed(open_ring))))
    return chosen + [chosen[0]]


def _canonicalize_coords(geom_type: str, coords: object) -> object:
    if geom_type == "Polygon":
        exterior = _canonicalize_ring(coords[0])
        holes = sorted((_canonicalize_ring(r) for r in coords[1:]), key=lambda r: tuple(map(tuple, r)))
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
    def __init__(self, geojson: dict[str, object]) -> None:
        self._geojson = geojson
        self.geom_type = str(geojson["type"])
        self.is_valid = True
        self.wkt = json.dumps(geojson)

    def normalize(self) -> _FakeShape:
        if "coordinates" not in self._geojson:
            return _FakeShape(self._geojson)
        normalized_coords = _canonicalize_coords(self.geom_type, self._geojson["coordinates"])
        return _FakeShape({"type": self.geom_type, "coordinates": normalized_coords})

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
        if self.geometry_type == "Polygon":
            return {"rings": self.geojson["coordinates"], "spatialReference": {"wkid": 4326}}
        return {"x": -122.4194, "y": 37.7749, "spatialReference": {"wkid": 4326}}


class _FakeGeometryGenerator:
    def polygon_with_hole(self) -> _FakeTestGeometry:
        return _FakeTestGeometry("polygonWithHole")

    def geometry_collection(self) -> _FakeTestGeometry:
        return _FakeTestGeometry("geometryCollection")


def _extra_stubs() -> dict[str, types.ModuleType]:
    if missing_module("shapely.geometry", lambda: types.ModuleType("shapely.geometry")) is None:
        return {}
    shapely_mod = types.ModuleType("shapely")
    shapely_geom = types.ModuleType("shapely.geometry")
    shapely_geom.shape = lambda geojson: _FakeShape(geojson)
    shared_geom = types.ModuleType("shared.geometry")
    shared_geom.GeometryGenerator = _FakeGeometryGenerator
    shared_geom.TestGeometry = _FakeTestGeometry
    return {
        "shapely": shapely_mod,
        "shapely.geometry": shapely_geom,
        "shared.geometry": shared_geom,
    }


class GeometryTypesAssertionsTests(unittest.TestCase):
    def test_add_null_geometry_fails_when_server_rejects_insert(self) -> None:
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {"addResults": [{"success": False, "error": {"code": 400, "description": "rejected"}}]},
                )
            ]
        )

        with load_feature_server_module("feature_server.test_geometry_types", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestGeometryTypes().test_add_null_geometry(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_add_null_geometry_passes_when_insert_succeeds_and_stores_null(self) -> None:
        client = FakeHttpClient(
            post_responses=[FakeResponse(200, {"addResults": [{"objectId": 5, "success": True}]})],
            get_responses=[FakeResponse(200, {"features": [{"attributes": {"objectid": 5}, "geometry": None}]})],
        )

        with load_feature_server_module("feature_server.test_geometry_types", _extra_stubs()) as mod:
            mod.TestGeometryTypes().test_add_null_geometry(
                client, "svc", 1000, _FakeGeometryGenerator()
            )

    def test_roundtrip_fails_when_retrieved_geometry_changes_type(self) -> None:
        polygon_with_hole = _FakeGeometryGenerator().polygon_with_hole()
        client = FakeHttpClient(
            post_responses=[FakeResponse(200, {"addResults": [{"objectId": 7, "success": True}]})],
            get_responses=[
                FakeResponse(
                    200,
                    {
                        "type": "FeatureCollection",
                        "features": [{"type": "Feature", "geometry": {"type": "Point", "coordinates": [0.0, 0.0]}}],
                    },
                )
            ],
        )

        with load_feature_server_module("feature_server.test_geometry_types", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestGeometryTypes()._verify_geometry_roundtrip(
                    client, "svc", 1000, polygon_with_hole
                )

    def test_roundtrip_fails_when_hole_is_dropped_or_coordinates_shift(self) -> None:
        polygon_with_hole = _FakeGeometryGenerator().polygon_with_hole()
        outer_only = {"type": "Polygon", "coordinates": [polygon_with_hole.geojson["coordinates"][0]]}
        client = FakeHttpClient(
            post_responses=[FakeResponse(200, {"addResults": [{"objectId": 8, "success": True}]})],
            get_responses=[
                FakeResponse(
                    200,
                    {"type": "FeatureCollection", "features": [{"type": "Feature", "geometry": outer_only}]},
                )
            ],
        )

        with load_feature_server_module("feature_server.test_geometry_types", _extra_stubs()) as mod:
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
        client = FakeHttpClient(
            post_responses=[FakeResponse(200, {"addResults": [{"objectId": 9, "success": True}]})],
            get_responses=[
                FakeResponse(
                    200,
                    {"type": "FeatureCollection", "features": [{"type": "Feature", "geometry": reversed_rings}]},
                )
            ],
        )

        with load_feature_server_module("feature_server.test_geometry_types", _extra_stubs()) as mod:
            mod.TestGeometryTypes()._verify_geometry_roundtrip(
                client, "svc", 1000, polygon_with_hole
            )

    def test_geometry_collection_explicitly_requires_rejection_instead_of_skipping(self) -> None:
        rejected_client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {"addResults": [{"success": False, "error": {"code": 1000, "description": "Unsupported"}}]},
                )
            ]
        )
        accepted_client = FakeHttpClient(
            post_responses=[FakeResponse(200, {"addResults": [{"objectId": 10, "success": True}]})]
        )

        with load_feature_server_module("feature_server.test_geometry_types", _extra_stubs()) as mod:
            mod.TestGeometryTypes().test_add_geometry_collection(
                rejected_client, "svc", 1000, _FakeGeometryGenerator()
            )
            with self.assertRaises(AssertionError):
                mod.TestGeometryTypes().test_add_geometry_collection(
                    accepted_client, "svc", 1000, _FakeGeometryGenerator()
                )


if __name__ == "__main__":
    unittest.main()
