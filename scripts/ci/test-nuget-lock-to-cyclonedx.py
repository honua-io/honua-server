#!/usr/bin/env python3
"""Unit tests for scripts/ci/nuget-lock-to-cyclonedx.py and its workflow wiring."""
from __future__ import annotations

import importlib.util
import json
import re
import unittest
from pathlib import Path
from urllib.parse import unquote

import yaml

ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = ROOT / "scripts/ci/nuget-lock-to-cyclonedx.py"
WORKFLOW_PATH = ROOT / ".github/workflows/nightly-container-build.yml"
NUGET_PURL = re.compile(r"pkg:nuget/([^@?#]+)@([^?#]+)")


def _load_module():
    spec = importlib.util.spec_from_file_location("nuget_lock_to_cyclonedx", SCRIPT_PATH)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _package_key(name: str, version: str) -> tuple[str, str]:
    return name.lower(), version.split("+", 1)[0].lower()


def _locked_packages(lock: dict) -> dict[tuple[str, str], str]:
    return {
        _package_key(name, entry["resolved"]): f"{name} {entry['resolved']}"
        for framework in lock["dependencies"].values()
        for name, entry in framework.items()
        if entry["type"] != "Project"
    }


def _missing_from_bom(bom: dict, locked: dict[tuple[str, str], str]) -> list[str]:
    present = set()
    for component in bom["components"]:
        match = NUGET_PURL.match(component.get("purl") or "")
        if match:
            present.add(_package_key(*map(unquote, match.groups())))
    return sorted(label for key, label in locked.items() if key not in present)


class NuGetLockToCycloneDxTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.module = _load_module()

    def test_real_aot_lock_files_cover_every_non_project_package(self) -> None:
        for rid in ("linux-x64", "linux-arm64"):
            with self.subTest(rid=rid):
                lock_path = ROOT / f"eng/nuget-locks/honua-server.aot-postgis.{rid}.lock.json"
                lock = json.loads(lock_path.read_text(encoding="utf-8"))
                digest = "sha256:" + ("a" * 64)
                bom = self.module.build_cyclonedx_bom(
                    lock,
                    image_name="ghcr.io/honua-io/honua-server",
                    image_digest=digest,
                    lock_label=lock_path.relative_to(ROOT).as_posix(),
                )

                self.assertEqual("CycloneDX", bom["bomFormat"])
                self.assertEqual("1.5", bom["specVersion"])
                self.assertEqual(digest, bom["metadata"]["component"]["version"])

                locked = _locked_packages(lock)
                self.assertEqual([], _missing_from_bom(bom, locked))
                self.assertEqual(len(locked), len(bom["components"]))

                by_name = {component["name"].lower(): component for component in bom["components"]}
                # Both frameworks contribute packages.
                self.assertIn(f"runtime.{rid}.microsoft.dotnet.ilcompiler", by_name)
                self.assertIn("npgsql", by_name)
                # Build-only packages stay present and marked excluded.
                for build_only in (
                    "microsoft.codeanalysis.bannedapianalyzers",
                    "roslynator.analyzers",
                    "sonaranalyzer.csharp",
                    "microsoft.sourcelink.github",
                    "microsoft.dotnet.ilcompiler",
                    "microsoft.net.illink.tasks",
                    f"runtime.{rid}.microsoft.dotnet.ilcompiler",
                ):
                    self.assertEqual("excluded", by_name[build_only].get("scope"), build_only)
                # Runtime packages stay in scope even when also referenced by build-only packages.
                self.assertNotIn("scope", by_name["system.io.hashing"])
                self.assertNotIn("scope", by_name["npgsql"])
                # Project references are omitted.
                self.assertNotIn("honua.core", by_name)

                # Removing any package must fail the lock comparison.
                truncated = {**bom, "components": bom["components"][:-1]}
                self.assertEqual(1, len(_missing_from_bom(truncated, locked)))

    def test_nightly_build_aot_attests_child_digest_with_permissions(self) -> None:
        workflow = yaml.safe_load(WORKFLOW_PATH.read_text(encoding="utf-8"))
        job = workflow["jobs"]["build-aot"]

        self.assertEqual("write", job["permissions"]["attestations"])
        self.assertEqual("write", job["permissions"]["id-token"])

        steps = job["steps"]
        stage = next(s for s in steps if s.get("name") == "Stage this workflow revision's image verification tooling")
        self.assertIn("scripts/ci/nuget-lock-to-cyclonedx.py", stage["run"])

        resolve = next(s for s in steps if s.get("id") == "child")
        self.assertIn('skopeo inspect --authfile "$HOME/.docker/config.json" --raw', resolve["run"])
        self.assertIn("vnd.docker.reference.type", resolve["run"])

        generate = next(s for s in steps if s.get("name") == "Generate nightly AOT NuGet CycloneDX SBOM")
        self.assertIn("nuget-lock-to-cyclonedx.py", generate["run"])
        self.assertIn("steps.child.outputs.digest", json.dumps(generate.get("env", {})))

        attest = next(s for s in steps if s.get("name") == "Attest nightly AOT NuGet CycloneDX SBOM")
        self.assertTrue(attest["uses"].startswith("actions/attest-sbom@"))
        self.assertEqual("${{ steps.child.outputs.digest }}", attest["with"]["subject-digest"])
        self.assertNotIn("steps.build.outputs.digest", attest["with"]["subject-digest"])
        self.assertTrue(attest["with"]["push-to-registry"])


if __name__ == "__main__":
    unittest.main()
