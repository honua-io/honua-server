#!/usr/bin/env python3
"""Tests for release_promise_receipt.py, judged by the release evaluator the receipts are written for."""

from __future__ import annotations

import datetime as dt
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile
import types
import unittest
from unittest import mock

import yaml

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))

import release_promise_receipt as producer  # noqa: E402

FIXTURE = ROOT / "tests" / "python" / "fixtures" / "release-promise"
WORKFLOWS = ROOT / ".github" / "workflows"
SHA = "c" * 40
INDEX = "sha256:" + "a" * 64
AMD64 = "sha256:" + "1" * 64
ARM64 = "sha256:" + "2" * 64
LANES = "build dotnet-foundation-tests python-integration-tests test-all ci-gate"
PRODUCERS = {"full-ci": "ci.yml", "cite": "cite-evidence-report.yml"}


def _load_module(name: str, path: Path) -> types.ModuleType:
    spec = importlib.util.spec_from_file_location(name, path)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


def _release_evaluator() -> tuple[types.ModuleType, Path]:
    """The honua-release evaluator: a live checkout when named, else the pinned fixture copy."""
    checkout = os.environ.get("HONUA_RELEASE_CHECKOUT")
    if checkout:
        root = Path(checkout)
        sys.path[:0] = [str(root / "tools"), str(root / "certification")]
        return _load_module("release_promise_v2", root / "tools" / "release_promise_v2.py"), \
            root / "certification" / "release-promise.v2.json"
    _load_module("execution_order", FIXTURE / "execution_order.py")
    sys.modules["sdk_baselines"] = types.SimpleNamespace(
        SDK_COMPONENTS=("honua-sdk-js", "honua-sdk-dotnet", "honua-sdk-python", "geospatial-mcp"))
    sys.modules["static_bundle"] = types.SimpleNamespace(KIND="static-bundle")
    return _load_module("release_promise_v2", FIXTURE / "release_promise_v2.py"), \
        FIXTURE / "release-promise.v2.json"


EVALUATOR, CONTRACT_PATH = _release_evaluator()
CONTRACT = EVALUATOR.load_contract(CONTRACT_PATH)
ROWS = {row["id"]: row for row in CONTRACT["rows"]}
LOCK = json.dumps({"components": {"honua-server": {
    "source": {"revision": SHA},
    "artifacts": [{"kind": "image", "coordinate": "ghcr.io/honua-io/honua-server", "digest": INDEX}],
}}}, sort_keys=True).encode("utf-8")
CANDIDATE = EVALUATOR.Candidate.from_lock(LOCK)


def registry(index_media_type: str = "application/vnd.oci.image.index.v1+json", revision: str = SHA):
    """A stand-in for `docker buildx imagetools inspect` holding INDEX with an amd64 and an arm64 child."""
    index = {"mediaType": index_media_type, "manifests": [
        {"digest": AMD64, "platform": {"os": "linux", "architecture": "amd64"}},
        {"digest": ARM64, "platform": {"os": "linux", "architecture": "arm64"}},
        {"digest": "sha256:" + "3" * 64, "platform": {"os": "unknown", "architecture": "unknown"}},
    ]}

    def inspect(arguments: list[str]) -> str:
        reference = arguments[0]
        if reference.endswith(f"@{INDEX}") and arguments[1] == "--raw":
            return json.dumps(index)
        if reference.endswith((f"@{AMD64}", f"@{ARM64}")):
            return json.dumps({"config": {"Labels": {producer.REVISION_LABEL: revision}}})
        raise producer.subprocess.CalledProcessError(1, ["docker", *arguments])

    return inspect


def needs(**results: str) -> str:
    return json.dumps({lane: {"result": results.get(lane.replace("-", "_"), "success"), "outputs": {}}
                       for lane in ["changes", *LANES.split()]})


def run_producer(arguments: list[str], inspect=None) -> dict:
    with tempfile.TemporaryDirectory() as directory, \
            mock.patch.object(producer, "_docker_inspect", inspect or registry()):
        code = producer.main([*arguments, "--candidate-id", CANDIDATE.id, "--source-sha", SHA,
                              "--out-dir", directory])
        assert code == 0
        written = list(Path(directory).iterdir())
        assert len(written) == 1, written
        return {"name": written[0].name, **json.loads(written[0].read_text(encoding="utf-8"))}


def full_ci(scope: str = "full", inspect=None, **results: str) -> dict:
    return run_producer(["full-ci", "--lanes", LANES, "--needs", needs(**results), "--scope", scope,
                         "--server-digest", INDEX], inspect)


