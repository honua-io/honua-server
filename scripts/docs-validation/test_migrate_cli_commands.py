#!/usr/bin/env python3
"""Offline tests for the documented honua-migrate command check."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import migrate_cli_commands as commands  # noqa: E402

GUIDE = """Install from `https://github.com/honua-io/honua-migrate/releases/download/honua-migrate-v0.10.1/x.whl`.

```bash
honua-migrate services geoserver apply \\
  --plan geoserver-plan.json \\
  --acknowledge-apply
honua-migrate reconcile compare --run geoserver-run.json
```

<!-- migrate-cli: unreleased -->
```bash
honua-migrate services geoserver apply --run-out run.json
```

List jobs with `honua-migrate services geoserver list --honua-url "$HONUA_URL"`.
"""


class DocumentedCommandTests(unittest.TestCase):
    def test_documented_commands_JoinContinuationsAndSkipUnreleasedBlocks(self):
        found = commands.documented_commands({"guide.md": GUIDE})

        self.assertEqual(
            [(("services", "geoserver", "apply"), ("--plan", "--acknowledge-apply")),
             (("reconcile", "compare"), ("--run",)),
             (("services", "geoserver", "list"), ("--honua-url",))],
            [(command.path, command.options) for command in found])

    def test_problems_for_OptionTheSubcommandLacks_IsReported(self):
        command = commands.parse_command("guide.md", "honua-migrate reconcile compare --run geoserver-run.json")

        self.assertEqual(["guide.md: `honua-migrate reconcile compare` has no option --run"],
                         commands.problems_for(command, "Usage: honua-migrate reconcile compare RUN --output --run-out"))

    def test_problems_for_UnknownSubcommand_IsReported(self):
        command = commands.parse_command("guide.md", "honua-migrate services arcgis discover URL")

        self.assertEqual(["guide.md: `honua-migrate services arcgis discover` is not a command in the pinned CLI"],
                         commands.problems_for(command, None))

    def test_pinned_versions_ReadsEveryReleaseUrl(self):
        self.assertEqual({"0.10.1"}, commands.pinned_versions({"guide.md": GUIDE}))


if __name__ == "__main__":
    unittest.main()
