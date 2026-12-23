# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the HTTP/2 connections of the fault proxy that a gRPC client cannot provoke."""

from __future__ import annotations

from contextlib import suppress
from pathlib import Path
import select
import socket
import sys
import threading
import time
import unittest
from unittest import mock

from h2.config import H2Configuration
from h2.connection import H2Connection
from h2.events import DataReceived, RequestReceived, StreamEnded
from h2.settings import SettingCodes

SUITE_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(SUITE_DIR), str(SUITE_DIR / "faults")]

from http2 import PREFACE, Call, opens_with_http2, serve_http2  # noqa: E402
from request_log import READ_SIZE, ReceivedRequest  # noqa: E402

WAIT_SECONDS = 10
SMALL_BUFFER = 4096


def client_with_wide_windows():
    client = H2Connection(H2Configuration(client_side=True))
    client.initiate_connection()
    client.update_settings({SettingCodes.INITIAL_WINDOW_SIZE: 2 ** 30})
    client.increment_flow_control_window(2 ** 30)
    return client


def get(client, stream_id):
    client.send_headers(
        stream_id, [(":method", "GET"), (":scheme", "http"), (":authority", "test"), (":path", "/")], end_stream=True)


def connected_over_tcp(test):
    """A client and a server side, of which the server side has room for little that is not yet received."""
    listener = socket.create_server(("127.0.0.1", 0))
    test.addCleanup(listener.close)
    client_side = socket.create_connection(listener.getsockname())
    test.addCleanup(client_side.close)
    server_side, _ = listener.accept()
    server_side.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, SMALL_BUFFER)
    return client_side, server_side


class UnreadReplyTests(unittest.TestCase):
    def test_a_reply_that_waits_behind_another_is_not_taken_for_sent(self):
        client_side, server_side = socket.socketpair()
        self.addCleanup(client_side.close)
        self.addCleanup(server_side.close)
        is_full, was_sent = threading.Event(), threading.Event()
        was_lost = {1: threading.Event(), 3: threading.Event()}

        def reply(http2, stream):
            if stream.number == 3:
                is_full.wait(WAIT_SECONDS)
            try:
                http2.send_headers(stream, [(":status", "200")])
                if stream.number == 1:
                    http2.send_data(stream, bytes(64 * READ_SIZE))
                was_sent.set()
            except OSError:
                was_lost[stream.number].set()

        threading.Thread(target=serve_http2, args=(server_side, reply), daemon=True).start()
        client = client_with_wide_windows()
        get(client, 1)
        get(client, 3)
        client_side.sendall(client.data_to_send())
        threading.Timer(0.3, is_full.set).start()
        self.assertFalse(was_sent.wait(0.8))
        client_side.close()
        self.assertTrue(was_lost[3].wait(WAIT_SECONDS))
        self.assertFalse(was_sent.is_set())

    def test_replies_that_are_sent_at_the_same_time_arrive_whole(self):
        client_side, server_side = connected_over_tcp(self)
        client_side.settimeout(WAIT_SECONDS)

        def reply(http2, stream):
            http2.send_headers(stream, [(":status", "200")])
            http2.send_data(stream, bytes([stream.number]) * (16 * READ_SIZE))
            http2.end_stream(stream, [])

        threading.Thread(target=serve_http2, args=(server_side, reply), daemon=True).start()
        client = client_with_wide_windows()
        replies = {number: b"" for number in (1, 3, 5, 7)}
        for number in replies:
            get(client, number)
        client_side.sendall(client.data_to_send())
        unfinished = set(replies)
        while unfinished:
            for event in client.receive_data(client_side.recv(READ_SIZE)):
                if isinstance(event, DataReceived):
                    replies[event.stream_id] += event.data
                if isinstance(event, StreamEnded):
                    unfinished.remove(event.stream_id)
        self.assertEqual(replies, {number: bytes([number]) * (16 * READ_SIZE) for number in replies})

    def test_a_client_that_reads_nothing_can_still_give_up(self):
        """The reply fills the buffers of the connection, so the proxy waits to send while the client resets the stream."""
        client_side, server_side = socket.socketpair()
        self.addCleanup(client_side.close)
        self.addCleanup(server_side.close)
        gave_up = threading.Event()

        def send_without_end(http2, stream):
            threading.Thread(target=lambda: http2.is_lost(stream, WAIT_SECONDS) and gave_up.set(), daemon=True).start()
            http2.send_headers(stream, [(":status", "200")])
            while True:
                http2.send_data(stream, bytes(READ_SIZE))

        threading.Thread(target=serve_http2, args=(server_side, send_without_end), daemon=True).start()
        client = client_with_wide_windows()
        get(client, 1)
        client_side.sendall(client.data_to_send())
        self.assertFalse(gave_up.wait(0.3))
        client.reset_stream(1)
        client_side.sendall(client.data_to_send())
        self.assertTrue(gave_up.wait(WAIT_SECONDS))


