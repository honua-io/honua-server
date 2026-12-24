# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the fault proxy and the second origin against a small server in this process."""

from __future__ import annotations

import base64
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import http.client
import json
from pathlib import Path
import sys
import threading
import time
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

from fault_test_case import EVENT_COUNT, SECRET, WAIT_SECONDS, ProxyTestCase, origin_of  # noqa: E402


class FaultTests(ProxyTestCase):
    def test_no_fault_passes_the_exchange_through(self):
        status, _, body = self.send("GET", "/item?a=1")
        self.assertEqual((status, json.loads(body)), (200, {"path": "/item?a=1"}))
        self.assertEqual([(entry["outcome"], entry["fault"]) for entry in self.logged()], [("forwarded", None)])

    def test_chunked_request_body_reaches_the_server(self):
        self.send("POST", "/edits", body=iter([b"one ", b"row"]))
        self.assertEqual(self.upstream.commits, [b"one row"])

    def test_drop_response_commits_and_loses_exactly_the_set_number_of_replies(self):
        self.arm(id="lost", kind="drop-response", times=2, match={"method": "POST", "path": "^/edits$"})
        self.assertEqual(self.send("GET", "/item")[0], 200)
        for _ in range(2):
            with self.assertRaises((ConnectionError, http.client.HTTPException)):
                self.send("POST", "/edits", body=b"row")
        self.assertEqual(self.send("POST", "/edits", body=b"row")[0], 200)
        self.assertEqual(len(self.upstream.commits), 3)
        self.assertEqual(self.fired(), ["lost", "lost"])
        dropped = [entry for entry in self.logged() if entry["outcome"] == "response-dropped"]
        self.assertEqual([(entry["status"], entry["upstreamStatus"]) for entry in dropped], [(None, 200)] * 2)
        self.assertEqual([(fault["fired"], fault["remaining"]) for fault in self.armed()], [(2, 0)])

    def test_respond_answers_the_set_number_of_times_without_the_server(self):
        for status in (503, 401):
            with self.subTest(status=status):
                self.arm(id=f"status-{status}", kind="respond", status=status, times=3, headers={"Retry-After": "0"})
                replies = [self.send("POST", "/edits", body=b"row") for _ in range(4)]
                self.assertEqual([reply[0] for reply in replies], [status] * 3 + [200])
                self.assertEqual(replies[0][1]["Retry-After"], "0")
                self.assertEqual(self.fired().count(f"status-{status}"), 3)
        self.assertEqual(len(self.upstream.commits), 2)

    def test_respond_can_answer_success_with_an_error_body(self):
        self.arm(kind="respond", status=200, body={"error": {"code": 400, "message": "no such field"}})
        status, headers, body = self.send("GET", "/item")
        self.assertEqual((status, headers["Content-Type"]), (200, "application/json"))
        self.assertEqual(json.loads(body)["error"]["message"], "no such field")

    def test_refuse_lasts_until_cleared(self):
        self.arm(id="outage", kind="refuse", times="until-cleared")
        for _ in range(4):
            with self.assertRaises((ConnectionError, http.client.HTTPException)):
                self.send("POST", "/edits", body=b"row")
        self.call(self.control, "DELETE", "/faults")
        self.assertEqual(self.send("POST", "/edits", body=b"row")[0], 200)
        self.assertEqual(len(self.upstream.commits), 1)
        self.assertEqual(self.fired(), ["outage"] * 4)

    def test_hold_lets_one_later_response_overtake(self):
        self.arm(id="late", kind="hold", match={"query": "rank = 5"}, releaseAfter={"query": "rank = 7"})
        arrivals = []

        def read(name, query):
            self.send("GET", f"/item?where={query}")
            arrivals.append(name)

        with ThreadPoolExecutor() as pool:
            first = pool.submit(read, "first", "rank+%3D+5")
            deadline = time.monotonic() + WAIT_SECONDS
            while len(self.upstream.seen) < 1 and time.monotonic() < deadline:
                time.sleep(0.01)
            read("unrelated", "rank+%3D+6")
            self.assertFalse(first.done())
            read("second", "rank+%3D+7")
            first.result(WAIT_SECONDS)
        self.assertEqual(arrivals, ["unrelated", "second", "first"])
        self.assertEqual(self.send("GET", "/item?where=rank+%3D+5")[0], 200)
        self.assertEqual(self.fired(), ["late"])
        self.assertEqual([entry["sequence"] for entry in self.logged()], [2, 3, 1, 4])
        self.assertEqual([entry["releasedBy"] for entry in self.logged() if entry["fault"]], ["later-response"])

    def test_a_response_that_was_cut_does_not_release_a_held_one(self):
        self.arm(kind="hold", match={"path": "^/item$"}, releaseAfter={"path": "^/events$"}, timeoutSeconds=1)
        self.arm(kind="cut", afterEvents=1, match={"path": "^/events$"})
        with ThreadPoolExecutor() as pool:
            held = pool.submit(self.send, "GET", "/item")
            deadline = time.monotonic() + WAIT_SECONDS
            while not self.upstream.seen and time.monotonic() < deadline:
                time.sleep(0.01)
            with self.assertRaises(http.client.IncompleteRead):
                self.send("GET", "/events")
            held.result(WAIT_SECONDS)
        self.assertEqual([entry["releasedBy"] for entry in self.logged() if entry["path"] == "/item"], ["timeout"])

    def test_hold_ends_after_its_timeout(self):
        self.arm(kind="hold", releaseAfter={"path": "/never"}, timeoutSeconds=0.05)
        self.assertEqual(self.send("GET", "/item")[0], 200)
        self.assertEqual(self.logged()[0]["releasedBy"], "timeout")

    def test_next_link_leads_to_the_second_origin_once(self):
        self.arm(id="leak", kind="next-link")
        self.send("GET", "/item")
        self.assertEqual(self.armed()[0]["fired"], 0)
        _, headers, body = self.send("GET", "/page")
        target = f"{origin_of(self.second_origin)}/page?after=1&limit=5"
        document = json.loads(body)
        self.assertEqual([link["href"] for link in document["links"]], ["http://public.test:5000/page", target])
        self.assertEqual((document["@odata.nextLink"], headers["Link"]), (target, f'<{target}>; rel="next"'))
        self.assertEqual(document["big"], 9223372036854775807)
        self.assertNotIn(origin_of(self.second_origin).encode(), self.send("GET", "/page")[2])
        self.assertEqual(self.fired(), ["leak"])

    def test_redirect_leads_to_the_second_origin_once(self):
        self.arm(id="away", kind="redirect", status=302)
        status, headers, _ = self.send("GET", "/page?limit=5")
        self.assertEqual((status, headers["Location"]), (302, f"{origin_of(self.second_origin)}/page?limit=5"))
        self.assertEqual(self.upstream.seen, [])
        self.assertEqual(self.send("GET", "/page")[0], 200)
        self.assertEqual(self.fired(), ["away"])

    def test_cut_ends_the_stream_after_the_set_number_of_events(self):
        self.arm(id="cut", kind="cut", afterEvents=3, eventText="change")
        with self.assertRaises(http.client.IncompleteRead) as raised:
            self.send("GET", "/events")
        self.assertEqual(raised.exception.partial.count(b"change"), 3)
        self.assertEqual(self.send("GET", "/events")[2].count(b"change"), EVENT_COUNT)
        self.assertEqual(self.fired(), ["cut"])
        self.assertEqual(self.logged()[0]["outcome"], "stream-cut")

    def test_cut_ends_a_response_after_the_set_number_of_bytes(self):
        self.arm(kind="cut", afterBytes=4)
        with self.assertRaises(http.client.IncompleteRead) as raised:
            self.send("GET", "/item")
        self.assertEqual(len(raised.exception.partial), 4)
        self.assertEqual(self.logged()[0]["sentBytes"], 4)

    def test_cut_beyond_the_end_does_not_count_as_fired(self):
        self.arm(kind="cut", afterEvents=100)
        self.assertEqual(self.send("GET", "/events")[2].count(b"change"), EVENT_COUNT)
        self.assertEqual([(fault["fired"], fault["remaining"]) for fault in self.armed()], [(0, 1)])
        self.assertEqual(self.fired(), [])

    def test_delay_slows_the_set_number_of_pages(self):
        self.arm(id="slow", kind="delay", milliseconds=200, times=2)
        durations = []
        for _ in range(3):
            started = time.monotonic()
            self.send("GET", "/page")
            durations.append(time.monotonic() - started)
        self.assertTrue(all(duration >= 0.2 for duration in durations[:2]), durations)
        self.assertLess(durations[2], 0.2)
        self.assertEqual(self.fired(), ["slow", "slow"])

    def test_the_api_under_the_prefix_links_to_the_prefix(self):
        _, headers, body = self.send("GET", "/gis/page")
        document = json.loads(body)
        self.assertEqual([link["href"] for link in document["links"]],
                         ["http://public.test:5000/gis/page", "http://public.test:5000/gis/page?after=1&limit=5"])
        self.assertIn("/gis/page?", headers["Link"])
        self.assertEqual(self.send("GET", "/gis/moved")[1]["Location"], "/gis/page")
        self.assertEqual([seen[1] for seen in self.upstream.seen], ["/page", "/moved"])
        self.send("GET", "/page")
        self.assertEqual([entry["path"] for entry in self.logged("request")], ["/gis/page", "/gis/moved", "/page"])

    def test_a_browser_preflight_does_not_use_up_a_fault(self):
        self.arm(kind="respond", status=503)
        self.assertEqual(self.send("OPTIONS", "/item")[0], 200)
        status, headers, _ = self.send("GET", "/item", headers={"Origin": "http://page.test"})
        self.assertEqual((status, headers["Access-Control-Allow-Origin"]), (503, "http://page.test"))

    def test_an_unreachable_server_leaves_the_fault_armed(self):
        self.upstream.shutdown()
        self.upstream.server_close()
        self.arm(kind="drop-response")
        self.assertEqual(self.send("GET", "/item")[0], 502)
        self.assertEqual(self.armed()[0]["remaining"], 1)
        self.assertEqual(self.logged()[0]["outcome"], "upstream-failed")

    def test_a_fault_that_cannot_work_is_refused(self):
        invalid = [
            {}, {"kind": "explode"}, {"kind": "respond"}, {"kind": "hold"}, {"kind": "delay"}, {"kind": "cut"},
            {"kind": "cut", "afterBytes": 1, "afterEvents": 1}, {"kind": "refuse", "times": 0},
            {"kind": "refuse", "time": 2}, {"kind": "refuse", "match": {"path": "("}}, {"kind": "refuse", "match": {"url": "x"}}]
        for fault in invalid:
            with self.subTest(fault=fault):
                self.assertEqual(self.call(self.control, "POST", "/faults", body=json.dumps(fault))[0], 400)
        self.assertEqual(self.armed(), [])

    def test_the_log_names_headers_and_never_holds_a_secret(self):
        encoded = "s3cret%2F%2Bvalue%3D"
        basic = base64.b64encode(f"user:{SECRET}".encode()).decode()
        requests = [
            ("header", "GET", "/item", None, {"X-API-Key": SECRET}),
            ("header", "GET", "/item", None, {"Authorization": f"Basic {basic}"}),
            ("header", "GET", "/item", None, {"Cookie": f"a=b; session={encoded}"}),
            ("query", "GET", f"/item?token={encoded}", None, {}),
            ("body", "POST", "/item", json.dumps({"token": SECRET}).replace("+", "\\u002B").replace("/", "\\/"), {}),
            ("body", "POST", "/item", gzip.compress(SECRET.encode()), {"Content-Encoding": "gzip"}),
            ("path", "GET", f"/{encoded}/item", None, {}),
        ]
        for server, log in ((self.proxy, self.log), (self.second_origin, self.second_log)):
            for place, method, path, body, headers in requests:
                with self.subTest(place=place, headers=list(headers)):
                    log.clear()
                    self.call(server, method, path, body=body, headers=headers)
                    entry = log.entries()[0]
                    self.assertEqual(entry["credentialIn"], [place])
                    self.assertLessEqual({name.lower() for name in headers}, set(entry["headerNames"]))
            log.clear()
            self.call(server, "GET", "/item?token=other", headers={"X-API-Key": "other"})
            self.assertEqual(log.entries()[0]["credentialIn"], [])
        written = self.log_path.read_text()
        for form in (SECRET, encoded, basic, "other"):
            self.assertNotIn(form, written)
        self.assertEqual(len(written.splitlines()), 2 * (len(requests) + 1))

    def test_credentials_can_be_replaced_while_running(self):
        self.call(self.control, "PUT", "/credentials", body=json.dumps({"values": ["late-token"]}))
        self.send("GET", "/item", headers={"Authorization": "Bearer late-token"})
        self.assertEqual(self.logged("request")[0]["credentialIn"], ["header"])
        self.assertEqual(self.call(self.control, "PUT", "/credentials", body=json.dumps({"values": [""]}))[0], 400)

    def test_an_idempotency_key_is_logged_as_a_hash(self):
        self.send("POST", "/edits", body=b"row", headers={"Idempotency-Key": "key-1"})
        self.assertEqual(self.logged("request")[0]["headerSha256"],
                         {"idempotency-key": hashlib.sha256(b"key-1").hexdigest()})

    def test_the_second_origin_lets_a_browser_send_its_credential(self):
        status, headers, _ = self.call(self.second_origin, "OPTIONS", "/page", headers={
            "Origin": "http://page.test", "Access-Control-Request-Headers": "x-api-key"})
        self.assertEqual(status, 200)
        self.assertEqual((headers["Access-Control-Allow-Origin"], headers["Access-Control-Allow-Headers"]),
                         ("http://page.test", "x-api-key"))

    def test_parallel_requests_share_the_set_number_of_faults(self):
        self.arm(id="shared", kind="respond", status=503, times=7)
        start = threading.Barrier(20)

        def read(_):
            start.wait(WAIT_SECONDS)
            return self.send("GET", "/item")[0]

        with ThreadPoolExecutor(20) as pool:
            statuses = list(pool.map(read, range(20)))
        self.assertEqual((statuses.count(503), statuses.count(200)), (7, 13))
        self.assertEqual(self.fired(), ["shared"] * 7)


if __name__ == "__main__":
    unittest.main()
