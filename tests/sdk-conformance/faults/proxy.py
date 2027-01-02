#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""A reverse proxy that breaks chosen requests a set number of times, over HTTP/1.1 and over HTTP/2 without TLS.

A test arms faults with POST /faults on the control port. The README lists the kinds and their parameters.
Credentials to look for come from the environment variable CONFORMANCE_CREDENTIALS, a JSON list of texts.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass, field
from functools import partial
import http.client
import json
import os
from pathlib import Path
import socket
import threading
import time
from typing import Any, Callable, Iterator
from urllib.parse import urlsplit

from content import LINKED_CONTENT, Content, Headers, PathPrefix, StreamCut, lead_to_origin, without_limit_mark
from exchange import Exchange, ExchangeHandler, ProxyContext, ProxySettings, ServerLost, cut_chunks
from fault_rules import Faults
from http2 import opens_with_http2, serve_http2
from http2_proxy import Http2ExchangeHandler
from websocket_cut import cut_websocket_chunks
from request_log import (
    METHODS, READ_SIZE, Address, Credentials, QuietHandler, QuietServer, RequestLog, control_server, reset_socket,
    serve_in_background)

CONNECTION_HEADERS = {
    "connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "proxy-connection", "te", "trailer",
    "transfer-encoding", "upgrade", "expect"}


@dataclass
class Reply:
    """A response of the server on its way to the client. The length is None when it is not known in advance."""

    status: int
    headers: Headers
    chunks: Iterator[bytes]
    length: int | None
    details: dict[str, Any] = field(default_factory=dict)


@dataclass(frozen=True)
class Framing:
    """How the body of a reply is marked out on the connection."""

    header: tuple[str, str] | None
    encode: Callable[[bytes], bytes] = bytes
    ending: bytes = b""


def chunk_frame(data: bytes) -> bytes:
    return b"%x\r\n%s\r\n" % (len(data), data)


def without_length(headers: Headers) -> Headers:
    return [(name, value) for name, value in headers if name.lower() != "content-length"]


def _parse_content_length(raw_head: bytes) -> int | None:
    for line in raw_head.split(b"\r\n")[1:]:
        name, sep, value = line.partition(b":")
        if sep and name.strip().lower() == b"content-length":
            try:
                return max(0, int(value.strip()))
            except ValueError:
                return None
    return None


def has_links(response: http.client.HTTPResponse) -> bool:
    return LINKED_CONTENT.search(response.getheader("Content-Type", "")) is not None


def read_from_server(read: Callable[[], bytes]) -> bytes:
    try:
        return read()
    except OSError as error:
        raise ServerLost from error


