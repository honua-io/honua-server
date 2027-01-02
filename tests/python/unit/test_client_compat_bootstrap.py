"""The fixture must migrate before seeding and seed before any client runs."""
from pathlib import Path, PurePosixPath
import re
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]


class ClientCompatBootstrapTests(unittest.TestCase):
    def test_dependency_graph_preserves_migration_and_seed_barriers(self):
        services = yaml.safe_load((ROOT / "docker/client-compat/compose.yml").read_text(encoding="utf-8"))["services"]
        self.assertNotIn("seed", services["honua"]["depends_on"])
        self.assertEqual(services["seed"]["depends_on"]["honua"]["condition"], "service_healthy")
        lanes = {"gdal", "pyqgis", "openlayers", "cesium", "geoservices-rest-stub", "geopandas",
                 "owslib", "duckdb", "r-sf", "pystac", "multidim-fixture"}
        for lane in lanes:
            with self.subTest(lane=lane):
                self.assertEqual(services[lane]["depends_on"]["seed"]["condition"], "service_healthy")
                self.assertEqual(services[lane]["depends_on"]["honua"]["condition"], "service_healthy")
        self.assertNotIn("HONUA_SKIP_MIGRATIONS", services["honua"]["environment"])
        # The shell-free image probes /healthz/ready through its compiled
        # helper; `--ready` selects that path (docker/runtime/health-probe.c).
        self.assertEqual(["CMD", "/app/honua-healthcheck", "--ready"],
                         services["honua"]["healthcheck"]["test"])

    def test_r_lane_mounts_include_driver_and_receipt_inputs(self):
        compose = ROOT / "docker/client-compat/compose.yml"
        lane = yaml.safe_load(compose.read_text(encoding="utf-8"))["services"]["r-sf"]
        mounts = {}
        for volume in lane["volumes"]:
            source, target, *_ = volume.split(":")
            mounts[PurePosixPath(target)] = (compose.parent / source).resolve()
        launcher = (ROOT / "docker/client-compat/r-sf/run.sh").read_text(encoding="utf-8")
        driver = re.search(r"^Rscript (\S+)", launcher, re.MULTILINE)
        self.assertIsNotNone(driver)
        suite_setting = re.search(r"^export HONUA_R_CERT_DIR=(\S+)", launcher, re.MULTILINE)
        self.assertIsNotNone(suite_setting)
        suite_directory = PurePosixPath(suite_setting.group(1))
        required = [driver.group(1), suite_directory / "cert_envelope.R",
                    suite_directory / "canonical_fixture.R",
                    "/workspace/tests/seed/client-compat-v1.sql",
                    "/workspace/tests/config/client-compat-server-v1.json"]
        for target in map(PurePosixPath, required):
            with self.subTest(target=str(target)):
                providers = [mount for mount in mounts if target.is_relative_to(mount)]
                self.assertTrue(providers, f"No bind mount provides {target}")
                mount = max(providers, key=lambda path: len(path.parts))
                self.assertTrue((mounts[mount] / target.relative_to(mount)).is_file())

    def test_auth_fixture_does_not_overwrite_transaction_scratch_layers(self):
        auth = (ROOT / "tests/seed/client-compat-auth-wave1.yaml").read_text(encoding="utf-8")
        self.assertNotRegex(auth, r"\b10\b")
        services = yaml.safe_load((ROOT / "docker/client-compat/compose.yml").read_text(encoding="utf-8"))["services"]
        for lane in ("geopandas", "owslib"):
            self.assertEqual(services[lane]["environment"]["HONUA_CERT_VECTOR_COLLECTION_ID"], "2011")
        base = (ROOT / "tests/seed/client-compat-v1.sql").read_text(encoding="utf-8")
        self.assertIn("(10, 'WFS-T Insert Scratch'", base)

    def test_producer_failure_is_red_after_evidence_upload(self):
        lanes = (ROOT / ".github/workflows/client-lanes.yml").read_text(encoding="utf-8")
        run = lanes.index("- name: Run the lanes against the built image")
        upload = lanes.index("- name: Upload lane evidence")
        verdict = lanes.index("  verdict:")
        self.assertLess(run, upload)
        self.assertNotIn("continue-on-error", lanes[run:upload])
        self.assertIn("if: always()", lanes[upload:verdict])
        self.assertIn("--strict", lanes)
        runner = (ROOT / "scripts/client-compat/run-lanes.sh").read_text(encoding="utf-8")
        self.assertNotIn("logs --no-color --tail=", runner)
        nightly = (ROOT / ".github/workflows/client-interop-nightly.yml").read_text(encoding="utf-8")
        self.assertIn("uses: ./.github/workflows/client-lanes.yml", nightly)
        multidim = (ROOT / ".github/workflows/multidim-raster-fixture.yml").read_text(encoding="utf-8")
        self.assertNotIn("logs --no-color --tail=", multidim)


if __name__ == "__main__":
    unittest.main()


