import importlib.util
import json
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "scripts/client-compat/stage-artifacts.sh"


def run_staging(artifacts: Path, output: Path, selection: str = "") -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        ["bash", str(SCRIPT), str(artifacts), str(output), selection],
        check=False,
        capture_output=True,
        text=True,
    )


class ClientInteropArtifactStagingTests(unittest.TestCase):
    def test_stub_requires_all_additional_surface_receipts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            lane = "geoservices-rest-stub"
            source = root / "artifacts" / f"run-evidence-client-compat-{lane}"
            source.mkdir(parents=True)
            protocols = (
                "featureserver", "mapserver", "portal", "geocode-server", "geometry-service",
                "image-server", "geoservices-root", "vector-tile-server", "i3s",
            )
            for protocol in protocols:
                receipt = source / f"{protocol}.cert.json"
                receipt.write_text(json.dumps({"client_lane": lane, "protocol": protocol}))

            output = root / "output"
            staged = run_staging(source.parent, output, lane)
            self.assertEqual(0, staged.returncode, staged.stderr)
            self.assertEqual(len(protocols), len(list((output / lane).glob("*.cert.json"))))

            (source / "i3s.cert.json").unlink()
            missing = run_staging(source.parent, output, lane)
            self.assertNotEqual(0, missing.returncode)
            self.assertIn("Missing geoservices-rest-stub receipts: i3s", missing.stderr)

    def test_baseline_refresh_preserves_smoke_receipts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            script = root / "scripts/client-compat/refresh-baselines.sh"
            script.parent.mkdir(parents=True)
            script.write_text((ROOT / "scripts/client-compat/refresh-baselines.sh").read_text())
            lanes_helper = root / "scripts/client-compat/client_lanes.py"
            lanes_helper.write_text((ROOT / "scripts/client-compat/client_lanes.py").read_text())
            manifest = root / "docker/client-compat/lanes.json"
            manifest.parent.mkdir(parents=True)
            manifest.write_text((ROOT / "docker/client-compat/lanes.json").read_text())
            receipt = root / "artifacts/client-compat/smoke/receipt.cert.json"
            receipt.parent.mkdir(parents=True)
            receipt.write_text('{"smoke":"preserved"}')
            tools = root / "tools"
            tools.mkdir()
            for name, source in {"git": "printf '%040d\\n' 0", "docker": "exit 0"}.items():
                executable = tools / name
                executable.write_text("#!/bin/sh\n" + source + "\n")
                executable.chmod(0o755)

            result = subprocess.run(
                ["bash", str(script), "gdal"], env=os.environ | {"PATH": str(tools) + os.pathsep + os.environ["PATH"]},
                capture_output=True, text=True,
            )

            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue(receipt.exists(), "refresh must preserve independent smoke receipts")
            self.assertEqual('{"smoke":"preserved"}', receipt.read_text())

    def test_default_comparator_does_not_read_smoke_receipts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            passing = {"client_lane": "cli", "protocol": "wfs", "results": [{"test_case_id": "query", "status": "pass"}]}
            for path, envelope in (
                ("tests/baselines/client-compat/gdal/receipt.cert.json", passing),
                ("tests/baselines/client-compat/expected-pairs.json", {"expected_pairs": [{"client_lane": "cli", "protocol": "wfs"}]}),
                ("artifacts/client-interop/gdal/receipt.cert.json", passing),
                ("artifacts/client-compat/smoke/receipt.cert.json", passing | {"results": [{"test_case_id": "query", "status": "fail"}]}),
            ):
                receipt = root / path
                receipt.parent.mkdir(parents=True, exist_ok=True)
                receipt.write_text(json.dumps(envelope))

            result = subprocess.run(
                ["python3", str(ROOT / "scripts/client-compat/diff-baselines.py"), "--strict"],
                cwd=root, capture_output=True, text=True,
            )

            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue((root / "artifacts/client-interop/gap-report.md").is_file())

    def test_compose_readiness_probe_uses_get_not_head(self) -> None:
        compose = (ROOT / "docker/client-compat/compose.yml").read_text(
            encoding="utf-8"
        )

        honua = compose.split("\n  honua:\n", 1)[1].split("\n  gdal-worker:\n", 1)[0]
        healthcheck = honua.split("\n    healthcheck:\n", 1)[1]
        # The shell-free image has no /dev/tcp; its compiled probe must reach
        # the port Kestrel listens on in this fixture.
        self.assertIn('["CMD", "/app/honua-healthcheck", "--ready"]', healthcheck)
        self.assertIn("ASPNETCORE_URLS: http://+:5000", honua)
        self.assertIn('HONUA_HEALTH_PORT: "5000"', honua)

        probe = (ROOT / "docker/runtime/health-probe.c").read_text(encoding="utf-8")
        self.assertIn('"GET %s HTTP/1.1', probe)
        self.assertNotIn('"HEAD ', probe)
        self.assertIn("status == 200 ? 0 : 1", probe)
        self.assertIn('"/healthz/ready"', probe)

    def test_lanes_start_only_after_the_seed_has_finished(self) -> None:
        compose = (ROOT / "docker/client-compat/compose.yml").read_text(encoding="utf-8")
        seed = compose.split("\n  seed:\n", 1)[1].split("\n  honua:\n", 1)[0]
        self.assertIn('test: ["CMD", "test", "-f", "/tmp/seed-complete"]', seed)
        self.assertNotRegex(compose, r" seed:\n\s+condition: service_completed_successfully")
        lanes = json.loads((ROOT / "docker/client-compat/lanes.json").read_text(encoding="utf-8"))["lanes"]
        for lane in lanes:
            with self.subTest(lane=lane):
                block = re.split(r"\n  [\w-]+:\n", compose.split(f"\n  {lane}:\n", 1)[1], maxsplit=1)[0]
                self.assertRegex(block, r"seed:\n\s+condition: service_healthy")

        entrypoint = next(
            line for line in (ROOT / "docker/client-compat/seed/Dockerfile").read_text(encoding="utf-8").splitlines()
            if line.startswith("ENTRYPOINT")
        )
        self.assertLess(entrypoint.index("rm -f /tmp/seed-complete"), entrypoint.index("run-seed"))
        self.assertLess(entrypoint.index("geoservices-surfaces.sql"), entrypoint.index("touch /tmp/seed-complete"))

    def test_stages_envelopes_from_isolated_v4_artifact_directories(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            tmp_path = Path(directory)
            artifact = tmp_path / "artifacts" / (
                "honua-server-real-client-interop-matrix-(nightly)-123-"
                "evidence-client-compat-gdal"
            )
            artifact.mkdir(parents=True)
            (artifact / "observation.cert.json").write_text("{}", encoding="utf-8")

            output = tmp_path / "output"
            result = run_staging(tmp_path / "artifacts", output)

            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue((output / "gdal" / "observation.cert.json").is_file())

    def test_fails_loudly_when_downloaded_lane_artifacts_have_zero_envelopes(
        self,
    ) -> None:
        with tempfile.TemporaryDirectory() as directory:
            tmp_path = Path(directory)
            artifact = tmp_path / "artifacts" / (
                "honua-server-real-client-interop-matrix-(nightly)-123-"
                "evidence-client-compat-gdal"
            )
            artifact.mkdir(parents=True)
            (artifact / "lane.log").write_text(
                "failed before evidence", encoding="utf-8"
            )

            result = run_staging(tmp_path / "artifacts", tmp_path / "output")

            self.assertNotEqual(0, result.returncode)
            self.assertIn("staged zero .cert.json envelopes", result.stderr)


class SingleArtifactLayoutTests(unittest.TestCase):
    def test_flat_download_uses_declared_lane_and_keeps_bytes(self) -> None:
        for lane, client in (("owslib", "py-owslib"), ("gdal", "cli"), ("r-sf", "r-sf")):
            with self.subTest(lane=lane), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                artifacts = root / "artifacts"
                artifacts.mkdir()
                payload = json.dumps({"client_lane": client, "server_commit": "a" * 40}) + "\n"
                (artifacts / "receipt.cert.json").write_text(payload)
                (artifacts / "lane.log").write_text("real lane diagnostic")
                result = run_staging(artifacts, root / "output", lane)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(payload, (root / "output" / lane / "receipt.cert.json").read_text())
                self.assertEqual("real lane diagnostic", (root / "output" / lane / "lane.log").read_text())

    def test_flat_download_rejects_undeclared_ambiguous_and_unsafe_selection(self) -> None:
        for selection in ("", "owslib,gdal", "owslib,owslib", "unknown", "../owslib"):
            with self.subTest(selection=selection), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                artifacts = root / "artifacts"
                artifacts.mkdir()
                (artifacts / "receipt.cert.json").write_text('{"client_lane":"py-owslib"}')
                result = run_staging(artifacts, root / "output", selection)
                self.assertNotEqual(0, result.returncode)
                self.assertFalse((root / "output").exists())

    def test_flat_download_rejects_wrong_or_missing_client_identity_and_malformed_json(self) -> None:
        for payload in ('{"client_lane":"cli"}', '{}', '[]', '{not-json'):
            with self.subTest(payload=payload), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                artifacts = root / "artifacts"
                artifacts.mkdir()
                (artifacts / "receipt.cert.json").write_text(payload)
                result = run_staging(artifacts, root / "output", "owslib")
                self.assertNotEqual(0, result.returncode)
                self.assertFalse((root / "output").exists())

    def test_missing_and_empty_downloads_fail(self) -> None:
        for kind in ("missing", "empty", "logs-only"):
            with self.subTest(kind=kind), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                artifacts = root / "artifacts"
                if kind != "missing":
                    artifacts.mkdir()
                if kind == "logs-only":
                    (artifacts / "lane.log").write_text("no receipts")
                result = run_staging(artifacts, root / "output", "owslib")
                self.assertNotEqual(0, result.returncode)

    def test_named_multi_lane_downloads_keep_separate_destinations(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for lane in ("owslib", "gdal"):
                artifact = root / "artifacts" / ("run-evidence-client-compat-" + lane)
                artifact.mkdir(parents=True)
                (artifact / "receipt.cert.json").write_text(lane)
            result = run_staging(root / "artifacts", root / "output", "gdal,owslib")
            self.assertEqual(0, result.returncode, result.stderr)
            for lane in ("owslib", "gdal"):
                self.assertEqual(lane, (root / "output" / lane / "receipt.cert.json").read_text())

    def test_named_download_rejects_missing_extra_duplicate_and_unknown_lanes(self) -> None:
        for names, selection in (
            (["a-evidence-client-compat-gdal"], "gdal,owslib"),
            (["a-evidence-client-compat-gdal"], "owslib"),
            (["a-evidence-client-compat-gdal", "b-evidence-client-compat-gdal"], "gdal"),
            (["a-evidence-client-compat-unknown"], ""),
        ):
            with self.subTest(names=names), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                for name in names:
                    artifact = root / "artifacts" / name
                    artifact.mkdir(parents=True)
                    (artifact / "receipt.cert.json").write_text("{}")
                result = run_staging(root / "artifacts", root / "output", selection)
                self.assertNotEqual(0, result.returncode)
                self.assertFalse((root / "output").exists())

    def test_mixed_download_layout_cannot_hide_receipts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            artifact = root / "artifacts" / "run-evidence-client-compat-owslib"
            artifact.mkdir(parents=True)
            (artifact / "receipt.cert.json").write_text("{}")
            (root / "artifacts" / "other.cert.json").write_text('{"client_lane":"py-owslib"}')
            result = run_staging(root / "artifacts", root / "output", "owslib")
            self.assertNotEqual(0, result.returncode)
            self.assertIn("Mixed", result.stderr)

    def test_symlink_cannot_copy_outside_artifact(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            artifacts = root / "artifacts"
            artifacts.mkdir()
            (root / "outside.cert.json").write_text('{"client_lane":"py-owslib"}')
            (artifacts / "receipt.cert.json").symlink_to(root / "outside.cert.json")
            result = run_staging(artifacts, root / "output", "owslib")
            self.assertNotEqual(0, result.returncode)
            self.assertFalse((root / "output").exists())

    def test_flat_staging_does_not_bypass_exact_source_validator(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            artifacts = root / "artifacts"
            artifacts.mkdir()
            (artifacts / "receipt.cert.json").write_text(json.dumps({"client_lane": "py-owslib", "server_commit": "b" * 40}))
            result = run_staging(artifacts, root / "output", "owslib")
            self.assertEqual(0, result.returncode, result.stderr)
            validator = ROOT / "scripts/client-compat/validate-envelope-source.py"
            check = subprocess.run(["python3", str(validator), str(root / "output"), "a" * 40], capture_output=True, text=True, check=False)
            self.assertNotEqual(0, check.returncode)
            self.assertIn("does not match", check.stderr)

    def test_staging_and_workflows_take_lanes_from_the_manifest(self) -> None:
        spec = importlib.util.spec_from_file_location("staging", SCRIPT.with_suffix(".py"))
        assert spec and spec.loader
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        manifest = json.loads((ROOT / "docker/client-compat/lanes.json").read_text())["lanes"]
        self.assertEqual({lane: entry["client_lane"] for lane, entry in manifest.items()}, module.LANES)
        nightly = (ROOT / ".github/workflows/client-interop-nightly.yml").read_text()
        self.assertIn("python3 scripts/client-compat/client_lanes.py matrix", nightly)
        self.assertIn("uses: ./.github/workflows/client-lanes.yml", nightly)
        lanes = (ROOT / ".github/workflows/client-lanes.yml").read_text()
        self.assertIn('LANES: ${{ join(fromJSON(inputs.lanes), \',\') }}', lanes)
        self.assertIn('artifacts/client-interop "$LANES"', lanes)
        self.assertIsNone(re.search(r'\[[\w-]+\]="[\w-]+"', nightly + lanes))

if __name__ == "__main__":
    unittest.main()
