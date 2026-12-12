#!/usr/bin/env python3
"""Offline tests for protocol_change_proofs.py, its shard ranking and its PR Gate wiring.

The replay fixture is the changed-file list of a protocol change that merged
green and broke trunk in three places the PR Gate never ran: the Admin Layer
Management 2 and Admin Catalog and Configuration shards, the gdal_ogr WFS
export/query tests, and the serving-format legend smoke in Store image proofs.
"""

from __future__ import annotations

import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("protocol_change_proofs.py")
SPEC = importlib.util.spec_from_file_location("protocol_change_proofs", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)

REPLAY = ROOT / "scripts/ci/fixtures/protocol-change-proofs/pr-10800-changed-files.txt"
ADMIN_SHARDS = ["Server Features Admin Layer Management 2", "Server Features Admin Catalog and Configuration"]


def replay_files() -> list[str]:
    return MODULE.read_changed_files(str(REPLAY))


def plan(changed: list[str]):
    return MODULE.plan(ROOT, MODULE.load_map(ROOT), changed)


def select_shards(changed_files: str) -> dict:
    result = subprocess.run(
        [sys.executable, str(ROOT / "scripts/ci/compute-affected-shards.py"),
         "--changed-files", changed_files, "--cap", "6", "--time-budget"],
        cwd=ROOT, check=True, capture_output=True, text=True)
    return json.loads(result.stdout)


