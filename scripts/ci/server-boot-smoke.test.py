#!/usr/bin/env python3
"""Exercise the real smoke script with mocked external processes."""
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("server-boot-smoke.sh").resolve()

DOCKER = r'''#!/usr/bin/env bash
case "$1" in
  run) echo "$*" > "$MOCK_ROOT/docker-run"; exit 0 ;;
  image|rm) exit 0 ;;
  inspect) echo true; exit 0 ;;
  logs) echo 'PostgreSQL init process complete; ready for start up.'; exit 0 ;;
  exec)
    if [[ "$3" == pg_isready ]]; then
      count=$(cat "$MOCK_ROOT/probes" 2>/dev/null || echo 0)
      count=$((count + 1)); echo "$count" > "$MOCK_ROOT/probes.next"
      mv "$MOCK_ROOT/probes.next" "$MOCK_ROOT/probes"
      [[ "$READY_AFTER" != never && "$count" -ge "$READY_AFTER" ]]
      exit $?
    fi
    [[ "$*" != *'SELECT count'* ]] || echo 2
    exit 0 ;;
esac
exit 1
'''


class BootSmokeReadinessTests(unittest.TestCase):
    def run_smoke(self, ready_after, **settings):
        # The never-ready case kills the probe loop mid-probe; a mock docker
        # exec can still write its counter while the directory is removed.
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            (root / "server.dll").touch()
            commands = {
                "docker": DOCKER,
                "dotnet": '#!/usr/bin/env bash\nexec "$HONUA_FIXTURE_PYTHON" "$HONUA_FIXTURE_READY_SERVER"\n',
                "curl": '#!/usr/bin/env bash\necho Ready\n',
                "timeout": '#!/usr/bin/env bash\nif [[ "$2" == bash ]]; then shift; exec /usr/bin/timeout 0.7s "$@"; fi\nshift; exec "$@"\n',
                "sleep": '#!/usr/bin/env bash\nexec /bin/sleep 0.01\n',
            }
            for name, body in commands.items():
                path = root / name
                path.write_text(body)
                path.chmod(0o755)
            environment = dict(os.environ, PATH=f"{root}:{os.environ['PATH']}",
                               MOCK_ROOT=str(root), READY_AFTER=str(ready_after),
                               HONUA_PR_GATE_POSTGIS_IMAGE="mock-postgis",
                               HONUA_SERVER_BOOT_SMOKE_DLL=str(root / "server.dll"),
                               HONUA_FIXTURE_PYTHON=sys.executable,
                               HONUA_FIXTURE_READY_SERVER=str(SCRIPT.parent / "fixtures/ready-server.py"),
                               HONUA_FIXTURE_STARTED_FILE=str(root / "server-started"),
                               HONUA_SERVER_BOOT_SMOKE_PORT="0",
                               HONUA_PR_GATE_POSTGRES_PORT="0",
                               HONUA_SERVER_BOOT_SMOKE_LOG=str(root / "server.log"),
                               HONUA_SERVER_BOOT_SMOKE_DB_LOG=str(root / "db.log"))
            environment = {name: value for name, value in (environment | settings).items() if value is not None}
            result = subprocess.run(["bash", str(SCRIPT)], env=environment,
                                    capture_output=True, text=True, timeout=5)
            self.docker_run = (root / "docker-run").read_text() if (root / "docker-run").exists() else ""
            return result, int((root / "probes").read_text()), (root / "server-started").exists()

    def test_interrupted_probe_preserves_last_completed_count(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "probes").write_text("1\n")
            interrupted_docker = DOCKER.replace(
                'case "$1" in',
                'echo() { kill -TERM "$$"; }\ncase "$1" in',
            )
            result = subprocess.run(
                ["bash", "-c", interrupted_docker, "docker", "exec", "db", "pg_isready"],
                env=dict(os.environ, MOCK_ROOT=str(root), READY_AFTER="never"),
                capture_output=True, text=True, timeout=5,
            )
            self.assertNotEqual(0, result.returncode)
            self.assertEqual("1\n", (root / "probes").read_text())

    def test_delayed_readiness_retries_before_starting_server(self):
        result, probes, started = self.run_smoke(3)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(3, probes)
        self.assertIn("readiness is Ready", result.stdout)

    def test_never_ready_fails_without_starting_server(self):
        result, probes, started = self.run_smoke("never")
        self.assertNotEqual(0, result.returncode)
        self.assertGreater(probes, 1)
        self.assertFalse(started)
        self.assertIn("PostGIS sidecar did not expose", result.stderr)
        self.assertIn("PostGIS sidecar log", result.stderr)

    def test_ci_run_passes_while_another_gate_holds_the_usual_ports(self):
        for port in (5000, 5432):
            listener = socket.socket()
            self.addCleanup(listener.close)
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                listener.bind(("127.0.0.1", port))
                listener.listen()
            except OSError:
                pass  # The port is in use already, which is what this test needs.
        result, _, _ = self.run_smoke(1, CI="true", HONUA_SERVER_BOOT_SMOKE_PORT=None, HONUA_PR_GATE_POSTGRES_PORT=None)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertRegex(self.docker_run, r"--publish 127\.0\.0\.1:\d+:5432 ")
        self.assertNotIn(":5432:5432", self.docker_run)

    def test_immediate_readiness_needs_one_probe(self):
        result, probes, started = self.run_smoke(1)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(1, probes)


if __name__ == "__main__":
    unittest.main()
