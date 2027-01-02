"""Regression tests for load-balancing and preflight polling in scale-test.sh."""
from __future__ import annotations

import os
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "scripts/scale/scale-test.sh"


def _extract_shell_func(path: Path, name: str) -> str:
    lines = path.read_text(encoding="utf-8").splitlines(keepends=True)
    start = next(idx for idx, line in enumerate(lines) if line.startswith(f"{name}() {{"))
    for idx in range(start + 1, len(lines)):
        if lines[idx].strip() == "}" and not lines[idx].startswith((" ", "\t")):
            return "".join(lines[start:idx + 1])
    raise AssertionError(f"Could not find end of function {name} in {path}")


def _write_executable(path: Path, body: str) -> None:
    path.write_text(body, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR)


class ScaleTestScriptTests(unittest.TestCase):
    def _run_func(self, func_names: tuple[str, ...], call: str, curl_body: str) -> subprocess.CompletedProcess[str]:
        with tempfile.TemporaryDirectory() as tmp:
            fake_bin = Path(tmp) / "bin"
            fake_bin.mkdir()
            _write_executable(fake_bin / "curl", curl_body)
            _write_executable(fake_bin / "sleep", "#!/bin/sh\nexit 0\n")
            funcs = "\n".join(_extract_shell_func(SCRIPT, name) for name in func_names)
            driver = f"""
set -euo pipefail
BASE_URL="http://scale.invalid"
ADMIN_API_KEY="fixture-key"
log_info() {{ echo "[INFO] $*"; }}
log_warn() {{ echo "[WARN] $*"; }}
log_error() {{ echo "[ERROR] $*" >&2; }}
{funcs}
{call}
"""
            env = {**os.environ, "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}"}
            return subprocess.run(["bash", "-c", driver], env=env, capture_output=True, text=True, timeout=15)

    def test_load_balancing_reads_x_instance_id_and_passes_for_multiple_instances(self) -> None:
        curl_body = """#!/bin/sh
state="${TMPDIR:-/tmp}/scale_lb_count.$$"
count=0
for arg in "$@"; do
  case "$arg" in
    X-Test-Request:*) count="${arg##* }" ;;
  esac
done
if [ $((count % 2)) -eq 0 ]; then
  printf 'HTTP/1.1 200 OK\\r\\nX-Instance-ID: 10.0.0.2:8080\\r\\n\\r\\n'
else
  printf 'HTTP/1.1 200 OK\\r\\nX-Instance-ID: 10.0.0.1:8080\\r\\n\\r\\n'
fi
"""
        proc = self._run_func(("test_load_balancing",), "test_load_balancing", curl_body)
        self.assertEqual(0, proc.returncode, proc.stdout + proc.stderr)
        self.assertIn("Detected 2 unique instances", proc.stdout)

    def test_load_balancing_fails_when_only_one_instance_responds(self) -> None:
        curl_body = "#!/bin/sh\nprintf 'HTTP/1.1 200 OK\\r\\nX-Instance-ID: 10.0.0.1:8080\\r\\n\\r\\n'\n"
        proc = self._run_func(("test_load_balancing",), "test_load_balancing", curl_body)
        self.assertNotEqual(0, proc.returncode)
        self.assertIn("Only 1 unique instance", proc.stderr)

    def test_load_balancing_fails_when_header_missing(self) -> None:
        curl_body = "#!/bin/sh\nprintf 'HTTP/1.1 200 OK\\r\\nContent-Type: text/plain\\r\\n\\r\\n'\n"
        proc = self._run_func(("test_load_balancing",), "test_load_balancing", curl_body)
        self.assertNotEqual(0, proc.returncode)
        self.assertIn("X-Instance-ID", proc.stderr)

    def test_load_balancing_uses_final_upstream_on_failover_header(self) -> None:
        curl_body = """#!/bin/sh
count=0
for arg in "$@"; do
  case "$arg" in
    X-Test-Request:*) count="${arg##* }" ;;
  esac
done
if [ $((count % 2)) -eq 0 ]; then
  printf 'HTTP/1.1 200 OK\\r\\nX-Instance-ID: 10.0.0.1:8080, 10.0.0.2:8080\\r\\n\\r\\n'
else
  printf 'HTTP/1.1 200 OK\\r\\nX-Instance-ID: 10.0.0.2:8080\\r\\n\\r\\n'
fi
"""
        proc = self._run_func(("test_load_balancing",), "test_load_balancing", curl_body)
        self.assertNotEqual(0, proc.returncode)
        self.assertIn("Only 1 unique instance", proc.stderr)

    def test_get_preflight_flag_returns_unavailable_on_error_bodies(self) -> None:
        for body in (
            "<html><body>502 Bad Gateway</body></html>",
            '{"error":"unauthorized"}',
            '{"status":500}',
        ):
            with self.subTest(body=body):
                curl_body = f"#!/bin/sh\nprintf '%s' '{body}'\n"
                proc = self._run_func(("get_preflight_flag",), "get_preflight_flag", curl_body)
                self.assertEqual(0, proc.returncode, proc.stderr)
                self.assertEqual("unavailable", proc.stdout.strip())

    def test_get_preflight_flag_preserves_false_and_true(self) -> None:
        for expected in ("false", "true"):
            with self.subTest(expected=expected):
                curl_body = f"#!/bin/sh\nprintf '{{\"readyForCoordinatedDeploy\":{expected}}}'\n"
                proc = self._run_func(("get_preflight_flag",), "get_preflight_flag", curl_body)
                self.assertEqual(0, proc.returncode, proc.stderr)
                self.assertEqual(expected, proc.stdout.strip())

    def test_wait_for_preflight_state_retries_past_transient_errors(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            counter = Path(tmp) / "count"
            curl_body = f"""#!/bin/sh
n=0
if [ -f "{counter}" ]; then n=$(cat "{counter}"); fi
n=$((n + 1))
echo "$n" > "{counter}"
case "$n" in
  1) printf '<html>503 Service Unavailable</html>' ;;
  2) printf '{{"error":"temporary"}}' ;;
  *) printf '{{"readyForCoordinatedDeploy":true}}' ;;
esac
"""
            proc = self._run_func(
                ("get_preflight_flag", "wait_for_preflight_state"),
                'wait_for_preflight_state "true" 5 0',
                curl_body,
            )
            self.assertEqual(0, proc.returncode, proc.stdout + proc.stderr)
            self.assertEqual("3", counter.read_text(encoding="utf-8").strip())


if __name__ == "__main__":
    unittest.main()
