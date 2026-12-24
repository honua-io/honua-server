# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on the parts of the fault proxy that need no connection: fault rules, links and the request log."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import time
import unittest
from unittest import mock
import zlib

SUITE_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(SUITE_DIR), str(SUITE_DIR / "faults")]

from content import (  # noqa: E402
    Content, PathPrefix, StreamCut, cut_after_bytes, cut_after_events, events_in, lead_to_origin, without_limit_mark)
from fault_rules import Faults, Request  # noqa: E402
from grpc_messages import frames_in, idempotency_key, messages_in, size_of  # noqa: E402
from request_log import Credentials, ReceivedRequest, RequestLog  # noqa: E402

SECRET = "s3cret/+Value="
HOLD = {"kind": "hold", "match": {"path": "^/first$"}, "releaseAfter": {"path": "^/later$"}, "timeoutSeconds": 0.5}


APPLY_EDITS, APPLY_SERVICE_EDITS = (f"/geospatial.v1.FeatureService/{name}" for name in ("ApplyEdits", "ApplyServiceEdits"))


def framed(message: bytes) -> bytes:
    return b"\0" + len(message).to_bytes(4, "big") + message


def framed_compressed(message: bytes) -> bytes:
    return b"\1" + framed(gzip.compress(message))[1:]


def text_field(number: int, text: bytes) -> bytes:
    return bytes([number << 3 | 2, len(text)]) + text


def request(sequence: int, path: str, method: str = "GET") -> Request:
    return Request(ReceivedRequest(method, path, [], b""), path, {"sequence": sequence})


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

    def test_only_a_later_request_that_matches_releases_a_held_one(self):
        for sequence, path, method in ((1, "/later", "GET"), (2, "/later", "GET"), (3, "/other", "GET"), (3, "/later", "OPTIONS")):
            with self.subTest(sequence=sequence, path=path, method=method):
                faults = Faults()
                faults.arm({**HOLD, "timeoutSeconds": 0.01})
                held = request(2, "/first")
                faults.take(held)
                faults.delivered(request(sequence, path, method))
                self.assertEqual(faults.hold(held), "timeout")

    def test_the_first_reason_for_a_release_counts(self):
        faults = Faults()
        faults.arm(HOLD)
        held = request(1, "/first")
        faults.take(held)
        faults.delivered(request(2, "/later"))
        faults.clear()
        self.assertEqual(faults.hold(held), "later-response")

    def test_a_request_with_another_fault_waits_for_no_release(self):
        faults = Faults()
        faults.arm({"kind": "drop-response", "match": {"path": "^/first$"}})
        self.assertEqual(faults.take(request(1, "/first")).kind, "drop-response")
        faults.delivered(request(2, "/later"))

    def test_a_hold_without_a_timeout_ends_after_thirty_seconds(self):
        faults = Faults()
        faults.arm({name: value for name, value in HOLD.items() if name != "timeoutSeconds"})
        held = request(1, "/first")
        faults.take(held)
        with mock.patch("threading.Event.wait") as wait:
            faults.hold(held)
        wait.assert_called_once_with(30)

    def test_a_rule_that_names_the_method_takes_a_preflight(self):
        faults = Faults()
        faults.arm({"kind": "refuse", "match": {"method": "options"}})
        self.assertIsNone(faults.take(request(1, "/first")))
        self.assertIsNotNone(faults.take(request(2, "/first", "OPTIONS")))

    def test_the_smallest_parameters_can_be_armed_and_smaller_ones_cannot(self):
        smallest = [
            {"kind": "refuse", "id": "a"}, {"kind": "refuse", "times": 1}, {"kind": "respond", "status": 200},
            {"kind": "cut", "afterBytes": 0}, {"kind": "cut", "afterEvents": 1}, {"kind": "delay", "milliseconds": 0},
            {"kind": "cap", "rows": 1},
            {**HOLD, "timeoutSeconds": 0.001},
            *({"kind": "redirect", "status": status} for status in (301, 302, 303, 307, 308))]
        for fault in smallest:
            with self.subTest(fault):
                Faults().arm(fault)
        too_small = [
            {"kind": "refuse", "id": ""}, {"kind": "refuse", "times": 0}, {"kind": "respond", "status": 199},
            {"kind": "cut", "afterBytes": -1}, {"kind": "cut", "afterEvents": 0}, {"kind": "delay", "milliseconds": -1},
            {"kind": "cap", "rows": 0}, {"kind": "cap"},
            {"kind": "redirect", "status": 304}, {**HOLD, "timeoutSeconds": 0}]
        for fault in too_small:
            with self.subTest(fault), self.assertRaises(ValueError):
                Faults().arm(fault)

    def test_an_unknown_kind_is_answered_with_the_known_ones(self):
        with self.assertRaisesRegex(ValueError, "^the kind is one of drop-response, refuse, .*, delay, cap$"):
            Faults().arm({"kind": "explode"})

    def test_a_cap_takes_only_a_read_of_every_row(self):
        def takes_cap(target, form=b"", content_type="application/x-www-form-urlencoded; charset=utf-8"):
            faults = Faults()
            faults.arm({"kind": "cap", "rows": 1000})
            received = ReceivedRequest("POST" if form else "GET", target, [("X-Other", "a"), ("content-type", content_type)], form)
            return faults.take(Request(received, received.path, {"sequence": 1})) is not None

        read = "/FeatureServer/1/query"
        for target in (read, f"{read}?where=1%3D1&f=arrow", f"{read}?resultOffset=1000", f"{read}?returnCountOnly=false",
                       f"{read}?objectIds=&outStatistics="):
            with self.subTest(target):
                self.assertTrue(takes_cap(target))
        self.assertTrue(takes_cap(read, b"where=1%3D1&f=json"))
        self.assertTrue(takes_cap(read, content_type="application/json"))
        for content_type in ("application/json", "multipart/form-data; boundary=x", ""):
            self.assertFalse(takes_cap(read, b"where=1%3D1&f=json", content_type))
        others = ("resultRecordCount=1000", "RESULTRECORDCOUNT=5", "resultRecordCount=", "returnCountOnly=true", "returnIdsOnly=True",
                  "returnExtentOnly=true", "objectIds=1,2", "outStatistics=%5B%7B%7D%5D")
        for parameter in others:
            with self.subTest(parameter):
                self.assertFalse(takes_cap(f"{read}?f=json&{parameter}"))
                self.assertFalse(takes_cap(read, f"f=json&{parameter}".encode()))
        self.assertFalse(takes_cap("/FeatureServer/1"))

    def test_a_fault_that_lasts_until_cleared_says_so(self):
        faults = Faults()
        faults.arm({"kind": "refuse", "times": "until-cleared"})
        faults.take(request(1, "/first"))
        self.assertEqual([(fault["remaining"], fault["fired"]) for fault in faults.describe()], [("until-cleared", 1)])


