# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import importlib.util
import sys
import types

import pytest

from .cert_test_helpers import (
    invoke_makereport,
    load_python_test_module,
    make_cert_item,
    make_failure_report,
    make_skip_report,
)


def _load_duckdb_conftest(monkeypatch: pytest.MonkeyPatch):
    if "duckdb" not in sys.modules and importlib.util.find_spec("duckdb") is None:
        monkeypatch.setitem(sys.modules, "duckdb", types.ModuleType("duckdb"))
    return load_python_test_module(monkeypatch, "duckdb_client.conftest")


class _EvidenceStub:
    def __init__(self) -> None:
        self.records: list[tuple[str, str, str]] = []

    def try_record(self, case_id: str, status: str, *, notes: str = "") -> None:
        self.records.append((case_id, status, notes))


def test_duckdb_setup_failure_is_recorded_as_fail(monkeypatch: pytest.MonkeyPatch) -> None:
    conftest = _load_duckdb_conftest(monkeypatch)
    evidence = _EvidenceStub()
    monkeypatch.setattr(conftest, "_evidence", evidence)

    invoke_makereport(
        conftest,
        make_cert_item("test_common_core", "CERT-CONN-01"),
        make_failure_report("setup", "RuntimeError: fixture boom"),
    )

    assert evidence.records == [("CERT-CONN-01", "fail", "RuntimeError: fixture boom")]


def test_duckdb_call_failure_and_setup_skip_are_recorded_and_teardown_ignored(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    conftest = _load_duckdb_conftest(monkeypatch)
    evidence = _EvidenceStub()
    monkeypatch.setattr(conftest, "_evidence", evidence)
    item = make_cert_item("test_ext", "NB-DDB-AUTH-03")

    invoke_makereport(conftest, item, make_failure_report("call", "call boom"))
    invoke_makereport(conftest, item, make_skip_report("setup", "skip reason"))
    invoke_makereport(conftest, item, make_failure_report("teardown", "teardown boom"))

    assert evidence.records == [
        ("NB-DDB-AUTH-03", "fail", "call boom"),
        ("NB-DDB-AUTH-03", "skip", "skip reason"),
    ]
