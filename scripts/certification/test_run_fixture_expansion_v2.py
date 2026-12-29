from __future__ import annotations

import base64
import hashlib
import hmac
import http.server
import importlib.util
import json
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
RUNNER_PATH = Path(__file__).with_name("run-fixture-expansion-v2.py")
SPEC = importlib.util.spec_from_file_location("run_fixture_expansion_v2", RUNNER_PATH)
assert SPEC is not None and SPEC.loader is not None
runner = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = runner
SPEC.loader.exec_module(runner)

VALID_SHA = "a" * 40
VALID_DIGEST = "sha256:" + "b" * 64
VALID_CUT = "2026-12-27T18:00:00Z"
SIGNING_KEY = "client-compat-certification-signing-key-2026-wave-1"
LIVE_ITEMS_ETAG = '"live-items-rev-7"'
LIVE_EDIT_ETAG = '"live-edit-item-42"'
BAD_REQUEST_TOKENS = ("crs=", "limit=-1", "bbox=not-a-bbox", "limit=1000000")
PMTILES_CANONICAL_PATH = "/api/v1/tiles/pmtiles/pmtiles/test_service/0/WebMercatorQuad.pmtiles"


def _verify_hs256_claims(auth_header: str) -> dict | None:
    if not auth_header.startswith("Bearer "):
        return None
    parts = auth_header.removeprefix("Bearer ").split(".")
    if len(parts) != 3:
        return None
    signing_input = f"{parts[0]}.{parts[1]}".encode("ascii")
    expected_sig = base64.urlsafe_b64encode(
        hmac.new(SIGNING_KEY.encode("utf-8"), signing_input, hashlib.sha256).digest()
    ).rstrip(b"=").decode("ascii")
    if not hmac.compare_digest(expected_sig, parts[2]):
        return None
    padded = parts[1] + "=" * (-len(parts[1]) % 4)
    claims = json.loads(base64.urlsafe_b64decode(padded))
    return claims if claims.get("exp", 0) > time.time() else None


def _admin_response(headers: dict[str, str]) -> tuple[int, dict[str, str], bytes]:
    claims = _verify_hs256_claims(headers.get("Authorization", ""))
    if claims is None:
        return 401, {}, b'{"title":"Unauthorized","status":401}'
    return 403, {}, b'{"title":"Forbidden","status":403}'


def _edr_response(path: str) -> tuple[int, dict[str, str], bytes]:
    if not path.startswith("/edr/collections/2000/"):
        return 404, {}, b'{"title":"Not Found","status":404}'
    return 400, {}, b'{"title":"Bad Request","status":400}'


def _editable_item_response(handler: http.server.BaseHTTPRequestHandler, body: bytes) -> tuple[int, dict[str, str], bytes]:
    if handler.command == "GET" and handler.path.endswith("/items?limit=1"):
        return 200, {"ETag": LIVE_ITEMS_ETAG}, b'{"type":"FeatureCollection","features":[{"type":"Feature","id":1,"geometry":null,"properties":{"name":"a"}}]}'
    if handler.command == "GET" and handler.path.endswith("/items/1"):
        return 200, {"ETag": LIVE_EDIT_ETAG}, b'{"type":"Feature","id":1,"geometry":{"type":"Point","coordinates":[0,0]},"properties":{"name":"a"}}'
    if handler.command == "PUT":
        if handler.headers.get("If-Match") != LIVE_EDIT_ETAG:
            return 412, {}, b'{"title":"Precondition Failed"}'
        parsed = json.loads(body.decode("utf-8"))
        if parsed.get("type") != "Feature" or "properties" not in parsed:
            return 400, {}, b'{"title":"Invalid Feature"}'
        return 200, {"ETag": '"live-edit-item-43"'}, b'{"status":"updated"}'
    return 404, {}, b'{"title":"Not Found"}'


def _pmtiles_response(headers: dict[str, str]) -> tuple[int, dict[str, str], bytes]:
    rng = headers.get("Range", "")
    if "999999999" in rng:
        return 416, {}, b""
    return (206, {"Content-Range": "bytes 0-15/1024"}, b"0123456789abcdef") if rng else (200, {}, b"0123456789abcdef")


def _default_features_response(handler: http.server.BaseHTTPRequestHandler, headers: dict[str, str], body: bytes) -> tuple[int, dict[str, str], bytes]:
    if any(token in handler.path for token in BAD_REQUEST_TOKENS):
        return 400, {}, b'{"title":"Bad Request","status":400}'
    if handler.command == "POST" and b"rings" in body:
        return 400, {}, b'{"title":"Invalid geometry"}'
    if headers.get("If-None-Match") == LIVE_ITEMS_ETAG:
        return 304, {"ETag": LIVE_ITEMS_ETAG}, b""
    return 200, {"ETag": LIVE_ITEMS_ETAG}, b'{"type":"FeatureCollection","features":[]}'


