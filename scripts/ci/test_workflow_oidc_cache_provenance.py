#!/usr/bin/env python3
"""Regression checks for workflow OIDC guards, cache writes, and artifact provenance."""

from pathlib import Path
import unittest
import yaml


ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github" / "workflows"


def load_workflow(name: str) -> dict:
    return yaml.safe_load((WORKFLOWS / name).read_text(encoding="utf-8"))


def step_by_name(job: dict, name: str) -> dict:
    for step in job.get("steps", []):
        if step.get("name") == name:
            return step
    raise AssertionError(f"Step {name!r} not found")


class WorkflowOidcCacheProvenanceTests(unittest.TestCase):
    def test_deploy_platform_images_guards_scan_only_cache_to(self) -> None:
        wf = load_workflow("deploy-platform-images.yml")
        job = wf["jobs"]["build-and-push"]
        policy = step_by_name(job, "Determine build cache export policy")
        self.assertEqual(policy.get("id"), "cache_policy")
        self.assertIn("refs/heads/trunk", policy["run"])
        self.assertIn("refs/tags/v*.*.*", policy["run"])

        scan_build = step_by_name(job, "Build local image for security scan")
        cache_to = str((scan_build.get("with") or {}).get("cache-to", ""))
        self.assertEqual(cache_to, "${{ steps.cache_policy.outputs.cache_to }}")

    def test_nightly_lambda_aot_guards_cache_to_on_publish(self) -> None:
        wf = load_workflow("nightly-container-build.yml")
        job = wf["jobs"]["build-lambda-aot"]
        policy = step_by_name(job, "Determine build cache export policy")
        self.assertEqual(policy.get("id"), "cache_policy")
        self.assertIn("PUBLISH_MODE", policy.get("env") or {})
        self.assertIn("refs/heads/trunk", policy["run"])
        self.assertIn("refs/tags/nightly-candidate-", policy["run"])

        build = step_by_name(job, "Build nightly Lambda AOT candidate by digest")
        cache_to = str((build.get("with") or {}).get("cache-to", ""))
        self.assertEqual(cache_to, "${{ steps.cache_policy.outputs.cache_to }}")

    def test_security_nightly_guards_cache_to_on_trunk(self) -> None:
        wf = load_workflow("security-nightly.yml")
        job = wf["jobs"]["container-security-scan"]
        policy = step_by_name(job, "Determine build cache export policy")
        self.assertEqual(policy.get("id"), "cache_policy")
        self.assertIn("refs/heads/trunk", policy["run"])

        build = step_by_name(job, "Build container image for security testing")
        cache_to = str((build.get("with") or {}).get("cache-to", ""))
        self.assertEqual(cache_to, "${{ steps.cache_policy.outputs.cache_to }}")

    def test_worker_nvidia_geoai_promotes_scanned_image_without_rebuild(self) -> None:
        wf = load_workflow("worker-nvidia-geoai-image.yml")
        build_job = wf["jobs"]["build-scan-sign"]
        export_step = step_by_name(build_job, "Export scanned image archive for promotion")
        self.assertIn("docker save", export_step["run"])
        self.assertIn("sha256sum", export_step["run"])

        publish_job = wf["jobs"]["publish-ecr"]
        for step in publish_job.get("steps", []):
            self.assertNotIn("docker/build-push-action", str(step.get("uses") or ""))
            run = step.get("run") or ""
            self.assertNotIn("${{ inputs.", run)

        load_step = step_by_name(publish_job, "Load and verify scanned image archive")
        self.assertIn("sha256sum -c", load_step["run"])
        self.assertIn("docker load", load_step["run"])

        push_step = step_by_name(publish_job, "Push digest-pinned image to ECR")
        self.assertEqual(push_step.get("id"), "push")
        self.assertIn("docker push", push_step["run"])

    def test_pr_gate_runner_select_pins_trusted_base_and_same_repo(self) -> None:
        wf = load_workflow("pr-gate.yml")
        job = wf["jobs"]["runner-select"]
        checkout = next(
            step for step in job["steps"] if str(step.get("uses") or "").startswith("actions/checkout@")
        )
        self.assertEqual(checkout.get("id"), "trusted-base")
        checkout_with = checkout.get("with") or {}
        self.assertEqual(
            checkout_with.get("ref"),
            "${{ github.event_name == 'pull_request' && github.event.pull_request.base.sha || github.sha }}",
        )
        self.assertIs(checkout_with.get("persist-credentials"), False)
        self.assertIn("head.repo.full_name == github.repository", str(checkout.get("if") or ""))

        wake = step_by_name(job, "Assume the build-host wake role")
        wake_if = str(wake.get("if") or "")
        self.assertIn("steps.trusted-base.outcome == 'success'", wake_if)
        self.assertIn("head.repo.full_name == github.repository", wake_if)

        select = step_by_name(job, "Select compute")
        select_if = str(select.get("if") or "")
        self.assertIn("steps.trusted-base.outcome == 'success'", select_if)
        self.assertIn("head.repo.full_name == github.repository", select_if)

    def test_alerting_candidate_verifies_evidence_run_identity(self) -> None:
        wf = load_workflow("alerting-enabled-candidate.yml")
        job = wf["jobs"]["postgres-webhook-e2e"]
        verify = step_by_name(job, "Verify evidence run identity")
        self.assertEqual(verify.get("id"), "evidence_run")
        self.assertEqual((verify.get("env") or {}).get("EVIDENCE_RUN_ID"), "${{ inputs.evidence_run_id }}")
        self.assertIn("^[1-9][0-9]*$", verify["run"])
        self.assertIn(".repository.full_name == $repo", verify["run"])
        self.assertIn(".head_sha == $sha", verify["run"])
        self.assertIn('.conclusion == "success"', verify["run"])
        self.assertIn('.path == ".github/workflows/alerting-enabled-candidate.yml"', verify["run"])

        download = step_by_name(job, "Download exact-candidate hosted evidence")
        self.assertEqual((download.get("with") or {}).get("run-id"), "${{ steps.evidence_run.outputs.run_id }}")


if __name__ == "__main__":
    unittest.main()
