from __future__ import annotations

import os
import subprocess
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[4]
CITE_DIR = REPO_ROOT / "scripts/conformance/cite"
SHARED = CITE_DIR / "lib/run-cite-wfs-legacy.sh"
WFS10 = CITE_DIR / "run-cite-wfs10-tests.sh"
WFS11 = CITE_DIR / "run-cite-wfs11-tests.sh"


def _parse_kv(output: str) -> dict[str, str]:
    result: dict[str, str] = {}
    for line in output.splitlines():
        if "=" in line:
            key, value = line.split("=", 1)
            result[key.strip()] = value.strip()
    return result


class WfsLegacyWrappersTests(unittest.TestCase):
    def test_bash_syntax_ok(self) -> None:
        for script in (SHARED, WFS10, WFS11):
            proc = subprocess.run(
                ["bash", "-n", str(script)], check=False, capture_output=True, text=True
            )
            self.assertEqual(0, proc.returncode, f"{script}: {proc.stderr}")

    def test_wfs10_and_wfs11_defaults_match_prior_contract(self) -> None:
        env = {k: v for k, v in os.environ.items() if not k.startswith("HONUA_CITE_WFS")}
        for script, expected in (
            (
                WFS10,
                {
                    "suite": "WFS 1.0",
                    "compose": "docker/cite/wfs10/compose.yml",
                    "results": "cite-wfs10-results",
                    "server_port": "8096",
                    "postgres_port": "5446",
                    "wfs_url": "http://localhost:8096/wfs?service=WFS&version=1.0.0&request=GetCapabilities",
                    "profile": "basic",
                },
            ),
            (
                WFS11,
                {
                    "suite": "WFS 1.1",
                    "compose": "docker/cite/wfs11/compose.yml",
                    "results": "cite-wfs11-results",
                    "server_port": "8097",
                    "postgres_port": "5447",
                    "wfs_url": "http://localhost:8097/wfs?service=WFS&version=1.1.0&request=GetCapabilities",
                    "profile": "basic",
                },
            ),
        ):
            proc = subprocess.run(
                [str(script), "--print-config"],
                env=env,
                cwd=REPO_ROOT,
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertEqual(expected, _parse_kv(proc.stdout))
            self.assertTrue((REPO_ROOT / expected["compose"]).is_file())

    def test_port_and_profile_overrides_respected(self) -> None:
        env = dict(os.environ)
        env["HONUA_CITE_WFS10_SERVER_PORT"] = "9196"
        env["HONUA_CITE_WFS10_POSTGRES_PORT"] = "6446"
        proc = subprocess.run(
            [str(WFS10), "--profile", "default", "--print-config"],
            env=env,
            cwd=REPO_ROOT,
            check=False,
            capture_output=True,
            text=True,
        )
        self.assertEqual(0, proc.returncode, proc.stderr)
        cfg = _parse_kv(proc.stdout)
        self.assertEqual("9196", cfg["server_port"])
        self.assertEqual("6446", cfg["postgres_port"])
        self.assertEqual("default", cfg["profile"])
        self.assertIn("http://localhost:9196/wfs?", cfg["wfs_url"])

    def test_help_and_unknown_option_exit_codes(self) -> None:
        for script in (WFS10, WFS11):
            help_proc = subprocess.run(
                [str(script), "--help"], check=False, capture_output=True, text=True
            )
            self.assertEqual(0, help_proc.returncode)
            self.assertIn("--profile PROF", help_proc.stdout)

            bad_proc = subprocess.run(
                [str(script), "--bogus"], check=False, capture_output=True, text=True
            )
            self.assertEqual(1, bad_proc.returncode)
            self.assertIn("Unknown option", bad_proc.stdout)


if __name__ == "__main__":
    unittest.main()
