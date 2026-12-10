#!/usr/bin/env python3
"""Offline tests for routed_certification.py: routability and the receipt ci.yml writes."""

from __future__ import annotations

import io
import json
import sys
import unittest
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
ROOT = Path(__file__).resolve().parents[2]

import routed_certification as routed  # noqa: E402

REPOSITORY = "honua-io/honua-server"
BASE, HEAD = "b" * 40, "a" * 40
INHERITED_RUN, ROUTED_RUN = 41, 42


def full_run(**overrides) -> dict:
    run = {"id": INHERITED_RUN, "path": ".github/workflows/ci.yml", "head_branch": "trunk", "head_sha": BASE,
           "status": "completed", "conclusion": "success", "display_title": "CI full "}
    return {**run, **overrides}


class FakeGitHub:
    def __init__(self, run: dict, files: list[dict], jobs: list[dict], status: str = "ahead") -> None:
        self.answers = {
            f"repos/{REPOSITORY}/actions/runs/{INHERITED_RUN}": run,
            f"repos/{REPOSITORY}/compare/{BASE}...{HEAD}": {"status": status, "files": files},
        }
        self.jobs = jobs

    def __call__(self, path: str) -> object:
        if f"/actions/runs/{ROUTED_RUN}/attempts/1/jobs" in path:
            return {"total_count": len(self.jobs), "jobs": self.jobs}
        return self.answers[path]


def build(github: FakeGitHub) -> routed.Receipt:
    return routed.build_receipt(routed.RoutedRun(REPOSITORY, ROUTED_RUN, 1, BASE, HEAD, INHERITED_RUN), github)


TEST_FILES = [{"filename": "tests/python/test_cli.py"}, {"filename": "scripts/ci/gh_api.py"}]
JOBS = [{"name": "Build & Format Check", "conclusion": "skipped"}, {"name": "CI Gate", "conclusion": "success"},
        {"name": "Python Integration Tests", "conclusion": "skipped"},
        {"name": "Routed certification receipt", "conclusion": None}]


class RoutabilityTests(unittest.TestCase):
    def test_only_ci_scripts_and_tests_route(self) -> None:
        self.assertTrue(routed.routable(["scripts/ci/a.py", "tests/python/test_cli.py"]))
        for runtime in ("tests/dotnet/Honua.TestKit/Fixture.cs", "src/Honua.Server/Program.cs", ".github/workflows/ci.yml", "docker/Dockerfile.aot",
                        "Directory.Packages.props", "scripts/release/build-release-manifest.sh"):
            self.assertFalse(routed.routable(["tests/python/a.py", runtime]), runtime)

    def test_the_router_never_escalates_a_routable_path_to_run_all(self) -> None:
        shards = json.loads((ROOT / ".github/ci-shards.json").read_text())
        for escalating in shards["infrastructure_paths"] + shards.get("unmapped_source_run_all_prefixes", []):
            for prefix in routed.ROUTABLE_PREFIXES:
                self.assertFalse(escalating.startswith(prefix) or prefix.startswith(escalating), escalating)

    def test_an_empty_or_unknown_range_never_routes(self) -> None:
        self.assertFalse(routed.routable([]))
        self.assertFalse(routed.routable(None))

    def test_a_rename_counts_its_old_path(self) -> None:
        paths = routed.changed_paths({"status": "ahead", "files": [
            {"filename": "tests/python/moved.py", "previous_filename": "src/Honua.Core/Moved.cs"}]})
        self.assertFalse(routed.routable(paths))

    def test_a_truncated_or_non_ancestor_comparison_has_no_paths(self) -> None:
        many = [{"filename": f"tests/python/{index}.py"} for index in range(routed.COMPARE_FILE_LIMIT)]
        self.assertIsNone(routed.changed_paths({"status": "ahead", "files": many}))
        self.assertIsNone(routed.changed_paths({"status": "diverged", "files": TEST_FILES}))


class ReceiptTests(unittest.TestCase):
    def test_receipt_records_the_inherited_run_range_and_skipped_jobs(self) -> None:
        receipt = build(FakeGitHub(full_run(), TEST_FILES, JOBS))
        self.assertEqual(receipt, routed.Receipt(ROUTED_RUN, HEAD, INHERITED_RUN, BASE,
                                                 ["scripts/ci/gh_api.py", "tests/python/test_cli.py"],
                                                 ["Build & Format Check", "Python Integration Tests"]))

    def test_a_routed_run_may_inherit_from_a_routed_run(self) -> None:
        receipt = build(FakeGitHub(full_run(display_title="CI routed x..y"), TEST_FILES, JOBS))
        self.assertEqual(receipt.inherited_run_id, INHERITED_RUN)

    def test_the_inherited_run_must_be_a_green_full_trunk_run_at_the_base(self) -> None:
        for overrides, reason in (({"conclusion": "failure"}, "conclusion=failure"),
                                  ({"status": "in_progress"}, "status=in_progress"),
                                  ({"head_sha": "c" * 40}, "is not the routed base"),
                                  ({"display_title": "CI affected x..y"}, "is not a full or routed run"),
                                  ({"head_branch": "feature"}, "branch=feature"),
                                  ({"path": ".github/workflows/pr-gate.yml"}, "path=")):
            with self.subTest(reason), self.assertRaisesRegex(routed.ReceiptError, reason):
                build(FakeGitHub(full_run(**overrides), TEST_FILES, JOBS))

    def test_a_runtime_change_in_the_range_refuses_to_write_a_receipt(self) -> None:
        files = TEST_FILES + [{"filename": "src/Honua.Server/Program.cs"}]
        with self.assertRaisesRegex(routed.ReceiptError, "needs a full run"):
            build(FakeGitHub(full_run(), files, JOBS))

    def test_receipt_round_trips_through_its_artifact_archive(self) -> None:
        receipt = build(FakeGitHub(full_run(), TEST_FILES, JOBS))
        archive = io.BytesIO()
        with zipfile.ZipFile(archive, "w") as bundle:
            bundle.writestr(routed.RECEIPT_FILE, receipt.to_json())
        self.assertEqual(routed.read_archive(archive.getvalue()), receipt)

    def test_malformed_receipts_are_refused(self) -> None:
        for text in ("not json", '{"schema": "other"}', f'{{"schema": "{routed.RECEIPT_SCHEMA}"}}'):
            with self.subTest(text), self.assertRaises(routed.ReceiptError):
                routed.Receipt.from_json(text)
        with self.assertRaises(routed.ReceiptError):
            routed.read_archive(b"not a zip")


if __name__ == "__main__":
    unittest.main(verbosity=2)
