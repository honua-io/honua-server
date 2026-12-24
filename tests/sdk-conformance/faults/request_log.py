# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""The request log, credential detection and control endpoint that the fault proxy and the second origin share."""

from __future__ import annotations

import base64
import binascii
from dataclasses import dataclass
import gzip
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import socket
import struct
import threading
import time
from typing import Any, Callable
from urllib.parse import unquote, unquote_plus, urlsplit
import zlib

from grpc_messages import CONTENT_TYPE as GRPC_CONTENT_TYPE, idempotency_key, messages_in

IDEMPOTENCY_KEY = "idempotency-key"
REDACTED = "[redacted]"
JSON_ESCAPE = re.compile(r"\\(?:u([0-9a-fA-F]{4})|(/))")
TOKEN_SEPARATORS = re.compile(r"[\s,;]+")
READ_SIZE = 65536
METHODS = ("GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS")


def decoded_forms(text: str) -> set[str]:
    unescaped = JSON_ESCAPE.sub(lambda match: chr(int(match[1], 16)) if match[1] else match[2], text)
    return {text, unquote(text), unquote_plus(text), unescaped}


def base64_text(token: str) -> str:
    try:
        return base64.b64decode(token + "=" * (-len(token) % 4), altchars=b"-_", validate=True).decode("utf-8")
    except (binascii.Error, ValueError):
        return ""


def body_text(headers: list[tuple[str, str]], body: bytes) -> str:
    values = {name.lower(): value.strip().lower() for name, value in headers}
    encoding = values.get("content-encoding", "")
    if values.get("content-type", "").startswith(GRPC_CONTENT_TYPE):
        body = b"".join(messages_in(body)) or body
    try:
        if encoding == "gzip":
            body = gzip.decompress(body)
        elif encoding == "deflate":
            body = zlib.decompress(body)
    except (OSError, EOFError, zlib.error):
        pass
    return body.decode("utf-8", errors="replace")


@dataclass(frozen=True)
class ReceivedRequest:
    method: str
    target: str
    headers: list[tuple[str, str]]
    body: bytes

    @property
    def path(self) -> str:
        return urlsplit(self.target).path

    @property
    def query(self) -> str:
        return urlsplit(self.target).query

    @property
    def text(self) -> str:
        return body_text(self.headers, self.body)

    @property
    def idempotency_key(self) -> bytes | None:
        """The key in the message of a gRPC edit, or else in the header."""
        in_header = next((value.encode("utf-8") for name, value in self.headers if name.lower() == IDEMPOTENCY_KEY), None)
        return idempotency_key(self.path, self.body) or in_header


class Credentials:
    """The secret values a client was configured with. They are searched for and never written."""

    def __init__(self, values: list[str]):
        self.replace(values)

    def replace(self, values: list[str]) -> None:
        if not all(isinstance(value, str) and value for value in values):
            raise ValueError("a credential is a text that is not empty")
        self._values = tuple(values)

    def _is_in(self, text: str) -> bool:
        return any(value in form for form in decoded_forms(text) for value in self._values)

    def _is_in_name(self, name: str) -> bool:
        """The log and some clients change the case of a name."""
        return any(value.lower() in form.lower() for form in decoded_forms(name) for value in self._values)

    def query_names(self, query: str) -> list[str]:
        """The parameter names. A raw credential can hold = or &, so it can span a name and what follows it."""
        names = set()
        for pair in filter(None, query.split("&")):
            name, _, value = pair.partition("=")
            is_secret = self._is_in_name(unquote_plus(name)) or self._is_in(pair) and not self._is_in(value)
            names.add(REDACTED if is_secret else unquote_plus(name))
        spans_pairs = self._is_in(query) and not any(map(self._is_in, query.split("&")))
        return [REDACTED] if spans_pairs else sorted(names)

    def header_names(self, headers: list[tuple[str, str]]) -> list[str]:
        return sorted({REDACTED if self._is_in_name(name) else name.lower() for name, _ in headers})

    def places(self, request: ReceivedRequest) -> list[str]:
        """The parts of a request that carry a configured value: path, query, header or body."""
        texts = {
            "path": [request.path],
            "query": [request.query, unquote_plus(request.query)],
            "header": [form for _, value in request.headers
                       for form in (value, *map(base64_text, TOKEN_SEPARATORS.split(value)))],
            "body": [request.text],
        }
        redacted_names = {
            "query": REDACTED in self.query_names(request.query), "header": REDACTED in self.header_names(request.headers)}
        return [place for place, candidates in texts.items()
                if redacted_names.get(place) or any(map(self._is_in, candidates))]


