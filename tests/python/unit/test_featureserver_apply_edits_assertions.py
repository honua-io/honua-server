# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import sys
import types
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _featureserver_assertion_stubs import (
    FakeHttpClient,
    FakeResponse,
    load_feature_server_module,
    missing_module,
)


class _FakePoint:
    def __init__(self, lon: float = -122.4, lat: float = 37.7) -> None:
        self._lon = lon
        self._lat = lat

    def to_gsr_json(self) -> dict[str, object]:
        return {"x": self._lon, "y": self._lat, "spatialReference": {"wkid": 4326}}


class _FakeGeometryGenerator:
    def point(self, _name: str = "pt", lon: float = -122.4, lat: float = 37.7) -> _FakePoint:
        return _FakePoint(lon=lon, lat=lat)


def _extra_stubs() -> dict[str, types.ModuleType]:
    if missing_module("shapely", lambda: types.ModuleType("shapely")) is None:
        return {}
    geom_mod = types.ModuleType("shared.geometry")
    geom_mod.GeometryGenerator = _FakeGeometryGenerator
    return {"shared.geometry": geom_mod}


class ApplyEditsAssertionsTests(unittest.TestCase):
    def test_delete_multiple_fails_when_any_delete_returns_success_false(self) -> None:
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 10, "success": True},
                            {"objectId": 11, "success": True},
                            {"objectId": 12, "success": True},
                        ]
                    },
                ),
                FakeResponse(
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
            get_responses=[FakeResponse(200, {"features": []})],
        )

        with load_feature_server_module("feature_server.test_apply_edits", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestApplyEditsDelete().test_apply_edits_delete_multiple(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_delete_multiple_fails_when_deleted_row_persists_on_requery(self) -> None:
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 10, "success": True},
                            {"objectId": 11, "success": True},
                            {"objectId": 12, "success": True},
                        ]
                    },
                ),
                FakeResponse(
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
                FakeResponse(200, {"features": [{"attributes": {"objectid": 11, "name": "Delete Me 1"}}]})
            ],
        )

        with load_feature_server_module("feature_server.test_apply_edits", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestApplyEditsDelete().test_apply_edits_delete_multiple(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_delete_multiple_passes_when_all_deletes_succeed_and_rows_are_gone(self) -> None:
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 10, "success": True},
                            {"objectId": 11, "success": True},
                            {"objectId": 12, "success": True},
                        ]
                    },
                ),
                FakeResponse(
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
            get_responses=[FakeResponse(200, {"features": []})],
        )

        with load_feature_server_module("feature_server.test_apply_edits", _extra_stubs()) as mod:
            mod.TestApplyEditsDelete().test_apply_edits_delete_multiple(
                client, "svc", 1000, _FakeGeometryGenerator()
            )
        self.assertEqual(len(client.get_calls), 1)

    def test_combined_operations_fails_on_empty_result_arrays(self) -> None:
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {"addResults": [{"objectId": 20, "success": True}, {"objectId": 21, "success": True}]},
                ),
                FakeResponse(200, {"addResults": [], "updateResults": [], "deleteResults": []}),
            ],
        )

        with load_feature_server_module("feature_server.test_apply_edits", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestApplyEditsCombined().test_apply_edits_combined_operations(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_combined_operations_fails_when_operation_returns_success_false(self) -> None:
        for failing_key in ("addResults", "updateResults", "deleteResults"):
            combined_payload = {
                "addResults": [{"objectId": 22, "success": True}],
                "updateResults": [{"objectId": 20, "success": True}],
                "deleteResults": [{"objectId": 21, "success": True}],
            }
            combined_payload[failing_key] = [{"objectId": 20, "success": False}]
            client = FakeHttpClient(
                post_responses=[
                    FakeResponse(
                        200,
                        {"addResults": [{"objectId": 20, "success": True}, {"objectId": 21, "success": True}]},
                    ),
                    FakeResponse(200, combined_payload),
                ],
                get_responses=[FakeResponse(200, {"features": []})],
            )
            with self.subTest(failing_key=failing_key):
                with load_feature_server_module("feature_server.test_apply_edits", _extra_stubs()) as mod:
                    with self.assertRaises(AssertionError):
                        mod.TestApplyEditsCombined().test_apply_edits_combined_operations(
                            client, "svc", 1000, _FakeGeometryGenerator()
                        )

    def test_combined_operations_fails_when_persisted_state_mismatches(self) -> None:
        stale_features = [
            {"attributes": {"objectid": 20, "name": "Update Target"}},
            {"attributes": {"objectid": 21, "name": "Delete Target"}},
        ]
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {"addResults": [{"objectId": 20, "success": True}, {"objectId": 21, "success": True}]},
                ),
                FakeResponse(
                    200,
                    {
                        "addResults": [{"objectId": 22, "success": True}],
                        "updateResults": [{"objectId": 20, "success": True}],
                        "deleteResults": [{"objectId": 21, "success": True}],
                    },
                ),
            ],
            get_responses=[FakeResponse(200, {"features": stale_features})],
        )

        with load_feature_server_module("feature_server.test_apply_edits", _extra_stubs()) as mod:
            with self.assertRaises(AssertionError):
                mod.TestApplyEditsCombined().test_apply_edits_combined_operations(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_combined_operations_passes_when_edits_succeed_and_persist(self) -> None:
        persisted_features = [
            {"attributes": {"objectid": 0, "name": "New Feature"}},
            {"attributes": {"objectid": 20, "name": "Updated"}},
        ]
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(
                    200,
                    {"addResults": [{"objectId": 20, "success": True}, {"objectId": 21, "success": True}]},
                ),
                FakeResponse(
                    200,
                    {
                        "addResults": [{"objectId": 0, "success": True}],
                        "updateResults": [{"objectId": 20, "success": True}],
                        "deleteResults": [{"objectId": 21, "success": True}],
                    },
                ),
            ],
            get_responses=[FakeResponse(200, {"features": persisted_features})],
        )

        with load_feature_server_module("feature_server.test_apply_edits", _extra_stubs()) as mod:
            mod.TestApplyEditsCombined().test_apply_edits_combined_operations(
                client, "svc", 1000, _FakeGeometryGenerator()
            )
        self.assertEqual(len(client.get_calls), 1)


if __name__ == "__main__":
    unittest.main()
