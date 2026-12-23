# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""The fault proxy for clients that speak HTTP/2, which native gRPC does."""

from __future__ import annotations

from collections import deque
from dataclasses import replace
from typing import Iterator

from h2.exceptions import H2Error

from content import Headers, StreamCut
from exchange import Exchange, ExchangeHandler, ProxyContext, ServerLost, cut_chunks
from grpc_messages import frames_in
from http2 import Call, Http2Connection, Stream


def chunks_from_server(call: Call) -> Iterator[bytes]:
    try:
        yield from call.chunks
    except (OSError, H2Error) as error:
        raise ServerLost from error


class Http2ExchangeHandler(ExchangeHandler):
    """Answers one stream. A fault that ends the connection ends the other streams on it too, as a real loss does."""

    def __init__(self, context: ProxyContext, http2: Http2Connection, stream: Stream):
        self.context = context
        self._http2 = http2
        self._stream = stream

    def send_whole(self, status: int, headers: Headers, body: bytes) -> None:
        head = self._head(status, headers)
        if not body:
            self._http2.end_stream(self._stream, head)
            return
        self._http2.send_headers(self._stream, head)
        self._http2.send_data(self._stream, body)
        self._http2.end_stream(self._stream, [])

    def _head(self, status: int, headers: Headers) -> Headers:
        return [(":status", str(status)), *((name.lower(), value) for name, value in headers)]

    def reset_connection(self) -> None:
        self._http2.reset()

    def forward(self, exchange: Exchange) -> None:
        if exchange.kind == "next-link":
            self.withdraw_fault(exchange)
        call = Call(self.context.settings.grpc_upstream)
        try:
            call.send(replace(exchange.request.received, target=exchange.request.target))
        except (OSError, H2Error) as error:
            self.upstream_failed(exchange, error)
        else:
            self._act_on_response(exchange, call)
        finally:
            call.close()

    def _act_on_response(self, exchange: Exchange, call: Call) -> None:
        try:
            if exchange.kind == "drop-response":
                deque(chunks_from_server(call), maxlen=0)
                self.record(exchange, "response-dropped", upstreamStatus=call.status)
                self.reset_connection()
            else:
                self._send_response(exchange, call)
        except StreamCut:
            self.record(exchange, "stream-cut", status=call.status, upstreamStatus=call.status, sentBytes=exchange.sent_bytes)
            self._http2.close()
        except (OSError, H2Error, ServerLost) as error:
            self._give_up(exchange, call, error)

    def _give_up(self, exchange: Exchange, call: Call, error: Exception) -> None:
        is_client_gone = self._http2.is_lost(self._stream)
        is_client_the_cause = is_client_gone and not isinstance(error, ServerLost)
        self.record_loss(exchange, "client-gone" if is_client_the_cause else "upstream-failed", call.status)
        if not is_client_gone:
            self._http2.reset_stream(self._stream)

    def _send_response(self, exchange: Exchange, call: Call) -> None:
        """Send the response. Its log entry comes before its last frame, so a client that has it can read the log."""
        details = {}
        chunks = self._chunks_to_send(exchange, call)
        if exchange.kind == "hold":
            chunks = iter(list(chunks))
            details["releasedBy"] = self.context.faults.hold(exchange.request)
            self._require_client()
        head = self._head(call.status, call.response.fields)
        if call.response.has_only_headers:
            self.finish_exchange(exchange, call.status, details)
            self._http2.end_stream(self._stream, head)
        else:
            self._http2.send_headers(self._stream, head)
            for chunk in chunks:
                exchange.sent_bytes += len(chunk)
                self._http2.send_data(self._stream, chunk)
            self.finish_exchange(exchange, call.status, details)
            self._http2.end_stream(self._stream, call.response.trailers)
        self.context.faults.delivered(exchange.request)

    def _require_client(self, within_seconds: float = 0) -> None:
        if self._http2.is_lost(self._stream, within_seconds):
            raise ConnectionResetError

    def _after_a_pause(self, frames: Iterator[bytes], seconds: float) -> Iterator[bytes]:
        for frame in frames:
            self._require_client(within_seconds=seconds)
            yield frame

    def _chunks_to_send(self, exchange: Exchange, call: Call) -> Iterator[bytes]:
        chunks = chunks_from_server(call)
        if exchange.kind == "cut":
            return cut_chunks(exchange.fault, chunks)
        if exchange.kind == "delay":
            return self._after_a_pause(frames_in(chunks), exchange.fault.parameter("milliseconds") / 1000)
        return chunks
