#!/usr/bin/env python3
"""Regression checks for workflow OIDC guards, cache writes, and artifact provenance."""

import json
import os
from pathlib import Path
import subprocess
import tempfile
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


def run_policy_script(script: str, extra_env: dict[str, str]) -> dict[str, str]:
    with tempfile.NamedTemporaryFile("w+", encoding="utf-8") as output:
        env = {"PATH": "/usr/bin:/bin", "GITHUB_OUTPUT": output.name, **extra_env}
        subprocess.run(["bash", "-euo", "pipefail", "-c", script], env=env, check=True)
        output.seek(0)
        values: dict[str, str] = {}
        for line in output.read().splitlines():
            key, val = line.split("=", 1)
            values[key] = val
        return values


SHARED_BUILD_CACHE = "ghcr.io/honua-io/honua-server/buildcache:"
TRUNK_ONLY_EXPORT = "${{ github.ref == 'refs/heads/trunk' && "


def runs_only_in_publish_environment(job: dict, step: dict) -> bool:
    environment = str(job.get("environment") or "")
    return environment == "publish-images" or (
        "'publish-images'" in environment and "env.PUBLISH_IMAGES == 'true'" in str(step.get("if") or "")
    )


def shared_cache_exports() -> list[tuple[str, bool, str]]:
    exports = []
    for path in sorted(WORKFLOWS.glob("*.yml")):
        for job_name, job in load_workflow(path.name)["jobs"].items():
            for step in job.get("steps", []):
                cache_to = str((step.get("with") or {}).get("cache-to", ""))
                if SHARED_BUILD_CACHE in cache_to:
                    exports.append((f"{path.name}:{job_name}", runs_only_in_publish_environment(job, step), cache_to))
    return exports