class RequestLog:
    """Append-only JSON lines. Clearing forgets the entries served over HTTP and keeps the file."""

    def __init__(self, path: Path, credentials: Credentials):
        self.credentials = credentials
        self._entries: list[dict[str, Any]] = []
        self._lock = threading.Lock()
        self._last_sequence = 0
        path.parent.mkdir(parents=True, exist_ok=True)
        self._file = path.open("a", encoding="utf-8")

    def _append(self, entry: dict[str, Any]) -> None:
        self._entries.append(entry)
        self._file.write(json.dumps(entry) + "\n")
        self._file.flush()

    def request(self, request: ReceivedRequest) -> dict[str, Any]:
        places, key = self.credentials.places(request), request.idempotency_key
        entry = {
            "event": "request",
            "method": request.method,
            "path": REDACTED if "path" in places else request.path,
            "queryNames": self.credentials.query_names(request.query),
            "headerNames": self.credentials.header_names(request.headers),
            "headerSha256": {} if key is None else {IDEMPOTENCY_KEY: hashlib.sha256(key).hexdigest()},
            "credentialIn": places,
        }
        with self._lock:
            self._last_sequence += 1
            entry = {"sequence": self._last_sequence, "at": time.time(), **entry}
            self._append(entry)
        return entry

    def response(self, request: dict[str, Any], **details: Any) -> None:
        with self._lock:
            self._append({"sequence": request["sequence"], "at": time.time(), "event": "response",
                          "method": request["method"], "path": request["path"], **details})

    def entries(self) -> list[dict[str, Any]]:
        with self._lock:
            return list(self._entries)

    def clear(self) -> None:
        with self._lock:
            self._entries.clear()

    def close(self) -> None:
        self._file.close()


def reset_socket(connection: socket.socket) -> None:
    """Abort the connection, so the client sees a loss and not an end. Also wake a thread that waits for data on it."""
    connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
    try:
        connection.shutdown(socket.SHUT_RD)
    except OSError:
        pass
    os.close(connection.detach())


class QuietServer(ThreadingHTTPServer):
    daemon_threads = True
    request_queue_size = 128

    def handle_error(self, request, client_address) -> None:
        """A client that goes away is part of the tests, so it leaves no traceback."""


class QuietHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    disable_nagle_algorithm = True

    def log_message(self, *_: Any) -> None:
        pass

    def receive(self) -> ReceivedRequest:
        return ReceivedRequest(self.command, self.path, self.headers.items(), self.read_body())

    def read_body(self) -> bytes:
        if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
            return self._read_chunks()
        return self.rfile.read(int(self.headers.get("Content-Length") or 0))

    def _read_chunks(self) -> bytes:
        body = bytearray()
        while size := int(self.rfile.readline().split(b";")[0], 16):
            body += self.rfile.read(size)
            self.rfile.readline()
        while self.rfile.readline().strip():
            pass
        return bytes(body)

    def send_whole(self, status: int, headers: list[tuple[str, str]], body: bytes) -> None:
        self.send_response_only(status)
        for name, value in headers:
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)


Address = tuple[str, int]
Route = Callable[[Any], tuple[int, Any]]


def control_server(address: Address, log: RequestLog, routes: dict[tuple[str, str], Route] | None = None) -> QuietServer:
    """A separate listener that drives the tests, so its paths never collide with those of the API."""
    def clear_log(_: Any) -> tuple[int, Any]:
        log.clear()
        return 200, {}

    def replace_credentials(document: Any) -> tuple[int, Any]:
        log.credentials.replace(document["values"])
        return 200, {}

    table: dict[tuple[str, str], Route] = {
        ("GET", "/health"): lambda _: (200, {"status": "ready"}),
        ("GET", "/log"): lambda _: (200, log.entries()),
        ("DELETE", "/log"): clear_log,
        ("PUT", "/credentials"): replace_credentials,
        **(routes or {}),
    }

    class ControlHandler(QuietHandler):
        def answer(self) -> None:
            body = self.read_body()
            route = table.get((self.command, self.path))
            try:
                status, document = route(json.loads(body) if body else None) if route else (404, {"error": "no such route"})
            except (KeyError, TypeError, ValueError) as error:
                status, document = 400, {"error": f"{type(error).__name__}: {error}"}
            self.send_whole(status, [("Content-Type", "application/json")], json.dumps(document).encode("utf-8"))

    for method in METHODS:
        setattr(ControlHandler, f"do_{method}", ControlHandler.answer)
    return QuietServer(address, ControlHandler)


def serve_in_background(*servers: QuietServer) -> None:
    for server in servers:
        threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True).start()
