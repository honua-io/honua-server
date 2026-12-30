"""Regression tests for CITE docker execute-* runner scripts."""
from __future__ import annotations

import os
import subprocess
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
SCRIPTS_DIR = REPO_ROOT / "docker/cite/shared/scripts"


def _extract_section(path: Path, start_marker: str, end_marker: str | None = None) -> str:
    text = path.read_text(encoding="utf-8")
    start = text.index(start_marker)
    if end_marker is None:
        return text[start:]
    return text[start:text.index(end_marker, start)]


def _testng(counts: tuple[int, int, int, int], ignored: int | None = None) -> str:
    total, passed, failed, skipped = counts
    extra = f' ignored="{ignored}"' if ignored is not None else ""
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        f'<testng-results total="{total}" passed="{passed}" failed="{failed}" skipped="{skipped}"{extra}>\n'
        "</testng-results>\n"
    )


class ExecuteWcs20RunnerTests(unittest.TestCase):
    """execute-wcs20-tests.sh must exit non-zero on failures and parse ignored=."""

    def _run_parse_and_gate(self, xml: str, test_exit_code: int = 0) -> subprocess.CompletedProcess[str]:
        section = _extract_section(SCRIPTS_DIR / "execute-wcs20-tests.sh", 'SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"')
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp) / "results"
            results_dir.mkdir()
            testng = results_dir / "testng-results.xml"
            testng.write_text(xml, encoding="utf-8")
            preamble = (
                "set -euo pipefail\n"
                'BLUE=""; RED=""; GREEN=""; YELLOW=""; NC=""\n'
                f'TESTNG_RESULTS="{testng}"\n'
                f'RESULTS_DIR="{results_dir}"\n'
                f'TEST_EXIT_CODE={test_exit_code}\n'
                'TEST_PROFILE="default"\n'
                'EXECUTION_TIME=1\n'
            )
            return subprocess.run(
                ["bash", "-c", preamble + section, str(SCRIPTS_DIR / "execute-wcs20-tests.sh")],
                capture_output=True,
                text=True,
                check=False,
            )

    def test_passing_run_exits_zero(self) -> None:
        proc = self._run_parse_and_gate(_testng((4, 4, 0, 0), 0), test_exit_code=0)
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)

    def test_failures_skips_ignored_and_nonzero_exit_fail(self) -> None:
        cases = [
            ("failed", _testng((4, 3, 1, 0), 0), 0),
            ("skipped", _testng((4, 3, 0, 1), 0), 0),
            ("ignored", _testng((4, 3, 0, 0), 1), 0),
            ("runner_exit", _testng((4, 4, 0, 0), 0), 1),
            ("total_mismatch", _testng((5, 4, 0, 0), 0), 0),
        ]
        for label, xml, exit_code in cases:
            with self.subTest(case=label):
                proc = self._run_parse_and_gate(xml, test_exit_code=exit_code)
                self.assertNotEqual(proc.returncode, 0, f"{label} exited 0:\n{proc.stdout}\n{proc.stderr}")


