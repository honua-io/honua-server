#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""An HTTP/1.1 reverse proxy that breaks chosen requests a set number of times.

A test arms faults with POST /faults on the control port. The README lists the kinds and their parameters.
Credentials to look for come from the environment variable CONFORMANCE_CREDENTIALS, a JSON list of texts.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
import http.client
from itertools import count
import json
import os
from pathlib import Path
import re
import socket
import struct
import sys
import threading
import time
from typing import Any, Callable, Iterator
from urllib.parse import unquote_plus, urljoin, urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from json_schema import schema_errors  # noqa: E402
from request_log import (  # noqa: E402
    METHODS, Credentials, QuietHandler, QuietServer, RequestLog, body_text, control_server, serve_in_background)

MATCH = {
    "type": "object",
    "properties": {name: {"type": "string"} for name in ("method", "path", "query", "body")},
    "additionalProperties": False,
}
PARAMETERS: dict[str, dict[str, Any]] = {
    "drop-response": {},
    "refuse": {},
    "respond": {"status": {"type": "integer", "minimum": 200}, "body": {}, "headers": {"type": "object"}},
    "hold": {"releaseAfter": MATCH, "timeoutSeconds": {"type": "number", "exclusiveMinimum": 0}},
    "next-link": {},
    "redirect": {"status": {"enum": [301, 302, 303, 307, 308]}},
    "cut": {
        "afterBytes": {"type": "integer", "minimum": 0},
        "afterEvents": {"type": "integer", "minimum": 1},
        "eventText": {"type": "string"},
    },
    "delay": {"milliseconds": {"type": "integer", "minimum": 0}},
}
REQUIRED_PARAMETERS = {"respond": ["status"], "hold": ["releaseAfter"], "delay": ["milliseconds"]}
UNTIL_CLEARED = "until-cleared"
CONNECTION_HEADERS = {
    "connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "proxy-connection", "te", "trailer",
    "transfer-encoding", "upgrade", "expect"}
LINKED_CONTENT = re.compile(r"json|xml|html", re.IGNORECASE)
NEXT_LINK_MEMBERS = ("@odata.nextLink", "nextLink", "next")
NEXT_LINK_HEADER = re.compile(r'<([^>]*)>(?=[^,]*;\s*rel="?next"?)', re.IGNORECASE)
END_OF_EVENT = re.compile(rb"\r?\n\r?\n")
READ_SIZE = 65536
DELIVERY_GRACE_SECONDS = 0.1


def fault_schema(kind: str) -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {
            "id": {"type": "string", "minLength": 1},
            "kind": {"const": kind},
            "times": {"oneOf": [{"type": "integer", "minimum": 1}, {"const": UNTIL_CLEARED}]},
            "match": MATCH,
            **PARAMETERS[kind],
        },
        "required": ["kind", *REQUIRED_PARAMETERS.get(kind, [])],
        "additionalProperties": False,
    }


@dataclass(frozen=True)
class Request:
    method: str
    path: str
    query: str
    headers: list[tuple[str, str]]
    body: bytes
    entry: dict[str, Any]

    def matches(self, rule: dict[str, str]) -> bool:
        """Whether every pattern of the rule is found. The method is compared as a whole."""
        texts = {
            "path": lambda: self.path,
            "query": lambda: unquote_plus(self.query),
            "body": lambda: unquote_plus(body_text(self.headers, self.body)),
        }
        return all(
            self.method == pattern.upper() if name == "method" else re.search(pattern, texts[name]()) is not None
            for name, pattern in rule.items())


@dataclass
class Fault:
    document: dict[str, Any]
    remaining: float
    fired: int = 0

    @property
    def kind(self) -> str:
        return self.document["kind"]

    @property
    def label(self) -> dict[str, str]:
        return {"id": self.document["id"], "kind": self.kind}

    def parameter(self, name: str, default: Any = None) -> Any:
        return self.document.get(name, default)

    def describe(self) -> dict[str, Any]:
        remaining = UNTIL_CLEARED if self.remaining == float("inf") else self.remaining
        return {**self.document, "fired": self.fired, "remaining": remaining}


