"""Regression tests for CI workflow false-green gates."""
from __future__ import annotations

import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml

REPO_ROOT = Path(__file__).resolve().parents[3]


def _load_workflow(rel_path: str) -> dict:
    return yaml.safe_load((REPO_ROOT / rel_path).read_text(encoding="utf-8"))


def _step_by_name(workflow: dict, job: str, name: str) -> dict:
    for step in workflow["jobs"][job]["steps"]:
        if step.get("name") == name:
            return step
    raise AssertionError(f"Step {name!r} not found in {job}")


class ClientCompatSmokeCertValidationTests(unittest.TestCase):
    """U5-06: malformed or incomplete .cert.json envelopes must fail."""

    def _run_cert_loop(self, cert_payload: dict) -> subprocess.CompletedProcess[str]:
        wf = _load_workflow(".github/workflows/client-compat-smoke-nightly.yml")
        step = _step_by_name(wf, "client-compat", "Check certification envelopes for failures")
        script = step["run"]
        # Extract from the fail_count loop onward to exercise the exact bash logic.
        marker = "          fail_count=0\n"
        if marker not in script:
            marker = "fail_count=0\n"
        self.assertIn(marker, script, "Could not locate fail_count loop in cert-check step")
        snippet = script[script.index(marker):]
        with tempfile.TemporaryDirectory() as tmp:
            cert_dir = Path(tmp) / "certs"
            cert_dir.mkdir()
            (cert_dir / "sample.cert.json").write_text(json.dumps(cert_payload), encoding="utf-8")
            gh_output = Path(tmp) / "gh_output"
            gh_output.write_text("", encoding="utf-8")
            env = os.environ.copy()
            env["GITHUB_OUTPUT"] = str(gh_output)
            env["cert_dir"] = str(cert_dir)
            proc = subprocess.run(
                ["bash", "-eo", "pipefail", "-c", snippet],
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            proc.gh_output = gh_output.read_text(encoding="utf-8")  # type: ignore[attr-defined]
            return proc

    def test_valid_producer_envelope_with_exclusions_succeeds(self) -> None:
        proc = self._run_cert_loop({
            "results": [
                {"test_case_id": "CERT-1", "status": "pass"},
                {"test_case_id": "CERT-2", "status": "skip"},
                {"test_case_id": "CERT-3", "status": "not-applicable"},
            ],
            "summary": {"total": 3, "passed": 1, "failed": 0, "skipped": 1, "not_applicable": 1},
        })
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn("total_cert_failures=0", proc.gh_output)

    def test_malformed_and_incomplete_envelopes_fail(self) -> None:
        cases = {
            "null_failed": {"results": [{"status": "pass"}], "summary": {"total": 1, "passed": 1, "failed": None, "skipped": 0}},
            "missing_summary": {"results": [{"status": "pass"}]},
            "non_numeric_failed": {"results": [{"status": "pass"}], "summary": {"total": 1, "passed": 1, "failed": "bad", "skipped": 0}},
            "false_not_applicable": {"results": [{"status": "pass"}], "summary": {"total": 1, "passed": 1, "failed": 0, "skipped": 0, "not_applicable": False}},
            "zero_total": {"results": [], "summary": {"total": 0, "passed": 0, "failed": 0, "skipped": 0}},
            "zero_passed": {"results": [{"status": "skip"}], "summary": {"total": 1, "passed": 0, "failed": 0, "skipped": 1}},
            "sum_mismatch": {"results": [{"status": "pass"}, {"status": "pass"}], "summary": {"total": 2, "passed": 1, "failed": 0, "skipped": 0}},
            "failed_result_status": {"results": [{"status": "pass"}, {"status": "fail"}], "summary": {"total": 2, "passed": 1, "failed": 1, "skipped": 0}},
            "results_length_mismatch": {"results": [{"status": "pass"}], "summary": {"total": 2, "passed": 1, "failed": 0, "skipped": 1}},
        }
        for name, payload in cases.items():
            with self.subTest(case=name):
                proc = self._run_cert_loop(payload)
                failed = proc.returncode != 0 or "total_cert_failures=0" not in proc.gh_output
                self.assertTrue(
                    failed,
                    f"{name} unexpectedly passed: rc={proc.returncode}, out={proc.stdout!r}, gh={proc.gh_output!r}",
                )


class CloudPostApplyPreflightTests(unittest.TestCase):
    """U5-07: explicit base_url with missing secret must fail preflight."""

    def _run_preflight(self, base_url: str, admin_key: str) -> tuple[subprocess.CompletedProcess[str], str]:
        wf = _load_workflow(".github/workflows/cloud-post-apply-validation-nightly.yml")
        step = _step_by_name(wf, "operator-preflight", "Check cloud validation operator precondition")
        with tempfile.TemporaryDirectory() as tmp:
            gh_output = Path(tmp) / "gh_output"
            gh_summary = Path(tmp) / "gh_summary"
            gh_output.write_text("", encoding="utf-8")
            gh_summary.write_text("", encoding="utf-8")
            env = os.environ.copy()
            env["GITHUB_OUTPUT"] = str(gh_output)
            env["GITHUB_STEP_SUMMARY"] = str(gh_summary)
            env["BASE_URL"] = base_url
            env["CLOUD_VALIDATION_ADMIN_API_KEY"] = admin_key
            proc = subprocess.run(
                ["bash", "-eo", "pipefail", "-c", step["run"]],
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            return proc, gh_output.read_text(encoding="utf-8")

    def test_base_url_without_secret_fails_closed(self) -> None:
        proc, _ = self._run_preflight("https://example.invalid", "")
        self.assertNotEqual(proc.returncode, 0, f"Expected failure when base_url is set without secret: {proc.stdout}")

    def test_empty_base_url_without_secret_reports_unprovisioned(self) -> None:
        proc, out = self._run_preflight("", "")
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn("provisioned=false", out)

    def test_base_url_with_secret_reports_provisioned(self) -> None:
        proc, out = self._run_preflight("https://example.invalid", "secret-value")
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn("provisioned=true", out)


class RoutingNightlyGateTests(unittest.TestCase):
    """U5-09: routing nightly must fail on zero executed or skipped tests."""

    def test_routing_nightly_checks_trx_execution_and_does_not_swallow_errors(self) -> None:
        wf = _load_workflow(".github/workflows/routing-nightly.yml")
        steps = wf["jobs"]["pgrouting"]["steps"]
        test_step = _step_by_name(wf, "pgrouting", "Run pgRouting integration tests")
        self.assertNotEqual(
            test_step.get("continue-on-error"),
            True,
            "dotnet test step must not hide failures with continue-on-error: true",
        )
        assert_steps = [s for s in steps if "assert-trx-executed.py" in s.get("run", "")]
        self.assertEqual(len(assert_steps), 1, "expected exactly one assert-trx-executed.py step")
        self.assertNotEqual(assert_steps[0].get("continue-on-error"), True)
        assert_run = assert_steps[0]["run"]
        self.assertIn("routing-tests.trx", assert_run)
        self.assertIn("--min-passed", assert_run)
        self.assertIn("--max-skipped 0", assert_run)


if __name__ == "__main__":
    unittest.main()