def cite(summary: dict | None, verdict: str = "success", **options: str) -> dict:
    image = options.pop("image", f"{producer.SERVER_REPOSITORY}@{INDEX}")
    architecture = options.pop("architecture", "arm64")
    if options:
        raise TypeError(f"unexpected cite options: {sorted(options)}")
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory, "conformance-summary.json")
        if summary is not None:
            path.write_text(json.dumps(summary), encoding="utf-8")
        args = ["cite", "--summary", str(path), "--verdict-outcome", verdict, "--server-image", image]
        if architecture:
            args.extend(["--architecture", architecture])
        return run_producer(args)


def suite(total: int, passed: int, skipped: int = 0) -> dict:
    return {"name": "WFS 2.0", "totalTests": total, "passed": passed, "failed": total - passed - skipped,
            "skipped": skipped, "cantTell": 0}


def problem(receipt: dict) -> str | None:
    document = {key: value for key, value in receipt.items() if key != "name"}
    return EVALUATOR.receipt_problem(document, ROWS[receipt["row"]], CANDIDATE)


class HelperTests(unittest.TestCase):
    def test_lane_checks_count_every_lane_and_fail_those_that_did_not_succeed(self):
        lanes = LANES.split()
        self.assertEqual(producer.lane_checks(lanes, json.loads(needs()), "full"), (5, 0))
        self.assertEqual(producer.lane_checks(lanes, json.loads(needs(test_all="skipped", build="failure")), "full"),
                         (5, 2))
        self.assertEqual(producer.lane_checks([*lanes, "missing-lane"], json.loads(needs()), "full"), (6, 1))
        self.assertEqual(producer.lane_checks(lanes, json.loads(needs()), "partial"), (5, 5))
        with self.assertRaises(ValueError):
            producer.lane_checks([], {}, "full")

    def test_cite_checks_fail_every_test_that_did_not_pass(self):
        self.assertEqual(producer.cite_checks({"suites": [suite(10, 10), suite(5, 5)]}), (15, 0))
        self.assertEqual(producer.cite_checks({"suites": [suite(10, 7, skipped=2)]}), (10, 3))
        self.assertEqual(producer.cite_checks(None), (0, 0))

    def test_index_digest_is_observed_only_when_every_linux_child_was_built_from_the_commit(self):
        self.assertEqual(producer.verified_index_digest(INDEX, SHA, registry()), INDEX)
        self.assertIsNone(producer.verified_index_digest(INDEX, "d" * 40, registry()))
        self.assertIsNone(producer.verified_index_digest(INDEX, SHA, registry(revision="d" * 40)))
        self.assertIsNone(producer.verified_index_digest(
            INDEX, SHA, registry("application/vnd.oci.image.manifest.v1+json")))
        self.assertIsNone(producer.verified_index_digest(AMD64, SHA, registry()))
        self.assertIsNone(producer.verified_index_digest("sha256:short", SHA, registry()))

    def test_receipt_status_fails_without_checks_a_passing_verdict_or_a_bound_index(self):
        passing = producer.Measurement(producer.Checks(5, 0), INDEX, True)
        self.assertEqual(producer.build_receipt("full-ci", CANDIDATE.id, passing)["status"], "pass")
        for measurement in (passing._replace(checks=producer.Checks(0, 0)), passing._replace(server_digest=None),
                            passing._replace(verdict_passed=False)):
            with self.subTest(measurement=measurement):
                self.assertEqual(producer.build_receipt("full-ci", CANDIDATE.id, measurement)["status"], "fail")
        with self.assertRaises(ValueError):
            producer.build_receipt("full-ci", "sha256:short", passing)
        with self.assertRaises(ValueError):
            producer.build_receipt("full-ci", CANDIDATE.id, passing._replace(checks=producer.Checks(1, 2)))

    def test_cite_refuses_an_image_outside_the_server_repository(self):
        with tempfile.TemporaryDirectory() as directory:
            code = producer.main(["cite", "--summary", "absent.json", "--verdict-outcome", "success",
                                  "--server-image", f"ghcr.io/other/image@{INDEX}", "--candidate-id", CANDIDATE.id,
                                  "--source-sha", SHA, "--out-dir", directory])
            self.assertEqual((code, list(Path(directory).iterdir())), (1, []))


