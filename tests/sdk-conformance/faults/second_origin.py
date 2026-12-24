#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""A second origin that records every request and answers with an empty result.

Credentials to look for come from the environment variable CONFORMANCE_CREDENTIALS, a JSON list of texts.
"""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import threading

from grpc_messages import CONTENT_TYPE, EMPTY_MESSAGE
from http2 import Http2Connection, Stream, opens_with_http2, serve_http2
from request_log import (
    METHODS, Address, Credentials, QuietHandler, QuietServer, RequestLog, control_server, serve_in_background)

EMPTY_RESULT = json.dumps({
    "type": "FeatureCollection", "features": [], "numberReturned": 0, "links": [],
    "objectIdFieldName": "objectid", "fields": [], "exceededTransferLimit": False, "value": [],
}).encode("utf-8")


def second_origin_server(address: Address, log: RequestLog) -> QuietServer:
    def record_call(http2: Http2Connection, stream: Stream) -> None:
        """Answer a gRPC call with an empty message, so a client that made it sees a success."""
        log.response(log.request(stream.request), status=200)
        http2.send_headers(stream, [(":status", "200"), ("content-type", CONTENT_TYPE)])
        http2.send_data(stream, EMPTY_MESSAGE)
        http2.end_stream(stream, [("grpc-status", "0")])

    class RecordingHandler(QuietHandler):
        def handle(self) -> None:
            if opens_with_http2(self.connection):
                serve_http2(self.connection, record_call)
            else:
                super().handle()

        def record(self) -> None:
            log.response(log.request(self.receive()), status=200)
            self.send_whole(200, [("Content-Type", "application/json"), *self.cross_origin_headers()], EMPTY_RESULT)

        def cross_origin_headers(self) -> list[tuple[str, str]]:
            """Allow everything, so a browser does not withhold the credential this origin exists to detect."""
            origin = self.headers.get("Origin")
            if origin is None:
                return []
            return [
                ("Access-Control-Allow-Origin", origin),
                ("Access-Control-Allow-Credentials", "true"),
                ("Access-Control-Allow-Methods", ", ".join(METHODS)),
                ("Access-Control-Allow-Headers", self.headers.get("Access-Control-Request-Headers", "")),
            ]

    for method in METHODS:
        setattr(RecordingHandler, f"do_{method}", RecordingHandler.record)
    return QuietServer(address, RecordingHandler)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, required=True)
    parser.add_argument("--control-port", type=int, required=True)
    parser.add_argument("--log", type=Path, required=True)
    options = parser.parse_args()
    log = RequestLog(options.log, Credentials(json.loads(os.environ.get("CONFORMANCE_CREDENTIALS", "[]"))))
    serve_in_background(
        second_origin_server((options.host, options.port), log),
        control_server((options.host, options.control_port), log))
    threading.Event().wait()


if __name__ == "__main__":
    main()
