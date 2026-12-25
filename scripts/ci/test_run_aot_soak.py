#!/usr/bin/env python3
"""Offline unit tests for scripts/ci/run-aot-soak.py."""

from __future__ import annotations

import importlib.util
import json
import os
import sys
import tempfile
import threading
import time
import unittest
from dataclasses import dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest import mock

CI_DIR = str(Path(__file__).resolve().parent)
if CI_DIR not in sys.path:
    sys.path.insert(0, CI_DIR)

from feature_response_samples import (  # noqa: E402
    GEOSERVICES_ERROR,
    MAP_IMAGE,
    QUERY_GEOJSON,
    VECTOR_TILE,
    feature_query_sample,
)


def _load_module():
    path = Path(__file__).with_name("run-aot-soak.py")
    spec = importlib.util.spec_from_file_location("run_aot_soak", path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


@dataclass
class FakeSoakState:
    """Fault switches for the local soak test HTTP server."""

    return_500: bool = False
    answer_delay_seconds: float = 0.0
    error_body_marker: str | None = None
    truncated_marker: str | None = None
    required_api_keys: tuple[str, ...] = ()
    seen_api_keys: set[str] | None = None


def _served_answer(path: str) -> tuple[str, bytes]:
    if "/FeatureServer/" in path:
        return feature_query_sample(path)
    if "/MapServer/export" in path:
        return MAP_IMAGE
    if "/items" in path:
        return QUERY_GEOJSON
    if "/tiles/" in path:
        return VECTOR_TILE
    if path == "/healthz/ready":
        return "text/plain", b"Ready"
    if path == "/odata":
        return "application/json", b'{"value":[{"name":"Layers"}]}'
    return "application/json", b'{"collections":[{"id":"1000"}]}'


def _accepts_api_key(state: FakeSoakState, presented: str | None) -> bool:
    if not state.required_api_keys:
        return True
    if presented not in state.required_api_keys:
        return False
    if state.seen_api_keys is not None:
        state.seen_api_keys.add(presented)
    return True


def _make_handler(state: FakeSoakState):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: object) -> None:
            return

        def do_GET(self) -> None:
            time.sleep(state.answer_delay_seconds)
            if not _accepts_api_key(state, self.headers.get("X-API-Key")):
                self._reply(503, "application/json", b'{"error":"caller_shed"}')
                return
            if state.return_500 and "f=json" in self.path:
                self._reply(500, "application/json", b'{"error":"boom"}')
                return
            if state.error_body_marker and state.error_body_marker in self.path:
                self._reply(200, *GEOSERVICES_ERROR)
                return
            if state.truncated_marker and state.truncated_marker in self.path:
                self._reply_truncated()
                return
            self._reply(200, *_served_answer(self.path))

        def _reply_truncated(self) -> None:
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", "1000")
            self.end_headers()
            self.wfile.write(b'{"features":[')

        def _reply(self, status: int, ctype: str, body: bytes) -> None:
            self.send_response(status)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    return Handler


class RunAotSoakTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.mod = _load_module()

    def _start_server(self, state: FakeSoakState) -> str:
        server = ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(state))
        thread = threading.Thread(target=server.serve_forever, args=(0.02,), daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        port = server.server_address[1]
        return f"http://127.0.0.1:{port}"

    def test_happy_path_emits_valid_soak_scorecard_and_exits_zero(self) -> None:
        base_url = self._start_server(FakeSoakState())
        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "soak.json"
            code = self.mod.main([
                "--base-url", base_url,
                "--duration", "0.25",
                "--concurrency", "4",
                "--scorecard", str(scorecard_path),
            ])
            self.assertEqual(code, 0)
            data = json.loads(scorecard_path.read_text(encoding="utf-8"))
        self.assertEqual(data["schema"], "honua.eval.aot-soak.v1")
        self.assertTrue(data["summary"]["passed"])
        self.assertGreater(data["summary"]["total_requests"], 0)
        self.assertEqual(data["summary"]["error_count"], 0)
        self.assertIn("p50", data["summary"]["latency_ms"])
        self.assertIn("p95", data["summary"]["latency_ms"])
        self.assertIn("p99", data["summary"]["latency_ms"])
        self.assertTrue(data["gates"]["error_rate_ok"])
        self.assertTrue(data["gates"]["rss_drift_ok"])
        self.assertTrue(data["gates"]["zero_restarts_ok"])

    def test_5xx_failure_on_a_slow_server_gates_soak_exit_code(self) -> None:
        base_url = self._start_server(FakeSoakState(return_500=True, answer_delay_seconds=0.3))
        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "soak-fail.json"
            code = self.mod.main([
                "--base-url", base_url,
                "--duration", "0.25",
                "--concurrency", "4",
                "--max-error-rate", "0.0",
                "--scorecard", str(scorecard_path),
            ])
            self.assertEqual(code, 1)
            data = json.loads(scorecard_path.read_text(encoding="utf-8"))
        self.assertFalse(data["summary"]["passed"])
        self.assertFalse(data["gates"]["error_rate_ok"])
        self.assertGreater(data["summary"]["error_count"], 0)

    def test_worker_makes_one_request_when_the_deadline_has_passed(self) -> None:
        cfg = self.mod.SoakConfig(base_url=self._start_server(FakeSoakState()))
        samples = self.mod._worker_loop(0, cfg, time.monotonic() - 1.0)
        self.assertEqual([(sample.route, sample.ok) for sample in samples], [("featureserver_json", True)])

    def _run_failing_soak(self, state: FakeSoakState) -> dict[str, object]:
        base_url = self._start_server(state)
        one_worker_per_route = len(self.mod.build_routes(self.mod.SoakConfig(base_url=base_url)))
        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "soak-fail.json"
            code = self.mod.main([
                "--base-url", base_url, "--duration", "0.25", "--concurrency", str(one_worker_per_route),
                "--scorecard", str(scorecard_path),
            ])
            self.assertEqual(code, 1)
            return json.loads(scorecard_path.read_text(encoding="utf-8"))["summary"]

    def test_geoservices_error_body_with_http_200_fails_the_soak(self) -> None:
        for route, marker in (
            ("featureserver_json", "f=json"),
            ("featureserver_pbf", "f=pbf"),
            ("mapserver_export", "/MapServer/export"),
        ):
            with self.subTest(route=route):
                summary = self._run_failing_soak(FakeSoakState(error_body_marker=marker))
                stats = summary["per_route"][route]
                self.assertGreater(summary["error_count"], 0)
                self.assertEqual(stats["errors"], stats["requests"])
                self.assertTrue(stats["first_error"])
                self.assertEqual(summary["error_count"], stats["errors"])

    def test_connection_dropped_mid_body_is_an_error_sample(self) -> None:
        summary = self._run_failing_soak(FakeSoakState(truncated_marker="f=json"))
        self.assertGreater(summary["per_route"]["featureserver_json"]["errors"], 0)

    def test_rss_drift_leak_is_detected_and_fails_gate(self) -> None:
        samples = [
            self.mod.RssSample(120.0, 100.0),
            self.mod.RssSample(150.0, 101.0),
            self.mod.RssSample(180.0, 102.0),
            self.mod.RssSample(360.0, 112.0),
            self.mod.RssSample(500.0, 120.0),
            self.mod.RssSample(560.0, 124.0),
            self.mod.RssSample(600.0, 126.0),
        ]
        cfg = self.mod.SoakConfig(
            base_url="http://127.0.0.1:8080",
            container_name="honua-aot",
            duration=600.0,
            max_rss_drift_pct=5.0,
        )
        outcome = self.mod.SoakOutcome(
            samples=[self.mod.RequestSample("health_ready", 200, 1.5, True)],
            rss_samples=samples,
            restart_count=0,
            elapsed_s=600.0,
        )
        scorecard = self.mod.build_scorecard(cfg, outcome)
        self.assertFalse(scorecard["summary"]["passed"])
        self.assertFalse(scorecard["gates"]["rss_drift_ok"])
        self.assertGreater(scorecard["summary"]["rss"]["drift_pct"], 20.0)
        self.assertGreater(scorecard["summary"]["rss"]["slope_mb_per_min"], 0.0)

    def test_stable_rss_and_zero_restarts_pass_gate(self) -> None:
        base_url = self._start_server(FakeSoakState())
        readings = iter([120.0, 120.5, 121.0, 120.8, 121.2, 121.0])
        deps = self.mod.SoakDeps(
            rss_reader=lambda _name: next(readings, 121.0),
            restart_reader=lambda _name: 0,
        )
        cfg = self.mod.SoakConfig(
            base_url=base_url,
            container_name="honua-aot",
            duration=1.0,
            concurrency=2,
            sample_interval=0.05,
            max_rss_drift_pct=5.0,
        )
        outcome = self.mod.run_soak(cfg, deps)
        scorecard = self.mod.build_scorecard(cfg, outcome)
        self.assertTrue(scorecard["summary"]["passed"])
        self.assertTrue(scorecard["gates"]["rss_drift_ok"])
        self.assertGreaterEqual(scorecard["summary"]["rss"]["sample_count"], 2)

    def test_rss_sampling_that_stops_early_fails_drift_gate(self) -> None:
        cfg = self.mod.SoakConfig(base_url="http://127.0.0.1:8080", container_name="aot")
        for elapsed_samples in ((600.0,), (130.0, 150.0, 200.0)):
            with self.subTest(elapsed_samples=elapsed_samples):
                outcome = self.mod.SoakOutcome(
                    samples=[self.mod.RequestSample("health_ready", 200, 1.0, True)],
                    rss_samples=[self.mod.RssSample(elapsed, 100.0) for elapsed in elapsed_samples],
                    restart_count=0,
                    elapsed_s=610.0,
                )
                self.assertFalse(self.mod.build_scorecard(cfg, outcome)["gates"]["rss_drift_ok"])

    def test_container_restart_fails_zero_restarts_gate(self) -> None:
        cfg = self.mod.SoakConfig(base_url="http://127.0.0.1:8080", container_name="aot")
        outcome = self.mod.SoakOutcome(
            samples=[self.mod.RequestSample("health_ready", 200, 1.0, True)],
            rss_samples=[self.mod.RssSample(10.0, 100.0)],
            restart_count=1,
            elapsed_s=10.0,
        )
        scorecard = self.mod.build_scorecard(cfg, outcome)
        self.assertFalse(scorecard["summary"]["passed"])
        self.assertFalse(scorecard["gates"]["zero_restarts_ok"])

    def test_missing_container_telemetry_fails_gates_when_container_name_set(self) -> None:
        base_url = self._start_server(FakeSoakState())
        deps = self.mod.SoakDeps(
            rss_reader=lambda _name: None,
            restart_reader=lambda _name: None,
        )
        cfg = self.mod.SoakConfig(
            base_url=base_url,
            container_name="missing-aot-container",
            duration=0.15,
            concurrency=2,
            sample_interval=0.05,
        )
        outcome = self.mod.run_soak(cfg, deps)
        scorecard = self.mod.build_scorecard(cfg, outcome)
        self.assertFalse(scorecard["summary"]["passed"])
        self.assertFalse(scorecard["gates"]["rss_drift_ok"])
        self.assertFalse(scorecard["gates"]["zero_restarts_ok"])
        self.assertIsNone(scorecard["summary"]["restart_count"])

    def test_parse_mem_usage_mb_handles_docker_units(self) -> None:
        self.assertEqual(self.mod.parse_mem_usage_mb("128.5MiB / 512MiB"), 128.5)
        self.assertEqual(self.mod.parse_mem_usage_mb("0.5GiB / 2GiB"), 512.0)
        self.assertEqual(self.mod.parse_mem_usage_mb("512KiB / 512MiB"), 0.5)
        self.assertIsNone(self.mod.parse_mem_usage_mb("invalid"))

    def test_api_keys_from_env_rotate_across_workers_without_leaking_to_scorecard(self) -> None:
        secrets = ("soak-test-key-one", "soak-test-key-two")
        seen: set[str] = set()
        base_url = self._start_server(FakeSoakState(required_api_keys=secrets, seen_api_keys=seen))
        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "soak-auth.json"
            with mock.patch.dict(os.environ, {"TEST_SOAK_KEYS": ",".join(secrets)}):
                code = self.mod.main([
                    "--base-url", base_url,
                    "--duration", "0.25",
                    "--concurrency", "4",
                    "--api-keys-env", "TEST_SOAK_KEYS",
                    "--scorecard", str(scorecard_path),
                ])
            raw_scorecard = scorecard_path.read_text(encoding="utf-8")
            self.assertEqual(code, 0)
            self.assertEqual(seen, set(secrets))
            for secret in secrets:
                self.assertNotIn(secret, raw_scorecard)
            self.assertEqual(json.loads(raw_scorecard)["summary"]["error_count"], 0)

        with tempfile.TemporaryDirectory() as tmp:
            scorecard_path = Path(tmp) / "soak-anon.json"
            with mock.patch.dict(os.environ, {}, clear=False):
                os.environ.pop("TEST_SOAK_KEYS", None)
                code = self.mod.main([
                    "--base-url", base_url,
                    "--duration", "0.25",
                    "--concurrency", "4",
                    "--api-keys-env", "TEST_SOAK_KEYS",
                    "--scorecard", str(scorecard_path),
                ])
            self.assertEqual(code, 1)
            self.assertGreater(json.loads(scorecard_path.read_text(encoding="utf-8"))["summary"]["error_count"], 0)


if __name__ == "__main__":
    unittest.main()
