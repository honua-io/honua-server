# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import contextlib
import importlib
import sys
import types
import unittest
from pathlib import Path
from unittest import mock

TESTS_PYTHON_ROOT = Path(__file__).resolve().parents[1]


class _FakeResponse:
    def __init__(self, status_code: int, payload: dict[str, object]) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = str(payload)
        self.content = self.text.encode("utf-8")
        self.headers = {"content-type": "application/json"}

    def json(self) -> dict[str, object]:
        return self._payload


class _FakeHttpClient:
    def __init__(
        self,
        post_responses: list[_FakeResponse],
        get_responses: list[_FakeResponse] | None = None,
    ) -> None:
        self._post_responses = list(post_responses)
        self._get_responses = list(get_responses or [])
        self.post_calls: list[tuple[str, dict[str, object]]] = []
        self.get_calls: list[tuple[str, dict[str, object]]] = []

    def post(self, url: str, *, data: dict[str, object]) -> _FakeResponse:
        self.post_calls.append((url, data))
        return self._post_responses.pop(0)

    def get(self, url: str, *, params: dict[str, object]) -> _FakeResponse:
        self.get_calls.append((url, params))
        return self._get_responses.pop(0)


class _FakePoint:
    def __init__(self, lon: float = -122.4, lat: float = 37.7) -> None:
        self._lon = lon
        self._lat = lat

    def to_gsr_json(self) -> dict[str, object]:
        return {"x": self._lon, "y": self._lat, "spatialReference": {"wkid": 4326}}


class _FakeGeometryGenerator:
    def point(self, _name: str = "pt", lon: float = -122.4, lat: float = 37.7) -> _FakePoint:
        return _FakePoint(lon=lon, lat=lat)


class _StubMark:
    def __getattr__(self, _name: str):
        return _mark_decorator


def _mark_decorator(*args: object, **kwargs: object):
    if len(args) == 1 and callable(args[0]) and not kwargs:
        return args[0]
    return lambda fn: fn


def _stub_pytest_module() -> types.ModuleType:
    mod = types.ModuleType("pytest")
    mod.mark = _StubMark()
    mod.fixture = lambda *_a, **_kw: (lambda fn: fn)
    return mod


def _stub_httpx_module() -> types.ModuleType:
    mod = types.ModuleType("httpx")
    mod.Client = object
    mod.Response = object
    return mod


def _stub_shared_geometry() -> types.ModuleType:
    mod = types.ModuleType("shared.geometry")
    mod.GeometryGenerator = _FakeGeometryGenerator
    return mod


def _missing_module(name: str, factory) -> types.ModuleType | None:
    if name in sys.modules:
        return None
    try:
        importlib.import_module(name)
    except ModuleNotFoundError:
        return factory()
    return None


@contextlib.contextmanager
def _sys_path_front(entry: str):
    sys.path.insert(0, entry)
    try:
        yield
    finally:
        if entry in sys.path:
            sys.path.remove(entry)


@contextlib.contextmanager
def _load_apply_edits_module():
    stubs: dict[str, types.ModuleType] = {}
    for name, factory in (("pytest", _stub_pytest_module), ("httpx", _stub_httpx_module)):
        stub = _missing_module(name, factory)
        if stub is not None:
            stubs[name] = stub
    if _missing_module("shapely", lambda: types.ModuleType("shapely")) is not None:
        stubs["shared.geometry"] = _stub_shared_geometry()

    with _sys_path_front(str(TESTS_PYTHON_ROOT)), mock.patch.dict(sys.modules, stubs):
        sys.modules.pop("feature_server.test_apply_edits", None)
        yield importlib.import_module("feature_server.test_apply_edits")


