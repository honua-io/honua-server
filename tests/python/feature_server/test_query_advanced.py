# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for advanced GeoServices REST query parameters.

Covers additional query parameters:
- orderByFields (sorting)
- outSR (output spatial reference)
- returnCentroid
- returnExtentOnly
- f=pbf (Protocol Buffers format)
"""

from __future__ import annotations

import json
from typing import TYPE_CHECKING

import pytest
import httpx

from shared.geoservices import assert_geoservices_error

from ._polygon_centroid_layer import (
    CENTROID_EXPECTED_X,
    CENTROID_EXPECTED_Y,
    PolygonCentroidLayer,
)

if TYPE_CHECKING:
    from shared.postgis import TestDataBuilder

SEEDED_EXTENT_XMIN = -122.4194
SEEDED_EXTENT_YMIN = 37.7749
SEEDED_EXTENT_XMAX = -122.3794
SEEDED_EXTENT_YMAX = 37.8149


def assert_query_features(response: httpx.Response) -> dict:
    assert response.status_code == 200, response.text
    data = response.json()
    assert "error" not in data, data
    assert data.get("features"), data
    return data


def _iter_gsr_coordinates(geometry: dict) -> list[tuple[float, float]]:
    if "x" in geometry and "y" in geometry:
        return [(geometry["x"], geometry["y"])]
    if "points" in geometry:
        return [(pt[0], pt[1]) for pt in geometry["points"]]
    parts = geometry.get("paths") or geometry.get("rings") or []
    return [(pt[0], pt[1]) for part in parts for pt in part]


@pytest.fixture
def polygon_centroid_layer(
    http_client: httpx.Client,
    test_data: TestDataBuilder,
    request: pytest.FixtureRequest,
):
    service_id = request.getfixturevalue("test_service_id")
    layer_id = request.getfixturevalue("test_layer_id") + 500
    layer = PolygonCentroidLayer(test_data, service_id, layer_id)
    try:
        layer.seed()
        layer.wait_until_present(http_client)
        yield layer
    finally:
        layer.cleanup()
        layer.wait_until_absent(http_client)


class TestQueryOrderBy:
    """Tests for orderByFields parameter."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_order_by_asc(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Order results ascending on a field not in insertion order."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "orderByFields": "name ASC",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        features = data["features"]
        assert len(features) >= 2, data
        names = [feature["attributes"]["name"] for feature in features]
        assert all(isinstance(name, str) for name in names), names
        assert names == sorted(names), f"Results should be in ascending name order: {names}"

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_order_by_desc(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Order results descending."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "orderByFields": "count DESC",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        features = data["features"]
        assert len(features) >= 2, data
        counts = [feature["attributes"]["count"] for feature in features]
        assert all(type(value) is int for value in counts), counts
        assert counts == sorted(counts, reverse=True), (
            f"Results should be in descending count order: {counts}"
        )

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_order_by_multiple_fields(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Order by multiple fields with ties on the primary key."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "orderByFields": "status ASC, count DESC",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        features = data["features"]
        assert len(features) >= 2, data
        pairs = [
            (feature["attributes"]["status"], feature["attributes"]["count"])
            for feature in features
        ]
        assert all(isinstance(status, str) and type(cnt) is int for status, cnt in pairs), pairs
        expected = sorted(pairs, key=lambda pair: (pair[0], -pair[1]))
        assert pairs == expected, f"Results should match status ASC, count DESC: {pairs}"

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_order_by_invalid_field(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Order by invalid field should return error or ignore."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "orderByFields": "nonexistent_field_xyz ASC",
                "f": "json",
            },
        )
        assert response.status_code == 200, response.text
        assert_geoservices_error(response, body_codes={400})


class TestQuerySpatialReference:
    """Tests for outSR (output spatial reference) parameter."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_out_sr_4326(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with outSR=4326 (WGS84)."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "returnGeometry": "true",
                "outSR": "4326",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        assert "spatialReference" in data, data
        sr = data["spatialReference"]
        assert sr.get("wkid") == 4326 or sr.get("latestWkid") == 4326, sr
        coords = [
            pt
            for feature in data["features"]
            if feature.get("geometry") is not None
            for pt in _iter_gsr_coordinates(feature["geometry"])
        ]
        assert coords, data
        assert all(-180.0 <= x <= 180.0 and -90.0 <= y <= 90.0 for x, y in coords), coords

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_out_sr_3857(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with outSR=3857 (Web Mercator)."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "returnGeometry": "true",
                "outSR": "3857",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        assert "spatialReference" in data, data
        sr = data["spatialReference"]
        assert sr.get("wkid") == 3857 or sr.get("latestWkid") == 3857, sr
        coords = [
            pt
            for feature in data["features"]
            if feature.get("geometry") is not None
            for pt in _iter_gsr_coordinates(feature["geometry"])
        ]
        assert coords, data
        assert all(
            -13_640_000.0 <= x <= -13_610_000.0 and 4_540_000.0 <= y <= 4_560_000.0
            for x, y in coords
        ), coords

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_out_sr_wkt(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with outSR as WKT string."""
        wkt = 'GEOGCS["WGS 84",DATUM["WGS_1984",SPHEROID["WGS 84",6378137,298.257223563]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433]]'
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "returnGeometry": "true",
                "outSR": wkt,
                "f": "json",
            },
        )
        data = assert_query_features(response)
        assert data["spatialReference"]["wkid"] == 4326, data["spatialReference"]

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_out_sr_invalid(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Invalid outSR should return error."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "outSR": "invalid_sr",
                "f": "json",
            },
        )
        assert response.status_code == 200, response.text
        assert_geoservices_error(response, body_codes={400})


