# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the fault proxy and the second origin with a native gRPC client and server, which speak HTTP/2."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import socket
import sys
import threading
import time
import unittest
from unittest import mock

import grpc

sys.path.insert(0, str(Path(__file__).resolve().parent))

from fault_test_case import SECRET, WAIT_SECONDS, ProxyTestCase, origin_of  # noqa: E402
from fault_rules import Request  # noqa: E402
from grpc_messages import EMPTY_MESSAGE  # noqa: E402
from http2 import CLIENT_SIDE, Call, Http2Connection, serve_http2  # noqa: E402
from http2_proxy import Http2ExchangeHandler  # noqa: E402
from request_log import QuietHandler, QuietServer, ReceivedRequest, serve_in_background  # noqa: E402

SERVICE = "/geospatial.v1.FeatureService"
READ, STREAM, EDIT = f"{SERVICE}/QueryFeatures", f"{SERVICE}/QueryFeaturesStream", f"{SERVICE}/ApplyEdits"
PAGE_COUNT = 4
LARGE_MESSAGE = b"row " * 100_000


class SmallService(grpc.GenericRpcHandler):
    """Repeats a read, streams numbered pages and counts edits."""

    def __init__(self):
        self.edits, self.metadata, self.methods = [], [], []
        self.cancelled = threading.Event()

    def service(self, details):
        self.methods.append(details.method)
        self.metadata.append(dict(details.invocation_metadata))
        handlers = {
            READ: grpc.unary_unary_rpc_method_handler(lambda message, _: message),
            EDIT: grpc.unary_unary_rpc_method_handler(self.edit),
            STREAM: grpc.unary_stream_rpc_method_handler(self.pages)}
        return handlers.get(details.method)

    def edit(self, message, _):
        self.edits.append(message)
        return b"committed"

    def pages(self, message, context):
        context.add_callback(self.cancelled.set)
        for number in range(PAGE_COUNT):
            yield b"page %d" % number
        if message == b"endless":
            while context.is_active():
                yield b"more"
                time.sleep(0.01)


