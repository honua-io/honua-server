#!/usr/bin/env python3
"""Keep .NET builds inside the runner quota and advisory pull request lanes off the heavy pool."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOWS = ROOT / ".github/workflows"


class DotnetProcessorBudgetTests(unittest.TestCase):
    ACTION = ROOT / ".github/actions/setup-dotnet-ci"

    def bound(self, quotas, configured=""):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "cgroup"
            for name, quota in quotas:
                path = path / name
                path.mkdir(parents=True)
                (path / "cpu.max").write_text(quota + "\n")
            (root / "self").write_text("0::/" + "/".join(name for name, _ in quotas) + "\n")
            output = root / "environment"
            output.touch()
            subprocess.run(["bash", str(self.ACTION / "bound-dotnet-processors.sh")], check=True, capture_output=True,
                           env={"PATH": os.environ["PATH"], "GITHUB_ENV": str(output), "DOTNET_PROCESSOR_COUNT": configured,
                                "HONUA_CGROUP_ROOT": str(root / "cgroup"), "HONUA_CGROUP_FILE": str(root / "self")})
            return output.read_text().strip()

    def test_build_uses_the_smallest_quota_of_the_runner_and_its_parents(self):
        parent_limited = [("user.slice", "max 100000"), ("user-1.slice", "800000 100000"), ("job", "max 100000")]
        self.assertEqual(self.bound(parent_limited), "DOTNET_PROCESSOR_COUNT=8")
        self.assertEqual(self.bound([("a", "800000 100000"), ("b", "400000 100000")]), "DOTNET_PROCESSOR_COUNT=4")
        self.assertEqual(self.bound([("a", "50000 100000")]), "DOTNET_PROCESSOR_COUNT=1")

    def test_unlimited_runners_and_explicit_budgets_are_left_alone(self):
        self.assertEqual(self.bound([("a", "max 100000")]), "")
        self.assertEqual(self.bound([("a", "800000 100000")], configured="4"), "")

    def test_the_budget_applies_before_the_sdk_is_set_up(self):
        first = yaml.safe_load((self.ACTION / "action.yml").read_text())["runs"]["steps"][0]
        self.assertEqual(first["if"], "runner.environment == 'self-hosted'")
        self.assertIn("bound-dotnet-processors.sh", first["run"])


class AdvisoryLaneRoutingTests(unittest.TestCase):
    def test_pull_request_advisory_lanes_leave_the_heavy_pool_to_required_checks(self):
        contract = yaml.safe_load((WORKFLOWS / "mcp-client-contract.yml").read_text())["jobs"]["contract"]
        self.assertEqual(contract["runs-on"], "ubuntu-24.04")
        codeql = yaml.safe_load((WORKFLOWS / "codeql.yml").read_text())["jobs"]["analyze"]
        self.assertTrue(codeql["runs-on"].startswith(
            "${{ github.event_name != 'pull_request' && github.event_name != 'push' && "))


if __name__ == "__main__":
    unittest.main()
