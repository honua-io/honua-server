# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""HTTP/2 connections without TLS, as gRPC uses them, for the fault proxy and the second origin."""

from __future__ import annotations

from collections import deque
from contextlib import suppress
from dataclasses import dataclass, field
import socket
import struct
import threading
import time
from typing import Any, Callable, Iterator
from urllib.parse import urlsplit

from h2.config import H2Configuration
from h2.connection import H2Connection
from h2.errors import ErrorCodes
from h2.events import (
    ConnectionTerminated, DataReceived, Event, RequestReceived, ResponseReceived, StreamEnded, StreamReset, TrailersReceived)
from h2.exceptions import H2Error

from content import Headers
from request_log import READ_SIZE, ReceivedRequest, reset_socket

PREFACE = b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"
PREFACE_SECONDS = 5
SEND_SLICE_MICROSECONDS = 50_000
CLIENT_SIDE, SERVER_SIDE = (H2Configuration(client_side=side, header_encoding="utf-8") for side in (True, False))


def opens_with_http2(connection: socket.socket) -> bool:
    """Whether a client that knows it wants HTTP/2 is on the connection. Leaves what it sent unread."""
    deadline = time.monotonic() + PREFACE_SECONDS
    while True:
        start = connection.recv(len(PREFACE), socket.MSG_PEEK)
        if start == PREFACE:
            return True
        if not start or not PREFACE.startswith(start) or time.monotonic() > deadline:
            return False
        time.sleep(0.01)


@dataclass(eq=False)
class Stream:
    """What arrived on one stream."""

    number: int
    headers: Headers | None = None
    chunks: deque[bytes] = field(default_factory=deque)
    trailers: Headers = field(default_factory=list)
    has_only_headers: bool = False
    is_ended: bool = False
    is_reset: bool = False

    def value(self, name: str) -> str:
        return next(value for header, value in self.headers if header == name)

    @property
    def fields(self) -> Headers:
        """The headers without the pseudo-headers of HTTP/2."""
        return [(name, value) for name, value in self.headers if not name.startswith(":")]

    @property
    def request(self) -> ReceivedRequest:
        """The request that a client sent on this stream, once it has ended."""
        return ReceivedRequest(self.value(":method"), self.value(":path"), self.fields, b"".join(self.chunks))