class GrpcFaultTests(ProxyTestCase):
    def setUp(self):
        self.service = SmallService()
        self.server = grpc.server(ThreadPoolExecutor(8), handlers=[self.service])
        self.grpc_upstream = f"http://127.0.0.1:{self.server.add_insecure_port('127.0.0.1:0')}"
        self.server.start()
        self.addCleanup(self.server.stop, None)
        super().setUp()
        self.channel = self.channel_to(self.proxy)

    def channel_to(self, server):
        channel = grpc.insecure_channel(
            origin_of(server).removeprefix("http://"), options=[("grpc.use_local_subchannel_pool", 1), ("grpc.enable_retries", 0)])
        self.addCleanup(channel.close)
        return channel

    def read(self, message=b"rows", method=READ, **options):
        return self.channel.unary_unary(method)(message, timeout=WAIT_SECONDS, **options)

    def edit(self):
        """Uses a connection of its own: a client can still start a call on one that a fault has just ended."""
        return self.channel_to(self.proxy).unary_unary(EDIT)(b"row", timeout=WAIT_SECONDS)

    def stream(self, message=b"", **options):
        return self.channel.unary_stream(STREAM)(message, timeout=options.pop("timeout", WAIT_SECONDS), **options)

    def raw_call(self, method=READ):
        """A call without the library, which hides the headers and ends a call in its own way."""
        call = Call(origin_of(self.proxy))
        self.addCleanup(call.close)
        headers = [("content-type", "application/grpc"), ("te", "trailers")]
        call.send(ReceivedRequest("POST", method, headers, EMPTY_MESSAGE))
        return call

    def assert_fails(self, code, call):
        with self.assertRaises(grpc.RpcError) as raised:
            call()
        self.assertEqual(raised.exception.code(), code, raised.exception)
        return raised.exception

    def outcomes(self):
        return [entry["outcome"] for entry in self.logged()]

    def test_no_fault_passes_messages_of_any_size_and_the_status_through(self):
        for message in (b"", b"rows", LARGE_MESSAGE):
            self.assertEqual(self.read(message), message)
        self.assertEqual(list(self.stream()), [b"page %d" % number for number in range(PAGE_COUNT)])
        self.assert_fails(grpc.StatusCode.UNIMPLEMENTED, lambda: self.read(method=f"{SERVICE}/Unknown"))
        self.assertEqual(self.outcomes(), ["forwarded"] * 5)
        self.assertEqual(
            [(entry["method"], entry["path"]) for entry in self.logged("request")],
            [("POST", path) for path in (READ, READ, READ, STREAM, f"{SERVICE}/Unknown")])

    def test_both_versions_of_http_share_the_address_the_faults_and_the_log(self):
        self.arm(id="both", kind="respond", status=503, times=2)
        self.assertEqual(self.send("GET", "/item")[0], 503)
        self.assert_fails(grpc.StatusCode.UNAVAILABLE, self.read)
        self.assertEqual(self.send("GET", "/item")[0], 200)
        self.assertEqual(self.read(), b"rows")
        self.assertEqual(self.fired(), ["both"] * 2)
        self.assertEqual([entry["path"] for entry in self.logged("request")], ["/item", READ] * 2)

    def test_drop_response_commits_and_loses_exactly_the_set_number_of_replies(self):
        self.arm(id="lost", kind="drop-response", times=2, match={"method": "POST", "path": "/ApplyEdits$"})
        self.assertEqual(self.read(), b"rows")
        for _ in range(2):
            self.assert_fails(grpc.StatusCode.UNAVAILABLE, self.edit)
        self.assertEqual(self.edit(), b"committed")
        self.assertEqual(self.service.edits, [b"row"] * 3)
        self.assertEqual(self.fired(), ["lost"] * 2)
        self.assertEqual(self.outcomes(), ["forwarded", "response-dropped", "response-dropped", "forwarded"])

    def test_refuse_ends_the_connection_before_the_server_sees_the_call(self):
        self.arm(id="outage", kind="refuse", times="until-cleared")
        for _ in range(3):
            self.assert_fails(grpc.StatusCode.UNAVAILABLE, self.edit)
        self.assertEqual(self.service.methods, [])
        self.call(self.control, "DELETE", "/faults")
        self.assertEqual(self.edit(), b"committed")
        self.assertEqual(self.fired(), ["outage"] * 3)

    def test_respond_gives_the_status_of_http_or_of_grpc(self):
        for status, code in ((503, grpc.StatusCode.UNAVAILABLE), (401, grpc.StatusCode.UNAUTHENTICATED)):
            self.arm(kind="respond", status=status)
            self.assert_fails(code, self.read)
        self.arm(kind="respond", status=200, headers={
            "Content-Type": "application/grpc", "grpc-status": "13", "grpc-message": "no such field"})
        self.assertEqual(self.assert_fails(grpc.StatusCode.INTERNAL, self.read).details(), "no such field")
        self.arm(kind="respond", status=200, headers={"content-type": "application/grpc"})
        self.assertEqual(self.raw_call().response.fields, [("content-type", "application/grpc")])
        self.arm(kind="respond", status=503, body="not now")
        self.assertEqual(b"".join(self.raw_call().chunks), b"not now")
        self.arm(kind="respond", status=200, body={"error": {"message": "not a message"}})
        self.assert_fails(grpc.StatusCode.UNKNOWN, self.read)
        self.assertEqual(self.service.methods, [])
        self.assertEqual(self.read(), b"rows")

    def test_redirect_leads_to_the_second_origin_once(self):
        self.arm(id="away", kind="redirect")
        call = self.raw_call()
        self.assertEqual((call.status, call.response.value("location")), (307, f"{origin_of(self.second_origin)}{READ}"))
        self.assertEqual(self.read(), b"rows")
        self.arm(kind="redirect")
        self.assert_fails(grpc.StatusCode.UNKNOWN, self.read)
        self.assertEqual(self.service.methods, [READ])
        self.assertEqual(self.fired()[0], "away")

    def test_a_next_link_fault_waits_for_a_reply_that_has_one(self):
        self.arm(id="link", kind="next-link")
        self.assertEqual(self.read(), b"rows")
        self.assertEqual(self.fired(), [])
        self.send("GET", "/page")
        self.assertEqual(self.fired(), ["link"])

    def test_a_cap_never_acts_on_a_call(self):
        self.arm(id="cap", kind="cap", rows=1)
        with mock.patch.object(Request, "asks_for_every_row", True):
            self.assertEqual(self.read(), b"rows")
        self.assertEqual((self.fired(), self.armed()[0]["remaining"]), ([], 1))

    def test_delay_pauses_before_every_page_of_a_stream(self):
        self.arm(id="slow", kind="delay", milliseconds=100)
        for shortest in (0.1 * PAGE_COUNT, 0):
            started = time.monotonic()
            self.assertEqual(len(list(self.stream())), PAGE_COUNT)
            self.assertGreaterEqual(time.monotonic() - started, shortest)
            self.assertEqual(self.fired(), ["slow"])

    def test_only_a_delay_waits_for_the_client(self):
        self.arm(kind="delay", milliseconds=1500, match={"path": STREAM})
        self.arm(kind="hold", match={"path": READ}, releaseAfter={"path": "/never"}, timeoutSeconds=0.01)
        waits = []

        def is_lost(_, stream, within_seconds=0):
            waits.append(within_seconds)
            return stream.is_reset

        with mock.patch("http2.Http2Connection.is_lost", is_lost):
            list(self.stream())
            self.read()
        self.assertEqual(waits, [1.5] * PAGE_COUNT + [0])

    def test_a_slow_stream_can_outlast_a_deadline(self):
        self.arm(kind="delay", milliseconds=150)
        self.assert_fails(grpc.StatusCode.DEADLINE_EXCEEDED, lambda: list(self.stream(timeout=0.4)))
        self.await_until(self.outcomes)
        self.assertEqual(self.outcomes(), ["client-gone"])

    def test_hold_lets_a_later_reply_overtake(self):
        self.arm(kind="hold", match={"body": "first"}, releaseAfter={"body": "second"})
        arrivals = []
        first = self.channel.unary_unary(READ).future(b"first", timeout=WAIT_SECONDS)
        first.add_done_callback(lambda _: arrivals.append("first"))
        self.await_until(lambda: self.service.methods)
        self.read(b"second")
        arrivals.append("second")
        self.assertEqual(first.result(), b"first")
        self.assertEqual(arrivals[0], "second")
        self.assertEqual([entry["releasedBy"] for entry in self.logged() if entry["fault"]], ["later-response"])

    def test_a_client_that_leaves_while_its_reply_is_held_is_logged_as_gone(self):
        for method in (READ, f"{SERVICE}/Unknown"):
            with self.subTest(method):
                self.arm(kind="hold", match={"path": method}, releaseAfter={"path": "/item"})
                held = self.channel.unary_unary(method).future(b"first", timeout=WAIT_SECONDS)
                self.await_until(lambda: method in self.service.methods)
                held.cancel()
                self.send("GET", "/item")
                self.await_until(lambda: "client-gone" in self.outcomes())
                self.assertEqual(
                    [entry["fault"]["kind"] for entry in self.logged() if entry["outcome"] == "client-gone"], ["hold"])
                self.call(self.control, "DELETE", "/log")

    def test_cut_ends_a_stream_after_the_set_number_of_bytes(self):
        page_size = len(b"page 0") + 5
        self.arm(id="cut", kind="cut", afterBytes=2 * page_size)
        received = []
        with self.assertRaises(grpc.RpcError):
            for page in self.stream():
                received.append(page)
        self.assertEqual(received, [b"page 0", b"page 1"][:len(received)])
        self.assertEqual([(entry["outcome"], entry["sentBytes"]) for entry in self.logged()], [("stream-cut", 2 * page_size)])
        self.arm(id="late", kind="cut", afterBytes=1000)
        self.assertEqual(len(list(self.channel_to(self.proxy).unary_stream(STREAM)(b"", timeout=WAIT_SECONDS))), PAGE_COUNT)
        self.assertEqual(self.fired(), ["cut"])

    def test_the_server_stops_when_the_client_leaves(self):
        pages = self.stream(b"endless")
        next(pages)
        pages.cancel()
        self.assertTrue(self.service.cancelled.wait(WAIT_SECONDS))
        self.await_until(self.outcomes)
        self.assertEqual(self.outcomes(), ["client-gone"])
        self.assertEqual(self.read(), b"rows")

    def test_a_cut_stays_armed_when_the_client_leaves_before_it(self):
        self.arm(kind="cut", afterBytes=2 ** 40)
        pages = self.stream(b"endless")
        next(pages)
        pages.cancel()
        self.await_until(self.outcomes)
        self.assertEqual([(entry["outcome"], entry["fault"]) for entry in self.logged()], [("client-gone", None)])
        self.assertEqual([(fault["fired"], fault["remaining"]) for fault in self.armed()], [(0, 1)])

    def test_a_connection_that_the_client_drops_counts_as_a_client_that_left(self):
        call = self.raw_call(STREAM)
        self.arm(kind="delay", milliseconds=50, times="until-cleared")
        slow = self.raw_call(STREAM)
        next(slow.chunks)
        slow.close()
        self.assertEqual(b"".join(call.chunks).count(b"page"), PAGE_COUNT)
        self.await_until(lambda: len(self.outcomes()) == 2)
        self.assertEqual(sorted(self.outcomes()), ["client-gone", "forwarded"])

    def test_a_server_that_does_not_answer_leaves_the_fault_armed(self):
        self.server.stop(None).wait(WAIT_SECONDS)
        self.arm(kind="drop-response")
        self.assert_fails(grpc.StatusCode.UNAVAILABLE, self.read)
        self.assertEqual(self.armed()[0]["remaining"], 1)
        self.assertEqual(self.outcomes(), ["upstream-failed"])

    def test_the_path_prefix_is_logged_and_taken_off(self):
        self.assertEqual(self.read(method=f"/gis{READ}"), b"rows")
        self.assertEqual(self.service.methods, [READ])
        self.assertEqual([entry["path"] for entry in self.logged("request")], [f"/gis{READ}"])

    def test_the_log_finds_a_credential_in_metadata_and_in_a_message(self):
        self.read(metadata=[("x-api-key", SECRET)])
        self.read(SECRET.encode())
        self.read()
        self.assertEqual([entry["credentialIn"] for entry in self.logged("request")], [["header"], ["body"], []])
        self.assertEqual(self.service.metadata[0]["x-api-key"], SECRET)
        self.assertNotIn(SECRET, self.log_path.read_text())

    def test_the_second_origin_answers_a_call_and_records_its_credential(self):
        call = self.channel_to(self.second_origin).unary_unary(READ)
        self.assertEqual(call(b"rows", metadata=[("x-api-key", SECRET)], timeout=WAIT_SECONDS), b"")
        request, response = self.second_log.entries()
        self.assertEqual((request["path"], request["credentialIn"], response["status"]), (READ, ["header"], 200))

    def test_parallel_calls_on_one_connection_share_the_set_number_of_faults(self):
        self.arm(id="shared", kind="respond", status=503, times=7)
        calls = [self.channel.unary_unary(READ).future(LARGE_MESSAGE, timeout=WAIT_SECONDS) for _ in range(20)]
        codes = [call.code() for call in calls]
        self.assertEqual((codes.count(grpc.StatusCode.UNAVAILABLE), codes.count(grpc.StatusCode.OK)), (7, 13))
        self.assertEqual(self.fired(), ["shared"] * 7)


