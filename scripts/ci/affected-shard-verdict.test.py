#!/usr/bin/env python3
"""Prove selected-shard enforcement from measured execution receipts."""

from __future__ import annotations

import importlib.util
import itertools
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location(
    "affected_shard_verdict", ROOT / "scripts/ci/affected-shard-verdict.py"
)
verdict = importlib.util.module_from_spec(SPEC)
assert SPEC and SPEC.loader
SPEC.loader.exec_module(verdict)

AUDIT_SPEC = importlib.util.spec_from_file_location(
    "audit_affected_shards", ROOT / "scripts/ci/audit-affected-shards.py"
)
audit = importlib.util.module_from_spec(AUDIT_SPEC)
assert AUDIT_SPEC and AUDIT_SPEC.loader
AUDIT_SPEC.loader.exec_module(audit)


def timing(shard: str, status: str = "passed", ratio: float | None = 0.1234) -> dict:
    return {
        "shard": shard,
        "status": status,
        "duration_seconds": 4,
        "headroom_ratio": ratio,
        "capacity_status": "ok",
    }


def decide(**overrides):
    fields = {
        "mode": "report",
        "select_result": "success",
        "select_skip": "false",
        "select_reason": "targeted",
        "select_count": "1",
        "shards_result": "success",
        "timings": [timing("Reporting")],
    }
    fields.update(overrides)
    selection = verdict.Selection(
        result=fields.pop("select_result"), skip=fields.pop("select_skip"),
        reason=fields.pop("select_reason"), count=fields.pop("select_count"),
        shards=fields.pop("selected_shards", ["Reporting"]),
        deferred=tuple(fields.pop("deferred", ())),
    )
    return verdict.decide(selection=selection, **fields)


def run_cli(timings: Path, receipt: Path, **environment: str) -> subprocess.CompletedProcess[str]:
    """Run the verdict CLI as the workflow does, with its inputs in the environment."""
    return subprocess.run(
        [sys.executable, str(ROOT / "scripts/ci/affected-shard-verdict.py"),
         "--timings", str(timings), "--receipt", str(receipt)],
        check=False, capture_output=True, text=True, env={**os.environ, **environment},
    )


def messages(outcome) -> list[str]:
    return [message for _, message in outcome["annotations"]]


def write_passing_receipt(root: Path, shard: str = "Reporting") -> tuple[Path, dict]:
    root.mkdir(parents=True, exist_ok=True)
    path = root / "control.trx"
    path.write_text('<TestRun><Results><UnitTestResult testName="control" outcome="Passed" />'
                    '</Results><ResultSummary><Counters total="1" executed="1" passed="1" '
                    'failed="0" /></ResultSummary></TestRun>')
    measured = verdict.observe_execution(path, shard, "control.csproj")
    receipt = {**timing(shard), "log_name": "control", "execution": measured}
    (root / "control.timing.json").write_text(json.dumps(receipt))
    return path, receipt