class ApplyEditsAssertionsTests(unittest.TestCase):
    def test_delete_multiple_fails_when_any_delete_returns_success_false(self) -> None:
        client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 10, "success": True},
                            {"objectId": 11, "success": True},
                            {"objectId": 12, "success": True},
                        ]
                    },
                ),
                _FakeResponse(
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
            get_responses=[_FakeResponse(200, {"features": []})],
        )

        with _load_apply_edits_module() as mod:
            with self.assertRaises(AssertionError):
                mod.TestApplyEditsDelete().test_apply_edits_delete_multiple(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_delete_multiple_fails_when_deleted_row_persists_on_requery(self) -> None:
        client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 10, "success": True},
                            {"objectId": 11, "success": True},
                            {"objectId": 12, "success": True},
                        ]
                    },
                ),
                _FakeResponse(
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
                _FakeResponse(200, {"features": [{"attributes": {"objectid": 11, "name": "Delete Me 1"}}]})
            ],
        )

        with _load_apply_edits_module() as mod:
            with self.assertRaises(AssertionError):
                mod.TestApplyEditsDelete().test_apply_edits_delete_multiple(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_delete_multiple_passes_when_all_deletes_succeed_and_rows_are_gone(self) -> None:
        client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 10, "success": True},
                            {"objectId": 11, "success": True},
                            {"objectId": 12, "success": True},
                        ]
                    },
                ),
                _FakeResponse(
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
            get_responses=[_FakeResponse(200, {"features": []})],
        )

        with _load_apply_edits_module() as mod:
            mod.TestApplyEditsDelete().test_apply_edits_delete_multiple(
                client, "svc", 1000, _FakeGeometryGenerator()
            )
        self.assertEqual(len(client.get_calls), 1)

    def test_combined_operations_fails_on_empty_result_arrays(self) -> None:
        client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 20, "success": True},
                            {"objectId": 21, "success": True},
                        ]
                    },
                ),
                _FakeResponse(
                    200,
                    {"addResults": [], "updateResults": [], "deleteResults": []},
                ),
            ],
        )

        with _load_apply_edits_module() as mod:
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
            client = _FakeHttpClient(
                post_responses=[
                    _FakeResponse(
                        200,
                        {
                            "addResults": [
                                {"objectId": 20, "success": True},
                                {"objectId": 21, "success": True},
                            ]
                        },
                    ),
                    _FakeResponse(200, combined_payload),
                ],
                get_responses=[_FakeResponse(200, {"features": []})],
            )
            with self.subTest(failing_key=failing_key), _load_apply_edits_module() as mod:
                with self.assertRaises(AssertionError):
                    mod.TestApplyEditsCombined().test_apply_edits_combined_operations(
                        client, "svc", 1000, _FakeGeometryGenerator()
                    )

    def test_combined_operations_fails_when_persisted_state_mismatches(self) -> None:
        stale_features = [
            {"attributes": {"objectid": 20, "name": "Update Target"}},
            {"attributes": {"objectid": 21, "name": "Delete Target"}},
        ]
        client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 20, "success": True},
                            {"objectId": 21, "success": True},
                        ]
                    },
                ),
                _FakeResponse(
                    200,
                    {
                        "addResults": [{"objectId": 22, "success": True}],
                        "updateResults": [{"objectId": 20, "success": True}],
                        "deleteResults": [{"objectId": 21, "success": True}],
                    },
                ),
            ],
            get_responses=[_FakeResponse(200, {"features": stale_features})],
        )

        with _load_apply_edits_module() as mod:
            with self.assertRaises(AssertionError):
                mod.TestApplyEditsCombined().test_apply_edits_combined_operations(
                    client, "svc", 1000, _FakeGeometryGenerator()
                )

    def test_combined_operations_passes_when_edits_succeed_and_persist(self) -> None:
        persisted_features = [
            {"attributes": {"objectid": 0, "name": "New Feature"}},
            {"attributes": {"objectid": 20, "name": "Updated"}},
        ]
        client = _FakeHttpClient(
            post_responses=[
                _FakeResponse(
                    200,
                    {
                        "addResults": [
                            {"objectId": 20, "success": True},
                            {"objectId": 21, "success": True},
                        ]
                    },
                ),
                _FakeResponse(
                    200,
                    {
                        "addResults": [{"objectId": 0, "success": True}],
                        "updateResults": [{"objectId": 20, "success": True}],
                        "deleteResults": [{"objectId": 21, "success": True}],
                    },
                ),
            ],
            get_responses=[_FakeResponse(200, {"features": persisted_features})],
        )

        with _load_apply_edits_module() as mod:
            mod.TestApplyEditsCombined().test_apply_edits_combined_operations(
                client, "svc", 1000, _FakeGeometryGenerator()
            )
        self.assertEqual(len(client.get_calls), 1)


if __name__ == "__main__":
    unittest.main()