class FailingServerTests(ProxyTestCase):
    """A server that starts a reply and does not finish it the way gRPC does."""

    GOAWAY = bytes.fromhex("000008 07 00 00000000 00000001 00000000")

    def setUp(self):
        self.finish = None
        test = self

        class Handler(QuietHandler):
            def handle(self):
                serve_http2(self.connection, lambda http2, stream: test.start_reply(self.connection, http2, stream))

        server = QuietServer(("127.0.0.1", 0), Handler)
        serve_in_background(server)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        self.grpc_upstream = origin_of(server)
        super().setUp()

    def start_reply(self, connection, http2, stream):
        http2.send_headers(stream, [(":status", "200"), ("content-type", "application/grpc")])
        http2.send_data(stream, EMPTY_MESSAGE)
        self.finish(connection, http2, stream)

    def call_through_proxy(self):
        call = Call(origin_of(self.proxy))
        self.addCleanup(call.close)
        call.send(ReceivedRequest("POST", READ, [], b""))
        return call

    def test_a_reply_that_the_server_breaks_off_is_broken_off_for_the_client(self):
        endings = {
            "stream reset": lambda connection, http2, stream: http2.reset_stream(stream),
            "connection closed": lambda connection, http2, stream: http2.close(),
            "server going away": lambda connection, http2, stream: connection.sendall(self.GOAWAY)}
        self.arm(id="late", kind="cut", afterBytes=1000)
        for number, (ending, self.finish) in enumerate(endings.items(), 1):
            with self.subTest(ending):
                with self.assertRaises(ConnectionResetError):
                    list(self.call_through_proxy().chunks)
                self.assertEqual([(entry["outcome"], entry["fault"]) for entry in self.logged()], [("upstream-failed", None)] * number)
                self.assertEqual(self.armed()[0]["remaining"], 1)

    def test_a_fault_stays_armed_when_the_server_breaks_off_before_it_acts(self):
        self.finish = lambda connection, http2, stream: http2.reset_stream(stream)
        delay = {"kind": "delay", "milliseconds": 0}
        for fault in ({"kind": "drop-response"}, {"kind": "hold", "releaseAfter": {"path": "/never"}}, delay):
            with self.subTest(**fault):
                self.arm(**fault)
                with self.assertRaises(ConnectionResetError):
                    list(self.call_through_proxy().chunks)
                self.assertEqual([entry["outcome"] for entry in self.logged()], ["upstream-failed"])
                self.assertEqual((self.fired() != [], self.armed()[0]["fired"]), (fault is delay, int(fault is delay)))
                self.call(self.control, "DELETE", "/log")
                self.call(self.control, "DELETE", "/faults")

    def test_a_server_that_breaks_off_after_the_client_left_still_failed(self):
        handlers = []
        forward = Http2ExchangeHandler.forward

        def remember_and_forward(handler, exchange):
            handlers.append(handler)
            forward(handler, exchange)

        def reset_once_the_client_left(connection, http2, stream):
            client.close()
            proxy_side = handlers[-1]
            self.assertTrue(proxy_side._http2.is_lost(proxy_side._stream, WAIT_SECONDS))
            http2.reset_stream(stream)

        self.finish = reset_once_the_client_left
        for fault in ({"kind": "drop-response"}, {"kind": "hold", "releaseAfter": {"path": "/never"}}):
            with self.subTest(**fault), mock.patch.object(Http2ExchangeHandler, "forward", remember_and_forward):
                self.arm(**fault)
                client = Http2Connection(socket.create_connection(self.proxy.server_address), CLIENT_SIDE)
                client.open_stream([(":method", "POST"), (":scheme", "http"), (":authority", "test"), (":path", READ)], b"")
                self.await_until(self.logged)
                self.assertEqual([(entry["outcome"], entry["fault"]) for entry in self.logged()], [("upstream-failed", None)])
                self.assertEqual([(armed["fired"], armed["remaining"]) for armed in self.armed()], [(0, 1)])
                self.call(self.control, "DELETE", "/log")
                self.call(self.control, "DELETE", "/faults")

    def test_a_reply_without_trailers_ends(self):
        self.finish = lambda connection, http2, stream: http2.end_stream(stream, [])
        call = self.call_through_proxy()
        self.assertEqual(b"".join(call.chunks), EMPTY_MESSAGE)
        self.assertEqual(call.response.trailers, [])


if __name__ == "__main__":
    unittest.main()
