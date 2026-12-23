# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on how threads share an HTTP/2 connection of the fault proxy, on a socket whose timing the test decides."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import queue
import socket
import sys
import threading
import time
import unittest

from h2.config import H2Configuration
from h2.connection import H2Connection
from h2.events import DataReceived
from h2.settings import SettingCodes

SUITE_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(SUITE_DIR), str(SUITE_DIR / "faults")]

from http2 import SERVER_SIDE, Call, Http2Connection, Stream, serve_http2  # noqa: E402

WAIT_SECONDS = 10
REQUEST = [(":method", "POST"), (":scheme", "http"), (":authority", "test"), (":path", "/")]
OK = [(":status", "200")]


class SlowSocket:
    """Takes a few bytes at a time, and counts the threads that send while another one does."""

    def __init__(self):
        self.arrivals: queue.Queue[bytes] = queue.Queue()
        self.sent, self.overlaps, self.may_send = bytearray(), 0, threading.Event()
        self.is_broken = False
        self.may_send.set()
        self._sending, self._changing = threading.Lock(), threading.Lock()

    def setsockopt(self, *_):
        """The timing of this socket is set by the test."""

    def recv(self, _):
        return self.arrivals.get()

    def send(self, data):
        is_alone = self._sending.acquire(blocking=False)
        self.overlaps += not is_alone
        try:
            self.may_send.wait(WAIT_SECONDS)
            if self.is_broken:
                raise BrokenPipeError
            time.sleep(0.0005)
            with self._changing:
                self.sent += data[:500]
            return len(data[:500])
        finally:
            if is_alone:
                self._sending.release()

    def take_sent(self):
        with self._changing:
            sent, self.sent = bytes(self.sent), bytearray()
        return sent


class SharedConnectionTests(unittest.TestCase):
    def setUp(self):
        self.socket = SlowSocket()
        self.streams: queue.Queue[Stream] = queue.Queue()
        self.http2 = Http2Connection(self.socket, SERVER_SIDE, self.streams.put)
        self.client = H2Connection(H2Configuration(client_side=True))
        self.client.initiate_connection()
        self.received: dict[int, list[bytes]] = {}
        self.pool = ThreadPoolExecutor()
        self.addCleanup(self.pool.shutdown)
        self.pool.submit(self.http2.receive_all)
        self.addCleanup(self.socket.arrivals.put, b"")

    def open_streams(self, count):
        for number in range(1, 2 * count, 2):
            self.client.send_headers(number, REQUEST, end_stream=True)
        self.deliver()
        return [self.streams.get(timeout=WAIT_SECONDS) for _ in range(count)]

    def deliver(self):
        self.socket.arrivals.put(self.client.data_to_send())

    def read(self):
        """Give the client what was sent so far."""
        for event in self.client.receive_data(self.socket.take_sent()):
            if isinstance(event, DataReceived):
                self.received.setdefault(event.stream_id, []).append(event.data)

    def await_until(self, happened):
        deadline = time.monotonic() + WAIT_SECONDS
        while not happened() and time.monotonic() < deadline:
            time.sleep(0.005)
        self.assertTrue(happened())

    def test_one_thread_sends_at_a_time(self):
        def reply(stream):
            self.http2.send_headers(stream, OK)
            for _ in range(10):
                self.http2.send_data(stream, bytes([stream.number]) * 1200)

        replies = [self.pool.submit(reply, stream) for stream in self.open_streams(4)]
        while not all(sent.done() for sent in replies):
            self.client.ping(b"12345678")
            self.deliver()
            time.sleep(0.001)
        for sent in replies:
            sent.result()
        self.assertEqual(self.socket.overlaps, 0)
        self.read()
        self.assertEqual({number: b"".join(parts) for number, parts in self.received.items()},
                         {number: bytes([number]) * 12000 for number in (1, 3, 5, 7)})

    def test_a_loss_is_reported_to_every_thread_whose_data_was_lost(self):
        first, *others = self.open_streams(3)
        self.http2.send_headers(first, OK)
        self.socket.may_send.clear()
        lost = [self.pool.submit(self.http2.send_data, first, b"row")]
        self.await_until(lambda: self.http2._is_sending)
        lost += [self.pool.submit(self.http2.send_headers, stream, OK) for stream in others]
        time.sleep(0.1)
        self.socket.is_broken = True
        self.socket.may_send.set()
        for sent in lost:
            self.assertIsInstance(sent.exception(WAIT_SECONDS), ConnectionError)
        self.assertTrue(self.http2.is_lost(first))

    def test_data_that_another_thread_took_and_lost_is_not_taken_for_sent(self):
        first, second = self.open_streams(2)
        self.http2.send_headers(first, OK)
        self.socket.is_broken = True
        with self.assertRaises(BrokenPipeError):
            self.http2.send_data(first, b"row")
        self.socket.is_broken = False
        with self.assertRaises(ConnectionResetError):
            self.http2.send_headers(second, OK)

    def test_data_fills_exactly_the_room_that_the_receiver_makes(self):
        self.client.update_settings({SettingCodes.INITIAL_WINDOW_SIZE: 1})
        stream, = self.open_streams(1)
        self.http2.send_headers(stream, OK)
        sent = self.pool.submit(self.http2.send_data, stream, b"rows")
        self.await_until(lambda: self.read() or self.received)
        time.sleep(0.05)
        self.read()
        self.assertEqual(self.received, {1: [b"r"]})
        self.client.increment_flow_control_window(10, 1)
        self.deliver()
        sent.result(WAIT_SECONDS)
        self.read()
        self.assertEqual(self.received, {1: [b"r", b"ows"]})

    def test_a_connection_that_works_is_found_so_at_once(self):
        stream, = self.open_streams(1)
        durations = []
        for _ in range(3):
            started = time.monotonic()
            self.assertFalse(self.http2.is_lost(stream))
            durations.append(time.monotonic() - started)
        self.assertLess(min(durations), 0.5)

    def test_a_connection_that_the_client_ends_is_lost(self):
        stream, = self.open_streams(1)
        self.client.close_connection()
        self.deliver()
        self.assertTrue(self.http2.is_lost(stream, WAIT_SECONDS))


