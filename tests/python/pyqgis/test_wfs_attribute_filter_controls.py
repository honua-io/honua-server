# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for PyQGIS WFS CERT-QFLT-01 attribute filter assertions."""
from __future__ import annotations

from unittest.mock import patch

import pytest

from . import test_wfs_client_compat
from .conftest import EXPECTED_ACTIVE_COUNT, EXPECTED_TOTAL_FEATURES

pytestmark = pytest.mark.pyqgis


@pytest.fixture(scope="session", autouse=True)
def _write_cert_evidence():
    """Synthetic assertion controls must never emit live qualification evidence."""
    yield


class _FakeError:
    def __init__(self, message: str = "") -> None:
        self._message = message

    def message(self) -> str:
        return self._message


class _FakeVectorLayer:
    def __init__(self, feature_count: int) -> None:
        self._feature_count = feature_count
        self.last_request = None

    def isValid(self) -> bool:
        return True

    def error(self) -> _FakeError:
        return _FakeError("")

    def getFeatures(self, request: object) -> list[object]:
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


def _run_attribute_filter(layer: _FakeVectorLayer, collector: _FakeCollector) -> None:
    with patch.object(test_wfs_client_compat, "make_wfs_layer", return_value=layer):
        test_wfs_client_compat.TestWfsClientCompat().test_attribute_filter(
            None,
            "http://controlled.invalid",
            "test_service:0",
            collector,
        )


def test_wfs_attribute_filter_passes_on_expected_active_count() -> None:
    layer = _FakeVectorLayer(feature_count=EXPECTED_ACTIVE_COUNT)
    collector = _FakeCollector()
    _run_attribute_filter(layer, collector)
    assert layer.last_request is not None
    assert layer.last_request.filterExpression().expression() == '"active" = true'
    assert len(collector.records) == 1
    case_id, status, kwargs = collector.records[0]
    assert case_id == "CERT-QFLT-01"
    assert status == "pass"
    assert kwargs.get("measured_count") == EXPECTED_ACTIVE_COUNT


@pytest.mark.parametrize("unexpected_count", [0, 1, 4, 6, 9, 11, 100])
def test_wfs_attribute_filter_fails_on_zero_or_unexpected_count(unexpected_count: int) -> None:
    collector = _FakeCollector()
    with pytest.raises(AssertionError):
        _run_attribute_filter(_FakeVectorLayer(feature_count=unexpected_count), collector)
    assert collector.records == []


def test_wfs_attribute_filter_skips_when_unfiltered_total_returned() -> None:
    collector = _FakeCollector()
    with pytest.raises(pytest.skip.Exception):
        _run_attribute_filter(_FakeVectorLayer(feature_count=EXPECTED_TOTAL_FEATURES), collector)
    assert len(collector.records) == 1
    case_id, status, kwargs = collector.records[0]
    assert case_id == "CERT-QFLT-01"
    assert status == "skip"
    assert kwargs.get("measured_count") == EXPECTED_TOTAL_FEATURES


def test_wfs_attribute_filter_fails_when_layer_is_invalid() -> None:
    collector = _FakeCollector()
    with pytest.raises(AssertionError, match="layer failed to load"):
        _run_attribute_filter(_InvalidVectorLayer(feature_count=EXPECTED_ACTIVE_COUNT), collector)
    assert collector.records == []
