#!/usr/bin/env python3
"""Validate security workflow contracts, public artifact disclosure, and direct SARIF uploads."""

from __future__ import annotations

import os
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[3]
SUMMARY_BLOCK_RE = re.compile(
    r"(?m)^[ \t]*\{[ \t]*\n(?P<body>.*?)^[ \t]*\}[ \t]*>>[ \t]*\"?\$GITHUB_STEP_SUMMARY\"?",
    re.DOTALL,
)


def load_workflow(workflow_name: str) -> dict:
    return yaml.safe_load((ROOT / ".github/workflows" / workflow_name).read_text(encoding="utf-8"))


def iter_job_upload_paths(workflow_name: str) -> list[tuple[str, str]]:
    wf = load_workflow(workflow_name)
    entries: list[tuple[str, str]] = []
    for job_name, job in wf["jobs"].items():
        for step in job.get("steps", []):
            if str(step.get("uses", "")).startswith("actions/upload-artifact@"):
                raw = str(step.get("with", {}).get("path", ""))
                entries.extend((job_name, line.strip()) for line in raw.splitlines() if line.strip())
    return entries


def iter_step_summary_targets(workflow_name: str) -> list[tuple[str, str]]:
    wf = load_workflow(workflow_name)
    entries: list[tuple[str, str]] = []
    for job_name, job in wf["jobs"].items():
        for step in job.get("steps", []):
            run_script = str(step.get("run", ""))
            for match in SUMMARY_BLOCK_RE.finditer(run_script):
                entries.append((job_name, match.group("body")))
            for line in run_script.splitlines():
                if "GITHUB_STEP_SUMMARY" in line and not line.lstrip().startswith("}"):
                    entries.append((job_name, line))
    return entries


class PublicArtifactDisclosure(unittest.TestCase):
    FORBIDDEN_ARTIFACT_PATTERNS = (
        ".trivy.json",
        ".verdict.json",
        ".sarif",
        "sbom-scan-results",
        "advisories-",
    )
    FORBIDDEN_SUMMARY_PATTERNS = (
        "advisories-",
        ".trivy.json",
        "release-private.json",
        ".sarif",
        "cat ",
    )
    # Unpublished trunk/branch scan artifacts explicitly permitted on public runs; see SECURITY.md.
    TRUNK_PUBLIC_SARIF_ALLOWLIST = {
        ("security-nightly.yml", "trivy-filesystem-scan"): frozenset({"trivy-filesystem-results.sarif"}),
        ("security-nightly.yml", "container-security-scan"): frozenset({
            "hadolint-results-${{ matrix.variant }}.sarif",
            "trivy-container-results-${{ matrix.variant }}.sarif",
        }),
    }

    def _assert_no_forbidden_uploads(self, workflow_name: str) -> None:
        uploads = iter_job_upload_paths(workflow_name)
        self.assertTrue(uploads, f"expected upload-artifact steps in {workflow_name}")
        for job_name, entry in uploads:
            if entry in self.TRUNK_PUBLIC_SARIF_ALLOWLIST.get((workflow_name, job_name), frozenset()):
                continue
            for forbidden in self.FORBIDDEN_ARTIFACT_PATTERNS:
                self.assertNotIn(forbidden, entry, f"{workflow_name}:{job_name} uploads {entry!r}")

    def _assert_no_forbidden_step_summary(self, workflow_name: str) -> None:
        for job_name, snippet in iter_step_summary_targets(workflow_name):
            for forbidden in self.FORBIDDEN_SUMMARY_PATTERNS:
                self.assertNotIn(forbidden, snippet, f"{workflow_name}:{job_name} writes {forbidden!r} to step summary")

    def test_security_nightly_does_not_upload_raw_release_scan_details(self) -> None:
        self._assert_no_forbidden_uploads("security-nightly.yml")

    def test_sbom_cve_monitor_does_not_upload_raw_scan_or_advisory_details(self) -> None:
        self._assert_no_forbidden_uploads("sbom-cve-monitor.yml")

    def test_release_security_assets_does_not_upload_raw_scan_details(self) -> None:
        self._assert_no_forbidden_uploads("release-security-assets.yml")
        uploads = [path for job, path in iter_job_upload_paths("release-security-assets.yml") if job == "assets"]
        self.assertIn("${{ steps.names.outputs.asset_name }}.summary.json", uploads)

    def test_security_workflows_keep_advisory_detail_out_of_step_summary(self) -> None:
        for workflow_name in ("security-nightly.yml", "sbom-cve-monitor.yml", "release-security-assets.yml"):
            with self.subTest(workflow=workflow_name):
                self._assert_no_forbidden_step_summary(workflow_name)

    def test_sbom_cve_monitor_fails_closed_on_missing_sarif_and_uploads_directly(self) -> None:
        wf = load_workflow("sbom-cve-monitor.yml")
        steps = {step["name"]: step for step in wf["jobs"]["scan-shipped-sbom"]["steps"] if step.get("name")}
        verify = steps["Verify SBOM SARIF was produced"]
        self.assertNotIn("continue-on-error", verify)
        self.assertIn("exit 1", verify["run"])
        upload = steps["Upload SBOM SARIF to GitHub Code Scanning"]
        self.assertTrue(upload["uses"].startswith("github/codeql-action/upload-sarif@"))
        self.assertNotIn("upload-sbom-sarif", wf["jobs"])

    def test_security_nightly_files_privately_before_sarif_and_serializes_matrix(self) -> None:
        wf = load_workflow("security-nightly.yml")
        job = wf["jobs"]["supported-release-image-scan"]
        self.assertEqual(1, job["strategy"].get("max-parallel"))
        self.assertNotIn("issues", job.get("permissions", {}))
        names = [step.get("name") for step in job["steps"] if step.get("name")]
        self.assertLess(
            names.index("File findings in the private security tracker"),
            names.index("Submit release image SARIF"),
        )
        steps = {step["name"]: step for step in job["steps"] if step.get("name")}
        verify = steps["Verify release image SARIF was produced"]
        self.assertNotIn("continue-on-error", verify)
        self.assertIn("exit 1", verify["run"])
        upload = steps["Submit release image SARIF"]
        self.assertTrue(upload["uses"].startswith("github/codeql-action/upload-sarif@"))
        self.assertNotIn("supported-release-image-sarif", wf["jobs"])

    def test_existing_image_scan_uploads_sarif_to_code_scanning(self) -> None:
        wf = load_workflow("security-nightly.yml")
        job = wf["jobs"]["existing-image-scan"]
        self.assertEqual("write", job["permissions"].get("security-events"))
        steps = {step["name"]: step for step in job["steps"] if step.get("name")}
        self.assertIn("Write existing image SARIF", steps)
        upload = steps["Upload existing image SARIF to GitHub Code Scanning"]
        self.assertTrue(upload["uses"].startswith("github/codeql-action/upload-sarif@"))
        self.assertEqual("existing-image.sarif", upload["with"]["sarif_file"])

    def test_security_data_check_runs_monitor_targets_tests(self) -> None:
        wf = load_workflow("security-nightly.yml")
        steps = wf["jobs"]["security-data-check"]["steps"]
        script = "\n".join(str(step.get("run", "")) for step in steps)
        self.assertIn("python3 scripts/security/test-monitor-targets.py", script)


