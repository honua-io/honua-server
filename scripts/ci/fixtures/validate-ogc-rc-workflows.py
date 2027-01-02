#!/usr/bin/env python3
"""Verify external OGC suites run manually and on every release-candidate build."""
from pathlib import Path
import os
import subprocess
import tempfile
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


# Stands in for dotnet test: every method of the filtered classes in the given project passes.
PASSING_DOTNET = """#!/usr/bin/env python3
import re, sys
from pathlib import Path
option = lambda name: sys.argv[sys.argv.index(name) + 1]
classes = re.findall(r'FullyQualifiedName~(\\w+)', option('--filter'))
sources = [text for path in Path(sys.argv[2]).parent.rglob('*.cs') for text in [path.read_text()]
           if any(re.search(rf'class {name}\\b', text) for name in classes)]
tests = [name for text in sources for name in re.findall(r'public async Task (\\w+)\\(', text)]
results = ''.join(f'<UnitTestResult testName="{name}" outcome="Passed" />\\n' for name in tests)
counters = f'<Counters total="{len(tests)}" executed="{len(tests)}" passed="{len(tests)}" failed="0" notExecuted="0" />'
trx = option('--logger').split('LogFileName=')[1]
Path(option('--results-directory'), trx).write_text(f'<TestRun>\\n{results}{counters}\\n</TestRun>')
"""


def wfs20_step(name):
    steps = workflow("cite-wfs20-conformance.yml")["jobs"]["wfs20-cite-conformance"]["steps"]
    return next(step for step in steps if step.get("name") == name)


PASSING_COUNTS = {"Run": 2, "Passed": 2, "Failed": 0, "Skipped": 0, "Ignored": 0}


def wfs20_report(status="COMPLIANT", **counts):
    totals = PASSING_COUNTS | {name.capitalize(): count for name, count in counts.items()}
    elements = "".join(f"<tests{name}>{count}</tests{name}>" for name, count in totals.items())
    return f"<report><status>{status}</status>{elements}</report>"


