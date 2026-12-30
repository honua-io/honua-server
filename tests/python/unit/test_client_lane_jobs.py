import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
CI_DIR = str(ROOT / "scripts/ci")
if CI_DIR not in sys.path:
    sys.path.insert(0, CI_DIR)
import aot_parity_probes as aot_probes  # noqa: E402
SPEC = importlib.util.spec_from_file_location("client_lanes", ROOT / "scripts/client-compat/client_lanes.py")
client_lanes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(client_lanes)

FAKE_DOCKER = """#!/usr/bin/env bash
echo "$*" >> "${CALLS}"
lane="${*: -1}"
if [[ " $* " == *" run --rm "* ]]; then
  echo '{"client_lane":"'"${lane}"'"}' > "artifacts/client-interop/${lane}/receipt.cert.json"
  [[ "${lane}" != "${FAILING_LANE:-}" ]]
elif [[ " $* " == *" down "* ]]; then
  [[ -z "${FAILING_DOWN:-}" ]]
fi
"""


class PullRequestLaneSelectionTests(unittest.TestCase):
    def setUp(self) -> None:
        self.manifest = client_lanes.load_manifest()

    def select(self, *changed_files: str) -> list[str]:
        return client_lanes.pull_request_lanes(self.manifest, ["gdal", "owslib"], list(changed_files))

    def test_a_change_outside_the_image_selects_no_routed_lane(self) -> None:
        self.assertEqual([], self.select("tests/dotnet/Honua.Server.Tests/WfsTests.cs"))

    def test_any_file_that_can_reach_the_image_keeps_the_routed_lanes(self) -> None:
        for path in ("src/Honua.Server/Program.cs", "Dockerfile", "docker/Dockerfile.aot", ".dockerignore",
                     "Directory.Packages.props", "eng/nuget-locks/server.json",
                     "tests/fixtures/ai-builder/plan.json", "tests/python/requirements.txt"):
            with self.subTest(path=path):
                self.assertEqual(["gdal", "owslib"], self.select("tests/dotnet/A.cs", path))

    def test_an_unknown_change_keeps_the_routed_lanes(self) -> None:
        self.assertEqual(["gdal", "owslib"], self.select())

    def test_a_changed_lane_runs_without_being_routed(self) -> None:
        self.assertIn("duckdb", self.select("tests/dotnet/A.cs", "tests/python/duckdb_client/test_wfs.py"))

    def test_the_image_leaves_out_every_path_named_as_outside(self) -> None:
        patterns = [line.strip() for line in (ROOT / ".dockerignore").read_text(encoding="utf-8").splitlines()]
        excluded_from = patterns.index("tests/**")
        for path in self.manifest["paths_outside_server_image"]:
            with self.subTest(path=path):
                self.assertTrue(path.startswith("tests/"))
                kept = [pattern[1:].rstrip("/*") for pattern in patterns[excluded_from:] if pattern.startswith("!")]
                self.assertFalse([k for k in kept if k.startswith(path) or path.startswith(f"{k}/")])

    def test_one_job_takes_six_lanes_and_no_lane_is_lost(self) -> None:
        lanes = list(self.manifest["lanes"])
        jobs = client_lanes.lanes_by_job(lanes)
        self.assertEqual(lanes, ",".join(jobs).split(","))
        self.assertTrue(all(len(job.split(",")) <= 6 for job in jobs))
        self.assertEqual([], client_lanes.lanes_by_job([]))


class RunLanesTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        (self.root / "bin").mkdir()
        docker = self.root / "bin/docker"
        docker.write_text(FAKE_DOCKER, encoding="utf-8")
        docker.chmod(0o755)
        self.evidence = self.root / "evidence"

    def run_lanes(self, lanes: str, **environment: str) -> tuple[int, list[str]]:
        calls = self.root / "calls"
        env = dict(os.environ, PATH=f"{self.root / 'bin'}:{os.environ['PATH']}", CALLS=str(calls),
                   **{"BUILD_OUTCOME": "success", **environment})
        result = subprocess.run(["bash", str(ROOT / "scripts/client-compat/run-lanes.sh"), lanes, str(self.evidence)],
                                cwd=self.root, env=env, capture_output=True, text=True)
        return result.returncode, calls.read_text(encoding="utf-8").splitlines()

    def stage(self, lanes: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(["bash", str(ROOT / "scripts/client-compat/stage-artifacts.sh"), str(self.evidence),
                               str(self.root / "staged"), lanes], capture_output=True, text=True)

    def test_lanes_run_in_turn_on_a_fresh_stack_and_the_evidence_can_be_staged(self) -> None:
        exit_code, calls = self.run_lanes("gdal,owslib")
        self.assertEqual(0, exit_code)
        steps = [call.split("compose.yml ")[1] for call in calls]
        self.assertEqual([
            "--profile gdal build seed gdal", "--profile gdal run --rm gdal", "down --remove-orphans --volumes",
            "--profile owslib build seed owslib", "--profile owslib run --rm owslib", "down --remove-orphans --volumes",
        ], steps)
        staged = self.stage("gdal,owslib")
        self.assertEqual(0, staged.returncode, staged.stderr)

    def test_a_failed_lane_fails_the_job_after_the_next_lane_has_run(self) -> None:
        exit_code, calls = self.run_lanes("gdal,owslib", FAILING_LANE="gdal")
        self.assertEqual(1, exit_code)
        self.assertTrue(any("run --rm owslib" in call for call in calls))
        self.assertTrue((self.evidence / "evidence-client-compat-gdal/lane-exit-code.txt").exists())
        self.assertFalse((self.evidence / "evidence-client-compat-owslib/lane-exit-code.txt").exists())

    def test_a_failed_image_build_fails_every_lane_without_running_one(self) -> None:
        exit_code, calls = self.run_lanes("gdal,owslib", BUILD_OUTCOME="failure")
        self.assertEqual(1, exit_code)
        self.assertFalse(any("run --rm" in call or " build " in call for call in calls))
        for lane in ("gdal", "owslib"):
            self.assertTrue((self.evidence / f"evidence-client-compat-{lane}/lane-exit-code.txt").exists())

    def test_a_stack_that_cannot_be_removed_fails_the_job(self) -> None:
        exit_code, _ = self.run_lanes("gdal", FAILING_DOWN="yes")
        self.assertEqual(1, exit_code)

    def test_the_verdict_refuses_a_lane_without_evidence(self) -> None:
        self.run_lanes("gdal")
        self.assertNotEqual(0, self.stage("gdal,owslib").returncode)


class WorkflowTests(unittest.TestCase):
    def test_the_verdict_reads_the_layout_that_the_lane_runner_writes(self) -> None:
        workflow = (ROOT / ".github/workflows/client-lanes.yml").read_text(encoding="utf-8")
        self.assertIn('run-lanes.sh "$LANES" artifacts/client-lane-evidence', workflow)
        self.assertIn("path: artifacts/client-lane-evidence", workflow)
        self.assertIn("merge-multiple: true", workflow)

    def test_a_file_moved_out_of_the_image_counts_as_a_change_to_the_image(self) -> None:
        workflow = (ROOT / ".github/workflows/protocol-client-lanes.yml").read_text(encoding="utf-8")
        command = next(line.split(" > ")[0].split() for line in workflow.splitlines() if "git diff --name-only" in line)
        with tempfile.TemporaryDirectory() as repository:
            def git(*arguments: str) -> str:
                return subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.com",
                                       "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", *arguments],
                                      cwd=repository, capture_output=True, text=True, check=True).stdout

            git("init", "--quiet")
            source = Path(repository, "src/A.cs")
            source.parent.mkdir()
            source.write_text("class A { }\n" * 20, encoding="utf-8")
            git("add", ".")
            git("commit", "--quiet", "-m", "before")
            Path(repository, "tests/dotnet").mkdir(parents=True)
            git("mv", "src/A.cs", "tests/dotnet/A.cs")
            git("commit", "--quiet", "-m", "after")
            changed_files = git(*command[1:]).split()
        self.assertEqual(["gdal"], client_lanes.pull_request_lanes(client_lanes.load_manifest(), ["gdal"], changed_files))

    def test_every_nightly_job_runs_one_lane(self) -> None:
        printed = subprocess.run(["python3", str(ROOT / "scripts/client-compat/client_lanes.py"), "matrix"],
                                 capture_output=True, text=True, check=True).stdout
        self.assertEqual(sorted(client_lanes.load_lanes()), json.loads(printed))

    def test_client_lanes_and_cite_workflows_build_native_aot_image(self) -> None:
        cases = (
            (".github/workflows/client-lanes.yml", "Build the server image", False),
            (".github/workflows/cite-evidence-report.yml", "Build Honua Server image", True),
        )
        for rel_path, step_name, expects_arch_cache in cases:
            with self.subTest(workflow=rel_path):
                block = self._extract_step_block((ROOT / rel_path).read_text(encoding="utf-8"), step_name)
                self.assertRegex(block, r"(?m)^\s+file:\s+docker/Dockerfile\.aot\s*$")
                self.assertNotRegex(block, r"(?m)^\s+file:\s+\./Dockerfile\s*$")
                self.assertRegex(block, r"(?m)^\s+timeout-minutes:\s+\d+\s*$")
                self.assertNotIn("honua-jit-", block)
                self.assertRegex(block, r"(?m)^\s+provenance:\s+false\s*$")
                self.assertRegex(block, r"(?m)^\s+sbom:\s+false\s*$")
                if expects_arch_cache:
                    self.assertIn("buildcache:honua-aot-${{ runner.arch == 'ARM64' && 'arm64' || 'amd64' }}", block)
                    self.assertIn("buildcache:honua-aot-{0},mode=max", block)
                    self.assertIn("platforms: linux/${{ runner.arch == 'ARM64' && 'arm64' || 'amd64' }}", block)
                else:
                    self.assertRegex(block, r"(?m)^\s+cache-from:.*buildcache:honua-aot-amd64\b")
        compose = (ROOT / "docker/client-compat/compose.yml").read_text(encoding="utf-8")
        self.assertRegex(compose, r"(?m)^\s+dockerfile:\s+docker/Dockerfile\.aot\s*$")
        self.assertNotIn("non-AOT .NET 10 app", compose)

    @staticmethod
    def _extract_step_block(workflow_text: str, step_name: str) -> str:
        lines = workflow_text.splitlines()
        marker = f"- name: {step_name}"
        start = next(i for i, line in enumerate(lines) if line.lstrip() == marker)
        indent = len(lines[start]) - len(lines[start].lstrip())
        end = len(lines)
        for index in range(start + 1, len(lines)):
            stripped = lines[index].lstrip()
            if stripped and not stripped.startswith("#"):
                cur_indent = len(lines[index]) - len(stripped)
                if cur_indent < indent or (cur_indent == indent and stripped.startswith("- ")):
                    end = index
                    break
        return "\n".join(lines[start:end])

    def test_aot_parity_probes_cover_every_ga_capability(self) -> None:
        matrix = json.loads((ROOT / "docs/gis/data/capability-matrix.v1.json").read_text(encoding="utf-8"))
        ga_capabilities = {
            entry["key"]
            for entry in matrix["capabilities"]
            if (entry.get("maturity") or {}).get("implemented", 0) > 0
        }
        probes = aot_probes.build_probes(aot_probes.ParityConfig())
        covered = {cap for spec in probes for cap in spec.capabilities}
        exceptions = aot_probes.GA_CAPABILITY_FIXTURE_EXCEPTIONS
        self.assertEqual(covered & set(exceptions), set())
        self.assertEqual(ga_capabilities - covered - set(exceptions), set())
        self.assertTrue(all(isinstance(reason, str) and reason.strip() for reason in exceptions.values()))
        self.assertEqual(len(probes), len({spec.name for spec in probes}))
        for spec in probes:
            if not spec.capabilities:
                continue
            self.assertIsInstance(spec.expected_status, int, f"{spec.name} must assert a single HTTP status")
            self.assertNotIn(spec.expected_status, (401, 402), f"{spec.name} must not pass on 401 or 402")
            self.assertNotEqual(spec.validator, "error_envelope", f"{spec.name} must not pass on an error envelope")
            if spec.category == "ga_capability":
                self.assertEqual(spec.expected_status, 200, f"{spec.name} must assert HTTP 200")

    def test_aot_parity_ga_validators_reject_error_envelopes_and_500(self) -> None:
        error_body = b'{"error":{"code":402,"message":"Payment Required"}}'
        for spec in aot_probes.build_probes(aot_probes.ParityConfig()):
            if spec.category != "ga_capability":
                continue
            with self.subTest(probe=spec.name):
                self.assertFalse(aot_probes.validate_reply(
                    spec, aot_probes.HttpReply(200, {"content-type": "application/json"}, error_body, 1.0)
                )[0])
                self.assertFalse(aot_probes.validate_reply(
                    spec, aot_probes.HttpReply(500, {"content-type": "application/json"}, b'{"title":"Error"}', 1.0)
                )[0])


if __name__ == "__main__":
    unittest.main()
