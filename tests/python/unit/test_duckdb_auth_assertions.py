# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _client_compat_assertion_stubs import (
    FakeHttpClient,
    FakeHttpResponse,
    FakeStopwatch,
    RecordingCollector,
    load_compat_module,
)


class _FakeDuckDbConnection:
    def __init__(self) -> None:
        self.executed: list[str] = []
        self.closed = False

    def execute(self, sql: str) -> None:
        self.executed.append(sql)

    def close(self) -> None:
        self.closed = True


def _run_admin_probe(duckdb_action) -> list[tuple[tuple[object, ...], dict[str, object]]]:
    with load_compat_module("duckdb_client.test_ogc_features") as mod:
        collector = RecordingCollector()
        http = FakeHttpClient(
            [FakeHttpResponse(200, {"success": True, "data": {"items": [{"name": "test_service"}]}})]
        )
        conn = _FakeDuckDbConnection()

        with mock.patch.object(mod.duckdb, "connect", return_value=conn), mock.patch.object(
            mod, "one", side_effect=duckdb_action(mod)
        ):
            mod.test_auth_02_api_key_admin_probe_succeeds(
                "http://honua.test",
                http,
                "duckdb=1.5.5",
                collector,
                FakeStopwatch(),
            )
        assert conn.closed
        return collector.records


class DuckDbAdminAuthAssertionTests(unittest.TestCase):
    def test_short_read_does_not_record_nb_ddb_auth_04_as_pass(self) -> None:
        def _raise_short_read(mod):
            def _one(_conn, _sql):
                raise mod.duckdb.IOException("IO Error: Short read on /api/v1/admin/services")

            return _one

        records = _run_admin_probe(_raise_short_read)
        by_case = {args[0]: (args[1], kwargs) for args, kwargs in records}

        self.assertEqual(by_case["CERT-AUTH-02"][0], "pass")
        self.assertNotEqual(by_case["NB-DDB-AUTH-04"][0], "pass")
        self.assertEqual(by_case["NB-DDB-AUTH-04"][0], "skip")
        note = str(by_case["NB-DDB-AUTH-04"][1]["notes"])
        self.assertIn("Short read", note)
        self.assertNotIn("header survives into the HTTP GET", note)

    def test_more_data_than_expected_does_not_record_nb_ddb_auth_04_as_pass(self) -> None:
        def _raise_more_data(mod):
            def _one(_conn, _sql):
                raise mod.duckdb.HTTPException("HTTP Error: Server returned more data than expected")

            return _one

        records = _run_admin_probe(_raise_more_data)
        by_case = {args[0]: (args[1], kwargs) for args, kwargs in records}

        self.assertEqual(by_case["NB-DDB-AUTH-04"][0], "skip")
        self.assertIn("more data than expected", str(by_case["NB-DDB-AUTH-04"][1]["notes"]))

    def test_successful_duckdb_read_records_nb_ddb_auth_04_as_pass(self) -> None:
        def _return_true(_mod):
            return lambda _conn, _sql: (True,)

        records = _run_admin_probe(_return_true)
        by_case = {args[0]: (args[1], kwargs) for args, kwargs in records}

        self.assertEqual(by_case["CERT-AUTH-02"][0], "pass")
        self.assertEqual(by_case["NB-DDB-AUTH-04"][0], "pass")
        self.assertIn("header survives into the HTTP GET", str(by_case["NB-DDB-AUTH-04"][1]["notes"]))


if __name__ == "__main__":
    unittest.main()
