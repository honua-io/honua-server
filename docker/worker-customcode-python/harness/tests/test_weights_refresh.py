"""Regression tests for pre-signed weights URL refresh and Range resume."""

from __future__ import annotations

import hashlib
import io
from http.client import IncompleteRead
from pathlib import Path
from typing import Any
from urllib.error import HTTPError

from honua_customcode_harness.weights import stage_model_weights


class _FakeResponse:
    def __init__(self, payload: bytes, status: int = 200, headers: dict[str, str] | None = None) -> None:
        self._buf = io.BytesIO(payload)
        self.status = status
        self.headers = headers or {}

    def read(self, size: int = -1) -> bytes:
        return self._buf.read(size)

    def __enter__(self) -> "_FakeResponse":
        return self

    def __exit__(self, *_args: Any) -> None:
        return None


def test_expired_presigned_url_requests_fresh_url_and_resumes(tmp_path: Path) -> None:
    payload = b"hello-world-weights"
    expected_sha = "sha256:" + hashlib.sha256(payload).hexdigest()
    broker_calls = 0
    seen_ranges: list[str | None] = []
    seen_urls: list[str] = []

    class _InterruptingResponse(_FakeResponse):
        def __init__(self, first_chunk: bytes) -> None:
            super().__init__(first_chunk, status=200)
            self._emitted = False

        def read(self, size: int = -1) -> bytes:
            if not self._emitted:
                self._emitted = True
                return super().read(size)
            raise OSError("connection reset")

    step = 0

    def opener_with_drop(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        url = req.full_url
        seen_urls.append(url)
        if "/api/geoprocessing/jobs/" in url:
            broker_calls += 1
            assert req.get_header("X-api-key") == "t" * 64
            return _FakeResponse(
                b"",
                status=302,
                headers={"Location": f"https://s3.example.test/weights?sig=v{broker_calls}"},
            )
        assert req.get_header("X-api-key") is None
        rng = req.get_header("Range")
        seen_ranges.append(rng)
        step += 1
        if step == 1:
            return _InterruptingResponse(payload[:5])
        if step == 2:
            assert url.endswith("sig=v2")
            assert rng == "bytes=5-"
            raise HTTPError(url, 403, "RequestHasExpired", {}, io.BytesIO(b""))
        assert url.endswith("sig=v3")
        assert rng == "bytes=5-"
        return _FakeResponse(payload[5:], status=206)

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-1",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256=expected_sha,
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener_with_drop,
        retry_delays=(0.0, 0.0, 0.0),
        sleep_fn=lambda _s: None,
    )

    assert dest.read_bytes() == payload
    assert broker_calls == 3
    assert seen_ranges == [None, "bytes=5-", "bytes=5-"]


def test_incomplete_read_requests_fresh_url_and_resumes(tmp_path: Path) -> None:
    payload = b"chunked-weights-payload"
    expected_sha = "sha256:" + hashlib.sha256(payload).hexdigest()
    broker_calls = 0
    seen_ranges: list[str | None] = []

    class _IncompleteResponse(_FakeResponse):
        def __init__(self, first_chunk: bytes) -> None:
            super().__init__(first_chunk, status=200)
            self._emitted = False

        def read(self, size: int = -1) -> bytes:
            if not self._emitted:
                self._emitted = True
                return super().read(size)
            raise IncompleteRead(b"", len(payload) - 7)

    step = 0

    def opener_with_incomplete(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        url = req.full_url
        if "/api/geoprocessing/jobs/" in url:
            broker_calls += 1
            return _FakeResponse(
                b"",
                status=302,
                headers={"Location": f"https://s3.example.test/weights?sig=i{broker_calls}"},
            )
        seen_ranges.append(req.get_header("Range"))
        step += 1
        if step == 1:
            return _IncompleteResponse(payload[:7])
        assert url.endswith("sig=i2")
        assert req.get_header("Range") == "bytes=7-"
        return _FakeResponse(payload[7:], status=206)

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-2",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256=expected_sha,
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener_with_incomplete,
        retry_delays=(0.0, 0.0),
        sleep_fn=lambda _s: None,
    )

    assert dest.read_bytes() == payload
    assert broker_calls == 2
    assert seen_ranges == [None, "bytes=7-"]


