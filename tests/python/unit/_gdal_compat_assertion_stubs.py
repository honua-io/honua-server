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


class FakeHttpResponse:
    def __init__(self, status_code: int, payload: dict[str, object]) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = json.dumps(payload)

    def json(self) -> dict[str, object]:
        return self._payload


class FakeHttpClient:
    def __init__(self, responses: list[FakeHttpResponse]) -> None:
        self._responses = list(responses)
        self.get_calls: list[tuple[str, dict[str, object] | None]] = []

    def get(self, url: str, *, params: dict[str, object] | None = None) -> FakeHttpResponse:
        self.get_calls.append((url, params))
        return self._responses.pop(0)


class RecordingCollector:
    def __init__(self) -> None:
        self.records: list[tuple[tuple[object, ...], dict[str, object]]] = []

    def record(self, *args: object, **kwargs: object) -> None:
        self.records.append((args, kwargs))


class _ApproxValue:
    def __init__(self, expected: object, abs_tol: float = 1e-6) -> None:
        self._expected = expected
        self._abs = abs_tol

    def __eq__(self, other: object) -> bool:
        if isinstance(self._expected, (list, tuple)):
            return (
                isinstance(other, (list, tuple))
                and len(other) == len(self._expected)
                and all(_ApproxValue(exp, self._abs) == act for exp, act in zip(self._expected, other))
            )
        return (
            isinstance(other, (int, float))
            and not isinstance(other, bool)
            and abs(float(other) - float(self._expected)) <= self._abs
        )


class _StubMark:
    def __getattr__(self, _name: str):
        return _noop_decorator


def _noop_decorator(*args: object, **kwargs: object):
    if len(args) == 1 and callable(args[0]) and not kwargs:
        return args[0]
    return lambda fn: fn


def _stub_pytest_module() -> types.ModuleType:
    mod = types.ModuleType("pytest")
    mod.mark = _StubMark()
    mod.fixture = lambda *_a, **_kw: (lambda fn: fn)
    mod.hookimpl = lambda *_a, **_kw: (lambda fn: fn)
    mod.approx = lambda expected, abs=1e-6, rel=None: _ApproxValue(expected, abs_tol=abs)
    mod.fail = lambda msg="": (_ for _ in ()).throw(AssertionError(msg))
    mod.skip = lambda msg="": (_ for _ in ()).throw(RuntimeError(f"unexpected skip: {msg}"))
    mod.Item = object
    mod.Config = object
    mod.FixtureRequest = object
    return mod


def _stub_pytest_reports_module() -> types.ModuleType:
    mod = types.ModuleType("_pytest.reports")
    mod.TestReport = object
    return mod


def _stub_httpx_module() -> types.ModuleType:
    mod = types.ModuleType("httpx")
    mod.Client = object
    mod.Response = object
    return mod


def _collect_xy_points(coords: object) -> list[tuple[float, float]]:
    if isinstance(coords, (list, tuple)) and coords and isinstance(coords[0], (int, float)):
        return [(float(coords[0]), float(coords[1]))]
    if not isinstance(coords, (list, tuple)):
        return []
    points: list[tuple[float, float]] = []
    for item in coords:
        points.extend(_collect_xy_points(item))
    return points


class _StubGeometry:
    def __init__(self, geojson: dict[str, object]) -> None:
        self._geojson = geojson
        points = _collect_xy_points(geojson.get("coordinates"))
        self._points = points
        self.is_empty = len(points) == 0
        self.is_valid = not self.is_empty
        xs = [pt[0] for pt in points]
        ys = [pt[1] for pt in points]
        self.bounds = (min(xs), min(ys), max(xs), max(ys)) if points else (0.0, 0.0, 0.0, 0.0)

    @property
    def __geo_interface__(self) -> dict[str, object]:
        return self._geojson

    def normalize(self) -> "_StubGeometry":
        return self

    def intersects(self, other: "_StubGeometry") -> bool:
        ax0, ay0, ax1, ay1 = self.bounds
        bx0, by0, bx1, by1 = other.bounds
        return ax0 <= bx1 and ax1 >= bx0 and ay0 <= by1 and ay1 >= by0


def _stub_shapely_geometry_module() -> types.ModuleType:
    mod = types.ModuleType("shapely.geometry")

    def _box(*bounds: float) -> _StubGeometry:
        minx, miny, maxx, maxy = bounds
        ring = [[minx, miny], [maxx, miny], [maxx, maxy], [minx, maxy], [minx, miny]]
        return _StubGeometry({"type": "Polygon", "coordinates": [ring]})

    mod.box = _box
    mod.shape = _StubGeometry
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
def load_gdal_module(module_name: str):
    stubs: dict[str, types.ModuleType] = {}
    for name, factory in (
        ("pytest", _stub_pytest_module),
        ("_pytest.reports", _stub_pytest_reports_module),
        ("httpx", _stub_httpx_module),
        ("shapely.geometry", _stub_shapely_geometry_module),
    ):
        stub = _missing_module(name, factory)
        if stub is not None:
            stubs[name] = stub
    if "shapely.geometry" in stubs and "shapely" not in sys.modules:
        pkg = types.ModuleType("shapely")
        pkg.geometry = stubs["shapely.geometry"]
        stubs["shapely"] = pkg
    if "_pytest.reports" in stubs and "_pytest" not in sys.modules:
        pkg = types.ModuleType("_pytest")
        pkg.reports = stubs["_pytest.reports"]
        stubs["_pytest"] = pkg

    entry = str(TESTS_PYTHON_ROOT)
    sys.path.insert(0, entry)
    try:
        with mock.patch.dict(sys.modules, stubs):
            sys.modules.pop(module_name, None)
            yield importlib.import_module(module_name)
    finally:
        if entry in sys.path:
            sys.path.remove(entry)