class ExecuteWfs1RunnerTests(unittest.TestCase):
    """execute-wfs1-tests.sh must gate on skipped, ignored, and runner exit code."""

    def _run_parse_and_gate(self, xml: str, test_exit_code: int = 0) -> tuple[subprocess.CompletedProcess[str], str]:
        script_path = SCRIPTS_DIR / "execute-wfs1-tests.sh"
        body = _extract_section(script_path, "UNCOUNTED_FAILED=0")
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp) / "results"
            results_dir.mkdir()
            testng = results_dir / "testng-results.xml"
            testng.write_text(xml, encoding="utf-8")
            preamble = (
                "set -euo pipefail\n"
                'BLUE=""; RED=""; GREEN=""; YELLOW=""; NC=""\n'
                f'SCRIPT_DIR="{SCRIPTS_DIR}"\n'
                '. "$SCRIPT_DIR/cite-testng-counts.sh"\n'
                f'TESTNG_RESULTS="{testng}"\n'
                f'RESULTS_DIR="{results_dir}"\n'
                'TE_BASE_DIR="/nonexistent"\n'
                'CTL_RESULT_PREFIX=""\n'
                'SUITE_LABEL="WFS 1.1"\n'
                'SUMMARY_FILE="summary.md"\n'
                'WFS_CAPABILITIES_URL="http://example.invalid"\n'
                f'TEST_EXIT_CODE={test_exit_code}\n'
                'TEST_PROFILE="default"\n'
            )
            proc = subprocess.run(
                ["bash", "-c", preamble + body],
                capture_output=True,
                text=True,
                check=False,
            )
            report = results_dir / "cite-compliance-report.xml"
            report_text = report.read_text(encoding="utf-8") if report.is_file() else ""
            return proc, report_text

    def _run_ctl_parse_and_gate(
        self,
        ctl_logs: dict[str, tuple[str, str]],
        result_prefix: str = "wfs-1.1.0-",
    ) -> tuple[subprocess.CompletedProcess[str], str]:
        body = _extract_section(SCRIPTS_DIR / "execute-wfs1-tests.sh", "extract_ctl_counts()")
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp) / "results"
            results_dir.mkdir()
            te_base_dir = Path(tmp) / "te_base"
            logs_root = te_base_dir / "users" / "cite" / "logs"
            for idx, (folder, (local_name, result_code)) in enumerate(ctl_logs.items()):
                test_dir = logs_root / f"t{idx}_{folder}"
                test_dir.mkdir(parents=True, exist_ok=True)
                (test_dir / "log.xml").write_text(
                    '<?xml version="1.0" encoding="UTF-8"?>\n<log>\n'
                    f'  <starttest local-name="{local_name}" prefix="wfs"/>\n'
                    f'  <endtest result="{result_code}"/>\n</log>\n',
                    encoding="utf-8",
                )
            preamble = (
                f'set -euo pipefail\nBLUE=""; RED=""; GREEN=""; YELLOW=""; NC=""\n'
                f'SCRIPT_DIR="{SCRIPTS_DIR}"\n. "$SCRIPT_DIR/cite-testng-counts.sh"\n'
                f'TESTNG_RESULTS=""\nRESULTS_DIR="{results_dir}"\nTE_BASE_DIR="{te_base_dir}"\n'
                f'CTL_RESULT_PREFIX="{result_prefix}"\nSUITE_LABEL="WFS 1.1"\n'
                f'SUMMARY_FILE="summary.md"\nWFS_CAPABILITIES_URL="http://example.invalid"\n'
                'TEST_EXIT_CODE=0\nTEST_PROFILE="default"\n'
            )
            proc = subprocess.run(["bash", "-c", preamble + body], capture_output=True, text=True, check=False)
            report = results_dir / "cite-compliance-report.xml"
            return proc, (report.read_text(encoding="utf-8") if report.is_file() else "")

    def test_passing_run_is_compliant_and_exits_zero(self) -> None:
        proc, report = self._run_parse_and_gate(_testng((4, 4, 0, 0), 0), test_exit_code=0)
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn("<status>COMPLIANT</status>", report)

    def test_skipped_ignored_runner_exit_and_mismatch_fail(self) -> None:
        cases = [
            ("skipped", _testng((4, 3, 0, 1), 0), 0),
            ("ignored", _testng((4, 3, 0, 0), 1), 0),
            ("runner_exit", _testng((4, 4, 0, 0), 0), 1),
            ("total_mismatch", _testng((5, 4, 0, 0), 0), 0),
        ]
        for label, xml, exit_code in cases:
            with self.subTest(case=label):
                proc, report = self._run_parse_and_gate(xml, test_exit_code=exit_code)
                self.assertNotEqual(proc.returncode, 0, f"{label} exited 0:\n{proc.stdout}\n{proc.stderr}")
                self.assertNotIn("<status>COMPLIANT</status>", report)

    def test_ctl_out_of_prefix_nonpassing_results_fail(self) -> None:
        for code in ("2", "3", "4", "5", "6"):
            with self.subTest(result_code=code):
                proc, report = self._run_ctl_parse_and_gate(
                    {
                        "in_prefix": ("wfs-1.1.0-basic-getcapabilities", "1"),
                        "out_of_prefix": ("setup-check-capabilities", code),
                    }
                )
                self.assertNotEqual(
                    proc.returncode,
                    0,
                    f"out-of-prefix result={code} exited 0:\n{proc.stdout}\n{proc.stderr}",
                )
                self.assertIn("setup-check-capabilities", proc.stdout)
                self.assertIn("<uncountedTestsFailed>1</uncountedTestsFailed>", report)
                self.assertNotIn("<status>COMPLIANT</status>", report)

    def test_ctl_out_of_prefix_passing_result_is_not_flagged(self) -> None:
        proc, report = self._run_ctl_parse_and_gate(
            {
                "in_prefix": ("wfs-1.1.0-basic-getcapabilities", "1"),
                "out_of_prefix": ("setup-check-capabilities", "1"),
            }
        )
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn("<uncountedTestsFailed>0</uncountedTestsFailed>", report)
        self.assertIn("<status>COMPLIANT</status>", report)