def test_premature_eof_with_content_length_refreshes_and_resumes(tmp_path: Path) -> None:
    payload = b"0123456789"
    expected_sha = "sha256:" + hashlib.sha256(payload).hexdigest()
    broker_calls = 0
    seen_ranges: list[str | None] = []
    step = 0

    def opener_with_short_read(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        url = req.full_url
        if "/api/geoprocessing/jobs/" in url:
            broker_calls += 1
            return _FakeResponse(
                b"",
                status=302,
                headers={"Location": f"https://s3.example.test/weights?sig=e{broker_calls}"},
            )
        seen_ranges.append(req.get_header("Range"))
        step += 1
        if step == 1:
            return _FakeResponse(payload[:3], status=200, headers={"Content-Length": str(len(payload))})
        assert url.endswith("sig=e2")
        assert req.get_header("Range") == "bytes=3-"
        return _FakeResponse(payload[3:], status=206, headers={"Content-Length": str(len(payload) - 3)})

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-3",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256=expected_sha,
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener_with_short_read,
        retry_delays=(0.0, 0.0),
        sleep_fn=lambda _s: None,
    )

    assert dest.read_bytes() == payload
    assert broker_calls == 2
    assert seen_ranges == [None, "bytes=3-"]


def test_broker_direct_stream_premature_eof_retries(tmp_path: Path) -> None:
    payload = b"abcdefghij"
    expected_sha = "sha256:" + hashlib.sha256(payload).hexdigest()
    broker_calls = 0

    def opener_with_short_broker_stream(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls
        broker_calls += 1
        if broker_calls == 1:
            return _FakeResponse(payload[:4], status=200, headers={"Content-Length": str(len(payload))})
        return _FakeResponse(payload, status=200, headers={"Content-Length": str(len(payload))})

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-4",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256=expected_sha,
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener_with_short_broker_stream,
        retry_delays=(0.0, 0.0),
        sleep_fn=lambda _s: None,
    )

    assert dest.read_bytes() == payload
    assert broker_calls == 2


def test_truncated_broker_json_retries(tmp_path: Path) -> None:
    payload = b"json-retry-weights"
    expected_sha = "sha256:" + hashlib.sha256(payload).hexdigest()
    broker_calls = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            if broker_calls == 1:
                body = b'{"url": "https://s3.example.test/'
                return _FakeResponse(
                    body,
                    status=200,
                    headers={"Content-Type": "application/json", "Content-Length": str(len(body) + 20)},
                )
            body = b'{"url": "https://s3.example.test/weights?sig=ok"}'
            return _FakeResponse(
                body,
                status=200,
                headers={"Content-Type": "application/json", "Content-Length": str(len(body))},
            )
        return _FakeResponse(payload, status=200, headers={"Content-Length": str(len(payload))})

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-5",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256=expected_sha,
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener,
        retry_delays=(0.0, 0.0),
        sleep_fn=lambda _s: None,
    )

    assert dest.read_bytes() == payload
    assert broker_calls == 2


def test_truncated_encoded_response_retries_and_resumes(tmp_path: Path) -> None:
    payload = b"encoded-stream-bytes"
    expected_sha = "sha256:" + hashlib.sha256(payload).hexdigest()
    broker_calls = 0
    step = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            return _FakeResponse(
                b"",
                status=302,
                headers={"Location": f"https://s3.example.test/weights?sig=g{broker_calls}"},
            )
        step += 1
        if step == 1:
            return _FakeResponse(
                payload[:5],
                status=200,
                headers={"Content-Encoding": "gzip", "Content-Length": str(len(payload))},
            )
        assert req.get_header("Range") == "bytes=5-"
        return _FakeResponse(
            payload[5:],
            status=206,
            headers={"Content-Encoding": "gzip", "Content-Length": str(len(payload) - 5)},
        )

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-6",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256=expected_sha,
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener,
        retry_delays=(0.0, 0.0),
        sleep_fn=lambda _s: None,
    )

    assert dest.read_bytes() == payload
    assert broker_calls == 2


def test_short_content_range_resumes_remaining_bytes(tmp_path: Path) -> None:
    payload = b"0123456789"
    expected_sha = "sha256:" + hashlib.sha256(payload).hexdigest()
    broker_calls = 0
    seen_ranges: list[str | None] = []
    step = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            return _FakeResponse(
                b"",
                status=302,
                headers={"Location": f"https://s3.example.test/weights?sig=r{broker_calls}"},
            )
        seen_ranges.append(req.get_header("Range"))
        step += 1
        if step == 1:
            return _FakeResponse(payload[:3], status=200, headers={"Content-Length": "10"})
        if step == 2:
            return _FakeResponse(
                payload[3:6],
                status=206,
                headers={"Content-Length": "3", "Content-Range": "bytes 3-5/10"},
            )
        return _FakeResponse(
            payload[6:],
            status=206,
            headers={"Content-Length": "4", "Content-Range": "bytes 6-9/10"},
        )

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-7",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256=expected_sha,
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener,
        retry_delays=(0.0, 0.0, 0.0),
        sleep_fn=lambda _s: None,
    )

    assert dest.read_bytes() == payload
    assert broker_calls == 3
    assert seen_ranges == [None, "bytes=3-", "bytes=6-"]
