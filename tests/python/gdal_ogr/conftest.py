# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
GDAL/OGR interoperability test fixtures.

Provides skip logic, connection-string helpers, a subprocess wrapper,
and a session-scoped evidence collector that writes a structured JSON
report at session teardown.

Cases that read the docker/client-compat seed (the GeoServices services, the
seeded WCS coverage, the ImageServer raster and the published COG) run in the
Docker GDAL lane, which sets HONUA_BASE_URL. The in-process chain has no such
seed, so it deselects them instead of letting them skip; in the Docker lane a
missing seed fails them.
"""

from __future__ import annotations

import datetime
import json
import os
import shutil
import subprocess
import urllib.parse
from dataclasses import dataclass
from pathlib import Path
from typing import Callable

import pytest
from _pytest.reports import TestReport


# ============================================================================
# Structured result from an OGR CLI invocation
# ============================================================================


@dataclass(frozen=True)
class OgrResult:
    """Structured result from an OGR CLI command."""

    command: list[str]
    returncode: int
    stdout: str
    stderr: str

    @property
    def succeeded(self) -> bool:
        return self.returncode == 0

    def assert_success(self, msg: str = "") -> "OgrResult":
        """Assert the command exited 0; include full output on failure."""
        detail = msg or f"OGR command failed: {' '.join(self.command)}"
        assert self.succeeded, (
            f"{detail}\n"
            f"exit code: {self.returncode}\n"
            f"--- stdout ---\n{self.stdout}\n"
            f"--- stderr ---\n{self.stderr}"
        )
        return self


# ============================================================================
# Evidence collection
# ============================================================================


@dataclass
class _EvidenceRecord:
    test_name: str
    protocol: str
    category: str
    status: str
    detail: str = ""


class EvidenceCollector:
    """Accumulates per-test pass/fail/skip and writes a JSON report."""

    def __init__(self) -> None:
        self.gdal_version: str = ""
        self._records: list[_EvidenceRecord] = []
        self._geometry_deltas: dict[tuple[str, str], float] = {}

    def record(
        self,
        test_name: str,
        protocol: str,
        category: str,
        status: str,
        detail: str = "",
    ) -> None:
        self._records.append(
            _EvidenceRecord(
                test_name=test_name,
                protocol=protocol,
                category=category,
                status=status,
                detail=detail,
            )
        )

    def record_geometry_delta(self, test_name: str, protocol: str, delta: float) -> None:
        self._geometry_deltas[(test_name, protocol)] = delta

    def write_report(self, path: Path) -> None:
        protocols: dict[str, dict[str, str]] = {}
        for rec in self._records:
            bucket = protocols.setdefault(rec.protocol, {})
            existing = bucket.get(rec.category, "pass")
            if rec.status == "fail" or existing == "fail":
                bucket[rec.category] = "fail"
            elif rec.status == "skip" or existing == "skip":
                bucket[rec.category] = "skip"
            else:
                bucket[rec.category] = "pass"

        report = {
            "gdal_version": self.gdal_version,
            "timestamp": datetime.datetime.now(datetime.timezone.utc).isoformat(),
            "protocols": protocols,
            "details": [
                {
                    "test": r.test_name,
                    "protocol": r.protocol,
                    "category": r.category,
                    "status": r.status,
                    "detail": r.detail,
                    "measured_delta": self._geometry_deltas.get((r.test_name, r.protocol)) if r.category == "geometry" else None,
                }
                for r in self._records
            ],
        }
        path.write_text(json.dumps(report, indent=2))

    @property
    def has_records(self) -> bool:
        return len(self._records) > 0


# Singleton shared across the session
_evidence = EvidenceCollector()


# ============================================================================
# Helper to capture GDAL version
# ============================================================================


def _get_gdal_version() -> str | None:
    try:
        result = subprocess.run(
            ["ogrinfo", "--version"],
            capture_output=True,
            text=True,
            timeout=10,
        )
        if result.returncode == 0:
            return result.stdout.strip()
    except (FileNotFoundError, subprocess.TimeoutExpired):
        pass  # ogrinfo missing or unresponsive; treat as "version unknown"
    return None


# ============================================================================
# Fixtures
# ============================================================================


@pytest.fixture(scope="session", autouse=True)
def gdal_available():
    """Skip the entire gdal_ogr module when gdal-bin is not installed."""
    if shutil.which("ogrinfo") is None:
        pytest.skip(
            "GDAL tools not found \u2014 install gdal-bin to run "
            "GDAL/OGR interoperability tests."
        )
    version = _get_gdal_version()
    if version:
        _evidence.gdal_version = version


@pytest.fixture(scope="session")
def gdal_version() -> str:
    """Return the GDAL version string."""
    return _get_gdal_version() or "unknown"


@pytest.fixture(scope="session")
def base_url(request: pytest.FixtureRequest) -> str:
    """Resolve the Honua base URL.

    When ``HONUA_BASE_URL`` is set (e.g. by the docker/client-compat GDAL
    lane against the Compose ``honua`` service) the suite targets that URL
    directly and never instantiates the shared ``honua_server`` /
    ``postgis`` / ``worker_schema`` chain — those would try to start a
    local ``dotnet run`` server inside the read-only GDAL image. When the
    env var is absent (local development), fall back to the inherited
    server fixture so the in-process behaviour is unchanged.
    """
    override = os.getenv("HONUA_BASE_URL")
    if override:
        return override.rstrip("/")
    server = request.getfixturevalue("honua_server")
    return server.base_url


def _worker_id() -> str:
    return os.environ.get("PYTEST_XDIST_WORKER", "gw0")


def _worker_index() -> int:
    wid = _worker_id()
    if wid.startswith("gw") and wid[2:].isdigit():
        return int(wid[2:])
    return 0


@pytest.fixture
def test_service_id() -> str:
    """Service ID for GDAL OAPIF/WFS targets.

    External (Docker harness) mode reads ``HONUA_GDAL_SERVICE_ID``
    (the seeded ``test_service`` from ``client-compat-v1.sql``); local
    development falls back to the per-worker service name used by the
    shared test fixtures.
    """
    override = os.getenv("HONUA_GDAL_SERVICE_ID")
    if override:
        return override
    return f"test_service_{_worker_id()}"


@pytest.fixture
def test_collection_id() -> str:
    """Collection ID for GDAL OAPIF queries.

    External mode reads ``HONUA_GDAL_COLLECTION_ID`` (``"0"`` for the
    seeded layer); local development falls back to the per-worker layer
    ID used by the shared OGC fixtures.
    """
    override = os.getenv("HONUA_GDAL_COLLECTION_ID")
    if override:
        return override
    return str(1000 + _worker_index())


@pytest.fixture(autouse=True)
def reset_worker_state() -> None:
    """Shadow the shared autouse reset.

    The shared ``reset_worker_state`` resets per-worker schema data
    between tests, which transitively requires the ``postgis`` and
    ``worker_schema`` fixtures. The GDAL suite is read-only against
    seeded data, so it does not need that chain — and in external
    (Docker harness) mode the dependencies cannot start at all.
    """


@pytest.fixture(scope="session")
def oapif_dsn(base_url: str) -> str:
    """GDAL OAPIF driver connection string."""
    return f"OAPIF:{base_url}/ogc/features"


@pytest.fixture(scope="session")
def wfs_dsn(base_url: str) -> str:
    """GDAL WFS driver connection string."""
    return f"WFS:{base_url}/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetCapabilities"


@pytest.fixture
def ogr_run() -> Callable[..., OgrResult]:
    """Return a helper that runs an OGR CLI command with timeout."""

    def _run(args: list[str], timeout: float = 30.0) -> OgrResult:
        result = subprocess.run(
            args,
            capture_output=True,
            text=True,
            timeout=timeout,
        )
        return OgrResult(
            command=args,
            returncode=result.returncode,
            stdout=result.stdout,
            stderr=result.stderr,
        )

    return _run


@pytest.fixture(scope="session")
def evidence_collector() -> EvidenceCollector:
    """Session-scoped evidence collector for JSON report."""
    return _evidence


@pytest.fixture(scope="session", autouse=True)
def _write_evidence_report():
    """Write the evidence JSON report at session teardown.

    ``HONUA_GDAL_RESULTS_PATH`` overrides the destination — the
    docker/client-compat GDAL lane points it at ``/output`` because
    ``tests/python`` is bind-mounted read-only inside the container.
    """
    yield
    if not _evidence.has_records:
        return
    worker_id = os.environ.get("PYTEST_XDIST_WORKER")
    suffix = "" if not worker_id or worker_id == "master" else f"-{worker_id}"
    override = os.environ.get("HONUA_GDAL_RESULTS_PATH")
    if override:
        report_path = Path(override)
        if suffix:
            report_path = report_path.with_name(
                f"{report_path.stem}{suffix}{report_path.suffix}"
            )
    else:
        report_path = Path(__file__).parent.parent / f"gdal-ogr-results{suffix}.json"
    report_path.parent.mkdir(parents=True, exist_ok=True)
    _evidence.write_report(report_path)


GDAL_TESTS_DIR = Path(__file__).resolve().parent
CLIENT_SEED_FIXTURES = {"geoservices_service"}


def needs_client_seed(item: pytest.Item) -> bool:
    return item.get_closest_marker("client_seed") is not None or bool(CLIENT_SEED_FIXTURES & set(item.fixturenames))


def pytest_collection_modifyitems(config: pytest.Config, items: list[pytest.Item]) -> None:
    if os.getenv("HONUA_BASE_URL"):
        return
    deselected = [item for item in items if GDAL_TESTS_DIR in item.path.parents and needs_client_seed(item)]
    if deselected:
        config.hook.pytest_deselected(items=deselected)
        items[:] = [item for item in items if item not in deselected]


# ============================================================================
# Hook: record failures and skips in the evidence collector
# ============================================================================


@pytest.hookimpl(hookwrapper=True)
def pytest_runtest_makereport(item: pytest.Item, call):
    """Automatically record test failures and skips in the evidence report.

    Inline ``evidence_collector.record(..., "pass")`` calls in individual
    tests handle the happy path.  This hook fills the gap so that failures
    and skips are never silently omitted from the JSON report.
    """
    outcome = yield
    report: TestReport = outcome.get_result()

    # A fixture that cannot reach the server fails in setup; that is a failed case, not a skip.
    if report.when in ("setup", "call") and report.failed:
        protocol, category = _derive_protocol_category(item)
        _evidence.record(
            item.name, protocol, category, "fail",
            detail=(report.longreprtext or "")[:500],
        )
    elif report.skipped:
        protocol, category = _derive_protocol_category(item)
        _evidence.record(
            item.name, protocol, category, "skip",
            detail=str(report.longrepr) if report.longrepr else "",
        )


def _derive_protocol_category(item: pytest.Item) -> tuple[str, str]:
    """Derive (protocol, category) from an explicit marker or module filename.

    Prefers ``@pytest.mark.gdal_evidence(protocol, category)`` when present so
    multi-protocol modules route failures and skips into the right envelope.
    Falls back to the module naming convention ``test_{protocol}_{category}.py``
    (e.g. ``test_oapif_discovery.py`` → ``("oapif", "discovery")``).
    """
    marker = item.get_closest_marker("gdal_evidence")
    if marker and len(marker.args) >= 2:
        return str(marker.args[0]), str(marker.args[1])
    stem = Path(item.fspath).stem  # "test_oapif_discovery"
    name = stem[5:] if stem.startswith("test_") else stem  # "oapif_discovery"
    tokens = name.split("_", 1)
    protocol = tokens[0] if tokens else "unknown"
    category = tokens[1] if len(tokens) > 1 else "general"
    return protocol, category


# ============================================================================
# Shared WFS helpers
# ============================================================================


def extract_first_layer_name(ogrinfo_output: str) -> str:
    """Extract the first layer name from ogrinfo listing output.

    ogrinfo output format::

        1: layer_name (Point)
        2: another_layer (Polygon)

    GDAL's WFS driver may also include the layer title before the
    geometry suffix, for example::

        1: honua:test_layer (title: Test Layer) (Point)
    """
    for line in ogrinfo_output.splitlines():
        line = line.strip()
        if line and line[0].isdigit() and ":" in line:
            after_colon = line.split(":", 1)[1].strip()
            if " (title:" in after_colon:
                after_colon = after_colon.split(" (title:", 1)[0].strip()
            elif after_colon.endswith(")") and " (" in after_colon:
                after_colon = after_colon.rsplit(" (", 1)[0].strip()

            return after_colon
    pytest.fail(f"Could not extract layer name from ogrinfo output:\n{ogrinfo_output}")
    raise AssertionError("unreachable")  # pytest.fail() always raises; satisfies -> str


@pytest.fixture(scope="session")
def wfs_layer_name(wfs_dsn: str) -> str:
    """Discover and cache the first WFS layer name (session-scoped)."""
    result = subprocess.run(
        ["ogrinfo", wfs_dsn],
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert result.returncode == 0, (
        f"WFS layer discovery failed:\n{result.stderr}"
    )
    return extract_first_layer_name(result.stdout)


# ============================================================================
# GeoServices REST (FeatureServer / MapServer) fixtures
# ============================================================================


@pytest.fixture(scope="session")
def geoservices_service() -> str:
    """Seeded GeoServices service for the FeatureServer and MapServer cases.

    The docker/client-compat lane sets ``HONUA_GDAL_GEOSERVICES_SERVICE`` to the
    ``browser_compat`` seed (tests/seed/browser-compat.yaml).
    """
    service = os.getenv("HONUA_GDAL_GEOSERVICES_SERVICE")
    if not service:
        pytest.fail("HONUA_GDAL_GEOSERVICES_SERVICE is not set; the client compatibility seed is missing")
    return service


@pytest.fixture(scope="session")
def featureserver_layer_url(base_url: str, geoservices_service: str) -> str:
    """The seeded point layer (three features) as a FeatureServer layer URL."""
    layer = os.getenv("HONUA_GDAL_GEOSERVICES_LAYER", "2000")
    return f"{base_url}/rest/services/{geoservices_service}/FeatureServer/{layer}"


@pytest.fixture(scope="session")
def mapserver_url(base_url: str, geoservices_service: str) -> str:
    """The seeded service as a MapServer URL for GDAL's AGS minidriver."""
    return f"{base_url}/rest/services/{geoservices_service}/MapServer"


def esrijson_dsn(layer_url: str, **params: str) -> str:
    """An ESRIJSON driver DSN for a FeatureServer layer query.

    The ESRIJSON driver is GDAL's ArcGIS FeatureServer client: it reads the
    query response and pages with resultOffset while the server reports
    exceededTransferLimit.
    """
    query = {"where": "1=1", "outFields": "*", "f": "json", **params}
    return f"ESRIJSON:{layer_url}/query?{urllib.parse.urlencode(query)}"


@pytest.fixture
def mapserver_export(mapserver_url: str, ogr_run, tmp_path: Path) -> Callable[[tuple[float, float, float, float]], dict]:
    """Fetch a MapServer export window through GDAL's AGS minidriver; returns gdalinfo statistics."""
    from .geoservices_helpers import ags_service_xml, export_image

    def _export(window: tuple[float, float, float, float]) -> dict:
        target = tmp_path / f"export-{abs(hash(window))}.png"
        return export_image(ogr_run, ags_service_xml(mapserver_url, window), target)

    return _export
