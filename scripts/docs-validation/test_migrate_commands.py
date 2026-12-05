#!/usr/bin/env python3
"""Regression checks for the honua-migrate guide smoke test, without installing the CLI."""
import unittest

import validate_migrate_commands as migrate


def box(title, rows):
    return "\n".join([f"╭─ {title} ───╮", *(f"│ {row} │" for row in rows), "╰──────╯"])


HELP = {
    (): box("Commands", ["plan   Create plans.", "services   Service commands."]),
    ("plan",): box("Commands", ["verify  Verify a plan."]),
    ("plan", "verify"): box("Options", ["--help  -h  <bool>"]),
    ("services",): box("Commands", ["geoservices-rest", "geoserver"]),
    ("services", "geoserver"): box("Commands", ["apply  Apply a plan.", "list"]),
    ("services", "geoserver", "apply"): box("Options", ["*  --honua-url  <str>", "   --acknowledge-apply  <bool>"]),
    ("services", "geoserver", "list"): box("Options", ["--honua-url  <str>"]),
}


def help_for(path):
    return HELP.get(path, "")


class MigrateGuideTests(unittest.TestCase):
    def test_documented_commands_resolve(self):
        guide = ("```bash\nhonua-migrate services geoserver apply \\\n  --honua-url \"$HONUA_URL\" \\\n"
                 "  --acknowledge-apply\nhonua-migrate plan verify plan.json\n```\n"
                 "List with `honua-migrate services geoserver list --honua-url \"$U\"`.\n")
        invocations = migrate.documented_invocations(guide)
        self.assertEqual(3, len(invocations))
        self.assertEqual([], migrate.check_invocations(invocations, help_for))

    def test_renamed_subcommand_fails(self):
        problems = migrate.check_invocations([["services", "arcgis", "discover", "x"]], help_for)
        self.assertEqual(1, len(problems))
        self.assertIn("no subcommand 'arcgis'", problems[0])

    def test_missing_option_fails(self):
        problems = migrate.check_invocations(
            [["services", "geoserver", "apply", "--honua-url=x", "--run-out", "run.json"]], help_for)
        self.assertEqual(["honua-migrate services geoserver apply: no option --run-out"], problems)

    def test_unknown_short_option_fails(self):
        problems = migrate.check_invocations([["plan", "verify", "-Z", "plan.json"]], help_for)
        self.assertEqual(["honua-migrate plan verify: no option -Z"], problems)

    def test_unreleased_fence_is_not_checked(self):
        guide = f"{migrate.UNRELEASED}\n```bash\nhonua-migrate services geoserver apply --run-out r.json\n```\n"
        self.assertEqual([], migrate.documented_invocations(guide))

    def test_guides_pin_one_release(self):
        url = ("https://github.com/honua-io/honua-migrate/releases/download/honua-migrate-v{0}"
               "/honua_migrate-{0}-py3-none-any.whl")
        self.assertEqual("0.10.1", migrate.pinned_version({"a": url.format("0.10.1"), "b": url.format("0.10.1")}))
        with self.assertRaisesRegex(ValueError, "one honua-migrate release"):
            migrate.pinned_version({"a": url.format("0.10.1"), "b": url.format("0.11.0")})

    def test_live_guides_pin_a_release(self):
        texts = {path: (migrate.ROOT / path).read_text() for path in migrate.GUIDES}
        self.assertRegex(migrate.pinned_version(texts), r"^\d+\.\d+\.\d+$")


if __name__ == "__main__":
    unittest.main()
