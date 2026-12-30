# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""The Schemathesis gate passes only when it checked every operation of the API and found nothing."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import NamedTuple

sys.path.insert(0, str(Path(__file__).resolve().parent))
from schemathesis_reach import problems  # noqa: E402

GATE = Path(__file__).resolve().parent / "run-schemathesis.sh"
LIST = "GET /collections"
JOIN = "POST /collections/{collectionId}/spatial-join"
DOCUMENT = {"paths": {"/collections": {"get": {"responses": {"200": {}, "404": {}}}}}}
FEATURES = {"features": [{"id": 7, "type": "Feature", "geometry": None, "properties": {}}]}

CLEAN = '<testsuites><testsuite><testcase name="GET /collections"/></testsuite></testsuites>'
FAILED = CLEAN.replace("/></testsuite>", '><failure message="500"/></testcase></testsuite>')
ERRORED = FAILED.replace("failure", "error")
SKIPPED = CLEAN.replace("/></testsuite>", "><skipped/></testcase></testsuite>")
PARTLY_SKIPPED = SKIPPED.replace("<testcase", '<testcase name="GET /"/><testcase', 1)
EMPTY = "<testsuites><testsuite/></testsuites>"

# Stands in for the schemathesis package: answers the blocking passes from the environment, the advisory pass with 0.
STUB_CLI = '''
import os
import pathlib
import sys


def schemathesis():
    arguments = sys.argv[1:]
    with open(os.environ["STUB_CALLS"], "a") as calls:
        calls.write(arguments[arguments.index("-u") + 1] + "\\n")
    if "--report-junit-path" not in arguments:
        sys.exit(0)
    print(os.environ["STUB_OUTPUT"])
    if answers := os.environ.get("SCHEMATHESIS_ANSWERS"):
        pathlib.Path(answers).write_text(os.environ["STUB_ANSWERS"])
    if os.environ["STUB_JUNIT"]:
        pathlib.Path(arguments[arguments.index("--report-junit-path") + 1]).write_text(os.environ["STUB_JUNIT"])
    sys.exit(int(os.environ["STUB_EXIT"]))
'''

# One operation, whose answer to the request that should succeed breaks its schema when the environment says so.
STUB_OPERATIONS = '''
import os
from types import SimpleNamespace


def validate_response(response, checks):
    if os.environ["STUB_SEED_FAILURE"]:
        raise AssertionError(os.environ["STUB_SEED_FAILURE"])


def from_url(url):
    case = SimpleNamespace(call=lambda **_: SimpleNamespace(status_code=404), validate_response=validate_response)
    operation = SimpleNamespace(path="/collections", label="GET /collections", Case=lambda **_: case)
    return SimpleNamespace(get_all_operations=lambda: [SimpleNamespace(ok=lambda: operation)])
'''

STUB_PACKAGE = {
    "__init__.py": "from . import openapi",
    "openapi.py": STUB_OPERATIONS,
    "cli.py": STUB_CLI,
    "checks.py": "not_a_server_error = None",
    "core/failures.py": "class FailureGroup(BaseException): pass",
    "specs/openapi/checks.py": "response_schema_conformance = None",
}


class BlockingPass(NamedTuple):
    exit_code: int = 0
    output: str = "No issues found"
    junit: str = CLEAN
    answers: str = "200 GET /collections\n"
    seed_failure: str = ""


class Api(BaseHTTPRequestHandler):
    features = FEATURES

    def do_GET(self) -> None:
        bodies = {
            "/openapi.json": DOCUMENT,
            "/ogc/features/collections": {"collections": [{"id": "1"}, {"id": "2"}]},
            "/ogc/features/collections/1/items": self.features,
        }
        body = bodies.get(self.path.split("?")[0])
        self.send_response(404 if body is None else 200)
        self.end_headers()
        self.wfile.write(json.dumps(body).encode())

    def log_message(self, *_: object) -> None:
        pass


class EmptyApi(Api):
    features = {"features": []}


