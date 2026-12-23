from __future__ import annotations

import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[4]
CITE_DIR = REPO_ROOT / "scripts/conformance/cite"
PARSER = CITE_DIR / "parse_legacy_cite_results.py"
GATE_LIB = CITE_DIR / "lib/cite-result-gate.sh"

LEGACY_RUNNER_NAMES = (
    "run-cite-wfs20-tests.sh",
    "run-cite-wcs20-tests.sh",
    "run-cite-gml32-tests.sh",
    "run-cite-gpkg12-tests.sh",
    "run-cite-kml22-tests.sh",
    "run-cite-wms-tests.sh",
    "run-cite-wmts-tests.sh",
    "run-cite-tests.sh",
    "run-cite-tiles-tests.sh",
)


def _testng_xml(counts: tuple[int, int, int, int] = (5, 5, 0, 0)) -> str:
    total, passed, failed, skipped = counts
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        f'<testng-results total="{total}" passed="{passed}" failed="{failed}" skipped="{skipped}">\n'
        "</testng-results>\n"
    )


def _wfs20_xml(counts: tuple[int, int, int, int] = (5, 5, 0, 0), status: str = "COMPLIANT") -> str:
    total, passed, failed, skipped = counts
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        "<testReport><summary>"
        f"<testsRun>{total}</testsRun><testsPassed>{passed}</testsPassed>"
        f"<testsFailed>{failed}</testsFailed><testsSkipped>{skipped}</testsSkipped>"
        f"</summary><status>{status}</status></testReport>\n"
    )


def _wcs20_xml(counts: tuple[int, int, int, int, int] = (4, 4, 0, 0, 0)) -> str:
    total, passed, failed, skipped, canttell = counts
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        "<testReport><summary>"
        f"<testsRun>{total}</testsRun><testsPassed>{passed}</testsPassed>"
        f"<testsFailed>{failed}</testsFailed><testsSkipped>{skipped}</testsSkipped>"
        f"<testsCantTell>{canttell}</testsCantTell>"
        "</summary><status>COMPLIANT</status></testReport>\n"
    )


def _parse_env(path: Path) -> dict[str, str]:
    pairs = (line.split("=", 1) for line in path.read_text(encoding="utf-8").splitlines() if "=" in line)
    return {k: v for k, v in pairs}


def _run_parser(
    results_dir: Path,
    mode: str,
    options: dict[str, str] | None = None,
) -> tuple[subprocess.CompletedProcess[str], dict[str, str]]:
    opts = options or {}
    env_file = results_dir.parent / "parsed.env"
    cmd = [
        sys.executable,
        str(PARSER),
        "--results-dir",
        str(results_dir),
        "--mode",
        mode,
        "--ets-exit-code",
        opts.get("exit_code", "0"),
        "--output-env",
        str(env_file),
    ]
    if "session_prefix" in opts:
        cmd.extend(["--session-prefix", opts["session_prefix"]])
    if opts.get("error_log_fallback") == "true":
        cmd.append("--error-log-fallback")
    proc = subprocess.run(cmd, check=False, capture_output=True, text=True)
    parsed = _parse_env(env_file) if env_file.is_file() else {}
    return proc, parsed


