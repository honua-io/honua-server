# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

import importlib
import json
import sys
import types
from pathlib import Path
from types import SimpleNamespace

import pytest


def _ensure_runtime_deps(monkeypatch):
    try:
        httpx_mod = importlib.import_module("httpx")
    except ModuleNotFoundError:
        httpx_mod = types.ModuleType("httpx")

        class _FakeHTTPError(Exception):
            pass

        httpx_mod.HTTPError = _FakeHTTPError
        httpx_mod.get = None
        monkeypatch.setitem(sys.modules, "httpx", httpx_mod)

    for dep in ("psycopg", "psycopg.sql", "testcontainers", "testcontainers.postgres"):
        if dep not in sys.modules:
            try:
                importlib.import_module(dep)
            except ModuleNotFoundError:
                stub = types.ModuleType(dep)
                if dep == "testcontainers.postgres":
                    stub.PostgresContainer = object
                monkeypatch.setitem(sys.modules, dep, stub)
    return httpx_mod


class _FakeMapSettings:
    def setDestinationCrs(self, _crs):
        pass

    def setLayers(self, _layers):
        pass

    def setOutputSize(self, _size):
        pass

    def setExtent(self, _extent):
        pass


class _FakeImage:
    def save(self, buf, _fmt):
        buf.payload = b"\x89PNG-fake"


class _FakeBuffer:
    def __init__(self):
        self.payload = b""

    def open(self, _mode):
        return True

    def data(self):
        return self.payload


def _make_fake_qgis_core(project, job_errors, transform_error):
    def _transform(_self, extent):
        if transform_error is not None:
            raise transform_error
        return extent

    qgis_core = types.ModuleType("qgis.core")
    qgis_core.QgsCoordinateReferenceSystem = lambda crs_id: crs_id
    qgis_core.QgsCoordinateTransform = type(
        "_FakeTransform", (), {"__init__": lambda *_: None, "transformBoundingBox": _transform}
    )
    qgis_core.QgsMapRendererSequentialJob = type(
        "_FakeJob",
        (),
        {
            "__init__": lambda *_: None,
            "start": lambda _self: None,
            "waitForFinished": lambda _self: None,
            "errors": lambda _self: list(job_errors),
            "renderedImage": lambda _self: _FakeImage(),
        },
    )
    qgis_core.QgsMapSettings = _FakeMapSettings
    qgis_core.QgsProject = SimpleNamespace(instance=lambda: project)
    return qgis_core


def _install_fake_qgis(monkeypatch, *, job_errors=(), transform_error=None):
    project = SimpleNamespace(added=[], removed=[])
    project.addMapLayer = lambda layer, add_to_legend=True: project.added.append(layer)
    project.takeMapLayer = lambda layer: project.removed.append(layer)

    qt_core = types.ModuleType("qgis.PyQt.QtCore")
    qt_core.QBuffer = _FakeBuffer
    qt_core.QIODevice = SimpleNamespace(WriteOnly=1)
    qt_core.QSize = lambda w, h: (w, h)
    qt_gui = types.ModuleType("qgis.PyQt.QtGui")
    qt_gui.QImage = _FakeImage

    modules = (
        ("qgis", types.ModuleType("qgis")),
        ("qgis.core", _make_fake_qgis_core(project, job_errors, transform_error)),
        ("qgis.PyQt", types.ModuleType("qgis.PyQt")),
        ("qgis.PyQt.QtCore", qt_core),
        ("qgis.PyQt.QtGui", qt_gui),
    )
    for name, mod in modules:
        monkeypatch.setitem(sys.modules, name, mod)
    return project


@pytest.mark.parametrize("override", [False, True])
def test_session_teardown_writes_all_protocol_envelopes(tmp_path, monkeypatch, override):
    _ensure_runtime_deps(monkeypatch)
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    lane = importlib.import_module("pyqgis.conftest")
    canonical_fixture = importlib.import_module("shared.canonical_fixture")
    default = tmp_path / "artifacts" / "test-results"
    monkeypatch.setattr(canonical_fixture, "TEST_RESULTS_ROOT", default)
    monkeypatch.delenv("HONUA_PYQGIS_OUTPUT_DIR", raising=False)
    monkeypatch.setenv("PYTEST_XDIST_WORKER", "gw2")
    output = tmp_path / "custom-output" if override else default
    if override:
        monkeypatch.setenv("HONUA_PYQGIS_OUTPUT_DIR", str(output))
    runtime = SimpleNamespace(server_version="test", server_commit="a" * 40,
                              fixture_revision="fixture", server_config_revision="config")
    collectors = [lane.CertificationEvidenceCollector(runtime, "test", protocol)
                  for protocol in ("ogc-features", "wfs", "cog")]
    for collector in collectors:
        collector.record("CERT-QUERY-01", "pass", measured_count=10)
    teardown = lane._write_cert_evidence.__wrapped__(*collectors)
    next(teardown)
    assert not output.exists()
    with pytest.raises(StopIteration):
        next(teardown)
    receipts = sorted(output.glob("*-desktop-qgis-*-gw2.cert.json"))
    assert len(receipts) == 3
    envelopes = [json.loads(receipt.read_text()) for receipt in receipts]
    assert {envelope["protocol"] for envelope in envelopes} == {"ogc-features", "wfs", "cog"}
    assert all(envelope["summary"]["passed"] == 1 for envelope in envelopes)
    if override:
        assert not default.exists()


def _protocol_marker_item(protocol: str):
    return SimpleNamespace(
        fspath="tests/python/pyqgis/test_day1_raster_and_tiles.py",
        get_closest_marker=lambda name: SimpleNamespace(args=(protocol,)) if name == "cert_protocol" else None,
    )


