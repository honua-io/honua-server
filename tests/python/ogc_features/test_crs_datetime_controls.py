# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for OGC API Features datetime, filter-crs, and bbox-crs assertions."""
from __future__ import annotations

import json

import pytest

from . import test_crs_datetime as _crs_datetime_module

SPATIAL_NAMES = ("alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota")
ALL_NAMES = (*SPATIAL_NAMES, "lambda")


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS worker-reset fixture; these controls run in-process."""


class _FakeHttpResponse:
    def __init__(self, status_code: int, payload: object) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = json.dumps(payload)

    def json(self) -> object:
        return self._payload


class _FakeHttpClient:
    def __init__(self, responses: list[_FakeHttpResponse]) -> None:
        self._responses = list(responses)

    def get(self, _url: str, *, params: dict[str, object] | None = None) -> _FakeHttpResponse:
        return self._responses.pop(0)


def _feature_collection(names: tuple[str, ...] | list[str]) -> dict[str, object]:
    features = [
        {
            "type": "Feature",
            "id": index + 1,
            "properties": {"name": name},
            "geometry": None if name == "lambda" else {"type": "Point", "coordinates": [-122.4194, 37.7749]},
        }
        for index, name in enumerate(names)
    ]
    return {"type": "FeatureCollection", "features": features}


@pytest.mark.parametrize("names", [[], list(ALL_NAMES)])
def test_datetime_instant_rejects_empty_and_unfiltered_results(names: list[str]) -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    with pytest.raises(AssertionError):
        suite.test_items_datetime_instant(
            _FakeHttpClient([_FakeHttpResponse(200, _feature_collection(names))]),
            "1000",
        )


def test_datetime_instant_accepts_exact_match() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    suite.test_items_datetime_instant(
        _FakeHttpClient([_FakeHttpResponse(200, _feature_collection(["lambda"]))]),
        "1000",
    )


@pytest.mark.parametrize("subset_names", [[], list(ALL_NAMES)])
def test_datetime_interval_rejects_empty_and_unfiltered_results(subset_names: list[str]) -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    with pytest.raises(AssertionError):
        suite.test_items_datetime_interval(
            _FakeHttpClient([
                _FakeHttpResponse(200, _feature_collection(subset_names)),
                _FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
            ]),
            "1000",
        )


def test_datetime_interval_accepts_exact_matches() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    suite.test_items_datetime_interval(
        _FakeHttpClient([
            _FakeHttpResponse(200, _feature_collection(["gamma", "delta", "epsilon"])),
            _FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
        ]),
        "1000",
    )


@pytest.mark.parametrize(
    "first_names,second_names",
    [
        ([], []),
        (list(SPATIAL_NAMES), list(SPATIAL_NAMES)),
    ],
)
def test_filter_crs_epsg4326_rejects_empty_and_swapped_axis_match(
    first_names: list[str], second_names: list[str]
) -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    with pytest.raises(AssertionError):
        suite.test_items_filter_crs_epsg4326(
            _FakeHttpClient([
                _FakeHttpResponse(200, _feature_collection(first_names)),
                _FakeHttpResponse(200, _feature_collection(second_names)),
            ]),
            "1000",
        )


def test_filter_crs_epsg4326_accepts_lat_lon_and_rejects_swapped() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    suite.test_items_filter_crs_epsg4326(
        _FakeHttpClient([
            _FakeHttpResponse(200, _feature_collection(SPATIAL_NAMES)),
            _FakeHttpResponse(200, _feature_collection([])),
        ]),
        "1000",
    )


@pytest.mark.parametrize(
    "responses",
    [
        [_FakeHttpResponse(200, _feature_collection([])), _FakeHttpResponse(400, {"detail": "out of range"})],
        [_FakeHttpResponse(200, _feature_collection(ALL_NAMES)), _FakeHttpResponse(200, _feature_collection(ALL_NAMES))],
    ],
)
def test_bbox_crs_epsg4326_rejects_empty_and_swapped_axis_match(responses: list[_FakeHttpResponse]) -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    with pytest.raises(AssertionError):
        suite.test_items_bbox_crs_epsg4326(_FakeHttpClient(responses), "1000")


def test_bbox_crs_epsg4326_accepts_lat_lon_and_400_on_swapped() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    suite.test_items_bbox_crs_epsg4326(
        _FakeHttpClient([
            _FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
            _FakeHttpResponse(400, {"detail": "out of range"}),
        ]),
        "1000",
    )
