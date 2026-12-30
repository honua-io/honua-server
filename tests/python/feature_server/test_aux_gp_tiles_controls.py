# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for ImageServer statistics, GPServer smoke, and MVT tile assertions."""
from __future__ import annotations

import json

import pytest

from . import test_auxiliary_services, test_gpserver_smoke, test_tiles

UNAVAILABLE_503_ENVELOPE: dict[str, object] = {
    "error": {
        "code": 503,
        "message": "Service Unavailable",
        "details": ["dependency-unavailable", "missingDependency: system-database"],
    }
}


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS worker-reset fixture; these controls run in-process."""


class _FakeHttpResponse:
    def __init__(
        self,
        status_code: int,
        payload: object = None,
        headers: dict[str, str] | None = None,
    ) -> None:
        self.status_code = status_code
        self._payload = payload
        default_headers = {"content-type": "application/json"}
        if headers is not None:
            default_headers = {k.lower(): v for k, v in headers.items()}
        self.headers = default_headers
        if isinstance(payload, bytes):
            self.content = payload
            self.text = ""
        else:
            self.text = "" if payload is None else json.dumps(payload)
            self.content = self.text.encode("utf-8")

    def json(self) -> object:
        return self._payload


class _FakeHttpClient:
    def __init__(
        self,
        *,
        get_responses: list[_FakeHttpResponse] | None = None,
        post_responses: list[_FakeHttpResponse] | None = None,
    ) -> None:
        self._get_responses = list(get_responses or [])
        self._post_responses = list(post_responses or [])
        self.get_calls: list[tuple[str, dict[str, object] | None]] = []

    def get(self, url: str, params: dict[str, object] | None = None) -> _FakeHttpResponse:
        self.get_calls.append((url, params))
        return self._get_responses.pop(0)

    def post(self, _url: str, data: dict[str, object] | None = None) -> _FakeHttpResponse:
        del data
        return self._post_responses.pop(0)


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
    client = _FakeHttpClient(get_responses=[_FakeHttpResponse(200, payload)])
    test_auxiliary_services.TestImageServer().test_compute_statistics_histograms_valid_request_returns_statistics(
        client, 1000
    )


def test_imageserver_stats_fails_on_empty_lists() -> None:
    with pytest.raises(AssertionError):
        _run_compute_statistics({"statistics": [], "histograms": []})
    payload = _valid_stats_payload()
    payload["histograms"] = []
    with pytest.raises(AssertionError):
        _run_compute_statistics(payload)


@pytest.mark.parametrize("field", ["min", "max", "mean"])
def test_imageserver_stats_fails_when_band_one_deviates_from_128(field: str) -> None:
    payload = _valid_stats_payload()
    payload["statistics"][0][field] = 64.0
    with pytest.raises(AssertionError):
        _run_compute_statistics(payload)


def test_imageserver_stats_rejects_error_envelope_and_accepts_constant_128() -> None:
    with pytest.raises(AssertionError):
        _run_compute_statistics({"error": {"code": 500, "message": "Internal error"}})
    _run_compute_statistics(_valid_stats_payload())


@pytest.mark.parametrize("status_code", [200, 503])
def test_gpserver_smoke_submit_fails_on_503_system_database_envelope(status_code: int) -> None:
    client = _FakeHttpClient(post_responses=[_FakeHttpResponse(status_code, UNAVAILABLE_503_ENVELOPE)])
    with pytest.raises(AssertionError):
        test_gpserver_smoke.TestGPServerSmoke().test_gpserver_submit_job_accepts_canonical_payload_before_store_check(
            client, "svc"
        )


def test_gpserver_smoke_submit_passes_for_accepted_job() -> None:
    client = _FakeHttpClient(
        post_responses=[_FakeHttpResponse(200, {"jobId": "job-123", "jobStatus": "esriJobSubmitted"})]
    )
    test_gpserver_smoke.TestGPServerSmoke().test_gpserver_submit_job_accepts_canonical_payload_before_store_check(
        client, "svc"
    )


@pytest.mark.parametrize("method_name", ["test_mvt_tile_returns_200", "test_mvt_tile_content_type"])
def test_mvt_tile_endpoints_reject_204_empty_tile(method_name: str) -> None:
    client = _FakeHttpClient(get_responses=[_FakeHttpResponse(204)])
    with pytest.raises(AssertionError):
        getattr(test_tiles.TestMvtTiles(), method_name)(client, 1000)


def test_mvt_where_clause_rejects_ignored_and_unmatched_200_responses() -> None:
    same_bytes = b"\x1a\x20" + (b"x" * 64)
    ignored = _FakeHttpClient(
        get_responses=[_FakeHttpResponse(200, same_bytes) for _ in range(3)]
    )
    with pytest.raises(AssertionError):
        test_tiles.TestMvtTiles().test_mvt_tile_with_where_clause(ignored, 1000)

    unmatched_200 = _FakeHttpClient(
        get_responses=[
            _FakeHttpResponse(200, b"\x1a\x40" + (b"x" * 80)),
            _FakeHttpResponse(200, b"\x1a\x10" + (b"x" * 16)),
            _FakeHttpResponse(200, b"\x1a\x02ab"),
        ]
    )
    with pytest.raises(AssertionError):
        test_tiles.TestMvtTiles().test_mvt_tile_with_where_clause(unmatched_200, 1000)


def test_mvt_where_clause_passes_when_filter_narrows_and_empties_tile() -> None:
    client = _FakeHttpClient(
        get_responses=[
            _FakeHttpResponse(200, b"\x1a\x40" + (b"x" * 80)),
            _FakeHttpResponse(200, b"\x1a\x10" + (b"x" * 16)),
            _FakeHttpResponse(204),
        ]
    )
    test_tiles.TestMvtTiles().test_mvt_tile_with_where_clause(client, 1000)
    assert len(client.get_calls) == 3


def test_mvt_cache_headers_rejects_missing_and_contradictory_directives() -> None:
    missing = _FakeHttpClient(get_responses=[_FakeHttpResponse(200, b"\x1a\x04test")])
    with pytest.raises(AssertionError):
        test_tiles.TestMvtTiles().test_mvt_tile_cache_headers(missing, 1000)

    contradictory = _FakeHttpClient(
        get_responses=[
            _FakeHttpResponse(
                200, b"\x1a\x04test", headers={"Cache-Control": "public, private, max-age=60"}
            )
        ]
    )
    with pytest.raises(AssertionError):
        test_tiles.TestMvtTiles().test_mvt_tile_cache_headers(contradictory, 1000)


@pytest.mark.parametrize(
    "header_value",
    [
        "public, max-age=60, s-maxage=300, stale-while-revalidate=60",
        "private, no-store",
    ],
)
def test_mvt_cache_headers_passes_for_valid_tile_policies(header_value: str) -> None:
    client = _FakeHttpClient(
        get_responses=[_FakeHttpResponse(200, b"\x1a\x04test", headers={"Cache-Control": header_value})]
    )
    test_tiles.TestMvtTiles().test_mvt_tile_cache_headers(client, 1000)
