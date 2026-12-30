from __future__ import annotations

import os
import shutil
import stat
import subprocess
import tempfile
import textwrap
import unittest
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[4]
CITE_DIR = REPO_ROOT / "scripts/conformance/cite"
PARSER = CITE_DIR / "parse_legacy_cite_results.py"
GATE_LIB = CITE_DIR / "lib/cite-result-gate.sh"
PROFILE_UPDATER = CITE_DIR / "lib/update_test_params_profile.py"


@dataclass(frozen=True)
class RunnerSpec:
    script_name: str
    compose_rel: str
    results_rel: str
    mode: str


@dataclass(frozen=True)
class RunScenario:
    artifact_kind: str
    compose_runner_exit: int = 0
    inspect_exit: int = 0
    hang_seconds: int = 0
    cite_timeout: int | None = None


LEGACY_RUNNERS = (
    RunnerSpec("run-cite-wfs20-tests.sh", "docker/cite/wfs20/compose.yml", "cite-wfs20-results", "wfs20"),
    RunnerSpec("run-cite-wcs20-tests.sh", "docker/cite/wcs20/compose.yml", "cite-wcs20-results", "wcs20"),
    RunnerSpec("run-cite-gml32-tests.sh", "docker/cite/gml32/compose.yml", "cite-gml32-results", "testng-or-session"),
    RunnerSpec("run-cite-gpkg12-tests.sh", "docker/cite/gpkg12/compose.yml", "cite-gpkg12-results", "testng-or-session"),
    RunnerSpec("run-cite-kml22-tests.sh", "docker/cite/kml22/compose.yml", "cite-kml22-results", "testng-or-session"),
    RunnerSpec("run-cite-wms-tests.sh", "docker/cite/wms13/compose.yml", "cite-wms-results", "testng-or-session"),
    RunnerSpec("run-cite-wmts-tests.sh", "docker/cite/wmts10/compose.yml", "cite-wmts-results", "testng-or-session"),
    RunnerSpec("run-cite-tests.sh", "docker/cite/ogc-api-features/compose.yml", "cite-results", "features"),
    RunnerSpec("run-cite-tiles-tests.sh", "docker/cite/ogc-api-tiles/compose.yml", "cite-tiles-results", "tiles"),
)

EXTRA_TIMEOUT_RUNNERS = (
    RunnerSpec("run-cite-wms11-tests.sh", "docker/cite/wms11/compose.yml", "cite-wms11-results", "wms11"),
    RunnerSpec("run-cite-sta10-tests.sh", "docker/cite/sta10/compose.yml", "cite-sta10-results", "sta10"),
)

TIMEOUT_RUNNERS = tuple(s for s in LEGACY_RUNNERS if s.mode != "wcs20") + EXTRA_TIMEOUT_RUNNERS


def _write_exec(path: Path, content: str) -> None:
    path.write_text(content, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)


def _write_artifact(target_dir: Path, mode: str, kind: str) -> None:
    target_dir.mkdir(parents=True, exist_ok=True)
    if kind == "missing":
        return
    if kind == "malformed":
        name = "cite-compliance-report.xml" if mode == "wfs20" else "testng-results.xml"
        (target_dir / name).write_text("<broken", encoding="utf-8")
        return
    if kind == "compliant_with_failure":
        (target_dir / "cite-compliance-report.xml").write_text(
            "<testReport><summary><testsRun>5</testsRun><testsPassed>4</testsPassed>"
            "<testsFailed>1</testsFailed><testsSkipped>0</testsSkipped></summary>"
            "<status>COMPLIANT</status></testReport>\n",
            encoding="utf-8",
        )
        return
    if mode == "wfs20":
        body = (
            "<testReport><summary><testsRun>5</testsRun><testsPassed>5</testsPassed>"
            "<testsFailed>0</testsFailed><testsSkipped>0</testsSkipped></summary>"
            "<status>COMPLIANT</status></testReport>\n"
        )
        (target_dir / "cite-compliance-report.xml").write_text(body, encoding="utf-8")
    elif mode == "wcs20":
        body = (
            "<testReport><summary><testsRun>4</testsRun><testsPassed>4</testsPassed>"
            "<testsFailed>0</testsFailed><testsSkipped>0</testsSkipped>"
            "<testsCantTell>0</testsCantTell></summary><status>COMPLIANT</status></testReport>\n"
        )
        (target_dir / "cite-compliance-report.xml").write_text(body, encoding="utf-8")
    else:
        body = '<testng-results total="5" passed="5" failed="0" skipped="0"></testng-results>\n'
        (target_dir / "testng-results.xml").write_text(body, encoding="utf-8")


