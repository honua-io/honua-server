# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Tests for GeoServices REST applyEdits endpoint.

Endpoint: POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits

Tests cover:
- Add operations (new features)
- Update operations (modify existing features)
- Delete operations (remove features)
- Error handling
"""

import json

import pytest
import httpx

from shared.geometry import GeometryGenerator
from shared.geoservices import assert_geoservices_error, assert_geoservices_feature_set


def _assert_edit_results_succeeded(data: dict, key: str, expected_count: int) -> list[dict]:
    assert "error" not in data, data
    results = data.get(key)
    assert isinstance(results, list) and len(results) == expected_count, data
    for entry in results:
        assert isinstance(entry, dict) and entry.get("success") is True, results
    return results


def _extract_object_id(attributes: dict) -> int:
    for key in ("OBJECTID", "objectid", "id"):
        value = attributes.get(key)
        if value is not None:
            return value
    raise AssertionError(f"Feature attributes missing object ID: {attributes}")


def assert_single_add_succeeded(response: httpx.Response) -> None:
    assert response.status_code == 200, response.text
    add_results = response.json()["addResults"]
    assert len(add_results) == 1, add_results
    assert add_results[0]["success"] is True, add_results

class TestApplyEditsAdd:
    """Tests for add operations in applyEdits."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_add_single_feature(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add a single feature via applyEdits."""
        point = geometry_generator.point("new_feature")
        esri_point = point.to_gsr_json()

        adds = [
            {
                "geometry": esri_point,
                "attributes": {"name": "Test Feature"},
            }
        ]

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert response.status_code == 200
        data = response.json()

        # Response should contain addResults
        assert "addResults" in data
        add_results = data["addResults"]
        assert len(add_results) == 1
        assert add_results[0].get("success") is True
        assert "objectId" in add_results[0]

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_add_multiple_features(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add multiple features in a single request."""
        adds = []
        for i in range(3):
            point = geometry_generator.point(f"feature_{i}", lon=-122.4 + i * 0.01)
            adds.append({
                "geometry": point.to_gsr_json(),
                "attributes": {"name": f"Feature {i}"},
            })

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert response.status_code == 200
        data = response.json()

        add_results = data.get("addResults", [])
        assert len(add_results) == 3
        for result in add_results:
            assert result.get("success") is True

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_add_without_geometry(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
    ):
        """Add feature without geometry (attributes only)."""
        adds = [
            {"attributes": {"name": "No Geometry Feature"}}
        ]

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert_single_add_succeeded(response)

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.geometry
    def test_apply_edits_add_polygon(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Add a polygon feature."""
        polygon = geometry_generator.polygon_simple()
        esri_polygon = polygon.to_gsr_json()

        adds = [
            {
                "geometry": esri_polygon,
                "attributes": {"name": "Polygon Feature"},
            }
        ]

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert_single_add_succeeded(response)


class TestApplyEditsUpdate:
    """Tests for update operations in applyEdits."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_update_attributes(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Update feature attributes via applyEdits."""
        # First, add a feature to update
        point = geometry_generator.point("update_test")
        adds = [
            {
                "geometry": point.to_gsr_json(),
                "attributes": {"name": "Original Name"},
            }
        ]

        add_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert add_response.status_code == 200, add_response.text
        add_data = add_response.json()
        add_results = add_data.get("addResults", [])
        assert len(add_results) == 1 and add_results[0].get("success") is True, add_data
        object_id = add_results[0].get("objectId")
        assert object_id is not None, add_data

        # Now update the feature
        updates = [
            {
                "attributes": {
                    "OBJECTID": object_id,
                    "name": "Updated Name",
                }
            }
        ]

        update_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"updates": json.dumps(updates), "f": "json"},
        )
        assert update_response.status_code == 200
        update_data = update_response.json()

        update_results = update_data.get("updateResults", [])
        assert len(update_results) == 1
        assert update_results[0].get("success") is True

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_update_geometry(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Update feature geometry via applyEdits."""
        # First, add a feature
        point1 = geometry_generator.point("geom_update", lon=-122.4)
        adds = [
            {
                "geometry": point1.to_gsr_json(),
                "attributes": {"name": "Geometry Update Test"},
            }
        ]

        add_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert add_response.status_code == 200, add_response.text
        add_data = add_response.json()
        add_results = add_data.get("addResults", [])
        assert len(add_results) == 1 and add_results[0].get("success") is True, add_data
        object_id = add_results[0].get("objectId")
        assert object_id is not None, add_data

        # Update the geometry
        point2 = geometry_generator.point("new_location", lon=-122.5)
        updates = [
            {
                "geometry": point2.to_gsr_json(),
                "attributes": {"OBJECTID": object_id},
            }
        ]

        update_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"updates": json.dumps(updates), "f": "json"},
        )
        assert update_response.status_code == 200, update_response.text
        update_results = update_response.json().get("updateResults", [])
        assert len(update_results) == 1 and update_results[0].get("success") is True, update_results

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_update_nonexistent_returns_error(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
    ):
        """Update nonexistent feature should return error."""
        updates = [
            {
                "attributes": {
                    "OBJECTID": 999999999,
                    "name": "Should Fail",
                }
            }
        ]

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"updates": json.dumps(updates), "f": "json"},
        )
        assert response.status_code in (200, 400), response.text
        data = response.json()
        if response.status_code == 200:
            update_results = data.get("updateResults", [])
            assert len(update_results) == 1, data
            assert update_results[0].get("success") is False, data
        else:
            assert "error" in data, data


class TestApplyEditsDelete:
    """Tests for delete operations in applyEdits."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_delete_single(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Delete a single feature via applyEdits."""
        # First, add a feature to delete
        point = geometry_generator.point("delete_test")
        adds = [
            {
                "geometry": point.to_gsr_json(),
                "attributes": {"name": "To Be Deleted"},
            }
        ]

        add_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert add_response.status_code == 200, add_response.text
        add_data = add_response.json()
        add_results = add_data.get("addResults", [])
        assert len(add_results) == 1 and add_results[0].get("success") is True, add_data
        object_id = add_results[0].get("objectId")
        assert object_id is not None, add_data

        # Delete the feature
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"deletes": json.dumps([object_id]), "f": "json"},
        )
        assert response.status_code == 200
        data = response.json()

        delete_results = data.get("deleteResults", [])
        assert len(delete_results) == 1
        assert delete_results[0].get("success") is True

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_delete_multiple(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Delete multiple features in a single request."""
        # Add features to delete
        adds = []
        for i in range(3):
            point = geometry_generator.point(f"delete_{i}", lon=-122.4 + i * 0.01)
            adds.append({
                "geometry": point.to_gsr_json(),
                "attributes": {"name": f"Delete Me {i}"},
            })

        add_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        assert add_response.status_code == 200, add_response.text
        add_data = add_response.json()
        object_ids = [r.get("objectId") for r in add_data.get("addResults", []) if r.get("success") is True]
        object_ids = [oid for oid in object_ids if oid is not None]
        assert len(object_ids) == 3, add_data

        # Delete all features
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"deletes": json.dumps(object_ids), "f": "json"},
        )
        assert response.status_code == 200, response.text
        _assert_edit_results_succeeded(response.json(), "deleteResults", expected_count=3)

        object_id_list = ",".join(str(oid) for oid in object_ids)
        verify_response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": f"OBJECTID IN ({object_id_list})",
                "returnGeometry": "false",
                "f": "json",
            },
        )
        verify_data = assert_geoservices_feature_set(verify_response)
        assert verify_data["features"] == [], verify_data

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_delete_nonexistent(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
    ):
        """Delete nonexistent feature should handle gracefully."""
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"deletes": json.dumps([999999999]), "f": "json"},
        )
        assert response.status_code == 200, response.text
        data = response.json()
        delete_results = data.get("deleteResults", [])
        assert len(delete_results) == 1, data
        assert delete_results[0].get("success") is False, data


class TestApplyEditsCombined:
    """Tests for combined add/update/delete operations."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_combined_operations(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        geometry_generator: GeometryGenerator,
    ):
        """Perform add, update, and delete in a single request."""
        # First create features to work with
        point1 = geometry_generator.point("update_target", lon=-122.41)
        point2 = geometry_generator.point("delete_target", lon=-122.42)

        setup_adds = [
            {"geometry": point1.to_gsr_json(), "attributes": {"name": "Update Target"}},
            {"geometry": point2.to_gsr_json(), "attributes": {"name": "Delete Target"}},
        ]

        setup_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": json.dumps(setup_adds), "f": "json"},
        )
        assert setup_response.status_code == 200, setup_response.text
        setup_data = setup_response.json()
        add_results = _assert_edit_results_succeeded(setup_data, "addResults", expected_count=2)
        update_id = add_results[0].get("objectId")
        delete_id = add_results[1].get("objectId")
        assert update_id is not None and delete_id is not None, setup_data

        # Combined operation: add new, update one, delete one
        new_point = geometry_generator.point("new_feature", lon=-122.43)
        combined_response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={
                "adds": json.dumps([
                    {"geometry": new_point.to_gsr_json(), "attributes": {"name": "New Feature"}}
                ]),
                "updates": json.dumps([
                    {"attributes": {"OBJECTID": update_id, "name": "Updated"}}
                ]),
                "deletes": json.dumps([delete_id]),
                "f": "json",
            },
        )
        assert combined_response.status_code == 200, combined_response.text
        data = combined_response.json()

        combined_adds = _assert_edit_results_succeeded(data, "addResults", expected_count=1)
        _assert_edit_results_succeeded(data, "updateResults", expected_count=1)
        _assert_edit_results_succeeded(data, "deleteResults", expected_count=1)
        added_id = combined_adds[0].get("objectId")
        assert added_id is not None, data

        verify_response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={
                "where": f"OBJECTID IN ({added_id}, {update_id}, {delete_id})",
                "outFields": "OBJECTID,name",
                "returnGeometry": "false",
                "f": "json",
            },
        )
        verify_data = assert_geoservices_feature_set(verify_response)
        persisted = {
            _extract_object_id(feature["attributes"]): feature["attributes"].get("name")
            for feature in verify_data["features"]
        }
        assert persisted == {added_id: "New Feature", update_id: "Updated"}, verify_data