class ProofMapTests(unittest.TestCase):
    def test_map_names_only_existing_shards_tests_and_paths(self):
        shard_map = json.loads((ROOT / MODULE.SHARD_MAP).read_text(encoding="utf-8"))
        problems = MODULE.validate(ROOT, MODULE.load_map(ROOT), {shard["name"] for shard in shard_map["shards"]})
        self.assertEqual(problems, [])

    def test_every_group_fits_inside_the_affected_shard_cap(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/pr-gate.yml").read_text(encoding="utf-8"))
        cap = int(workflow["env"]["AFFECTED_SHARDS_CAP"])
        every_shard = {name for group in MODULE.load_map(ROOT)["groups"] for name in group["server_shards"]}
        self.assertLess(len(every_shard), cap, "protocol proofs must leave room for the ranked shards")

    def test_unknown_shard_and_empty_pattern_are_reported(self):
        proof_map = {"contract": MODULE.CONTRACT, "groups": [{
            "name": "broken", "paths": ["src/Honua.Protocols/OgcClassic/"], "server_shards": ["No Such Shard"],
            "python_tests": ["gdal_ogr/test_nothing_*.py"], "serving_smoke": False}]}
        problems = MODULE.validate(ROOT, proof_map, set(ADMIN_SHARDS))
        self.assertTrue(any("No Such Shard" in problem for problem in problems))
        self.assertTrue(any("test_nothing_" in problem for problem in problems))


class ReplayTests(unittest.TestCase):
    """The replayed protocol change selects every group that broke trunk."""

    def test_pr_10800_selects_the_admin_shards_gdal_wfs_clients_and_serving_smoke(self):
        proofs = plan(replay_files())
        self.assertIn("ogc-classic", proofs.groups)
        for shard in ADMIN_SHARDS:
            self.assertIn(shard, proofs.server_shards)
        self.assertIn("gdal_ogr/test_wfs_export.py", proofs.python_tests)
        self.assertIn("gdal_ogr/test_wfs_query.py", proofs.python_tests)
        self.assertTrue(proofs.serving_smoke)

    def test_pr_10800_runs_both_admin_shards_on_top_of_the_capped_test_owners(self):
        shard_map = json.loads((ROOT / MODULE.SHARD_MAP).read_text(encoding="utf-8"))
        cross_cutting = tuple(shard_map["full_shard_paths"])
        feature_owned = [path for path in replay_files() if not path.startswith(cross_cutting)]
        with tempfile.NamedTemporaryFile("w", suffix=".txt", encoding="utf-8") as changed:
            changed.write("\n".join(feature_owned) + "\n")
            changed.flush()
            selection = select_shards(changed.name)
        self.assertEqual(selection["shards"][:2], ADMIN_SHARDS)
        pins = selection["run_all_pins"]
        self.assertEqual(selection["shards"][-len(pins):] if pins else [], pins)
        capped = selection["shards"][2:len(selection["shards"]) - len(pins)]
        self.assertEqual(len(capped), 6)
        ranked = {entry["name"]: entry for entry in selection["selected"]}
        self.assertTrue(all(ranked[name]["test_class_hits"] for name in capped),
                        "protocol proofs must not displace shards that own changed tests")
        self.assertEqual(selection["protocol_proofs"], ADMIN_SHARDS)

    def test_pr_10800_with_its_pipeline_and_host_changes_runs_every_shard(self):
        selection = select_shards(str(REPLAY))
        self.assertEqual(selection["reason"], "cross_cutting_full_shards")
        self.assertTrue(set(ADMIN_SHARDS) <= set(selection["shards"]))
        self.assertEqual(selection["dropped"], [])


class PlanTests(unittest.TestCase):
    def test_diff_outside_protocol_paths_selects_nothing(self):
        proofs = plan(["docs/cite-status.md", "src/Honua.Jobs/Features/ControlPlane/JobExecutionService.cs"])
        self.assertEqual(proofs, MODULE.ProofPlan(groups=[], server_shards=[], python_tests=[], serving_smoke=False))

    def test_shared_catalog_path_runs_the_whole_gdal_directory_once(self):
        proofs = plan(["src/Honua.Core/Core/Features/Catalog/Example.cs",
                       "src/Honua.Protocols/OgcClassic/Wfs20/Services/Wfs20Handler.cs"])
        self.assertIn("gdal_ogr", proofs.python_tests)
        self.assertFalse(any(path.startswith("gdal_ogr/") for path in proofs.python_tests))

    def test_smoke_sources_alone_require_the_serving_smoke(self):
        for source in MODULE.SERVING_SMOKE_SOURCES:
            with self.subTest(source=source):
                proofs = plan([source])
                self.assertTrue(proofs.serving_smoke)
                self.assertEqual(proofs.server_shards, [])

    def test_stac_change_runs_stac_clients_without_the_serving_smoke(self):
        proofs = plan(["src/Honua.Protocols/Stac/Services/Example.cs"])
        self.assertEqual(proofs.python_tests, ["stac_client"])
        self.assertFalse(proofs.serving_smoke)

    def test_github_output_carries_space_separated_tests_and_smoke_flag(self):
        with tempfile.NamedTemporaryFile("r+", encoding="utf-8") as output:
            proofs = plan(["src/Honua.Protocols/GeoServices/FeatureServer/Example.cs"])
            with mock.patch.dict("os.environ", {"GITHUB_OUTPUT": output.name}):
                MODULE.append_github_output(proofs)
            lines = dict(line.split("=", 1) for line in output.read().splitlines())
        self.assertEqual(lines["groups"], "geoservices")
        self.assertIn("feature_server", lines["python_tests"].split())
        self.assertEqual(lines["serving_smoke"], "true")


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.workflow = yaml.load((ROOT / ".github/workflows/pr-gate.yml").read_text(encoding="utf-8"),
                                  Loader=yaml.BaseLoader)
        self.jobs = self.workflow["jobs"]

    def steps(self, job: str) -> str:
        return "\n".join(step.get("run", "") for step in self.jobs[job]["steps"])

    def test_selection_job_publishes_the_proof_plan(self):
        outputs = self.jobs["affected-shards-select"]["outputs"]
        self.assertIn("steps.protocol-proofs.outputs.python_tests", outputs["protocol_python_tests"])
        self.assertIn("protocol_change_proofs.py --github-output", self.steps("affected-shards-select"))

    def test_client_tests_run_exactly_the_selected_pytest_paths(self):
        job = self.jobs["protocol-client-tests"]
        self.assertEqual(job["needs"], ["affected-shards-select"])
        self.assertIn("protocol_python_tests != ''", job["if"])
        self.assertIn('pytest --tb=short "${selected[@]}"', self.steps("protocol-client-tests"))

    def test_serving_smoke_triggers_on_every_serving_smoke_group_path(self):
        workflow = yaml.load((ROOT / ".github/workflows/protocol-serving-smoke.yml").read_text(encoding="utf-8"),
                             Loader=yaml.BaseLoader)
        proof_map = MODULE.load_map(ROOT)
        smoke_paths = {f"{path}**" for group in proof_map["groups"] if group["serving_smoke"] for path in group["paths"]}
        triggers = set(workflow["on"]["pull_request"]["paths"])
        self.assertEqual(triggers - set(MODULE.SERVING_SMOKE_SOURCES), smoke_paths)
        steps = "\n".join(step.get("run", "") for step in workflow["jobs"]["smoke"]["steps"])
        self.assertIn('scripts/ci/smoke-serving-formats.sh "${IMAGE}"', steps)

    def test_pr_gate_builds_no_image(self):
        self.assertNotIn("serving-format-smoke", self.jobs)

    def test_required_gate_fails_on_a_red_proof(self):
        required = self.jobs["required"]
        self.assertIn("protocol-client-tests", required["needs"])
        self.assertIn("protocol-client-tests=${PROTOCOL_CLIENT_RESULT}", self.steps("required"))
        self.assertIn("serving-smoke-verdict", required["needs"])
        self.assertIn("protocol-serving-smoke=${SERVING_SMOKE_RESULT}", self.steps("required"))

    def test_serving_smoke_verdict_runs_exactly_when_the_plan_needs_the_smoke(self):
        job = self.jobs["serving-smoke-verdict"]
        self.assertEqual(job["needs"], ["affected-shards-select"])
        self.assertIn("protocol_serving_smoke == 'true'", job["if"])
        self.assertIn("steps.protocol-proofs.outputs.serving_smoke",
                      self.jobs["affected-shards-select"]["outputs"]["protocol_serving_smoke"])
        self.assertIn('serving-smoke-verdict.py --sha "${HEAD_SHA}"', self.steps("serving-smoke-verdict"))
        self.assertGreater(int(job["timeout-minutes"]), 40, "the verdict must outwait the smoke's own timeout")


if __name__ == "__main__":
    unittest.main()