def _stage_repo(workdir: Path, spec: RunnerSpec) -> Path:
    cite_dest = workdir / "scripts/conformance/cite"
    (cite_dest / "lib").mkdir(parents=True)
    shutil.copy2(CITE_DIR / spec.script_name, cite_dest / spec.script_name)
    shutil.copy2(PARSER, cite_dest / "parse_legacy_cite_results.py")
    shutil.copy2(GATE_LIB, cite_dest / "lib/cite-result-gate.sh")
    shutil.copy2(PROFILE_UPDATER, cite_dest / "lib/update_test_params_profile.py")
    shutil.copy2(CITE_DIR / "parse_sta10_results.py", cite_dest / "parse_sta10_results.py")
    shutil.copy2(CITE_DIR / "sta10-baseline.json", cite_dest / "sta10-baseline.json")
    isolate_dest = workdir / "scripts/ci/lib/isolate-test-compose.sh"
    isolate_dest.parent.mkdir(parents=True)
    _write_exec(isolate_dest, "#!/bin/bash\nhonua_isolate_test_compose() { :; }\n")
    compose_path = workdir / spec.compose_rel
    compose_path.parent.mkdir(parents=True, exist_ok=True)
    compose_path.write_text("services: {}\n", encoding="utf-8")
    _stage_fixtures(workdir)
    return cite_dest / spec.script_name


def _stage_fixtures(workdir: Path) -> None:
    (workdir / "docker/cite/shared/seed").mkdir(parents=True)
    (workdir / "docker/cite/shared/seed/mapserver.sql").write_text("", encoding="utf-8")
    wms_sql = workdir / "src/Honua.Db/Postgres/Features/Metadata/MetadataV2CompatSnapshotSql.cs"
    wms_sql.parent.mkdir(parents=True)
    wms_sql.write_text('internal const string BuildDocumentFromV1Catalog =\n"""\nSELECT 1\n""";\n', encoding="utf-8")
    (workdir / "docker/cite/shared/scripts").mkdir(parents=True)
    (workdir / "docker/cite/shared/scripts/author-wms-publications.sql").write_text("SELECT 1;\n", encoding="utf-8")
    (workdir / "docker/cite/wcs20").mkdir(parents=True, exist_ok=True)
    (workdir / "docker/cite/wcs20/seed.sql").write_text("", encoding="utf-8")
    (workdir / "docker/cite/sta10").mkdir(parents=True, exist_ok=True)
    (workdir / "docker/cite/sta10/seed.json").write_text("{}\n", encoding="utf-8")
    for cfg_dir in ("ogc-api-features", "ogc-api-tiles"):
        cfg_file = workdir / f"docker/cite/{cfg_dir}/config/test-params.xml"
        cfg_file.parent.mkdir(parents=True, exist_ok=True)
        cfg_file.write_text("<values><parsers:profile>default</parsers:profile></values>\n", encoding="utf-8")


def _write_docker_stub(bin_dir: Path, source_dir: Path, scenario: RunScenario) -> None:
    hang_cmd = f"/bin/sleep {scenario.hang_seconds}; " if scenario.hang_seconds > 0 else ""
    _write_exec(
        bin_dir / "docker",
        textwrap.dedent(
            f"""\
            #!/bin/bash
            if [[ "$1" == "compose" ]]; then
                shift
                args=" $* "
                if [[ "$args" == *" ps -aq cite-runner "* ]]; then echo "runner-container-id"; exit 0; fi
                if [[ "$args" == *" exec "* ]]; then
                    if [[ ! -t 0 ]]; then cat >/dev/null || true; fi
                    exit 0
                fi
                if [[ "$args" == *" up "* && "$args" == *"cite-runner"* ]]; then {hang_cmd}exit {scenario.compose_runner_exit}; fi
                exit 0
            fi
            if [[ "$1" == "inspect" ]]; then echo "{scenario.inspect_exit}"; exit 0; fi
            if [[ "$1" == "image" && "$2" == "inspect" ]]; then exit 0; fi
            if [[ "$1" == "cp" && "$2" == runner-container-id:* ]]; then
                mkdir -p "$3"; cp -a "{source_dir}/." "$3/" 2>/dev/null || true; exit 0
            fi
            if [[ "$1" == "exec" ]]; then
                if [[ ! -t 0 ]]; then cat >/dev/null || true; fi
                echo "1"; exit 0
            fi
            exit 0
            """
        ),
    )


