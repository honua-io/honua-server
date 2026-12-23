#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""An HTTP/1.1 reverse proxy that breaks chosen requests a set number of times.

A test arms faults with POST /faults on the control port. The README lists the kinds and their parameters.
Credentials to look for come from the environment variable CONFORMANCE_CREDENTIALS, a JSON list of texts.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass, field
import http.client
import json
import os
from pathlib import Path
import socket
import struct
import threading
import time
from typing import Any, Callable, Iterator
from urllib.parse import urlsplit

from content import (
    LINKED_CONTENT, Content, Headers, PathPrefix, StreamCut, cut_after_bytes, cut_after_events, lead_to_origin, on_origin)
from fault_rules import Fault, Faults, Request
from request_log import (
    METHODS, Address, Credentials, QuietHandler, QuietServer, RequestLog, control_server, serve_in_background)

CONNECTION_HEADERS = {
    "connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "proxy-connection", "te", "trailer",
    "transfer-encoding", "upgrade", "expect"}
READ_SIZE = 65536


@dataclass(frozen=True)
class ProxySettings:
    upstream: str
    second_origin: str
    prefix: PathPrefix


@dataclass(frozen=True)
class ProxyContext:
    settings: ProxySettings
    faults: Faults
    log: RequestLog


@dataclass
class Exchange:
    """One request on its way through the proxy, and the fault that took it."""

    request: Request
    fault: Fault | None = None
    is_under_prefix: bool = False
    is_recorded: bool = False
    sent_bytes: int = 0

    @property
    def kind(self) -> str | None:
        return self.fault.kind if self.fault else None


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


def has_links(response: http.client.HTTPResponse) -> bool:
    return LINKED_CONTENT.search(response.getheader("Content-Type", "")) is not None