class WorkflowOidcCacheProvenanceTests(unittest.TestCase):
    def test_only_trunk_or_authorized_publish_jobs_export_the_shared_build_cache(self) -> None:
        exports = shared_cache_exports()
        self.assertTrue(exports)
        for location, authorized_publish, cache_to in exports:
            with self.subTest(job=location):
                self.assertTrue(
                    authorized_publish
                    or cache_to.startswith(TRUNK_ONLY_EXPORT) and cache_to.endswith("|| '' }}"),
                    f"{location} exports the shared build cache from any ref",
                )

    def test_deploy_platform_images_guards_scan_only_cache_to(self) -> None:
        wf = load_workflow("deploy-platform-images.yml")
        job = wf["jobs"]["build-and-push"]
        policy = step_by_name(job, "Determine build cache export policy")
        self.assertEqual(policy.get("id"), "cache_policy")

        cases = [
            ("refs/heads/trunk", True),
            ("refs/heads/TRUNK", False),
            ("refs/heads/feature/test", False),
            ("refs/tags/v2026.1.0", True),
            ("refs/tags/v2026.1.0/nested", False),
        ]
        for ref, expect_export in cases:
            with self.subTest(ref=ref):
                out = run_policy_script(
                    policy["run"],
                    {"GITHUB_REF": ref, "CACHE_SCOPE": "honua-jit", "ARCH": "amd64"},
                )
                if expect_export:
                    self.assertIn("buildcache:honua-jit-amd64,mode=max", out["cache_to"])
                else:
                    self.assertEqual(out["cache_to"], "")

        scan_build = step_by_name(job, "Build local image for security scan")
        cache_to = str((scan_build.get("with") or {}).get("cache-to", ""))
        self.assertEqual(cache_to, "${{ steps.cache_policy.outputs.cache_to }}")

    def test_nightly_lambda_aot_guards_cache_to_and_target_repo(self) -> None:
        job = load_workflow("nightly-container-build.yml")["jobs"]["build-lambda-aot"]
        policy = step_by_name(job, "Determine build cache export policy")
        self.assertEqual(policy.get("id"), "cache_policy")
        self.assertIn("PUBLISH_MODE", policy.get("env") or {})
        base_env = {
            "REGISTRY_GHCR": "ghcr.io",
            "IMAGE_NAME_GHCR": "honua-io/honua-server",
            "GITHUB_RUN_ID": "999",
            "SHARED_CACHE_EXPORT": policy["env"]["SHARED_CACHE_EXPORT"].replace("${{ matrix.arch }}", "amd64"),
        }
        cases = [
            ("refs/heads/trunk", "true", True),
            ("refs/heads/trunk", "false", False),
            ("refs/heads/TRUNK", "true", False),
            ("refs/heads/feature/test", "true", False),
            ("refs/tags/nightly-candidate-abcdef0", "true", True),
            ("refs/tags/nightly-candidate-abcdef0", "false", False),
            ("refs/tags/nightly-candidate-abcdef0/nested", "true", False),
        ]
        for ref, publish_mode, expect_prod in cases:
            with self.subTest(ref=ref, publish_mode=publish_mode):
                out = run_policy_script(policy["run"], {**base_env, "GITHUB_REF": ref, "PUBLISH_MODE": publish_mode})
                expected_cache = "buildcache:honua-lambda-aot-amd64,mode=max" if expect_prod else ""
                expected_repo = "ghcr.io/honua-io/honua-server" if expect_prod else "ghcr.io/honua-io/honua-server/proof-999"
                if expect_prod:
                    self.assertIn(expected_cache, out["cache_to"])
                else:
                    self.assertEqual(out["cache_to"], expected_cache)
                self.assertEqual(out["target_repo"], expected_repo)

    def test_nightly_lambda_aot_wires_policy_outputs_to_build_and_verify(self) -> None:
        job = load_workflow("nightly-container-build.yml")["jobs"]["build-lambda-aot"]
        build_with = step_by_name(job, "Build nightly Lambda AOT candidate by digest").get("with") or {}
        self.assertEqual(str(build_with.get("cache-to", "")), "${{ steps.cache_policy.outputs.cache_to }}")
        self.assertIn("name=${{ steps.cache_policy.outputs.target_repo }}", str(build_with.get("outputs", "")))
        verify = step_by_name(job, "Verify nightly Lambda AOT candidate before registry publication")
        self.assertEqual(
            (verify.get("env") or {}).get("CANDIDATE"),
            "${{ steps.cache_policy.outputs.target_repo }}@${{ steps.build.outputs.digest }}",
        )

    def test_security_nightly_guards_cache_to_on_trunk(self) -> None:
        wf = load_workflow("security-nightly.yml")
        job = wf["jobs"]["container-security-scan"]
        policy = step_by_name(job, "Determine build cache export policy")
        self.assertEqual(policy.get("id"), "cache_policy")

        cases = [
            ("refs/heads/trunk", True),
            ("refs/heads/TRUNK", False),
            ("refs/heads/feature/test", False),
            ("refs/tags/v2026.1.0", False),
        ]
        for ref, expect_export in cases:
            with self.subTest(ref=ref):
                out = run_policy_script(
                    policy["run"],
                    {"GITHUB_REF": ref, "CACHE_SCOPE": "honua-jit-amd64"},
                )
                if expect_export:
                    self.assertIn("buildcache:honua-jit-amd64,mode=max", out["cache_to"])
                else:
                    self.assertEqual(out["cache_to"], "")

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
        self.assertTrue(checkout_with.get("persist-credentials") is False)
        self.assertIn("head.repo.full_name == github.repository", str(checkout.get("if") or ""))

        wake = step_by_name(job, "Assume the build-host wake role")
        wake_if = str(wake.get("if") or "")
        self.assertIn("steps.trusted-base.outcome == 'success'", wake_if)
        self.assertIn("head.repo.full_name == github.repository", wake_if)

        select = step_by_name(job, "Select compute")
        select_if = str(select.get("if") or "")
        self.assertIn("steps.trusted-base.outcome == 'success'", select_if)
        self.assertIn("head.repo.full_name == github.repository", select_if)

    def test_alerting_candidate_accepts_only_successful_same_repository_runs(self) -> None:
        job = load_workflow("alerting-enabled-candidate.yml")["jobs"]["postgres-webhook-e2e"]
        script = step_by_name(job, "Verify evidence run identity")["run"]
        repository = "example/server"
        candidate = "a" * 40
        accepted = {
            "repository": {"full_name": repository},
            "head_repository": {"full_name": repository},
            "head_sha": candidate,
            "conclusion": "success",
            "event": "workflow_dispatch",
        }
        cases = [
            ("dispatched run", "42", accepted, True),
            ("run id is not a number", "42/jobs", accepted, False),
            ("fork", "42", {**accepted, "head_repository": {"full_name": "fork/server"}}, False),
            ("other commit", "42", {**accepted, "head_sha": "b" * 40}, False),
            ("failed run", "42", {**accepted, "conclusion": "failure"}, False),
            ("pull request", "42", {**accepted, "event": "pull_request"}, False),
            ("pull request target", "42", {**accepted, "event": "pull_request_target"}, False),
        ]
        for name, run_id, run, expected in cases:
            with self.subTest(name), tempfile.TemporaryDirectory() as directory:
                output = Path(directory) / "output"
                result = subprocess.run(
                    ["bash", "-c", 'gh() { printf "%s" "$RUN_JSON"; }\n' + script],
                    env={
                        "PATH": os.environ["PATH"],
                        "GITHUB_OUTPUT": str(output),
                        "GITHUB_REPOSITORY": repository,
                        "EVIDENCE_RUN_ID": run_id,
                        "CANDIDATE_SHA": candidate,
                        "RUN_JSON": json.dumps(run),
                    },
                    capture_output=True,
                    check=False,
                )
                self.assertEqual(result.returncode == 0, expected, result.stderr)
                self.assertEqual(output.exists(), expected)

    def test_alerting_candidate_downloads_from_the_verified_run(self) -> None:
        job = load_workflow("alerting-enabled-candidate.yml")["jobs"]["postgres-webhook-e2e"]
        download = step_by_name(job, "Download exact-candidate hosted evidence")
        self.assertEqual((download.get("with") or {}).get("run-id"), "${{ steps.evidence_run.outputs.run_id }}")


if __name__ == "__main__":
    unittest.main()