def _stage_stubs(bin_dir: Path, source_dir: Path, scenario: RunScenario) -> None:
    hang_cmd = f"/bin/sleep {scenario.hang_seconds}; " if scenario.hang_seconds > 0 else ""
    _write_exec(
        bin_dir / "docker-compose",
        textwrap.dedent(
            f"""\
            #!/bin/bash
            args=" $* "
            if [[ "$args" == *" ps postgres "* || "$args" == *" ps honua-server "* || "$args" == *" ps cite-teamengine "* || "$args" == *" ps cite-engine "* ]]; then
                echo "healthy"; exit 0
            fi
            if [[ "$args" == *" ps cite-runner "* ]]; then echo "Exited"; exit 0; fi
            if [[ "$args" == *" ps -q postgres "* ]]; then echo "pg-container-id"; exit 0; fi
            if [[ "$args" == *" ps -aq cite-runner "* ]]; then echo "runner-container-id"; exit 0; fi
            if [[ "$args" == *" up "* && "$args" == *"cite-runner"* ]]; then {hang_cmd}exit {scenario.compose_runner_exit}; fi
            exit 0
            """
        ),
    )
    _write_docker_stub(bin_dir, source_dir, scenario)
    _write_exec(
        bin_dir / "curl",
        "#!/bin/bash\nif [[ \" $* \" == *\" -X POST \"* ]]; then printf '201'; else printf '200'; fi\nexit 0\n",
    )
    _write_exec(bin_dir / "sleep", "#!/bin/bash\nexit 0\n")
    _write_exec(bin_dir / "git", "#!/bin/bash\necho deadbeef\nexit 0\n")


def _execute_runner(spec: RunnerSpec, scenario: RunScenario, proc_timeout: int = 15) -> subprocess.CompletedProcess[str]:
    with tempfile.TemporaryDirectory() as tmp:
        workdir = Path(tmp) / "repo"
        bin_dir = Path(tmp) / "bin"
        source_dir = Path(tmp) / "container-results"
        workdir.mkdir()
        bin_dir.mkdir()
        script_dest = _stage_repo(workdir, spec)
        _write_artifact(source_dir, spec.mode, scenario.artifact_kind)
        if spec.mode in ("wfs20", "wcs20"):
            _write_artifact(workdir / spec.results_rel, spec.mode, scenario.artifact_kind)
        _stage_stubs(bin_dir, source_dir, scenario)
        env = os.environ.copy()
        env["PATH"] = f"{bin_dir}:{env['PATH']}"
        env["HONUA_CITE_SKIP_BUILD"] = "true"
        env["HONUA_CITE_WFS20_TEAMENGINE_PORT"] = "8081"
        if scenario.cite_timeout is not None:
            env["CITE_TIMEOUT"] = str(scenario.cite_timeout)
        return subprocess.run(
            ["bash", str(script_dest), "--skip-build", "--no-cleanup"],
            cwd=workdir,
            env=env,
            stdin=subprocess.DEVNULL,
            check=False,
            capture_output=True,
            text=True,
            timeout=proc_timeout,
        )


class LegacyCiteRunnerEndToEndTests(unittest.TestCase):
    def _assert_runner_matrix(self, spec: RunnerSpec) -> None:
        self.assertEqual(0, _execute_runner(spec, RunScenario("pass")).returncode, spec.script_name)
        crash = _execute_runner(spec, RunScenario("pass", compose_runner_exit=137))
        self.assertNotEqual(0, crash.returncode, f"{spec.script_name} exited 0 on crash 137")
        missing = _execute_runner(spec, RunScenario("missing"))
        self.assertNotEqual(0, missing.returncode, f"{spec.script_name} exited 0 on missing XML")
        malformed = _execute_runner(spec, RunScenario("malformed"))
        self.assertNotEqual(0, malformed.returncode, f"{spec.script_name} exited 0 on malformed XML")

    def test_all_nine_runners_fail_closed_and_pass_cleanly(self) -> None:
        for spec in LEGACY_RUNNERS:
            with self.subTest(runner=spec.script_name):
                self._assert_runner_matrix(spec)

    def test_wfs20_rejects_compliant_with_failed_tests(self) -> None:
        wfs20 = next(spec for spec in LEGACY_RUNNERS if spec.mode == "wfs20")
        proc = _execute_runner(wfs20, RunScenario("compliant_with_failure"))
        self.assertNotEqual(0, proc.returncode)

    def test_inspect_exit_code_catches_masked_crash(self) -> None:
        for spec in (s for s in LEGACY_RUNNERS if s.mode not in ("wfs20", "wcs20")):
            with self.subTest(runner=spec.script_name):
                proc = _execute_runner(spec, RunScenario("pass", inspect_exit=137))
                self.assertEqual(137, proc.returncode, f"{spec.script_name}\n{proc.stdout}\n{proc.stderr}")

    def test_all_ten_runners_enforce_cite_timeout_on_hanging_compose_up(self) -> None:
        for spec in TIMEOUT_RUNNERS:
            with self.subTest(runner=spec.script_name):
                proc = _execute_runner(
                    spec,
                    RunScenario("pass", hang_seconds=20, cite_timeout=1),
                    proc_timeout=5,
                )
                self.assertEqual(124, proc.returncode, f"{spec.script_name}\n{proc.stdout}\n{proc.stderr}")


if __name__ == "__main__":
    unittest.main()
