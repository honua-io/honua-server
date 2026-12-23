# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""What the checks on the fault proxy share: a small server in this process, and the proxy in front of it."""

from __future__ import annotations

import http.client
import json
from pathlib import Path
import sys
import tempfile
import time
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(SUITE_DIR), str(SUITE_DIR / "faults")]

from content import PathPrefix  # noqa: E402
from fault_rules import Faults  # noqa: E402
from proxy import ProxyContext, ProxySettings, fault_routes, proxy_server  # noqa: E402
from request_log import (  # noqa: E402
    METHODS, Credentials, QuietHandler, QuietServer, RequestLog, control_server, serve_in_background)
from second_origin import second_origin_server  # noqa: E402

SECRET = "s3cret/+value="
EVENT_COUNT = 5
WAIT_SECONDS = 10


class SmallServer(QuietHandler):
    """Counts commits, links to a next page and streams events, as the API does."""

    def handle_request(self) -> None:
        body = self.read_body()
        self.server.seen.append((self.command, self.path, body))
        path = self.path.split("?")[0]
        if path == "/edits":
            self.server.commits.append(body)
            self.send_whole(200, [("Content-Type", "application/json")], b'{"committed":true}')
        elif path == "/page":
            link = f"{self.server.public_origin}/page?after=1&limit=5"
            document = {"links": [{"rel": "self", "href": f"{self.server.public_origin}/page"}, {"rel": "next", "href": link}],
                        "@odata.nextLink": link, "big": 9223372036854775807}
            self.send_whole(200, [("Content-Type", "application/json"), ("Link", f'<{link}>; rel="next"')],
                            json.dumps(document).encode())
        elif path == "/moved":
            self.send_whole(302, [("Location", "/page")], b"")
        elif path == "/events":
            self.send_response_only(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Transfer-Encoding", "chunked")
            self.end_headers()
            for number in range(EVENT_COUNT):
                event = b": heartbeat\n\ndata: change %d\n\n" % number
                self.wfile.write(b"%x\r\n%s\r\n" % (len(event), event))
            self.wfile.write(b"0\r\n\r\n")
        else:
            self.send_whole(200, [("Content-Type", "application/json")], json.dumps({"path": self.path}).encode())


for http_method in METHODS:
    setattr(SmallServer, f"do_{http_method}", SmallServer.handle_request)


def origin_of(server) -> str:
    return f"http://127.0.0.1:{server.server_address[1]}"


class ProxyTestCase(unittest.TestCase):
    """Runs a proxy in front of the small server, a second origin and the control port."""

    grpc_upstream = "http://127.0.0.1:1"
    upstream_handler = SmallServer

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.log_path = Path(directory.name) / "proxy.jsonl"
        self.log = RequestLog(self.log_path, Credentials([SECRET]))
        self.second_log = RequestLog(Path(directory.name) / "second-origin.jsonl", Credentials([SECRET]))
        self.faults = Faults()
        self.upstream = QuietServer(("127.0.0.1", 0), self.upstream_handler)
        self.upstream.seen, self.upstream.commits = [], []
        self.second_origin = second_origin_server(("127.0.0.1", 0), self.second_log)
        self.upstream.public_origin = "http://public.test:5000"
        settings = ProxySettings(
            origin_of(self.upstream), self.grpc_upstream, origin_of(self.second_origin),
            PathPrefix(self.upstream.public_origin, "/gis"))
        self.proxy = proxy_server(("127.0.0.1", 0), ProxyContext(settings, self.faults, self.log))
        self.control = control_server(("127.0.0.1", 0), self.log, fault_routes(self.faults))
        servers = (self.upstream, self.second_origin, self.proxy, self.control)
        serve_in_background(*servers)
        for server in servers:
            self.addCleanup(server.server_close)
            self.addCleanup(server.shutdown)
        self.addCleanup(self.log.close)
        self.addCleanup(self.second_log.close)

    def await_until(self, happened):
        deadline = time.monotonic() + WAIT_SECONDS
        while not happened() and time.monotonic() < deadline:
            time.sleep(0.01)

    def call(self, server, method, path, **content):
        connection = http.client.HTTPConnection(*server.server_address, timeout=WAIT_SECONDS)
        try:
            connection.request(method, path, **content)
            response = connection.getresponse()
            return response.status, dict(response.getheaders()), response.read()
        finally:
            connection.close()

    def send(self, method, path, **content):
        return self.call(self.proxy, method, path, **content)

    def arm(self, **fault):
        status, _, body = self.call(self.control, "POST", "/faults", body=json.dumps(fault))
        self.assertEqual(status, 201, body)
        return json.loads(body)

    def armed(self):
        return json.loads(self.call(self.control, "GET", "/faults")[2])

    def logged(self, event="response"):
        entries = json.loads(self.call(self.control, "GET", "/log")[2])
        return [entry for entry in entries if entry["event"] == event]

    def fired(self):
        return [entry["fault"]["id"] for entry in self.logged() if entry["fault"]]
