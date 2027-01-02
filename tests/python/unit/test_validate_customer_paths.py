"""Regression tests for Compose cleanup traps in validate-customer-paths.sh."""
from __future__ import annotations

import os
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "scripts/examples/validate-customer-paths.sh"


def _write_executable(path: Path, body: str) -> None:
    path.write_text(body, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR)


def _stage_stubs(root: Path, fail_tool: str | None, fail_down_count: int = 0) -> tuple[Path, Path]:
    fake_bin = root / "bin"
    fake_bin.mkdir()
    log = root / "docker.log"
    down_count = root / "down.count"
    samples = root / "honua-samples" / "samples" / "gp-local-dev"
    samples.mkdir(parents=True)
    _write_executable(samples / "submit-buffer.sh", "#!/bin/sh\necho successful\n")
    _write_executable(
        fake_bin / "docker",
        f'#!/bin/sh\nprintf \'project=%s %s\\n\' "${{COMPOSE_PROJECT_NAME:-}}" "$*" >> "{log}"\n'
        'if [ "$2" = "ps" ]; then echo "container-1"; fi\n'
        f'case "$*" in\n  *"down --remove-orphans --volumes"*)\n'
        f'    n=0; [ -f "{down_count}" ] && n=$(cat "{down_count}"); n=$((n + 1)); echo "$n" > "{down_count}"\n'
        f'    if [ "$n" -le "{fail_down_count}" ]; then exit 1; fi ;;\nesac\nexit 0\n',
    )
    _write_executable(
        fake_bin / "python3",
        f'#!/bin/sh\nif [ "$2" = "port" ]; then echo "18080"; exit 0; fi\n'
        f'if [ "$2" = "wait" ]; then [ "{fail_tool or ""}" != "wait" ]; exit $?; fi\n'
        'echo "abcdef"\n',
    )
    _write_executable(
        fake_bin / "curl",
        f'#!/bin/sh\nif [ "{fail_tool or ""}" = "curl" ]; then exit 22; fi\n'
        'echo \'{"links":[1],"collections":[1,2],"layers":[1,2],"features":[1]}\'\n',
    )
    _write_executable(fake_bin / "bash", '#!/bin/sh\nif [ "$1" = "-c" ]; then exec /bin/bash "$@"; fi\nexit 0\n')
    return fake_bin, log


class ValidateCustomerPathsTests(unittest.TestCase):
    def _run_scenario(
        self, scenario: str, *, fail_tool: str | None = None, fail_down_count: int = 0
    ) -> tuple[subprocess.CompletedProcess[str], str]:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            fake_bin, log = _stage_stubs(root, fail_tool, fail_down_count)
            env = {
                **os.environ,
                "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}",
                "HONUA_SAMPLES_ROOT": str(root / "honua-samples"),
            }
            proc = subprocess.run(["/bin/bash", str(SCRIPT), scenario], env=env, capture_output=True, text=True, timeout=15)
            calls = log.read_text(encoding="utf-8") if log.exists() else ""
            return proc, calls

    def test_failed_scenarios_still_run_compose_down(self) -> None:
        for scenario, fail_tool, prefix in (
            ("stac-ops", "curl", "honua-examples-stac-"),
            ("mobile-offline", "curl", "honua-examples-mobile-"),
            ("gp-local-dev", "wait", "honua-examples-gp-"),
        ):
            with self.subTest(scenario=scenario):
                proc, calls = self._run_scenario(scenario, fail_tool=fail_tool)
                self.assertNotEqual(0, proc.returncode)
                down_lines = [line for line in calls.splitlines() if "down --remove-orphans --volumes" in line]
                self.assertEqual(1, len(down_lines), calls)
                self.assertIn(prefix, down_lines[0])

    def test_successful_scenario_runs_compose_down_once(self) -> None:
        proc, calls = self._run_scenario("stac-ops")
        self.assertEqual(0, proc.returncode, proc.stderr)
        down_lines = [line for line in calls.splitlines() if "down --remove-orphans --volumes" in line]
        self.assertEqual(1, len(down_lines), calls)

    def test_failed_explicit_teardown_is_retained_for_exit_trap_retry(self) -> None:
        proc, calls = self._run_scenario("stac-ops", fail_down_count=1)
        self.assertEqual(0, proc.returncode, proc.stderr)
        down_lines = [line for line in calls.splitlines() if "down --remove-orphans --volumes" in line]
        self.assertEqual(2, len(down_lines), calls)
        self.assertIn("EXIT trap will retry", proc.stderr)

    def test_repeated_teardown_failure_exits_nonzero(self) -> None:
        proc, calls = self._run_scenario("stac-ops", fail_down_count=2)
        self.assertNotEqual(0, proc.returncode)
        down_lines = [line for line in calls.splitlines() if "down --remove-orphans --volumes" in line]
        self.assertEqual(2, len(down_lines), calls)
        self.assertIn("Compose cleanup failed", proc.stderr)


if __name__ == "__main__":
    unittest.main()