class ExecuteWfs20RunnerTests(unittest.TestCase):
    """execute-wfs20-tests.sh must parse ignored= and verify root total=."""

    def _run_parse_and_gate(self, xml: str, test_exit_code: int = 0) -> tuple[subprocess.CompletedProcess[str], str]:
        section = _extract_section(SCRIPTS_DIR / "execute-wfs20-tests.sh", 'SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"')
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp) / "results"
            results_dir.mkdir()
            testng = results_dir / "testng-results.xml"
            testng.write_text(xml, encoding="utf-8")
            preamble = (
                "set -euo pipefail\n"
                'BLUE=""; RED=""; GREEN=""; YELLOW=""; NC=""\n'
                f'TESTNG_RESULTS="{testng}"\n'
                f'RESULTS_DIR="{results_dir}"\n'
                f'TEST_EXIT_CODE={test_exit_code}\n'
                'TEST_PROFILE="default"\n'
            )
            proc = subprocess.run(
                ["bash", "-c", preamble + section, str(SCRIPTS_DIR / "execute-wfs20-tests.sh")],
                capture_output=True,
                text=True,
                check=False,
            )
            report = results_dir / "cite-compliance-report.xml"
            report_text = report.read_text(encoding="utf-8") if report.is_file() else ""
            return proc, report_text

    def test_passing_run_exits_zero(self) -> None:
        proc, report = self._run_parse_and_gate(_testng((4, 4, 0, 0), 0), test_exit_code=0)
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn("<status>COMPLIANT</status>", report)

    def test_ignored_runner_exit_and_total_mismatch_fail(self) -> None:
        for label, xml, exit_code in [
            ("ignored", _testng((4, 3, 0, 0), 1), 0),
            ("runner_exit", _testng((4, 4, 0, 0), 0), 1),
            ("total_mismatch", _testng((5, 4, 0, 0), 0), 0),
        ]:
            with self.subTest(case=label):
                proc, report = self._run_parse_and_gate(xml, test_exit_code=exit_code)
                self.assertNotEqual(proc.returncode, 0, f"{label} exited 0:\n{proc.stdout}\n{proc.stderr}")
                self.assertNotIn("<status>COMPLIANT</status>", report)


class RunCiteWms11RunnerTests(unittest.TestCase):
    """run-cite-wms11-tests.sh must parse ignored= and reject ignored or mismatched counts."""

    def _run_wms11_analysis(self, xml: str, runner_timed_out: str = "false") -> subprocess.CompletedProcess[str]:
        script_path = REPO_ROOT / "scripts/conformance/cite/run-cite-wms11-tests.sh"
        section = _extract_section(script_path, "RESULTS_FOUND=false")
        with tempfile.TemporaryDirectory() as tmp:
            results_dir = Path(tmp) / "results"
            results_dir.mkdir()
            (results_dir / "testng-results.xml").write_text(xml, encoding="utf-8")
            preamble = (
                "set -euo pipefail\n"
                'BLUE=""; RED=""; GREEN=""; YELLOW=""; NC=""\n'
                f'CITE_RESULTS_DIR="{results_dir}"\n'
                'EXPECTED_TOTAL_TESTS=4\n'
                'VERBOSE=false\n'
                'runner_exit=0\n'
                f'runner_timed_out={runner_timed_out}\n'
                'PROFILE="default"\n'
                'CAPS_URL="http://example.invalid"\n'
                'FAILED_TESTS=0\n'
            )
            return subprocess.run(
                ["bash", "-c", preamble + section],
                capture_output=True,
                text=True,
                check=False,
            )

    def test_passing_run_exits_zero(self) -> None:
        proc = self._run_wms11_analysis(_testng((4, 4, 0, 0), 0))
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)

    def test_ignored_and_mismatched_counts_fail_closed(self) -> None:
        cases = [
            ("ignored", _testng((4, 3, 0, 0), 1), 1),
            ("mismatch", _testng((4, 4, 0, 0), 1), 2),
        ]
        for label, xml, expected_rc in cases:
            with self.subTest(case=label):
                proc = self._run_wms11_analysis(xml)
                self.assertEqual(proc.returncode, expected_rc, proc.stdout + proc.stderr)

    def test_timed_out_run_fails_with_complete_results(self) -> None:
        proc = self._run_wms11_analysis(_testng((4, 4, 0, 0), 0), runner_timed_out="true")
        self.assertEqual(proc.returncode, 124, proc.stdout + proc.stderr)


if __name__ == "__main__":
    unittest.main()
