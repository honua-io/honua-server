#!/usr/bin/env python3
"""Exercise apt-get update retries with simulated mirror-sync failures."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "docker/runtime/apt-update-retry.sh"
APT_GET = r'''#!/bin/sh
set -eu
printf '%s\n' "$*" >> "$MOCK_STATE/calls"
attempt=$(wc -l < "$MOCK_STATE/calls")
test ! -e "$HONUA_APT_LISTS_DIR/partial/stale-packages"
if [ "$MOCK_MODE" = exhausted ] || { [ "$MOCK_MODE" = recover ] && [ "$attempt" -eq 1 ]; }; then
    mkdir -p "$HONUA_APT_LISTS_DIR/partial"
    touch "$HONUA_APT_LISTS_DIR/partial/stale-packages"
    touch "$HONUA_APT_LISTS_DIR/security.ubuntu.com_InRelease"
    echo 'E: Failed to fetch Packages.gz  File has unexpected size. Mirror sync in progress?' >&2
    exit 100
fi
'''


class AptUpdateRetryTests(unittest.TestCase):
    def run_retry(self, mode, lists_dir_override=None, extra_args=()):
        with tempfile.TemporaryDirectory() as directory:
            state = Path(directory)
            lists_dir = state / "lists"
            lists_dir.mkdir()
            for name, body in {
                "apt-get": APT_GET,
                "sleep": '#!/bin/sh\nprintf "%s\\n" "$1" >> "$MOCK_STATE/delays"\n',
            }.items():
                command = state / name
                command.write_text(body, encoding="utf-8")
                command.chmod(0o755)
            env = dict(
                os.environ,
                PATH=f"{state}:{os.environ['PATH']}",
                MOCK_STATE=str(state),
                MOCK_MODE=mode,
                HONUA_APT_LISTS_DIR=str(lists_dir) if lists_dir_override is None else lists_dir_override,
            )
            result = subprocess.run(
                ["sh", str(SCRIPT), *extra_args],
                env=env,
                text=True,
                capture_output=True,
                timeout=5,
            )
            calls_file = state / "calls"
            calls = calls_file.read_text(encoding="utf-8").splitlines() if calls_file.exists() else []
            delays_file = state / "delays"
            delays = delays_file.read_text(encoding="utf-8").splitlines() if delays_file.exists() else []
            remaining = list(lists_dir.rglob("*")) if lists_dir.exists() else []
            return result, calls, delays, remaining

    def test_first_attempt_success_does_not_sleep(self):
        result, calls, delays, _ = self.run_retry("success", extra_args=("-qq",))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(["update -o Acquire::Retries=3 -qq"], calls)
        self.assertEqual([], delays)

    def test_mirror_sync_failure_clears_stale_lists_and_recovers(self):
        result, calls, delays, remaining = self.run_retry("recover")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(2, len(calls))
        self.assertEqual(["5"], delays)
        self.assertEqual([], remaining)

    def test_exhausted_retries_propagate_last_exit_code(self):
        result, calls, delays, remaining = self.run_retry("exhausted")
        self.assertEqual(100, result.returncode)
        self.assertEqual(3, len(calls))
        self.assertEqual(["5", "10"], delays)
        self.assertEqual([], remaining)

    def test_unsafe_lists_directory_fails_closed_without_running_apt(self):
        for unsafe in ("/", ""):
            with self.subTest(lists_dir=unsafe):
                result, calls, delays, _ = self.run_retry("success", lists_dir_override=unsafe)
                self.assertEqual(2, result.returncode)
                self.assertEqual([], calls)
                self.assertEqual([], delays)

    def test_serving_dockerfiles_retry_apt_updates(self):
        for relative in ("Dockerfile", "docker/Dockerfile.aot"):
            content = (ROOT / relative).read_text(encoding="utf-8")
            with self.subTest(dockerfile=relative):
                self.assertGreaterEqual(content.count("sh docker/runtime/apt-update-retry.sh"), 2)
                self.assertIn("docker/runtime/apt-update-retry.sh", content)


if __name__ == "__main__":
    unittest.main()
