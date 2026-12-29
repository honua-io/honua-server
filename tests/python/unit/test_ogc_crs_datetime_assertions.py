# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _client_compat_assertion_stubs import (
    FakeHttpClient,
    FakeHttpResponse,
    load_compat_module,
)

SPATIAL_NAMES = ("alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota")
ALL_NAMES = (*SPATIAL_NAMES, "lambda")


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


class OgcCrsDatetimeAssertionTests(unittest.TestCase):
    def test_datetime_instant_rejects_empty_and_unfiltered_results(self) -> None:
        with load_compat_module("ogc_features.test_crs_datetime") as mod:
            suite = mod.TestCrsAndDatetime()

            with self.assertRaises(AssertionError):
                suite.test_items_datetime_instant(
                    FakeHttpClient([FakeHttpResponse(200, _feature_collection([]))]),
                    "1000",
                )

            with self.assertRaises(AssertionError):
                suite.test_items_datetime_instant(
                    FakeHttpClient([FakeHttpResponse(200, _feature_collection(ALL_NAMES))]),
                    "1000",
                )

            suite.test_items_datetime_instant(
                FakeHttpClient([FakeHttpResponse(200, _feature_collection(["lambda"]))]),
                "1000",
            )

    def test_datetime_interval_rejects_empty_and_unfiltered_results(self) -> None:
        with load_compat_module("ogc_features.test_crs_datetime") as mod:
            suite = mod.TestCrsAndDatetime()

            with self.assertRaises(AssertionError):
                suite.test_items_datetime_interval(
                    FakeHttpClient([
                        FakeHttpResponse(200, _feature_collection([])),
                        FakeHttpResponse(200, _feature_collection([])),
                    ]),
                    "1000",
                )

            with self.assertRaises(AssertionError):
                suite.test_items_datetime_interval(
                    FakeHttpClient([
                        FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
                        FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
                    ]),
                    "1000",
                )

            suite.test_items_datetime_interval(
                FakeHttpClient([
                    FakeHttpResponse(200, _feature_collection(["gamma", "delta", "epsilon"])),
                    FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
                ]),
                "1000",
            )

    def test_filter_crs_epsg4326_rejects_empty_and_swapped_axis_match(self) -> None:
        with load_compat_module("ogc_features.test_crs_datetime") as mod:
            suite = mod.TestCrsAndDatetime()

            with self.assertRaises(AssertionError):
                suite.test_items_filter_crs_epsg4326(
                    FakeHttpClient([
                        FakeHttpResponse(200, _feature_collection([])),
                        FakeHttpResponse(200, _feature_collection([])),
                    ]),
                    "1000",
                )

            with self.assertRaises(AssertionError):
                suite.test_items_filter_crs_epsg4326(
                    FakeHttpClient([
                        FakeHttpResponse(200, _feature_collection(SPATIAL_NAMES)),
                        FakeHttpResponse(200, _feature_collection(SPATIAL_NAMES)),
                    ]),
                    "1000",
                )

            suite.test_items_filter_crs_epsg4326(
                FakeHttpClient([
                    FakeHttpResponse(200, _feature_collection(SPATIAL_NAMES)),
                    FakeHttpResponse(200, _feature_collection([])),
                ]),
                "1000",
            )

    def test_bbox_crs_epsg4326_rejects_empty_and_swapped_axis_match(self) -> None:
        with load_compat_module("ogc_features.test_crs_datetime") as mod:
            suite = mod.TestCrsAndDatetime()

            with self.assertRaises(AssertionError):
                suite.test_items_bbox_crs_epsg4326(
                    FakeHttpClient([
                        FakeHttpResponse(200, _feature_collection([])),
                        FakeHttpResponse(400, {"detail": "out of range"}),
                    ]),
                    "1000",
                )

            with self.assertRaises(AssertionError):
                suite.test_items_bbox_crs_epsg4326(
                    FakeHttpClient([
                        FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
                        FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
                    ]),
                    "1000",
                )

            suite.test_items_bbox_crs_epsg4326(
                FakeHttpClient([
                    FakeHttpResponse(200, _feature_collection(ALL_NAMES)),
                    FakeHttpResponse(400, {"detail": "out of range"}),
                ]),
                "1000",
            )


if __name__ == "__main__":
    unittest.main()
