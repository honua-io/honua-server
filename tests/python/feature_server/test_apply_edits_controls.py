# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for FeatureServer applyEdits per-operation and persistence assertions."""
from __future__ import annotations

import pytest

from shared.geometry import GeometryGenerator
from shared.http_test_doubles import FakeHttpClient, FakeHttpResponse

from . import test_apply_edits


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS worker-reset fixture; these controls run in-process."""


def _setup_three_adds() -> FakeHttpResponse:
    return FakeHttpResponse(
        200,
        {
            "addResults": [
                {"objectId": 10, "success": True},
                {"objectId": 11, "success": True},
                {"objectId": 12, "success": True},
            ]
        },
    )


def _setup_two_adds() -> FakeHttpResponse:
    return FakeHttpResponse(
        200,
        {"addResults": [{"objectId": 20, "success": True}, {"objectId": 21, "success": True}]},
    )


def test_delete_multiple_fails_when_any_delete_returns_success_false() -> None:
    client = FakeHttpClient(
        post_responses=[
            _setup_three_adds(),
            FakeHttpResponse(
                200,
                {
                    "deleteResults": [
                        {"objectId": 10, "success": True},
                        {"objectId": 11, "success": False, "error": {"code": 500}},
                        {"objectId": 12, "success": True},
                    ]
                },
            ),
        ],
        get_responses=[FakeHttpResponse(200, {"features": []})],
    )
    with pytest.raises(AssertionError):
        test_apply_edits.TestApplyEditsDelete().test_apply_edits_delete_multiple(
            client, "svc", 1000, GeometryGenerator()
        )


def test_delete_multiple_fails_when_deleted_row_persists_on_requery() -> None:
    client = FakeHttpClient(
        post_responses=[
            _setup_three_adds(),
            FakeHttpResponse(
                200,
                {
                    "deleteResults": [
                        {"objectId": 10, "success": True},
                        {"objectId": 11, "success": True},
                        {"objectId": 12, "success": True},
                    ]
                },
            ),
        ],
        get_responses=[
            FakeHttpResponse(200, {"features": [{"attributes": {"objectid": 11, "name": "Delete Me 1"}}]})
        ],
    )
    with pytest.raises(AssertionError):
        test_apply_edits.TestApplyEditsDelete().test_apply_edits_delete_multiple(
            client, "svc", 1000, GeometryGenerator()
        )


def test_delete_multiple_passes_when_all_deletes_succeed_and_rows_are_gone() -> None:
    client = FakeHttpClient(
        post_responses=[
            _setup_three_adds(),
            FakeHttpResponse(
                200,
                {
                    "deleteResults": [
                        {"objectId": 10, "success": True},
                        {"objectId": 11, "success": True},
                        {"objectId": 12, "success": True},
                    ]
                },
            ),
        ],
        get_responses=[FakeHttpResponse(200, {"features": []})],
    )
    test_apply_edits.TestApplyEditsDelete().test_apply_edits_delete_multiple(
        client, "svc", 1000, GeometryGenerator()
    )
    assert len(client.get_calls) == 1


def test_combined_operations_fails_on_empty_result_arrays() -> None:
    client = FakeHttpClient(
        post_responses=[
            _setup_two_adds(),
            FakeHttpResponse(200, {"addResults": [], "updateResults": [], "deleteResults": []}),
        ],
    )
    with pytest.raises(AssertionError):
        test_apply_edits.TestApplyEditsCombined().test_apply_edits_combined_operations(
            client, "svc", 1000, GeometryGenerator()
        )


@pytest.mark.parametrize("failing_key", ["addResults", "updateResults", "deleteResults"])
def test_combined_operations_fails_when_operation_returns_success_false(failing_key: str) -> None:
    combined_payload = {
        "addResults": [{"objectId": 22, "success": True}],
        "updateResults": [{"objectId": 20, "success": True}],
        "deleteResults": [{"objectId": 21, "success": True}],
    }
    combined_payload[failing_key] = [{"objectId": 20, "success": False}]
    client = FakeHttpClient(
        post_responses=[_setup_two_adds(), FakeHttpResponse(200, combined_payload)],
        get_responses=[FakeHttpResponse(200, {"features": []})],
    )
    with pytest.raises(AssertionError):
        test_apply_edits.TestApplyEditsCombined().test_apply_edits_combined_operations(
            client, "svc", 1000, GeometryGenerator()
        )


def test_combined_operations_fails_when_persisted_state_mismatches() -> None:
    stale_features = [
        {"attributes": {"objectid": 20, "name": "Update Target"}},
        {"attributes": {"objectid": 21, "name": "Delete Target"}},
    ]
    client = FakeHttpClient(
        post_responses=[
            _setup_two_adds(),
            FakeHttpResponse(
                200,
                {
                    "addResults": [{"objectId": 22, "success": True}],
                    "updateResults": [{"objectId": 20, "success": True}],
                    "deleteResults": [{"objectId": 21, "success": True}],
                },
            ),
        ],
        get_responses=[FakeHttpResponse(200, {"features": stale_features})],
    )
    with pytest.raises(AssertionError):
        test_apply_edits.TestApplyEditsCombined().test_apply_edits_combined_operations(
            client, "svc", 1000, GeometryGenerator()
        )


def test_combined_operations_passes_when_edits_succeed_and_persist() -> None:
    persisted_features = [
        {"attributes": {"objectid": 0, "name": "New Feature"}},
        {"attributes": {"objectid": 20, "name": "Updated"}},
    ]
    client = FakeHttpClient(
        post_responses=[
            _setup_two_adds(),
            FakeHttpResponse(
                200,
                {
                    "addResults": [{"objectId": 0, "success": True}],
                    "updateResults": [{"objectId": 20, "success": True}],
                    "deleteResults": [{"objectId": 21, "success": True}],
                },
            ),
        ],
        get_responses=[FakeHttpResponse(200, {"features": persisted_features})],
    )
    test_apply_edits.TestApplyEditsCombined().test_apply_edits_combined_operations(
        client, "svc", 1000, GeometryGenerator()
    )
    assert len(client.get_calls) == 1