def _status_for_request(handler: http.server.BaseHTTPRequestHandler, body: bytes) -> tuple[int, dict[str, str], bytes]:
    headers = {k: v for k, v in handler.headers.items()}
    path = handler.path
    if path.startswith("/api/v1/admin/services"):
        return _admin_response(headers)
    if path.startswith("/edr/"):
        return _edr_response(path)
    if path == PMTILES_CANONICAL_PATH:
        return _pmtiles_response(headers)
    if path.startswith("/ogc/features/collections/10/"):
        return _editable_item_response(handler, body)
    return _default_features_response(handler, headers, body)


def _make_handler(responder):
    class Handler(http.server.BaseHTTPRequestHandler):
        def _respond(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            body = self.rfile.read(length) if length > 0 else b""
            code, extra_headers, payload = responder(self, body)
            self.send_response(code)
            for key, val in extra_headers.items():
                self.send_header(key, val)
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(payload)

        do_GET = _respond
        do_HEAD = _respond
        do_POST = _respond
        do_PUT = _respond

        def log_message(self, format: str, *args: object) -> None:
            return

    return Handler


def _leaking_responder(handler: http.server.BaseHTTPRequestHandler, body: bytes) -> tuple[int, dict[str, str], bytes]:
    code, extra_headers, payload = _status_for_request(handler, body)
    if handler.path.startswith("/api/v1/admin/services"):
        return code, extra_headers, b"System.Exception: Npgsql connection string leaked"
    return code, extra_headers, payload


class RunFixtureExpansionV2Tests(unittest.TestCase):
    def _start_server(self, responder) -> tuple[http.server.ThreadingHTTPServer, str]:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(responder))
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.shutdown)
        self.addCleanup(server.server_close)
        port = server.server_address[1]
        return server, f"http://127.0.0.1:{port}"

    def test_full_tranche2_run_and_verify_passes(self) -> None:
        _, base_url = self._start_server(_status_for_request)
        with tempfile.TemporaryDirectory() as tmp:
            receipt_path = Path(tmp) / "receipt.json"
            rc = runner.main([
                "run",
                "--base-url", base_url,
                "--source-sha", VALID_SHA,
                "--image-digest", VALID_DIGEST,
                "--cut-at", VALID_CUT,
                "--oidc-signing-key", SIGNING_KEY,
                "--output", str(receipt_path),
            ])
            self.assertEqual(rc, 0)
            receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
            self.assertEqual(receipt["summary"]["total"], 24)
            self.assertEqual(receipt["summary"]["passed"], 24)
            self.assertEqual(receipt["summary"]["failed"], 0)
            verify_rc = runner.main([
                "verify",
                "--receipt", str(receipt_path),
                "--expected-source-sha", VALID_SHA,
                "--expected-image-digest", VALID_DIGEST,
                "--require-all-tranche2",
            ])
            self.assertEqual(verify_rc, 0)

    def test_missing_bearer_tokens_fails_explicitly(self) -> None:
        _, base_url = self._start_server(_status_for_request)
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        receipt, ok = runner.run_harness(REPO_ROOT, target, {"families": {"auth-denial"}})
        self.assertFalse(ok)
        by_id = {row["id"]: row for row in receipt["results"]}
        for cid in ("FIX2-AUTH-03", "FIX2-AUTH-04", "FIX2-AUTH-05"):
            self.assertEqual(by_id[cid]["status"], "fail")
            self.assertIn("missing bearer token", by_id[cid]["error"])

    def test_denial_secret_leak_fails_closed(self) -> None:
        _, base_url = self._start_server(_leaking_responder)
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        receipt, ok = runner.run_harness(
            REPO_ROOT,
            target,
            {"families": {"auth-denial"}, "oidc_signing_key": SIGNING_KEY},
        )
        self.assertFalse(ok)
        self.assertGreater(receipt["summary"]["failed"], 0)
        self.assertTrue(any("leaked internal markers" in (r["error"] or "") for r in receipt["results"]))

    def test_tampered_receipt_digest_and_missing_tranche2_fail_closed(self) -> None:
        _, base_url = self._start_server(_status_for_request)
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        receipt, ok = runner.run_harness(REPO_ROOT, target, {"families": {"crs-axis"}})
        self.assertTrue(ok)
        problems = runner.verify_receipt(receipt, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("missing passing tranche-2 cases" in p for p in problems), problems)

        tampered = json.loads(json.dumps(receipt))
        tampered["results"][0]["statusCode"] = 201
        problems = runner.verify_receipt(tampered, REPO_ROOT)
        self.assertTrue(any("receiptDigest mismatch" in p for p in problems), problems)

    def test_invalid_candidate_identity_fails_closed(self) -> None:
        with self.assertRaises(ValueError):
            runner.validate_candidate(runner.CandidateTarget("ftp://bad", VALID_SHA, VALID_DIGEST, VALID_CUT))
        with self.assertRaises(ValueError):
            runner.validate_candidate(runner.CandidateTarget("http://127.0.0.1:5000", "short", VALID_DIGEST, VALID_CUT))
        with self.assertRaises(ValueError):
            runner.validate_candidate(runner.CandidateTarget("http://127.0.0.1:5000", VALID_SHA, "md5:bad", VALID_CUT))