class TestQuerySpecialOutputs:
    """Tests for special output parameters."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_return_centroid(
        self,
        http_client: httpx.Client,
        polygon_centroid_layer: PolygonCentroidLayer,
    ):
        """Query a polygon layer with returnCentroid=true and verify centroid coordinates."""
        response = http_client.get(
            f"{polygon_centroid_layer.layer_url}/query",
            params={
                "where": "1=1",
                "returnGeometry": "true",
                "returnCentroid": "true",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        assert len(data["features"]) == 1, data
        centroid = data["features"][0].get("centroid")
        assert isinstance(centroid, dict), data["features"][0]
        assert centroid.get("x") == pytest.approx(CENTROID_EXPECTED_X, abs=1e-4), centroid
        assert centroid.get("y") == pytest.approx(CENTROID_EXPECTED_Y, abs=1e-4), centroid

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_return_extent_only(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with returnExtentOnly=true."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "returnExtentOnly": "true",
                "f": "json",
            },
        )
        assert response.status_code == 200, response.text
        data = response.json()
        assert "error" not in data, data
        assert "features" not in data or data["features"] is None, data
        extent = data.get("extent")
        assert isinstance(extent, dict), data
        for bound in ("xmin", "ymin", "xmax", "ymax"):
            value = extent.get(bound)
            assert isinstance(value, (int, float)) and not isinstance(value, bool), extent
        assert extent["xmin"] == pytest.approx(SEEDED_EXTENT_XMIN, abs=1e-4), extent
        assert extent["ymin"] == pytest.approx(SEEDED_EXTENT_YMIN, abs=1e-4), extent
        assert extent["xmax"] == pytest.approx(SEEDED_EXTENT_XMAX, abs=1e-4), extent
        assert extent["ymax"] == pytest.approx(SEEDED_EXTENT_YMAX, abs=1e-4), extent

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_return_count_only(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with returnCountOnly=true."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "returnCountOnly": "true",
                "f": "json",
            },
        )
        assert response.status_code == 200, response.text
        data = response.json()
        assert "error" not in data, data
        assert type(data.get("count")) is int, data
        assert data["count"] == 10, data

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_return_ids_only(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with returnIdsOnly=true."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "returnIdsOnly": "true",
                "f": "json",
            },
        )
        assert response.status_code == 200, response.text
        data = response.json()
        assert "error" not in data, data
        assert isinstance(data.get("objectIdFieldName"), str) and data["objectIdFieldName"], data
        object_ids = data.get("objectIds")
        assert isinstance(object_ids, list) and len(object_ids) == 10, data
        assert all(type(oid) is int for oid in object_ids), object_ids


class TestQueryFormats:
    """Tests for query output formats."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_format_json(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with f=json."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": "1=1", "f": "json"},
        )
        content_type = response.headers.get("content-type", "")
        assert "json" in content_type.lower(), content_type
        data = assert_query_features(response)
        assert len(data["features"]) == 10, data
        assert all("attributes" in feature for feature in data["features"]), data

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_format_geojson(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with f=geojson."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": "1=1", "f": "geojson"},
        )
        assert response.status_code == 200, response.text
        data = response.json()
        assert "error" not in data, data
        assert data.get("type") == "FeatureCollection", data
        assert len(data.get("features", [])) == 10, data

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_format_pbf(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with f=pbf (Protocol Buffers)."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": "1=1", "f": "pbf"},
        )
        assert response.status_code == 200, response.text
        content_type = response.headers.get("content-type", "")
        assert any(ct in content_type for ct in [
            "application/x-protobuf",
            "application/octet-stream",
            "application/protobuf",
        ]), content_type
        assert response.content

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_format_pjson(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with f=pjson (pretty JSON)."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": "1=1", "f": "pjson"},
        )
        assert_query_features(response)


class TestQueryDistinct:
    """Tests for distinct/unique value queries."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_return_distinct_values(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with returnDistinctValues=true deduplicates repeated attribute values."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "outFields": "status",
                "returnDistinctValues": "true",
                "returnGeometry": "false",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        values = [feature["attributes"]["status"] for feature in data["features"]]
        assert len(values) == len(set(values)), values
        assert set(values) == {"active", "inactive"}, values


class TestQueryStatistics:
    """Tests for statistics queries."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_out_statistics(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with outStatistics parameter."""
        statistics = [
            {"statisticType": "count", "onStatisticField": "count", "outStatisticFieldName": "total_count"}
        ]
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "outStatistics": json.dumps(statistics),
                "f": "json",
            },
        )
        data = assert_query_features(response)
        assert len(data["features"]) == 1, data
        assert data["features"][0]["attributes"]["total_count"] > 0, data

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_group_by_statistics(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Query with grouped statistics."""
        statistics = [
            {"statisticType": "count", "onStatisticField": "count", "outStatisticFieldName": "count"}
        ]
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": "1=1",
                "outStatistics": json.dumps(statistics),
                "groupByFieldsForStatistics": "name",
                "f": "json",
            },
        )
        data = assert_query_features(response)
        assert all({"name", "count"} <= feature["attributes"].keys() for feature in data["features"]), data
