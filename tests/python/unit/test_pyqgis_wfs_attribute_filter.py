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
EXPECTED_ACTIVE_COUNT = 5
EXPECTED_TOTAL_FEATURES = 10


class _FakeSkipped(Exception):
    pass


class _FakeFeatureRequest:
    def __init__(self) -> None:
        self.expression: str | None = None

    def setFilterExpression(self, expression: str) -> _FakeFeatureRequest:
        self.expression = expression
        return self


class _FakeError:
    def __init__(self, message: str = "") -> None:
        self._message = message

    def message(self) -> str:
        return self._message


class _FakeVectorLayer:
    def __init__(self, feature_count: int) -> None:
        self._feature_count = feature_count
        self.last_request: _FakeFeatureRequest | None = None

    def isValid(self) -> bool:
        return True

    def error(self) -> _FakeError:
        return _FakeError("")

    def getFeatures(self, request: _FakeFeatureRequest) -> list[object]:
        self.last_request = request
        return [object() for _ in range(self._feature_count)]


class _InvalidVectorLayer(_FakeVectorLayer):
    def isValid(self) -> bool:
        return False

    def error(self) -> _FakeError:
        return _FakeError("layer failed to load")


class _FakeCollector:
    def __init__(self) -> None:
        self.records: list[tuple[str, str, dict[str, object]]] = []

    def record(self, test_case_id: str, status: str, **kwargs: object) -> None:
        self.records.append((test_case_id, status, kwargs))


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

    def _skip(reason: str = "") -> None:
        raise _FakeSkipped(reason)

    _skip.Exception = _FakeSkipped
    mod.skip = _skip
    mod.fail = lambda msg: (_ for _ in ()).throw(AssertionError(msg))
    return mod


def _stub_qgis_modules() -> dict[str, types.ModuleType]:
    qgis_mod = types.ModuleType("qgis")
    qgis_core = types.ModuleType("qgis.core")
    qgis_core.QgsFeatureRequest = _FakeFeatureRequest
    return {"qgis": qgis_mod, "qgis.core": qgis_core}


def _stub_pyqgis_conftest() -> types.ModuleType:
    conftest = types.ModuleType("pyqgis.conftest")
    conftest.CertificationEvidenceCollector = object
    conftest.EXPECTED_ACTIVE_COUNT = EXPECTED_ACTIVE_COUNT
    conftest.EXPECTED_ALPHA_X = -122.4900
    conftest.EXPECTED_ALPHA_Y = 37.7100
    conftest.EXPECTED_CRS_EPSG = 4326
    conftest.EXPECTED_FIELD_NAMES = set()
    conftest.EXPECTED_TOTAL_FEATURES = EXPECTED_TOTAL_FEATURES
    conftest.GEO_TOLERANCE = 1e-6
    conftest.make_wfs_layer = lambda *_args, **_kwargs: None
    return conftest


def _missing_module(name: str, factory) -> types.ModuleType | None:
    if name in sys.modules:
        return None
    try:
        importlib.import_module(name)
    except ModuleNotFoundError:
        return factory()
    return None


def _stub_modules() -> dict[str, types.ModuleType]:
    modules = _stub_qgis_modules()
    for name, factory in (("pytest", _stub_pytest_module), ("httpx", lambda: types.ModuleType("httpx"))):
        stub = _missing_module(name, factory)
        if stub is not None:
            modules[name] = stub
    modules["pyqgis.conftest"] = _stub_pyqgis_conftest()
    return modules


@contextlib.contextmanager
def _sys_path_front(entry: str):
    sys.path.insert(0, entry)
    try:
        yield
    finally:
        sys.path.remove(entry)


@contextlib.contextmanager
def _loaded_wfs_compat_module(layer: _FakeVectorLayer):
    with contextlib.ExitStack() as stack:
        stack.enter_context(mock.patch.dict(sys.modules, _stub_modules()))
        stack.enter_context(_sys_path_front(str(TESTS_PYTHON_ROOT)))
        sys.modules.pop("pyqgis.test_wfs_client_compat", None)
        stack.callback(sys.modules.pop, "pyqgis.test_wfs_client_compat", None)
        mod = importlib.import_module("pyqgis.test_wfs_client_compat")
        stack.enter_context(mock.patch.object(mod, "make_wfs_layer", return_value=layer))
        yield mod


class PyQgisWfsAttributeFilterTests(unittest.TestCase):
    def _run_attribute_filter(
        self,
        layer: _FakeVectorLayer,
        collector: _FakeCollector,
    ) -> None:
        with _loaded_wfs_compat_module(layer) as mod:
            mod.TestWfsClientCompat().test_attribute_filter(
                None,
                "http://honua.test",
                "test_service:0",
                collector,
            )

    def test_passes_when_expected_active_count_returned(self) -> None:
        layer = _FakeVectorLayer(feature_count=EXPECTED_ACTIVE_COUNT)
        collector = _FakeCollector()
        self._run_attribute_filter(layer, collector)
        self.assertIsNotNone(layer.last_request)
        self.assertEqual(layer.last_request.expression, '"active" = true')
        self.assertEqual(len(collector.records), 1)
        case_id, status, kwargs = collector.records[0]
        self.assertEqual(case_id, "CERT-QFLT-01")
        self.assertEqual(status, "pass")
        self.assertEqual(kwargs.get("measured_count"), EXPECTED_ACTIVE_COUNT)

    def test_fails_when_zero_features_returned(self) -> None:
        collector = _FakeCollector()
        with self.assertRaises(AssertionError):
            self._run_attribute_filter(_FakeVectorLayer(feature_count=0), collector)
        self.assertEqual(collector.records, [])

    def test_fails_when_unexpected_feature_count_returned(self) -> None:
        for unexpected_count in (1, 4, 6, 9, 11, 100):
            with self.subTest(count=unexpected_count):
                collector = _FakeCollector()
                with self.assertRaises(AssertionError):
                    self._run_attribute_filter(
                        _FakeVectorLayer(feature_count=unexpected_count),
                        collector,
                    )
                self.assertEqual(collector.records, [])

    def test_skips_when_unfiltered_total_features_returned(self) -> None:
        layer = _FakeVectorLayer(feature_count=EXPECTED_TOTAL_FEATURES)
        collector = _FakeCollector()
        with _loaded_wfs_compat_module(layer) as mod:
            with self.assertRaises(mod.pytest.skip.Exception):
                mod.TestWfsClientCompat().test_attribute_filter(
                    None,
                    "http://honua.test",
                    "test_service:0",
                    collector,
                )
        self.assertEqual(len(collector.records), 1)
        case_id, status, kwargs = collector.records[0]
        self.assertEqual(case_id, "CERT-QFLT-01")
        self.assertEqual(status, "skip")
        self.assertEqual(kwargs.get("measured_count"), EXPECTED_TOTAL_FEATURES)

    def test_fails_when_layer_is_invalid(self) -> None:
        collector = _FakeCollector()
        with self.assertRaises(AssertionError):
            self._run_attribute_filter(
                _InvalidVectorLayer(feature_count=EXPECTED_ACTIVE_COUNT),
                collector,
            )
        self.assertEqual(collector.records, [])


if __name__ == "__main__":
    unittest.main()
