"""Regression tests for pre-signed weights URL refresh and Range resume."""

from __future__ import annotations

import hashlib
import io
from http.client import IncompleteRead
from pathlib import Path
from typing import Any
from urllib.error import HTTPError

import pytest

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


def _run_stage(tmp_path: Path, payload: bytes, opener: Any) -> Path:
    return stage_model_weights(
        base_url="https://honua.example.test",
        job_token="t" * 64,
        job_id="job-1",
        attempt="1",
        artifact_id="model.ckpt",
        expected_sha256="sha256:" + hashlib.sha256(payload).hexdigest(),
        models_dir=tmp_path / "models",
        baked_dir=tmp_path / "baked",
        opener=opener,
        retry_delays=(0.0, 0.0, 0.0),
        sleep_fn=lambda _s: None,
    )


def _redirect_response(prefix: str, call_number: int) -> _FakeResponse:
    return _FakeResponse(
        b"",
        status=302,
        headers={"Location": f"https://s3.example.test/weights?sig={prefix}{call_number}"},
    )


class _InterruptingResponse(_FakeResponse):
    def __init__(self, first_chunk: bytes, exc: Exception) -> None:
        super().__init__(first_chunk, status=200)
        self._emitted = False
        self._exc = exc

    def read(self, size: int = -1) -> bytes:
        if not self._emitted:
            self._emitted = True
            return super().read(size)
        raise self._exc


def test_expired_presigned_url_requests_fresh_url_and_resumes(tmp_path: Path) -> None:
    payload = b"hello-world-weights"
    broker_calls = 0
    seen_ranges: list[str | None] = []
    step = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            assert req.get_header("X-api-key") == "t" * 64
            return _redirect_response("v", broker_calls)
        assert req.get_header("X-api-key") is None
        seen_ranges.append(req.get_header("Range"))
        step += 1
        if step == 1:
            return _InterruptingResponse(payload[:5], OSError("connection reset"))
        assert req.full_url.endswith(f"sig=v{step}") and req.get_header("Range") == "bytes=5-"
        if step == 2:
            raise HTTPError(req.full_url, 403, "RequestHasExpired", {}, io.BytesIO(b""))
        return _FakeResponse(payload[5:], status=206)

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 3
    assert seen_ranges == [None, "bytes=5-", "bytes=5-"]


def test_incomplete_read_requests_fresh_url_and_resumes(tmp_path: Path) -> None:
    payload = b"chunked-weights-payload"
    broker_calls = 0
    seen_ranges: list[str | None] = []
    step = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            return _redirect_response("i", broker_calls)
        seen_ranges.append(req.get_header("Range"))
        step += 1
        if step == 1:
            return _InterruptingResponse(payload[:7], IncompleteRead(b"", len(payload) - 7))
        assert req.full_url.endswith("sig=i2") and req.get_header("Range") == "bytes=7-"
        return _FakeResponse(payload[7:], status=206)

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2
    assert seen_ranges == [None, "bytes=7-"]


def test_premature_eof_with_content_length_refreshes_and_resumes(tmp_path: Path) -> None:
    payload = b"0123456789"
    broker_calls = 0
    seen_ranges: list[str | None] = []
    step = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            return _redirect_response("e", broker_calls)
        seen_ranges.append(req.get_header("Range"))
        step += 1
        if step == 1:
            return _FakeResponse(payload[:3], status=200, headers={"Content-Length": str(len(payload))})
        assert req.full_url.endswith("sig=e2") and req.get_header("Range") == "bytes=3-"
        return _FakeResponse(payload[3:], status=206, headers={"Content-Length": str(len(payload) - 3)})

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2
    assert seen_ranges == [None, "bytes=3-"]


def test_broker_direct_stream_premature_eof_retries(tmp_path: Path) -> None:
    payload = b"abcdefghij"
    broker_calls = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls
        broker_calls += 1
        body = payload[:4] if broker_calls == 1 else payload
        return _FakeResponse(body, status=200, headers={"Content-Length": str(len(payload))})

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2