class CapTests(unittest.TestCase):
    MARKED = b'{"features": [9223372036854775807], "exceededTransferLimit": true}'

    def without_mark(self, body, content_type="application/json"):
        changed = without_limit_mark(Content([("X-Other", "arrow"), ("content-type", content_type)], body))
        return changed and changed.body

    def test_a_part_of_a_layer_loses_its_mark_and_keeps_its_rows(self):
        self.assertEqual(json.loads(self.without_mark(self.MARKED)), {"features": [9223372036854775807]})
        self.assertEqual(self.without_mark('{"name": "é", "exceededTransferLimit": true}'.encode()), '{"name": "é"}'.encode())

    def test_a_columnar_reply_has_no_mark_to_lose_and_always_counts(self):
        for content_type in ("application/vnd.apache.arrow.stream", "application/vnd.apache.parquet", "application/X-PARQUET"):
            self.assertEqual(self.without_mark(b"rows", content_type), b"rows")

    def test_a_reply_that_is_not_marked_json_is_no_part_of_a_layer(self):
        for body in (b'{"features": []}', b'{"exceededTransferLimit": false}', b'{"error": {"code": 400}}', b"[]", b"", b"\x0a\xff"):
            with self.subTest(body):
                self.assertIsNone(self.without_mark(body))
        self.assertIsNone(without_limit_mark(Content([], b"rows")))