class GateTests(unittest.TestCase):
    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    def run_gate(self, blocking: BlockingPass, api: type[Api] = Api) -> subprocess.CompletedProcess[str]:
        server = ThreadingHTTPServer(("127.0.0.1", 0), api)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        self.origin = f"http://127.0.0.1:{server.server_port}"
        package = self.root / "stub/schemathesis"
        for name, code in STUB_PACKAGE.items():
            (package / name).parent.mkdir(parents=True, exist_ok=True)
            (package / name).write_text(code)
        environment = {
            **os.environ,
            "PYTHONPATH": str(package.parent),
            "PYTHON_BIN": sys.executable,
            "SCHEMATHESIS_REPORT_DIR": str(self.root / "report"),
            "STUB_CALLS": str(self.root / "calls"),
            "STUB_EXIT": str(blocking.exit_code),
            "STUB_OUTPUT": blocking.output,
            "STUB_JUNIT": blocking.junit,
            "STUB_ANSWERS": blocking.answers,
            "STUB_SEED_FAILURE": blocking.seed_failure,
        }
        command = ["bash", str(GATE), "--base-url", self.origin]
        return subprocess.run(command, env=environment, capture_output=True, text=True, check=False)

    def test_clean_run_against_the_address_of_the_api_passes(self) -> None:
        result = self.run_gate(BlockingPass())
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(set((self.root / "calls").read_text().split()), {f"{self.origin}/ogc/features"})

    def test_run_that_does_not_prove_the_checks_fails(self) -> None:
        cases = {
            "schema not loaded": BlockingPass(1, "Schema Loading Error\nFailed to load schema: 404", ""),
            "crash": BlockingPass(1, "Traceback (most recent call last):", ""),
            "rejected option": BlockingPass(2, "Error: No such option", ""),
            "coloured failures header": BlockingPass(1, "\x1b[31mFailures:\x1b[0m", FAILED),
            "network error after retries": BlockingPass(1, "Network Error", ERRORED),
            "failures": BlockingPass(1, "Failures:", FAILED),
            "failures and exit code 0": BlockingPass(junit=FAILED),
            "no operation": BlockingPass(junit=EMPTY),
            "every operation skipped": BlockingPass(junit=SKIPPED),
            "one operation skipped": BlockingPass(junit=PARTLY_SKIPPED),
            "no report": BlockingPass(junit=""),
            "only not found": BlockingPass(answers="404 GET /collections\n"),
            "no answer": BlockingPass(answers=""),
            "success answer that breaks its schema": BlockingPass(seed_failure="'id' is a required property"),
        }
        for name, blocking in cases.items():
            with self.subTest(name):
                result = self.run_gate(blocking)
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertNotIn("PASSED", result.stdout)

    def test_collection_without_features_fails(self) -> None:
        self.assertNotEqual(self.run_gate(BlockingPass(), EmptyApi).returncode, 0)


class ReachTests(unittest.TestCase):
    document = {"paths": {**DOCUMENT["paths"], "/collections/{collectionId}/spatial-join": {"post": {"responses": {"200": {}}}}}}

    def test_every_operation_needs_a_documented_success_answer(self) -> None:
        for status in ("400", "402", "404", "204"):
            with self.subTest(status):
                found = problems(self.document, [f"200 {LIST}", f"{status} {JOIN}"], {})
                self.assertEqual(found, [f"{JOIN} never gave a documented success answer: {status}"])
        self.assertEqual(problems(self.document, [f"200 {LIST}", f"400 {JOIN}", f"200 {JOIN}"], {}), [])

    def test_listed_operation_is_allowed_only_while_it_exists_and_does_not_succeed(self) -> None:
        listed = {JOIN: "needs a second collection"}
        self.assertEqual(problems(self.document, [f"200 {LIST}"], listed), [])
        self.assertEqual(
            problems(self.document, [f"200 {LIST}", f"200 {JOIN}"], listed),
            [f"{JOIN} succeeds now: remove it from the list"],
        )
        self.assertEqual(problems(DOCUMENT, [f"200 {LIST}"], listed), [f"{JOIN} is not in the document"])

    def test_document_without_operations_fails(self) -> None:
        self.assertEqual(problems({"paths": {}}, [], {}), ["the OpenAPI document lists no operation"])


if __name__ == "__main__":
    unittest.main()
