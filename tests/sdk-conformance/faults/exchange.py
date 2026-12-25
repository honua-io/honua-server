# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""What the proxy does with one request, whichever version of HTTP the client speaks."""

from __future__ import annotations

from abc import ABC, abstractmethod
from dataclasses import dataclass
import json
from typing import Any, Iterator

from content import Content, Headers, PathPrefix, cut_after_bytes, cut_after_events, on_origin
from fault_rules import ROW_COUNT_PARAMETER, Fault, Faults, Request
from request_log import ReceivedRequest, RequestLog


@dataclass(frozen=True)
class ProxySettings:
    upstream: str
    grpc_upstream: str
    second_origin: str
    prefix: PathPrefix


@dataclass(frozen=True)
class ProxyContext:
    settings: ProxySettings
    faults: Faults
    log: RequestLog


class ServerLost(Exception):
    """The connection to the server ended inside its reply, which says nothing about the client."""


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

    @property
    def target(self) -> str:
        """What the server is asked for. A cap asks it for the first rows, so its own limit does not matter."""
        if self.kind != "cap":
            return self.request.target
        separator = "&" if self.request.query else "?"
        return f"{self.request.target}{separator}{ROW_COUNT_PARAMETER}={self.fault.parameter('rows')}"


def cut_chunks(fault: Fault, chunks: Iterator[bytes]) -> Iterator[bytes]:
    """The bytes up to where the fault cuts the stream, and then StreamCut."""
    if "afterBytes" in fault.document:
        return cut_after_bytes(chunks, fault.parameter("afterBytes"))
    return cut_after_events(chunks, fault.parameter("eventText", "").encode("utf-8"), fault.parameter("afterEvents"))


class ExchangeHandler(ABC):
    """Takes a fault for a request and acts on it. The subclasses know how to send and how to ask the server."""

    context: ProxyContext

    @abstractmethod
    def forward(self, exchange: Exchange) -> None:
        """Ask the server, and send its reply unless the fault spoils it."""

    @abstractmethod
    def send_whole(self, status: int, headers: Headers, body: bytes) -> None: ...

    @abstractmethod
    def reset_connection(self) -> None: ...

    def handle_exchange(self, received: ReceivedRequest) -> None:
        exchange = self.begin(received)
        exchange.fault = self.context.faults.take(exchange.request)
        actions = {"refuse": self.refuse, "respond": self.respond, "redirect": self.redirect}
        try:
            actions.get(exchange.kind, self.forward)(exchange)
        finally:
            self.context.faults.finished(exchange.request)

    def begin(self, received: ReceivedRequest) -> Exchange:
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
        headers = list(exchange.fault.parameter("headers", {}).items())
        if "content-type" not in (name.lower() for name, _ in headers):
            headers.append(("Content-Type", "text/plain" if is_text else "application/json"))
        body = (document if is_text else json.dumps(document)).encode("utf-8")
        self.answer(exchange, exchange.fault.parameter("status"), Content(headers, body))

    def redirect(self, exchange: Exchange) -> None:
        request, origin = exchange.request, self.context.settings.second_origin
        location = on_origin(request.target, origin, origin)
        self.answer(exchange, exchange.fault.parameter("status", 307), Content([("Location", location)], b""))

    def answer(self, exchange: Exchange, status: int, content: Content) -> None:
        """Reply without the server. A browser needs the cross-origin headers to show the reply to the page."""
        origin = next((value for name, value in exchange.request.received.headers if name.lower() == "origin"), None)
        allowed = [] if origin is None else [
            ("Access-Control-Allow-Origin", origin), ("Access-Control-Allow-Credentials", "true")]
        self.record(exchange, "answered-by-proxy", status=status)
        self.send_whole(status, [*content.headers, *allowed], content.body)
        self.context.faults.delivered(exchange.request)

    def upstream_failed(self, exchange: Exchange, error: Exception) -> None:
        self.withdraw_fault(exchange)
        self.record(exchange, "upstream-failed", status=502)
        self.send_whole(502, [], f"The server did not answer: {type(error).__name__}".encode("utf-8"))

    def record_loss(self, exchange: Exchange, outcome: str, upstream_status: int) -> None:
        """Log a reply that did not arrive whole. A fault that did not act stays armed."""
        if exchange.kind == "cut" or outcome == "upstream-failed" and exchange.kind != "delay":
            self.withdraw_fault(exchange)
        self.record(exchange, outcome, upstreamStatus=upstream_status)

    def finish_exchange(self, exchange: Exchange, status: int, details: dict[str, Any]) -> None:
        if exchange.kind == "cut":
            self.withdraw_fault(exchange)
        self.record(exchange, "forwarded", status=status, upstreamStatus=status, **details)

    def withdraw_fault(self, exchange: Exchange) -> None:
        """The fault did not act on this exchange, so it stays armed for another."""
        if exchange.fault:
            self.context.faults.give_back(exchange.fault)
            exchange.fault = None

    def record(self, exchange: Exchange, outcome: str, **details: Any) -> None:
        """Log how the exchange ended, once: a client that leaves with the last byte changes nothing."""
        if exchange.is_recorded:
            return
        exchange.is_recorded = True
        self.context.log.response(exchange.request.entry, **{
            "status": None, "upstreamStatus": None, "outcome": outcome,
            "fault": exchange.fault.label if exchange.fault else None, **details})
