# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the control endpoint, the second origin and the two programs that an environment starts."""

from __future__ import annotations

from contextlib import closing
import http.client
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from fault_test_case import WAIT_SECONDS, ProxyTestCase  # noqa: E402
from request_log import control_server, serve_in_background  # noqa: E402

ATTEMPTS = 3
START_SECONDS = 30


class ControlTests(ProxyTestCase):
    def control_call(self, method, path, document=None):
        status, _, body = self.call(self.control, method, path, body=None if document is None else json.dumps(document))
        return status, json.loads(body)

    def test_every_route_answers_with_its_status_and_document(self):
        self.assertEqual(self.control_call("GET", "/health"), (200, {"status": "ready"}))
        self.assertEqual(self.control_call("PUT", "/credentials", {"values": ["token"]}), (200, {}))
        self.assertEqual(self.control_call("GET", "/faults"), (200, []))
        self.arm(kind="refuse")
        self.assertEqual(self.control_call("DELETE", "/faults"), (200, {}))
        self.assertEqual(self.control_call("GET", "/faults"), (200, []))
        self.send("GET", "/item")
        status, entries = self.control_call("GET", "/log")
        self.assertEqual((status, len(entries)), (200, 2))
        self.assertEqual(self.control_call("DELETE", "/log"), (200, {}))
        self.assertEqual(self.control_call("GET", "/log"), (200, []))

    def test_what_the_endpoint_does_not_know_is_not_found(self):
        without_faults = control_server(("127.0.0.1", 0), self.second_log)
        serve_in_background(without_faults)
        self.addCleanup(without_faults.server_close)
        self.addCleanup(without_faults.shutdown)
        for server, method, path in ((self.control, "GET", "/unknown"), (self.control, "PUT", "/log"), (without_faults, "GET", "/faults")):
            status, _, body = self.call(server, method, path)
            self.assertEqual((status, json.loads(body)), (404, {"error": "no such route"}))
        self.assertEqual(self.call(without_faults, "GET", "/health")[0], 200)

    def test_a_credential_that_is_no_text_is_refused(self):
        self.assertEqual(self.control_call("PUT", "/credentials", {"values": [5]})[0], 400)

    def test_the_second_origin_answers_an_empty_result(self):
        status, headers, body = self.call(self.second_origin, "GET", "/page")
        document = json.loads(body)
        self.assertEqual((status, document["features"], document["numberReturned"]), (200, [], 0))
        self.assertNotIn("Access-Control-Allow-Origin", headers)
        self.assertEqual([entry.get("status") for entry in self.second_log.entries()], [None, 200])


def free_ports(count: int) -> list[int]:
    listeners = [socket.create_server(("127.0.0.1", 0)) for _ in range(count)]
    try:
        return [listener.getsockname()[1] for listener in listeners]
    finally:
        for listener in listeners:
            listener.close()


class ProgramTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)

    def start(self, name, **options):
        """Start the program, and return its port and its control port. Another process can take a free port first."""
        for attempt in range(ATTEMPTS):
            port, control_port = free_ports(2)
            log = self.directory / f"{name}-{attempt}.jsonl"
            program = self.run_program(name, **{"port": port, "control-port": control_port, "log": log, **options})
            if self.is_ready(program, port, log):
                return port, control_port
        self.fail(f"{name} does not start")

    def run_program(self, name, **options):
        program = subprocess.Popen(
            [sys.executable, SUITE_DIR / "faults" / name, *(f"--{option}={value}" for option, value in options.items())],
            cwd=self.directory, env={**os.environ, "CONFORMANCE_CREDENTIALS": '["token-1"]'}, stderr=subprocess.DEVNULL)
        self.addCleanup(program.wait, START_SECONDS)
        self.addCleanup(program.terminate)
        return program

    def is_ready(self, program, port, log):
        """Whether the program itself answers. Another process on the port leaves the log of this one empty."""
        deadline = time.monotonic() + START_SECONDS
        while time.monotonic() < deadline and program.poll() is None:
            try:
                self.get(port, "/ready")
                if log.exists() and log.read_text(encoding="utf-8"):
                    return True
            except (OSError, ValueError, http.client.HTTPException):
                """It does not listen yet, or something else answered."""
            time.sleep(0.05)
        return False

    def get(self, port, path, **headers):
        return self.ask("GET", port, path, *headers.items())

    @staticmethod
    def ask(method, port, path, *headers):
        with closing(http.client.HTTPConnection("127.0.0.1", port, timeout=WAIT_SECONDS)) as connection:
            connection.request(method, path, headers=dict(headers))
            return json.loads(connection.getresponse().read())

    def test_the_programs_serve_and_log_the_credential_they_were_given(self):
        second, second_control = self.start("second_origin.py")
        origin = f"http://127.0.0.1:{second}"
        proxy, proxy_control = self.start("proxy.py", **{
            "upstream": origin, "grpc-upstream": origin, "second-origin": origin, "public-origin": "http://public.test"})
        for control_port in (proxy_control, second_control):
            self.ask("DELETE", control_port, "/log")
        self.assertEqual(self.get(proxy, "/gis/item", Authorization="Bearer token-1")["features"], [])
        for control_port, path in ((proxy_control, "/gis/item"), (second_control, "/item")):
            request, response = self.get(control_port, "/log")
            self.assertEqual((request["path"], request["credentialIn"], response["status"]), (path, ["header"], 200))


if __name__ == "__main__":
    unittest.main()
