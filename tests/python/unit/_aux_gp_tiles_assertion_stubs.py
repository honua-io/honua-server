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


class CaseInsensitiveHeaders:
    def __init__(self, initial: dict[str, str] | None = None) -> None:
        self._items = {k.lower(): v for k, v in (initial or {}).items()}

    def get(self, key: str, default: str = "") -> str:
        return self._items.get(key.lower(), default)

    def __contains__(self, key: object) -> bool:
        return isinstance(key, str) and key.lower() in self._items

    def __getitem__(self, key: str) -> str:
        return self._items[key.lower()]


class FakeResponse:
    def __init__(
        self,
        status_code: int,
        payload: dict[str, object] | bytes | None = None,
        headers: dict[str, str] | None = None,
    ) -> None:
        self.status_code = status_code
        if isinstance(payload, bytes):
            self._payload: dict[str, object] | None = None
            self.content = payload
            self.text = ""
            default_headers = {"content-type": "application/vnd.mapbox-vector-tile"}
        elif payload is None:
            self._payload = None
            self.content = b""
            self.text = ""
            default_headers = {}
        else:
            self._payload = payload
            self.text = json.dumps(payload)
            self.content = self.text.encode("utf-8")
            default_headers = {"content-type": "application/json"}
        merged = {**default_headers, **(headers or {})}
        self.headers = CaseInsensitiveHeaders(merged)

    def json(self) -> dict[str, object]:
        if self._payload is None:
            raise ValueError("Response does not carry a JSON payload")
        return self._payload


class FakeHttpClient:
    def __init__(
        self,
        get_responses: list[FakeResponse] | None = None,
        post_responses: list[FakeResponse] | None = None,
    ) -> None:
        self._get_responses = list(get_responses or [])
        self._post_responses = list(post_responses or [])
        self.get_calls: list[tuple[str, dict[str, object] | None]] = []
        self.post_calls: list[tuple[str, dict[str, object] | None]] = []

    def get(
        self,
        url: str,
        *,
        params: dict[str, object] | None = None,
    ) -> FakeResponse:
        self.get_calls.append((url, params))
        return self._get_responses.pop(0)

    def post(
        self,
        url: str,
        *,
        data: dict[str, object] | None = None,
        json: dict[str, object] | None = None,
    ) -> FakeResponse:
        self.post_calls.append((url, data if data is not None else json))
        return self._post_responses.pop(0)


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
    return mod


def _stub_httpx_module() -> types.ModuleType:
    mod = types.ModuleType("httpx")
    mod.Client = object
    mod.Response = object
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
def load_python_test_module(module_name: str):
    stubs: dict[str, types.ModuleType] = {}
    for name, factory in (("pytest", _stub_pytest_module), ("httpx", _stub_httpx_module)):
        stub = _missing_module(name, factory)
        if stub is not None:
            stubs[name] = stub

    entry = str(TESTS_PYTHON_ROOT)
    sys.path.insert(0, entry)
    try:
        with mock.patch.dict(sys.modules, stubs):
            sys.modules.pop(module_name, None)
            yield importlib.import_module(module_name)
    finally:
        if entry in sys.path:
            sys.path.remove(entry)
