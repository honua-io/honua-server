# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _aux_gp_tiles_assertion_stubs import (
    FakeHttpClient,
    FakeResponse,
    load_python_test_module,
)


def _valid_stats_payload() -> dict[str, object]:
    return {
        "statistics": [
            {
                "min": 128.0,
                "max": 128.0,
                "mean": 128.0,
                "standardDeviation": 0.0,
                "count": 4096,
            }
        ],
        "histograms": [{"size": 0, "min": 0.0, "max": 0.0, "counts": []}],
    }


def _run_compute_statistics(payload: dict[str, object]) -> None:
    client = FakeHttpClient(get_responses=[FakeResponse(200, payload)])
    with load_python_test_module("feature_server.test_auxiliary_services") as mod:
        mod.TestImageServer().test_compute_statistics_histograms_valid_request_returns_statistics(
            client, 1000
        )


class ImageServerStatisticsAssertionsTests(unittest.TestCase):
    def test_fails_when_statistics_and_histograms_are_empty(self) -> None:
        with self.assertRaises(AssertionError):
            _run_compute_statistics({"statistics": [], "histograms": []})

    def test_fails_when_histograms_list_is_empty(self) -> None:
        payload = _valid_stats_payload()
        payload["histograms"] = []
        with self.assertRaises(AssertionError):
            _run_compute_statistics(payload)

    def test_fails_when_band_one_values_deviate_from_seeded_constant(self) -> None:
        for field in ("min", "max", "mean"):
            payload = _valid_stats_payload()
            payload["statistics"][0][field] = 64.0
            with self.subTest(field=field), self.assertRaises(AssertionError):
                _run_compute_statistics(payload)

    def test_fails_on_http_200_error_envelope(self) -> None:
        with self.assertRaises(AssertionError):
            _run_compute_statistics({"error": {"code": 500, "message": "Internal error"}})

    def test_passes_for_seeded_constant_128_raster(self) -> None:
        _run_compute_statistics(_valid_stats_payload())


if __name__ == "__main__":
    unittest.main()