class ProxyHandler(QuietHandler, ExchangeHandler):
    def handle(self) -> None:
        if opens_with_http2(self.connection):
            serve_http2(self.connection, lambda http2, stream: Http2ExchangeHandler(
                self.context, http2, stream).handle_exchange(stream.request))
        else:
            super().handle()

    def proxy(self) -> None:
        self.handle_exchange(self.receive())

    def forward(self, exchange: Exchange) -> None:
        if self.headers.get("Upgrade"):
            self.tunnel_upgrade(exchange)
            return
        upstream = urlsplit(self.context.settings.upstream)
        connection = http.client.HTTPConnection(upstream.hostname, upstream.port)
        try:
            response = self.response_from(connection, exchange)
            if response:
                self.act_on_response(exchange, response)
        finally:
            connection.close()

    def tunnel_upgrade(self, exchange: Exchange) -> None:
        if exchange.kind and exchange.kind != "cut":
            self.withdraw_fault(exchange)
        upstream = urlsplit(self.context.settings.upstream)
        try:
            upstream_sock = socket.create_connection((upstream.hostname, upstream.port))
        except OSError as error:
            self.upstream_failed(exchange, error)
            return
        with upstream_sock:
            try:
                upstream_sock.sendall(self._upgrade_request_bytes(exchange))
                raw_head, rest = self._read_response_head(upstream_sock)
                status = int(raw_head.split(b"\r\n", 1)[0].split(b" ", 2)[1])
            except (OSError, ServerLost, IndexError, ValueError) as error:
                self.upstream_failed(exchange, error)
                return
            self.close_connection = True
            if status == 101 and exchange.kind == "cut":
                self._handle_cut_upgrade(exchange, upstream_sock, (raw_head, rest))
                return
            self.finish_exchange(exchange, status, {})
            try:
                self.connection.sendall(raw_head + b"\r\n\r\n" + rest)
            except OSError:
                return
            if status == 101:
                self.context.faults.delivered(exchange.request)
                self._relay_upgrade(upstream_sock)
            else:
                self._forward_rejection_body(upstream_sock, raw_head, rest)

    def _upgrade_request_bytes(self, exchange: Exchange) -> bytes:
        request = exchange.request
        dropped = {"proxy-connection"}
        if exchange.kind == "cut":
            dropped.add("sec-websocket-extensions")
        headers = "".join(
            f"{name}: {value}\r\n"
            for name, value in request.received.headers
            if name.lower() not in dropped)
        head = f"{request.method} {exchange.target} {self.request_version}\r\n{headers}\r\n"
        return head.encode("latin-1") + request.received.body

    @staticmethod
    def _read_response_head(upstream_sock: socket.socket) -> tuple[bytes, bytes]:
        buffer = bytearray()
        while b"\r\n\r\n" not in buffer:
            chunk = upstream_sock.recv(READ_SIZE)
            if not chunk:
                raise ServerLost
            buffer += chunk
        head, _, rest = bytes(buffer).partition(b"\r\n\r\n")
        return head, rest

    def _handle_cut_upgrade(
        self, exchange: Exchange, upstream_sock: socket.socket, response: tuple[bytes, bytes]
    ) -> None:
        raw_head, rest = response
        try:
            self.connection.sendall(raw_head + b"\r\n\r\n")
        except OSError:
            self.record_loss(exchange, "client-gone", 101)
            return
        upstream_writer = self._start_client_to_upstream(upstream_sock)
        if self._relay_cut_frames(exchange, upstream_sock, rest):
            self.finish_exchange(exchange, 101, {})
            self.context.faults.delivered(exchange.request)
            self._shutdown_write(self.connection)
        upstream_writer.join(timeout=1.0)

    def _relay_cut_frames(self, exchange: Exchange, upstream_sock: socket.socket, rest: bytes) -> bool:
        chunks = self._upgrade_server_chunks(upstream_sock, rest)
        try:
            for chunk in filter(None, cut_websocket_chunks(exchange.fault, chunks)):
                exchange.sent_bytes += len(chunk)
                self.connection.sendall(chunk)
            return True
        except StreamCut:
            self.record(exchange, "stream-cut", status=101, upstreamStatus=101, sentBytes=exchange.sent_bytes)
            reset_socket(self.connection)
            return False
        except OSError:
            self.record_loss(exchange, "client-gone", 101)
            return False

    @staticmethod
    def _upgrade_server_chunks(upstream_sock: socket.socket, rest: bytes) -> Iterator[bytes]:
        if rest:
            yield rest
        while True:
            try:
                chunk = upstream_sock.recv(READ_SIZE)
            except OSError:
                return
            if not chunk:
                return
            yield chunk

    def _start_client_to_upstream(self, upstream_sock: socket.socket) -> threading.Thread:
        writer = threading.Thread(
            target=self._copy_socket,
            args=(partial(self.rfile.read1, READ_SIZE), upstream_sock),
            daemon=True)
        writer.start()
        return writer

    def _relay_upgrade(self, upstream_sock: socket.socket) -> None:
        upstream_writer = self._start_client_to_upstream(upstream_sock)
        self._copy_socket(partial(upstream_sock.recv, READ_SIZE), self.connection)
        upstream_writer.join(timeout=1.0)

    @staticmethod
    def _shutdown_write(target: socket.socket) -> None:
        try:
            target.shutdown(socket.SHUT_WR)
        except OSError:
            pass

    def _forward_rejection_body(self, upstream_sock: socket.socket, raw_head: bytes, rest: bytes) -> None:
        content_length = _parse_content_length(raw_head)
        if content_length is None:
            self._copy_socket(partial(upstream_sock.recv, READ_SIZE), self.connection)
            return
        remaining = content_length - len(rest)
        try:
            while remaining > 0:
                chunk = upstream_sock.recv(min(READ_SIZE, remaining))
                if not chunk:
                    break
                self.connection.sendall(chunk)
                remaining -= len(chunk)
            self.connection.shutdown(socket.SHUT_WR)
        except OSError:
            pass

    @staticmethod
    def _copy_socket(read: Callable[[], bytes], target: socket.socket) -> None:
        try:
            while chunk := read():
                target.sendall(chunk)
            target.shutdown(socket.SHUT_WR)
        except OSError:
            pass

    def response_from(self, connection: http.client.HTTPConnection, exchange: Exchange) -> http.client.HTTPResponse | None:
        try:
            self.send_upstream(connection, exchange)
            return connection.getresponse()
        except (OSError, http.client.HTTPException) as error:
            self.upstream_failed(exchange, error)
            return None

    def send_upstream(self, connection: http.client.HTTPConnection, exchange: Exchange) -> None:
        request = exchange.request
        dropped = CONNECTION_HEADERS | {"content-length"}
        if exchange.is_under_prefix or exchange.kind in ("next-link", "cut", "cap"):
            dropped = dropped | {"accept-encoding"}
        connection.putrequest(request.method, exchange.target, skip_host=True, skip_accept_encoding=True)
        for name, value in request.received.headers:
            if name.lower() not in dropped:
                connection.putheader(name, value)
        body = request.received.body
        if body or "Content-Length" in self.headers or "Transfer-Encoding" in self.headers:
            connection.putheader("Content-Length", str(len(body)))
        connection.endheaders(body or None)

    def act_on_response(self, exchange: Exchange, response: http.client.HTTPResponse) -> None:
        try:
            if exchange.kind == "drop-response":
                read_from_server(response.read)
                self.record(exchange, "response-dropped", upstreamStatus=response.status)
                self.reset_connection()
                return
            if exchange.kind == "delay":
                time.sleep(exchange.fault.parameter("milliseconds") / 1000)
            self.send(exchange, self.reply_to(exchange, response))
        except (ConnectionError, ServerLost, http.client.HTTPException) as error:
            self.close_connection = True
            outcome = "client-gone" if isinstance(error, ConnectionError) else "upstream-failed"
            self.record_loss(exchange, outcome, response.status)

    def reply_to(self, exchange: Exchange, response: http.client.HTTPResponse) -> Reply:
        headers = [(name, value) for name, value in response.getheaders() if name.lower() not in CONNECTION_HEADERS]
        if exchange.is_under_prefix:
            headers = self.context.settings.prefix.add_to_headers(headers)
        if exchange.kind in ("hold", "next-link", "cap") or exchange.is_under_prefix and has_links(response):
            return self.whole_reply(exchange, response, headers)
        chunks = iter(lambda: read_from_server(partial(response.read1, READ_SIZE)), b"")
        if self.command == "HEAD":
            return Reply(response.status, headers, chunks, None)
        return Reply(response.status, without_length(headers), chunks, response.length)

    def whole_reply(self, exchange: Exchange, response: http.client.HTTPResponse, headers: Headers) -> Reply:
        """A reply that is read to its end first, because its body changes or because it has to wait."""
        content = Content(headers, read_from_server(response.read))
        if exchange.is_under_prefix and has_links(response):
            content = Content(headers, self.context.settings.prefix.add_to_body(content.body))
        if exchange.kind == "next-link":
            content = self.with_next_link_away(exchange, content)
        if exchange.kind == "cap":
            content = self.without_limit_mark(exchange, content)
        details = {}
        if exchange.kind == "hold":
            details["releasedBy"] = self.context.faults.hold(exchange.request)
            if self.client_is_gone():
                raise ConnectionResetError
        if self.command == "HEAD":
            return Reply(response.status, content.headers, iter(()), None, details)
        return Reply(response.status, without_length(content.headers), iter([content.body]), len(content.body), details)

    def with_next_link_away(self, exchange: Exchange, content: Content) -> Content:
        settings = self.context.settings
        changed = lead_to_origin(content, settings.second_origin, settings.prefix.public_origin + exchange.request.path)
        if changed is None:
            self.withdraw_fault(exchange)
        return changed or content

    def without_limit_mark(self, exchange: Exchange, content: Content) -> Content:
        changed = without_limit_mark(content)
        if changed is None:
            self.withdraw_fault(exchange)
        return changed or content

    def client_is_gone(self) -> bool:
        try:
            return self.connection.recv(1, socket.MSG_PEEK | socket.MSG_DONTWAIT) == b""
        except BlockingIOError:
            return False
        except OSError:
            return True

    def framing_of(self, reply: Reply) -> Framing | None:
        """None when a reply of this kind has no body."""
        if self.command == "HEAD" or reply.status in (204, 304):
            return None
        if reply.length is not None:
            return Framing(("Content-Length", str(reply.length)))
        if self.request_version != "HTTP/1.0":
            return Framing(("Transfer-Encoding", "chunked"), chunk_frame, b"0\r\n\r\n")
        self.close_connection = True
        return Framing(("Connection", "close"))

    def send(self, exchange: Exchange, reply: Reply) -> None:
        """Send the reply. Its log entry comes before its last byte, so a client that has it can read the log."""
        framing = self.framing_of(reply)
        self.send_response_only(reply.status)
        for name, value in [*reply.headers, *([framing.header] if framing else [])]:
            self.send_header(name, value)
        if framing is None or reply.length == 0:
            self.finish_exchange(exchange, reply.status, reply.details)
        self.end_headers()
        if framing is None or self.send_body(exchange, reply, framing):
            self.context.faults.delivered(exchange.request)

    def send_body(self, exchange: Exchange, reply: Reply, framing: Framing) -> bool:
        """Whether the client was sent the whole body."""
        try:
            for chunk in filter(None, self.chunks_to_send(exchange, reply)):
                exchange.sent_bytes += len(chunk)
                if exchange.sent_bytes == reply.length and exchange.kind != "cut":
                    self.finish_exchange(exchange, reply.status, reply.details)
                self.wfile.write(framing.encode(chunk))
        except StreamCut:
            self.close_connection = True
            self.record(exchange, "stream-cut", status=reply.status, upstreamStatus=reply.status,
                        sentBytes=exchange.sent_bytes)
            return False
        if reply.length is not None and exchange.sent_bytes < reply.length:
            raise http.client.IncompleteRead(b"", reply.length - exchange.sent_bytes)
        self.finish_exchange(exchange, reply.status, reply.details)
        self.wfile.write(framing.ending)
        return True

    def chunks_to_send(self, exchange: Exchange, reply: Reply) -> Iterator[bytes]:
        if exchange.kind != "cut":
            return reply.chunks
        return cut_chunks(exchange.fault, reply.chunks)

    def reset_connection(self) -> None:
        self.close_connection = True
        reset_socket(self.connection)


