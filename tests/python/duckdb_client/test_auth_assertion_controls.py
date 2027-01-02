# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for DuckDB NB-DDB-AUTH-04 assertions; these do not certify a server."""
from __future__ import annotations

from types import SimpleNamespace
from unittest.mock import patch

import duckdb
import pytest

from shared.cert_test_doubles import ObservationRecorder
from shared.http_test_doubles import FakeHttpClient, FakeHttpResponse
from . import test_ogc_features

pytestmark = pytest.mark.duckdb_client


@pytest.fixture(scope="session", autouse=True)
def _write_cert_evidence():
    """Synthetic assertion controls must never emit live qualification evidence."""
    yield


class _FakeDuckDbConnection:
    def __init__(self) -> None:
        self.closed = False

    def execute(self, _sql: str) -> None:
        pass

    def close(self) -> None:
        self.closed = True


def _run_admin_probe(one_side_effect) -> list[tuple[tuple[object, ...], dict[str, object]]]:
    observed = ObservationRecorder()
    http = FakeHttpClient(
        get_responses=[
            FakeHttpResponse(200, {"success": True, "data": {"items": [{"name": "test_service"}]}})
        ]
    )
    conn = _FakeDuckDbConnection()

    with patch.object(test_ogc_features.duckdb, "connect", return_value=conn), patch.object(
        test_ogc_features, "one", side_effect=one_side_effect
    ):
        test_ogc_features.test_auth_02_api_key_admin_probe_succeeds(
            "http://controlled.invalid",
            http,
            "duckdb=1.5.5",
            observed,
            SimpleNamespace(ms=12),
        )
    assert conn.closed
    assert http.get_calls == [("http://controlled.invalid/api/v1/admin/services", None)]
    assert len(http.get_headers) == 1 and http.get_headers[0] is not None and "X-API-Key" in http.get_headers[0]
    return observed.records


RANGE_READ_LENGTH_FAILURES = pytest.mark.parametrize(
    "exc_type,message",
    [
        (duckdb.IOException, "IO Error: Short read on /api/v1/admin/services"),
        (duckdb.HTTPException, "HTTP Error: Server returned more data than expected"),
    ],
)


@RANGE_READ_LENGTH_FAILURES
def test_changed_document_length_is_read_again(exc_type, message: str) -> None:
    attempts = iter([exc_type(message), (True,)])

    def _fail_once(_conn, _sql):
        outcome = next(attempts)
        if isinstance(outcome, Exception):
            raise outcome
        return outcome

    records = _run_admin_probe(_fail_once)

    assert [(args[0], args[1]) for args, _ in records] == [
        ("CERT-AUTH-02", "pass"),
        ("NB-DDB-AUTH-04", "pass"),
    ]


@RANGE_READ_LENGTH_FAILURES
def test_persistent_range_read_error_fails_the_case(exc_type, message: str) -> None:
    attempts = []

    def _raise(_conn, _sql):
        attempts.append(1)
        raise exc_type(message)

    with pytest.raises(exc_type, match=message.split(": ")[1]):
        _run_admin_probe(_raise)
    assert len(attempts) == test_ogc_features.ADMIN_READ_ATTEMPTS


def test_unrelated_httpfs_exception_is_not_swallowed() -> None:
    def _raise(_conn, _sql):
        raise duckdb.HTTPException("HTTP Error: 401 Unauthorized")

    with pytest.raises(duckdb.HTTPException, match="401"):
        _run_admin_probe(_raise)


def test_successful_duckdb_read_records_nb_ddb_auth_04_as_pass() -> None:
    records = _run_admin_probe(lambda _conn, _sql: (True,))
    by_case = {args[0]: (args[1], kwargs) for args, kwargs in records}

    assert by_case["CERT-AUTH-02"][0] == "pass"
    assert by_case["NB-DDB-AUTH-04"][0] == "pass"
    assert "header survives into the HTTP GET" in str(by_case["NB-DDB-AUTH-04"][1]["notes"])