class Faults:
    """The armed faults. A request takes the first one that matches, and one that could not act goes back.

    A browser sends OPTIONS requests on its own, so those only take a fault whose rule names that method.
    """

    def __init__(self) -> None:
        self._faults: list[Fault] = []
        self._held: list[tuple[Request, Fault, threading.Event]] = []
        self._lock = threading.Lock()
        self._numbers = count(1)

    def arm(self, document: Any) -> dict[str, Any]:
        kind = document["kind"]
        if kind not in PARAMETERS:
            raise ValueError(f"the kind is one of {', '.join(PARAMETERS)}")
        errors = list(schema_errors(document, fault_schema(kind)))
        if kind == "cut" and ("afterBytes" in document) == ("afterEvents" in document):
            errors.append("a cut has either afterBytes or afterEvents")
        if errors:
            raise ValueError("; ".join(errors))
        for rule in (document.get("match", {}), document.get("releaseAfter", {})):
            for pattern in rule.values():
                try:
                    re.compile(pattern)
                except re.error as error:
                    raise ValueError(f"{pattern} is not a regular expression: {error}") from error
        times = document.get("times", 1)
        with self._lock:
            fault = Fault({"id": f"fault-{next(self._numbers)}", **document},
                          float("inf") if times == UNTIL_CLEARED else times)
            if any(other.document["id"] == fault.document["id"] for other in self._faults):
                raise ValueError(f"the fault {fault.document['id']} is already armed")
            self._faults.append(fault)
            return fault.describe()

    def describe(self) -> list[dict[str, Any]]:
        with self._lock:
            return [fault.describe() for fault in self._faults]

    def clear(self) -> None:
        with self._lock:
            self._faults.clear()
            for _, _, release in self._held:
                release.set()

    def take(self, request: Request) -> Fault | None:
        with self._lock:
            for fault in self._faults:
                rule = fault.parameter("match", {})
                if request.method == "OPTIONS" and "method" not in rule:
                    continue
                if fault.remaining > 0 and request.matches(rule):
                    fault.remaining -= 1
                    fault.fired += 1
                    return fault
        return None

    def give_back(self, fault: Fault) -> None:
        with self._lock:
            fault.remaining += 1
            fault.fired -= 1

    def hold(self, request: Request, fault: Fault) -> str:
        """Wait until a later request that matches releaseAfter has its response, and say what ended the wait."""
        release = threading.Event()
        held = (request, fault, release)
        with self._lock:
            self._held.append(held)
        overtaken = release.wait(fault.parameter("timeoutSeconds", 30))
        with self._lock:
            self._held.remove(held)
        time.sleep(DELIVERY_GRACE_SECONDS)
        return "later-response" if overtaken else "timeout"

    def delivered(self, request: Request) -> None:
        with self._lock:
            for held, fault, release in self._held:
                if request.entry["sequence"] > held.entry["sequence"] and request.matches(fault.parameter("releaseAfter")):
                    release.set()


def on_origin(url: str, origin: str, base: str) -> str:
    """The same path and query on another origin."""
    parts = urlsplit(urljoin(base, url))
    return origin + parts.path + (f"?{parts.query}" if parts.query else "")


def with_next_links(document: Any, change: Callable[[str], str]) -> Any:
    if isinstance(document, list):
        return [with_next_links(item, change) for item in document]
    if not isinstance(document, dict):
        return document
    changed = {
        name: change(value) if name in NEXT_LINK_MEMBERS and isinstance(value, str) else with_next_links(value, change)
        for name, value in document.items()}
    if document.get("rel") == "next" and isinstance(document.get("href"), str):
        changed["href"] = change(document["href"])
    return changed


def until_cut(chunks: Iterator[bytes], fault: Fault) -> Iterator[bytes]:
    """The bytes before the cut. Leaves the iterator unfinished when it cuts and exhausts it when it does not."""
    limit = fault.parameter("afterBytes")
    if limit is not None:
        for chunk in chunks:
            if len(chunk) > limit:
                yield chunk[:limit]
                raise StreamCut
            yield chunk
            limit -= len(chunk)
        return
    text = fault.parameter("eventText", "").encode("utf-8")
    missing = fault.parameter("afterEvents")
    pending = b""
    for chunk in chunks:
        pending += chunk
        while end := END_OF_EVENT.search(pending):
            event, pending = pending[:end.end()], pending[end.end():]
            yield event
            missing -= text in event
            if missing == 0:
                raise StreamCut
    yield pending


class StreamCut(Exception):
    """The cut point of a stream was reached."""


@dataclass(frozen=True)
class ProxySettings:
    upstream: str
    public_origin: str
    second_origin: str
    path_prefix: str


