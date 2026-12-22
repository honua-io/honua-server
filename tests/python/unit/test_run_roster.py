#!/usr/bin/env python3
"""Regression checks for bounded-roster runner script hygiene."""

import ast
import json
from pathlib import Path
import re
import subprocess
import unittest


ROSTER = Path(__file__).resolve().parents[3] / "certification" / "bounded-roster"
RUNNER = ROSTER / "run-roster.sh"
COMPOSE = ROSTER / "compose.candidate.yml"


def extract_python_heredoc(text: str) -> tuple[str, str]:
    match = re.search(r"<<('?PY'?)\n(.*?)\nPY\n", text, re.DOTALL)
    if not match:
        raise AssertionError("Python heredoc not found in run-roster.sh")
    return match.group(1), match.group(2)


class RunRosterScriptTests(unittest.TestCase):
    def test_python_heredoc_is_quoted_and_uses_env(self) -> None:
        text = RUNNER.read_text(encoding="utf-8")
        delimiter, body = extract_python_heredoc(text)
        self.assertEqual(delimiter, "'PY'")
        ast.parse(body)
        self.assertIn('os.environ["IMAGE_CREATED"]', body)
        self.assertIn('os.environ["TAG"]', body)
        self.assertIn('os.environ["CUT_AT"]', body)
        self.assertIn('os.environ["ROSTER_HOME"]', body)
        self.assertRegex(body, r"""os\.environ\[["']EVIDENCE["']\]""")
        self.assertNotIn("$", body)

    def test_image_created_is_validated_as_rfc3339(self) -> None:
        text = RUNNER.read_text(encoding="utf-8")
        self.assertIn(
            '[[ "$IMAGE_CREATED" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?Z$ ]]',
            text,
        )

    def test_run_directory_is_private_and_containers_use_host_uid_gid(self) -> None:
        text = RUNNER.read_text(encoding="utf-8")
        self.assertNotIn("chmod -R a+rwX", text)
        self.assertIn('chmod 0700 "$ROSTER_RUN_DIR"', text)
        self.assertIn('chmod -R go-w "$ROSTER_RUN_DIR/assets"', text)
        self.assertIn('export ROSTER_UID_GID="$(id -u):$(id -g)"', text)
        self.assertIn('--user "$(id -u):$(id -g)"', text)
        self.assertIn('run --rm --user "$(id -u):$(id -g)"', text)

        # compose.candidate.yml uses a custom !reset tag, so inspect text cleanly via line lookup.
        compose_text = COMPOSE.read_text(encoding="utf-8")
        wire_section = compose_text.split("\n  wire:\n", 1)[1].split("\n  lane-python:\n", 1)[0]
        self.assertIn('user: "${ROSTER_UID_GID:?run through run-roster.sh}"', wire_section)

    def test_seed_service_that_stays_up_is_awaited_by_health(self) -> None:
        text = RUNNER.read_text(encoding="utf-8")
        self.assertRegex(text, r"up -d --wait --wait-timeout \d+ seed\b")
        self.assertNotRegex(text, r"\brun --rm seed\b")

    def test_raster_fixtures_store_payloads_through_the_schema_function(self) -> None:
        for path in sorted(ROSTER.rglob("*.sql")):
            with self.subTest(path=path.name):
                self.assertNotRegex(path.read_text(encoding="utf-8"), r"(?i)INSERT\s+INTO\s+honua\.raster_data\b")

    def test_every_governed_gdal_version_maps_to_its_lane_image(self) -> None:
        requirements = json.loads((ROSTER.parent / "client-protocol-requirements.v1.json").read_text(encoding="utf-8"))
        governed = {row["client_version"] for row in requirements["requirements"]
                    if row.get("client_lane") == "gdal"
                    and any(test_id.startswith("client-cert/") for test_id in row.get("test_ids") or ())}
        _, body = extract_python_heredoc(RUNNER.read_text(encoding="utf-8"))
        mapped = dict(re.findall(r'"([\d.]+)": lanes\["lanes"\]\["gdal-([\d.]+)"\]', body))
        self.assertTrue(governed)
        self.assertEqual({version: version for version in governed}, mapped)

    def test_runner_shell_syntax_is_valid(self) -> None:
        result = subprocess.run(["bash", "-n", str(RUNNER)], capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)


if __name__ == "__main__":
    unittest.main()