def _resign_receipt(receipt: dict) -> dict:
    body = {k: v for k, v in receipt.items() if k != "receiptDigest"}
    return {**body, "receiptDigest": runner.VERIFIER.canonical_json_digest(body)}


class VerifyFixtureExpansionV2ReceiptTests(unittest.TestCase):
    def _build_valid_receipt(self) -> dict:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(_status_for_request))
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.shutdown)
        self.addCleanup(server.server_close)
        base_url = f"http://127.0.0.1:{server.server_address[1]}"
        target = runner.CandidateTarget(base_url, VALID_SHA, VALID_DIGEST, VALID_CUT)
        receipt, ok = runner.run_harness(REPO_ROOT, target, {"oidc_signing_key": SIGNING_KEY})
        self.assertTrue(ok)
        return receipt

    def test_verify_rejects_wrong_manifest_id(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["manifestId"] = "honua.client-certification-fixture-expansion/v999"
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("manifestId" in p for p in problems), problems)

    def test_verify_rejects_duplicate_result_ids(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["results"].append(dict(receipt["results"][0]))
        receipt["summary"]["total"] = len(receipt["results"])
        receipt["summary"]["passed"] = len(receipt["results"])
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("duplicate" in p.lower() for p in problems), problems)

    def test_verify_rejects_unknown_result_ids(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["results"].append({
            "id": "FIX2-FAKE-99",
            "family": "crs-axis",
            "status": "pass",
            "statusCode": 200,
            "method": "GET",
            "path": "/fake",
            "error": None,
        })
        receipt["summary"]["total"] = len(receipt["results"])
        receipt["summary"]["passed"] = len(receipt["results"])
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("unknown" in p.lower() for p in problems), problems)

    def test_verify_rejects_mismatched_summary_families_and_row_family(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["summary"]["families"] = ["crs-axis"]
        tampered = _resign_receipt(receipt)
        problems = runner.verify_receipt(tampered, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("summary.families" in p for p in problems), problems)

        wrong_row = self._build_valid_receipt()
        wrong_row["results"][0]["family"] = "limits"
        wrong_row["summary"]["families"] = sorted({row["family"] for row in wrong_row["results"]})
        tampered_row = _resign_receipt(wrong_row)
        row_problems = runner.verify_receipt(tampered_row, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("family" in p for p in row_problems), row_problems)

    def test_verify_enforces_generated_at_not_before_cut_at(self) -> None:
        receipt = self._build_valid_receipt()
        receipt["generatedAt"] = "2026-12-27T17:59:59Z"
        before_cut = _resign_receipt(receipt)
        problems = runner.verify_receipt(before_cut, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("generatedAt" in p for p in problems), problems)

        receipt["generatedAt"] = "2026-12-27T19:00:00+02:00"
        offset_before_cut = _resign_receipt(receipt)
        offset_problems = runner.verify_receipt(offset_before_cut, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("generatedAt" in p for p in offset_problems), offset_problems)

        receipt["generatedAt"] = VALID_CUT
        at_cut = _resign_receipt(receipt)
        self.assertEqual(runner.verify_receipt(at_cut, REPO_ROOT, {"require_all_tranche2": True}), [])

        receipt["generatedAt"] = "2026-12-27T18:00:00"
        naive_ts = _resign_receipt(receipt)
        naive_problems = runner.verify_receipt(naive_ts, REPO_ROOT, {"require_all_tranche2": True})
        self.assertTrue(any("generatedAt" in p for p in naive_problems), naive_problems)

    def test_verify_cli_supports_expected_cut_at(self) -> None:
        receipt = self._build_valid_receipt()
        with tempfile.TemporaryDirectory() as tmp:
            receipt_path = Path(tmp) / "receipt.json"
            receipt_path.write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
            ok_rc = runner.main([
                "verify",
                "--receipt", str(receipt_path),
                "--expected-source-sha", VALID_SHA,
                "--expected-image-digest", VALID_DIGEST,
                "--expected-cut-at", VALID_CUT,
                "--require-all-tranche2",
            ])
            self.assertEqual(ok_rc, 0)
            bad_rc = runner.main([
                "verify",
                "--receipt", str(receipt_path),
                "--expected-cut-at", "2026-12-27T19:00:00Z",
                "--require-all-tranche2",
            ])
            self.assertEqual(bad_rc, 1)


if __name__ == "__main__":
    unittest.main()