def proxy_server(host: str, port: int, settings: ProxySettings, faults: Faults, log: RequestLog) -> QuietServer:
    upstream = urlsplit(settings.upstream)
    unprefixed_link = re.compile(
        re.escape(settings.public_origin) + r"(?![0-9])(?!" + re.escape(settings.path_prefix) + r"(?![^/\"'<>?\s]))")

    def add_prefix(text: str) -> str:
        return unprefixed_link.sub(settings.public_origin + settings.path_prefix, text)

    class ProxyHandler(QuietHandler):
        def proxy(self) -> None:
            self.is_recorded = False
            body = self.read_body()
            headers = self.headers.items()
            entry = log.request(self.command, self.path, headers, body)
            parts = urlsplit(self.path)
            under_prefix = f"{parts.path}/".startswith(settings.path_prefix + "/")
            path = (parts.path.removeprefix(settings.path_prefix) or "/") if under_prefix else parts.path
            request = Request(self.command, path, parts.query, headers, body, entry)
            if self.headers.get("Upgrade"):
                self.answer(request, None, 501, [], b"The conformance proxy does not carry upgraded connections")
                return
            fault = faults.take(request)
            kind = fault.kind if fault else None
            if kind == "refuse":
                self.abort(request, fault, "connection-refused", None)
            elif kind == "respond":
                self.respond(request, fault)
            elif kind == "redirect":
                location = on_origin(request.path, settings.second_origin, settings.second_origin)
                location += f"?{request.query}" if request.query else ""
                self.answer(request, fault, fault.parameter("status", 307), [("Location", location)], b"")
            else:
                self.forward(request, fault, under_prefix)

        def respond(self, request: Request, fault: Fault) -> None:
            document = fault.parameter("body", "")
            body = document if isinstance(document, str) else json.dumps(document)
            headers = {
                "Content-Type": "text/plain" if isinstance(document, str) else "application/json",
                **fault.parameter("headers", {})}
            self.answer(request, fault, fault.parameter("status"), list(headers.items()), body.encode("utf-8"))

        def answer(self, request: Request, fault: Fault | None, status: int, headers: list[tuple[str, str]], body: bytes) -> None:
            """Reply without the server. A browser needs the cross-origin headers to show the reply to the page."""
            origin = self.headers.get("Origin")
            if origin is not None:
                headers = [*headers, ("Access-Control-Allow-Origin", origin), ("Access-Control-Allow-Credentials", "true")]
            self.record(request, fault, "answered-by-proxy", status, None)
            self.send_whole(status, headers, body)
            faults.delivered(request)

        def forward(self, request: Request, fault: Fault | None, under_prefix: bool) -> None:
            kind = fault.kind if fault else None
            reads_body = under_prefix or kind in ("next-link", "cut")
            connection = http.client.HTTPConnection(upstream.hostname, upstream.port)
            try:
                response = self.send_upstream(connection, request, reads_body)
            except (OSError, http.client.HTTPException) as error:
                connection.close()
                if fault:
                    faults.give_back(fault)
                self.record(request, None, "upstream-failed", 502, None)
                self.send_whole(502, [], f"The server did not answer: {type(error).__name__}".encode("utf-8"))
                return
            try:
                if kind == "drop-response":
                    response.read()
                    self.abort(request, fault, "response-dropped", response.status)
                    return
                if kind == "delay":
                    time.sleep(fault.parameter("milliseconds") / 1000)
                self.deliver(request, fault, under_prefix, response)
            except (ConnectionError, http.client.HTTPException) as error:
                self.close_connection = True
                if kind == "cut":
                    faults.give_back(fault)
                    fault = None
                outcome = "client-gone" if isinstance(error, ConnectionError) else "upstream-failed"
                self.record(request, fault, outcome, None, response.status)
            finally:
                connection.close()

        def send_upstream(self, connection: http.client.HTTPConnection, request: Request,
                          reads_body: bool) -> http.client.HTTPResponse:
            connection.putrequest(
                request.method, request.path + (f"?{request.query}" if request.query else ""),
                skip_host=True, skip_accept_encoding=True)
            dropped = CONNECTION_HEADERS | {"content-length"} | ({"accept-encoding"} if reads_body else set())
            for name, value in request.headers:
                if name.lower() not in dropped:
                    connection.putheader(name, value)
            if request.body or "Content-Length" in self.headers or "Transfer-Encoding" in self.headers:
                connection.putheader("Content-Length", str(len(request.body)))
            connection.endheaders(request.body or None)
            return connection.getresponse()

        def deliver(self, request: Request, fault: Fault | None, under_prefix: bool, response: http.client.HTTPResponse) -> None:
            kind = fault.kind if fault else None
            headers = [(name, value) for name, value in response.getheaders() if name.lower() not in CONNECTION_HEADERS]
            details: dict[str, Any] = {}
            has_links = LINKED_CONTENT.search(response.getheader("Content-Type", "")) is not None
            if kind == "hold" or kind == "next-link" or under_prefix and has_links:
                body = response.read()
                if under_prefix and has_links:
                    body = add_prefix(body.decode("utf-8", "surrogateescape")).encode("utf-8", "surrogateescape")
                if kind == "next-link":
                    changed = self.lead_to_second_origin(headers, body, request)
                    if changed is None:
                        faults.give_back(fault)
                        fault = None
                    else:
                        headers, body = changed
                if kind == "hold":
                    details["releasedBy"] = faults.hold(request, fault)
                    if self.client_is_gone():
                        raise ConnectionResetError
                chunks = iter([body] if body else [])
                headers = [(name, value) for name, value in headers if name.lower() != "content-length" or self.command == "HEAD"]
                length: int | None = None if self.command == "HEAD" else len(body)
            else:
                chunks = iter(lambda: response.read1(READ_SIZE), b"")
                length = response.length if response.getheader("Content-Length") and self.command != "HEAD" else None
                headers = [(name, value) for name, value in headers if name.lower() != "content-length" or length is None]
            if under_prefix:
                headers = [(name, self.prefixed_header(name, value)) for name, value in headers]
            self.stream(request, fault, response.status, headers, chunks, length, details)

        def lead_to_second_origin(self, headers: list[tuple[str, str]], body: bytes,
                                  request: Request) -> tuple[list[tuple[str, str]], bytes] | None:
            """Point every next link at the second origin, or return None when the response has none."""
            found: list[str] = []

            def change(url: str) -> str:
                found.append(url)
                return on_origin(url, settings.second_origin, settings.public_origin + request.path)

            headers = [
                (name, NEXT_LINK_HEADER.sub(lambda link: f"<{change(link[1])}>", value) if name.lower() == "link" else value)
                for name, value in headers]
            try:
                document = with_next_links(json.loads(body), change)
                body = json.dumps(document, ensure_ascii=False).encode("utf-8") if found else body
            except ValueError:
                pass
            return (headers, body) if found else None

        def prefixed_header(self, name: str, value: str) -> str:
            if name.lower() == "location" and value.startswith("/") and not value.startswith("//"):
                return settings.path_prefix + value
            return add_prefix(value) if name.lower() in ("location", "link", "content-location") else value

        def client_is_gone(self) -> bool:
            try:
                return self.connection.recv(1, socket.MSG_PEEK | socket.MSG_DONTWAIT) == b""
            except BlockingIOError:
                return False
            except OSError:
                return True

        def stream(self, request: Request, fault: Fault | None, status: int, headers: list[tuple[str, str]],
                   chunks: Iterator[bytes], length: int | None, details: dict[str, Any]) -> None:
            """Send the response. Its log entry comes before its last byte, so a client that has it can read the log."""
            has_body = self.command != "HEAD" and status not in (204, 304)
            chunked = has_body and length is None and self.request_version != "HTTP/1.0"
            self.send_response_only(status)
            for name, value in headers:
                self.send_header(name, value)
            if has_body and length is not None:
                self.send_header("Content-Length", str(length))
            elif chunked:
                self.send_header("Transfer-Encoding", "chunked")
            elif has_body:
                self.send_header("Connection", "close")
                self.close_connection = True
            cuts = fault is not None and fault.kind == "cut"
            if not cuts and (not has_body or length == 0):
                self.record(request, fault, "forwarded", status, status, **details)
            self.end_headers()
            sent = 0
            try:
                for chunk in until_cut(chunks, fault) if cuts else chunks:
                    if not chunk or not has_body:
                        continue
                    sent += len(chunk)
                    if sent == length and not cuts:
                        self.record(request, fault, "forwarded", status, status, **details)
                    self.wfile.write(b"%x\r\n%s\r\n" % (len(chunk), chunk) if chunked else chunk)
            except StreamCut:
                self.close_connection = True
                self.record(request, fault, "stream-cut", status, status, sentBytes=sent)
                return
            if length is not None and has_body and sent < length:
                raise http.client.IncompleteRead(b"", length - sent)
            if cuts:
                faults.give_back(fault)
                fault = None
            self.record(request, fault, "forwarded", status, status, **details)
            if chunked:
                self.wfile.write(b"0\r\n\r\n")
            faults.delivered(request)

        def abort(self, request: Request, fault: Fault, outcome: str, upstream_status: int | None) -> None:
            """Reset the connection without a reply."""
            self.record(request, fault, outcome, None, upstream_status)
            self.close_connection = True
            self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
            os.close(self.connection.detach())

        def record(self, request: Request, fault: Fault | None, outcome: str, status: int | None,
                   upstream_status: int | None, **details: Any) -> None:
            """Log how the request ended, once: a client that leaves with the last byte changes nothing."""
            if self.is_recorded:
                return
            self.is_recorded = True
            log.response(request.entry, status=status, upstreamStatus=upstream_status, outcome=outcome,
                         fault=fault.label if fault else None, **details)

    for method in METHODS:
        setattr(ProxyHandler, f"do_{method}", ProxyHandler.proxy)
    return QuietServer((host, port), ProxyHandler)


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
    settings = ProxySettings(options.upstream, options.public_origin, options.second_origin, options.path_prefix)
    serve_in_background(
        proxy_server(options.host, options.port, settings, faults, log),
        control_server(options.host, options.control_port, log, fault_routes(faults)))
    threading.Event().wait()


if __name__ == "__main__":
    main()
