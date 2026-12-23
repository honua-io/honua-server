# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for OGC API Features single feature retrieval endpoint.

Endpoint: GET /ogc/features/collections/{collectionId}/items/{featureId}
"""

import pytest
import httpx
from shapely.geometry import shape


def _first_feature_id(http_client: httpx.Client, collection_id: str):
    items_response = http_client.get(
        f"/ogc/features/collections/{collection_id}/items",
        params={"limit": 1},
    )
    assert items_response.status_code == 200, items_response.text
    features = items_response.json().get("features", [])
    assert features, f"No features available in collection {collection_id}"
    feature_id = features[0].get("id")
    assert feature_id is not None, f"First feature has no ID: {features[0]}"
    return feature_id


class TestSingleFeature:
    """Tests for single feature retrieval."""

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_feature_returns_200(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        """Single feature retrieval should return 200 for valid ID."""
        feature_id = _first_feature_id(http_client, test_collection_id)
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items/{feature_id}"
        )
        assert response.status_code == 200, response.text

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_feature_is_geojson_feature(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        """Single feature should return a GeoJSON Feature (not FeatureCollection)."""
        feature_id = _first_feature_id(http_client, test_collection_id)
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items/{feature_id}"
        )
        assert response.status_code == 200, response.text
        data = response.json()
        assert data.get("type") == "Feature"
        assert "geometry" in data
        assert "properties" in data

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_feature_contains_id(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        """Single feature should contain its ID."""
        feature_id = _first_feature_id(http_client, test_collection_id)
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items/{feature_id}"
        )
        assert response.status_code == 200, response.text
        data = response.json()
        assert "id" in data
        assert str(data["id"]) == str(feature_id)

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_feature_contains_links(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        """Single feature should contain navigation links."""
        feature_id = _first_feature_id(http_client, test_collection_id)
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items/{feature_id}"
        )
        assert response.status_code == 200, response.text
        data = response.json()
        links = data.get("links")
        assert isinstance(links, list) and links, data
        assert all(isinstance(link, dict) and link.get("href") and link.get("rel") for link in links), links

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_feature_invalid_id_returns_404(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        """Invalid feature ID should return 404."""
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items/nonexistent_feature_xyz_999999"
        )
        assert response.status_code == 404

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_feature_invalid_collection_returns_404(
        self, http_client: httpx.Client
    ):
        """Invalid collection with feature ID should return 404."""
        response = http_client.get(
            "/ogc/features/collections/nonexistent_collection_xyz/items/1"
        )
        assert response.status_code == 404

    @pytest.mark.integration
    @pytest.mark.ogc
    @pytest.mark.geometry
    def test_feature_geometry_valid(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        """Single feature geometry should be valid."""
        feature_id = _first_feature_id(http_client, test_collection_id)
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items/{feature_id}"
        )
        assert response.status_code == 200, response.text
        data = response.json()
        geometry = data.get("geometry")
        assert geometry is not None, data
        geom = shape(geometry)
        assert geom.is_valid

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_feature_content_type(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        """Single feature should return correct content type."""
        feature_id = _first_feature_id(http_client, test_collection_id)
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items/{feature_id}"
        )
        assert response.status_code == 200, response.text
        content_type = response.headers.get("content-type", "")
        assert "json" in content_type.lower(), content_type
