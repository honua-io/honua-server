# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for GeoServices REST attachment endpoints.

Endpoints:
- GET/POST /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments
- POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/addAttachment
- POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/updateAttachment
- POST /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/deleteAttachments
- GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments
- GET /rest/services/{serviceId}/FeatureServer/{layerId}/{featureId}/attachments/{attachmentId}
"""

import io
import json

import pytest
import httpx

from shared.geometry import GeometryGenerator
from shared.geoservices import assert_geoservices_error


def _get_existing_object_id(
    http_client: httpx.Client, test_service_id: str, test_layer_id: int
) -> int:
    """Resolve an existing seeded feature objectId without assuming a reset sequence."""
    response = http_client.get(
        f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
        params={"where": "1=1", "returnIdsOnly": "true", "f": "json"},
    )
    assert response.status_code == 200, response.text
    object_ids = response.json().get("objectIds") or []
    assert object_ids, f"Expected seeded features in layer {test_layer_id}: {response.text}"
    return int(object_ids[0])


def _add_feature(
    http_client: httpx.Client,
    test_service_id: str,
    test_layer_id: int,
    geometry_generator: GeometryGenerator,
    name: str,
) -> int:
    point = geometry_generator.point(name)
    adds = [{"geometry": point.to_esri_json(), "attributes": {"name": name}}]
    response = http_client.post(
        f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
        data={"adds": json.dumps(adds), "f": "json"},
    )
    assert response.status_code == 200, response.text
    add_result = response.json()["addResults"][0]
    assert add_result["success"] is True, response.text
    return int(add_result["objectId"])


def _assert_attachment_groups(response: httpx.Response, object_id: int) -> None:
    assert response.status_code == 200, response.text
    data = response.json()
    assert "error" not in data, data
    assert [group["parentObjectId"] for group in data["attachmentGroups"]] == [object_id], data


class TestQueryAttachments:
    """Tests for the queryAttachments endpoint."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_attachments_returns_200(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """queryAttachments should return 200 OK."""
        object_id = _get_existing_object_id(http_client, test_service_id, test_layer_id)
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/queryAttachments",
            params={"objectId": object_id, "f": "json"},
        )
        _assert_attachment_groups(response, object_id)

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_attachments_post(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """queryAttachments via POST."""
        object_id = _get_existing_object_id(http_client, test_service_id, test_layer_id)
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/queryAttachments",
            data={"objectId": object_id, "f": "json"},
        )
        _assert_attachment_groups(response, object_id)

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_query_attachments_structure(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """queryAttachments response structure."""
        object_id = _get_existing_object_id(http_client, test_service_id, test_layer_id)
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/queryAttachments",
            params={"objectId": object_id, "f": "json"},
        )

        assert response.status_code == 200, response.text
        data = response.json()
        assert "error" not in data, data
        assert isinstance(data["attachmentGroups"], list), data
        assert isinstance(data["attachmentInfos"], list), data

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_attachment_layer_advertises_support(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """The attachment fixture must declare the capability it exercises."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}",
            params={"f": "json"},
        )
        assert response.status_code == 200, response.text
        data = response.json()
        assert data["hasAttachments"] is True, data


class TestAddAttachment:
    """Tests for the addAttachment endpoint."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_add_attachment_to_feature(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add an attachment to a feature."""
        object_id = _add_feature(
            http_client, test_service_id, test_layer_id, geometry_generator, "Attachment Test"
        )
        test_content = b"Test attachment content"
        files = {"attachment": ("test.txt", io.BytesIO(test_content), "text/plain")}
        data = {"f": "json"}

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/{object_id}/addAttachment",
            files=files,
            data=data,
        )
        assert response.status_code == 200, response.text
        result = response.json()["addAttachmentResult"]
        assert result["success"] is True, result
        assert result["objectId"], result

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_add_attachment_missing_file(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """addAttachment without a file should error."""
        object_id = _get_existing_object_id(http_client, test_service_id, test_layer_id)
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/{object_id}/addAttachment",
            data={"f": "json"},
        )
        assert response.status_code == 200
        assert_geoservices_error(response, body_codes={400})

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_add_attachment_to_nonexistent_feature(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """addAttachment to nonexistent feature should error."""
        test_content = b"Test content"
        files = {"attachment": ("test.txt", io.BytesIO(test_content), "text/plain")}

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/999999999/addAttachment",
            files=files,
            data={"f": "json"},
        )
        assert response.status_code == 200, response.text
        assert_geoservices_error(response, body_codes={404})


