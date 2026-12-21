from __future__ import annotations

import os
import shutil
import stat
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[4]
CITE_DIR = REPO_ROOT / "scripts/conformance/cite"
PARSER = CITE_DIR / "parse_legacy_cite_results.py"

LEGACY_RUNNERS = [
    ("run-cite-wfs20-tests.sh", "docker/cite/wfs20/compose.yml", "cite-wfs20-results", "wfs20"),
    ("run-cite-wcs20-tests.sh", "docker/cite/wcs20/compose.yml", "cite-wcs20-results", "wcs20"),
    ("run-cite-gml32-tests.sh", "docker/cite/gml32/compose.yml", "cite-gml32-results", "testng-or-session"),
    ("run-cite-gpkg12-tests.sh", "docker/cite/gpkg12/compose.yml", "cite-gpkg12-results", "testng-or-session"),
    ("run-cite-kml22-tests.sh", "docker/cite/kml22/compose.yml", "cite-kml22-results", "testng-or-session"),
    ("run-cite-wms-tests.sh", "docker/cite/wms13/compose.yml", "cite-wms-results", "testng-or-session"),
    ("run-cite-wmts-tests.sh", "docker/cite/wmts10/compose.yml", "cite-wmts-results", "testng-or-session"),
    ("run-cite-tests.sh", "docker/cite/ogc-api-features/compose.yml", "cite-results", "features"),
    ("run-cite-tiles-tests.sh", "docker/cite/ogc-api-tiles/compose.yml", "cite-tiles-results", "tiles"),
]


def _write_executable(path: Path, content: str) -> None:
    path.write_text(content, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)


def _valid_testng_xml(total: int = 5, passed: int = 5, failed: int = 0, skipped: int = 0) -> str:
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        f'<testng-results total="{total}" passed="{passed}" failed="{failed}" skipped="{skipped}">\n'
        "</testng-results>\n"
    )


def _valid_wfs20_xml(
    total: int = 5, passed: int = 5, failed: int = 0, skipped: int = 0, status: str = "COMPLIANT"
) -> str:
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        "<testReport>\n"
        "  <summary>\n"
        f"    <testsRun>{total}</testsRun>\n"
        f"    <testsPassed>{passed}</testsPassed>\n"
        f"    <testsFailed>{failed}</testsFailed>\n"
        f"    <testsSkipped>{skipped}</testsSkipped>\n"
        "  </summary>\n"
        f"  <status>{status}</status>\n"
        "</testReport>\n"
    )


def _valid_wcs20_xml(
    total: int = 4, passed: int = 4, failed: int = 0, skipped: int = 0, canttell: int = 0
) -> str:
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        "<testReport>\n"
        "  <summary>\n"
        f"    <testsRun>{total}</testsRun>\n"
        f"    <testsPassed>{passed}</testsPassed>\n"
        f"    <testsFailed>{failed}</testsFailed>\n"
        f"    <testsSkipped>{skipped}</testsSkipped>\n"
        f"    <testsCantTell>{canttell}</testsCantTell>\n"
        "  </summary>\n"
        "  <status>COMPLIANT</status>\n"
        "</testReport>\n"
    )


def _parse_env(path: Path) -> dict[str, str]:
    data: dict[str, str] = {}
    for line in path.read_text(encoding="utf-8").splitlines():
        if "=" in line:
            k, v = line.split("=", 1)
            data[k] = v
    return data


def _run_parser(
    results_dir: Path,
    mode: str,
    ets_exit_code: str,
    extra_args: list[str] | None = None,
) -> tuple[subprocess.CompletedProcess[str], dict[str, str]]:
    env_file = results_dir.parent / "parsed.env"
    cmd = [
        sys.executable,
        str(PARSER),
        "--results-dir",
        str(results_dir),
        "--mode",
        mode,
        "--ets-exit-code",
        ets_exit_code,
        "--output-env",
        str(env_file),
    ]
    if extra_args:
        cmd.extend(extra_args)
    proc = subprocess.run(cmd, check=False, capture_output=True, text=True)
    parsed = _parse_env(env_file) if env_file.is_file() else {}
    return proc, parsed


