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
    def __init__(self, status_code: int, payload: object, headers: dict[str, str] | None = None) -> None:
        self.status_code = status_code
        self._payload = payload
        self.headers = headers or {}
        self.text = payload if isinstance(payload, str) else json.dumps(payload)

    def json(self) -> object:
        return self._payload


class FakeHttpClient:
    def __init__(self, responses: list[FakeHttpResponse]) -> None:
        self._responses = list(responses)
        self.calls: list[tuple[str, dict[str, object] | None, dict[str, str] | None]] = []

    def get(
        self,
        url: str,
        *,
        params: dict[str, object] | None = None,
        headers: dict[str, str] | None = None,
    ) -> FakeHttpResponse:
        self.calls.append((url, params, headers))
        return self._responses.pop(0)


class RecordingCollector:
    def __init__(self) -> None:
        self.records: list[tuple[tuple[object, ...], dict[str, object]]] = []

    def record(self, *args: object, **kwargs: object) -> None:
        self.records.append((args, kwargs))


class FakeStopwatch:
    ms = 12


class FakeFrame:
    def __init__(self, columns: list[str], rows: int) -> None:
        self.columns = list(columns)
        self._rows = rows

    def __len__(self) -> int:
        return self._rows


class _ExcInfo:
    def __init__(self) -> None:
        self.value: BaseException | None = None


class _RaisesContext:
    def __init__(self, expected_exception: type[BaseException]) -> None:
        self._expected = expected_exception
        self.excinfo = _ExcInfo()

    def __enter__(self) -> _ExcInfo:
        return self.excinfo

    def __exit__(self, exc_type, exc_val, _exc_tb) -> bool:
        if exc_type is None:
            raise AssertionError(f"Did not raise {self._expected.__name__}")
        if not issubclass(exc_type, self._expected):
            return False
        self.excinfo.value = exc_val
        return True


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
    mod.raises = lambda exc: _RaisesContext(exc)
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


def _stub_duckdb_module() -> types.ModuleType:
    mod = types.ModuleType("duckdb")
    mod.IOException = type("IOException", (Exception,), {})
    mod.HTTPException = type("HTTPException", (Exception,), {})
    mod.DuckDBPyConnection = object
    mod.connect = lambda *_a, **_kw: None
    return mod


def _stub_geopandas_modules() -> dict[str, types.ModuleType]:
    geopandas_mod = types.ModuleType("geopandas")
    geopandas_mod.GeoDataFrame = object
    geopandas_mod.read_file = lambda *_a, **_kw: None

    pandas_mod = types.ModuleType("pandas")
    pyogrio_mod = types.ModuleType("pyogrio")
    pyogrio_errors_mod = types.ModuleType("pyogrio.errors")
    pyogrio_mod.errors = pyogrio_errors_mod

    pyproj_mod = types.ModuleType("pyproj")
    pyproj_mod.CRS = object
    pyproj_mod.Transformer = object

    shapely_mod = types.ModuleType("shapely")
    shapely_mod.wkb = types.SimpleNamespace()
    shapely_mod.wkt = types.SimpleNamespace()

    return {
        "geopandas": geopandas_mod,
        "pandas": pandas_mod,
        "pyogrio": pyogrio_mod,
        "pyogrio.errors": pyogrio_errors_mod,
        "pyproj": pyproj_mod,
        "shapely": shapely_mod,
    }


def _stub_owslib_modules() -> dict[str, types.ModuleType]:
    requests_mod = types.ModuleType("requests")
    owslib_mod = types.ModuleType("owslib")
    owslib_mod.__version__ = "0.0-stub"

    util_mod = types.ModuleType("owslib.util")
    util_mod.ServiceException = type("ServiceException", (Exception,), {})
    util_mod.Authentication = object
    util_mod.openURL = lambda *_a, **_kw: None
    util_mod.http_get = lambda *_a, **_kw: None

    fes2_mod = types.ModuleType("owslib.fes2")
    fes2_mod.FilterRequest = object
    fes2_mod.PropertyIsEqualTo = object
    fes2_mod.PropertyIsGreaterThan = object

    ogcapi_mod = types.ModuleType("owslib.ogcapi")
    features_mod = types.ModuleType("owslib.ogcapi.features")
    features_mod.Features = object

    wfs_mod = types.ModuleType("owslib.wfs")
    wfs_mod.WebFeatureService = object

    return {
        "requests": requests_mod,
        "owslib": owslib_mod,
        "owslib.util": util_mod,
        "owslib.fes2": fes2_mod,
        "owslib.ogcapi": ogcapi_mod,
        "owslib.ogcapi.features": features_mod,
        "owslib.wfs": wfs_mod,
    }


def _build_stub_modules() -> dict[str, types.ModuleType]:
    stubs: dict[str, types.ModuleType] = {
        "pytest": _stub_pytest_module(),
        "_pytest.reports": _stub_pytest_reports_module(),
        "httpx": _stub_httpx_module(),
        "duckdb": _stub_duckdb_module(),
    }
    stubs.update(_stub_geopandas_modules())
    stubs.update(_stub_owslib_modules())
    return stubs


@contextlib.contextmanager
def load_compat_module(module_name: str):
    stubs = _build_stub_modules()
    root = str(TESTS_PYTHON_ROOT)
    inserted = root not in sys.path
    if inserted:
        sys.path.insert(0, root)
    package_prefix = module_name.split(".")[0]
    saved_modules = {
        key: sys.modules.pop(key)
        for key in list(sys.modules)
        if key == package_prefix or key.startswith(f"{package_prefix}.")
    }
    try:
        with mock.patch.dict(sys.modules, stubs):
            yield importlib.import_module(module_name)
    finally:
        for key in list(sys.modules):
            if key == package_prefix or key.startswith(f"{package_prefix}."):
                sys.modules.pop(key, None)
        sys.modules.update(saved_modules)
        if inserted and root in sys.path:
            sys.path.remove(root)
