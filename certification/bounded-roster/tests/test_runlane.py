"""Governed selection and wire proxy tests for the bounded roster."""
import importlib
import io
import json
import os
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "lib"))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "proxy"))
runlane = importlib.import_module("runlane")
record_wire = importlib.import_module("record_wire")


class SelectionTests(unittest.TestCase):
    def test_only_explicit_denominator_retirements_are_excluded(self):
        for name, test_id in runlane.RETIRED_CELLS.items():
            self.assertEqual(test_id, runlane.retired_cell(name, []))

    def test_reinstated_cells_execute(self):
        for name, test_id in runlane.RETIRED_CELLS.items():
            self.assertIsNone(runlane.retired_cell(name, [{"test_ids": [test_id]}]))

    def test_unknown_missing_cell_is_not_suppressed(self):
        self.assertIsNone(runlane.retired_cell("new_cells.typo", []))


class _CaptureHandler(record_wire.Handler):
    def __init__(self, command: str) -> None:
        self.command = command
        self.wfile = io.BytesIO()
        self.captured_status: int | None = None
        self.captured_headers: list[tuple[str, str]] = []
        self.close_connection = False

    def send_response_only(self, code: int, message: str | None = None) -> None:
        self.captured_status = code

    def send_header(self, keyword: str, value: str) -> None:
        self.captured_headers.append((keyword, value))

    def end_headers(self) -> None:
        pass


class WireProxyHeadTests(unittest.TestCase):
    def test_head_preserves_upstream_content_length_and_accept_ranges(self) -> None:
        handler = _CaptureHandler("HEAD")
        handler._send(
            200,
            [("Content-Type", "image/tiff"), ("Accept-Ranges", "bytes"), ("Content-Length", "66038")],
            b"",
        )
        headers = {k.lower(): v for k, v in handler.captured_headers}
        self.assertEqual(200, handler.captured_status)
        self.assertEqual("66038", headers.get("content-length"))
        self.assertEqual("bytes", headers.get("accept-ranges"))
        self.assertEqual(b"", handler.wfile.getvalue())

    def test_get_uses_body_length(self) -> None:
        handler = _CaptureHandler("GET")
        handler._send(
            206,
            [("Content-Type", "image/tiff"), ("Content-Range", "bytes 0-3/66038"), ("Content-Length", "99999")],
            b"II*\x00",
        )
        headers = {k.lower(): v for k, v in handler.captured_headers}
        self.assertEqual(206, handler.captured_status)
        self.assertEqual("4", headers.get("content-length"))
        self.assertEqual("bytes 0-3/66038", headers.get("content-range"))
        self.assertEqual(b"II*\x00", handler.wfile.getvalue())


class WireProxyCredentialTests(unittest.TestCase):
    def _handler(self, headers: dict[str, str]) -> record_wire.Handler:
        handler = _CaptureHandler("GET")
        handler.headers = headers
        return handler

    def test_known_authorization_schemes_are_preserved(self) -> None:
        cases = [
            ({"Authorization": "Bearer secret-token"}, "Bearer"),
            ({"Authorization": "bearer secret-token"}, "Bearer"),
            ({"Authorization": "Basic dXNlcjpwYXNz"}, "Basic"),
            ({"Authorization": "Digest realm=honua"}, "Digest"),
            ({"Authorization": "ApiKey abc123"}, "ApiKey"),
            ({"Authorization": "Bearer\tsecret-token"}, "Bearer"),
            ({"X-API-Key": "secret-key"}, "ApiKey"),
        ]
        for headers, expected in cases:
            with self.subTest(headers=headers):
                self.assertEqual(expected, self._handler(headers)._credential())

    def test_unrecognized_or_spaceless_authorization_values_are_redacted(self) -> None:
        for raw in ("opaque-secret-token", "Token secret", "CustomScheme value"):
            with self.subTest(raw=raw):
                value = self._handler({"Authorization": raw})._credential()
                self.assertEqual("unknown", value)
                self.assertNotIn("secret", value)

    def test_missing_or_blank_authorization_returns_none(self) -> None:
        for headers in ({}, {"Authorization": ""}, {"Authorization": "   "}):
            with self.subTest(headers=headers):
                self.assertIsNone(self._handler(headers)._credential())


class IdentityCommandTests(unittest.TestCase):
    def _run_identity(self, cmd: str, tmp: str) -> tuple[int, dict]:
        obs_dir = Path(tmp) / "obs"
        empty_mod = types.ModuleType("empty_cells")
        empty_mod.CELLS = []
        with (
            mock.patch.dict(os.environ, {
                "ROSTER_LANE_IDENTITY_COMMAND": cmd,
                "ROSTER_OBSERVATIONS": str(obs_dir),
            }),
            mock.patch.dict(sys.modules, {"empty_cells": empty_mod}),
            mock.patch.object(runlane, "load_requirements", return_value=[]),
        ):
            rc = runlane.main(["python", "empty_cells"])
        identity_file = obs_dir / "lanes" / "python.json"
        return rc, json.loads(identity_file.read_text(encoding="utf-8"))

    def test_identity_command_runs_without_shell(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            sentinel = Path(tmp) / "ran"
            cmd = f"{sys.executable} -c 'print(123)' ; touch {sentinel}"
            rc, identity = self._run_identity(cmd, tmp)
            self.assertEqual(0, rc)
            self.assertFalse(sentinel.exists(), "shell metacharacters must not execute")
            self.assertEqual("123", identity["client_identity"])

    def test_identity_command_parses_quoted_arguments(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cmd = f"{sys.executable} -c 'import sys; print(\"3.44.13\")'"
            rc, identity = self._run_identity(cmd, tmp)
            self.assertEqual(0, rc)
            self.assertEqual("3.44.13", identity["client_identity"])

    def test_missing_or_malformed_identity_command_does_not_abort_lane(self) -> None:
        for cmd in ("no-such-roster-identity-binary-xyz", f"{sys.executable} -c 'unterminated"):
            with self.subTest(cmd=cmd), tempfile.TemporaryDirectory() as tmp:
                rc, identity = self._run_identity(cmd, tmp)
                self.assertEqual(0, rc)
                self.assertEqual("", identity["client_identity"])