class Http2Connection:
    """One thread runs receive_all. Any thread can send, and wait for what a stream receives.

    What is sent after the other side left raises an OSError or an H2Error.
    """

    def __init__(self, connection: socket.socket, side: H2Configuration, on_request: Callable[[Stream], None] | None = None):
        self._socket = connection
        self._socket.setsockopt(socket.SOL_SOCKET, socket.SO_SNDTIMEO, struct.pack("ll", 0, SEND_SLICE_MICROSECONDS))
        self._protocol = H2Connection(side)
        self._on_request = on_request
        self._streams: dict[int, Stream] = {}
        self._changed = threading.Condition()
        self._is_closed = False
        self._is_ended_here = False
        self._is_sending = False
        self._has_lost_data = False
        self._protocol.initiate_connection()
        self._flush()

    def receive_all(self) -> None:
        try:
            while data := self._socket.recv(READ_SIZE):
                self._receive(data)
        except (OSError, H2Error):
            """The connection is over, which the threads that wait on its streams learn below."""
        finally:
            with self._changed:
                self._is_closed = True
                self._changed.notify_all()

    def close(self) -> None:
        """End the connection after what was sent. This also wakes the thread that waits for data on it."""
        if not self._end():
            return
        try:
            self._socket.shutdown(socket.SHUT_RDWR)
        except OSError:
            """The other side closed it before."""
        self._socket.close()

    def reset(self) -> None:
        if self._end():
            reset_socket(self._socket)

    def _end(self) -> bool:
        """Whether this call ends the connection, and not one before it. Its other streams count as lost from now on.

        Waits until the thread that sends has given up, which would otherwise keep the socket open or use another one.
        """
        with self._changed:
            is_first, self._is_ended_here, self._is_closed = not self._is_ended_here, True, True
            self._changed.notify_all()
            self._changed.wait_for(lambda: not self._is_sending)
        return is_first

    def _receive(self, data: bytes) -> None:
        with self._changed:
            events = self._protocol.receive_data(data)
            ended = [stream for event in events if (stream := self._apply(event))]
            self._changed.notify_all()
        with suppress(OSError):
            self._send_unless_another_does()
        for stream in ended if self._on_request else ():
            threading.Thread(target=self._on_request, args=(stream,), daemon=True).start()

    def _apply(self, event: Event) -> Stream | None:
        """Record the event, and return its stream when the event ended it."""
        if isinstance(event, ConnectionTerminated):
            self._is_closed = True
            return None
        number = getattr(event, "stream_id", None)
        if not number:
            return None
        stream = self._streams.setdefault(number, Stream(number))
        if isinstance(event, (RequestReceived, ResponseReceived)):
            stream.headers, stream.has_only_headers = list(event.headers), event.stream_ended is not None
        elif isinstance(event, DataReceived):
            stream.chunks.append(event.data)
            self._protocol.acknowledge_received_data(event.flow_controlled_length, number)
        elif isinstance(event, TrailersReceived):
            stream.trailers = list(event.headers)
        elif isinstance(event, StreamReset):
            stream.is_reset = True
        elif isinstance(event, StreamEnded):
            stream.is_ended = True
            return stream
        return None

    def _flush(self) -> None:
        """Send what is due, after what another thread sends."""
        while True:
            with self._changed:
                self._changed.wait_for(lambda: not self._is_sending)
                data = self._take_due()
            if not data:
                return
            self._send_taken(data)

    def _send_unless_another_does(self) -> None:
        """For the thread that receives, which goes on while the other side takes its time to read."""
        with self._changed:
            data = b"" if self._is_sending else self._take_due()
        if data:
            self._send_taken(data)

    def _take_due(self) -> bytes:
        """Hold the lock. The caller has to send what it takes, and no other thread sends meanwhile."""
        if self._has_lost_data:
            raise ConnectionResetError("the connection ended before everything was sent")
        data = self._protocol.data_to_send()
        self._is_sending = bool(data)
        return data

    def _send_taken(self, data: bytes) -> None:
        try:
            self._send_all(data)
        except OSError:
            with self._changed:
                self._has_lost_data = True
            raise
        finally:
            with self._changed:
                self._is_sending = False
                self._changed.notify_all()

    def _send_all(self, data: bytes) -> None:
        """Send in short attempts, so a connection that ends here is not held open by a receiver that reads nothing."""
        while data:
            if self._is_ended_here:
                raise ConnectionResetError("the connection ended here")
            with suppress(BlockingIOError):
                data = data[self._socket.send(data):]

    def _wait_until(self, stream: Stream, is_ready: Callable[[], Any]) -> None:
        """Hold the lock. A stream that can receive nothing more counts as a lost connection."""
        self._changed.wait_for(lambda: is_ready() or stream.is_reset or self._is_closed)
        if not is_ready():
            raise ConnectionResetError("the stream ended early")

    def open_stream(self, headers: Headers, body: bytes) -> Stream:
        with self._changed:
            stream = Stream(self._protocol.get_next_available_stream_id())
            self._streams[stream.number] = stream
        if not body:
            self.end_stream(stream, headers)
            return stream
        self.send_headers(stream, headers)
        try:
            self.send_data(stream, body)
            self.end_stream(stream, [])
        except (OSError, H2Error):
            """The server can reply before it has the whole request. Without a reply, waiting for its headers fails."""
        return stream

    def wait_for_headers(self, stream: Stream) -> None:
        with self._changed:
            self._wait_until(stream, lambda: stream.headers is not None)

    def chunks_of(self, stream: Stream) -> Iterator[bytes]:
        while True:
            with self._changed:
                self._wait_until(stream, lambda: stream.chunks or stream.is_ended)
                if not stream.chunks:
                    return
                chunk = stream.chunks.popleft()
            yield chunk

    def is_lost(self, stream: Stream, within_seconds: float = 0) -> bool:
        """Whether nothing more can reach the other side on the stream. Waits that long for it to happen."""
        with self._changed:
            return self._changed.wait_for(lambda: stream.is_reset or self._is_closed or self._has_lost_data, within_seconds)

    def send_headers(self, stream: Stream, headers: Headers) -> None:
        with self._changed:
            self._protocol.send_headers(stream.number, headers)
        self._flush()

    def send_data(self, stream: Stream, data: bytes) -> None:
        """Send as fast as the receiver makes room. No data sends nothing."""
        while data:
            with self._changed:
                self._wait_until(stream, lambda: self._room(stream) > 0)
                part, data = data[:self._room(stream)], data[self._room(stream):]
                self._protocol.send_data(stream.number, part)
            self._flush()

    def end_stream(self, stream: Stream, trailers: Headers) -> None:
        """End with these headers, which are the only ones when none came before."""
        with self._changed:
            if trailers:
                self._protocol.send_headers(stream.number, trailers, end_stream=True)
            else:
                self._protocol.end_stream(stream.number)
        self._flush()

    def reset_stream(self, stream: Stream) -> None:
        """Tell the receiver that the rest of the stream will not come."""
        with self._changed:
            self._protocol.reset_stream(stream.number, ErrorCodes.INTERNAL_ERROR)
        self._flush()

    def _room(self, stream: Stream) -> int:
        return min(self._protocol.local_flow_control_window(stream.number), self._protocol.max_outbound_frame_size)


class Call:
    """A request to a server on a connection of its own, and its response."""

    def __init__(self, origin: str):
        self._address = urlsplit(origin)
        self._connection: Http2Connection | None = None

    def send(self, request: ReceivedRequest) -> None:
        """Send the request, and wait for the headers of the response."""
        self._connection = Http2Connection(
            socket.create_connection((self._address.hostname, self._address.port)), CLIENT_SIDE)
        threading.Thread(target=self._connection.receive_all, daemon=True).start()
        pseudo_headers = [(":method", request.method), (":scheme", "http"), (":authority", self._address.netloc),
                          (":path", request.target)]
        self.response = self._connection.open_stream([*pseudo_headers, *request.headers], request.body)
        self._connection.wait_for_headers(self.response)

    @property
    def status(self) -> int:
        return int(self.response.value(":status"))

    @property
    def chunks(self) -> Iterator[bytes]:
        return self._connection.chunks_of(self.response)

    def close(self) -> None:
        if self._connection:
            self._connection.close()


def serve_http2(connection: socket.socket, answer: Callable[[Http2Connection, Stream], None]) -> None:
    """Answer each request on a thread of its own, until the client leaves."""
    def answer_unless_gone(stream: Stream) -> None:
        try:
            answer(http2, stream)
        except (OSError, H2Error):
            """The client left before it had its answer, which is part of the tests."""

    http2 = Http2Connection(connection, SERVER_SIDE, answer_unless_gone)
    try:
        http2.receive_all()
    finally:
        http2.close()
