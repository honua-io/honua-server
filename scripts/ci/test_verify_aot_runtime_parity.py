#!/usr/bin/env python3
"""Offline unit tests for scripts/ci/verify-aot-runtime-parity.py."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import threading
import unittest
from http.server import ThreadingHTTPServer
from pathlib import Path
from unittest import mock

CI_DIR = str(Path(__file__).resolve().parent)
if CI_DIR not in sys.path:
    sys.path.insert(0, CI_DIR)

from aot_parity_fake_server import FakeServerState, make_handler  # noqa: E402


def _load_module():
    path = Path(__file__).with_name("verify-aot-runtime-parity.py")
    spec = importlib.util.spec_from_file_location("verify_aot_runtime_parity", path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class VerifyAotRuntimeParityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.mod = _load_module()

    def setUp(self) -> None:
        log_directory = tempfile.TemporaryDirectory()
        self.addCleanup(log_directory.cleanup)
        self.log_path = Path(log_directory.name) / "container.log"
        self.log_path.write_text('{"@mt":"Application started"}\n', encoding="utf-8")

    def _run_suite(self, state: FakeServerState) -> dict[str, object]:
        cfg = self.mod.ParityConfig(base_url=self._start_server(state), log_file=self.log_path, ga_api_key="test-key")
        return self.mod.run_parity_suite(cfg)

    def _start_server(self, state: FakeServerState) -> str:
        server = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(state))
        thread = threading.Thread(target=server.serve_forever, args=(0.02,), daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        port = server.server_address[1]
        return f"http://127.0.0.1:{port}"

    def test_happy_path_emits_valid_scorecard_and_exits_zero(self) -> None:
        base_url = self._start_server(FakeServerState())
        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "parity.json"
            code = self.mod.main([
                "--base-url",
                base_url,
                "--log-file",
                str(self.log_path),
                "--api-key",
                "test-key",
                "--scorecard",
                str(scorecard_path),
            ])
            self.assertEqual(code, 0)
            data = json.loads(scorecard_path.read_text(encoding="utf-8"))
        self.assertEqual(data["schema"], "honua.eval.aot-runtime-parity.v1")
        self.assertTrue(data["summary"]["passed"])
        self.assertEqual(data["summary"]["failed_probes"], 0)
        self.assertEqual(data["summary"]["reflection_error_count"], 0)
        self.assertTrue(data["gates"]["all_probes_passed"])
        self.assertTrue(data["gates"]["zero_reflection_errors"])
        self.assertGreaterEqual(data["summary"]["total_probes"], 50)

    def test_reflection_error_in_container_log_fails_gate(self) -> None:
        base_url = self._start_server(FakeServerState())
        with tempfile.TemporaryDirectory() as tmp:
            log_path = Path(tmp) / "container.stderr.log"
            log_path.write_text(
                "info: started\n"
                "fail: System.NotSupportedException: JsonSerializerIsReflectionEnabledByDefault\n"
                "warn: IL3050 dynamic code failure\n",
                encoding="utf-8",
            )
            cfg = self.mod.ParityConfig(base_url=base_url, log_file=log_path, ga_api_key="test-key")
            scorecard = self.mod.run_parity_suite(cfg)
        self.assertFalse(scorecard["summary"]["passed"])
        self.assertFalse(scorecard["gates"]["zero_reflection_errors"])
        self.assertEqual(scorecard["summary"]["reflection_error_count"], 2)

    def test_invalid_png_magic_fails_mapserver_probe(self) -> None:
        scorecard = self._run_suite(FakeServerState(corrupt_png=True))
        self.assertFalse(scorecard["summary"]["passed"])
        failed = [p for p in scorecard["probes"] if not p["passed"]]
        self.assertEqual([p["name"] for p in failed], ["mapserver_png_export"])
        self.assertIn("PNG magic", failed[0]["detail"])

    def test_http_500_fails_parity_gate(self) -> None:
        base_url = self._start_server(FakeServerState(fail_odata_500=True))
        code = self.mod.main(["--base-url", base_url, "--log-file", str(self.log_path), "--api-key", "test-key"])
        self.assertEqual(code, 1)

    def test_reflection_leak_in_error_body_is_caught(self) -> None:
        scorecard = self._run_suite(FakeServerState(leak_reflection_in_error=True))
        self.assertFalse(scorecard["summary"]["passed"])
        self.assertFalse(scorecard["gates"]["zero_reflection_errors"])
        self.assertGreaterEqual(scorecard["summary"]["reflection_error_count"], 1)

    def test_mcp_sse_event_framed_response_passes_parity(self) -> None:
        scorecard = self._run_suite(FakeServerState(mcp_sse_response=True))
        self.assertTrue(scorecard["summary"]["passed"])
        mcp_probe = next(p for p in scorecard["probes"] if p["name"] == "mcp_tools_list")
        self.assertTrue(mcp_probe["passed"])
        self.assertIn("1 tools", mcp_probe["detail"])

    def test_mcp_probe_fails_without_tools_or_without_a_complete_descriptor(self) -> None:
        for state in (
            FakeServerState(mcp_tools_need_key="key"),
            FakeServerState(mcp_tool={"name": "list_layers"}),
            FakeServerState(mcp_tool={"name": "", "inputSchema": {}}),
        ):
            with self.subTest(state=state):
                scorecard = self._run_suite(state)
                self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], ["mcp_tools_list"])

    def test_image_mode_grants_enterprise_and_signs_in_only_mcp_and_ga_probes(self) -> None:
        state = FakeServerState(mcp_tools_need_key=self.mod.PARITY_ADMIN_KEY, admin_key=self.mod.PARITY_ADMIN_KEY)
        session = mock.Mock(base_url=self._start_server(state))
        with mock.patch.object(self.mod, "start_container_stack", return_value=session) as start, \
                mock.patch.object(self.mod, "stop_container_stack", return_value="Application started"):
            scorecard = self.mod.run_parity_suite(self.mod.ParityConfig(image="server:candidate"))
        env = start.call_args.args[2].environment
        self.assertIn(f"HONUA_ADMIN_PASSWORD={self.mod.PARITY_ADMIN_KEY}", env)
        self.assertIn("Licensing__DevGrantEdition=Enterprise", env)
        self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], [])
        self.assertIn("/mcp", state.keyed_paths)
        self.assertIn("/sta/v1.1", state.keyed_paths)
        self.assertNotIn("/rest/services/cng/FeatureServer/1000/query?where=1%3D1&outFields=*&f=json", state.keyed_paths)

    def test_error_body_with_http_200_fails_only_the_affected_probe(self) -> None:
        for marker, probe_name in (
            ("outFields=*&f=json", "featureserver_json"),
            ("f=json&bin=", "cap_temporal_histogram"),
            ("f=geojson", "featureserver_geojson"),
            ("f=pbf", "featureserver_pbf"),
            ("f=parquet", "featureserver_parquet"),
            ("/MapServer/export", "mapserver_png_export"),
            ("/ogc/maps", "ogc_api_maps"),
        ):
            with self.subTest(probe=probe_name):
                scorecard = self._run_suite(FakeServerState(error_body_marker=marker))
                self.assertFalse(scorecard["summary"]["passed"])
                self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], [probe_name])

    def test_oauth_callback_must_refuse_the_request_as_malformed(self) -> None:
        for code in (404, 500):
            with self.subTest(code=code):
                scorecard = self._run_suite(FakeServerState(callback_error_code=code))
                self.assertEqual([p["name"] for p in scorecard["probes"] if not p["passed"]], ["oidc_oauth_callback"])

    def test_error_body_with_an_etag_fails_the_conditional_probes(self) -> None:
        scorecard = self._run_suite(FakeServerState(error_in_conditional_body=True))
        self.assertEqual(
            [p["name"] for p in scorecard["probes"] if not p["passed"]],
            ["ogc_weak_etag_304", "odata_conditional"],
        )

    def test_service_exception_report_is_not_a_capabilities_document(self) -> None:
        report = b'<ServiceExceptionReport xmlns="http://www.opengis.net/ogc"/>'
        self.assertFalse(self.mod.validate_reply(
            self.mod.ProbeSpec("wms_130", "ogc_classic", "GET", "/", 200, "capabilities_document"),
            self.mod.HttpReply(200, {"content-type": "text/xml"}, report, 1.0),
        )[0])

    def test_spec_apply_sse_rejects_error_diagnostic_and_failed_nodes(self) -> None:
        spec = self.mod.ProbeSpec("cap_spec_apply", "ga_capability", "POST", "/v1/spec/apply", 200, "spec_apply_sse")
        crashed = (
            b'id: 2\nevent: ApplyCompleted\ndata: {"kind":"ApplyCompleted",'
            b'"diagnostic":{"code":"spec-apply-unhandled","severity":"Error"},'
            b'"summary":{"totalNodes":0,"failedNodes":1,"cancelled":false}}\n\n'
        )
        error_diagnostic_only = (
            b'id: 2\nevent: ApplyCompleted\ndata: {"kind":"ApplyCompleted",'
            b'"diagnostic":{"code":"spec-apply-error","severity":"Error"},'
            b'"summary":{"totalNodes":0,"failedNodes":0,"cancelled":false}}\n\n'
        )
        failed_node = (
            b'id: 2\nevent: ApplyCompleted\ndata: {"kind":"ApplyCompleted",'
            b'"summary":{"totalNodes":1,"failedNodes":1,"cancelled":false}}\n\n'
        )
        cancelled = (
            b'id: 2\nevent: ApplyCompleted\ndata: {"kind":"ApplyCompleted",'
            b'"summary":{"totalNodes":0,"failedNodes":0,"cancelled":true}}\n\n'
        )
        for label, payload in (
            ("crashed", crashed),
            ("error_diagnostic_only", error_diagnostic_only),
            ("failed_node", failed_node),
            ("cancelled", cancelled),
        ):
            with self.subTest(case=label):
                passed, _ = self.mod.validate_reply(
                    spec,
                    self.mod.HttpReply(200, {"content-type": "text/event-stream"}, payload, 1.0),
                )
                self.assertFalse(passed)

    def test_unhandled_exception_in_log_is_counted_apart_from_reflection_errors(self) -> None:
        for line in (
            '{"@mt":"Unhandled exception in {RequestPath} [CorrelationId: {CorrelationId}]: {ErrorMessage}",'
            '"@l":"Error","@x":"System.InvalidOperationException: boom"}',
            "Unhandled exception. System.InvalidOperationException: boom",
            '{"@mt":"Connection id: An unhandled exception was thrown by the application.","@l":"Error"}',
            '{"@mt":"Database unavailable for {RequestPath} [CorrelationId: {CorrelationId}]","@l":"Warning"}',
            '{"@mt":"No database connection became free in this server\'s pool for {RequestPath} '
            '[CorrelationId: {CorrelationId}]","@l":"Warning"}',
            '{"@mt":"The database accepted the connection but did not answer in time for {RequestPath} '
            '[CorrelationId: {CorrelationId}]","@l":"Warning"}',
            '{"@mt":"Host terminated","@l":"Fatal"}',
            "Process terminated. Assertion failed.",
            '{"@mt":"BackgroundService failed","@l":"Error","@x":"System.InvalidOperationException: boom"}',
        ):
            with self.subTest(line=line):
                self.log_path.write_text(f'{{"@mt":"Application started"}}\n{line}\n{line}\n', encoding="utf-8")
                scorecard = self._run_suite(FakeServerState())
                self.assertEqual(scorecard["summary"]["unhandled_exceptions"], 2)
                self.assertEqual(scorecard["summary"]["reflection_error_count"], 0)
                self.assertFalse(scorecard["gates"]["zero_unhandled_exceptions"])
                self.assertFalse(scorecard["summary"]["passed"])

    def test_unreadable_log_fails_instead_of_counting_zero_exceptions(self) -> None:
        for prepare in (lambda: self.log_path.write_text("", encoding="utf-8"), self.log_path.unlink):
            prepare()
            scorecard = self._run_suite(FakeServerState())
            self.assertIsNone(scorecard["summary"]["unhandled_exceptions"])
            self.assertFalse(scorecard["summary"]["passed"])

    def test_scan_reflection_errors_detects_all_required_patterns(self) -> None:
        sample = (
            "System.NotSupportedException: boom\n"
            "MissingMetadataException in type Foo\n"
            "JsonSerializerIsReflectionEnabledByDefault was false\n"
            "warning IL2026 trim issue\n"
            "warning IL3050 aot issue\n"
            "benign info line"
        )
        found = self.mod.scan_reflection_errors(sample)
        self.assertEqual(len(found), 5)


if __name__ == "__main__":
    unittest.main()
