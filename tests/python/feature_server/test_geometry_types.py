# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for comprehensive geometry type coverage in FeatureServer.

Tests all GeoJSON geometry types:
- Points, MultiPoints
- LineStrings, MultiLineStrings
- Polygons with holes, MultiPolygons with holes
- GeometryCollections
- Null geometries
"""

import json

import pytest
import httpx
from shapely.geometry import shape

from shared.geometry import GeometryGenerator, TestGeometry
from shared.geoservices import assert_geoservices_feature_set

GEOMETRY_TOLERANCE = 1e-6
EDIT_VALIDATION_FAILED = 3004


class TestGeometryTypes:
    """Tests for all supported geometry types."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_point_geometry(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a Point geometry."""
        point = geometry_generator.point()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, point
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_multipoint_geometry(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a MultiPoint geometry."""
        multipoint = geometry_generator.multipoint()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, multipoint
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_linestring_geometry(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a LineString geometry."""
        linestring = geometry_generator.linestring()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, linestring
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_multilinestring_geometry(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a MultiLineString geometry."""
        multiline = geometry_generator.multilinestring()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, multiline
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_polygon_simple(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a simple Polygon."""
        polygon = geometry_generator.polygon_simple()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, polygon
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_polygon_with_hole(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a Polygon with a hole."""
        polygon = geometry_generator.polygon_with_hole()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, polygon
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_polygon_with_multiple_holes(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a Polygon with multiple holes."""
        polygon = geometry_generator.polygon_with_multiple_holes()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, polygon
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_multipolygon_simple(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a simple MultiPolygon."""
        multipoly = geometry_generator.multipolygon_simple()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, multipoly
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_multipolygon_with_holes(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add and retrieve a MultiPolygon with holes."""
        multipoly = geometry_generator.multipolygon_with_holes()
        self._verify_geometry_roundtrip(
            http_client, test_service_id, test_layer_id, multipoly
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_geometry_collection(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """GeoServices JSON has no GeometryCollection wire type, so applyEdits rejects it."""
        geom_coll = geometry_generator.geometry_collection()
        adds = [
            {
                "geometry": geom_coll.geojson,
                "attributes": {"name": geom_coll.name},
            }
        ]

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert response.status_code == 200, response.text
        data = response.json()
        add_results = data.get("addResults", [])
        assert len(add_results) == 1, data
        assert add_results[0].get("success") is False, data
        error = add_results[0].get("error")
        assert isinstance(error, dict), data
        assert error.get("code") == EDIT_VALIDATION_FAILED, data

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_add_null_geometry(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
    ):
        """Add and retrieve a feature with null geometry."""
        adds = [
            {
                "geometry": None,
                "attributes": {"name": "Null Geometry Test"},
            }
        ]

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )

        assert response.status_code == 200, response.text
        data = response.json()
        assert "error" not in data, data
        add_results = data.get("addResults", [])
        assert len(add_results) == 1, data
        assert add_results[0].get("success") is True, data
        object_id = add_results[0].get("objectId")
        assert object_id is not None, data
        query_response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": f"OBJECTID = {object_id}",
                "returnGeometry": "true",
                "f": "json",
            },
        )
        query_data = assert_geoservices_feature_set(query_response)
        features = query_data["features"]
        assert len(features) == 1, query_data
        assert features[0].get("geometry") is None, features[0]

    def _verify_geometry_roundtrip(
        self,
        http_client: httpx.Client,
        service_id: str,
        layer_id: int,
        test_geom: TestGeometry,
    ):
        """Add a geometry and verify its type and normalized topology roundtrip."""
        esri_geom = test_geom.to_gsr_json()
        adds = [
            {
                "geometry": esri_geom,
                "attributes": {"name": test_geom.name},
            }
        ]

        response = http_client.post(
            f"/rest/services/{service_id}/FeatureServer/{layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert response.status_code == 200, response.text

        data = response.json()
        assert "error" not in data, data
        add_results = data.get("addResults", [])
        assert len(add_results) == 1 and add_results[0].get("success") is True, (
            f"Add failed for {test_geom.geometry_type}: {data}"
        )

        object_id = add_results[0].get("objectId")
        assert object_id is not None, data
        query_response = http_client.get(
            f"/rest/services/{service_id}/FeatureServer/{layer_id}/query",
            params={
                "where": f"OBJECTID = {object_id}",
                "returnGeometry": "true",
                "f": "geojson",
            },
        )

        assert query_response.status_code == 200, query_response.text
        query_data = query_response.json()
        assert "error" not in query_data, query_data
        features = query_data.get("features", [])
        assert len(features) == 1 and features[0].get("geometry") is not None, query_data

        retrieved_geom = shape(features[0]["geometry"])
        expected_geom = shape(test_geom.geojson)
        assert retrieved_geom.is_valid, (
            f"Retrieved {test_geom.geometry_type} geometry is invalid"
        )
        assert retrieved_geom.geom_type == expected_geom.geom_type, (
            f"Expected {expected_geom.geom_type}, got {retrieved_geom.geom_type}"
        )
        assert retrieved_geom.normalize().equals_exact(
            expected_geom.normalize(), GEOMETRY_TOLERANCE
        ), (
            f"Roundtrip geometry mismatch for {test_geom.geometry_type}: "
            f"expected {expected_geom.wkt}, got {retrieved_geom.wkt}"
        )


class TestGeometryMatrixCoverage:
    """Matrix test for all geometry types with all operations."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    @pytest.mark.parametrize(
        "geometry_method",
        [
            "point",
            "multipoint",
            "linestring",
            "multilinestring",
            "polygon_simple",
            "polygon_with_hole",
            "polygon_with_multiple_holes",
            "multipolygon_simple",
            "multipolygon_with_holes",
        ],
    )
    def test_query_geometry_types(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
        geometry_method: str,
    ):
        """Query features with each geometry type."""
        geom = getattr(geometry_generator, geometry_method)()
        esri_geom = geom.to_gsr_json()

        # Use geometry as a spatial filter
        geometry_type_map = {
            "point": "esriGeometryPoint",
            "multipoint": "esriGeometryMultipoint",
            "linestring": "esriGeometryPolyline",
            "multilinestring": "esriGeometryPolyline",
            "polygon_simple": "esriGeometryPolygon",
            "polygon_with_hole": "esriGeometryPolygon",
            "polygon_with_multiple_holes": "esriGeometryPolygon",
            "multipolygon_simple": "esriGeometryPolygon",
            "multipolygon_with_holes": "esriGeometryPolygon",
        }

        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "geometry": json.dumps(esri_geom),
                "geometryType": geometry_type_map.get(geometry_method, "esriGeometryPolygon"),
                "spatialRel": "esriSpatialRelIntersects",
                "f": "json",
            },
        )
        data = assert_geoservices_feature_set(response)
        assert len(data["features"]) == 9, (geometry_method, data)
