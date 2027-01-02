# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for OGC API Features datetime, filter-crs, and bbox-crs assertions."""
from __future__ import annotations

import pytest

from shared.http_test_doubles import FakeHttpClient, FakeHttpResponse
from . import test_crs_datetime as _crs_datetime_module

SPATIAL_NAMES = ("alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota")
ALL_NAMES = (*SPATIAL_NAMES, "lambda")
ITEMS_PATH = "/ogc/features/collections/1000/items"


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS worker-reset fixture; these controls run in-process."""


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
            FakeHttpClient(get_responses=[FakeHttpResponse(200, _feature_collection(names))]),
            "1000",
        )


def test_datetime_instant_accepts_exact_match() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    client = FakeHttpClient(get_responses=[FakeHttpResponse(200, _feature_collection(["lambda"]))])
    suite.test_items_datetime_instant(client, "1000")
    assert client.get_calls == [(ITEMS_PATH, {"datetime": "2024-01-10T12:00:00Z"})]


@pytest.mark.parametrize("subset_names", [[], list(ALL_NAMES)])
def test_datetime_interval_rejects_empty_and_unfiltered_results(subset_names: list[str]) -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    with pytest.raises(AssertionError):
        suite.test_items_datetime_interval(
            FakeHttpClient(
                get_responses=[
                    FakeHttpResponse(200, _feature_collection(subset_names)),
                    FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
                ]
            ),
            "1000",
        )


def test_datetime_interval_accepts_exact_matches() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    client = FakeHttpClient(
        get_responses=[
            FakeHttpResponse(200, _feature_collection(["gamma", "delta", "epsilon"])),
            FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
        ]
    )
    suite.test_items_datetime_interval(client, "1000")
    assert client.get_calls == [
        (ITEMS_PATH, {"datetime": "2024-01-03T00:00:00Z/2024-01-05T23:59:59Z"}),
        (ITEMS_PATH, {"datetime": "2024-01-01T00:00:00Z/2024-01-31T23:59:59Z"}),
    ]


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
            FakeHttpClient(
                get_responses=[
                    FakeHttpResponse(200, _feature_collection(first_names)),
                    FakeHttpResponse(200, _feature_collection(second_names)),
                ]
            ),
            "1000",
        )


def test_filter_crs_epsg4326_accepts_lat_lon_and_rejects_swapped() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    client = FakeHttpClient(
        get_responses=[
            FakeHttpResponse(200, _feature_collection(SPATIAL_NAMES)),
            FakeHttpResponse(200, _feature_collection([])),
        ]
    )
    suite.test_items_filter_crs_epsg4326(client, "1000")
    assert client.get_calls == [
        (
            ITEMS_PATH,
            {
                "filter": "S_INTERSECTS(geometry, POINT(37.7749 -122.4194))",
                "filter-crs": _crs_datetime_module.EPSG4326,
            },
        ),
        (
            ITEMS_PATH,
            {
                "filter": "S_INTERSECTS(geometry, POINT(-122.4194 37.7749))",
                "filter-crs": _crs_datetime_module.EPSG4326,
            },
        ),
    ]


@pytest.mark.parametrize(
    "responses",
    [
        [FakeHttpResponse(200, _feature_collection([])), FakeHttpResponse(400, {"detail": "out of range"})],
        [FakeHttpResponse(200, _feature_collection(ALL_NAMES)), FakeHttpResponse(200, _feature_collection(ALL_NAMES))],
        [FakeHttpResponse(200, _feature_collection(ALL_NAMES)), FakeHttpResponse(200, _feature_collection([]))],
    ],
)
def test_bbox_crs_epsg4326_rejects_empty_and_swapped_axis_non_400(
    responses: list[FakeHttpResponse],
) -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    with pytest.raises(AssertionError):
        suite.test_items_bbox_crs_epsg4326(FakeHttpClient(get_responses=responses), "1000")


def test_bbox_crs_epsg4326_accepts_lat_lon_and_400_on_swapped() -> None:
    suite = _crs_datetime_module.TestCrsAndDatetime()
    client = FakeHttpClient(
        get_responses=[
            FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
            FakeHttpResponse(400, {"detail": "out of range"}),
        ]
    )
    suite.test_items_bbox_crs_epsg4326(client, "1000")
    assert client.get_calls == [
        (
            ITEMS_PATH,
            {
                "bbox": "37.7,-122.5,37.8,-122.4",
                "bbox-crs": _crs_datetime_module.EPSG4326,
            },
        ),
        (
            ITEMS_PATH,
            {
                "bbox": "-122.5,37.7,-122.4,37.8",
                "bbox-crs": _crs_datetime_module.EPSG4326,
            },
        ),
    ]