class CutTests(unittest.TestCase):
    def arrived(self, chunks):
        """What arrives, and whether the stream was cut after it."""
        received = []
        try:
            for chunk in chunks:
                received.append(chunk)
        except StreamCut:
            return b"".join(received), True
        return b"".join(received), False

    def test_a_cut_in_bytes_needs_a_byte_that_does_not_arrive(self):
        for limit, arrived in ((0, (b"", True)), (3, (b"abc", True)), (4, (b"abcd", False)), (5, (b"abcd", False))):
            with self.subTest(limit):
                self.assertEqual(self.arrived(cut_after_bytes(iter([b"ab", b"cd"]), limit)), arrived)

    def test_the_rest_after_the_last_event_is_passed_on_and_is_no_event(self):
        self.assertEqual(list(events_in(iter([b"data: 1\n", b"\ndata: 2"]))), [b"data: 1\n\n", b"data: 2"])
        self.assertEqual(
            self.arrived(cut_after_events(iter([b"data: 1\n\ndata: 2"]), b"data", 2)), (b"data: 1\n\ndata: 2", False))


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

    def test_only_these_members_hold_a_next_link(self):
        address = "http://first.test/page?after=1"
        documents = {True: [{name: address} for name in ("next", "nextLink", "@odata.nextLink")] + [{"rel": "next", "href": address}],
                     False: [{name: address} for name in ("previous", "nextPage", "href")] + [{"rel": "nextpage", "href": address}]}
        for is_link, examples in documents.items():
            for document in examples:
                with self.subTest(document):
                    content = Content([], json.dumps({"links": [document]}).encode())
                    changed = lead_to_origin(content, "http://second.test", "http://first.test/")
                    self.assertIs(changed is not None and b"http://second.test/page?after=1" in changed.body, is_link)

    def test_only_a_text_is_a_next_link(self):
        document = {"next": None, "nextLink": {"next": "/page?after=1"}, "links": [{"rel": "next"}, {"rel": "next", "href": 5}]}
        changed = lead_to_origin(Content([], json.dumps(document).encode()), "http://second.test", "http://first.test/page")
        self.assertEqual(json.loads(changed.body), {**document, "nextLink": {"next": "http://second.test/page?after=1"}})

    def test_only_the_link_header_holds_a_next_link(self):
        link = '<http://first.test/page?after=1>; rel="next"'
        moved = link.replace("first", "second")
        headers = [("Link", link), ("link", link), ("X-Note", link), ("X-Link", link)]
        changed = lead_to_origin(Content(headers, b""), "http://second.test", "http://first.test/")
        self.assertEqual(changed.headers, [("Link", moved), ("link", moved), ("X-Note", link), ("X-Link", link)])


class PathPrefixTests(unittest.TestCase):
    def test_only_the_headers_that_hold_an_address_of_the_server_move(self):
        origin = "http://first.test:5000"
        moved = PathPrefix(origin, "/gis").add_to_headers
        for name, value, expected in (
                ("Location", "/page", "/gis/page"), ("Location", f"{origin}/page", f"{origin}/gis/page"),
                ("Location", "//other.test/page", "//other.test/page"), ("Location", "page", "page"),
                ("Content-Location", f"{origin}/page", f"{origin}/gis/page"), ("Link", f"<{origin}/page>", f"<{origin}/gis/page>"),
                ("X-Path", "/page", "/page"), ("X-Origin", f"{origin}/page", f"{origin}/page")):
            with self.subTest(name=name, value=value):
                self.assertEqual(moved([(name, value)]), [(name, expected)])


class BodyTextTests(unittest.TestCase):
    def test_a_body_is_read_the_way_its_headers_say(self):
        grpc, packed = framed(b"words"), gzip.compress(b"words")
        cut_short = packed[:-4]
        for name, value, body, text in (
                ("Content-Encoding", "deflate", zlib.compress(b"words"), "words"), ("Content-Encoding", "gzip", packed, "words"),
                ("Content-Encoding", " GZIP ", packed, "words"),
                ("Content-Encoding", "gzip", cut_short, cut_short.decode(errors="replace")),
                ("Content-Encoding", "identity", zlib.compress(b"words"), zlib.compress(b"words").decode(errors="replace")),
                ("Content-Encoding", "identity", packed, packed.decode(errors="replace")),
                ("Content-Type", "application/grpc", grpc, "words"), ("Content-Type", "application/grpc", b"", ""),
                ("Content-Type", "application/octet-stream", grpc, grpc.decode())):
            with self.subTest(name=name, value=value, body=body):
                self.assertEqual(ReceivedRequest("POST", "/item", [(name, value)], body).text, text)

    def test_a_credential_has_to_be_a_text(self):
        for value in ("", 5, None):
            with self.subTest(value), self.assertRaises(ValueError):
                Credentials([value])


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


