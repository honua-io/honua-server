# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for GPServer Python client compatibility 503 rejection assertions."""
from __future__ import annotations

import pytest

from feature_server.test_aux_gp_tiles_controls import (
    UNAVAILABLE_503_ENVELOPE,
    FakeHttpClient,
    FakeHttpResponse,
)

from . import test_gpserver_client_compat


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS worker-reset fixture; these controls run in-process."""


@pytest.mark.parametrize("status_code", [200, 503])
def test_compat_submit_and_poll_fails_on_503_system_database_envelope(status_code: int) -> None:
    client = FakeHttpClient(post_responses=[FakeHttpResponse(status_code, UNAVAILABLE_503_ENVELOPE)])
    with pytest.raises(AssertionError):
        test_gpserver_client_compat.test_gpserver_python_client_submit_and_poll_workflow(client, "svc")


def test_compat_submit_and_poll_passes_for_wired_job_store() -> None:
    client = FakeHttpClient(
        post_responses=[FakeHttpResponse(200, {"jobId": "job-456", "jobStatus": "esriJobSubmitted"})],
        get_responses=[FakeHttpResponse(200, {"jobId": "job-456", "jobStatus": "esriJobSucceeded"})],
    )
    test_gpserver_client_compat.test_gpserver_python_client_submit_and_poll_workflow(client, "svc")
    assert len(client.get_calls) == 1


def test_compat_missing_job_fails_on_503_envelope() -> None:
    client = FakeHttpClient(get_responses=[FakeHttpResponse(200, UNAVAILABLE_503_ENVELOPE)])
    with pytest.raises(AssertionError):
        test_gpserver_client_compat.test_gpserver_python_client_missing_job_uses_gsr_error_shape(client, "svc")


def test_compat_missing_job_passes_on_404_envelope() -> None:
    client = FakeHttpClient(
        get_responses=[
            FakeHttpResponse(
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