def judge_wfs20_report(report):
    """Run the workflow's analysis and verdict steps; return the verdict exit code and exported values."""
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        (root / "scripts").symlink_to(ROOT / "scripts")
        (root / "cite-wfs20-results").mkdir()
        if report is not None:
            (root / "cite-wfs20-results" / "cite-compliance-report.xml").write_text(report)
        exported = root / "github-env"
        exported.touch()
        environment = {"PATH": os.environ["PATH"], "GITHUB_ENV": str(exported)}
        subprocess.run(["bash", "-e", "-c", wfs20_step("Analyze CITE results")["run"]], cwd=root,
                       env=environment, capture_output=True, check=False)
        values = dict(line.split("=", 1) for line in exported.read_text().splitlines())
        verdict = subprocess.run(["bash", "-e", "-c", wfs20_step("Determine workflow success")["run"]], cwd=root,
                                 env={**environment, **values, "PROFILE": "basic"}, capture_output=True, check=False)
        return verdict.returncode, values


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
        self.assertEqual(call["if"], "${{ needs.release-context.outputs.candidate == 'true' }}", "no channel or input may leave it out")
        self.assertEqual(call["with"]["server_image"], "${{ needs.rc-image.outputs.image_digest_ref }}")
        self.assertEqual(call["with"]["source_sha"], "${{ needs.rc-image.outputs.server_sha }}")
        self.assertIn("ogc-conformance", jobs["aggregate"]["needs"])
        required = [term.strip() for term in jobs["aggregate"]["if"].split("&&")]
        self.assertIn("needs.ogc-conformance.result == 'success'", required, "a skipped or failed run must stop every channel")
        self.assertIn("aggregate", jobs["promote"]["needs"])
        self.assertIn("needs.aggregate.outputs.verdict == 'pass'", jobs["promote"]["if"])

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

    def test_every_suite_is_bound_to_the_candidate(self):
        for job in workflow("ogc-rc-conformance.yml")["jobs"].values():
            name = job["uses"].split("/")[-1]
            with self.subTest(workflow=name):
                supplied = job.get("with", {})
                self.assertEqual(supplied.get("source_sha"), "${{ inputs.source_sha }}")
                image = "honua_image" if name == "cite-conformance.yml" else "server_image"
                self.assertEqual(supplied.get(image), "${{ inputs.server_image }}")
        self.assertEqual(wfs20_step("Pull and verify exact candidate image")["if"], "inputs.server_image != ''")
        self.assertEqual(wfs20_step("Build Honua Server image")["if"], "inputs.server_image == ''")
        maps_steps = workflow("ogc-maps-conformance.yml")["jobs"]["ogc-maps-conformance"]["steps"]
        maps_pull = next(step for step in maps_steps if step.get("name") == "Pull and verify exact candidate image")
        self.assertEqual(maps_pull["if"], "inputs.server_image != ''")
        bb_steps = workflow("ogc-api-building-block-conformance.yml")["jobs"]["conformance"]["steps"]
        bb_pull = next(step for step in bb_steps if step.get("name") == "Pull and verify exact candidate image")
        bb_build = next(step for step in bb_steps if step.get("name") == "Build exact candidate server image (trusted package feed)")
        self.assertEqual(bb_pull["if"], "inputs.server_image != ''")
        self.assertEqual(bb_build["if"], "inputs.server_image == ''")

    def test_wfs20_verdict_requires_every_test_to_run_and_pass(self):
        self.assertEqual(judge_wfs20_report(wfs20_report())[0], 0)
        rejected = {
            "zero-tests": wfs20_report(run=0, passed=0),
            "failed": wfs20_report(passed=1, failed=1),
            "skipped": wfs20_report(passed=1, skipped=1),
            "ignored": wfs20_report(ignored=1),
            "passed-below-run": wfs20_report(passed=1),
            "partial": wfs20_report(status="PARTIAL"),
            "malformed": "<report>",
            "missing": None,
        }
        for name, report in rejected.items():
            with self.subTest(report=name):
                self.assertNotEqual(judge_wfs20_report(report)[0], 0)

    def test_wfs20_report_text_cannot_add_workflow_environment_values(self):
        verdict, values = judge_wfs20_report(wfs20_report(status="COMPLIANT\nINJECTED=true"))
        self.assertNotEqual(verdict, 0)
        self.assertLessEqual(set(values), {"CITE_GATE_PASSED", "COMPLIANCE_STATUS", "PASSED_TESTS", "TOTAL_TESTS"})

    def test_wfs20_profile_is_validated_before_any_other_step_and_never_expanded_into_a_script(self):
        jobs = workflow("cite-wfs20-conformance.yml")["jobs"]
        steps = jobs["wfs20-cite-conformance"]["steps"]
        self.assertEqual(steps[0]["name"], "Validate CITE profile")
        for profile, accepted in (("basic", True), ("transactional", True), ("full", True),
                                  ("", False), ("basic; true", False), ("basic\nfull", False)):
            with self.subTest(profile=profile):
                result = subprocess.run(["bash", "-e", "-c", steps[0]["run"]], capture_output=True, check=False,
                                        env={"PATH": os.environ["PATH"], "CITE_PROFILE": profile})
                self.assertEqual(result.returncode == 0, accepted)
        for job in jobs.values():
            for step in job["steps"]:
                self.assertNotRegex(step.get("run", ""), r"\$\{\{\s*(matrix|inputs|env)\.")

    def test_wfs20_workflow_dispatch_accepts_candidate_image_inputs(self):
        doc = workflow("cite-wfs20-conformance.yml")
        dispatch_inputs = (doc["on"]["workflow_dispatch"] or {}).get("inputs", {})
        call_inputs = (doc["on"]["workflow_call"] or {}).get("inputs", {})
        for key in ("server_image", "source_sha"):
            self.assertIn(key, dispatch_inputs)
            self.assertIn(key, call_inputs)
            self.assertEqual(dispatch_inputs[key].get("required"), "false")
            self.assertEqual(dispatch_inputs[key].get("default"), "")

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

    def test_building_blocks_run_every_night(self):
        nightly = workflow("client-interop-nightly.yml")
        self.assertTrue(nightly["on"]["schedule"])
        job = nightly["jobs"]["ogc-api-building-blocks"]
        self.assertEqual(job["uses"], "./.github/workflows/ogc-api-building-block-conformance.yml")
        self.assertEqual(job["if"], "${{ inputs.lanes == '' }}")
        self.assertNotIn("continue-on-error", job)

    def test_maps_conformance_receives_candidate_image_and_fails_closed(self):
        call = workflow("ogc-rc-conformance.yml")["jobs"]["ogc-maps-conformance"]
        self.assertEqual(call["with"], {
            "server_image": "${{ inputs.server_image }}",
            "source_sha": "${{ inputs.source_sha }}",
        })
        maps = workflow("ogc-maps-conformance.yml")
        steps = maps["jobs"]["ogc-maps-conformance"]["steps"]
        checkout = next(step for step in steps if step.get("name") == "Checkout code")
        self.assertEqual(checkout["with"]["ref"], "${{ inputs.source_sha || github.sha }}")
        parse = next(step for step in steps if step.get("name") == "Parse results")
        total_line = next(line for line in parse["run"].splitlines() if line.strip().startswith("TOTAL_TESTS="))
        self.assertIn("| head -n 1", total_line)
        gate = next(step for step in steps if step.get("name") == "Fail on conformance issues")
        self._assert_maps_gate_cases(gate["run"])

    def _assert_maps_gate_cases(self, gate_script: str) -> None:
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
        for name, (overrides, expected_rc) in self._maps_gate_cases().items():
            with self.subTest(case=name):
                proc = subprocess.run(
                    ["bash", "-c", gate_script],
                    env={**base_env, **overrides},
                    capture_output=True,
                    text=True,
                )
                self.assertEqual(expected_rc, proc.returncode, proc.stdout + proc.stderr)

    @staticmethod
    def _maps_gate_cases() -> dict[str, tuple[dict[str, str], int]]:
        return {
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

    def test_a_maps_run_without_a_server_image_covers_every_required_class(self):
        steps = {step.get("name"): step for step in workflow("ogc-maps-conformance.yml")["jobs"]["ogc-maps-conformance"]["steps"]}
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ("scripts", "tests"):
                (root / name).symlink_to(ROOT / name)
            dotnet = root / "bin/dotnet"
            dotnet.parent.mkdir()
            dotnet.write_text(PASSING_DOTNET)
            dotnet.chmod(0o755)
            output = root / "github-output"
            environment = {"PATH": f"{dotnet.parent}:{os.environ['PATH']}", "GITHUB_OUTPUT": str(output)}
            for name in ("Run OGC API - Maps conformance tests", "Parse results"):
                subprocess.run(["bash", "-e", "-c", steps[name]["run"]], cwd=root, env=environment, capture_output=True, check=True)
            values = dict(line.split("=", 1) for line in output.read_text().splitlines())
            gate = steps["Fail on conformance issues"]
            results = {key: values.get(source.split(".")[-1].removesuffix(" }}"), "") for key, source in gate["env"].items()
                       if source.startswith("${{ steps.")}
            verdict = subprocess.run(["bash", "-c", gate["run"]], cwd=root, env={**environment, **results},
                                     capture_output=True, text=True)
            self.assertEqual(0, verdict.returncode, verdict.stdout + verdict.stderr)

    def test_maps_candidate_image_gate_fails_closed(self):
        steps = workflow("ogc-maps-conformance.yml")["jobs"]["ogc-maps-conformance"]["steps"]
        gate = next(step for step in steps if step.get("name") == "Fail on conformance issues")
        with tempfile.TemporaryDirectory() as directory:
            status_file = Path(directory) / "validator-status.tsv"
            status_file.write_text("maps\t0\n")
            candidate_env = {
                **os.environ,
                "SERVER_IMAGE": "ghcr.io/honua-io/honua-server@sha256:" + "a" * 64,
                "CANDIDATE_IMAGE_EXIT_CODE": "0",
                "CANDIDATE_STATUS_FILE": str(status_file),
            }
            self.assertEqual(0, subprocess.run(["bash", "-c", gate["run"]], env=candidate_env, capture_output=True).returncode)
            self.assertNotEqual(0, subprocess.run(["bash", "-c", gate["run"]], env={**candidate_env, "CANDIDATE_IMAGE_EXIT_CODE": "1"}, capture_output=True).returncode)
            self.assertNotEqual(0, subprocess.run(["bash", "-c", gate["run"]], env={**candidate_env, "CANDIDATE_STATUS_FILE": str(Path(directory) / "missing.tsv")}, capture_output=True).returncode)
            status_file.write_text("maps\t1\n")
            self.assertNotEqual(0, subprocess.run(["bash", "-c", gate["run"]], env=candidate_env, capture_output=True).returncode)


if __name__ == "__main__":
    unittest.main()
