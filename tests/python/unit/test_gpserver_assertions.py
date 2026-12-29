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

UNAVAILABLE_503_ENVELOPE: dict[str, object] = {
    "error": {
        "code": 503,
        "message": "Service Unavailable",
        "details": ["dependency-unavailable", "missingDependency: system-database"],
    }
}


def _run_smoke_submit(client: FakeHttpClient) -> None:
    with load_python_test_module("feature_server.test_gpserver_smoke") as mod:
        mod.TestGPServerSmoke().test_gpserver_submit_job_accepts_canonical_payload_before_store_check(
            client, "svc"
        )


def _run_compat_submit_and_poll(client: FakeHttpClient) -> None:
    with load_python_test_module("gp_server.test_gpserver_client_compat") as mod:
        mod.test_gpserver_python_client_submit_and_poll_workflow(client, "svc")


def _run_compat_missing_job(client: FakeHttpClient) -> None:
    with load_python_test_module("gp_server.test_gpserver_client_compat") as mod:
        mod.test_gpserver_python_client_missing_job_uses_gsr_error_shape(client, "svc")


class GPServerAssertionsTests(unittest.TestCase):
    def test_smoke_submit_job_fails_on_503_system_database_envelope(self) -> None:
        for status_code in (200, 503):
            client = FakeHttpClient(
                post_responses=[FakeResponse(status_code, UNAVAILABLE_503_ENVELOPE)]
            )
            with self.subTest(status_code=status_code), self.assertRaises(AssertionError):
                _run_smoke_submit(client)

    def test_smoke_submit_job_passes_for_accepted_job(self) -> None:
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(200, {"jobId": "job-123", "jobStatus": "esriJobSubmitted"})
            ]
        )
        _run_smoke_submit(client)

    def test_compat_submit_and_poll_fails_on_503_system_database_envelope(self) -> None:
        for status_code in (200, 503):
            client = FakeHttpClient(
                post_responses=[FakeResponse(status_code, UNAVAILABLE_503_ENVELOPE)]
            )
            with self.subTest(status_code=status_code), self.assertRaises(AssertionError):
                _run_compat_submit_and_poll(client)

    def test_compat_submit_and_poll_passes_for_wired_job_store(self) -> None:
        client = FakeHttpClient(
            post_responses=[
                FakeResponse(200, {"jobId": "job-456", "jobStatus": "esriJobSubmitted"})
            ],
            get_responses=[
                FakeResponse(200, {"jobId": "job-456", "jobStatus": "esriJobSucceeded"})
            ],
        )
        _run_compat_submit_and_poll(client)
        self.assertEqual(len(client.get_calls), 1)

    def test_compat_missing_job_fails_on_503_envelope(self) -> None:
        client = FakeHttpClient(
            get_responses=[FakeResponse(200, UNAVAILABLE_503_ENVELOPE)]
        )
        with self.assertRaises(AssertionError):
            _run_compat_missing_job(client)

    def test_compat_missing_job_passes_on_404_envelope(self) -> None:
        client = FakeHttpClient(
            get_responses=[
                FakeResponse(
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
        _run_compat_missing_job(client)


if __name__ == "__main__":
    unittest.main()
