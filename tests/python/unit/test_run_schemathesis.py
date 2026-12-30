# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""The Schemathesis gate passes only when its blocking checks ran and found nothing."""

from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path
from typing import NamedTuple

import pytest

REPO_ROOT = Path(__file__).resolve().parents[3]
GATE = REPO_ROOT / "scripts/conformance/ogcapi/run-schemathesis.sh"

CLEAN = '<testsuites><testsuite><testcase name="GET /ogc"/></testsuite></testsuites>'
FAILED = '<testsuites><testsuite><testcase name="GET /ogc"><failure message="500"/></testcase></testsuite></testsuites>'
ERRORED = '<testsuites><testsuite><testcase name="GET /ogc"><error message="reset"/></testcase></testsuite></testsuites>'
SKIPPED = '<testsuites><testsuite><testcase name="GET /ogc"><skipped/></testcase></testsuite></testsuites>'
EMPTY = "<testsuites><testsuite/></testsuites>"

# Stands in for the schemathesis package: answers the blocking pass from the environment, the advisory pass with 0.
STUB_CLI = '''
import os
import pathlib
import sys


def schemathesis():
    arguments = sys.argv[1:]
    if "--report-junit-path" not in arguments and "--report-dir" not in arguments:
        sys.exit(0)
    print(os.environ["STUB_OUTPUT"])
    if os.environ["STUB_JUNIT"]:
        option = "--report-junit-path" if "--report-junit-path" in arguments else "--report-dir"
        target = pathlib.Path(arguments[arguments.index(option) + 1])
        (target if option == "--report-junit-path" else target / "junit.xml").write_text(os.environ["STUB_JUNIT"])
    sys.exit(int(os.environ["STUB_EXIT"]))
'''


class BlockingPass(NamedTuple):
    exit_code: int
    output: str
    junit: str


def run_gate(tmp_path: Path, blocking: BlockingPass) -> subprocess.CompletedProcess[str]:
    package = tmp_path / "stub/schemathesis"
    package.mkdir(parents=True)
    (package / "__init__.py").write_text("")
    (package / "cli.py").write_text(STUB_CLI)
    environment = {
        **os.environ,
        "PYTHONPATH": str(package.parent),
        "PYTHON_BIN": sys.executable,
        "SCHEMATHESIS_REPORT_DIR": str(tmp_path / "report"),
        "STUB_EXIT": str(blocking.exit_code),
        "STUB_OUTPUT": blocking.output,
        "STUB_JUNIT": blocking.junit,
    }
    return subprocess.run(["bash", str(GATE)], env=environment, capture_output=True, text=True, check=False)


def test_clean_run_passes(tmp_path: Path) -> None:
    result = run_gate(tmp_path, BlockingPass(0, "No issues found", CLEAN))
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.parametrize(
    "blocking",
    [
        pytest.param(BlockingPass(1, "Schema Loading Error\nFailed to load schema: 404", ""), id="schema-not-loaded"),
        pytest.param(BlockingPass(1, "Traceback (most recent call last):", ""), id="crash"),
        pytest.param(BlockingPass(2, "Error: No such option", ""), id="rejected-option"),
        pytest.param(BlockingPass(1, "\x1b[31mFailures:\x1b[0m", FAILED), id="coloured-failures-header"),
        pytest.param(BlockingPass(1, "Network Error", ERRORED), id="network-error-after-retries"),
        pytest.param(BlockingPass(1, "Failures:", FAILED), id="failures"),
        pytest.param(BlockingPass(0, "No operations", EMPTY), id="no-operation"),
        pytest.param(BlockingPass(0, "All skipped", SKIPPED), id="every-operation-skipped"),
        pytest.param(BlockingPass(0, "No report", ""), id="no-report"),
    ],
)
def test_run_that_does_not_prove_the_checks_fails(tmp_path: Path, blocking: BlockingPass) -> None:
    result = run_gate(tmp_path, blocking)
    assert result.returncode != 0, result.stdout + result.stderr
    assert "PASSED" not in result.stdout
