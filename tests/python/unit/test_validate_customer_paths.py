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


class ValidateCustomerPathsTests(unittest.TestCase):
    def _run_scenario(self, scenario: str, *, fail_tool: str | None = None) -> tuple[subprocess.CompletedProcess[str], str]:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            fake_bin = root / "bin"
            fake_bin.mkdir()
            log = root / "docker.log"
            samples = root / "honua-samples" / "samples" / "gp-local-dev"
            samples.mkdir(parents=True)
            _write_executable(samples / "submit-buffer.sh", "#!/bin/sh\necho successful\n")

            _write_executable(
                fake_bin / "docker",
                f"""#!/bin/sh
printf 'project=%s %s\\n' "${{COMPOSE_PROJECT_NAME:-}}" "$*" >> "{log}"
if [ "$2" = "ps" ]; then
  echo "container-1"
fi
exit 0
""",
            )
            _write_executable(
                fake_bin / "python3",
                f"""#!/bin/sh
if [ "$2" = "port" ]; then
  echo "18080"
  exit 0
fi
if [ "$2" = "wait" ]; then
  if [ "{fail_tool or ''}" = "wait" ]; then
    exit 1
  fi
  exit 0
fi
echo "abcdef"
""",
            )
            _write_executable(
                fake_bin / "curl",
                f"""#!/bin/sh
if [ "{fail_tool or ''}" = "curl" ]; then
  exit 22
fi
echo '{{"links":[1],"collections":[1,2],"layers":[1,2],"features":[1]}}'
""",
            )
            _write_executable(fake_bin / "bash", "#!/bin/sh\nif [ \"$1\" = \"-c\" ]; then exec /bin/bash \"$@\"; fi\nexit 0\n")

            env = {
                **os.environ,
                "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}",
                "HONUA_SAMPLES_ROOT": str(root / "honua-samples"),
            }
            proc = subprocess.run(
                ["/bin/bash", str(SCRIPT), scenario],
                env=env,
                capture_output=True,
                text=True,
                timeout=15,
            )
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


if __name__ == "__main__":
    unittest.main()
