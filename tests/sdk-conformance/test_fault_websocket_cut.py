# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Tests for RFC 6455 frame-aware cut faults on WebSocket upgrades."""

from __future__ import annotations

from pathlib import Path
import socket
import sys
import tempfile
import threading
import unittest

TESTS_ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(TESTS_ROOT))
sys.path.insert(0, str(TESTS_ROOT / "faults"))

from content import PathPrefix, StreamCut  # noqa: E402
from fault_rules import Faults  # noqa: E402
from proxy import ProxyContext, ProxySettings, proxy_server  # noqa: E402
from request_log import Credentials, RequestLog  # noqa: E402
from websocket_cut import cut_websocket_after_events, cut_websocket_chunks  # noqa: E402


def ws_frame(payload: bytes, opcode: int = 0x1) -> bytes:
    return _encode_frame(payload, 0x80 | opcode)


def ws_fragment(payload: bytes, opcode: int) -> bytes:
    return _encode_frame(payload, opcode)


def _encode_frame(payload: bytes, first: int) -> bytes:
    length = len(payload)
    if length < 126:
        header = bytes([first, length])
    elif length < 65536:
        header = bytes([first, 126]) + length.to_bytes(2, "big")
    else:
        header = bytes([first, 127]) + length.to_bytes(8, "big")
    return header + payload


def collect_until_cut(chunks):
    sent = bytearray()
    cut = False
    try:
        for chunk in chunks:
            sent += chunk
    except StreamCut:
        cut = True
    return bytes(sent), cut


def read_all(sock: socket.socket) -> bytes:
    sock.settimeout(3.0)
    data = bytearray()
    while True:
        try:
            chunk = sock.recv(4096)
        except OSError:
            break
        if not chunk:
            break
        data += chunk
    return bytes(data)


class WebSocketCutUnitTests(unittest.TestCase):
    def test_after_events_cuts_on_frame_boundary_and_ignores_control_frames(self):
        faults = Faults()
        fault = faults.arm({"kind": "cut", "afterEvents": 1, "eventText": "evt"})
        ping = ws_frame(b"evt-ping", opcode=0x9)
        first = ws_frame(b'{"id":"evt-1"}')
        second = ws_frame(b'{"id":"evt-2"}')
        stream = iter([ping + first + second])
        from fault_rules import Fault
        sent, cut = collect_until_cut(cut_websocket_chunks(Fault(fault, 0), stream))
        self.assertTrue(cut)
        self.assertEqual(sent, ping + first)

    def test_after_events_reassembles_fragmented_messages(self):
        part1 = ws_fragment(b'{"id":"ev', opcode=0x1)
        part2 = ws_frame(b't-1"}', opcode=0x0)
        trailing = ws_frame(b'{"id":"evt-2"}')
        sent, cut = collect_until_cut(cut_websocket_after_events(iter([part1, part2, trailing]), b"evt-1", 1))
        self.assertTrue(cut)
        self.assertEqual(sent, part1 + part2)

    def test_after_events_handles_extended_16bit_payload(self):
        payload = b"x" * 200 + b"marker"
        target = ws_frame(payload)
        trailing = ws_frame(b"after")
        sent, cut = collect_until_cut(cut_websocket_after_events(iter([target[:50], target[50:] + trailing]), b"marker", 1))
        self.assertTrue(cut)
        self.assertEqual(sent, target)


class WebSocketCutProxyTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.log = RequestLog(Path(self.temp.name) / "log.jsonl", Credentials([]))
        self.addCleanup(self.log.close)
        self.faults = Faults()
        self.listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(4)
        self.addCleanup(self.listener.close)
        host, port = self.listener.getsockname()
        settings = ProxySettings(
            f"http://{host}:{port}", f"http://{host}:{port}", "http://second.invalid",
            PathPrefix("http://proxy.invalid", "/gis"))
        self.server = proxy_server(("127.0.0.1", 0), ProxyContext(settings, self.faults, self.log))
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.addCleanup(self._stop_server)

    def _stop_server(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2.0)

    def _serve_frames(self, frames: bytes, seen_heads: list[bytes]) -> threading.Thread:
        def handler():
            conn, _ = self.listener.accept()
            with conn:
                buf = bytearray()
                while b"\r\n\r\n" not in buf and (chunk := conn.recv(4096)):
                    buf += chunk
                head, _, _ = bytes(buf).partition(b"\r\n\r\n")
                seen_heads.append(head)
                conn.sendall(
                    b"HTTP/1.1 101 Switching Protocols\r\n"
                    b"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ok\r\n\r\n"
                    + frames)
        thread = threading.Thread(target=handler, daemon=True)
        thread.start()
        return thread

    def _open_ws(self, extra_headers: str = "", path: str = "/gis/ws") -> socket.socket:
        host, port = self.server.server_address
        sock = socket.create_connection((host, port), timeout=3.0)
        sock.sendall(
            f"GET {path} HTTP/1.1\r\nHost: test\r\nUpgrade: websocket\r\n"
            f"Connection: Upgrade\r\nSec-WebSocket-Key: abc123\r\n{extra_headers}\r\n".encode("latin-1"))
        return sock

    def _serve_status(self, status_line: bytes, body: bytes) -> threading.Thread:
        def handler():
            conn, _ = self.listener.accept()
            with conn:
                buf = bytearray()
                while b"\r\n\r\n" not in buf and (chunk := conn.recv(4096)):
                    buf += chunk
                conn.sendall(
                    status_line + f"Content-Length: {len(body)}\r\n\r\n".encode("latin-1") + body)
        thread = threading.Thread(target=handler, daemon=True)
        thread.start()
        return thread

    def _logged(self):
        return self.log.entries()

    def test_cut_after_events_stops_stream_consumes_fault_and_strips_extensions(self):
        self.faults.arm({"id": "ws-cut", "kind": "cut", "afterEvents": 1, "eventText": "feature", "times": 1})
        first = ws_frame(b'{"type":"feature","n":1}')
        second = ws_frame(b'{"type":"feature","n":2}')
        seen_heads: list[bytes] = []
        upstream = self._serve_frames(first + second, seen_heads)
        with self._open_ws("Sec-WebSocket-Extensions: permessage-deflate\r\n") as client:
            payload = read_all(client)
        upstream.join(timeout=2.0)
        _, _, body = payload.partition(b"\r\n\r\n")
        self.assertEqual(body, first)
        self.assertNotIn(b"permessage-deflate", seen_heads[0].lower())
        self.assertEqual(self.faults.describe()[0]["remaining"], 0)
        entry = self._logged()[-1]
        self.assertEqual((entry["outcome"], entry["status"], entry["sentBytes"]), ("stream-cut", 101, len(first)))

    def test_cut_after_bytes_cuts_mid_frame(self):
        self.faults.arm({"id": "ws-bytes", "kind": "cut", "afterBytes": 5, "times": 1})
        frame = ws_frame(b"0123456789abcdef")
        seen_heads: list[bytes] = []
        upstream = self._serve_frames(frame, seen_heads)
        with self._open_ws() as client:
            payload = read_all(client)
        upstream.join(timeout=2.0)
        _, _, body = payload.partition(b"\r\n\r\n")
        self.assertEqual(body, frame[:5])
        entry = self._logged()[-1]
        self.assertEqual((entry["outcome"], entry["status"], entry["sentBytes"]), ("stream-cut", 101, 5))

    def test_unused_cut_fault_is_withdrawn_when_upstream_closes_early(self):
        self.faults.arm({"id": "ws-miss", "kind": "cut", "afterEvents": 2, "eventText": "feature", "times": 1})
        only = ws_frame(b'{"type":"feature","n":1}')
        seen_heads: list[bytes] = []
        upstream = self._serve_frames(only, seen_heads)
        with self._open_ws() as client:
            payload = read_all(client)
        upstream.join(timeout=2.0)
        _, _, body = payload.partition(b"\r\n\r\n")
        self.assertEqual(body, only)
        self.assertEqual(self.faults.describe()[0]["remaining"], 1)
        self.assertEqual((self._logged()[-1]["outcome"], self._logged()[-1]["status"]), ("forwarded", 101))

    def test_w10_upgrade_attempts_are_each_logged_with_timestamps(self):
        stream_path = "/api/v1/streaming/features"
        self.faults.arm({
            "id": "w10-cut", "kind": "cut", "afterEvents": 2, "eventText": "feature-change",
            "times": 2, "match": {"path": "/streaming/features$"}})
        self.faults.arm({
            "id": "w10-refuse", "kind": "refuse", "times": 5,
            "match": {"path": "/streaming/features$"}})
        three_events = b"".join(ws_frame(f'{{"event":"feature-change","n":{n}}}'.encode()) for n in (1, 2, 3))
        for _ in range(2):
            seen: list[bytes] = []
            upstream = self._serve_frames(three_events, seen)
            with self._open_ws(path=f"{stream_path}?serviceId=sdk_conformance&layers=72006") as client:
                read_all(client)
            upstream.join(timeout=2.0)
        for _ in range(5):
            with self._open_ws(path=f"{stream_path}?serviceId=sdk_conformance&layers=72006") as client:
                read_all(client)
        seen = []
        upstream = self._serve_frames(ws_frame(b'{"event":"feature-change","n":91}'), seen)
        with self._open_ws(path=f"{stream_path}?serviceId=sdk_conformance&layers=72006") as client:
            payload = read_all(client)
        upstream.join(timeout=2.0)
        self.assertIn(b"101 Switching Protocols", payload)

        requests = [entry for entry in self._logged() if entry["event"] == "request"]
        responses = [entry for entry in self._logged() if entry["event"] == "response"]
        self.assertEqual(len(requests), 8)
        self.assertEqual(len(responses), 8)
        self.assertEqual([entry["path"] for entry in requests], [stream_path] * 8)
        self.assertTrue(all("upgrade" in entry["headerNames"] for entry in requests))
        self.assertEqual(
            [entry["outcome"] for entry in responses],
            ["stream-cut", "stream-cut", *(["connection-refused"] * 5), "forwarded"])
        for req, resp in zip(requests, responses):
            self.assertEqual(req["sequence"], resp["sequence"])
            self.assertIsInstance(req["at"], float)
            self.assertIsInstance(resp["at"], float)
            self.assertLessEqual(req["at"], resp["at"])
        self.assertEqual([req["at"] for req in requests], sorted(req["at"] for req in requests))

    def test_rejected_upgrade_logs_timestamp_and_withdraws_cut_fault(self):
        self.faults.arm({"id": "ws-cut", "kind": "cut", "afterEvents": 1, "eventText": "feature", "times": 1})
        upstream = self._serve_status(b"HTTP/1.1 403 Forbidden\r\n", b"denied")
        with self._open_ws(path="/api/v1/streaming/features") as client:
            payload = read_all(client)
        upstream.join(timeout=2.0)
        self.assertIn(b"403 Forbidden", payload)
        self.assertEqual(self.faults.describe()[0]["remaining"], 1)
        req, resp = self._logged()
        self.assertEqual((req["event"], resp["event"], resp["status"], resp["outcome"]), ("request", "response", 403, "forwarded"))
        self.assertLessEqual(req["at"], resp["at"])

    def test_non_cut_faults_are_withdrawn_on_websocket_upgrade(self):
        for fault_spec in (
            {"id": "ws-delay", "kind": "delay", "milliseconds": 250, "times": 1},
            {"id": "ws-next-link", "kind": "next-link", "times": 1},
        ):
            with self.subTest(kind=fault_spec["kind"]):
                self.faults.clear()
                self.faults.arm(fault_spec)
                frame = ws_frame(b'{"type":"feature","n":1}')
                seen_heads: list[bytes] = []
                upstream = self._serve_frames(frame, seen_heads)
                with self._open_ws(path="/api/v1/streaming/features") as client:
                    payload = read_all(client)
                upstream.join(timeout=2.0)
                self.assertIn(b"101 Switching Protocols", payload)
                described = self.faults.describe()[0]
                self.assertEqual(described["remaining"], 1)
                self.assertEqual(described["fired"], 0)
                resp = self._logged()[-1]
                self.assertEqual((resp["outcome"], resp["status"], resp["fault"]), ("forwarded", 101, None))


if __name__ == "__main__":
    unittest.main()
