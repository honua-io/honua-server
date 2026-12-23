# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the parts of the fault proxy that need no connection: fault rules, links and the request log."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import sys
import tempfile
import time
import unittest

SUITE_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(SUITE_DIR), str(SUITE_DIR / "faults")]

from content import Content, lead_to_origin  # noqa: E402
from fault_rules import Faults, Request  # noqa: E402
from request_log import Credentials, ReceivedRequest, RequestLog  # noqa: E402

SECRET = "s3cret/+Value="
HOLD = {"kind": "hold", "match": {"path": "^/first$"}, "releaseAfter": {"path": "^/later$"}, "timeoutSeconds": 0.5}


def request(sequence: int, path: str) -> Request:
    return Request(ReceivedRequest("GET", path, [], b""), path, {"sequence": sequence})


class FaultRuleTests(unittest.TestCase):
    def test_a_generated_id_skips_the_ids_in_use(self):
        faults = Faults()
        for taken in ("fault-2", "fault-3"):
            faults.arm({"id": taken, "kind": "refuse"})
        self.assertEqual([faults.arm({"kind": "refuse"})["id"] for _ in range(2)], ["fault-1", "fault-4"])
        with self.assertRaisesRegex(ValueError, "already armed"):
            faults.arm({"id": "fault-1", "kind": "refuse"})

    def test_a_later_response_releases_a_request_that_still_waits_for_the_server(self):
        faults = Faults()
        faults.arm(HOLD)
        first = request(1, "/first")
        faults.take(first)
        faults.delivered(request(2, "/later"))
        self.assertEqual(faults.hold(first), "later-response")

    def test_clearing_the_faults_is_not_a_later_response(self):
        faults = Faults()
        faults.arm({**HOLD, "timeoutSeconds": 10})
        first = request(1, "/first")
        faults.take(first)
        with ThreadPoolExecutor() as pool:
            waiting = pool.submit(faults.hold, first)
            time.sleep(0.1)
            faults.clear()
            self.assertEqual(waiting.result(5), "cleared")


class NextLinkTests(unittest.TestCase):
    def leads_away(self, link: str) -> bool:
        return lead_to_origin(Content([("Link", link)], b""), "http://second.test", "http://first.test/page") is not None

    def test_only_the_relation_next_is_a_next_link(self):
        for relation in ('"next"', "next", '"NEXT"', '"prefetch next"', '"next last"', 'next; title="b"', "next , <a>; rel=self"):
            with self.subTest(relation):
                self.assertTrue(self.leads_away(f"<http://first.test/page?after=1>; rel={relation}"))
        for relation in ('"nextpage"', "nextpage", "next-item", '"next-item"', '"pre-next"', '"prev"'):
            with self.subTest(relation):
                self.assertFalse(self.leads_away(f"<http://first.test/page?after=1>; rel={relation}"))


class RequestLogTests(unittest.TestCase):
    def logged(self, target: str, *header_names: str) -> dict:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "log.jsonl"
            log = RequestLog(path, Credentials([SECRET, "one&two"]))
            log.request(ReceivedRequest("GET", target, [(name, "x") for name in header_names], b""))
            log.close()
            text = path.read_text(encoding="utf-8")
        for part in ("s3cret", "alue", "one", "two"):
            self.assertNotIn(part, text)
        return json.loads(text)

    def test_a_credential_in_the_name_of_a_query_parameter_is_redacted(self):
        for query in (SECRET, "s3cret%2F%2BValue%3D", "s3cret%252F%252BValue%253D", f"a{SECRET}b=1", "one&two", "one%26two=1"):
            with self.subTest(query):
                entry = self.logged(f"/item?{query}")
                self.assertEqual((entry["credentialIn"], entry["queryNames"]), (["query"], ["[redacted]"]))
        self.assertEqual(self.logged(f"/item?limit=5&{SECRET}")["queryNames"], ["[redacted]", "limit"])

    def test_the_name_beside_a_credential_stays_readable(self):
        self.assertEqual(self.logged(f"/item?token={SECRET}&f=json&empty")["queryNames"], ["empty", "f", "token"])

    def test_a_credential_in_the_name_of_a_header_is_redacted(self):
        for name in (SECRET, SECRET.lower(), f"X-{SECRET.upper()}"):
            with self.subTest(name):
                entry = self.logged("/item", name, "Accept")
                self.assertEqual((entry["credentialIn"], entry["headerNames"]), (["header"], ["[redacted]", "accept"]))


if __name__ == "__main__":
    unittest.main()