class SecurityWorkflowContractTests(unittest.TestCase):
    def test_sbom_monitor_uses_arm64_matrix_and_cyclonedx(self) -> None:
        wf = load_workflow("sbom-cve-monitor.yml")
        on_block = wf.get("on") or wf.get(True)
        self.assertEqual("linux/arm64", on_block["workflow_dispatch"]["inputs"]["platform"]["default"])
        scan_job = wf["jobs"]["scan-shipped-sbom"]
        self.assertIn("needs.prepare-targets.outputs.matrix", scan_job["strategy"]["matrix"])
        sbom_step = next(s for s in scan_job["steps"] if "anchore/sbom-action" in s.get("uses", ""))
        self.assertEqual("cyclonedx-json@1.5", sbom_step["with"]["format"])
        raw = (ROOT / ".github/workflows/sbom-cve-monitor.yml").read_text(encoding="utf-8")
        self.assertNotIn("--platform linux/amd64", raw)

    def test_sbom_monitor_reports_an_image_it_could_not_pull_as_not_scanned(self) -> None:
        wf = load_workflow("sbom-cve-monitor.yml")
        steps = {step["name"]: step for step in wf["jobs"]["scan-shipped-sbom"]["steps"]}
        convert = steps["Convert findings and dispatch advisories when configured"]
        self.assertEqual("steps.resolve.outputs.target_available == 'true'", convert.get("if"))
        report = steps["Report an image that was not scanned"]
        self.assertEqual("steps.resolve.outputs.target_available == 'false'", report["if"])
        with tempfile.TemporaryDirectory() as tmp:
            summary = Path(tmp) / "summary.md"
            env = {
                "PATH": os.environ["PATH"],
                "GITHUB_STEP_SUMMARY": str(summary),
                "IMAGE_REF": "registry.example/server:gone",
                "TARGET_PLATFORM": "linux/arm64",
            }
            subprocess.run(["bash", "-e", "-c", report["run"]], env=env, check=True)
            self.assertIn(
                "Nothing was scanned: `registry.example/server:gone` (linux/arm64) could not be pulled.",
                summary.read_text(encoding="utf-8"),
            )

    def test_release_workflows_default_to_arm64_inventory_registration(self) -> None:
        assets = load_workflow("release-security-assets.yml")
        on_block = assets.get("on") or assets.get(True)
        self.assertEqual("linux/arm64", on_block["workflow_dispatch"]["inputs"]["platform"]["default"])
        rc_tag = load_workflow("rc-channel-tag.yml")
        self.assertIn("prepare-supported-inventory", rc_tag["jobs"])
        self.assertEqual("linux/arm64", rc_tag["jobs"]["prepare-supported-inventory"]["env"]["PLATFORM"])

    def test_prepare_targets_does_not_run_workflow_layout_tests(self) -> None:
        for script_name in (
            "scripts/security/test-release-images.py",
            "scripts/security/test-monitor-targets.py",
        ):
            source = (ROOT / script_name).read_text(encoding="utf-8")
            self.assertNotIn("import yaml", source, f"{script_name} should not parse workflow YAML")
            self.assertNotIn(".github/workflows", source, f"{script_name} should stay data-only")


if __name__ == "__main__":
    unittest.main()
