# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for GeoServices REST generateRenderer endpoint.

Endpoint: GET /rest/services/{serviceId}/FeatureServer/{layerId}/generateRenderer
"""

import pytest
import httpx

from shared.geoservices import assert_geoservices_error

GENERIC_GEOMETRY_REFUSED = pytest.mark.xfail(
    strict=True,
    reason="honua-io/honua-server#10904: generateRenderer refuses the fixture's generic-geometry layer",
)


def assert_renderer(response: httpx.Response, renderer_type: str) -> dict:
    assert response.status_code == 200, response.text
    data = response.json()
    assert "error" not in data, data
    assert data.get("type") == renderer_type, data
    return data


class TestGenerateRenderer:
    """Tests for the generateRenderer endpoint."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @GENERIC_GEOMETRY_REFUSED
    def test_generate_renderer_returns_response(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """generateRenderer should return a response."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/generateRenderer",
            params={
                "classificationDef": '{"type":"uniqueValueDef","uniqueValueFields":["name"]}',
                "f": "json",
            },
        )
        assert_renderer(response, "uniqueValue")

    @pytest.mark.integration
    @pytest.mark.featureserver
    @GENERIC_GEOMETRY_REFUSED
    def test_generate_renderer_unique_value(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Generate unique value renderer."""
        classification = {
            "type": "uniqueValueDef",
            "uniqueValueFields": ["name"],
        }

        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/generateRenderer",
            params={
                "classificationDef": str(classification).replace("'", '"'),
                "f": "json",
            },
        )
        data = assert_renderer(response, "uniqueValue")
        assert data["uniqueValueInfos"], data

    @pytest.mark.integration
    @pytest.mark.featureserver
    @GENERIC_GEOMETRY_REFUSED
    def test_generate_renderer_class_breaks(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Generate class breaks renderer."""
        classification = {
            "type": "classBreaksDef",
            "classificationField": "count",
            "classificationMethod": "esriClassifyNaturalBreaks",
            "breakCount": 5,
        }

        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/generateRenderer",
            params={
                "classificationDef": str(classification).replace("'", '"'),
                "f": "json",
            },
        )
        assert_renderer(response, "classBreaks")

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.xfail(
        strict=True,
        reason="honua-io/honua-server#10905: generateRenderer rejects where; #10904 also blocks this layer",
    )
    def test_generate_renderer_with_where(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Generate renderer with WHERE clause filter."""
        classification = {
            "type": "uniqueValueDef",
            "uniqueValueFields": ["name"],
        }

        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/generateRenderer",
            params={
                "classificationDef": str(classification).replace("'", '"'),
                "where": "count > 0",
                "f": "json",
            },
        )
        assert_renderer(response, "uniqueValue")

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_generate_renderer_invalid_classification(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Invalid classification definition should return error."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/generateRenderer",
            params={
                "classificationDef": "invalid json",
                "f": "json",
            },
        )
        # PA-070/PA-117 (#2418): GeoServices errors -> HTTP 200 + {"error": {"code": N}}.
        assert_geoservices_error(response, body_codes={400, 501})

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_generate_renderer_invalid_layer(
        self, http_client: httpx.Client, test_service_id: str
    ):
        """generateRenderer on invalid layer should return error."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/99999/generateRenderer",
            params={
                "classificationDef": '{"type":"uniqueValueDef","uniqueValueFields":["name"]}',
                "f": "json",
            },
        )
        # PA-070/PA-117 (#2418): unknown layer -> HTTP 200 + {"error": {"code": 404}}.
        assert_geoservices_error(response, body_codes={400, 404})
