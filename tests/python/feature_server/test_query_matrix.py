# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Matrix coverage for FeatureServer query parameters.
"""

import json

import pytest
import httpx
from pyproj import Transformer

from shared.geometry import GeometryGenerator
from shared.geoservices import assert_geoservices_error, assert_geoservices_feature_set


NON_DISTANCE_SPATIAL_RELS = [
    "esriSpatialRelIntersects",
    "esriSpatialRelContains",
    "esriSpatialRelWithin",
    "esriSpatialRelEnvelopeIntersects",
    "esriSpatialRelCrosses",
    "esriSpatialRelTouches",
    "esriSpatialRelOverlaps",
    "esriSpatialRelDisjoint",
    "esriSpatialRelEquals",
]

DISTANCE_SPATIAL_RELS = [
    "withinDistance",
    "beyondDistance",
]

DISTANCE_UNITS = [
    "esriSRUnit_Meter",
    "esriSRUnit_Foot",
    "esriSRUnit_Kilometer",
    "esriSRUnit_StatuteMile",
]

# Positioned ~2.22m north of polygonWithMultipleHoles and 2.08-5.67km from the other 8 geometries
# so distance=3.2 separates every unit into a distinct withinDistance / beyondDistance count.
DISTANCE_QUERY_LON = -122.3794
DISTANCE_QUERY_LAT = 37.81492
DISTANCE_THRESHOLD = 3.2
NON_NULL_SEEDED_GEOMETRY_COUNT = 9
EXPECTED_WITHIN_DISTANCE_COUNTS = {
    "esriSRUnit_Foot": 0,
    "esriSRUnit_Meter": 1,
    "esriSRUnit_Kilometer": 6,
    "esriSRUnit_StatuteMile": 8,
}

GEOMETRY_TYPE_CASES = [
    ("point", "esriGeometryPoint"),
    ("multipoint", "esriGeometryMultipoint"),
    ("linestring", "esriGeometryPolyline"),
    ("multilinestring", "esriGeometryPolyline"),
    ("polygon_simple", "esriGeometryPolygon"),
    ("polygon_with_hole", "esriGeometryPolygon"),
    ("multipolygon_simple", "esriGeometryPolygon"),
]


class TestSpatialRelMatrix:
    """Coverage for spatialRel variants."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    @pytest.mark.parametrize("spatial_rel", NON_DISTANCE_SPATIAL_RELS)
    def test_query_spatial_rel_non_distance(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
        spatial_rel: str,
    ):
        bbox = geometry_generator.bbox()
        envelope = {
            "xmin": bbox[0],
            "ymin": bbox[1],
            "xmax": bbox[2],
            "ymax": bbox[3],
            "spatialReference": {"wkid": 4326},
        }
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "geometry": json.dumps(envelope),
                "geometryType": "esriGeometryEnvelope",
                "spatialRel": spatial_rel,
                "f": "json",
            },
        )
        data = assert_geoservices_feature_set(response)
        features = data["features"]
        if spatial_rel in {
            "esriSpatialRelIntersects",
            "esriSpatialRelContains",
            "esriSpatialRelEnvelopeIntersects",
        }:
            assert len(features) == 9, (spatial_rel, data)
        else:
            assert len(features) == 0, (spatial_rel, data)

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    @pytest.mark.parametrize("spatial_rel", DISTANCE_SPATIAL_RELS)
    @pytest.mark.parametrize("unit", DISTANCE_UNITS)
    def test_query_spatial_rel_distance(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
        spatial_rel: str,
        unit: str,
    ):
        point = geometry_generator.point(lon=DISTANCE_QUERY_LON, lat=DISTANCE_QUERY_LAT)
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "geometry": json.dumps(point.to_gsr_json()),
                "geometryType": "esriGeometryPoint",
                "spatialRel": spatial_rel,
                "distance": DISTANCE_THRESHOLD,
                "units": unit,
                "f": "json",
            },
        )
        data = assert_geoservices_feature_set(response)
        features = data["features"]
        expected_within = EXPECTED_WITHIN_DISTANCE_COUNTS[unit]
        if spatial_rel == "withinDistance":
            assert len(features) == expected_within, (unit, data)
        else:
            assert len(features) == NON_NULL_SEEDED_GEOMETRY_COUNT - expected_within, (unit, data)

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_query_spatial_rel_distance_requires_distance(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        point = geometry_generator.point()
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "geometry": json.dumps(point.to_gsr_json()),
                "geometryType": "esriGeometryPoint",
                "spatialRel": "withinDistance",
                "f": "json",
            },
        )
        # PA-070/PA-117 (#2418): GeoServices errors -> HTTP 200 + {"error": {"code": 400}}.
        assert_geoservices_error(response, body_codes={400})