class EndingTests(unittest.TestCase):
    def test_a_connection_can_be_ended_more_than_once(self):
        for endings in (("reset", "reset"), ("reset", "close"), ("close", "reset"), ("close", "close")):
            with self.subTest(endings):
                client, server = socket.socketpair()
                self.addCleanup(client.close)
                http2 = Http2Connection(server, SERVER_SIDE)
                for ending in endings:
                    getattr(http2, ending)()
        Call("http://127.0.0.1:1").close()

    def test_a_thread_that_sends_stops_before_the_socket_is_closed(self):
        client, server = socket.socketpair()
        self.addCleanup(client.close)
        stopped = []

        def reply(http2, stream):
            http2.send_headers(stream, OK)
            closing = threading.Timer(0.3, http2.close)
            closing.start()
            try:
                while True:
                    http2.send_data(stream, bytes(16384))
            except OSError as error:
                stopped.append(type(error))
            closing.join()

        peer = H2Connection(H2Configuration(client_side=True))
        peer.initiate_connection()
        peer.update_settings({SettingCodes.INITIAL_WINDOW_SIZE: 2 ** 30})
        peer.increment_flow_control_window(2 ** 30)
        peer.send_headers(1, REQUEST, end_stream=True)
        client.sendall(peer.data_to_send())
        serve_http2(server, reply)
        deadline = time.monotonic() + WAIT_SECONDS
        while not stopped and time.monotonic() < deadline:
            time.sleep(0.01)
        self.assertEqual(stopped, [ConnectionResetError])

    def test_only_the_end_of_a_request_starts_an_answer(self):
        client, server = socket.socketpair()
        self.addCleanup(client.close)
        self.addCleanup(server.close)
        peer = H2Connection(H2Configuration(client_side=True))
        peer.initiate_connection()
        answered: queue.Queue[Stream] = queue.Queue()
        serving = threading.Thread(target=serve_http2, args=(server, lambda _, stream: answered.put(stream)))
        serving.start()
        peer.send_headers(1, REQUEST)
        peer.send_data(1, b"r")
        peer.increment_flow_control_window(10)
        client.sendall(peer.data_to_send())
        with self.assertRaises(queue.Empty):
            answered.get(timeout=0.1)
        peer.send_data(1, b"ow", end_stream=True)
        peer.close_connection()
        client.sendall(peer.data_to_send())
        client.shutdown(socket.SHUT_WR)
        serving.join(WAIT_SECONDS)
        self.assertEqual(answered.get(timeout=WAIT_SECONDS).request.body, b"row")
        with self.assertRaises(queue.Empty):
            answered.get(timeout=0.1)


if __name__ == "__main__":
    unittest.main()
