# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import contextlib
import importlib
import json
import sys
import types
from pathlib import Path
from unittest import mock

TESTS_PYTHON_ROOT = Path(__file__).resolve().parents[1]


class FakeResponse:
    def __init__(self, status_code: int, payload: dict[str, object]) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = json.dumps(payload)
        self.content = self.text.encode("utf-8")
        self.headers = {"content-type": "application/json"}

    def json(self) -> dict[str, object]:
        return self._payload


class FakeHttpClient:
    def __init__(
        self,
        post_responses: list[FakeResponse] | None = None,
        get_responses: list[FakeResponse] | None = None,
    ) -> None:
        self._post_responses = list(post_responses or [])
        self._get_responses = list(get_responses or [])
        self.post_calls: list[tuple[str, dict[str, object]]] = []
        self.get_calls: list[tuple[str, dict[str, object]]] = []

    def post(self, url: str, *, data: dict[str, object]) -> FakeResponse:
        self.post_calls.append((url, data))
        return self._post_responses.pop(0)

    def get(self, url: str, *, params: dict[str, object]) -> FakeResponse:
        self.get_calls.append((url, params))
        return self._get_responses.pop(0)


class _StubMark:
    def __getattr__(self, _name: str):
        return _mark_decorator


def _mark_decorator(*args: object, **kwargs: object):
    if len(args) == 1 and callable(args[0]) and not kwargs:
        return args[0]
    return lambda fn: fn


class _Approx:
    def __init__(self, expected: float, abs: float = 1e-6) -> None:
        self._expected = expected
        self._abs = abs

    def __eq__(self, other: object) -> bool:
        return (
            isinstance(other, (int, float))
            and not isinstance(other, bool)
            and abs(other - self._expected) <= self._abs
        )


def _stub_pytest_module() -> types.ModuleType:
    mod = types.ModuleType("pytest")
    mod.mark = _StubMark()
    mod.fixture = lambda *_a, **_kw: (lambda fn: fn)
    mod.approx = lambda expected, abs=1e-6: _Approx(expected, abs=abs)
    mod.skip = lambda msg="": (_ for _ in ()).throw(RuntimeError(f"unexpected skip: {msg}"))
    return mod


def _stub_httpx_module() -> types.ModuleType:
    mod = types.ModuleType("httpx")
    mod.Client = object
    mod.Response = object
    return mod


def _stub_pyproj_module() -> types.ModuleType:
    mod = types.ModuleType("pyproj")
    mod.Transformer = object
    return mod


def missing_module(name: str, factory) -> types.ModuleType | None:
    if name in sys.modules:
        return None
    try:
        importlib.import_module(name)
    except ModuleNotFoundError:
        return factory()
    return None


@contextlib.contextmanager
def load_feature_server_module(
    module_name: str, extra_stubs: dict[str, types.ModuleType] | None = None
):
    stubs: dict[str, types.ModuleType] = {}
    for name, factory in (
        ("pytest", _stub_pytest_module),
        ("httpx", _stub_httpx_module),
        ("pyproj", _stub_pyproj_module),
    ):
        stub = missing_module(name, factory)
        if stub is not None:
            stubs[name] = stub
    if extra_stubs:
        stubs.update(extra_stubs)

    entry = str(TESTS_PYTHON_ROOT)
    sys.path.insert(0, entry)
    try:
        with mock.patch.dict(sys.modules, stubs):
            sys.modules.pop(module_name, None)
            yield importlib.import_module(module_name)
    finally:
        if entry in sys.path:
            sys.path.remove(entry)