class AffectedShardVerdictTests(unittest.TestCase):
    def test_report_red_exits_green_and_is_not_a_test_pass(self) -> None:
        outcome = decide(
            select_count="2",
            selected_shards=["Reporting", "Ai Units"],
            shards_result="success",
            timings=[timing("Reporting", "passed"), timing("Ai Units", "failed", None)],
        )
        self.assertEqual(outcome["exit_code"], 0)
        receipt = outcome["receipt"]
        self.assertFalse(receipt["test_pass"])
        self.assertFalse(receipt["shards_passed"])
        self.assertEqual(receipt["verdict"], "red")
        self.assertEqual(receipt["mode"], "report")
        self.assertEqual(receipt["red"], 1)
        text = messages(outcome)
        self.assertTrue(any(audit.RED.match(message) for message in text))
        self.assertFalse(any(message.startswith("HONUA_AFFECTED_SHARD_GREEN ") for message in text))
        self.assertTrue(any(message.startswith("HONUA_AFFECTED_SHARD_REPORT_ONLY ") for message in text))
        self.assertIn("test_pass=false", text[-1])
        self.assertIn("not a test pass", outcome["summary"])
        self.assertIn("n/a", outcome["summary"])
        self.assertIn("12.3%", outcome["summary"])

    def test_report_green_shards_are_still_not_a_test_pass(self) -> None:
        outcome = decide(select_count="1", timings=[timing("Reporting")])
        self.assertEqual(outcome["exit_code"], 0)
        self.assertFalse(outcome["receipt"]["test_pass"])
        self.assertTrue(outcome["receipt"]["shards_passed"])
        self.assertEqual(outcome["receipt"]["verdict"], "green")
        text = messages(outcome)
        self.assertTrue(any(message.startswith("HONUA_AFFECTED_SHARD_GREEN ") for message in text))
        self.assertIn("test_pass=false verdict=green shards_passed=true", " ".join(text))
        self.assertFalse(audit.RED.match(text[-1]))

    def test_report_missing_receipt_is_not_a_pass(self) -> None:
        outcome = decide(select_count="2", selected_shards=["Reporting", "Ai Units"],
                         shards_result="failure", timings=[])
        self.assertEqual(outcome["exit_code"], 0)
        self.assertEqual(outcome["receipt"]["verdict"], "no_receipts")
        self.assertFalse(outcome["receipt"]["test_pass"])
        self.assertFalse(outcome["receipt"]["shards_passed"])
        text = messages(outcome)
        self.assertTrue(any(message.startswith("HONUA_AFFECTED_SHARD_UNAVAILABLE ") for message in text))
        self.assertFalse(any(message.startswith("HONUA_AFFECTED_SHARD_GREEN ") for message in text))

    def test_report_partial_green_receipts_are_incomplete(self) -> None:
        outcome = decide(select_count="2", selected_shards=["Reporting", "Ai Units"],
                         timings=[timing("Reporting")])
        self.assertEqual(outcome["exit_code"], 0)
        self.assertEqual(outcome["receipt"]["verdict"], "incomplete_receipts")
        self.assertFalse(outcome["receipt"]["test_pass"])
        self.assertFalse(any(message.startswith("HONUA_AFFECTED_SHARD_GREEN ") for message in messages(outcome)))

    def test_confirmed_red_is_not_reclassified_as_incomplete(self) -> None:
        outcome = decide(
            select_count="2",
            selected_shards=["Reporting", "Ai Units"],
            timings=[timing("Reporting", "failed")],
        )
        self.assertEqual(outcome["receipt"]["verdict"], "red")
        self.assertEqual(outcome["exit_code"], 0)
        self.assertFalse(outcome["receipt"]["test_pass"])

    def test_enforce_fails_closed_on_red_and_missing_receipts(self) -> None:
        red = decide(mode="enforce", timings=[timing("Reporting", "failed")])
        self.assertEqual(red["exit_code"], 1)
        self.assertFalse(red["receipt"]["test_pass"])
        self.assertEqual(red["receipt"]["mode"], "enforce")
        self.assertTrue(any(message.startswith("Server test shards:") for message in messages(red)))
        missing = decide(mode="enforce", select_count="1", shards_result="failure", timings=[])
        self.assertEqual(missing["exit_code"], 1)
        self.assertFalse(missing["receipt"]["test_pass"])
        self.assertTrue(any(
            message.startswith("HONUA_AFFECTED_SHARD_UNAVAILABLE ") for message in messages(missing)
        ))
        green = decide(mode="enforce", timings=[timing("Reporting")])
        self.assertEqual(green["exit_code"], 0)
        self.assertTrue(green["receipt"]["test_pass"])
        self.assertTrue(green["receipt"]["shards_passed"])
        self.assertFalse(any(
            message.startswith("HONUA_AFFECTED_SHARD_REPORT_ONLY ") for message in messages(green)
        ))

    def test_split_lanes_fail_when_either_job_fails_and_ignore_an_empty_lane(self) -> None:
        combine = verdict.combine_shard_results
        self.assertEqual(combine("success", "skipped"), "success")
        self.assertEqual(combine("skipped", "success"), "success")
        self.assertEqual(combine("success", "success"), "success")
        self.assertEqual(combine("skipped", "skipped"), "skipped")
        for failed in ("failure", "cancelled"):
            self.assertEqual(combine(failed, "success"), "failure")
            self.assertEqual(combine("success", failed), "failure")
            self.assertEqual(combine(failed, "skipped"), "failure")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_passing_receipt(root)
            completed = subprocess.run(
                [sys.executable, str(ROOT / "scripts/ci/affected-shard-verdict.py"),
                 "--timings", str(root), "--receipt", str(root / "verdict.json")],
                check=False, capture_output=True, text=True,
                env={**os.environ, "MODE": "enforce", "SELECT_RESULT": "success",
                     "SELECT_SKIP": "false", "SELECT_REASON": "targeted", "SELECT_COUNT": "1",
                     "SELECT_MATRIX": json.dumps([{"shard_name": "Reporting"}]),
                     "SELECT_DEFERRED": "[]", "SERVER_SHARDS_RESULT": "success",
                     "HELD_SHARDS_RESULT": "failure", "GITHUB_STEP_SUMMARY": str(root / "s.md")},
            )
            self.assertEqual(completed.returncode, 1, completed.stdout)
            self.assertEqual(json.loads((root / "verdict.json").read_text())["verdict"], "shard_jobs_not_successful")

    def test_green_receipts_cannot_override_a_failed_or_cancelled_job(self) -> None:
        for result in ("failure", "cancelled", "skipped", ""):
            with self.subTest(result=result):
                outcome = decide(mode="enforce", shards_result=result)
                self.assertEqual(outcome["exit_code"], 1)
                self.assertFalse(outcome["receipt"]["test_pass"])

    def test_summary_reports_measured_test_counts(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_passing_receipt(root)
            outcome = decide(mode="enforce", timings=verdict._load_timings(root))
            self.assertIn("| Passed | Failed | Skipped | Executed |", outcome["summary"])
            self.assertIn("| 1 | 0 | 0 | 1 |", outcome["summary"])

    def test_failed_jobs_rerun_counts_each_shard_newest_attempt(self) -> None:
        # A failed-jobs rerun: attempt 1 was cancelled before any receipt, attempt 2
        # re-ran it, and a shard attempt 2 did not repeat keeps its attempt-1 receipt.
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "pr-gate-affected-shard-packages-attempt-1").mkdir()
            write_passing_receipt(root / "pr-gate-affected-shard-packages-attempt-2", "Packages")
            write_passing_receipt(root / "pr-gate-affected-shard-studio-attempt-1", "Studio")
            outcome = decide(mode="enforce", select_count="2", selected_shards=["Packages", "Studio"],
                             timings=verdict._load_timings(root))
            self.assertEqual(outcome["receipt"]["verdict"], "green", outcome["summary"])
            self.assertEqual(outcome["exit_code"], 0)

    def test_newer_failed_attempt_overrides_an_older_passing_receipt(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_passing_receipt(root / "pr-gate-affected-shard-reporting-attempt-1")
            newer = root / "pr-gate-affected-shard-reporting-attempt-2"
            _, receipt = write_passing_receipt(newer)
            (newer / "control.timing.json").write_text(json.dumps({**receipt, "status": "failed"}))
            outcome = decide(mode="enforce", timings=verdict._load_timings(root))
            self.assertEqual(outcome["receipt"]["verdict"], "red")
            self.assertEqual(outcome["exit_code"], 1)

    def test_older_receipt_cannot_pass_when_the_newest_attempt_failed_without_artifact(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_passing_receipt(root / "pr-gate-affected-shard-reporting-attempt-1")
            outcome = decide(mode="enforce", shards_result="failure", timings=verdict._load_timings(root))
            self.assertEqual(outcome["exit_code"], 1)
            self.assertFalse(outcome["receipt"]["test_pass"])

    def test_shard_artifacts_are_named_per_attempt_and_not_merged(self) -> None:
        import yaml

        gate = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())
        upload = next(step for step in gate["jobs"]["affected-shard"]["steps"]
                      if str(step.get("with", {}).get("name", "")).startswith("pr-gate-affected-shard-"))
        self.assertTrue(upload["with"]["name"].endswith("-attempt-${{ github.run_attempt }}"))
        broad = [step for job in gate["jobs"].values() for step in job.get("steps", [])
                 if step.get("with", {}).get("pattern") == "pr-gate-affected-shard-*"]
        self.assertEqual(broad, [])
        bounded = next(step for step in gate["jobs"]["affected-shards"]["steps"]
                       if step.get("name") == "Download affected shard receipts")
        self.assertIn("download-affected-receipts.py", bounded["run"])
        self.assertIn("receipt_matrix", bounded["env"]["SELECT_MATRIX"])
        self.assertNotIn("matrix_include", bounded["env"]["SELECT_MATRIX"])
        full = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())
        full_upload = next(step for step in full["jobs"]["server-tests"]["steps"]
                           if str(step.get("with", {}).get("name", "")).startswith("server-test-results-"))
        self.assertTrue(full_upload["with"]["name"].endswith("-attempt-${{ github.run_attempt }}"))
        downloads = [step for job in full["jobs"].values() for step in job.get("steps", [])
                     if step.get("with", {}).get("pattern") == "server-test-results-*"]
        self.assertTrue(downloads)
        for download in downloads:
            self.assertFalse(download["with"].get("merge-multiple", False))

    def test_every_shard_job_preserves_test_failure(self) -> None:
        import yaml

        for filename, job_id in (("pr-gate.yml", "affected-shard"), ("ci.yml", "server-tests")):
            with self.subTest(workflow=filename):
                workflow = yaml.safe_load((ROOT / ".github/workflows" / filename).read_text())
                job = workflow["jobs"][job_id]
                self.assertFalse(job.get("continue-on-error", False))
                test_step = next(step for step in job["steps"]
                                 if "scripts/ci/run-server-test-shard.sh" in step.get("run", ""))
                self.assertFalse(test_step.get("continue-on-error", False))

    def test_full_ci_rechecks_selected_shard_receipts_before_ci_gate(self) -> None:
        import yaml

        workflow = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())
        summary = workflow["jobs"]["test-all"]
        self.assertIn("targeted-shards", summary["needs"])
        check = next(step for step in summary["steps"]
                     if "affected-shard-verdict.py" in step.get("run", ""))
        self.assertEqual(check["env"]["MODE"], "enforce")
        self.assertNotIn("SELECT_MATRIX", check["env"])
        self.assertIn('--matrix-file "${RUNNER_TEMP}/managed-matrix.json"', check["run"])
        self.assertIn("needs.server-tests.result", check["env"]["SHARDS_RESULT"])
        download = next(step for step in summary["steps"]
                        if step.get("with", {}).get("pattern") == "server-test-results-*")
        self.assertEqual(download["with"]["path"], "artifacts/server-shard-results")
        self.assertIn("test-all", workflow["jobs"]["ci-gate"]["needs"])

    def test_foundation_fan_in_rejects_failed_trx_independently_of_job_conclusions(self) -> None:
        import yaml

        workflow = yaml.safe_load((ROOT / ".github/workflows/ci.yml").read_text())
        job = workflow["jobs"]["dotnet-foundation-tests"]
        step = next(step for step in job["steps"] if step.get("name") == "Verify foundation TRX outcomes")
        self.assertEqual(step["if"], "always()")
        self.assertFalse(step.get("continue-on-error", False))
        command = step["run"].replace("scripts/ci/assert-trx-executed.py", str(ROOT / "scripts/ci/assert-trx-executed.py"))
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            download = next(step for step in job["steps"]
                            if step.get("with", {}).get("pattern") == "foundation-test-results-*")
            self.assertEqual(download["with"]["path"], "artifacts/test-results")
            results = root / "artifacts/test-results" / "family"
            results.mkdir(parents=True)
            write_passing_receipt(results)
            path = results / "outcome.trx"
            obsolete = root / "tests/TestResults"
            obsolete.mkdir(parents=True)
            write_passing_receipt(obsolete)
            env = {**os.environ, "GITHUB_STEP_SUMMARY": str(root / "summary.md")}
            for outcome in ("Passed", "Failed", "NotExecuted", "missing"):
                with self.subTest(outcome=outcome):
                    if outcome == "missing":
                        for trx in results.glob("*.trx"):
                            trx.unlink()
                    else:
                        path.write_text(f'<TestRun><Results><UnitTestResult testName="control" outcome="{outcome}" /></Results></TestRun>')
                    run = subprocess.run(["bash", "-e", "-o", "pipefail", "-c", command],
                                         cwd=root, env=env, capture_output=True, text=True)
                    self.assertEqual(run.returncode == 0, outcome == "Passed", run.stdout + run.stderr)

    def test_skipped_selection_is_not_a_test_pass_in_either_mode(self) -> None:
        for mode in ("report", "enforce"):
            for reason in ("docs_only", "validated_generated_only", "no_product_code", "no_shards_selected"):
                outcome = decide(mode=mode, select_skip="true", select_count="0",
                                 selected_shards=[], select_reason=reason, timings=[])
                self.assertEqual(outcome["exit_code"], 0, (mode, reason))
                self.assertEqual(outcome["receipt"]["verdict"], "skipped")
                self.assertFalse(outcome["receipt"]["test_pass"], mode)
                self.assertFalse(any(
                    message.startswith("HONUA_AFFECTED_SHARD_GREEN ") for message in messages(outcome)
                ))

    def test_enforcement_rejects_untrustworthy_or_unknown_skips(self) -> None:
        for reason in ("untrustworthy_base", "targeted", ""):
            for mode, exit_code in (("report", 0), ("enforce", 1)):
                outcome = decide(mode=mode, select_skip="true", select_count="0",
                                 selected_shards=[], select_reason=reason, timings=[])
                self.assertEqual(outcome["exit_code"], exit_code, (mode, reason))
                self.assertFalse(outcome["receipt"]["test_pass"])

    def test_all_deferred_selection_is_a_green_deferred_verdict_naming_the_shards(self) -> None:
        for mode in ("report", "enforce"):
            outcome = decide(mode=mode, select_skip="true", select_count="0", selected_shards=[],
                             select_reason=verdict.DEFERRED_SKIP_REASON, timings=[],
                             deferred=["WFS", "Security and Authorization"])
            self.assertEqual(outcome["exit_code"], 0, mode)
            self.assertEqual(outcome["receipt"]["verdict"], "deferred")
            self.assertFalse(outcome["receipt"]["test_pass"])
            self.assertFalse(outcome["receipt"]["shards_passed"])
            self.assertIn("  - WFS", outcome["summary"])
            self.assertIn("  - Security and Authorization", outcome["summary"])
            self.assertIn("next trunk run covers them", outcome["summary"])
            self.assertTrue(any(
                message.startswith("HONUA_AFFECTED_SHARD_DEFERRED ") for message in messages(outcome)
            ))
            self.assertFalse(any(
                message.startswith("HONUA_AFFECTED_SHARD_GREEN ") for message in messages(outcome)
            ))

    def test_deferred_skip_without_names_or_with_selected_families_fails_closed(self) -> None:
        for count, selected, deferred in (("0", [], []), ("1", [], ["WFS"]), ("0", ["Reporting"], ["WFS"])):
            with self.subTest(count=count, selected=selected, deferred=deferred):
                outcome = decide(mode="enforce", select_skip="true", select_count=count,
                                 selected_shards=selected, select_reason=verdict.DEFERRED_SKIP_REASON,
                                 timings=[], deferred=deferred)
                self.assertEqual(outcome["exit_code"], 1)
                self.assertEqual(outcome["receipt"]["verdict"], "untrusted_skip")

    def test_partial_deferral_still_fails_on_a_red_or_missing_selected_shard(self) -> None:
        red = decide(mode="enforce", deferred=["WFS"], timings=[timing("Reporting", "failed")])
        self.assertEqual(red["exit_code"], 1)
        self.assertEqual(red["receipt"]["verdict"], "red")
        missing = decide(mode="enforce", deferred=["WFS"], shards_result="failure", timings=[])
        self.assertEqual(missing["exit_code"], 1)
        self.assertEqual(missing["receipt"]["verdict"], "no_receipts")
        green = decide(mode="enforce", deferred=["WFS"], timings=[timing("Reporting")])
        self.assertEqual(green["exit_code"], 0)
        self.assertEqual(green["receipt"]["verdict"], "green")
        self.assertIn("  - WFS", green["summary"])

    def test_cli_rejects_a_malformed_deferred_list(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for value in ('{"WFS": 1}', '[1]', '[""]', 'not json'):
                with self.subTest(value=value):
                    completed = subprocess.run(
                        [sys.executable, str(ROOT / "scripts/ci/affected-shard-verdict.py"),
                         "--timings", str(root), "--receipt", str(root / "verdict.json")],
                        check=False, capture_output=True, text=True,
                        env={**os.environ, "MODE": "enforce", "SELECT_RESULT": "success",
                             "SELECT_SKIP": "true", "SELECT_REASON": verdict.DEFERRED_SKIP_REASON,
                             "SELECT_COUNT": "0", "SELECT_MATRIX": "[]", "SELECT_DEFERRED": value,
                             "SHARDS_RESULT": "skipped", "GITHUB_STEP_SUMMARY": str(root / "s.md")},
                    )
                    self.assertEqual(completed.returncode, 1, completed.stdout)

    def test_workflow_applies_the_time_budget_in_every_selector_call(self) -> None:
        import yaml

        workflow = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())
        calls = {
            name: [step["run"] for step in job.get("steps", [])
                   if "compute-affected-shards.py" in step.get("run", "")]
            for name, job in workflow["jobs"].items()
            if any("compute-affected-shards.py" in step.get("run", "")
                   for step in job.get("steps", []))
        }
        self.assertEqual(set(calls), {"pr-gate", "server-test-producer", "affected-shards-select"})
        for name, job_calls in calls.items():
            with self.subTest(job=name):
                self.assertEqual(len(job_calls), 1)
                self.assertIn("--time-budget", job_calls[0])
        select = workflow["jobs"]["affected-shards-select"]
        self.assertIn("steps.select.outputs.deferred_to_trunk", select["outputs"]["deferred_to_trunk"])
        report = next(step for step in workflow["jobs"]["affected-shards"]["steps"]
                      if "affected-shard-verdict.py" in step.get("run", ""))
        self.assertIn("outputs.deferred_to_trunk", report["env"]["SELECT_DEFERRED"])

    def test_selected_families_cannot_be_hidden_by_a_safe_skip_reason(self) -> None:
        outcome = decide(mode="enforce", select_skip="true", select_reason="docs_only", timings=[])
        self.assertEqual(outcome["exit_code"], 1)
        self.assertEqual(outcome["receipt"]["verdict"], "untrusted_skip")

    def test_cli_creates_a_missing_receipt_parent_for_cancelled_shards(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            receipt = root / "artifacts" / "server-shard-verdict.json"
            timings = root / "missing-timings"
            summary = root / "summary.md"
            self.assertFalse(receipt.parent.exists())
            self.assertFalse(timings.exists())
            completed = run_cli(
                timings, receipt,
                MODE="enforce", SELECT_RESULT="success", SELECT_SKIP="false",
                SELECT_REASON="selected_server_shards", SELECT_COUNT="2",
                SELECT_MATRIX=json.dumps([{"shard_name": "Core"}, {"shard_name": "WFS"}]),
                SHARDS_RESULT="cancelled", GITHUB_STEP_SUMMARY=str(summary),
            )
            self.assertEqual(completed.returncode, 1, completed.stderr)
            self.assertEqual(completed.stderr, "")
            self.assertIn(
                "HONUA_AFFECTED_SHARD_UNAVAILABLE shard jobs concluded 'cancelled' with no timing receipt.",
                completed.stdout,
            )
            body = json.loads(receipt.read_text(encoding="utf-8"))
            self.assertEqual(body["verdict"], "no_receipts")
            self.assertFalse(body["test_pass"])
            self.assertEqual(body["check_exit"], 1)
            self.assertFalse(timings.exists())
            self.assertIn("no_receipts", summary.read_text(encoding="utf-8"))

    def test_cli_writes_the_report_mode_receipt(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            timings = root / "timings"
            timings.mkdir()
            (timings / "reporting.timing.json").write_text(
                json.dumps(timing("Reporting", "failed")),
                encoding="utf-8",
            )
            receipt = root / "verdict.json"
            summary = root / "summary.md"
            completed = subprocess.run(
                [
                    sys.executable,
                    str(ROOT / "scripts/ci/affected-shard-verdict.py"),
                    "--timings",
                    str(timings),
                    "--receipt",
                    str(receipt),
                ],
                check=False,
                capture_output=True,
                text=True,
                env={
                    **os.environ,
                    "MODE": "report",
                    "SELECT_RESULT": "success",
                    "SELECT_SKIP": "false",
                    "SELECT_REASON": "targeted",
                    "SELECT_COUNT": "1",
                    "SELECT_MATRIX": json.dumps([{"shard_name": "Reporting"}]),
                    "SHARDS_RESULT": "success",
                    "GITHUB_STEP_SUMMARY": str(summary),
                },
            )
            self.assertEqual(completed.returncode, 0, completed.stderr)
            body = json.loads(receipt.read_text(encoding="utf-8"))
            self.assertFalse(body["test_pass"])
            self.assertEqual(body["verdict"], "red")
            self.assertIn("HONUA_AFFECTED_SHARD_RED", completed.stdout)
            self.assertNotIn("HONUA_AFFECTED_SHARD_GREEN", completed.stdout)
            self.assertIn("not a test pass", summary.read_text(encoding="utf-8"))

    def test_workflow_enforces_receipts_in_the_required_gate(self) -> None:
        import yaml

        workflow = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())
        self.assertEqual(workflow["env"]["AFFECTED_SHARDS_MODE"], "enforce")
        self.assertEqual(workflow["env"]["AFFECTED_SHARDS_CAP"], "6")
        required = workflow["jobs"]["required"]
        self.assertIn("affected-shards", required["needs"])
        step = next(step for step in required["steps"] if step.get("name") == "Require build, tests, format, CI router validation, and affected shards")
        self.assertIn("needs.affected-shards.result", step["env"]["AFFECTED_SHARDS_RESULT"])
        self.assertIn('"${AFFECTED_SHARDS_RESULT}" != success', step["run"])
        self.assertIn('"${GITHUB_EVENT_NAME}" == pull_request', step["run"])

    def test_duplicate_extra_and_wrong_family_receipts_fail_closed(self) -> None:
        for shards in (["Reporting", "Reporting"], ["Reporting", "Ai Units"], ["Other"]):
            with self.subTest(shards=shards):
                result = decide(mode="enforce", selected_shards=["Reporting"],
                                timings=[timing(shard) for shard in shards])
                self.assertEqual(result["exit_code"], 1)
                self.assertFalse(result["receipt"]["test_pass"])

    def test_selected_count_must_match_the_selected_families(self) -> None:
        result = decide(mode="enforce", select_count="2", timings=[timing("Reporting")])
        self.assertEqual(result["exit_code"], 1)
        self.assertEqual(result["receipt"]["verdict"], "incomplete_receipts")

    def test_historical_report_disposition_remains_unpromoted(self) -> None:
        record = json.loads((ROOT / "eng/ci/fixtures/shard-promotion/mode.json").read_text())
        self.assertEqual(record["approved_mode"], "report")
        self.assertFalse(record["promotion_ready"])
        self.assertFalse(record["configuration"]["protection_was_edited"])
        self.assertFalse(record["configuration"]["mode_was_flipped"])
        self.assertIn("not a test pass", record["disposition"])

    def test_passed_timing_requires_unchanged_passing_trx(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path, _ = write_passing_receipt(root)
            self.assertEqual(verdict._load_timings(root)[0]["status"], "passed")
            for content in ('<bad', '', path.read_text().replace('Passed', 'Failed')):
                with self.subTest(content=content):
                    path.write_text(content)
                    self.assertEqual(verdict._load_timings(root)[0]["status"], "invalid_execution")
            path.unlink()
            self.assertEqual(verdict._load_timings(root)[0]["status"], "invalid_execution")

    def test_passing_trx_cannot_substitute_for_the_receipted_execution(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path, receipt = write_passing_receipt(root)
            original = path.read_text()
            path.write_text(original + "\n")
            self.assertEqual(verdict.observe_execution(path, "Reporting", "control.csproj")["status"], "passed")
            self.assertEqual(verdict._load_timings(root)[0]["status"], "invalid_execution")
            path.write_text(original)
            measured = receipt["execution"]
            mutations = {
                "counts": {**measured["counts"], "passed": 0},
                "status": "failed",
                "trxFile": "different.trx",
            }
            for field, value in mutations.items():
                with self.subTest(field=field):
                    altered = {**receipt, "execution": {**measured, field: value}}
                    (root / "control.timing.json").write_text(json.dumps(altered))
                    self.assertEqual(verdict._load_timings(root)[0]["status"], "invalid_execution")

    def test_passed_timing_without_execution_evidence_is_red(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "control.timing.json").write_text(json.dumps(timing("Reporting")))
            self.assertEqual(verdict._load_timings(root)[0]["status"], "invalid_execution")

    def test_missing_execution_keeps_the_measured_failure_cause(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            executions = (None, {"trxFile": "other.trx", "counts": {
                "passed": 9, "failed": 0, "skipped": 0, "executed": 9}})
            for status, execution in itertools.product(("timed_out", "killed", "failed"), executions):
                with self.subTest(status=status, execution=execution):
                    receipt = {**timing("Reporting", status), "log_name": "control", "execution": execution}
                    (root / "control.timing.json").write_text(json.dumps(receipt))
                    measured = verdict._load_timings(root)
                    self.assertEqual(measured[0]["status"], status)
                    outcome = decide(mode="enforce", timings=measured)
                    self.assertEqual(outcome["exit_code"], 1)
                    self.assertIn("| n/a | n/a | n/a | n/a |", outcome["summary"])
                    self.assertNotIn("| 9 |", outcome["summary"])

    def test_required_gate_propagates_aggregate_failure(self) -> None:
        import yaml

        workflow = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())
        command = next(step for step in workflow["jobs"]["required"]["steps"] if step.get("name") == "Require build, tests, format, CI router validation, and affected shards")["run"]
        for result in ("success", "failure", "cancelled", "skipped", ""):
            with self.subTest(result=result):
                env = {**os.environ, "GITHUB_EVENT_NAME": "pull_request",
                       "BUILD_AND_TEST_RESULT": "success", "FAST_RESULT": "success",
                       "FAST_SERVER_RESULT": "success",
                       "FORMAT_RESULT": "success", "CI_ROUTER_RESULT": "success",
                       "SERVER_PRODUCER_RESULT": "success", "AFFECTED_SHARDS_RESULT": result,
                       "PROTOCOL_CLIENT_RESULT": "skipped", "SERVING_SMOKE_RESULT": "skipped",
                       "POSTGRES_COMPAT_RESULT": "skipped", "AOT_PUBLISH_SMOKE_RESULT": "skipped",
                       "PROTOCOL_PROFILES_RESULT": "skipped", "JS_TYPECHECK_RESULT": "skipped",
                       "PREVIOUS_IMAGE_RESULT": "success"}
                run = subprocess.run(["bash", "-c", command], env=env, capture_output=True)
                self.assertEqual(run.returncode == 0, result == "success")
        env.update(GITHUB_EVENT_NAME="workflow_dispatch", AFFECTED_SHARDS_RESULT="skipped")
        self.assertEqual(subprocess.run(["bash", "-c", command], env=env).returncode, 0)

    def test_required_gate_holds_path_gated_lanes_to_success_or_skipped(self) -> None:
        import yaml

        workflow = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text())
        required = workflow["jobs"]["required"]
        command = next(step for step in required["steps"] if step.get("name") == "Require build, tests, format, CI router validation, and affected shards")["run"]
        base = {**os.environ, "GITHUB_EVENT_NAME": "pull_request",
                **{name: "success" for name in ("BUILD_AND_TEST_RESULT", "FAST_RESULT", "FAST_SERVER_RESULT",
                                                "FORMAT_RESULT", "CI_ROUTER_RESULT", "SERVER_PRODUCER_RESULT",
                                                "AFFECTED_SHARDS_RESULT")},
                "PROTOCOL_CLIENT_RESULT": "skipped", "SERVING_SMOKE_RESULT": "skipped",
                "POSTGRES_COMPAT_RESULT": "skipped", "AOT_PUBLISH_SMOKE_RESULT": "skipped",
                "PROTOCOL_PROFILES_RESULT": "skipped", "JS_TYPECHECK_RESULT": "skipped",
                "PREVIOUS_IMAGE_RESULT": "success"}
        for job, variable in (("postgres-compat", "POSTGRES_COMPAT_RESULT"),
                              ("aot-publish-smoke", "AOT_PUBLISH_SMOKE_RESULT"),
                              ("protocol-profiles", "PROTOCOL_PROFILES_RESULT"),
                              ("js-typecheck", "JS_TYPECHECK_RESULT")):
            self.assertIn(job, required["needs"])
            for result in ("success", "skipped", "failure", "cancelled", ""):
                with self.subTest(job=job, result=result):
                    run = subprocess.run(["bash", "-c", command], env={**base, variable: result}, capture_output=True)
                    self.assertEqual(run.returncode == 0, result in ("success", "skipped"))


if __name__ == "__main__":
    unittest.main()