class GrpcMessageTests(unittest.TestCase):
    OTHER_FIELDS = (
        text_field(1, b"service") + b"\x10\x80\x01"  # the number 128 takes two bytes
        + b"\x19" + b"\xff" * 8 + b"\x25" + b"\xff" * 4 + text_field(6, b"\x42\x03not"))

    def logged_hashes(self, path, body, headers=()):
        with tempfile.TemporaryDirectory() as directory:
            log = RequestLog(Path(directory) / "log.jsonl", Credentials([]))
            self.addCleanup(log.close)
            return log.request(ReceivedRequest("POST", path, list(headers), body))["headerSha256"]

    def test_messages_are_found_however_the_body_is_split(self):
        body = framed(b"first") + framed(b"") + framed_compressed(b"third")
        for size in (1, 4, 7, len(body)):
            chunks = [body[start:start + size] for start in range(0, len(body), size)]
            self.assertEqual(b"".join(frames_in(chunks)), body)
            self.assertEqual(len(list(frames_in(chunks))), 3)
        self.assertEqual(messages_in(body), [b"first", b"", b"third"])
        self.assertEqual(list(frames_in([body, b"\0\0"]))[-1], b"\0\0")
        for unfinished in (body[:-1], body + b"\0\0", b"no frames here"):
            self.assertEqual(messages_in(unfinished), [])

    def test_a_message_is_passed_on_before_the_next_one_arrives(self):
        def chunks(message):
            yield framed(message)
            self.fail("the message was held back")

        for message in (b"first", b""):
            self.assertEqual(next(frames_in(chunks(message))), framed(message))

    def test_the_key_of_an_edit_is_read_from_its_field_of_the_message(self):
        for path, field in ((APPLY_EDITS, 8), (APPLY_SERVICE_EDITS, 4)):
            for frame in (framed, framed_compressed):
                with self.subTest(path=path, frame=frame.__name__):
                    message = self.OTHER_FIELDS + text_field(field, b"key-1") + self.OTHER_FIELDS
                    self.assertEqual(idempotency_key(path, frame(message)), b"key-1")
                    self.assertEqual(idempotency_key(f"/gis{path}", framed(message)), b"key-1")
                    self.assertIsNone(idempotency_key(path, framed(self.OTHER_FIELDS + text_field(12 - field, b"key-1"))))

    def test_a_number_before_the_key_takes_its_own_size(self):
        for number in (b"\x25" + b"\xff" * 4, b"\x19" + b"\xff" * 8, b"\x10\x80\x01"):
            with self.subTest(number):
                self.assertEqual(idempotency_key(APPLY_EDITS, framed(number + text_field(8, b"key-1"))), b"key-1")

    def test_every_byte_of_the_announced_size_counts(self):
        self.assertEqual(size_of(b"\0\x01\x02\x03\x04"), 5 + 0x01020304)

    def test_a_long_key_is_read_whole(self):
        key = b"k" * 200
        self.assertEqual(idempotency_key(APPLY_EDITS, framed(b"\x42\xc8\x01" + key + text_field(9, b"next"))), key)

    def test_what_carries_no_key_has_none(self):
        keyed = framed(text_field(8, b"key-1"))
        for path, body in (
                (APPLY_EDITS, framed(self.OTHER_FIELDS)), (APPLY_EDITS, framed(text_field(8, b""))), (APPLY_EDITS, b""),
                (APPLY_EDITS, b"{}"), (APPLY_EDITS, framed(b"\x42")), (APPLY_EDITS, framed(b"\x42\x09key-1")),
                (APPLY_EDITS, framed(text_field(8, b"key-1") + b"\x19half")), (APPLY_EDITS, framed(b"\x43four" + text_field(8, b"key-1"))),
                (APPLY_EDITS, b"\x01" + keyed[1:]), (APPLY_EDITS.replace("Apply", "Query"), keyed), ("/edits", keyed)):
            with self.subTest(path=path, body=body):
                self.assertIsNone(idempotency_key(path, body))

    def test_the_log_has_the_hash_of_a_key_in_the_message_or_in_the_header(self):
        def digest(key):
            return {"idempotency-key": hashlib.sha256(key).hexdigest()}

        header, keyed = [("Idempotency-Key", "key-2")], framed(text_field(8, b"key-1"))
        self.assertEqual(self.logged_hashes(APPLY_EDITS, keyed), digest(b"key-1"))
        self.assertEqual(self.logged_hashes(APPLY_EDITS, keyed, header), digest(b"key-1"))
        self.assertEqual(self.logged_hashes(APPLY_EDITS, framed(b""), header), digest(b"key-2"))
        self.assertEqual(self.logged_hashes(APPLY_EDITS, framed(b"")), {})

    def test_a_credential_in_a_compressed_message_is_found(self):
        body = framed_compressed(text_field(1, SECRET.encode()))
        for content_type in ("application/grpc", "application/grpc-web+proto"):
            received = ReceivedRequest("POST", APPLY_EDITS, [("Content-Type", content_type)], body)
            self.assertEqual(Credentials([SECRET]).places(received), ["body"])

    def test_a_credential_in_a_body_that_holds_no_message_is_found(self):
        for content_type, body in (("application/grpc", SECRET.encode()), ("text/plain", b"token-2 and more")):
            received = ReceivedRequest("POST", APPLY_EDITS, [("Content-Type", content_type)], body)
            self.assertEqual(Credentials([SECRET, "token-2"]).places(received), ["body"])


if __name__ == "__main__":
    unittest.main()