class ReleaseEvaluatorContractTests(unittest.TestCase):
    """The receipts the producers write, judged by honua-release's own evaluator."""

    def test_passing_full_ci_and_cite_receipts_pass_their_rows(self):
        for receipt in (full_ci(), cite({"suites": [suite(1000, 1000), suite(142, 142)]})):
            with self.subTest(row=receipt["row"]):
                self.assertEqual(receipt["name"], ROWS[receipt["row"]]["receipt"])
                self.assertEqual(receipt["status"], "pass")
                self.assertIsNone(problem(receipt))

    def test_failing_runs_write_receipts_the_evaluator_refuses(self):
        cases = {
            "a lane failed": full_ci(test_all="failure"),
            "a lane was skipped": full_ci(python_integration_tests="skipped"),
            "not a full run": full_ci(scope="partial"),
            "image not built from the commit": full_ci(inspect=registry(revision="d" * 40)),
            "a CITE test was skipped": cite({"suites": [suite(10, 9, skipped=1)]}),
            "the CITE verdict failed": cite({"suites": [suite(10, 10)]}, verdict="failure"),
            "no CITE summary": cite(None),
            "a source build": cite({"suites": [suite(10, 10)]}, image=""),
            "amd64 candidate run without arm64": cite({"suites": [suite(10, 10)]}, architecture="amd64"),
            "candidate run without architecture": cite({"suites": [suite(10, 10)]}, architecture=""),
        }
        for case, receipt in cases.items():
            with self.subTest(case=case):
                self.assertEqual(receipt["status"], "fail")
                self.assertIsNotNone(problem(receipt))

    def test_the_newest_candidate_run_admits_the_row(self):
        receipt = full_ci()
        observed = dt.datetime.fromisoformat(receipt["observedAt"].replace("Z", "+00:00"))
        stamp = lambda moment: moment.strftime("%Y-%m-%dT%H:%M:%SZ")  # noqa: E731
        run = {"display_title": f"CI full  candidate {CANDIDATE.id}", "event": "workflow_dispatch",
               "status": "completed", "conclusion": "success", "head_branch": "trunk",
               "head_repository": {"full_name": "honua-io/honua-server"}, "path": ".github/workflows/ci.yml",
               "run_started_at": stamp(observed - dt.timedelta(hours=3)),
               "updated_at": stamp(observed + dt.timedelta(minutes=1)), "html_url": "run",
               "receipt": {key: value for key, value in receipt.items() if key != "name"}}
        admission = EVALUATOR.Admission(CANDIDATE, observed + dt.timedelta(hours=1), dt.timedelta(days=7))
        verdict = EVALUATOR.evaluate_row(ROWS["full-ci"], {"ci.yml": [run]}, admission)
        self.assertEqual(verdict["status"], "PASS", verdict)


class WorkflowWiringTests(unittest.TestCase):
    """Each producer workflow names the candidate in its run and uploads the row receipt the contract reads."""

    @staticmethod
    def workflow(name: str) -> dict:
        return yaml.safe_load((WORKFLOWS / name).read_text(encoding="utf-8"))

    def test_producers_are_the_contract_rows_and_upload_their_receipt_at_the_artifact_root(self):
        self.assertEqual(CONTRACT["artifact"], producer.ARTIFACT)
        self.assertEqual(CONTRACT["receiptSchema"], producer.RECEIPT_SCHEMA)
        for row, workflow in PRODUCERS.items():
            with self.subTest(row=row):
                self.assertEqual(ROWS[row]["producer"], {"repo": "honua-io/honua-server", "workflows": [workflow],
                                                         "state": "built"})
                document = self.workflow(workflow)
                self.assertIn("inputs.candidate_id", document["run-name"])
                self.assertIn("candidate_id", document[True]["workflow_dispatch"]["inputs"])
                uploads = [step["with"] for job in document["jobs"].values() for step in job.get("steps", [])
                           if (step.get("with") or {}).get("name") == producer.ARTIFACT]
                self.assertEqual(len(uploads), 1)
                self.assertTrue(uploads[0]["path"].endswith(f"/release-promise-receipts/{ROWS[row]['receipt']}"))

    def test_full_ci_receipt_waits_for_every_certification_lane(self):
        document = self.workflow("ci.yml")
        lanes = document["env"]["CERTIFICATION_LANE_JOBS"].split()
        self.assertEqual(lanes, LANES.split())
        self.assertLessEqual(set(lanes), set(document["jobs"]["release-promise-receipt"]["needs"]))

    def test_candidate_runs_use_isolated_per_dispatch_concurrency_group(self):
        document = self.workflow("ci.yml")
        group = document["concurrency"]["group"]
        self.assertIn("inputs.candidate_id", group)
        self.assertIn("format('-candidate-{0}-{1}', inputs.candidate_id, github.run_id)", group)
        self.assertLess(group.index("inputs.candidate_id"), group.index("inputs.inherit_verdict_from"))
        self.assertLess(group.index("inputs.candidate_id"), group.index("inputs.deferred_shards"))
        self.assertLess(group.index("inputs.candidate_id"), group.index("inputs.selective_base"))
        self.assertEqual(document["concurrency"]["cancel-in-progress"], "${{ github.ref != 'refs/heads/trunk' }}")

    def test_operator_guide_documents_locking_candidate_before_trunk_moves(self):
        guide = (ROOT / "docs/guides/operate/nightly-images.md").read_text(encoding="utf-8")
        self.assertIn("candidate_id", guide)
        self.assertIn("full-ci", guide)
        self.assertIn("before trunk moves", guide)


if __name__ == "__main__":
    unittest.main()