class LegacyCiteParserTests(unittest.TestCase):
    def test_bash_syntax_valid_for_all_nine_runners_and_gate_lib(self) -> None:
        for script in [GATE_LIB, *(CITE_DIR / name for name in LEGACY_RUNNER_NAMES)]:
            proc = subprocess.run(["bash", "-n", str(script)], check=False, capture_output=True, text=True)
            self.assertEqual(0, proc.returncode, f"{script}: {proc.stderr}")

    def test_no_default_zero_parsing_left_in_runners(self) -> None:
        for name in LEGACY_RUNNER_NAMES:
            text = (CITE_DIR / name).read_text(encoding="utf-8")
            self.assertNotIn('|| echo "0"', text, name)
            self.assertNotIn("FAILED_TESTS=${FAILED_TESTS:-0}", text, name)
            self.assertNotIn("SKIPPED_TESTS=${SKIPPED_TESTS:-0}", text, name)
            self.assertIn("cite-result-gate.sh", text, name)
            self.assertIn("--exit-code-from cite-runner", text, name)

    def test_wms11_runner_adopts_exit_code_fails_timeout_and_checks_session_total(self) -> None:
        text = (CITE_DIR / "run-cite-wms11-tests.sh").read_text(encoding="utf-8")
        self.assertIn("--exit-code-from cite-runner", text)
        self.assertIn("docker inspect --format '{{.State.ExitCode}}'", text)
        self.assertIn("runner_timed_out=true", text)
        self.assertIn("exit 124", text)
        self.assertIn("TOTAL_TESTS == EXPECTED_TOTAL_TESTS", text)
        self.assertNotIn('elif [[ -n "${RESULTS_XML:-}" && -f "$RESULTS_XML" && "$COMPLETE_RESULTS" != "true" ]]', text)

    def test_wfs20_pass_crash_and_timeout(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            (results / "cite-compliance-report.xml").write_text(_wfs20_xml(), encoding="utf-8")
            proc, env = _run_parser(results, "wfs20")
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertEqual("COMPLIANT", env["COMPLIANCE_STATUS"])
            self.assertEqual("5", env["TOTAL_TESTS"])
            proc, _ = _run_parser(results, "wfs20", {"exit_code": "137"})
            self.assertEqual(137, proc.returncode)
            proc, _ = _run_parser(results, "wfs20", {"exit_code": "124"})
            self.assertEqual(124, proc.returncode)

    def test_wfs20_compliant_with_failure_or_skip_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            report = results / "cite-compliance-report.xml"
            report.write_text(_wfs20_xml((5, 4, 1, 0), status="COMPLIANT"), encoding="utf-8")
            proc, env = _run_parser(results, "wfs20")
            self.assertEqual(1, proc.returncode)
            self.assertEqual("1", env["FAILED_TESTS"])
            report.write_text(_wfs20_xml((5, 4, 0, 1), status="COMPLIANT"), encoding="utf-8")
            proc, _ = _run_parser(results, "wfs20")
            self.assertEqual(1, proc.returncode)

    def test_wfs20_missing_duplicate_and_malformed_xml_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            report = results / "cite-compliance-report.xml"
            bad_docs = (
                "<testReport><summary><testsRun>5</testsRun><testsPassed>5</testsPassed>"
                "<testsSkipped>0</testsSkipped></summary><status>COMPLIANT</status></testReport>",
                "<testReport><summary><testsRun>5</testsRun><testsPassed>5</testsPassed>"
                "<testsFailed>0</testsFailed><testsFailed>2</testsFailed>"
                "<testsSkipped>0</testsSkipped></summary><status>COMPLIANT</status></testReport>",
                "<testReport><summary><testsRun>5</testsRun>",
            )
            for doc in bad_docs:
                report.write_text(doc, encoding="utf-8")
                proc, env = _run_parser(results, "wfs20")
                self.assertEqual(2, proc.returncode)
                self.assertEqual("true", env["PARSE_ERROR"])
            report.unlink()
            proc, env = _run_parser(results, "wfs20")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("false", env["RESULTS_FOUND"])

    def test_wcs20_exit_code_and_xml_validation(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            (results / "cite-compliance-report.xml").write_text(_wcs20_xml(), encoding="utf-8")
            self.assertEqual(0, _run_parser(results, "wcs20")[0].returncode)
            self.assertEqual(1, _run_parser(results, "wcs20", {"exit_code": "1"})[0].returncode)
            self.assertEqual(137, _run_parser(results, "wcs20", {"exit_code": "137"})[0].returncode)
            for bad in (
                "<testng-results total='4'",
                '<testng-results total="4" passed="4" skipped="0"></testng-results>',
                _testng_xml((10, 4, 0, 0)),
            ):
                (results / "testng-results.xml").write_text(bad, encoding="utf-8")
                proc, env = _run_parser(results, "wcs20")
                self.assertEqual(2, proc.returncode)
                self.assertEqual("true", env["PARSE_ERROR"])

    def test_testng_or_session_mode(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            session = results / "cite-gml32-session-20261221"
            session.mkdir(parents=True)
            opts = {"session_prefix": "cite-gml32-session-"}
            (session / "log.xml").write_text('<log><endtest result="1"/><endtest result="1"/></log>', encoding="utf-8")
            proc, env = _run_parser(results, "testng-or-session", opts)
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertEqual("2", env["PASSED_TESTS"])
            (session / "log.xml").write_text('<log><endtest result="1"/><endtest result="4"/></log>', encoding="utf-8")
            proc, env = _run_parser(results, "testng-or-session", opts)
            self.assertEqual(1, proc.returncode)
            self.assertEqual("1", env["CANTTELL_TESTS"])
            (session / "log.xml").write_text('<log><endtest result="1"', encoding="utf-8")
            proc, env = _run_parser(results, "testng-or-session", opts)
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

    def test_features_and_tiles_incomplete_text_and_error_log(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            (results / "passed-tests.txt").write_text("t1\nt2\n", encoding="utf-8")
            proc, env = _run_parser(results, "features")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])
            for name in ("failed-tests.txt", "skipped-tests.txt", "canttell-tests.txt"):
                (results / name).write_text("", encoding="utf-8")
            proc, env = _run_parser(results, "features")
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertEqual("2", env["TOTAL_TESTS"])
            tiles = Path(tmp) / "tiles-results"
            (tiles / "error_log").mkdir(parents=True)
            (tiles / "error_log" / "log.txt").write_text("boom", encoding="utf-8")
            proc, env = _run_parser(tiles, "tiles", {"error_log_fallback": "true"})
            self.assertEqual(1, proc.returncode)
            self.assertEqual("1", env["FAILED_TESTS"])

    def test_invalid_ets_exit_code_and_zero_total_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            (results / "testng-results.xml").write_text(_testng_xml(), encoding="utf-8")
            for bad in ("abc", "", "true"):
                proc, env = _run_parser(results, "features", {"exit_code": bad})
                self.assertEqual(2, proc.returncode, bad)
                self.assertEqual("true", env["PARSE_ERROR"], bad)
            (results / "testng-results.xml").write_text(_testng_xml((0, 0, 0, 0)), encoding="utf-8")
            self.assertEqual(2, _run_parser(results, "features")[0].returncode)

    def test_testng_ignored_attribute_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            (results / "testng-results.xml").write_text(
                '<?xml version="1.0" encoding="UTF-8"?>\n'
                '<testng-results total="5" passed="4" failed="0" skipped="0" ignored="1">\n'
                "</testng-results>\n",
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "features")
            self.assertEqual(1, proc.returncode, proc.stdout + proc.stderr)
            self.assertEqual("1", env.get("IGNORED_TESTS"))
            self.assertNotEqual("COMPLIANT", env.get("COMPLIANCE_STATUS"))

            (results / "testng-results.xml").write_text(
                '<?xml version="1.0" encoding="UTF-8"?>\n'
                '<testng-results total="5" passed="5" failed="0" skipped="0" ignored="1">\n'
                "</testng-results>\n",
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "features")
            self.assertEqual(2, proc.returncode, proc.stdout + proc.stderr)
            self.assertEqual("true", env.get("PARSE_ERROR"))

            (results / "testng-results.xml").write_text(
                '<?xml version="1.0" encoding="UTF-8"?>\n'
                '<testng-results total="5" passed="5" failed="0" skipped="0" ignored="0">\n'
                "</testng-results>\n",
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "features")
            self.assertEqual(0, proc.returncode, proc.stdout + proc.stderr)
            self.assertEqual("0", env.get("IGNORED_TESTS"))
            self.assertEqual("COMPLIANT", env.get("COMPLIANCE_STATUS"))

    def test_report_xml_tests_ignored_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            results = Path(tmp) / "results"
            results.mkdir()
            (results / "cite-compliance-report.xml").write_text(
                '<?xml version="1.0" encoding="UTF-8"?>\n'
                "<testReport><summary>"
                "<testsRun>4</testsRun><testsPassed>3</testsPassed>"
                "<testsFailed>0</testsFailed><testsSkipped>0</testsSkipped>"
                "<testsIgnored>1</testsIgnored><testsCantTell>0</testsCantTell>"
                "</summary><status>PARTIAL</status></testReport>\n",
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "wcs20")
            self.assertEqual(1, proc.returncode, proc.stdout + proc.stderr)
            self.assertEqual("false", env.get("PARSE_ERROR"))
            self.assertEqual("1", env.get("IGNORED_TESTS"))


if __name__ == "__main__":
    unittest.main()
