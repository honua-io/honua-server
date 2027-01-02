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
        "trivy.json",
        "verdict.json",
        "release-private.json",
        ".sarif",
        "sbom-scan-results",
        "advisories-",
    )
    FORBIDDEN_SUMMARY_PATTERNS = (
        "advisories-",
        "trivy.json",
        "release-private.json",
        ".blockingFindings[",
        ".suppressedFindings[",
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

    @classmethod
    def _matches_forbidden(cls, text: str, patterns: tuple[str, ...]) -> list[str]:
        return [pattern for pattern in patterns if pattern in text]

    def _assert_no_forbidden_uploads(self, workflow_name: str) -> None:
        uploads = iter_job_upload_paths(workflow_name)
        self.assertTrue(uploads, f"expected upload-artifact steps in {workflow_name}")
        for job_name, entry in uploads:
            if entry in self.TRUNK_PUBLIC_SARIF_ALLOWLIST.get((workflow_name, job_name), frozenset()):
                continue
            matches = self._matches_forbidden(entry, self.FORBIDDEN_ARTIFACT_PATTERNS)
            self.assertEqual([], matches, f"{workflow_name}:{job_name} uploads {entry!r} matching {matches}")

    def _assert_no_forbidden_step_summary(self, workflow_name: str) -> None:
        for job_name, snippet in iter_step_summary_targets(workflow_name):
            matches = self._matches_forbidden(snippet, self.FORBIDDEN_SUMMARY_PATTERNS)
            self.assertEqual([], matches, f"{workflow_name}:{job_name} writes {matches} to step summary")

    def test_disclosure_patterns_catch_hyphen_and_dot_raw_names(self) -> None:
        raw_artifacts = (
            "release-image-trivy.json",
            "${{ matrix.key }}-verdict.json",
            "existing-image-trivy.json",
            "existing-image-verdict.json",
            "${{ steps.names.outputs.asset_name }}.trivy.json",
            "${{ steps.names.outputs.asset_name }}.verdict.json",
            "release-private.json",
            "release-assets.sarif",
            "sbom-scan-results/",
            "advisories-${{ matrix.key }}.json",
        )
        for name in raw_artifacts:
            with self.subTest(artifact=name):
                self.assertTrue(self._matches_forbidden(name, self.FORBIDDEN_ARTIFACT_PATTERNS), name)
        raw_summaries = (
            "release-image-trivy.json",
            "existing-image-trivy.json",
            "jq -r '.blockingFindings[]' existing-image-verdict.json",
            "jq -r '.suppressedFindings[]' release-verdict.json",
            "release-private.json",
            "cat advisories-key.md",
        )
        for snippet in raw_summaries:
            with self.subTest(summary=snippet):
                self.assertTrue(self._matches_forbidden(snippet, self.FORBIDDEN_SUMMARY_PATTERNS), snippet)
        safe_count_summary = "jq -r '.blockingFindings|length, .suppressedFindings|length' summary.verdict.txt"
        self.assertEqual([], self._matches_forbidden(safe_count_summary, self.FORBIDDEN_SUMMARY_PATTERNS))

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

    def test_release_security_assets_uploads_sarif_to_code_scanning(self) -> None:
        wf = load_workflow("release-security-assets.yml")
        job = wf["jobs"]["assets"]
        self.assertEqual("write", job["permissions"].get("security-events"))
        steps = {step["name"]: step for step in job["steps"] if step.get("name")}
        self.assertIn("Write release assets SARIF", steps)
        upload = steps["Upload release assets SARIF to GitHub Code Scanning"]
        self.assertTrue(upload["uses"].startswith("github/codeql-action/upload-sarif@"))
        self.assertEqual("release-assets.sarif", upload["with"]["sarif_file"])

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

    def test_both_scan_workflows_call_the_shared_step_and_scan_the_resolved_image(self) -> None:
        nightly = (ROOT / ".github/workflows/security-nightly.yml").read_text(encoding="utf-8")
        release = (ROOT / ".github/workflows/release-security-assets.yml").read_text(encoding="utf-8")
        # Nightly: the manual existing-image scan and the supported-release rescan.
        self.assertEqual(2, nightly.count("bash scripts/security/bind-platform-image.sh"))
        self.assertEqual(1, release.count("bash scripts/security/bind-platform-image.sh"))
        self.assertIn("image-ref: ${{ env.RESOLVED_IMAGE }}", nightly)
        # A supported entry may name an index; scanning it directly fails on both platforms.
        self.assertNotIn("image-ref: ${{ matrix.image }}", nightly)
        self.assertIn("image-ref: ${{ env.RESOLVED_IMAGE }}", release)

    def test_prepare_targets_does_not_run_workflow_layout_tests(self) -> None:
        wf = load_workflow("sbom-cve-monitor.yml")
        scripts: list[str] = []
        for step in wf["jobs"]["prepare-targets"]["steps"]:
            scripts.extend(re.findall(r"python3\s+(scripts/[^\s]+\.py)", str(step.get("run", ""))))
        self.assertTrue(scripts, "expected python scripts in prepare-targets")
        for script_name in scripts:
            with self.subTest(script=script_name):
                source = (ROOT / script_name).read_text(encoding="utf-8")
                self.assertNotIn("import yaml", source, f"{script_name} should not parse workflow YAML")
                self.assertNotIn(".github/workflows", source, f"{script_name} should stay data-only")


if __name__ == "__main__":
    unittest.main()