def test_geoservices_stub_envelopes_are_neutral_and_never_claim_desktop_rendering(tmp_path, monkeypatch):
    import importlib.util
    import json
    import sys
    import types

    monkeypatch.setitem(sys.modules, "httpx", types.ModuleType("httpx"))
    monkeypatch.setenv("HONUA_BASE_URL", "http://localhost")
    monkeypatch.setenv("GEOSERVICES_STUB_SERVICE_NAME", "fixture")
    monkeypatch.setenv("GEOSERVICES_STUB_LAYER_ID", "0")
    monkeypatch.setenv("GEOSERVICES_STUB_OUTPUT_DIR", str(tmp_path))
    root = Path(__file__).resolve().parents[3]
    stub_dir = root / "docker/client-compat/geoservices-rest-stub"
    monkeypatch.syspath_prepend(str(stub_dir))
    spec = importlib.util.spec_from_file_location("geoservices_stub_test", stub_dir / "stub_runner.py")
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    finalized = module._finalize({key: module._new_result(key, "pass") for key in module.DESKTOP_ONLY})
    results = [finalized[key] for key in module.CORE_IDS]
    for protocol in ("featureserver", "mapserver"):
        envelope = json.loads(module._write_envelope(protocol, results, "test").read_text())
        assert envelope["client_lane"] == "geoservices-rest-stub"
        assert envelope["client_version"] == "stub-1.0"
        assert all(r["status"] == "skip" for r in envelope["results"] if r["test_case_id"] in module.DESKTOP_ONLY)
    portal_results = {key: module._new_result(key, "skip") for key in module.PORTAL_IDS}
    portal = json.loads(module._write_portal_envelope(portal_results, "test").read_text())
    assert portal["client_lane"] == "geoservices-rest-stub" and portal["protocol"] == "portal"


def test_retired_stub_environment_fails_closed(monkeypatch):
    import importlib.util
    import sys
    import types
    import pytest

    monkeypatch.setitem(sys.modules, "httpx", types.ModuleType("httpx"))
    monkeypatch.setenv("ARC" + "GIS_STUB_TIMEOUT", "1")
    stub_dir = ROOT / "docker/client-compat/geoservices-rest-stub"
    monkeypatch.syspath_prepend(str(stub_dir))
    spec = importlib.util.spec_from_file_location("retired_stub_test", stub_dir / "stub_runner.py")
    assert spec and spec.loader
    with pytest.raises(SystemExit, match="Retired stub environment settings"):
        spec.loader.exec_module(importlib.util.module_from_spec(spec))


def test_baseline_refresh_uses_supported_compose_run_flags():
    script = (ROOT / "scripts/client-compat/refresh-baselines.sh").read_text()
    assert "build seed honua" in script
    assert "run --rm" in script
    assert "run --no-build" not in script


def _stage_refresh_stubs(tmp_path):
    fake_bin = tmp_path / "bin"
    fake_bin.mkdir()
    invoked = tmp_path / "docker.args"
    fake_git = fake_bin / "git"
    fake_git.write_text("#!/bin/sh\nprintf '%040d\\n' 0\n", encoding="utf-8")
    fake_git.chmod(0o755)
    fake_docker = fake_bin / "docker"
    fake_docker.write_text(
        f"#!/bin/sh\nprintf '%s\\n' \"$*\" >> {invoked}\nexit 0\n",
        encoding="utf-8",
    )
    fake_docker.chmod(0o755)
    return fake_bin, invoked


def _stage_refresh_repo(tmp_path):
    stage_root = tmp_path / "repo"
    script = stage_root / "scripts/client-compat/refresh-baselines.sh"
    script.parent.mkdir(parents=True)
    script.write_text((ROOT / "scripts/client-compat/refresh-baselines.sh").read_text(encoding="utf-8"), encoding="utf-8")
    (stage_root / "scripts/client-compat/client_lanes.py").write_text(
        (ROOT / "scripts/client-compat/client_lanes.py").read_text(encoding="utf-8"), encoding="utf-8"
    )
    manifest = stage_root / "docker/client-compat/lanes.json"
    manifest.parent.mkdir(parents=True)
    manifest.write_text((ROOT / "docker/client-compat/lanes.json").read_text(encoding="utf-8"), encoding="utf-8")
    return script


def test_baseline_refresh_lanes_match_matrix_manifest(tmp_path):
    import json
    import os
    import subprocess

    manifest_lanes = sorted(
        json.loads((ROOT / "docker/client-compat/lanes.json").read_text(encoding="utf-8"))["lanes"]
    )
    assert "leaflet-gsr" in manifest_lanes

    script = _stage_refresh_repo(tmp_path)
    fake_bin, invoked = _stage_refresh_stubs(tmp_path)
    env = {**os.environ, "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}"}

    all_run = subprocess.run(["bash", str(script)], env=env, capture_output=True, text=True, timeout=30)
    assert all_run.returncode == 0, all_run.stderr
    built_lanes = [
        line.split()[line.split().index("--profile") + 1]
        for line in invoked.read_text(encoding="utf-8").splitlines()
        if "build seed honua" in line
    ]
    assert sorted(built_lanes) == manifest_lanes

    leaflet_run = subprocess.run(
        ["bash", str(script), "leaflet-gsr"], env=env, capture_output=True, text=True, timeout=30
    )
    assert leaflet_run.returncode == 0, leaflet_run.stderr

    unknown_run = subprocess.run(
        ["bash", str(script), "no-such-lane"], env=env, capture_output=True, text=True, timeout=30
    )
    assert unknown_run.returncode == 2
    assert "Unknown lane" in unknown_run.stderr
