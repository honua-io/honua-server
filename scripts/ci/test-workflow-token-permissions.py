#!/usr/bin/env python3
"""Regression checks for the token scopes and the downloaded tools of CI workflows."""

from __future__ import annotations

import re
import unittest
from pathlib import Path

import yaml


WORKFLOWS = Path(__file__).resolve().parents[2] / ".github" / "workflows"
READ_ONLY_BY_DEFAULT = (
    "release-bundle-tooling.yml",
    "sbom-cve-monitor.yml",
    "security-nightly.yml",
    "serving-image-boundary.yml",
    "worker-nvidia-geoai-image.yml",
)
TRIVY_IMAGE = re.compile(r"aquasec/trivy:[\w.]+(@sha256:[0-9a-f]{64})?")


def load_workflow(name: str) -> dict:
    return yaml.safe_load((WORKFLOWS / name).read_text(encoding="utf-8"))


class WorkflowTokenPermissionTests(unittest.TestCase):
    def test_write_scopes_are_granted_per_job(self) -> None:
        for name in READ_ONLY_BY_DEFAULT:
            with self.subTest(workflow=name):
                permissions = load_workflow(name).get("permissions")
                self.assertIsInstance(permissions, dict, "the workflow states its default token permissions")
                self.assertEqual(set(permissions.values()), {"read"})

    def test_serving_image_build_may_export_its_cache(self) -> None:
        jobs = load_workflow("serving-image-boundary.yml")["jobs"]
        self.assertEqual(jobs["build-and-verify"]["permissions"], {"contents": "read", "packages": "write"})
        self.assertNotIn("permissions", jobs["detect"])

    def test_no_workflow_hands_its_token_to_every_step(self) -> None:
        for path in sorted(WORKFLOWS.glob("*.yml")):
            with self.subTest(workflow=path.name):
                environment = str(load_workflow(path.name).get("env"))
                self.assertNotRegex(environment, r"secrets\.|github\.token")


class DownloadedToolTests(unittest.TestCase):
    def test_trivy_images_are_named_by_digest(self) -> None:
        for path in sorted(WORKFLOWS.glob("*.yml")):
            for image in TRIVY_IMAGE.finditer(path.read_text(encoding="utf-8")):
                with self.subTest(workflow=path.name, image=image.group(0)):
                    self.assertIsNotNone(image.group(1), "images are named by digest")

    def test_structure_test_binary_is_verified_before_it_is_installed(self) -> None:
        steps = load_workflow("security-nightly.yml")["jobs"]["container-security-scan"]["steps"]
        install = next(step for step in steps if step.get("name") == "Install container-structure-test")
        self.assertRegex(install["env"]["STRUCTURE_TEST_VERSION"], r"^v\d+\.\d+\.\d+$")
        self.assertRegex(install["env"]["STRUCTURE_TEST_SHA256"], r"^[0-9a-f]{64}$")
        self.assertLess(install["run"].index("sha256sum --check"), install["run"].index("sudo install"))


if __name__ == "__main__":
    unittest.main()
