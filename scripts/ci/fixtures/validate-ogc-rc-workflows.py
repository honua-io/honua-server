#!/usr/bin/env python3
"""Verify external OGC suites run manually and on every release-candidate build."""
from pathlib import Path
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOWS = ROOT / ".github/workflows"


class UniqueKeyLoader(yaml.BaseLoader):
    """Reject duplicate keys that GitHub would reject rather than silently replacing."""

    def construct_mapping(self, node, **options):
        keys = [self.construct_object(key, **options) for key, _ in node.value]
        if len(keys) != len(set(keys)):
            raise ValueError(f"Duplicate YAML key in {node.start_mark}")
        return super().construct_mapping(node, **options)


def workflow(name):
    return yaml.load((WORKFLOWS / name).read_text(), Loader=UniqueKeyLoader)


class OgcReleaseCandidateTests(unittest.TestCase):
    def test_conformance_dispatchers_have_no_pr_push_or_unexpected_schedule_trigger(self):
        names = set(path.name for path in WORKFLOWS.glob("cite-*-conformance.yml"))
        names.update(("cite-conformance.yml", "cite-evidence-report.yml",
                      "ogc-maps-conformance.yml", "ogc-api-building-block-conformance.yml"))
        calls = workflow("ogc-rc-conformance.yml")["jobs"]
        targets = {job["uses"].split("/")[-1] for job in calls.values()}
        self.assertEqual(names, targets)
        for name in names:
            with self.subTest(workflow=name):
                expected_triggers = (
                    {"schedule", "push", "workflow_dispatch", "workflow_call"}
                    if name == "cite-evidence-report.yml"
                    else {"schedule", "workflow_dispatch", "workflow_call"}
                    if name == "cite-conformance.yml"
                    else {"workflow_dispatch", "workflow_call"}
                )
                self.assertEqual(set(workflow(name)["on"]), expected_triggers)

    def test_features_conformance_runs_weekly_outside_the_runner_quiet_window(self):
        crons = [entry["cron"] for entry in workflow("cite-conformance.yml")["on"]["schedule"]]
        self.assertEqual(len(crons), 1)
        minute, hour, day_of_month, month, day_of_week = crons[0].split()
        self.assertEqual((day_of_month, month), ("*", "*"))
        self.assertRegex(day_of_week, r"^[0-6]$")
        start = int(hour) * 60 + int(minute)
        self.assertFalse(12 * 60 <= start < 13 * 60 + 15, "the 12:00-13:15 UTC window is reserved")

    def test_every_release_candidate_waits_for_conformance(self):
        jobs = workflow("release-bundle.yml")["jobs"]
        call = jobs["ogc-conformance"]
        self.assertEqual(call["needs"], ["release-context", "rc-image"])
        self.assertEqual(call["if"], "${{ github.event.inputs.channel == 'rc' && needs.release-context.outputs.candidate == 'true' }}")
        self.assertNotIn("run_integration", call["if"])
        self.assertEqual(call["with"]["server_image"], "${{ needs.rc-image.outputs.image_digest_ref }}")
        self.assertEqual(call["with"]["source_sha"], "${{ needs.rc-image.outputs.server_sha }}")
        self.assertIn("ogc-conformance", jobs["aggregate"]["needs"])
        self.assertIn("github.event.inputs.channel != 'rc' || needs.ogc-conformance.result == 'success'",
                      jobs["aggregate"]["if"])

    def test_release_contract_tests_run_when_the_rc_qualification_changes(self):
        paths = workflow("release-bundle.yml")["on"]["pull_request"]["paths"]
        self.assertIn(".github/workflows/ogc-rc-conformance.yml", paths)

    def test_reusable_calls_supply_required_inputs(self):
        def inspect(name, ancestors=()):
            self.assertNotIn(name, ancestors)
            for job in workflow(name)["jobs"].values():
                target_path = job.get("uses", "")
                if not target_path.startswith("./.github/workflows/"):
                    continue
                target_name = target_path.split("/")[-1]
                target = workflow(target_name)
                inputs = (target["on"]["workflow_call"] or {}).get("inputs", {})
                supplied = job.get("with", {})
                self.assertLessEqual(set(supplied), set(inputs), target_name)
                for key, definition in inputs.items():
                    if definition.get("required") == "true":
                        self.assertIn(key, supplied, target_name)
                self.assertNotEqual(job.get("secrets"), "inherit", target_name)
                inspect(target_name, (*ancestors, name))
        inspect("ogc-rc-conformance.yml")
        self.assertNotIn("secrets", workflow("release-bundle.yml")["jobs"]["ogc-conformance"])

    def test_permissions_survive_every_reusable_call(self):
        rank = {"none": 0, "read": 1, "write": 2}
        def check(child, parent):
            for permission, access in child.items():
                self.assertGreaterEqual(rank[parent.get(permission, "none")], rank[access], permission)
        def inspect(name, caller_permissions):
            doc = workflow(name)
            declared = doc.get("permissions", caller_permissions)
            check(declared, caller_permissions)
            for job in doc["jobs"].values():
                permissions = job.get("permissions", declared)
                check(permissions, caller_permissions)
                if job.get("uses", "").startswith("./.github/workflows/"):
                    inspect(job["uses"].split("/")[-1], permissions)
        caller = workflow("release-bundle.yml")["jobs"]["ogc-conformance"]["permissions"]
        inspect("ogc-rc-conformance.yml", caller)

    def test_manual_dispatch_cannot_cancel_a_candidate_suite(self):
        dispatcher = workflow("ogc-rc-conformance.yml")
        self.assertNotIn("concurrency", dispatcher)
        for job in dispatcher["jobs"].values():
            target = workflow(job["uses"].split("/")[-1])
            self.assertNotIn("concurrency", target)
        pages = workflow("cite-evidence-report.yml")["jobs"]["deploy-pages"]["concurrency"]
        self.assertEqual(pages, {"group": "cite-evidence-report-pages",
                                 "cancel-in-progress": "false", "queue": "max"})

    def test_source_identity_uses_image_only_when_supplied(self):
        for job in workflow("ogc-rc-conformance.yml")["jobs"].values():
            name = job["uses"].split("/")[-1]
            doc = workflow(name)
            image = "honua_image" if name == "cite-conformance.yml" else "server_image"
            inputs = (doc["on"]["workflow_call"] or {}).get("inputs", {})
            if image not in inputs:
                continue
            expected = "${{ inputs.source_sha }}" if inputs[image].get("required") == "true" else (
                "${{ inputs." + image + " != '' && inputs.source_sha || github.sha }}")
            identities = []
            for leaf in doc["jobs"].values():
                if "tested-honua-git-sha" in leaf.get("with", {}):
                    identities.append(leaf["with"]["tested-honua-git-sha"])
                for step in leaf.get("steps", []):
                    if "HONUA_CITE_TESTED_GIT_SHA" in step.get("env", {}):
                        identities.append(step["env"]["HONUA_CITE_TESTED_GIT_SHA"])
            self.assertTrue(identities, name)
            self.assertEqual(set(identities), {expected}, name)

    def test_duplicate_yaml_keys_are_rejected(self):
        with self.assertRaises(ValueError):
            yaml.load("with:\n  profile: basic\n  profile: full\n", Loader=UniqueKeyLoader)

    def test_classic_suites_have_distinct_artifact_identities(self):
        jobs = workflow("cite-classic-conformance.yml")["jobs"]
        suites = [job["with"]["suite"] for job in jobs.values()]
        self.assertEqual(len(suites), len(set(suites)))
        self.assertNotIn("artifact-suffix", workflow("cite-conformance-common.yml")["on"]["workflow_call"]["inputs"])

    def test_building_blocks_never_skip_release_candidate_work(self):
        job = workflow("ogc-api-building-block-conformance.yml")["jobs"]["conformance"]
        self.assertNotIn("if", job)
        self.assertFalse(any(step.get("id") == "generated-only" for step in job["steps"]))
        text = (WORKFLOWS / "ogc-api-building-block-conformance.yml").read_text()
        self.assertNotIn("pull_request", text)

    def test_maps_conformance_receives_source_sha_and_fails_closed(self):
        import os
        import subprocess
        call = workflow("ogc-rc-conformance.yml")["jobs"]["ogc-maps-conformance"]
        self.assertEqual(call["with"], {"source_sha": "${{ inputs.source_sha }}"})
        maps = workflow("ogc-maps-conformance.yml")
        steps = maps["jobs"]["ogc-maps-conformance"]["steps"]
        checkout = next(step for step in steps if step.get("name") == "Checkout code")
        self.assertEqual(checkout["with"]["ref"], "${{ inputs.source_sha || github.sha }}")
        parse = next(step for step in steps if step.get("name") == "Parse results")
        total_line = next(line for line in parse["run"].splitlines() if line.strip().startswith("TOTAL_TESTS="))
        self.assertIn("| head -n 1", total_line)
        gate = next(step for step in steps if step.get("name") == "Fail on conformance issues")
        base_env = {
            **os.environ,
            "RUN_EXIT_CODE": "0",
            "RESULTS_AVAILABLE": "true",
            "TOTAL_TESTS": "5",
            "PASSED_TESTS": "5",
            "FAILED_TESTS": "0",
            "SKIPPED_TESTS": "0",
            "CORE_PASSED": "true",
            "COLLECTION_MAP_PASSED": "true",
            "DATASET_MAP_PASSED": "true",
            "FORMATS_PASSED": "true",
            "SPATIAL_PASSED": "true",
        }
        cases = {
            "pass": ({}, 0),
            "crashed-runner": ({"RUN_EXIT_CODE": "1"}, 1),
            "missing-exit-code": ({"RUN_EXIT_CODE": ""}, 1),
            "missing-results": ({"RESULTS_AVAILABLE": "false"}, 1),
            "empty-results": ({"TOTAL_TESTS": "0", "PASSED_TESTS": "0"}, 1),
            "skipped-tests": ({"PASSED_TESTS": "4", "SKIPPED_TESTS": "1"}, 1),
            "failed-tests": ({"PASSED_TESTS": "4", "FAILED_TESTS": "1"}, 1),
            "count-mismatch": ({"PASSED_TESTS": "4"}, 1),
            "non-numeric-count": ({"SKIPPED_TESTS": ""}, 1),
            "core-class-missing": ({"CORE_PASSED": "false"}, 1),
            "collection-map-class-missing": ({"COLLECTION_MAP_PASSED": "false"}, 1),
            "dataset-map-class-missing": ({"DATASET_MAP_PASSED": "false"}, 1),
            "formats-class-missing": ({"FORMATS_PASSED": "false"}, 1),
            "spatial-class-missing": ({"SPATIAL_PASSED": "false"}, 1),
            "missing-class-env": ({"SPATIAL_PASSED": ""}, 1),
        }
        for name, (overrides, expected_rc) in cases.items():
            with self.subTest(case=name):
                proc = subprocess.run(
                    ["bash", "-c", gate["run"]],
                    env={**base_env, **overrides},
                    capture_output=True,
                    text=True,
                )
                self.assertEqual(expected_rc, proc.returncode, proc.stdout + proc.stderr)


if __name__ == "__main__":
    unittest.main()