class TestApplyEditsErrors:
    """Tests for error handling in applyEdits."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_invalid_json(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
    ):
        """Invalid JSON should return error."""
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"adds": "not valid json", "f": "json"},
        )
        # PA-070/PA-117 (#2418): GeoServices REST signals errors with HTTP 200 and
        # an {"error": {"code": N}} body. GSR still returns an error object for
        # unparseable input, so a bare success can never satisfy this assertion.
        assert_geoservices_error(response, body_codes={400})

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_invalid_layer(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        geometry_generator: GeometryGenerator,
    ):
        """applyEdits on invalid layer should return error."""
        point = geometry_generator.point("test")
        adds = [{"geometry": point.to_gsr_json(), "attributes": {"name": "Test"}}]

        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/99999/applyEdits",
            data={"adds": json.dumps(adds), "f": "json"},
        )
        # PA-070/PA-117 (#2418): unknown layer -> HTTP 200 + {"error": {"code": 404}}.
        assert_geoservices_error(response, body_codes={400, 404})

    @pytest.mark.integration
    @pytest.mark.featureserver
    def test_apply_edits_empty_request(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
    ):
        """Empty applyEdits request should handle gracefully."""
        response = http_client.post(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/applyEdits",
            data={"f": "json"},
        )
        assert response.status_code == 200, response.text
        assert response.json() == {
            "addResults": [], "updateResults": [], "deleteResults": [], "success": True,
        }
