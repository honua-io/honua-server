# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for DuckDB NB-DDB-AUTH-04 assertions; these do not certify a server."""
from __future__ import annotations

import json
from types import SimpleNamespace
from unittest.mock import patch

import duckdb
import pytest

from . import test_ogc_features

pytestmark = pytest.mark.duckdb_client


@pytest.fixture(scope="session", autouse=True)
def _write_cert_evidence():
    """Synthetic assertion controls must never emit live qualification evidence."""
    yield


class _Observations:
    def __init__(self) -> None:
        self.records: list[tuple[tuple[object, ...], dict[str, object]]] = []

    def record(self, *args: object, **kwargs: object) -> None:
        self.records.append((args, kwargs))


class _FakeHttpResponse:
    def __init__(self, status_code: int, payload: object) -> None:
        self.status_code = status_code
        self._payload = payload
        self.text = json.dumps(payload)

    def json(self) -> object:
        return self._payload


class _FakeHttpClient:
    def __init__(self, response: _FakeHttpResponse) -> None:
        self._response = response

    def get(self, _url: str, *, headers: dict[str, str] | None = None) -> _FakeHttpResponse:
        return self._response


class _FakeDuckDbConnection:
    def __init__(self) -> None:
        self.closed = False

    def execute(self, _sql: str) -> None:
        pass

    def close(self) -> None:
        self.closed = True


def _run_admin_probe(one_side_effect) -> list[tuple[tuple[object, ...], dict[str, object]]]:
    observed = _Observations()
    http = _FakeHttpClient(
        _FakeHttpResponse(200, {"success": True, "data": {"items": [{"name": "test_service"}]}})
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
    return observed.records


@pytest.mark.parametrize(
    "exc_type,message,marker",
    [
        (duckdb.IOException, "IO Error: Short read on /api/v1/admin/services", "Short read"),
        (duckdb.HTTPException, "HTTP Error: Server returned more data than expected", "more data than expected"),
    ],
)
def test_range_read_error_records_nb_ddb_auth_04_as_skip(exc_type, message: str, marker: str) -> None:
    def _raise(_conn, _sql):
        raise exc_type(message)

    records = _run_admin_probe(_raise)
    by_case = {args[0]: (args[1], kwargs) for args, kwargs in records}

    assert by_case["CERT-AUTH-02"][0] == "pass"
    assert by_case["NB-DDB-AUTH-04"][0] == "skip"
    note = str(by_case["NB-DDB-AUTH-04"][1]["notes"])
    assert marker in note
    assert "header survives into the HTTP GET" not in note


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