class TestGeometryTypeMatrix:
    """Coverage for geometryType variants."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    @pytest.mark.parametrize("geometry_method, geometry_type", GEOMETRY_TYPE_CASES)
    def test_query_geometry_type_matrix(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
        geometry_method: str,
        geometry_type: str,
    ):
        geom = getattr(geometry_generator, geometry_method)()
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "geometry": json.dumps(geom.to_gsr_json()),
                "geometryType": geometry_type,
                "spatialRel": "esriSpatialRelIntersects",
                "f": "json",
            },
        )
        data = assert_geoservices_feature_set(response)
        assert len(data["features"]) == 9, (geometry_method, geometry_type, data)


class TestNearestCount:
    """Coverage for nearestCount and returnDistance."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_query_nearest_count_requires_geometry(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": "1=1", "nearestCount": 3, "f": "json"},
        )
        # PA-070/PA-117 (#2418): GeoServices errors -> HTTP 200 + {"error": {"code": 400}}.
        assert_geoservices_error(response, body_codes={400})

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_query_nearest_count_with_distance(self, http_client: httpx.Client, test_service_id: str, test_layer_id: int):
        # Query northeast of all seeded geometries so distances are positive and distinct.
        point = GeometryGenerator().point(lon=-122.37, lat=37.8149)
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "geometry": json.dumps(point.to_gsr_json()),
                "geometryType": "esriGeometryPoint",
                "nearestCount": 3,
                "returnDistance": "true",
                "f": "json",
            },
        )
        data = assert_geoservices_feature_set(response)
        features = data["features"]
        assert len(features) == 3, data
        distances = []
        for feature in features:
            attrs = feature.get("attributes", {})
            assert "distance" in attrs, feature
            distance = attrs["distance"]
            assert isinstance(distance, (int, float)) and not isinstance(distance, bool), attrs
            assert distance > 0, attrs
            distances.append(distance)
        assert distances == sorted(distances), distances
        assert distances[-1] > distances[0], distances


class TestInputOutputSpatialReference:
    """Coverage for inSR/outSR handling."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_query_in_sr_3857(self, http_client: httpx.Client, test_service_id: str, test_layer_id: int):
        transformer = Transformer.from_crs("EPSG:4326", "EPSG:3857", always_xy=True)
        x, y = transformer.transform(-122.4194, 37.7749)
        esri_point = {"x": x, "y": y, "spatialReference": {"wkid": 3857}}

        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "geometry": json.dumps(esri_point),
                "geometryType": "esriGeometryPoint",
                "inSR": "3857",
                "f": "json",
            },
        )
        data = assert_geoservices_feature_set(response)
        assert len(data["features"]) > 0, data

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_query_out_sr_3857(self, http_client: httpx.Client, test_service_id: str, test_layer_id: int):
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "returnGeometry": "true",
                "outSR": "3857",
                "f": "json",
            },
        )
        data = assert_geoservices_feature_set(response)
        assert len(data["features"]) == 10, data
        sr = data.get("spatialReference", {})
        assert sr.get("wkid") == 3857 or sr.get("latestWkid") == 3857, data

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_in_sr_invalid(self, http_client: httpx.Client, test_service_id: str, test_layer_id: int):
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": "1=1", "inSR": "invalid", "f": "json"},
        )
        # PA-070/PA-117 (#2418): GeoServices errors -> HTTP 200 + {"error": {"code": 400}}.
        assert_geoservices_error(response, body_codes={400})

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_out_sr_invalid(self, http_client: httpx.Client, test_service_id: str, test_layer_id: int):
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": "1=1", "outSR": "invalid", "f": "json"},
        )
        # PA-070/PA-117 (#2418): GeoServices errors -> HTTP 200 + {"error": {"code": 400}}.
        assert_geoservices_error(response, body_codes={400})
