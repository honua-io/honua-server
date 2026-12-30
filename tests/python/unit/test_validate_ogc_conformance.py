"""Unit tests for fallback log.xml validation in scripts/conformance/ogc/validate-ogc-conformance.sh."""

from __future__ import annotations

import json
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
SCRIPT_PATH = REPO_ROOT / "scripts/conformance/ogc/validate-ogc-conformance.sh"
CORE_ENDPOINTS_PATH = REPO_ROOT / "src/Honua.Protocols/OgcApi/Features/CoreEndpoints.cs"
COMMON_URIS_PATH = REPO_ROOT / "src/Honua.Protocols/Ogc.Shared/Common/OgcConformanceUris.cs"

MAPPED_CLASSES = [
    "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
    "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/oas30",
    "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/html",
    "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson",
    "http://www.opengis.net/spec/ogcapi-features-2/1.0/conf/crs",
]

ALLOWLISTED_CLASSES = [
    "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/queryables",
    "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/filter",
    "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/features-filter",
    "http://www.opengis.net/spec/cql2/1.0/conf/basic-cql2",
    "http://www.opengis.net/spec/ogcapi-features-4/1.0/conf/create-replace-delete",
    "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/core",
    "http://honua.dev/spec/ogcapi-features/1.0/conf/ids-parameter",
]


def _render_log_xml(groups: list[tuple[str, int, int, int]]) -> str:
    lines = ["<log><message>Test groups", "==========="]
    for name, passed, failed, skipped in groups:
        lines.append(name)
        lines.append(f"Passed: {passed} | Failed: {failed} | Skipped: {skipped}")
    lines.append("</message></log>")
    return "\n".join(lines) + "\n"


def _run_validator(conforms_to: list[str], groups: list[tuple[str, int, int, int]]) -> subprocess.CompletedProcess[str]:
    with tempfile.TemporaryDirectory() as tmp:
        results_dir = Path(tmp) / "cite-results"
        session_dir = results_dir / "cite-session-001"
        session_dir.mkdir(parents=True)
        (results_dir / "conformance.json").write_text(json.dumps({"conformsTo": conforms_to}), encoding="utf-8")
        (session_dir / "log.xml").write_text(_render_log_xml(groups), encoding="utf-8")
        return subprocess.run(
            ["bash", str(SCRIPT_PATH), "--results", str(results_dir)],
            capture_output=True,
            text=True,
            check=False,
        )


def _extract_server_advertised_uris() -> list[str]:
    uri_re = re.compile(r'"(https?://(?:www\.opengis\.net|honua\.dev)/spec/[^"]+)"')
    core_text = CORE_ENDPOINTS_PATH.read_text(encoding="utf-8")
    common_text = COMMON_URIS_PATH.read_text(encoding="utf-8")
    uris = uri_re.findall(core_text) + uri_re.findall(common_text)
    return list(dict.fromkeys(uris))


class ValidateOgcConformanceTests(unittest.TestCase):
    def test_valid_mapped_and_allowlisted_classes_pass(self) -> None:
        proc = _run_validator(
            MAPPED_CLASSES + ALLOWLISTED_CLASSES,
            [("Core", 12, 0, 0), ("Coordinate Reference Systems by Reference", 4, 0, 0)],
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("validation passed", proc.stdout.lower())

    def test_mapped_group_with_zero_passed_fails(self) -> None:
        proc = _run_validator(
            MAPPED_CLASSES,
            [("Core", 12, 0, 0), ("Coordinate Reference Systems by Reference", 0, 0, 0)],
        )
        self.assertNotEqual(proc.returncode, 0, proc.stdout)
        self.assertIn("zero tests passed", proc.stderr.lower())

    def test_unknown_or_misspelled_conformance_class_fails(self) -> None:
        for unknown in (
            "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/cor",
            "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/gmlsf0",
        ):
            with self.subTest(unknown=unknown):
                proc = _run_validator(
                    [*MAPPED_CLASSES, unknown],
                    [("Core", 12, 0, 0), ("Coordinate Reference Systems by Reference", 4, 0, 0)],
                )
                self.assertNotEqual(proc.returncode, 0, proc.stdout)
                self.assertIn(unknown, proc.stderr)

    def test_mapped_group_with_failed_or_skipped_tests_fails(self) -> None:
        cases = (
            ("failed", [("Core", 12, 0, 0), ("Coordinate Reference Systems by Reference", 3, 1, 0)]),
            ("skipped", [("Core", 12, 0, 0), ("Coordinate Reference Systems by Reference", 3, 0, 1)]),
        )
        for label, groups in cases:
            with self.subTest(case=label):
                proc = _run_validator(MAPPED_CLASSES, groups)
                self.assertNotEqual(proc.returncode, 0, proc.stdout)

    def test_every_server_advertised_features_conformance_uri_is_accepted(self) -> None:
        advertised = _extract_server_advertised_uris()
        self.assertGreaterEqual(len(advertised), len(MAPPED_CLASSES))
        proc = _run_validator(
            advertised,
            [("Core", 12, 0, 0), ("Coordinate Reference Systems by Reference", 4, 0, 0)],
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)


if __name__ == "__main__":
    unittest.main()
