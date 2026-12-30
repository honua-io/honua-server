# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for GPServer Python client compatibility 503 rejection assertions."""
from __future__ import annotations

import json

import pytest

from . import test_gpserver_client_compat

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
    def __init__(self, status_code: int, payload: object) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = json.dumps(payload)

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


@pytest.mark.parametrize("status_code", [200, 503])
def test_compat_submit_and_poll_fails_on_503_system_database_envelope(status_code: int) -> None:
    client = _FakeHttpClient(post_responses=[_FakeHttpResponse(status_code, UNAVAILABLE_503_ENVELOPE)])
    with pytest.raises(AssertionError):
        test_gpserver_client_compat.test_gpserver_python_client_submit_and_poll_workflow(client, "svc")


def test_compat_submit_and_poll_passes_for_wired_job_store() -> None:
    client = _FakeHttpClient(
        post_responses=[_FakeHttpResponse(200, {"jobId": "job-456", "jobStatus": "esriJobSubmitted"})],
        get_responses=[_FakeHttpResponse(200, {"jobId": "job-456", "jobStatus": "esriJobSucceeded"})],
    )
    test_gpserver_client_compat.test_gpserver_python_client_submit_and_poll_workflow(client, "svc")
    assert len(client.get_calls) == 1


def test_compat_missing_job_fails_on_503_envelope() -> None:
    client = _FakeHttpClient(get_responses=[_FakeHttpResponse(200, UNAVAILABLE_503_ENVELOPE)])
    with pytest.raises(AssertionError):
        test_gpserver_client_compat.test_gpserver_python_client_missing_job_uses_gsr_error_shape(client, "svc")


def test_compat_missing_job_passes_on_404_envelope() -> None:
    client = _FakeHttpClient(
        get_responses=[
            _FakeHttpResponse(
                200,
                {
                    "error": {
                        "code": 404,
                        "message": "Job not found",
                        "details": ["No job with ID missing-python-client-job"],
                    }
                },
            )
        ]
    )
    test_gpserver_client_compat.test_gpserver_python_client_missing_job_uses_gsr_error_shape(client, "svc")
