# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import importlib
from pathlib import Path
from types import SimpleNamespace

import pytest

PYTHON_TESTS_ROOT = str(Path(__file__).resolve().parents[1])


class _RecordingCollector:
    def __init__(self) -> None:
        self.records: list[dict[str, object]] = []

    def record(self, cert_id: str, status: str, **kwargs: object) -> None:
        self.records.append({"cert_id": cert_id, "status": status, **kwargs})


def _load_edit_module(monkeypatch: pytest.MonkeyPatch):
    monkeypatch.syspath_prepend(PYTHON_TESTS_ROOT)
    return importlib.import_module("pyqgis.test_day1_features_and_edits")


def _runtime() -> SimpleNamespace:
    return SimpleNamespace(base_url="http://localhost:8080", service_id="test_service", collection_id="0")


def test_featureserver_edit_fails_when_start_editing_returns_false(monkeypatch: pytest.MonkeyPatch) -> None:
    mod = _load_edit_module(monkeypatch)
    probe = SimpleNamespace(
        isValid=lambda: True,
        startEditing=lambda: False,
        rollBack=lambda: pytest.fail("rollBack must not run when startEditing fails"),
        error=lambda: SimpleNamespace(message=lambda: "provider is read-only"),
    )
    monkeypatch.setattr(mod, "_make_featureserver_layer", lambda url, name="": probe)
    monkeypatch.setattr(
        mod.httpx,
        "post",
        lambda *args, **kwargs: pytest.fail("HTTP applyEdits fallback must not be used"),
    )
    if hasattr(mod, "_run_apply_edits_with_qgis_reload"):
        monkeypatch.setattr(
            mod,
            "_run_apply_edits_with_qgis_reload",
            lambda *args, **kwargs: pytest.fail("HTTP applyEdits fallback must not be used"),
        )

    evidence = _RecordingCollector()
    with pytest.raises(AssertionError, match="editing|read-only"):
        mod.test_featureserver_round_trip_edit_on_scratch_layer(None, _runtime(), evidence)

    assert evidence.records == []


def test_featureserver_edit_runs_native_path_when_start_editing_succeeds(monkeypatch: pytest.MonkeyPatch) -> None:
    mod = _load_edit_module(monkeypatch)
    rolled_back = []
    probe = SimpleNamespace(
        isValid=lambda: True,
        startEditing=lambda: True,
        rollBack=lambda: rolled_back.append(True),
        error=lambda: SimpleNamespace(message=lambda: ""),
    )
    monkeypatch.setattr(mod, "_make_featureserver_layer", lambda url, name="": probe)
    monkeypatch.setattr(mod, "_run_native_qgis_edit_roundtrip", lambda url, marker, updated: "native-qgis-edit")

    evidence = _RecordingCollector()
    mod.test_featureserver_round_trip_edit_on_scratch_layer(None, _runtime(), evidence)

    assert rolled_back == [True]
    assert len(evidence.records) == 1
    assert evidence.records[0]["cert_id"] == "CERT-EDIT-01"
    assert evidence.records[0]["status"] == "pass"
    assert "native-qgis-edit" in str(evidence.records[0]["notes"])
