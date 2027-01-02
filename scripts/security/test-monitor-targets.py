#!/usr/bin/env python3
"""Unit tests for SBOM CVE monitor targets, retained-module VEX guards, and release-cut workflows."""

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[2]


def _load(name: str, rel_path: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / rel_path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


mt = _load("monitor_targets", "scripts/security/monitor_targets.py")
rm = _load("retained_modules", "scripts/security/retained_modules.py")
ri = _load("release_images_mt", "scripts/security/release_images.py")

ARM_DIGEST = "sha256:" + "a" * 64
AMD_DIGEST = "sha256:" + "b" * 64
IDX_DIGEST = "sha256:" + "c" * 64
ARM_IMAGE = f"ghcr.io/honua-io/honua-server@{ARM_DIGEST}"
AMD_IMAGE = f"ghcr.io/honua-io/honua-server@{AMD_DIGEST}"
IDX_IMAGE = f"ghcr.io/honua-io/honua-server@{IDX_DIGEST}"
REV = "d" * 40


def _entry(release: str, image: str, platform: str) -> dict[str, str]:
    return {
        "release": release,
        "image": image,
        "platform": platform,
        "sourceRevision": REV,
        "registeredAt": "2026-12-01",
    }


def _inventory(*entries: dict[str, str]) -> dict[str, object]:
    return {"schemaVersion": 1, "unsupportedReleases": ["2026.1-rc.1"], "images": list(entries)}


def _vuln(cve: str, severity: str, spec: dict[str, str]) -> dict[str, object]:
    return {
        "VulnerabilityID": cve,
        "Severity": severity,
        "PkgName": spec["pkg"],
        "InstalledVersion": "1.0.0",
        "FixedVersion": spec["fixed"],
        "PkgIdentifier": {"PURL": spec["purl"]},
    }


def _vex_stmt(cve: str, purl: str) -> dict[str, object]:
    return {
        "vulnerability": {"name": cve},
        "status": "not_affected",
        "products": [{"@id": purl}],
    }


class RetainedModuleGuardTests(unittest.TestCase):
    def test_props_retains_ai_and_geoprocessing(self) -> None:
        retained = rm.load_retained_modules()
        self.assertIn("honua.ai", retained)
        self.assertIn("honua.geoprocessing", retained)

    def test_matches_purls_and_package_names_for_retained_modules(self) -> None:
        retained = rm.load_retained_modules()
        self.assertEqual("honua.ai", rm.find_retained_module("pkg:nuget/Honua.Ai@1.0.0", retained))
        self.assertEqual("honua.geoprocessing", rm.find_retained_module("pkg:nuget/Honua.Geoprocessing.Core@1.0.0", retained))
        self.assertEqual("honua.ai", rm.find_retained_module("Honua.Ai", retained))
        self.assertIsNone(rm.find_retained_module("pkg:deb/ubuntu/libicu74@74.2-1ubuntu3.1", retained))

    def test_check_fixable_refuses_to_suppress_retained_modules(self) -> None:
        retained = rm.load_retained_modules()
        trivy_doc = {"Results": [{"Vulnerabilities": [
            _vuln("CVE-2026-90001", "HIGH", {"pkg": "Honua.Ai", "fixed": "1.0.1", "purl": "pkg:nuget/Honua.Ai@1.0.0"}),
            _vuln("CVE-2026-90002", "CRITICAL", {"pkg": "libicu74", "fixed": "74.2-1ubuntu3.2", "purl": "pkg:deb/ubuntu/libicu74@74.2-1ubuntu3.1"}),
            _vuln("CVE-2026-90003", "HIGH", {"pkg": "Honua.Geoprocessing", "fixed": "", "purl": "pkg:nuget/Honua.Geoprocessing@1.0.0"}),
        ]}]}
        vex_doc = {"statements": [
            _vex_stmt("CVE-2026-90001", "pkg:nuget/Honua.Ai@1.0.0"),
            _vex_stmt("CVE-2026-90002", "pkg:deb/ubuntu/libicu74@74.2-1ubuntu3.1"),
        ]}
        findings = mt.find_fixable_actionable(trivy_doc, vex_doc, retained)
        self.assertEqual(["CVE-2026-90001"], [f["VulnerabilityID"] for f in findings])

    def test_check_fixable_cli_emits_counts_only_without_advisory_detail(self) -> None:
        trivy_doc = {"Results": [{"Vulnerabilities": [
            _vuln("CVE-2026-90001", "CRITICAL", {"pkg": "Honua.Ai", "fixed": "1.0.1", "purl": "pkg:nuget/Honua.Ai@1.0.0"}),
        ]}]}
        with tempfile.TemporaryDirectory() as tmp:
            trivy_path = Path(tmp) / "scan.trivy.json"
            vex_path = Path(tmp) / "missing.openvex.json"
            trivy_path.write_text(json.dumps(trivy_doc), encoding="utf-8")
            stdout, stderr = io.StringIO(), io.StringIO()
            with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                code = mt.main(["check-fixable", "--trivy", str(trivy_path), "--vex", str(vex_path), "--mode", "fail"])
        self.assertEqual(1, code)
        self.assertEqual({"fixableActionableCount": 1}, json.loads(stdout.getvalue()))
        combined = stdout.getvalue() + stderr.getvalue()
        for sensitive in ("CVE-2026-90001", "Honua.Ai", "1.0.0", "1.0.1"):
            self.assertNotIn(sensitive, combined)


class MonitorMatrixTests(unittest.TestCase):
    def test_scans_every_supported_inventory_entry(self) -> None:
        inv = _inventory(
            _entry("2026.1-rc.2", ARM_IMAGE, "linux/arm64"),
            _entry("2026.1-rc.3", AMD_IMAGE, "linux/amd64"),
        )
        matrix, count = mt.build_monitor_matrix(inv, {})
        self.assertEqual(2, count)
        self.assertEqual(["linux/arm64", "linux/amd64"], [item["platform"] for item in matrix["include"]])
        self.assertTrue(all(item["registered"] == "true" for item in matrix["include"]))

    def test_empty_inventory_scans_nothing(self) -> None:
        matrix, count = mt.build_monitor_matrix(_inventory(), {})
        self.assertEqual(0, count)
        self.assertEqual([], matrix["include"])

    def test_manual_override_uses_requested_image_and_defaults_to_arm64(self) -> None:
        matrix, count = mt.build_monitor_matrix(_inventory(), {"image": ARM_IMAGE, "release": "2026.1-rc.2"})
        self.assertEqual(1, count)
        entry = matrix["include"][0]
        self.assertEqual("linux/arm64", entry["platform"])
        self.assertEqual(ARM_IMAGE, entry["image"])
        self.assertEqual("2026.1-rc.2", entry["release"])

    def test_register_release_resolves_index_to_arm64_manifest(self) -> None:
        manifest = {
            "mediaType": "application/vnd.oci.image.index.v1+json",
            "manifests": [
                {"mediaType": "application/vnd.oci.image.manifest.v1+json", "digest": AMD_DIGEST,
                 "platform": {"os": "linux", "architecture": "amd64"}},
                {"mediaType": "application/vnd.oci.image.manifest.v1+json", "digest": ARM_DIGEST,
                 "platform": {"os": "linux", "architecture": "arm64"}},
            ],
        }
        inv = _inventory()
        request = {
            "release": "2026.1-rc.3",
            "image": IDX_IMAGE,
            "platform": "linux/arm64",
            "revision": REV,
            "registeredAt": "2026-12-01",
        }
        first = mt.register_release_manifest(inv, manifest, request)
        self.assertTrue(first["changed"])
        self.assertEqual(ARM_IMAGE, first["entry"]["image"])
        second = mt.register_release_manifest(inv, manifest, request)
        self.assertFalse(second["changed"])

    def test_cli_register_release_updates_inventory_file(self) -> None:
        manifest = {"schemaVersion": 2, "mediaType": "application/vnd.oci.image.manifest.v1+json"}
        with tempfile.TemporaryDirectory() as tmp:
            inv_path = Path(tmp) / "supported-images.json"
            man_path = Path(tmp) / "manifest.json"
            inv_path.write_text(json.dumps(_inventory()), encoding="utf-8")
            man_path.write_text(json.dumps(manifest), encoding="utf-8")
            code = mt.main([
                "register-release", "--file", str(inv_path), "--manifest-file", str(man_path),
                "--release", "2026.1-rc.3", "--image", ARM_IMAGE, "--platform", "linux/arm64",
                "--revision", REV, "--registered-at", "2026-12-01",
            ])
            self.assertEqual(0, code)
            updated = json.loads(inv_path.read_text(encoding="utf-8"))
            self.assertEqual(1, len(updated["images"]))
            self.assertEqual("linux/arm64", updated["images"][0]["platform"])


class WorkflowContractTests(unittest.TestCase):
    def test_committed_inventory_tracks_only_arm64_shipped_digests(self) -> None:
        inv = json.loads(ri.INVENTORY.read_text(encoding="utf-8"))
        entries = ri.validate_inventory(inv)
        self.assertTrue(all(e["platform"] == "linux/arm64" for e in entries))

    def test_sbom_monitor_uses_arm64_matrix_and_cyclonedx(self) -> None:
        wf = yaml.safe_load((ROOT / ".github/workflows/sbom-cve-monitor.yml").read_text(encoding="utf-8"))
        on_block = wf.get("on") or wf.get(True)
        self.assertEqual("linux/arm64", on_block["workflow_dispatch"]["inputs"]["platform"]["default"])
        scan_job = wf["jobs"]["scan-shipped-sbom"]
        self.assertIn("needs.prepare-targets.outputs.matrix", scan_job["strategy"]["matrix"])
        sbom_step = next(s for s in scan_job["steps"] if "anchore/sbom-action" in s.get("uses", ""))
        self.assertEqual("cyclonedx-json@1.5", sbom_step["with"]["format"])
        raw = (ROOT / ".github/workflows/sbom-cve-monitor.yml").read_text(encoding="utf-8")
        self.assertNotIn("--platform linux/amd64", raw)

    def test_sbom_monitor_reports_an_image_it_could_not_pull_as_not_scanned(self) -> None:
        wf = yaml.safe_load((ROOT / ".github/workflows/sbom-cve-monitor.yml").read_text(encoding="utf-8"))
        steps = {step["name"]: step for step in wf["jobs"]["scan-shipped-sbom"]["steps"]}
        convert = steps["Convert findings and dispatch advisories when configured"]
        self.assertEqual("steps.resolve.outputs.target_available == 'true'", convert.get("if"))
        report = steps["Report an image that was not scanned"]
        self.assertEqual("steps.resolve.outputs.target_available == 'false'", report["if"])
        with tempfile.TemporaryDirectory() as tmp:
            summary = Path(tmp) / "summary.md"
            env = {"PATH": os.environ["PATH"], "GITHUB_STEP_SUMMARY": str(summary),
                   "IMAGE_REF": "registry.example/server:gone", "TARGET_PLATFORM": "linux/arm64"}
            subprocess.run(["bash", "-e", "-c", report["run"]], env=env, check=True)
            self.assertIn("Nothing was scanned: `registry.example/server:gone` (linux/arm64) could not be pulled.",
                          summary.read_text(encoding="utf-8"))

    def test_release_workflows_default_to_arm64_inventory_registration(self) -> None:
        assets = yaml.safe_load((ROOT / ".github/workflows/release-security-assets.yml").read_text(encoding="utf-8"))
        on_block = assets.get("on") or assets.get(True)
        self.assertEqual("linux/arm64", on_block["workflow_dispatch"]["inputs"]["platform"]["default"])
        rc_tag = yaml.safe_load((ROOT / ".github/workflows/rc-channel-tag.yml").read_text(encoding="utf-8"))
        self.assertIn("prepare-supported-inventory", rc_tag["jobs"])
        self.assertEqual("linux/arm64", rc_tag["jobs"]["prepare-supported-inventory"]["env"]["PLATFORM"])


if __name__ == "__main__":
    unittest.main()