class ClosingTests(unittest.TestCase):
    def test_a_connection_that_the_client_ends_is_not_left_to_a_thread_that_sends(self):
        client_side, server_side = socket.socketpair()
        self.addCleanup(client_side.close)
        self.addCleanup(server_side.close)
        stopped = threading.Event()

        def reply(http2, stream):
            http2.send_headers(stream, [(":status", "200")])
            try:
                http2.send_data(stream, bytes(64 * READ_SIZE))
            except OSError:
                stopped.set()

        client = client_with_wide_windows()
        get(client, 1)
        client_side.sendall(client.data_to_send())
        threading.Timer(0.5, client_side.shutdown, [socket.SHUT_WR]).start()
        serve_http2(server_side, reply)
        self.assertTrue(stopped.wait(1))


class ResetTests(unittest.TestCase):
    def test_a_reset_reaches_a_client_that_has_left_a_reply_unread(self):
        client_side, server_side = connected_over_tcp(self)

        def reply(http2, stream):
            if stream.number == 3:
                time.sleep(1)
                http2.reset()
                return
            with suppress(OSError):
                http2.send_headers(stream, [(":status", "200")])
                http2.send_data(stream, bytes(64 * READ_SIZE))

        threading.Thread(target=serve_http2, args=(server_side, reply), daemon=True).start()
        client = client_with_wide_windows()
        get(client, 1)
        get(client, 3)
        client_side.sendall(client.data_to_send())
        poll = select.poll()
        poll.register(client_side, select.POLLHUP)
        self.assertTrue(poll.poll(WAIT_SECONDS * 1000))
        with self.assertRaises(ConnectionResetError):
            while client_side.recv(READ_SIZE):
                pass


class EarlyReplyTests(unittest.TestCase):
    def test_a_server_can_reply_before_it_has_the_whole_request(self):
        listener = socket.create_server(("127.0.0.1", 0))
        self.addCleanup(listener.close)

        def refuse_at_once():
            connection, _ = listener.accept()
            self.addCleanup(connection.close)
            server = H2Connection(H2Configuration(client_side=False))
            server.initiate_connection()
            while not any(isinstance(event, RequestReceived) for event in server.receive_data(connection.recv(READ_SIZE))):
                pass
            server.send_headers(1, [(":status", "401")], end_stream=True)
            server.reset_stream(1)
            connection.sendall(server.data_to_send())

        threading.Thread(target=refuse_at_once, daemon=True).start()
        call = Call(f"http://127.0.0.1:{listener.getsockname()[1]}")
        self.addCleanup(call.close)
        call.send(ReceivedRequest("POST", "/", [], bytes(4 * READ_SIZE)))
        self.assertEqual(call.status, 401)
        self.assertEqual(list(call.chunks), [])


class PrefaceTests(unittest.TestCase):
    def setUp(self):
        self.client, self.server = socket.socketpair()
        self.addCleanup(self.client.close)
        self.addCleanup(self.server.close)

    def test_a_preface_that_arrives_in_parts_is_recognized_and_left_unread(self):
        self.client.sendall(PREFACE[:5])
        late = threading.Timer(0.1, self.client.sendall, [PREFACE[5:] + b"rest"])
        late.start()
        self.addCleanup(late.join)
        self.assertTrue(opens_with_http2(self.server))
        self.assertEqual(self.server.recv(100), PREFACE + b"rest")

    def test_another_request_is_told_apart_at_once(self):
        for start in (b"POST /item HTTP/1.1", b"PROPFIND"):
            with self.subTest(start):
                self.client.sendall(start)
                self.assertFalse(opens_with_http2(self.server))
                self.server.recv(100)

    def test_a_client_that_says_nothing_more_is_not_waited_for_forever(self):
        with mock.patch("http2.PREFACE_SECONDS", 0.05):
            self.client.sendall(b"PRI")
            self.assertFalse(opens_with_http2(self.server))
        self.server.recv(100)
        self.client.close()
        started = time.monotonic()
        self.assertFalse(opens_with_http2(self.server))
        self.assertLess(time.monotonic() - started, 1)


if __name__ == "__main__":
    unittest.main()