class TestUpdateAttachment:
    """Tests for the updateAttachment endpoint."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_update_attachment_invalid_returns_error(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """updateAttachment with invalid IDs should return error."""
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/999999999/updateAttachment",
            data={
                "attachmentId": 999999999,
                "f": "json",
            },
        )
        assert response.status_code == 200, response.text
        assert_geoservices_error(response, body_codes={404})


class TestDeleteAttachments:
    """Tests for the deleteAttachments endpoint."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_delete_attachments_invalid_returns_error(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """deleteAttachments with invalid IDs should return error."""
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/999999999/deleteAttachments",
            data={
                "attachmentIds": "1,2,3",
                "f": "json",
            },
        )
        assert response.status_code == 200, response.text
        assert_geoservices_error(response, body_codes={404})

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_delete_attachments_missing_ids(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """deleteAttachments without required parameters should error."""
        object_id = _get_existing_object_id(http_client, test_service_id, test_layer_id)
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/{object_id}/deleteAttachments",
            data={"f": "json"},
        )
        assert response.status_code == 200
        assert_geoservices_error(response, body_codes={400})


class TestDownloadAttachment:
    """Tests for the attachment download endpoint."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_download_attachment_invalid_returns_404(
        self, http_client: httpx.Client, test_service_id: str, test_layer_id: int
    ):
        """Download nonexistent attachment should return 404."""
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/999999999/attachments/999999999"
        )
        # PA-070/PA-117 (#2418): a missing attachment now yields HTTP 200 +
        # {"error": {"code": 404}} per the Esri GeoServices convention.
        assert_geoservices_error(response, body_codes={404})


class TestAttachmentWorkflow:
    """End-to-end attachment workflow tests."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.slow
    def test_full_attachment_lifecycle(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Test full attachment lifecycle: add, query, download, delete."""
        object_id = _add_feature(
            http_client, test_service_id, test_layer_id, geometry_generator, "Lifecycle Test"
        )
        feature_path = f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/{object_id}"
        test_content = b"Test attachment lifecycle content"
        files = {"attachment": ("lifecycle.txt", io.BytesIO(test_content), "text/plain")}

        attach_response = http_client.post(
            f"{feature_path}/addAttachment", files=files, data={"f": "json"}
        )
        assert attach_response.status_code == 200, attach_response.text
        result = attach_response.json()["addAttachmentResult"]
        assert result["success"] is True, result
        attachment_id = result["objectId"]

        query_response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/queryAttachments",
            params={"objectId": object_id, "f": "json"},
        )
        _assert_attachment_groups(query_response, object_id)
        attachment_ids = [
            info["id"]
            for group in query_response.json()["attachmentGroups"]
            for info in group["attachmentInfos"]
        ]
        assert attachment_ids == [attachment_id], query_response.text

        download_response = http_client.get(f"{feature_path}/attachments/{attachment_id}")
        assert download_response.status_code == 200, download_response.text
        assert download_response.content == test_content

        delete_response = http_client.post(
            f"{feature_path}/deleteAttachments",
            data={"attachmentIds": str(attachment_id), "f": "json"},
        )
        assert delete_response.status_code == 200, delete_response.text
        delete_results = delete_response.json()["deleteAttachmentResults"]
        assert [(r["objectId"], r["success"]) for r in delete_results] == [
            (attachment_id, True)
        ], delete_response.text
