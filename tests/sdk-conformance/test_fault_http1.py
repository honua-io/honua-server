# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on what the fault proxy passes on over HTTP/1.1: headers, body framing, streams and lost connections."""

from __future__ import annotations

import http.client
from pathlib import Path
import socket
import struct
import sys
import threading
import time
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))

from fault_test_case import WAIT_SECONDS, ProxyTestCase  # noqa: E402
from exchange import ServerLost  # noqa: E402
from proxy import read_from_server  # noqa: E402
from request_log import METHODS, QuietHandler, reset_socket  # noqa: E402

PUBLIC_LINK = b"http://public.test:5000/item"
EVENT_STREAM = "text/event-stream"


class ScriptedServer(QuietHandler):
    """Answers every request the way the test says."""

    def handle_request(self) -> None:
        body = self.read_body()
        self.server.seen.append((self.command, self.path, body))
        self.server.headers = {name.lower(): value for name, value in self.headers.items()}
        self.server.reply(self)

    def begin_chunks(self, content_type: str) -> None:
        self.send_response_only(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Transfer-Encoding", "chunked")
        self.end_headers()

    def write_chunk(self, chunk: bytes) -> None:
        self.wfile.write(b"%x\r\n%s\r\n" % (len(chunk), chunk))


for http_method in METHODS:
    setattr(ScriptedServer, f"do_{http_method}", ScriptedServer.handle_request)


def whole(body: bytes, status: int = 200, content_type: str = "text/plain"):
    return lambda server: server.send_whole(status, [("Content-Type", content_type)], body)


class ScriptedTestCase(ProxyTestCase):
    upstream_handler = ScriptedServer

    def setUp(self):
        super().setUp()
        self.upstream.reply = whole(b"a reply")

    def connect(self) -> http.client.HTTPConnection:
        connection = http.client.HTTPConnection(*self.proxy.server_address, timeout=WAIT_SECONDS)
        self.addCleanup(connection.close)
        return connection

    def raw(self, request: str) -> socket.socket:
        client = socket.create_connection(self.proxy.server_address, timeout=WAIT_SECONDS)
        self.addCleanup(client.close)
        client.sendall(request.encode())
        return client

    def raw_reply(self, request: str) -> tuple[str, bytes]:
        """The head and the body of a reply after which the connection ends."""
        with self.raw(request).makefile("rb") as reply:
            head, _, body = reply.read().partition(b"\r\n\r\n")
        return head.decode().lower(), body

    def outcomes(self):
        return [(entry["outcome"], entry["fault"] and entry["fault"]["kind"]) for entry in self.logged()]


class RequestTests(ScriptedTestCase):
    def test_the_server_gets_the_headers_that_are_not_about_the_connection(self):
        self.send("POST", "/item", body=b"row", headers={"X-Kept": "1", "Accept-Encoding": "gzip", "TE": "trailers", "Keep-Alive": "5"})
        self.assertEqual(
            {name: value for name, value in self.upstream.headers.items() if name != "host"},
            {"x-kept": "1", "accept-encoding": "gzip", "content-length": "3"})

    def test_a_reply_that_the_proxy_reads_is_asked_for_uncompressed(self):
        for fault, path in (({}, "/gis/item"), ({"kind": "next-link"}, "/item"), ({"kind": "cut", "afterBytes": 1000}, "/item"),
                            ({"kind": "cap", "rows": 5}, "/query")):
            with self.subTest(path=path, **fault):
                if fault:
                    self.arm(**fault)
                self.send("GET", path, headers={"Accept-Encoding": "gzip"})
                self.assertNotIn("accept-encoding", self.upstream.headers)
                self.call(self.control, "DELETE", "/faults")

    def test_an_empty_body_is_announced_when_the_client_announced_it(self):
        for announced, length in (("", None), ("Content-Length: 0\r\n", "0"), ("Transfer-Encoding: chunked\r\n", "0")):
            with self.subTest(announced):
                self.raw_reply(f"POST /item HTTP/1.1\r\nHost: test\r\nConnection: close\r\n{announced}\r\n"
                               + ("0\r\n\r\n" if "chunked" in announced else ""))
                self.assertEqual(self.upstream.headers.get("content-length"), length)

    def test_a_long_chunk_is_read_whole(self):
        rows = b"row " * 40
        self.send("POST", "/item", body=iter([rows]))
        self.assertEqual(self.upstream.seen, [("POST", "/item", rows)])

    def test_only_the_whole_prefix_is_taken_off(self):
        for path in ("/gis", "/gis/", "/gisela", "/item"):
            self.send("GET", path)
        self.assertEqual([seen[1] for seen in self.upstream.seen], ["/", "/", "/gisela", "/item"])
        self.arm(kind="respond", status=503, match={"path": "^/$"})
        self.assertEqual(self.send("GET", "/gis")[0], 503)

    def _start_upgrade_echo_server(self, seen_head: list[bytes]) -> threading.Thread:
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        self.addCleanup(listener.close)
        settings = self.proxy.RequestHandlerClass.context.settings
        original_upstream = settings.upstream
        host, port = listener.getsockname()
        object.__setattr__(settings, "upstream", f"http://{host}:{port}")
        self.addCleanup(object.__setattr__, settings, "upstream", original_upstream)

        def echo_upgrade() -> None:
            conn, _ = listener.accept()
            with conn:
                buf = bytearray()
                while b"\r\n\r\n" not in buf and (chunk := conn.recv(4096)):
                    buf += chunk
                head, _, rest = bytes(buf).partition(b"\r\n\r\n")
                seen_head.append(head)
                conn.sendall(
                    b"HTTP/1.1 101 Switching Protocols\r\n"
                    b"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ok\r\n\r\n" + rest)
                while data := conn.recv(4096):
                    conn.sendall(data)

        server_thread = threading.Thread(target=echo_upgrade, daemon=True)
        server_thread.start()
        return server_thread

    def test_a_connection_upgrade_is_relayed_both_ways(self):
        seen_head: list[bytes] = []
        server_thread = self._start_upgrade_echo_server(seen_head)
        client = self.raw(
            "GET /gis/ws HTTP/1.1\r\nHost: test\r\nUpgrade: websocket\r\n"
            "Connection: Upgrade\r\nSec-WebSocket-Key: abc123\r\n\r\npipelined")
        client.settimeout(WAIT_SECONDS)
        reply = b""
        while b"\r\n\r\n" not in reply:
            reply += client.recv(4096)
        head, _, rest = reply.partition(b"\r\n\r\n")
        self.assertIn(b" 101 Switching Protocols", head)
        self.assertIn(b"Sec-WebSocket-Accept: ok", head)
        echoed = rest
        while len(echoed) < len(b"pipelined"):
            echoed += client.recv(4096)
        self.assertEqual(echoed, b"pipelined")
        client.sendall(b"ping")
        self.assertEqual(client.recv(4096), b"ping")
        client.shutdown(socket.SHUT_WR)
        server_thread.join(timeout=WAIT_SECONDS)
        self.assertIn(b"GET /ws HTTP/1.1", seen_head[0])
        self.assertIn(b"Upgrade: websocket", seen_head[0])
        self.assertIn(b"Sec-WebSocket-Key: abc123", seen_head[0])
        self.assertEqual([(entry["outcome"], entry["status"]) for entry in self.logged()], [("forwarded", 101)])

    def test_a_rejected_upgrade_is_forwarded_verbatim(self):
        self.upstream.reply = whole(b"upgrade denied", status=403)
        head, body = self.raw_reply(
            "GET /ws HTTP/1.1\r\nHost: test\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n")
        self.assertIn(" 403 ", head)
        self.assertEqual(body, b"upgrade denied")
        self.assertEqual([(entry["outcome"], entry["status"]) for entry in self.logged()], [("forwarded", 403)])


class CapTests(ScriptedTestCase):
    def setUp(self):
        super().setUp()
        self.arm(id="cap", kind="cap", rows=1000, times="until-cleared")

    def test_the_first_rows_arrive_without_the_mark(self):
        self.upstream.reply = whole(b'{"features": [1], "exceededTransferLimit": true}', content_type="application/json")
        status, headers, body = self.send("GET", "/query?f=json")
        form = {"Content-Type": "application/x-www-form-urlencoded"}
        self.assertEqual((status, body, headers["Content-Length"]), (200, b'{"features": [1]}', "17"))
        self.assertEqual(self.send("POST", "/query", body=b"f=json", headers=form)[2], body)
        self.assertEqual(self.upstream.seen, [
            ("GET", "/query?f=json&resultRecordCount=1000", b""), ("POST", "/query?resultRecordCount=1000", b"f=json")])
        self.assertEqual(self.fired(), ["cap"] * 2)

    def test_a_page_keeps_its_mark(self):
        page = b'{"features": [1], "exceededTransferLimit": true}'
        self.upstream.reply = whole(page, content_type="application/json")
        self.assertEqual(self.send("GET", "/query?resultRecordCount=5")[2], page)
        self.assertEqual(self.upstream.seen, [("GET", "/query?resultRecordCount=5", b"")])
        self.assertEqual(self.fired(), [])

    def test_a_whole_answer_does_not_count_as_capped(self):
        self.upstream.reply = whole(b'{"features":[1]}', content_type="application/json")
        self.assertEqual(self.send("GET", "/query")[2], b'{"features":[1]}')
        self.assertEqual((self.fired(), self.armed()[0]["fired"]), ([], 0))


class ReplyFramingTests(ScriptedTestCase):
    def test_a_known_length_is_passed_on(self):
        _, headers, body = self.send("GET", "/item")
        self.assertEqual((headers["Content-Length"], body), ("7", b"a reply"))
        self.assertNotIn("Transfer-Encoding", headers)

    def test_a_reply_without_a_body_leaves_the_connection_usable(self):
        connection = self.connect()
        for method, status in (("HEAD", 200), ("GET", 204), ("GET", 304)):
            for fault in ({}, {"kind": "hold", "releaseAfter": {"path": "/never"}, "timeoutSeconds": 0.01}):
                with self.subTest(method=method, status=status, **fault):
                    if fault:
                        self.arm(**fault)
                    self.upstream.reply = whole(b"a reply" if status == 200 else b"", status)
                    connection.request(method, "/item")
                    response = connection.getresponse()
                    response.read()
                    self.assertEqual(
                        (response.status, response.getheader("Content-Length"), response.getheader("Transfer-Encoding")),
                        (status, "7" if method == "HEAD" else None, None))
                    self.assertEqual(self.outcomes(), [("forwarded", fault.get("kind"))])
                    self.call(self.control, "DELETE", "/log")

    def test_nothing_follows_the_head_of_a_reply_without_a_body(self):
        self.arm(kind="respond", status=503, body="not now", match={"path": "/busy"})
        replies = {"/item": whole(b"a reply"), "/empty": whole(b"", 204)}
        self.upstream.reply = lambda server: replies[server.path](server)
        for method, path, status in (("HEAD", "/busy", 503), ("HEAD", "/item", 200), ("GET", "/empty", 204)):
            with self.subTest(method=method, path=path):
                head, body = self.raw_reply(f"{method} {path} HTTP/1.1\r\nHost: test\r\nConnection: close\r\n\r\n")
                self.assertIn(f" {status} ", head)
                self.assertEqual(body, b"")

    def test_an_old_client_gets_the_body_unframed_until_the_connection_ends(self):
        def reply(server):
            server.begin_chunks(EVENT_STREAM)
            for chunk in (b"data: 1\n\n", b"data: 2\n\n"):
                server.write_chunk(chunk)
            server.wfile.write(b"0\r\n\r\n")

        self.upstream.reply = reply
        head, body = self.raw_reply("GET /item HTTP/1.0\r\nConnection: keep-alive\r\n\r\n")
        self.assertIn("connection: close", head)
        self.assertNotIn("transfer-encoding", head)
        self.assertEqual(body, b"data: 1\n\ndata: 2\n\n")

    def test_a_stream_is_passed_on_as_it_arrives(self):
        for path, content_type in (("/live", "application/json"), ("/gis/live", EVENT_STREAM)):
            with self.subTest(path):
                has_first, waits = threading.Event(), []

                def reply(server):
                    server.begin_chunks(content_type)
                    server.write_chunk(b"first")
                    waits.append(has_first.wait(WAIT_SECONDS / 2))
                    server.write_chunk(b"second")
                    server.wfile.write(b"0\r\n\r\n")

                self.upstream.reply = reply
                connection = self.connect()
                connection.request("GET", path)
                response = connection.getresponse()
                self.assertEqual((response.read1(), waits), (b"first", []))
                has_first.set()
                self.assertEqual(response.read(), b"second")

    def test_text_that_holds_no_links_stays_as_it_is_under_the_prefix(self):
        self.upstream.reply = whole(PUBLIC_LINK)
        self.assertEqual(self.send("GET", "/gis/item")[2], PUBLIC_LINK)
        self.arm(kind="hold", releaseAfter={"path": "/never"}, timeoutSeconds=0.01)
        self.assertEqual(self.send("GET", "/gis/item")[2], PUBLIC_LINK)

    def test_a_reply_is_in_the_log_before_the_client_has_all_of_it(self):
        write = self.log.response

        def write_slowly(*entry, **details):
            time.sleep(0.2)
            write(*entry, **details)

        for method, body in (("GET", b"a reply"), ("GET", b"1"), ("GET", b""), ("HEAD", b"")):
            with self.subTest(method=method, body=body), mock.patch.object(self.log, "response", write_slowly):
                self.log.clear()
                self.upstream.reply = whole(body)
                self.send(method, "/item")
                self.assertEqual([entry["event"] for entry in self.log.entries()], ["request", "response"])


class LostConnectionTests(ScriptedTestCase):
    def begin(self, server) -> None:
        server.send_response_only(200)
        server.send_header("Content-Length", "100")
        server.end_headers()
        server.wfile.write(b"0123456789")

    def end_early(self, server) -> None:
        self.begin(server)
        server.close_connection = True

    def end_inside_a_chunk(self, server) -> None:
        server.begin_chunks(EVENT_STREAM)
        server.wfile.write(b"64\r\n0123456789")
        server.close_connection = True

    def reset(self, server) -> None:
        self.begin(server)
        self.has_first.wait(WAIT_SECONDS)
        reset_socket(server.connection)

    def test_a_reply_that_the_server_breaks_off_is_a_failure_of_the_server(self):
        for fault in ({}, {"kind": "delay", "milliseconds": 0}, {"kind": "cut", "afterBytes": 50}):
            for ending in (self.end_early, self.end_inside_a_chunk, self.reset):
                with self.subTest(ending=ending.__name__, **fault):
                    self.has_first = threading.Event()
                    self.upstream.reply = ending
                    if fault:
                        self.arm(**fault)
                    connection = self.connect()
                    connection.request("GET", "/item")
                    response = connection.getresponse()
                    self.assertEqual(response.read(10), b"0123456789")
                    self.has_first.set()
                    with self.assertRaises(http.client.IncompleteRead):
                        response.read()
                    self.await_until(self.outcomes)
                    acted = fault.get("kind") if fault.get("kind") == "delay" else None
                    self.assertEqual(self.outcomes(), [("upstream-failed", acted)])
                    self.assertEqual([armed["remaining"] for armed in self.armed()], [0 if acted else 1] if fault else [])
                    self.call(self.control, "DELETE", "/log")
                    self.call(self.control, "DELETE", "/faults")

    def test_a_client_that_leaves_while_its_reply_is_held_is_logged_as_gone(self):
        self.upstream.reply = whole(b"")
        for linger in ((0, 0), (1, 0)):
            with self.subTest(linger=linger):
                self.arm(kind="hold", match={"path": "/held"}, releaseAfter={"path": "/later"})
                client = self.raw("GET /held HTTP/1.1\r\nHost: test\r\n\r\n")
                self.await_until(lambda: self.upstream.seen)
                client.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", *linger))
                client.close()
                self.send("GET", "/later")
                self.await_until(lambda: len(self.outcomes()) == 2)
                self.assertEqual(self.outcomes(), [("forwarded", None), ("client-gone", "hold")])
                self.call(self.control, "DELETE", "/log")
                self.upstream.seen.clear()

    def test_a_server_that_breaks_off_after_the_client_left_still_failed(self):
        def end_late(server):
            self.begin(server)
            self.has_first.wait(WAIT_SECONDS)
            server.close_connection = True

        for ending in (end_late, self.reset):
            for leave in (lambda client: client.shutdown(socket.SHUT_WR), socket.socket.close):
                with self.subTest(ending=ending.__name__, leave=leave):
                    self.has_first = threading.Event()
                    self.upstream.reply = ending
                    client = self.raw("GET /item HTTP/1.1\r\nHost: test\r\n\r\n")
                    received = b""
                    while not received.endswith(b"0123456789"):
                        received += client.recv(100)
                    leave(client)
                    self.has_first.set()
                    self.await_until(self.outcomes)
                    self.assertEqual(self.outcomes(), [("upstream-failed", None)])
                    self.call(self.control, "DELETE", "/log")

    def test_a_fault_stays_armed_when_the_server_breaks_off_before_it_acts(self):
        def read_once_the_head_is_there(read):
            self.has_first.set()
            return read_from_server(read)

        for fault in ({"kind": "drop-response"}, {"kind": "hold", "releaseAfter": {"path": "/never"}}, {"kind": "next-link"}):
            with self.subTest(**fault), mock.patch("proxy.read_from_server", read_once_the_head_is_there):
                self.has_first = threading.Event()
                self.upstream.reply = self.reset
                self.arm(**fault)
                self.raw("GET /item HTTP/1.1\r\nHost: test\r\n\r\n")
                self.await_until(self.outcomes)
                self.assertEqual(self.outcomes(), [("upstream-failed", None)])
                self.assertEqual([(armed["fired"], armed["remaining"]) for armed in self.armed()], [(0, 1)])
                self.call(self.control, "DELETE", "/log")
                self.call(self.control, "DELETE", "/faults")

    def test_a_client_that_already_sends_its_next_request_is_not_taken_for_gone(self):
        def send_the_next_request_first(server):
            if server.path == "/item":
                client.sendall(b"GET /next HTTP/1.1\r\nHost: test\r\nConnection: close\r\n\r\n")
            whole(b"a reply")(server)

        self.upstream.reply = send_the_next_request_first
        self.arm(kind="hold", releaseAfter={"path": "/never"}, timeoutSeconds=0.05)
        client = self.raw("")
        client.sendall(b"GET /item HTTP/1.1\r\nHost: test\r\n\r\n")
        with client.makefile("rb") as replies:
            self.assertEqual(replies.read().count(b"a reply"), 2)
        self.assertEqual(self.outcomes(), [("forwarded", "hold"), ("forwarded", None)])

    def test_every_failed_read_from_the_server_is_a_loss_of_the_server(self):
        for error in (ConnectionResetError, TimeoutError, OSError):
            with self.subTest(error=error.__name__), self.assertRaises(ServerLost):
                read_from_server(mock.Mock(side_effect=error))

    def test_an_unreachable_server_is_reported_on_a_connection_that_stays_usable(self):
        self.upstream.shutdown()
        self.upstream.server_close()
        connection = self.connect()
        for _ in range(2):
            connection.request("GET", "/item")
            response = connection.getresponse()
            self.assertEqual((response.status, response.read()), (502, b"The server did not answer: ConnectionRefusedError"))
        self.assertEqual([(entry["outcome"], entry["status"]) for entry in self.logged()], [("upstream-failed", 502)] * 2)

    def test_a_reset_is_a_loss_and_not_an_end(self):
        self.arm(kind="refuse")
        with self.assertRaises(ConnectionResetError):
            self.raw("GET /item HTTP/1.1\r\nHost: test\r\n\r\n").recv(1)


class FaultDetailTests(ScriptedTestCase):
    def test_a_stream_of_known_length_is_cut_at_its_last_event(self):
        self.upstream.reply = whole(b"data: 1\n\ndata: 2\n\n", content_type=EVENT_STREAM)
        self.arm(kind="cut", afterEvents=2)
        self.send("GET", "/item")
        self.await_until(self.outcomes)
        self.assertEqual(self.outcomes(), [("stream-cut", "cut")])

    def test_a_delay_lasts_as_long_as_it_says(self):
        self.arm(kind="delay", milliseconds=1500)
        with mock.patch("proxy.time") as clock:
            self.send("GET", "/item")
        clock.sleep.assert_called_once_with(1.5)

    def test_a_text_is_answered_as_text(self):
        self.arm(kind="respond", status=200, body="plain words")
        status, headers, body = self.send("GET", "/item")
        self.assertEqual((status, headers["Content-Type"], body), (200, "text/plain", b"plain words"))


if __name__ == "__main__":
    unittest.main()
