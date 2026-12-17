# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
Fixtures and certification-evidence wiring for the RustGIS lane.

Every observation is made through the RustGIS engine itself (``rustgis.Session``):
its service discovery (``service.layers``), its layer loading (``service.add``,
``layer.addUrl``, ``map.addTiles``), its own feature reads, selection and identify,
and its map renderer. ``httpx`` is used only to mint the GSR token the client is
then given, because the engine's own token commands require an ``https://`` service.

The envelope schema, receipt bindings and status precedence come from
``tests/python/shared/cert_envelope.py``; the fixture expectations come from
``tests/python/shared/canonical_fixture.py``.
"""

from __future__ import annotations

import os
from pathlib import Path
from typing import Callable, Generator

import pytest
import rustgis
from _pytest.reports import TestReport

from shared import canonical_fixture
from shared.cert_envelope import (
    CertificationEvidenceCollector,
    build_lane_runtime,
    utc_now_compact,
)

CLIENT_LANE = "desktop-rustgis"
CLIENT_ID = "RustGIS"

#: Common-core IDs each protocol substantiates through the headless engine, with the
#: protocol version stamped on its envelope.
PROTOCOL_CASES: dict[str, tuple[str, frozenset[str]]] = {
    "geoservices-root": ("1.0", frozenset({"CERT-CONN-01", "CERT-DISC-01"})),
    "featureserver": ("1.0", frozenset({
        "CERT-CONN-01", "CERT-AUTH-01", "CERT-AUTH-02",
        "CERT-DISC-01", "CERT-DISC-02", "CERT-SCHM-01", "CERT-SCHM-02",
        "CERT-QFLT-01", "CERT-QFLT-02", "CERT-GEOM-01", "CERT-GEOM-02",
        "CERT-ERRH-01", "CERT-ERRH-02", "CERT-RNDR-01",
    })),
    "mapserver": ("1.0", frozenset({"CERT-DISC-01", "CERT-RNDR-01"})),
    "imageserver": ("1.0", frozenset({"CERT-DISC-01", "CERT-RNDR-01"})),
    "vectortileserver": ("1.0", frozenset({"CERT-DISC-01", "CERT-RNDR-01"})),
    "wms": ("1.3.0", frozenset({"CERT-DISC-01", "CERT-RNDR-01"})),
    "wmts": ("1.0.0", frozenset({"CERT-DISC-01", "CERT-RNDR-01"})),
    "wfs": ("2.0.0", frozenset({
        "CERT-DISC-01", "CERT-SCHM-01", "CERT-QFLT-02", "CERT-GEOM-01",
    })),
    "ogc-features": ("1.0", frozenset({
        "CERT-DISC-01", "CERT-SCHM-01", "CERT-QFLT-02", "CERT-GEOM-01",
    })),
    "ogc-tiles": ("1.0", frozenset({"CERT-DISC-01", "CERT-RNDR-01"})),
    "stac": ("1.0.0", frozenset({"CERT-DISC-01", "CERT-QFLT-02"})),
    "pmtiles": ("3", frozenset({"CERT-RNDR-01"})),
    "cog": ("GeoTIFF", frozenset({"CERT-DISC-02", "CERT-RNDR-01"})),
}

NOT_APPLICABLE_REASON = (
    "The RustGIS headless engine exposes no observable surface for this case on this "
    "protocol; the lane records only what the client itself performs."
)

_collectors: dict[str, CertificationEvidenceCollector] = {}


def pytest_configure(config: pytest.Config) -> None:
    config.addinivalue_line(
        "markers",
        "journey(protocol, *case_ids): protocol envelope and CERT-* or RG-* case identifiers.",
    )


def _resolve_base_url() -> str:
    raw = os.getenv("HONUA_RUSTGIS_BASE_URL") or os.getenv("HONUA_BASE_URL")
    if not raw:
        raise RuntimeError(
            "The RustGIS certification lane needs a target server. Set "
            "HONUA_RUSTGIS_BASE_URL (or HONUA_BASE_URL), e.g. http://honua:5000."
        )
    return raw.rstrip("/")


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared PostGIS-backed reset: this lane certifies a running server."""


@pytest.fixture(scope="session")
def base_url() -> str:
    return _resolve_base_url()


@pytest.fixture(scope="session")
def raster_service_id() -> str:
    return os.getenv("HONUA_RUSTGIS_RASTER_SERVICE_ID", "browser_compat")


@pytest.fixture(scope="session")
def secured_service_id() -> str:
    return os.getenv("HONUA_RUSTGIS_SECURED_SERVICE_ID", "cert_auth_vector")


@pytest.fixture
def session() -> rustgis.Session:
    """A fresh engine on a plain white page, so rendered pixels belong to Honua's layers."""
    engine = rustgis.Session()
    engine.set_basemap("blank", color="#ffffff")
    return engine


@pytest.fixture(scope="session")
def evidence(base_url: str) -> Callable[[str], CertificationEvidenceCollector]:
    runtime = build_lane_runtime(
        base_url=base_url,
        project_root=canonical_fixture.PROJECT_ROOT,
        fixture_path=canonical_fixture.SEED_PATH,
        server_config_path=canonical_fixture.SERVER_CONFIG_PATH,
        version_env="HONUA_RUSTGIS_SERVER_VERSION",
        commit_env="HONUA_RUSTGIS_SERVER_COMMIT",
    )
    for protocol, (protocol_version, applicable) in PROTOCOL_CASES.items():
        _collectors[protocol] = CertificationEvidenceCollector(
            runtime,
            client_lane=CLIENT_LANE,
            client_version=f"rustgis={rustgis.__version__}",
            protocol=protocol,
            protocol_version=protocol_version,
            applicable=applicable,
            not_applicable_reason=NOT_APPLICABLE_REASON,
            client_id=CLIENT_ID,
        )
    return _collectors.__getitem__


@pytest.fixture(scope="session", autouse=True)
def _write_cert_evidence(evidence) -> Generator[None, None, None]:
    yield
    override = os.environ.get("HONUA_RUSTGIS_OUTPUT_DIR")
    results_dir = Path(override) if override else canonical_fixture.TEST_RESULTS_ROOT
    results_dir.mkdir(parents=True, exist_ok=True)
    run_id = utc_now_compact()
    for protocol, collector in _collectors.items():
        collector.write_envelope(results_dir / f"{run_id}-{CLIENT_LANE}-{protocol}.cert.json")


@pytest.hookimpl(hookwrapper=True)
def pytest_runtest_makereport(item: pytest.Item, call):
    """Land failures and skips for journeys that never recorded their own outcome."""
    outcome = yield
    report: TestReport = outcome.get_result()
    for marker in item.iter_markers("journey"):
        if len(marker.args) < 2 or marker.args[0] not in _collectors:
            continue
        collector = _collectors[marker.args[0]]
        for case_id in marker.args[1:]:
            if collector.has_record(case_id):
                continue
            if report.failed and report.when in ("setup", "call"):
                collector.try_record(case_id, "fail", notes=(report.longreprtext or "")[:500])
            elif report.skipped:
                collector.try_record(
                    case_id, "skip", notes=str(report.longrepr)[:500] if report.longrepr else ""
                )