def test_day1_protocol_collectors_write_envelopes_and_route_markers(tmp_path, monkeypatch):
    _ensure_runtime_deps(monkeypatch)
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    lane = importlib.import_module("pyqgis.conftest")
    helpers = importlib.import_module("pyqgis.day1_cert_helpers")
    monkeypatch.setenv("HONUA_PYQGIS_OUTPUT_DIR", str(tmp_path))
    monkeypatch.delenv("PYTEST_XDIST_WORKER", raising=False)
    runtime = SimpleNamespace(
        server_version="test", server_commit="b" * 40, fixture_revision="fixture", server_config_revision="config",
    )
    extra = {
        protocol: lane.CertificationEvidenceCollector(runtime, "3.44", protocol)
        for protocol in ("wms", "wmts", "mvt", "featureserver", "mapserver", "vectortileserver")
    }
    extra["wms"].record("CERT-RNDR-01", "pass", measured_count=42)
    extra["featureserver"].record("CERT-EDIT-01", "fail", notes="edit failed")
    extra["mapserver"].record("CERT-DISC-01", "pass", notes="map discovered")
    extra["vectortileserver"].record("CERT-CONN-01", "pass", notes="vts loaded")
    monkeypatch.setattr(helpers, "_extra_evidence", extra)

    assert lane._collector_for_item(_protocol_marker_item("wms")) is extra["wms"]
    assert lane._collector_for_item(_protocol_marker_item("vectortileserver")) is extra["vectortileserver"]

    base = [lane.CertificationEvidenceCollector(runtime, "3.44", p) for p in ("ogc-features", "wfs", "cog")]
    teardown = lane._write_cert_evidence.__wrapped__(*base)
    next(teardown)
    with pytest.raises(StopIteration):
        next(teardown)

    receipts = sorted(tmp_path.glob("*-desktop-qgis-*.cert.json"))
    by_protocol = {json.loads(r.read_text())["protocol"]: json.loads(r.read_text()) for r in receipts}
    assert set(by_protocol) == {"wms", "featureserver", "mapserver", "vectortileserver"}
    assert by_protocol["wms"]["summary"]["passed"] == 1
    assert by_protocol["featureserver"]["summary"]["failed"] == 1
    assert by_protocol["mapserver"]["summary"]["passed"] == 1
    assert by_protocol["vectortileserver"]["summary"]["passed"] == 1


def test_read_server_version_sends_admin_api_key(monkeypatch):
    _ensure_runtime_deps(monkeypatch)
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    lane = importlib.import_module("pyqgis.conftest")
    cert_envelope = importlib.import_module("shared.cert_envelope")
    httpx_mod = cert_envelope.httpx
    monkeypatch.delenv("HONUA_PYQGIS_SERVER_VERSION", raising=False)

    seen_headers = []

    class _FakeResponse:
        def __init__(self, status_code, payload):
            self.status_code = status_code
            self._payload = payload

        def raise_for_status(self):
            if self.status_code >= 400:
                raise httpx_mod.HTTPError(f"HTTP {self.status_code}")

        def json(self):
            return self._payload

    def fake_get(url, *, timeout=None, headers=None):
        assert url == "http://honua.test/api/v1/admin/version"
        seen_headers.append(dict(headers or {}))
        if (headers or {}).get("X-API-Key") == "rotated-admin-key":
            return _FakeResponse(200, {"data": {"version": "2026.1.0"}})
        return _FakeResponse(401, {"error": "unauthorized"})

    monkeypatch.setattr(httpx_mod, "get", fake_get, raising=False)

    monkeypatch.delenv("HONUA_ADMIN_API_KEY", raising=False)
    assert lane._read_server_version("http://honua.test") == "unknown"

    monkeypatch.setenv("HONUA_ADMIN_API_KEY", "rotated-admin-key")
    assert lane._read_server_version("http://honua.test") == "2026.1.0"
    assert seen_headers[-1].get("X-API-Key") == "rotated-admin-key"

    monkeypatch.setenv("HONUA_PYQGIS_SERVER_VERSION", "override-2026.1")
    assert lane._read_server_version("http://honua.test") == "override-2026.1"


def test_render_layer_headless_returns_empty_bytes_on_job_errors(monkeypatch):
    _ensure_runtime_deps(monkeypatch)
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    lane = importlib.import_module("pyqgis.conftest")
    project = _install_fake_qgis(monkeypatch, job_errors=["provider timeout"])
    layer = SimpleNamespace(crs=lambda: "EPSG:4326", extent=lambda: (0, 0, 1, 1))

    assert lane.render_layer_headless(layer) == b""
    assert project.added == [layer]
    assert project.removed == [layer]


def test_render_layer_headless_removes_layer_on_exception(monkeypatch):
    _ensure_runtime_deps(monkeypatch)
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    lane = importlib.import_module("pyqgis.conftest")
    project = _install_fake_qgis(monkeypatch, transform_error=RuntimeError("crs transform failed"))
    layer = SimpleNamespace(crs=lambda: "EPSG:4326", extent=lambda: (0, 0, 1, 1))

    with pytest.raises(RuntimeError, match="crs transform failed"):
        lane.render_layer_headless(layer)
    assert project.added == [layer]
    assert project.removed == [layer]


def test_render_layer_headless_returns_png_and_removes_layer_on_success(monkeypatch):
    _ensure_runtime_deps(monkeypatch)
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    lane = importlib.import_module("pyqgis.conftest")
    project = _install_fake_qgis(monkeypatch, job_errors=[])
    layer = SimpleNamespace(crs=lambda: "EPSG:4326", extent=lambda: (0, 0, 1, 1))

    assert lane.render_layer_headless(layer) == b"\x89PNG-fake"
    assert project.added == [layer]
    assert project.removed == [layer]
