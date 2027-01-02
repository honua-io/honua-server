"""Regression tests for retry/backoff handling in scripts/soak/publish_receipt.py."""
from __future__ import annotations

import email.message
import io
import json
import sys
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "scripts/soak"))
import publish_receipt


class _FakeResponse:
    def __init__(self, payload: dict) -> None:
        self._body = json.dumps(payload).encode("utf-8")

    def read(self) -> bytes:
        return self._body

    def __enter__(self) -> _FakeResponse:
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        return None


def _http_error(code: int, headers: dict[str, str] | None = None) -> urllib.error.HTTPError:
    msg = email.message.Message()
    for key, value in (headers or {}).items():
        msg[key] = value
    return urllib.error.HTTPError(
        url="https://api.github.com/repos/honua-io/honua-server/git/blobs",
        code=code,
        msg="err",
        hdrs=msg,
        fp=io.BytesIO(b"{}"),
    )


class PublishReceiptRetryTests(unittest.TestCase):
    def test_retries_transient_503_with_exponential_backoff(self) -> None:
        sleeps: list[float] = []
        outcomes = [_http_error(503), _http_error(502), _FakeResponse({"sha": "abc"})]
        with (
            patch.object(publish_receipt.urllib.request, "urlopen", side_effect=outcomes) as urlopen,
            patch.object(publish_receipt.time, "sleep", side_effect=sleeps.append),
        ):
            result = publish_receipt.request("POST", "https://api.github.com/x", "tok", {"a": 1})

        self.assertEqual({"sha": "abc"}, result)
        self.assertEqual(3, urlopen.call_count)
        self.assertEqual([1.0, 2.0], sleeps)

    def test_retries_429_and_honors_retry_after_header(self) -> None:
        sleeps: list[float] = []
        outcomes = [_http_error(429, {"Retry-After": "3"}), _FakeResponse({"ok": True})]
        with (
            patch.object(publish_receipt.urllib.request, "urlopen", side_effect=outcomes) as urlopen,
            patch.object(publish_receipt.time, "sleep", side_effect=sleeps.append),
        ):
            result = publish_receipt.request("GET", "https://api.github.com/x", "tok")

        self.assertEqual({"ok": True}, result)
        self.assertEqual(2, urlopen.call_count)
        self.assertEqual([3.0], sleeps)

    def test_retries_url_error_then_succeeds(self) -> None:
        sleeps: list[float] = []
        outcomes = [urllib.error.URLError("connection reset"), _FakeResponse({"ok": True})]
        with (
            patch.object(publish_receipt.urllib.request, "urlopen", side_effect=outcomes) as urlopen,
            patch.object(publish_receipt.time, "sleep", side_effect=sleeps.append),
        ):
            result = publish_receipt.request("GET", "https://api.github.com/x", "tok")

        self.assertEqual({"ok": True}, result)
        self.assertEqual(2, urlopen.call_count)
        self.assertEqual([1.0], sleeps)

    def test_does_not_retry_non_retryable_4xx(self) -> None:
        for code in (403, 404):
            with self.subTest(code=code):
                sleeps: list[float] = []
                with (
                    patch.object(publish_receipt.urllib.request, "urlopen", side_effect=_http_error(code)) as urlopen,
                    patch.object(publish_receipt.time, "sleep", side_effect=sleeps.append),
                ):
                    with self.assertRaises(urllib.error.HTTPError) as ctx:
                        publish_receipt.request("GET", "https://api.github.com/x", "tok")
                self.assertEqual(code, ctx.exception.code)
                self.assertEqual(1, urlopen.call_count)
                self.assertEqual([], sleeps)


if __name__ == "__main__":
    unittest.main()