class LegacyCiteParserTests(unittest.TestCase):
    def test_bash_syntax_valid_for_all_nine_runners(self) -> None:
        for script_name, *_ in LEGACY_RUNNERS:
            script = CITE_DIR / script_name
            proc = subprocess.run(
                ["bash", "-n", str(script)], check=False, capture_output=True, text=True
            )
            self.assertEqual(0, proc.returncode, f"{script_name}: {proc.stderr}")

    def test_no_default_zero_parsing_left_in_runners(self) -> None:
        for script_name, *_ in LEGACY_RUNNERS:
            text = (CITE_DIR / script_name).read_text(encoding="utf-8")
            self.assertNotIn('|| echo "0"', text, script_name)
            self.assertNotIn("FAILED_TESTS=${FAILED_TESTS:-0}", text, script_name)
            self.assertNotIn("SKIPPED_TESTS=${SKIPPED_TESTS:-0}", text, script_name)
            self.assertIn("parse_legacy_cite_results.py", text, script_name)
            self.assertIn("--exit-code-from cite-runner", text, script_name)

    def test_wfs20_passing_and_failure_modes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            results = root / "results"
            results.mkdir()

            # Valid pass
            (results / "cite-compliance-report.xml").write_text(_valid_wfs20_xml(), encoding="utf-8")
            proc, env = _run_parser(results, "wfs20", "0")
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertEqual("COMPLIANT", env["COMPLIANCE_STATUS"])
            self.assertEqual("5", env["TOTAL_TESTS"])

            # Runner crash with otherwise valid COMPLIANT XML
            proc, _ = _run_parser(results, "wfs20", "137")
            self.assertEqual(137, proc.returncode)

            # Timeout with valid XML
            proc, _ = _run_parser(results, "wfs20", "124")
            self.assertEqual(124, proc.returncode)

            # COMPLIANT status with failed test > 0 must fail
            (results / "cite-compliance-report.xml").write_text(
                _valid_wfs20_xml(total=5, passed=4, failed=1, skipped=0, status="COMPLIANT"),
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "wfs20", "0")
            self.assertEqual(1, proc.returncode)
            self.assertEqual("1", env["FAILED_TESTS"])

            # COMPLIANT status with skipped test > 0 must fail
            (results / "cite-compliance-report.xml").write_text(
                _valid_wfs20_xml(total=5, passed=4, failed=0, skipped=1, status="COMPLIANT"),
                encoding="utf-8",
            )
            proc, _ = _run_parser(results, "wfs20", "0")
            self.assertEqual(1, proc.returncode)

            # Missing <testsFailed> must fail closed
            (results / "cite-compliance-report.xml").write_text(
                "<testReport><summary><testsRun>5</testsRun><testsPassed>5</testsPassed>"
                "<testsSkipped>0</testsSkipped></summary><status>COMPLIANT</status></testReport>",
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "wfs20", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

            # Duplicate <testsFailed> must fail closed
            (results / "cite-compliance-report.xml").write_text(
                "<testReport><summary><testsRun>5</testsRun><testsPassed>5</testsPassed>"
                "<testsFailed>0</testsFailed><testsFailed>2</testsFailed>"
                "<testsSkipped>0</testsSkipped></summary><status>COMPLIANT</status></testReport>",
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "wfs20", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

            # Malformed / truncated XML must fail closed
            (results / "cite-compliance-report.xml").write_text(
                "<testReport><summary><testsRun>5</testsRun>", encoding="utf-8"
            )
            proc, env = _run_parser(results, "wfs20", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

            # Missing XML must fail closed
            (results / "cite-compliance-report.xml").unlink()
            proc, env = _run_parser(results, "wfs20", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("false", env["RESULTS_FOUND"])

    def test_wcs20_exit_code_and_xml_validation(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            results = root / "results"
            results.mkdir()

            (results / "cite-compliance-report.xml").write_text(_valid_wcs20_xml(), encoding="utf-8")
            proc, _ = _run_parser(results, "wcs20", "0")
            self.assertEqual(0, proc.returncode, proc.stderr)

            # Non-124 crash must fail (previous bug checked only 124)
            proc, _ = _run_parser(results, "wcs20", "1")
            self.assertEqual(1, proc.returncode)
            proc, _ = _run_parser(results, "wcs20", "137")
            self.assertEqual(137, proc.returncode)

            # Malformed testng-results.xml must fail even if cite-compliance-report.xml is valid
            (results / "testng-results.xml").write_text("<testng-results total='4'", encoding="utf-8")
            proc, env = _run_parser(results, "wcs20", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

            # Missing attribute in testng-results.xml must fail
            (results / "testng-results.xml").write_text(
                '<testng-results total="4" passed="4" skipped="0"></testng-results>',
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "wcs20", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

            # Inconsistent total in testng-results.xml must fail
            (results / "testng-results.xml").write_text(
                _valid_testng_xml(total=10, passed=4, failed=0, skipped=0),
                encoding="utf-8",
            )
            proc, env = _run_parser(results, "wcs20", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

    def test_testng_or_session_mode(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            results = root / "results"
            session = results / "cite-gml32-session-20261221"
            session.mkdir(parents=True)

            # Valid session XML pass
            (session / "log.xml").write_text(
                '<log><endtest result="1"/><endtest result="1"/></log>', encoding="utf-8"
            )
            proc, env = _run_parser(
                results, "testng-or-session", "0", ["--session-prefix", "cite-gml32-session-"]
            )
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertEqual("2", env["PASSED_TESTS"])

            # Valid session XML with CantTell
            (session / "log.xml").write_text(
                '<log><endtest result="1"/><endtest result="4"/></log>', encoding="utf-8"
            )
            proc, env = _run_parser(
                results, "testng-or-session", "0", ["--session-prefix", "cite-gml32-session-"]
            )
            self.assertEqual(1, proc.returncode)
            self.assertEqual("1", env["CANTTELL_TESTS"])

            # Malformed session XML fails closed
            (session / "log.xml").write_text('<log><endtest result="1"', encoding="utf-8")
            proc, env = _run_parser(
                results, "testng-or-session", "0", ["--session-prefix", "cite-gml32-session-"]
            )
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

    def test_features_and_tiles_incomplete_text_and_error_log(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            results = root / "results"
            results.mkdir()

            # Missing failed-tests.txt must not default to 0
            (results / "passed-tests.txt").write_text("t1\nt2\n", encoding="utf-8")
            proc, env = _run_parser(results, "features", "0")
            self.assertEqual(2, proc.returncode)
            self.assertEqual("true", env["PARSE_ERROR"])

            # Complete text summaries with 0 failures pass when exit code is 0
            for name in ("failed-tests.txt", "skipped-tests.txt", "canttell-tests.txt"):
                (results / name).write_text("", encoding="utf-8")
            proc, env = _run_parser(results, "features", "0")
            self.assertEqual(0, proc.returncode, proc.stderr)
            self.assertEqual("2", env["TOTAL_TESTS"])

            # Error log fallback for tiles fails closed
            tiles_results = root / "tiles-results"
            (tiles_results / "error_log").mkdir(parents=True)
            (tiles_results / "error_log" / "log.txt").write_text("boom", encoding="utf-8")
            proc, env = _run_parser(tiles_results, "tiles", "0", ["--error-log-fallback"])
            self.assertEqual(1, proc.returncode)
            self.assertEqual("1", env["FAILED_TESTS"])

    def test_invalid_ets_exit_code_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            results = root / "results"
            results.mkdir()
            (results / "testng-results.xml").write_text(_valid_testng_xml(), encoding="utf-8")
            for bad in ("abc", "", "true"):
                proc, env = _run_parser(results, "features", bad)
                self.assertEqual(2, proc.returncode, bad)
                self.assertEqual("true", env["PARSE_ERROR"], bad)

    def test_zero_total_tests_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            results = root / "results"
            results.mkdir()
            (results / "testng-results.xml").write_text(
                _valid_testng_xml(total=0, passed=0, failed=0, skipped=0), encoding="utf-8"
            )
            proc, _ = _run_parser(results, "features", "0")
            self.assertEqual(2, proc.returncode)


class LegacyCiteRunnerEndToEndTests(unittest.TestCase):
    def _run_shell_runner(
        self,
        script_name: str,
        compose_rel: str,
        results_rel: str,
        mode: str,
        *,
        compose_runner_exit: int,
        inspect_exit: int = 0,
        artifact_kind: str,
    ) -> subprocess.CompletedProcess[str]:
        with tempfile.TemporaryDirectory() as tmp:
            workdir = Path(tmp) / "repo"
            bin_dir = Path(tmp) / "bin"
            source_dir = Path(tmp) / "container-results"
            workdir.mkdir()
            bin_dir.mkdir()
            source_dir.mkdir()

            # Stage the runner script + helper + isolate-test-compose.sh into fake repo
            script_dest = workdir / "scripts/conformance/cite" / script_name
            script_dest.parent.mkdir(parents=True)
            shutil.copy2(CITE_DIR / script_name, script_dest)
            shutil.copy2(PARSER, script_dest.parent / "parse_legacy_cite_results.py")

            isolate_dest = workdir / "scripts/ci/lib/isolate-test-compose.sh"
            isolate_dest.parent.mkdir(parents=True)
            _write_executable(
                isolate_dest,
                "#!/bin/bash\nhonua_isolate_test_compose() { :; }\n",
            )

            compose_path = workdir / compose_rel
            compose_path.parent.mkdir(parents=True, exist_ok=True)
            compose_path.write_text("services: {}\n", encoding="utf-8")

            # Seed expected files in docker/cite/shared/seed and Metadata SQL for WMS 1.3
            seed_dir = workdir / "docker/cite/shared/seed"
            seed_dir.mkdir(parents=True)
            (seed_dir / "mapserver.sql").write_text("", encoding="utf-8")
            wms_sql = workdir / "src/Honua.Db/Postgres/Features/Metadata/MetadataV2CompatSnapshotSql.cs"
            wms_sql.parent.mkdir(parents=True)
            wms_sql.write_text(
                'internal const string BuildDocumentFromV1Catalog =\n"""\nSELECT 1\n""";\n',
                encoding="utf-8",
            )
            author_sql = workdir / "docker/cite/shared/scripts/author-wms-publications.sql"
            author_sql.parent.mkdir(parents=True)
            author_sql.write_text("SELECT 1;\n", encoding="utf-8")
            wcs_seed = workdir / "docker/cite/wcs20/seed.sql"
            wcs_seed.parent.mkdir(parents=True, exist_ok=True)
            wcs_seed.write_text("", encoding="utf-8")
            for cfg_dir in ("ogc-api-features", "ogc-api-tiles"):
                cfg_file = workdir / f"docker/cite/{cfg_dir}/config/test-params.xml"
                cfg_file.parent.mkdir(parents=True, exist_ok=True)
                cfg_file.write_text(
                    "<values><parsers:profile>default</parsers:profile></values>\n",
                    encoding="utf-8",
                )

            # Prepare artifact written either directly (wfs20/wcs20) or copied from container
            def write_artifact(target_dir: Path) -> None:
                target_dir.mkdir(parents=True, exist_ok=True)
                if artifact_kind == "missing":
                    return
                if artifact_kind == "malformed":
                    name = (
                        "cite-compliance-report.xml"
                        if mode == "wfs20"
                        else "testng-results.xml"
                    )
                    (target_dir / name).write_text("<broken", encoding="utf-8")
                elif artifact_kind == "compliant_with_failure":
                    (target_dir / "cite-compliance-report.xml").write_text(
                        _valid_wfs20_xml(total=5, passed=4, failed=1, skipped=0, status="COMPLIANT"),
                        encoding="utf-8",
                    )
                elif artifact_kind == "pass":
                    if mode == "wfs20":
                        (target_dir / "cite-compliance-report.xml").write_text(
                            _valid_wfs20_xml(), encoding="utf-8"
                        )
                    elif mode == "wcs20":
                        (target_dir / "cite-compliance-report.xml").write_text(
                            _valid_wcs20_xml(), encoding="utf-8"
                        )
                    else:
                        (target_dir / "testng-results.xml").write_text(
                            _valid_testng_xml(), encoding="utf-8"
                        )

            write_artifact(source_dir)
            if mode in ("wfs20", "wcs20"):
                write_artifact(workdir / results_rel)

            _write_executable(
                bin_dir / "docker-compose",
                textwrap.dedent(
                    f"""\
                    #!/bin/bash
                    args=" $* "
                    if [[ "$args" == *" ps postgres "* || "$args" == *" ps honua-server "* || "$args" == *" ps cite-teamengine "* || "$args" == *" ps cite-engine "* ]]; then
                        echo "healthy"
                        exit 0
                    fi
                    if [[ "$args" == *" ps cite-runner "* ]]; then
                        echo "Exited"
                        exit 0
                    fi
                    if [[ "$args" == *" ps -q postgres "* ]]; then
                        echo "pg-container-id"
                        exit 0
                    fi
                    if [[ "$args" == *" ps -aq cite-runner "* ]]; then
                        echo "runner-container-id"
                        exit 0
                    fi
                    if [[ "$args" == *" up "* && "$args" == *"cite-runner"* ]]; then
                        exit {compose_runner_exit}
                    fi
                    exit 0
                    """
                ),
            )
            _write_executable(
                bin_dir / "docker",
                textwrap.dedent(
                    f"""\
                    #!/bin/bash
                    if [[ "$1" == "run" ]]; then
                        exit 0
                    fi
                    if [[ "$1" == "inspect" ]]; then
                        echo "{inspect_exit}"
                        exit 0
                    fi
                    if [[ "$1" == "cp" ]]; then
                        if [[ "$2" == runner-container-id:* ]]; then
                            mkdir -p "$3"
                            cp -a "{source_dir}/." "$3/" 2>/dev/null || true
                        fi
                        exit 0
                    fi
                    if [[ "$1" == "exec" ]]; then
                        if [[ ! -t 0 ]]; then
                            cat >/dev/null || true
                        fi
                        echo "1"
                        exit 0
                    fi
                    exit 0
                    """
                ),
            )
            _write_executable(
                bin_dir / "curl",
                "#!/bin/bash\nprintf '200'\nexit 0\n",
            )
            _write_executable(bin_dir / "sleep", "#!/bin/bash\nexit 0\n")
            _write_executable(
                bin_dir / "git",
                "#!/bin/bash\necho deadbeef\nexit 0\n",
            )

            env = os.environ.copy()
            env["PATH"] = f"{bin_dir}:{env['PATH']}"
            env["HONUA_CITE_SKIP_BUILD"] = "true"
            env["HONUA_CITE_WFS20_TEAMENGINE_PORT"] = "8081"

            return subprocess.run(
                ["bash", str(script_dest), "--skip-build", "--no-cleanup"],
                cwd=workdir,
                env=env,
                stdin=subprocess.DEVNULL,
                check=False,
                capture_output=True,
                text=True,
                timeout=15,
            )

    def test_all_nine_runners_fail_closed_and_pass_cleanly(self) -> None:
        for script_name, compose_rel, results_rel, mode in LEGACY_RUNNERS:
            with self.subTest(runner=script_name, case="pass"):
                proc = self._run_shell_runner(
                    script_name, compose_rel, results_rel, mode,
                    compose_runner_exit=0, artifact_kind="pass",
                )
                self.assertEqual(0, proc.returncode, f"{script_name}\nSTDOUT:\n{proc.stdout}\nSTDERR:\n{proc.stderr}")

            with self.subTest(runner=script_name, case="runner_crash_137"):
                proc = self._run_shell_runner(
                    script_name, compose_rel, results_rel, mode,
                    compose_runner_exit=137, artifact_kind="pass",
                )
                self.assertNotEqual(0, proc.returncode, f"{script_name} exited 0 on crash 137")

            with self.subTest(runner=script_name, case="missing_xml"):
                proc = self._run_shell_runner(
                    script_name, compose_rel, results_rel, mode,
                    compose_runner_exit=0, artifact_kind="missing",
                )
                self.assertNotEqual(0, proc.returncode, f"{script_name} exited 0 on missing XML")

            with self.subTest(runner=script_name, case="malformed_xml"):
                proc = self._run_shell_runner(
                    script_name, compose_rel, results_rel, mode,
                    compose_runner_exit=0, artifact_kind="malformed",
                )
                self.assertNotEqual(0, proc.returncode, f"{script_name} exited 0 on malformed XML")

            if mode == "wfs20":
                with self.subTest(runner=script_name, case="compliant_with_failure"):
                    proc = self._run_shell_runner(
                        script_name, compose_rel, results_rel, mode,
                        compose_runner_exit=0, artifact_kind="compliant_with_failure",
                    )
                    self.assertNotEqual(0, proc.returncode, f"{script_name} exited 0 on COMPLIANT with failed tests")

            if mode not in ("wfs20", "wcs20"):
                with self.subTest(runner=script_name, case="inspect_exit_137"):
                    proc = self._run_shell_runner(
                        script_name, compose_rel, results_rel, mode,
                        compose_runner_exit=0, inspect_exit=137, artifact_kind="pass",
                    )
                    self.assertEqual(
                        137,
                        proc.returncode,
                        f"{script_name} missed container exit 137 from docker inspect\n{proc.stdout}\n{proc.stderr}",
                    )


if __name__ == "__main__":
    unittest.main()
