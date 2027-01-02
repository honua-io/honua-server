#!/usr/bin/env python3
"""Unit tests for check-scripts-python-tests.py and validate-normalization-contract.sh."""

from __future__ import annotations

import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "scripts/ci/check-scripts-python-tests.py"
SPEC = importlib.util.spec_from_file_location("check_scripts_python_tests", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
CHECKER = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = CHECKER
SPEC.loader.exec_module(CHECKER)


def write_allowlist(path: Path, *, non_test: dict[str, str] | None = None, unwired: dict[str, str] | None = None) -> Path:
    path.write_text(
        json.dumps(
            {
                "schema": CHECKER.DEFAULT_SCHEMA,
                "non_test_files": non_test or {},
                "unwired_tests": unwired or {},
            }
        ),
        encoding="utf-8",
    )
    return path


def make_repo(tmp: Path) -> Path:
    (tmp / "scripts/ci/sub").mkdir(parents=True)
    (tmp / ".github/workflows").mkdir(parents=True)
    (tmp / "scripts/ci/test_wired.py").write_text("import unittest\nclass T(unittest.TestCase):\n    def test_ok(self): pass\n", encoding="utf-8")
    (tmp / ".github/workflows/ci.yml").write_text(
        "jobs:\n  t:\n    steps:\n      - run: python3 scripts/ci/test_wired.py\n",
        encoding="utf-8",
    )
    return tmp


class ScriptsPythonTestRatchetTests(unittest.TestCase):
    def test_current_repo_passes_ratchet(self) -> None:
        ok, lines = CHECKER.check_repo(ROOT, ROOT / CHECKER.DEFAULT_ALLOWLIST)
        self.assertTrue(ok, "\n".join(lines))

    def test_new_unreferenced_test_fails(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = make_repo(Path(raw))
            (repo / "scripts/ci/test_new_dead.py").write_text("def test_x(): pass\n", encoding="utf-8")
            allowlist = write_allowlist(repo / "allowlist.json")
            ok, lines = CHECKER.check_repo(repo, allowlist)
            self.assertFalse(ok)
            self.assertIn("scripts/ci/test_new_dead.py", "\n".join(lines))

    def test_commented_reference_does_not_wire_test(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = make_repo(Path(raw))
            (repo / "scripts/ci/test_commented.py").write_text("def test_x(): pass\n", encoding="utf-8")
            (repo / ".github/workflows/ci.yml").write_text(
                "jobs:\n  t:\n    steps:\n      - run: |\n          python3 scripts/ci/test_wired.py\n          # python3 scripts/ci/test_commented.py\n",
                encoding="utf-8",
            )
            allowlist = write_allowlist(repo / "allowlist.json")
            ok, lines = CHECKER.check_repo(repo, allowlist)
            self.assertFalse(ok)
            self.assertIn("scripts/ci/test_commented.py", "\n".join(lines))

    def test_discover_boundary_and_pattern_are_strict(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = make_repo(Path(raw))
            (repo / "scripts/ci/sub/test_nested.py").write_text("def test_n(): pass\n", encoding="utf-8")
            (repo / "scripts/ci/test_root_unmatched.py").write_text("def test_r(): pass\n", encoding="utf-8")
            (repo / ".github/workflows/ci.yml").write_text(
                "jobs:\n  t:\n    steps:\n      - run: python3 -m unittest discover -s scripts/ci/sub -p 'test_*.py'\n",
                encoding="utf-8",
            )
            allowlist = write_allowlist(repo / "allowlist.json")
            _disc, dead = CHECKER.find_dead_tests(repo)
            self.assertNotIn("scripts/ci/sub/test_nested.py", dead)
            self.assertIn("scripts/ci/test_root_unmatched.py", dead)
            ok, _ = CHECKER.check_repo(repo, allowlist)
            self.assertFalse(ok)

    def test_reexported_test_module_is_wired(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = make_repo(Path(raw))
            (repo / "scripts/ci/test_helper_suite.py").write_text("import unittest\nclass H(unittest.TestCase):\n    def test_h(self): pass\n", encoding="utf-8")
            (repo / "scripts/ci/test_wired.py").write_text(
                "import unittest\nimport os\nfrom test_helper_suite import H  # noqa: F401\n",
                encoding="utf-8",
            )
            allowlist = write_allowlist(repo / "allowlist.json")
            ok, lines = CHECKER.check_repo(repo, allowlist)
            self.assertTrue(ok, "\n".join(lines))

    def test_stale_allowlist_entries_fail(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = make_repo(Path(raw))
            allowlist = write_allowlist(
                repo / "allowlist.json",
                unwired={"scripts/ci/test_wired.py": "already wired", "scripts/ci/test_gone.py": "deleted"},
                non_test={"scripts/ci/gone_helper.py": "deleted"},
            )
            ok, lines = CHECKER.check_repo(repo, allowlist)
            self.assertFalse(ok)
            msg = "\n".join(lines)
            self.assertIn("Stale unwired_tests", msg)
            self.assertIn("scripts/ci/test_wired.py", msg)
            self.assertIn("scripts/ci/test_gone.py", msg)
            self.assertIn("Stale non_test_files", msg)
            self.assertIn("scripts/ci/gone_helper.py", msg)

    def test_empty_discovery_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = Path(raw)
            (repo / "scripts").mkdir()
            allowlist = write_allowlist(repo / "allowlist.json")
            ok, lines = CHECKER.check_repo(repo, allowlist)
            self.assertFalse(ok)
            self.assertIn("expected > 0", "\n".join(lines))

    def test_filename_string_literal_does_not_wire_dead_test(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = make_repo(Path(raw))
            (repo / "scripts/ci/test_new_dead.py").write_text("def test_x(): pass\n", encoding="utf-8")
            (repo / "scripts/ci/test_wired.py").write_text(
                'MENTIONED = "scripts/ci/test_new_dead.py"\n',
                encoding="utf-8",
            )
            allowlist = write_allowlist(repo / "allowlist.json")
            ok, lines = CHECKER.check_repo(repo, allowlist)
            self.assertFalse(ok)
            self.assertIn("scripts/ci/test_new_dead.py", "\n".join(lines))

    def test_discover_recurses_into_importable_subpackage_only(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            repo = make_repo(Path(raw))
            pkg = repo / "scripts/ci/pkg"
            pkg.mkdir()
            (pkg / "__init__.py").write_text("", encoding="utf-8")
            (pkg / "test_in_pkg.py").write_text("def test_p(): pass\n", encoding="utf-8")
            (repo / "scripts/ci/sub/test_no_init.py").write_text("def test_n(): pass\n", encoding="utf-8")
            (repo / ".github/workflows/ci.yml").write_text(
                "jobs:\n  t:\n    steps:\n      - run: python3 -m unittest discover -s scripts/ci -p 'test_*.py'\n",
                encoding="utf-8",
            )
            _disc, dead = CHECKER.find_dead_tests(repo)
            self.assertNotIn("scripts/ci/pkg/test_in_pkg.py", dead)
            self.assertIn("scripts/ci/sub/test_no_init.py", dead)

    def _ci_surface_answer(self, path: str) -> str:
        result = subprocess.run(
            ["bash", str(ROOT / "scripts/ci/pr-touches-ci-surface.sh"), "--paths"],
            input=path + "\n",
            text=True,
            capture_output=True,
            check=False,
        )
        return result.stdout.splitlines()[0]

    def test_pr_touches_ci_surface_covers_the_sources_that_router_fixtures_read(self) -> None:
        maps_runner = (ROOT / "scripts/conformance/ogc/run-ogc-maps-conformance-tests.sh").read_text(encoding="utf-8")
        maps_classes = re.findall(r"FullyQualifiedName~(\w+)", maps_runner)
        maps_sources = [
            str(path.relative_to(ROOT))
            for name in maps_classes
            for path in (ROOT / "tests/dotnet").glob(f"Honua.Protocols.OgcApi.*/**/{name}.cs")
        ]
        self.assertEqual(len(maps_sources), len(maps_classes))
        for path in (
            *maps_sources,
            "tests/dotnet/Honua.TestKit/DatumGridPostgresFixture.cs",
            "tests/dotnet/Honua.TestKit/GeoServerFixture.cs",
            "src/Honua.Core/Core/Features/Assets/WorkTaskContracts.cs",
            "tests/dotnet/Honua.Server.Tests/Features/FeatureStore/BranchVersioningOverlayReadScaleTests.cs",
            "tests/dotnet/Honua.Server.Tests/Features/StagedUploads/StagedUploadMemoryTests.cs",
            "tests/dotnet/Honua.Db.Postgres.Tests/Features/Raster/PostgresRasterStoreCatalogQueryTests.cs",
            "tests/dotnet/Honua.Server.Tests/Scale/CogReprojectionScaleTests.cs",
        ):
            with self.subTest(path=path):
                self.assertTrue((ROOT / path).is_file())
                self.assertEqual(self._ci_surface_answer(path), "ci_surface=true")
        self.assertEqual(
            self._ci_surface_answer("tests/dotnet/Honua.Server.Tests/Scale/HypotheticalNewScaleTests.cs"),
            "ci_surface=true",
        )
        self.assertEqual(self._ci_surface_answer("tests/dotnet/Honua.TestKit/MapServerFixture.cs"), "ci_surface=false")

    def test_pr_touches_ci_surface_covers_all_ratchet_inputs(self) -> None:
        paths = "\n".join(
            [
                "scripts/qualification/test_new_unwired.py",
                "scripts/docker/test_helper.sh",
                "docker/client-compat/docker-compose.yml",
                "docs/gis/data/capability-matrix.v1.json",
                "docs/gis/data/client-certification-fixture-expansion.v2.json",
            ]
        ) + "\n"
        for line in paths.splitlines():
            self.assertEqual(self._ci_surface_answer(line), "ci_surface=true", line)


class NormalizationNodeFailClosedTests(unittest.TestCase):
    def _run_without_node(self, *, ci: str | None, gha: str | None = None) -> subprocess.CompletedProcess[str]:
        with tempfile.TemporaryDirectory() as raw:
            bin_dir = Path(raw) / "bin"
            bin_dir.mkdir()
            # Provide python3 and standard shell utilities, explicitly omitting node.
            for tool in ("bash", "dirname", "pwd", "env", "python3"):
                resolved = shutil.which(tool)
                if resolved:
                    os.symlink(resolved, bin_dir / tool)
            # Provide a minimal stub python so we test the node branch quickly and deterministically.
            stub_py = bin_dir / "stub-python"
            stub_py.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
            stub_py.chmod(0o755)
            env = {
                "PATH": str(bin_dir),
                "HONUA_NORMALIZATION_PYTHON": str(stub_py),
                "HOME": raw,
            }
            if ci is not None:
                env["CI"] = ci
            if gha is not None:
                env["GITHUB_ACTIONS"] = gha
            return subprocess.run(
                ["bash", str(ROOT / "scripts/ci/validate-normalization-contract.sh")],
                cwd=ROOT,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )

    def test_missing_node_fails_closed_when_ci_true(self) -> None:
        result = self._run_without_node(ci="true")
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("Node.js is required", result.stderr)

    def test_missing_node_fails_closed_when_github_actions_true(self) -> None:
        result = self._run_without_node(ci=None, gha="true")
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("Node.js is required", result.stderr)

    def test_missing_node_skips_locally_when_ci_unset(self) -> None:
        result = self._run_without_node(ci=None)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("Skipping normalization mutation fixtures", result.stdout)


if __name__ == "__main__":
    unittest.main(verbosity=1)
