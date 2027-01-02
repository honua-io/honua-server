# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import importlib
from pathlib import Path
from types import SimpleNamespace

import pytest

PYTHON_TESTS_ROOT = str(Path(__file__).resolve().parents[1])


class RecordingCollector:
    def __init__(self) -> None:
        self.records: list[dict[str, object]] = []

    def record(self, cert_id: str, status: str, **kwargs: object) -> None:
        self.records.append({"cert_id": cert_id, "status": status, **kwargs})


def load_python_test_module(monkeypatch: pytest.MonkeyPatch, module_name: str):
    monkeypatch.syspath_prepend(PYTHON_TESTS_ROOT)
    return importlib.import_module(module_name)


def make_cert_item(name: str, cert_id: str) -> SimpleNamespace:
    return SimpleNamespace(
        name=name,
        get_closest_marker=lambda marker_name: SimpleNamespace(args=(cert_id,)) if marker_name == "cert" else None,
    )


def make_failure_report(when: str, detail: str) -> SimpleNamespace:
    return SimpleNamespace(when=when, failed=True, skipped=False, longreprtext=detail, longrepr=detail)


def make_skip_report(when: str, detail: str) -> SimpleNamespace:
    return SimpleNamespace(when=when, failed=False, skipped=True, longreprtext=detail, longrepr=detail)


def invoke_makereport(conftest, item: SimpleNamespace, report: SimpleNamespace) -> None:
    hook = conftest.pytest_runtest_makereport(item, None)
    next(hook)
    with pytest.raises(StopIteration):
        hook.send(SimpleNamespace(get_result=lambda: report))
