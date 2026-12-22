#!/usr/bin/env python3
"""Negative contract matrix for validate-alerting-candidate.py."""

from __future__ import annotations

import copy
import importlib.util
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path

MODULE_PATH = Path(__file__).with_name("validate-alerting-candidate.py")
SPEC = importlib.util.spec_from_file_location("validate_alerting_candidate", MODULE_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader
SPEC.loader.exec_module(MODULE)

SHA = "a" * 40
NOW = datetime(2026, 9, 2, 5, tzinfo=timezone.utc)


DEFAULT_COUNTERS = {
    "total": 1,
    "executed": 1,
    "passed": 1,
    "failed": 0,
    "error": 0,
    "timeout": 0,
    "aborted": 0,
    "inconclusive": 0,
    "passedButRunAborted": 0,
    "notRunnable": 0,
    "notExecuted": 0,
    "disconnected": 0,
}


def build_trx(
    counters: dict[str, int] | None = None,
    outcomes: tuple[str, ...] = ("Passed",),
) -> bytes:
    values = {**DEFAULT_COUNTERS, **(counters or {})}
    attrs = " ".join(f'{key}="{value}"' for key, value in values.items())
    results = "".join(
        f'<UnitTestResult testName="T{i}" outcome="{outcome}" />'
        for i, outcome in enumerate(outcomes)
    )
    return (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
        f"<Results>{results}</Results>"
        f'<ResultSummary outcome="Completed"><Counters {attrs} /></ResultSummary>'
        "</TestRun>"
    ).encode("utf-8")


class CandidateGateTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.artifact = self._file("candidate.tar", b"candidate")
        self.trx = self._file("result.trx", build_trx())
        self.workflow = self._file("workflow.yml", b"name: gate\n")
        evidence = self._file("evidence.json", b'{"hosted":true}\n')
        self.receipt = {
            "schema": MODULE.SCHEMA,
            "candidate": {"sourceSha": SHA, "artifactDigest": MODULE.digest(self.artifact)},
            "workflow": {"path": str(self.workflow), "revisionDigest": MODULE.digest(self.workflow)},
            "testRun": {"selectedTests": 1, "resultDigest": MODULE.digest(self.trx)},
            "createdAt": "2026-09-02T05:00:00Z",
            "scenarios": [
                {"name": name, "status": "green", "evidenceKind": "hosted-api",
                 "evidencePath": evidence.name, "evidenceDigest": MODULE.digest(evidence)}
                for name in sorted(MODULE.REQUIRED_SCENARIOS)
            ],
        }

    def tearDown(self) -> None:
        self.temp.cleanup()

    def _file(self, name: str, content: bytes) -> Path:
        path = self.root / name
        path.write_bytes(content)
        return path

    def validate(self, receipt=None, *, sha=SHA):
        MODULE.validate(receipt or self.receipt, candidate_sha=sha, artifact=self.artifact,
                        trx=self.trx, workflow=self.workflow, evidence_root=self.root, now=NOW)

    def test_complete_exact_candidate_receipt_passes(self):
        self.validate()

    def test_negative_matrix_fails_closed(self):
        cases = {}
        cases["red"] = lambda value: value["scenarios"][0].update(status="red")
        cases["missing-scenario"] = lambda value: value["scenarios"].pop()
        cases["unknown-status"] = lambda value: value["scenarios"][0].update(status="unknown")
        cases["duplicate-scenario"] = lambda value: value["scenarios"].append(copy.deepcopy(value["scenarios"][0]))
        cases["absent-evidence"] = lambda value: value["scenarios"][0].update(evidencePath="absent.json")
        cases["unit-only"] = lambda value: value["scenarios"][0].update(evidenceKind="unit-test")
        cases["zero-selected-tests"] = lambda value: value["testRun"].update(selectedTests=0)
        cases["stale-source-sha"] = lambda value: value["candidate"].update(sourceSha="b" * 40)
        cases["unbound-artifact"] = lambda value: value["candidate"].update(artifactDigest="sha256:" + "0" * 64)
        for name, mutate in cases.items():
            with self.subTest(name=name):
                value = copy.deepcopy(self.receipt)
                mutate(value)
                with self.assertRaises(ValueError):
                    self.validate(value)

    def test_stale_receipt_fails(self):
        value = copy.deepcopy(self.receipt)
        value["createdAt"] = "2026-09-01T00:00:00Z"
        with self.assertRaisesRegex(ValueError, "stale"):
            self.validate(value)

    def test_trx_outcomes_fail_closed(self):
        bad_trx_cases = {
            "empty-testrun": b"<TestRun />",
            "malformed-xml": b"<TestRun>",
            "zero-total": build_trx({"total": 0, "executed": 0, "passed": 0}, ()),
            "failed-outcome": build_trx({"passed": 0, "failed": 1}, ("Failed",)),
            "skipped-outcome": build_trx({"executed": 0, "passed": 0, "notExecuted": 1}, ("NotExecuted",)),
            "spoofed-counters-with-failed-result": build_trx({"passed": 1, "failed": 0}, ("Failed",)),
            "spoofed-counters-with-skipped-result": build_trx({"passed": 1, "failed": 0}, ("NotExecuted",)),
            "missing-result-entry": build_trx({"total": 1, "executed": 1, "passed": 1}, ()),
            "error-counter": build_trx({"total": 1, "executed": 1, "passed": 1, "error": 1}, ("Passed",)),
            "partial-execution": build_trx(
                {"total": 2, "executed": 1, "passed": 1, "notExecuted": 1},
                ("Passed", "NotExecuted"),
            ),
        }
        for name, content in bad_trx_cases.items():
            with self.subTest(name=name):
                trx_path = self._file(f"{name}.trx", content)
                value = copy.deepcopy(self.receipt)
                value["testRun"]["resultDigest"] = MODULE.digest(trx_path)
                with self.assertRaises(ValueError):
                    MODULE.validate(
                        value,
                        candidate_sha=SHA,
                        artifact=self.artifact,
                        trx=trx_path,
                        workflow=self.workflow,
                        evidence_root=self.root,
                        now=NOW,
                    )

    def test_selected_tests_mismatch_fails(self):
        trx_path = self._file(
            "two-passed.trx",
            build_trx({"total": 2, "executed": 2, "passed": 2}, ("Passed", "Passed")),
        )
        value = copy.deepcopy(self.receipt)
        value["testRun"]["resultDigest"] = MODULE.digest(trx_path)
        value["testRun"]["selectedTests"] = 1
        with self.assertRaisesRegex(ValueError, "selectedTests"):
            MODULE.validate(
                value,
                candidate_sha=SHA,
                artifact=self.artifact,
                trx=trx_path,
                workflow=self.workflow,
                evidence_root=self.root,
                now=NOW,
            )


if __name__ == "__main__":
    unittest.main()
