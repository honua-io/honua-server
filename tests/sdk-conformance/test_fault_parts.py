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

SUITE_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(SUITE_DIR), str(SUITE_DIR / "faults")]

from content import Content, lead_to_origin  # noqa: E402
from fault_rules import Faults, Request  # noqa: E402
from grpc_messages import frames_in, idempotency_key, messages_in  # noqa: E402
from request_log import Credentials, ReceivedRequest, RequestLog  # noqa: E402

SECRET = "s3cret/+Value="
HOLD = {"kind": "hold", "match": {"path": "^/first$"}, "releaseAfter": {"path": "^/later$"}, "timeoutSeconds": 0.5}


APPLY_EDITS, APPLY_SERVICE_EDITS = (f"/geospatial.v1.FeatureService/{name}" for name in ("ApplyEdits", "ApplyServiceEdits"))


def framed(message: bytes, is_compressed: bool = False) -> bytes:
    sent = gzip.compress(message) if is_compressed else message
    return bytes([is_compressed]) + len(sent).to_bytes(4, "big") + sent


def text_field(number: int, text: bytes) -> bytes:
    return bytes([number << 3 | 2, len(text)]) + text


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
        body = framed(b"first") + framed(b"") + framed(b"third", is_compressed=True)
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
            for is_compressed in (False, True):
                with self.subTest(path=path, is_compressed=is_compressed):
                    message = self.OTHER_FIELDS + text_field(field, b"key-1") + self.OTHER_FIELDS
                    self.assertEqual(idempotency_key(path, framed(message, is_compressed)), b"key-1")
                    self.assertEqual(idempotency_key(f"/gis{path}", framed(message)), b"key-1")
                    self.assertIsNone(idempotency_key(path, framed(self.OTHER_FIELDS + text_field(12 - field, b"key-1"))))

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
        body = framed(text_field(1, SECRET.encode()), is_compressed=True)
        for content_type in ("application/grpc", "application/grpc-web+proto"):
            received = ReceivedRequest("POST", APPLY_EDITS, [("Content-Type", content_type)], body)
            self.assertEqual(Credentials([SECRET]).places(received), ["body"])

    def test_a_credential_in_a_body_that_holds_no_message_is_found(self):
        for content_type, body in (("application/grpc", SECRET.encode()), ("text/plain", b"token-2 and more")):
            received = ReceivedRequest("POST", APPLY_EDITS, [("Content-Type", content_type)], body)
            self.assertEqual(Credentials([SECRET, "token-2"]).places(received), ["body"])


if __name__ == "__main__":
    unittest.main()