def test_truncated_broker_json_retries(tmp_path: Path) -> None:
    payload = b"json-retry-weights"
    broker_calls = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            if broker_calls == 1:
                body = b'{"url": "https://s3.example.test/'
                length = len(body) + 20
            else:
                body = b'{"url": "https://s3.example.test/weights?sig=ok"}'
                length = len(body)
            headers = {"Content-Type": "application/json", "Content-Length": str(length)}
            return _FakeResponse(body, status=200, headers=headers)
        return _FakeResponse(payload, status=200, headers={"Content-Length": str(len(payload))})

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2


def test_truncated_encoded_response_retries_and_resumes(tmp_path: Path) -> None:
    payload = b"encoded-stream-bytes"
    broker_calls = 0
    step = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            return _redirect_response("g", broker_calls)
        step += 1
        if step == 1:
            headers = {"Content-Encoding": "gzip", "Content-Length": str(len(payload))}
            return _FakeResponse(payload[:5], status=200, headers=headers)
        assert req.get_header("Range") == "bytes=5-"
        headers = {"Content-Encoding": "gzip", "Content-Length": str(len(payload) - 5)}
        return _FakeResponse(payload[5:], status=206, headers=headers)

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2


def test_short_content_range_resumes_remaining_bytes(tmp_path: Path) -> None:
    payload = b"0123456789"
    broker_calls = 0
    seen_ranges: list[str | None] = []
    responses = [
        (payload[:3], 200, {"Content-Length": "10"}),
        (payload[3:6], 206, {"Content-Length": "3", "Content-Range": "bytes 3-5/10"}),
        (payload[6:], 206, {"Content-Length": "4", "Content-Range": "bytes 6-9/10"}),
    ]
    step = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, step
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            return _redirect_response("r", broker_calls)
        seen_ranges.append(req.get_header("Range"))
        body, status, headers = responses[step]
        step += 1
        return _FakeResponse(body, status=status, headers=headers)

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 3
    assert seen_ranges == [None, "bytes=3-", "bytes=6-"]


@pytest.mark.parametrize("status", [500, 502, 504])
def test_broker_http_error_retries_transient_server_statuses(tmp_path: Path, status: int) -> None:
    payload = b"retry-broker-http-error"
    broker_calls = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls
        broker_calls += 1
        if broker_calls == 1:
            raise HTTPError(req.full_url, status, "transient", {}, io.BytesIO(b""))
        return _FakeResponse(payload, status=200, headers={"Content-Length": str(len(payload))})

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2


@pytest.mark.parametrize("status", [500, 502, 504])
def test_broker_response_status_retries_transient_server_statuses(tmp_path: Path, status: int) -> None:
    payload = b"retry-broker-response-status"
    broker_calls = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls
        broker_calls += 1
        if broker_calls == 1:
            return _FakeResponse(b"", status=status)
        return _FakeResponse(payload, status=200, headers={"Content-Length": str(len(payload))})

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2


@pytest.mark.parametrize("status", [500, 502, 504])
def test_presigned_download_retries_transient_server_statuses(tmp_path: Path, status: int) -> None:
    payload = b"retry-presigned-download"
    broker_calls = 0
    download_calls = 0

    def opener(req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal broker_calls, download_calls
        if "/api/geoprocessing/jobs/" in req.full_url:
            broker_calls += 1
            return _redirect_response("t", broker_calls)
        download_calls += 1
        if download_calls == 1:
            raise HTTPError(req.full_url, status, "transient", {}, io.BytesIO(b""))
        return _FakeResponse(payload, status=200, headers={"Content-Length": str(len(payload))})

    dest = _run_stage(tmp_path, payload, opener)
    assert dest.read_bytes() == payload
    assert broker_calls == 2
    assert download_calls == 2
