# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for CRS and datetime handling on OGC API Features items.
"""

import pytest
import httpx


CRS84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84"
EPSG4326 = "http://www.opengis.net/def/crs/EPSG/0/4326"
SPATIAL_FEATURE_NAMES = frozenset({
    "alpha",
    "beta",
    "gamma",
    "delta",
    "epsilon",
    "zeta",
    "eta",
    "theta",
    "iota",
})
ALL_FEATURE_NAMES = SPATIAL_FEATURE_NAMES | {"lambda"}
JAN_3_TO_5_FEATURE_NAMES = frozenset({"gamma", "delta", "epsilon"})
JAN_10_FEATURE_NAMES = frozenset({"lambda"})


def _parse_feature_collection(response: httpx.Response) -> list[dict]:
    assert response.status_code == 200, response.text
    body = response.json()
    assert isinstance(body, dict), f"Expected JSON object, got {type(body).__name__}"
    assert body.get("type") == "FeatureCollection", f"Unexpected payload type: {body.get('type')!r}"
    features = body.get("features")
    assert isinstance(features, list), f"Expected features list, got {type(features).__name__}"
    return features


def _feature_names(features: list[dict]) -> set[str]:
    return {feature["properties"]["name"] for feature in features}


class TestCrsAndDatetime:
    """Tests for CRS and datetime parameters."""

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_crs_header(self, http_client: httpx.Client, test_collection_id: str):
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"crs": EPSG4326},
        )
        assert response.status_code == 200
        content_crs = response.headers.get("content-crs")
        assert content_crs is not None
        assert EPSG4326 in content_crs

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_crs_invalid(self, http_client: httpx.Client, test_collection_id: str):
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"crs": "http://example.com/crs/invalid"},
        )
        assert response.status_code == 400

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_datetime_instant(self, http_client: httpx.Client, test_collection_id: str):
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"datetime": "2024-01-10T12:00:00Z"},
        )
        features = _parse_feature_collection(response)
        assert len(features) == len(JAN_10_FEATURE_NAMES)
        assert _feature_names(features) == JAN_10_FEATURE_NAMES

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_datetime_interval(self, http_client: httpx.Client, test_collection_id: str):
        subset_response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"datetime": "2024-01-03T00:00:00Z/2024-01-05T23:59:59Z"},
        )
        subset_features = _parse_feature_collection(subset_response)
        assert len(subset_features) == len(JAN_3_TO_5_FEATURE_NAMES)
        assert _feature_names(subset_features) == JAN_3_TO_5_FEATURE_NAMES

        full_response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"datetime": "2024-01-01T00:00:00Z/2024-01-31T23:59:59Z"},
        )
        full_features = _parse_feature_collection(full_response)
        assert len(full_features) == len(ALL_FEATURE_NAMES)
        assert _feature_names(full_features) == ALL_FEATURE_NAMES

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_datetime_invalid(self, http_client: httpx.Client, test_collection_id: str):
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"datetime": "not-a-date"},
        )
        assert response.status_code == 400

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_filter_crs_requires_filter(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={"filter-crs": CRS84},
        )
        assert response.status_code == 400

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_filter_crs_epsg4326(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        # EPSG:4326 uses north/east axis order; supply lat/lon
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={
                "filter": "S_INTERSECTS(geometry, POINT(37.7749 -122.4194))",
                "filter-crs": EPSG4326,
            },
        )
        features = _parse_feature_collection(response)
        assert len(features) == len(SPATIAL_FEATURE_NAMES)
        assert _feature_names(features) == SPATIAL_FEATURE_NAMES

        swapped_response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={
                "filter": "S_INTERSECTS(geometry, POINT(-122.4194 37.7749))",
                "filter-crs": EPSG4326,
            },
        )
        swapped_features = _parse_feature_collection(swapped_response)
        assert swapped_features == [], f"Swapped lon/lat filter unexpectedly matched: {swapped_features}"

    @pytest.mark.integration
    @pytest.mark.ogc
    def test_items_bbox_crs_epsg4326(
        self, http_client: httpx.Client, test_collection_id: str
    ):
        # EPSG:4326 uses north/east axis order; bbox is minLat,minLon,maxLat,maxLon
        response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={
                "bbox": "37.7,-122.5,37.8,-122.4",
                "bbox-crs": EPSG4326,
            },
        )
        features = _parse_feature_collection(response)
        spatial_names = {
            feature["properties"]["name"]
            for feature in features
            if feature.get("geometry") is not None
        }
        assert spatial_names == SPATIAL_FEATURE_NAMES
        assert _feature_names(features) == ALL_FEATURE_NAMES

        swapped_response = http_client.get(
            f"/ogc/features/collections/{test_collection_id}/items",
            params={
                "bbox": "-122.5,37.7,-122.4,37.8",
                "bbox-crs": EPSG4326,
            },
        )
        if swapped_response.status_code == 200:
            swapped_features = _parse_feature_collection(swapped_response)
            swapped_spatial = [f for f in swapped_features if f.get("geometry") is not None]
            assert swapped_spatial == [], (
                f"Swapped lon/lat bbox unexpectedly matched spatial features: {swapped_spatial}"
            )
        else:
            assert swapped_response.status_code == 400, swapped_response.text
