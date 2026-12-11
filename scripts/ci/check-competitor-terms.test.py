#!/usr/bin/env python3
"""Checks for the competitor-terms ratchet."""
import importlib.util
import io
import json
from contextlib import redirect_stdout
from pathlib import Path
import subprocess
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location(
    "competitor_terms", Path(__file__).with_name("check-competitor-terms.py"))
checker = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(checker)
POLICY = Path(__file__).with_name("competitor-terms.v1.json")


class CompetitorTermsTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        subprocess.run(["git", "init", "-q", str(self.root)], check=True)
        self.baseline = self.root / "baseline.json"

    def tearDown(self):
        self.directory.cleanup()

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        subprocess.run(["git", "-C", str(self.root), "add", name], check=True)

    def run_check(self, *extra):
        output = io.StringIO()
        with redirect_stdout(output):
            status = checker.main(["--root", str(self.root), "--policy", str(POLICY),
                                   "--baseline", str(self.baseline), *extra])
        return status, output.getvalue()

    def test_new_competitor_name_in_prose_fails(self):
        self.write("docs/tiles.md", "Honua serves Mapbox Vector Tiles.\n")
        status, output = self.run_check()
        self.assertEqual(1, status)
        self.assertIn("docs/tiles.md:1: 'Mapbox' (mapbox)", output)

    def test_identifier_with_competitor_prefix_fails(self):
        self.write("src/Palettes.cs", "public static ColorPalette CartoBold { get; }\n")
        self.assertEqual(1, self.run_check()[0])

    def test_wire_identifiers_and_package_names_pass(self):
        self.write("src/Styles.cs", "\n".join([
            'const string GlStyle = "application/vnd.mapbox.style+json";',
            'const string Mvt = "application/vnd.mapbox-vector-tile";',
            'var encoding = "mapbox-style";',
            'Type = "mapbox-terrain-rgb";',
            'import { VectorTile } from "@mapbox/vector-tile";',
            'import mapbox_vector_tile',
            'client.GetAsync("/ogc/styles/x?f=mapbox");',
            'encoding: "mapbox",',
        ]) + "\n")
        status, output = self.run_check()
        self.assertEqual(0, status, output)

    def test_capitalised_style_name_in_prose_is_not_the_wire_id(self):
        self.write("docs/styles.md", "Returns Mapbox-style JSON.\n")
        self.assertEqual(1, self.run_check()[0])

    def test_ordinary_words_are_not_competitor_names(self):
        self.write("docs/notes.md", "Cartography and cartesian axes; the user felt the hexagon grid helped.\n")
        self.assertEqual(0, self.run_check()[0])

    def test_baseline_allows_known_uses_but_not_more(self):
        self.write("docs/legacy.md", "Mapbox here.\n")
        self.assertEqual(0, self.run_check("--write-baseline")[0])
        self.assertEqual({"docs/legacy.md": 1}, json.loads(self.baseline.read_text())["files"])
        self.assertEqual(0, self.run_check()[0])
        self.write("docs/legacy.md", "Mapbox here.\nAnd MapTiler there.\n")
        self.assertEqual(1, self.run_check()[0])

    def test_lowered_file_reports_a_stale_baseline_without_failing(self):
        self.baseline.write_text(json.dumps({"version": 1, "files": {"docs/old.md": 2}}))
        self.write("docs/old.md", "neutral prose\n")
        status, output = self.run_check()
        self.assertEqual(0, status)
        self.assertIn("below their baseline", output)

    def test_repository_has_no_new_competitor_names(self):
        repository = Path(__file__).resolve().parents[2]
        output = io.StringIO()
        with redirect_stdout(output):
            status = checker.main(["--root", str(repository)])
        self.assertEqual(0, status, output.getvalue())


if __name__ == "__main__":
    unittest.main()