class ProxyHandler(QuietHandler):
    context: ProxyContext

    def proxy(self) -> None:
        exchange = self.begin()
        if self.headers.get("Upgrade"):
            self.answer(exchange, 501, Content([], b"The conformance proxy does not carry upgraded connections"))
            return
        exchange.fault = self.context.faults.take(exchange.request)
        actions = {"refuse": self.refuse, "respond": self.respond, "redirect": self.redirect}
        try:
            actions.get(exchange.kind, self.forward)(exchange)
        finally:
            self.context.faults.finished(exchange.request)

    def begin(self) -> Exchange:
        received = self.receive()
        prefix = self.context.settings.prefix
        is_under_prefix = prefix.is_on(received.path)
        path = (received.path.removeprefix(prefix.path) or "/") if is_under_prefix else received.path
        return Exchange(Request(received, path, self.context.log.request(received)), is_under_prefix=is_under_prefix)

    def refuse(self, exchange: Exchange) -> None:
        self.record(exchange, "connection-refused")
        self.reset_connection()

    def respond(self, exchange: Exchange) -> None:
        document = exchange.fault.parameter("body", "")
        is_text = isinstance(document, str)
        headers = {
            "Content-Type": "text/plain" if is_text else "application/json",
            **exchange.fault.parameter("headers", {})}
        body = (document if is_text else json.dumps(document)).encode("utf-8")
        self.answer(exchange, exchange.fault.parameter("status"), Content(list(headers.items()), body))

    def redirect(self, exchange: Exchange) -> None:
        request, origin = exchange.request, self.context.settings.second_origin
        location = on_origin(request.path, origin, origin) + (f"?{request.query}" if request.query else "")
        self.answer(exchange, exchange.fault.parameter("status", 307), Content([("Location", location)], b""))

    def answer(self, exchange: Exchange, status: int, content: Content) -> None:
        """Reply without the server. A browser needs the cross-origin headers to show the reply to the page."""
        origin = self.headers.get("Origin")
        allowed = [] if origin is None else [
            ("Access-Control-Allow-Origin", origin), ("Access-Control-Allow-Credentials", "true")]
        self.record(exchange, "answered-by-proxy", status=status)
        self.send_whole(status, [*content.headers, *allowed], content.body)
        self.context.faults.delivered(exchange.request)

    def forward(self, exchange: Exchange) -> None:
        upstream = urlsplit(self.context.settings.upstream)
        connection = http.client.HTTPConnection(upstream.hostname, upstream.port)
        try:
            response = self.response_from(connection, exchange)
            if response:
                self.act_on_response(exchange, response)
        finally:
            connection.close()

    def response_from(self, connection: http.client.HTTPConnection, exchange: Exchange) -> http.client.HTTPResponse | None:
        try:
            self.send_upstream(connection, exchange)
            return connection.getresponse()
        except (OSError, http.client.HTTPException) as error:
            self.withdraw_fault(exchange)
            self.record(exchange, "upstream-failed", status=502)
            self.send_whole(502, [], f"The server did not answer: {type(error).__name__}".encode("utf-8"))
            return None

    def send_upstream(self, connection: http.client.HTTPConnection, exchange: Exchange) -> None:
        request = exchange.request
        dropped = CONNECTION_HEADERS | {"content-length"}
        if exchange.is_under_prefix or exchange.kind in ("next-link", "cut"):
            dropped = dropped | {"accept-encoding"}
        connection.putrequest(
            request.method, request.path + (f"?{request.query}" if request.query else ""),
            skip_host=True, skip_accept_encoding=True)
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
                response.read()
                self.record(exchange, "response-dropped", upstreamStatus=response.status)
                self.reset_connection()
                return
            if exchange.kind == "delay":
                time.sleep(exchange.fault.parameter("milliseconds") / 1000)
            self.send(exchange, self.reply_to(exchange, response))
        except (ConnectionError, http.client.HTTPException) as error:
            self.close_connection = True
            if exchange.kind == "cut":
                self.withdraw_fault(exchange)
            outcome = "client-gone" if isinstance(error, ConnectionError) else "upstream-failed"
            self.record(exchange, outcome, upstreamStatus=response.status)

    def reply_to(self, exchange: Exchange, response: http.client.HTTPResponse) -> Reply:
        headers = [(name, value) for name, value in response.getheaders() if name.lower() not in CONNECTION_HEADERS]
        if exchange.is_under_prefix:
            headers = self.context.settings.prefix.add_to_headers(headers)
        if exchange.kind in ("hold", "next-link") or exchange.is_under_prefix and has_links(response):
            return self.whole_reply(exchange, response, headers)
        chunks = iter(lambda: response.read1(READ_SIZE), b"")
        if self.command == "HEAD":
            return Reply(response.status, headers, chunks, None)
        return Reply(response.status, without_length(headers), chunks, response.length)

    def whole_reply(self, exchange: Exchange, response: http.client.HTTPResponse, headers: Headers) -> Reply:
        """A reply that is read to its end first, because its body changes or because it has to wait."""
        content = Content(headers, response.read())
        if exchange.is_under_prefix and has_links(response):
            content = Content(headers, self.context.settings.prefix.add_to_body(content.body))
        if exchange.kind == "next-link":
            content = self.with_next_link_away(exchange, content)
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
            self.finish_exchange(exchange, reply)
        self.end_headers()
        if framing is None or self.send_body(exchange, reply, framing):
            self.context.faults.delivered(exchange.request)

    def send_body(self, exchange: Exchange, reply: Reply, framing: Framing) -> bool:
        """Whether the client was sent the whole body."""
        try:
            for chunk in filter(None, self.chunks_to_send(exchange, reply)):
                exchange.sent_bytes += len(chunk)
                if exchange.sent_bytes == reply.length and exchange.kind != "cut":
                    self.finish_exchange(exchange, reply)
                self.wfile.write(framing.encode(chunk))
        except StreamCut:
            self.close_connection = True
            self.record(exchange, "stream-cut", status=reply.status, upstreamStatus=reply.status,
                        sentBytes=exchange.sent_bytes)
            return False
        if reply.length is not None and exchange.sent_bytes < reply.length:
            raise http.client.IncompleteRead(b"", reply.length - exchange.sent_bytes)
        self.finish_exchange(exchange, reply)
        self.wfile.write(framing.ending)
        return True

    def chunks_to_send(self, exchange: Exchange, reply: Reply) -> Iterator[bytes]:
        if exchange.kind != "cut":
            return reply.chunks
        fault = exchange.fault
        if "afterBytes" in fault.document:
            return cut_after_bytes(reply.chunks, fault.parameter("afterBytes"))
        text = fault.parameter("eventText", "").encode("utf-8")
        return cut_after_events(reply.chunks, text, fault.parameter("afterEvents"))

    def finish_exchange(self, exchange: Exchange, reply: Reply) -> None:
        if exchange.kind == "cut":
            self.withdraw_fault(exchange)
        self.record(exchange, "forwarded", status=reply.status, upstreamStatus=reply.status, **reply.details)

    def withdraw_fault(self, exchange: Exchange) -> None:
        """The fault did not act on this exchange, so it stays armed for another."""
        if exchange.fault:
            self.context.faults.give_back(exchange.fault)
            exchange.fault = None

    def reset_connection(self) -> None:
        self.close_connection = True
        self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
        os.close(self.connection.detach())

    def record(self, exchange: Exchange, outcome: str, **details: Any) -> None:
        """Log how the exchange ended, once: a client that leaves with the last byte changes nothing."""
        if exchange.is_recorded:
            return
        exchange.is_recorded = True
        self.context.log.response(exchange.request.entry, **{
            "status": None, "upstreamStatus": None, "outcome": outcome,
            "fault": exchange.fault.label if exchange.fault else None, **details})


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
    parser.add_argument("--public-origin", required=True, help="origin the server puts in links; clients reach this proxy by it")
    parser.add_argument("--second-origin", required=True, help="origin that redirects and changed next links lead to")
    parser.add_argument("--path-prefix", default="/gis", help="path the same API is also served under")
    parser.add_argument("--log", type=Path, required=True)
    options = parser.parse_args()
    log = RequestLog(options.log, Credentials(json.loads(os.environ.get("CONFORMANCE_CREDENTIALS", "[]"))))
    faults = Faults()
    settings = ProxySettings(
        options.upstream, options.second_origin, PathPrefix(options.public_origin, options.path_prefix))
    serve_in_background(
        proxy_server((options.host, options.port), ProxyContext(settings, faults, log)),
        control_server((options.host, options.control_port), log, fault_routes(faults)))
    threading.Event().wait()


if __name__ == "__main__":
    main()