for http_method in METHODS:
    setattr(ProxyHandler, f"do_{http_method}", ProxyHandler.proxy)


def proxy_server(address: Address, context: ProxyContext) -> QuietServer:
    return QuietServer(address, type("BoundProxyHandler", (ProxyHandler,), {"context": context}))


def fault_routes(faults: Faults) -> dict[tuple[str, str], Callable[[Any], tuple[int, Any]]]:
    def clear(_: Any) -> tuple[int, Any]:
        faults.clear()
        return 200, {}

    return {
        ("GET", "/faults"): lambda _: (200, faults.describe()),
        ("POST", "/faults"): lambda document: (201, faults.arm(document)),
        ("DELETE", "/faults"): clear,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, required=True)
    parser.add_argument("--control-port", type=int, required=True)
    parser.add_argument("--upstream", required=True, help="origin of the server, for example http://127.0.0.1:8080")
    parser.add_argument("--grpc-upstream", required=True, help="origin of the server for HTTP/2, for example http://127.0.0.1:8081")
    parser.add_argument("--public-origin", required=True, help="origin the server puts in links; clients reach this proxy by it")
    parser.add_argument("--second-origin", required=True, help="origin that redirects and changed next links lead to")
    parser.add_argument("--path-prefix", default="/gis", help="path the same API is also served under")
    parser.add_argument("--log", type=Path, required=True)
    options = parser.parse_args()
    log = RequestLog(options.log, Credentials(json.loads(os.environ.get("CONFORMANCE_CREDENTIALS", "[]"))))
    faults = Faults()
    settings = ProxySettings(
        options.upstream, options.grpc_upstream, options.second_origin, PathPrefix(options.public_origin, options.path_prefix))
    serve_in_background(
        proxy_server((options.host, options.port), ProxyContext(settings, faults, log)),
        control_server((options.host, options.control_port), log, fault_routes(faults)))
    threading.Event().wait()


if __name__ == "__main__":
    main()
