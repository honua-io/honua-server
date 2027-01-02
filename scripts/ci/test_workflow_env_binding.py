#!/usr/bin/env python3
"""Regression checks verifying workflow inputs and outputs bind via env."""

from pathlib import Path
import re
import subprocess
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


class WorkflowEnvBindingTests(unittest.TestCase):
    def _assert_no_raw_context_expressions(self, jobs: dict) -> None:
        forbidden = (
            "${{ github.event.inputs.",
            "${{ needs.",
            "${{ steps.",
            "${{ github.ref_name",
            "${{ github.repository",
            "${{ github.sha",
        )
        for job_name, job in jobs.items():
            for step in job.get("steps", []):
                run = step.get("run") or ""
                with self.subTest(job=job_name, step=step.get("name")):
                    for token in forbidden:
                        self.assertNotIn(token, run)

    def test_release_proof_run_names_carry_the_image_and_the_commit(self) -> None:
        # The release verdict finds a proof, failed ones too, by these values in the run name.
        required = {
            "rc2-rigor-producers.yml": ("inputs.server_digest", "inputs.server_sha", "inputs.platform_lock_digest"),
            "release-bundle.yml": ("github.sha",),
        }
        for name, values in required.items():
            run_name = load_workflow(name).get("run-name", "")
            for value in values:
                with self.subTest(workflow=name, value=value):
                    self.assertIn(f"${{{{ {value} }}}}", run_name)

    def test_release_bundle_binds_inputs_outputs_and_scopes_token(self) -> None:
        wf = load_workflow("release-bundle.yml")
        self.assertNotIn("GH_TOKEN", wf.get("env") or {})

        jobs = wf["jobs"]
        self._assert_no_raw_context_expressions(jobs)

        classify = step_by_name(jobs["release-context"], "Separate trunk candidates from off-trunk test builds")
        classify_env = classify.get("env") or {}
        self.assertEqual(classify_env.get("RELEASE_ID"), "${{ github.event.inputs.release_id }}")
        self.assertEqual(classify_env.get("CHANNEL"), "${{ github.event.inputs.channel }}")
        self.assertIn("^[a-z0-9][a-z0-9._-]{0,63}$", classify["run"])
        self.assertIn("^(preview|rc|ga)$", classify["run"])

        # Off-trunk runs must depend on release-context and skip dispatchable evidence jobs
        # rather than touching RELEASE_BUNDLE_TOKEN or falling back to read-only github.token.
        self.assertIn("release-context", jobs["integration"]["needs"])
        self.assertIn("release-context", jobs["sdk-cut"]["needs"])
        self.assertIn("release-context", jobs["realtime-preview-qualification"]["needs"])
        self.assertIn("needs.release-context.outputs.candidate == 'true'", str(jobs["integration"].get("if", "")))
        self.assertIn("needs.release-context.outputs.candidate == 'true'", str(jobs["sdk-cut"].get("if", "")))
        self.assertIn("needs.release-context.outputs.candidate == 'true'", str(jobs["realtime-preview-qualification"].get("if", "")))

        integ_step = step_by_name(jobs["integration"], "Run integration lanes against the RC image")
        integ_token = str((integ_step.get("env") or {}).get("GH_TOKEN", ""))
        self.assertIn("RELEASE_BUNDLE_TOKEN", integ_token)
        self.assertNotIn("github.token", integ_token)
        sdk_step = step_by_name(jobs["sdk-cut"], "Cut SDKs (dry-run) and collect compat evidence vs the RC image")
        sdk_token = str((sdk_step.get("env") or {}).get("GH_TOKEN", ""))
        self.assertIn("RELEASE_BUNDLE_TOKEN", sdk_token)
        self.assertNotIn("github.token", sdk_token)
        promote_step = step_by_name(jobs["promote"], "Publish SDKs (real) and retag the RC image as release")
        self.assertIn("RELEASE_BUNDLE_TOKEN", str((promote_step.get("env") or {}).get("GH_TOKEN", "")))

    def test_release_bundle_fails_closed_on_steps_artifacts_and_aggregate(self) -> None:
        jobs = load_workflow("release-bundle.yml")["jobs"]
        for job_name in ("integration", "sdk-cut"):
            for step in jobs[job_name].get("steps", []):
                with self.subTest(job=job_name, step=step.get("name")):
                    self.assertNotIn("|| true", step.get("run") or "")
                    self.assertFalse(step.get("continue-on-error"))

        integ_upload = step_by_name(jobs["integration"], "Upload integration evidence")
        sdk_upload = step_by_name(jobs["sdk-cut"], "Upload SDK evidence")
        self.assertEqual((integ_upload.get("with") or {}).get("if-no-files-found"), "error")
        self.assertEqual((sdk_upload.get("with") or {}).get("if-no-files-found"), "error")

        aggregate = jobs["aggregate"]
        aggregate_if = str(aggregate.get("if") or "")
        self.assertIn("needs.integration.result == 'success'", aggregate_if)
        self.assertIn("needs.sdk-cut.result == 'success'", aggregate_if)
        self.assertIn("github.event.inputs.run_integration == 'false' && needs.integration.result == 'skipped'", aggregate_if)
        self.assertIn("github.event.inputs.run_sdk == 'false' && needs.sdk-cut.result == 'skipped'", aggregate_if)

        for step_name, expected_if in (
            ("Download integration evidence", "needs.integration.result == 'success'"),
            ("Download SDK evidence", "needs.sdk-cut.result == 'success'"),
        ):
            step = step_by_name(aggregate, step_name)
            self.assertFalse(step.get("continue-on-error"))
            self.assertIn(expected_if, str(step.get("if") or ""))

        sdk_cut_run = step_by_name(jobs["sdk-cut"], "Cut SDKs (dry-run) and collect compat evidence vs the RC image")["run"]
        self.assertNotIn("> /dev/null", sdk_cut_run)
        self.assertIn('jq -e \'.conclusion == "success"\'', sdk_cut_run)

    def test_nuget_publish_binds_and_validates_version(self) -> None:
        wf = load_workflow("nuget-publish.yml")
        step = step_by_name(wf["jobs"]["package-smoke"], "Resolve package version")
        run = step["run"]
        self.assertNotIn("${{", run)
        self.assertEqual((step.get("env") or {}).get("INPUT_VERSION"), "${{ github.event.inputs.version }}")
        self.assertIn("^[0-9]+\\.[0-9]+\\.[0-9]+(-[0-9A-Za-z.-]+)?$", run)

        # Verify the bash validation rejects newline and invalid characters.
        pattern = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$")
        self.assertTrue(pattern.fullmatch("2026.1.0-rc.3"))
        self.assertFalse(pattern.fullmatch("1.0.0\nEXTRA=1"))
        self.assertFalse(pattern.fullmatch("1.0.0$(echo x)"))

    def test_geobench_trigger_binds_validates_and_uses_jq(self) -> None:
        wf = load_workflow("geobench-release-trigger.yml")
        resolve = step_by_name(wf["jobs"]["dispatch"], "Resolve release tag")
        self.assertNotIn("${{", resolve["run"])
        self.assertEqual((resolve.get("env") or {}).get("RELEASE_TAG_INPUT"), "${{ github.event.inputs.release_tag }}")
        self.assertEqual((resolve.get("env") or {}).get("RELEASE_TAG_EVENT"), "${{ github.event.release.tag_name }}")
        self.assertIn("^[0-9A-Za-z][0-9A-Za-z._-]{0,127}$", resolve["run"])
        self.assertIn("^(true|false)$", resolve["run"])

        dispatch = step_by_name(wf["jobs"]["dispatch"], "Dispatch to geobench")
        self.assertNotIn("${{", dispatch["run"])
        self.assertIn("jq -n", dispatch["run"])
        self.assertNotIn("printf '{\"event_type\"", dispatch["run"])
        self.assertIn("^(true|false)$", dispatch["run"])
        self.assertIn("^[0-9A-Za-z][0-9A-Za-z._-]{0,127}$", dispatch["run"])

    def test_ci_mcp_certification_binds_sdk_ref(self) -> None:
        wf = load_workflow("ci.yml")
        job = wf["jobs"]["mcp-certification"]
        for name in ("Report skipped certification", "Warn if SDK ref is not pinned"):
            step = step_by_name(job, name)
            self.assertNotIn("${{ github.event.inputs.", step["run"])
            self.assertEqual((step.get("env") or {}).get("SDK_REF"), "${{ github.event.inputs.sdk_ref || env.MCP_SDK_REF }}")
            self.assertIn("^[0-9A-Za-z._/-]+$", step["run"])

    def test_cite_wfs20_binds_env(self) -> None:
        wf = load_workflow("cite-wfs20-conformance.yml")
        job = next(iter(wf["jobs"].values()))
        self.assertEqual(job.get("uses"), "./.github/workflows/cite-conformance-common.yml")
        self.assertNotIn("steps", job)
        common = load_workflow("cite-conformance-common.yml")["jobs"]["cite"]
        validate = step_by_name(common, "Validate CITE profile")
        self.assertEqual((validate.get("env") or {}).get("CITE_PROFILE"), "${{ inputs.cite-profile }}")
        self.assertNotIn("${{", validate["run"])
        run_suite = step_by_name(common, "Run ${{ inputs.display-name }} CITE conformance tests")
        self.assertEqual((run_suite.get("env") or {}).get("CITE_PROFILE"), "${{ inputs.cite-profile }}")
        self.assertNotIn("${{ inputs.cite-profile", run_suite["run"])

    def test_gp_release_evidence_binds_and_validates_run_ids(self) -> None:
        wf = load_workflow("gp-release-evidence.yml")
        publish = wf["jobs"]["publish"]
        job_env = publish.get("env") or {}
        self.assertEqual(job_env.get("LIFECYCLE_RUN_ID"), "${{ inputs.lifecycle_run_id }}")
        self.assertEqual(job_env.get("RESILIENCE_RUN_ID"), "${{ inputs.resilience_run_id }}")

        for step in publish.get("steps", []):
            run = step.get("run") or ""
            with self.subTest(step=step.get("name")):
                self.assertNotIn("${{ inputs.", run)

        download = step_by_name(publish, "Download exact qualification receipts")
        self.assertIn("^[1-9][0-9]*$", download["run"])
        self.assertIn("LIFECYCLE_RUN_ID", download["run"])
        self.assertIn("RESILIENCE_RUN_ID", download["run"])

    def test_geobench_jq_payload_preserves_literal_values(self) -> None:
        out = subprocess.check_output(
            [
                "jq", "-n",
                "--arg", "tag", "v2026.1.0-rc.3",
                "--arg", "image", "ghcr.io/honua-io/honua-server:v2026.1.0-rc.3",
                "--arg", "save_baseline", "false",
                '{event_type:"honua-server-release",client_payload:{release_tag:$tag,honua_image:$image,regression_threshold:"0.20",runs:"3",save_baseline:$save_baseline}}',
            ],
            text=True,
        )
        self.assertIn('"release_tag": "v2026.1.0-rc.3"', out)
        self.assertIn('"save_baseline": "false"', out)


if __name__ == "__main__":
    unittest.main()
