"""Capability-authenticated model weights staging with strict SHA-256 verification.

Model weights NEVER travel as pre-signed URLs in AWS Batch container overrides
(which are readable by any principal with ``batch:DescribeJobs``). Instead, after
the harness redeems its single-use job capability, it fetches the release-pinned
weights artifact from the authenticated Honua weights broker endpoint (or verifies
a baked-in checkpoint under ``/opt/honua-models``) and checks the exact SHA-256
digest before handing the local path to the pack via ``GpContext.inputs["model_weights"]``.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import time
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from http import HTTPStatus
from http.client import IncompleteRead
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlparse
from urllib.request import HTTPRedirectHandler, Request, build_opener

DEFAULT_MODELS_DIR = Path("/work/models")
DEFAULT_BAKED_MODELS_DIR = Path("/opt/honua-models")
MAX_WEIGHTS_BYTES = 8 * 1024 * 1024 * 1024  # 8 GiB hard stream ceiling
CHUNK_SIZE = 1024 * 1024  # 1 MiB streaming chunks
DEFAULT_RETRY_DELAYS: tuple[float, ...] = (0.25, 0.5, 1.0, 2.0, 4.0)
_RETRYABLE_STATUSES = frozenset({HTTPStatus.CONFLICT, HTTPStatus.SERVICE_UNAVAILABLE, HTTPStatus.TOO_MANY_REQUESTS})
_REDIRECT_STATUSES = frozenset({301, 302, 303, 307, 308})
_SHA256_RE = re.compile(r"\Asha256:([0-9a-f]{64})\Z")
_SAFE_SEGMENT_RE = re.compile(r"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\Z")
_CONTENT_RANGE_RE = re.compile(r"\Abytes (\d+)-(\d+)/(\d+|\*)\Z")


class WeightsFetchError(RuntimeError):
    """Raised when model weights cannot be fetched or fail SHA-256 verification."""


class _NoRedirect(HTTPRedirectHandler):
    """Refuse automatic 30x following so X-Api-Key is NEVER forwarded cross-origin."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: ANN001, D401
        return None


def _default_open(req: Request, timeout: float = 180):
    return build_opener(_NoRedirect()).open(req, timeout=timeout)


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(CHUNK_SIZE), b""):
            h.update(chunk)
    return "sha256:" + h.hexdigest()


def _validate_transfer_url(url: str, label: str) -> None:
    parsed = urlparse(url)
    if parsed.scheme != "https" and not (
        parsed.scheme == "http" and parsed.hostname in {"localhost", "127.0.0.1", "::1"}
    ):
        raise WeightsFetchError(f"{label} requires HTTPS (HTTP permitted only for loopback tests).")


def _expected_response_bytes(headers: object) -> int | None:
    if not headers or not hasattr(headers, "get"):
        return None
    raw = headers.get("Content-Length") or headers.get("content-length")
    if raw is None:
        return None
    try:
        value = int(str(raw).strip())
    except ValueError:
        return None
    return value if value >= 0 else None


def _parse_content_range(headers: object) -> tuple[int, int, int | None] | None:
    if not headers or not hasattr(headers, "get"):
        return None
    raw = headers.get("Content-Range") or headers.get("content-range")
    if raw is None:
        return None
    match = _CONTENT_RANGE_RE.fullmatch(str(raw).strip())
    if match is None:
        raise WeightsFetchError(f"Malformed Content-Range header: {raw!r}.")
    start = int(match.group(1))
    end = int(match.group(2))
    total = None if match.group(3) == "*" else int(match.group(3))
    if end < start or (total is not None and end >= total):
        raise WeightsFetchError(f"Invalid Content-Range header: {raw!r}.")
    return (start, end, total)


@dataclass(frozen=True)
class _BrokerFetchRequest:
    open_fn: Callable[..., object]
    url: str
    job_token: str
    tmp_dest: Path
    artifact_id: str
    retry_delays: Sequence[float]
    sleep_fn: Callable[[float], None]


@dataclass(frozen=True)
class _StreamTransferRequest:
    open_fn: Callable[..., object]
    url: str
    headers: dict[str, str]
    tmp_dest: Path
    artifact_id: str
    retry_delays: Sequence[float]
    sleep_fn: Callable[[float], None]
    refresh_url: Callable[[], str | None] | None = None


def _extract_redirect_location(headers: object, status: int) -> str:
    location = headers.get("Location") or headers.get("location") if headers and hasattr(headers, "get") else None
    if not location:
        raise WeightsFetchError(f"Weights broker returned HTTP {status} without a Location header.")
    _validate_transfer_url(location, "Pre-signed weights redirect")
    return location


def _read_broker_json_url(response: object, headers: object) -> str:
    expected_bytes = _expected_response_bytes(headers)
    raw_json = response.read(65536)
    if expected_bytes is not None and len(raw_json) < expected_bytes:
        raise IncompleteRead(raw_json, expected_bytes - len(raw_json))
    doc = json.loads(raw_json.decode("utf-8"))
    location = doc.get("url") if isinstance(doc, dict) else None
    if not isinstance(location, str) or not location:
        raise WeightsFetchError("Weights broker JSON response missing 'url'.")
    _validate_transfer_url(location, "Pre-signed weights URL")
    return location


def _copy_response_to_file(
    response: object,
    tmp_dest: Path,
    write_state: tuple[str, int, str],
) -> tuple[int, int]:
    mode, start_total, artifact_id = write_state
    received = 0
    total = start_total
    with tmp_dest.open(mode) as out:
        while True:
            chunk = response.read(CHUNK_SIZE)
            if not chunk:
                return received, total
            received += len(chunk)
            total += len(chunk)
            if total > MAX_WEIGHTS_BYTES:
                raise WeightsFetchError(
                    f"Weights artifact {artifact_id!r} exceeded maximum size of {MAX_WEIGHTS_BYTES} bytes."
                )
            out.write(chunk)


def _write_direct_broker_stream(response: object, headers: object, req: _BrokerFetchRequest) -> None:
    expected_bytes = _expected_response_bytes(headers)
    total, _ = _copy_response_to_file(response, req.tmp_dest, ("wb", 0, req.artifact_id))
    if expected_bytes is not None and total < expected_bytes:
        raise IncompleteRead(b"", expected_bytes - total)


def _fetch_broker_once(req: _BrokerFetchRequest) -> tuple[bool, str | None]:
    http_req = Request(req.url, method="GET", headers={"X-Api-Key": req.job_token})
    with req.open_fn(http_req, timeout=180) as response:
        status = getattr(response, "status", HTTPStatus.OK)
        headers = getattr(response, "headers", None) or {}
        if status in _REDIRECT_STATUSES:
            return True, _extract_redirect_location(headers, status)
        if status in _RETRYABLE_STATUSES:
            return False, None
        if status != HTTPStatus.OK:
            raise WeightsFetchError(f"Weights broker returned HTTP {status} for {req.artifact_id!r}.")
        content_type = str(headers.get("Content-Type", "")).lower()
        if "application/json" in content_type:
            return True, _read_broker_json_url(response, headers)
        _write_direct_broker_stream(response, headers, req)
        return True, None


def _fetch_broker_target(req: _BrokerFetchRequest) -> str | None:
    """Request the broker endpoint; returns a pre-signed URL or None if streamed directly."""
    max_attempts = len(req.retry_delays) + 1
    for attempt_idx in range(max_attempts):
        has_retry = attempt_idx + 1 < max_attempts
        try:
            done, location = _fetch_broker_once(req)
            if done:
                return location
            if not has_retry:
                raise WeightsFetchError(f"Weights broker download failed for {req.artifact_id!r}.")
        except HTTPError as exc:
            if exc.code in _REDIRECT_STATUSES:
                return _extract_redirect_location(exc.headers, exc.code)
            if exc.code not in _RETRYABLE_STATUSES or not has_retry:
                raise WeightsFetchError(
                    f"Weights broker download failed for {req.artifact_id!r}: HTTP {exc.code}"
                ) from None
        except (URLError, TimeoutError, OSError, IncompleteRead) as exc:
            if not has_retry:
                raise WeightsFetchError(
                    f"Weights broker download failed for {req.artifact_id!r}: {exc}"
                ) from None
        req.sleep_fn(req.retry_delays[attempt_idx])
    raise WeightsFetchError(f"Weights broker download failed for {req.artifact_id!r}.")


def _resolve_stream_mode(
    status_and_size: tuple[int, int],
    headers: object,
    artifact_id: str,
) -> tuple[str, int, int | None]:
    status, existing_size = status_and_size
    if status == HTTPStatus.PARTIAL_CONTENT and existing_size > 0:
        content_range = _parse_content_range(headers)
        complete_length = None
        if content_range is not None:
            range_start, _range_end, complete_length = content_range
            if range_start != existing_size:
                raise WeightsFetchError(
                    f"Weights download returned unexpected Content-Range start {range_start} (expected {existing_size}) for {artifact_id!r}."
                )
        return "ab", existing_size, complete_length
    if status == HTTPStatus.OK:
        return "wb", 0, None
    raise WeightsFetchError(f"Weights download returned HTTP {status} for {artifact_id!r}.")


def _is_retryable_download_status(status: int, has_refresh: bool) -> bool:
    return status in _RETRYABLE_STATUSES or (status == HTTPStatus.FORBIDDEN and has_refresh)


def _download_stream_once(
    req: _StreamTransferRequest,
    current_url: str,
    existing_size: int,
) -> bool:
    headers = dict(req.headers)
    if existing_size > 0:
        headers["Range"] = f"bytes={existing_size}-"
    http_req = Request(current_url, method="GET", headers=headers)
    with req.open_fn(http_req, timeout=180) as response:
        status = getattr(response, "status", HTTPStatus.OK)
        resp_headers = getattr(response, "headers", None) or {}
        if status in _REDIRECT_STATUSES:
            raise WeightsFetchError(
                f"Weights download refused unexpected HTTP {status} redirect for {req.artifact_id!r}."
            )
        if status not in (HTTPStatus.OK, HTTPStatus.PARTIAL_CONTENT) or (
            status == HTTPStatus.PARTIAL_CONTENT and existing_size == 0
        ):
            if _is_retryable_download_status(status, req.refresh_url is not None):
                return False
            raise WeightsFetchError(f"Weights download returned HTTP {status} for {req.artifact_id!r}.")
        mode, start_total, complete_length = _resolve_stream_mode((status, existing_size), resp_headers, req.artifact_id)
        received, total = _copy_response_to_file(response, req.tmp_dest, (mode, start_total, req.artifact_id))
        expected_bytes = _expected_response_bytes(resp_headers)
        if expected_bytes is not None and received < expected_bytes:
            raise IncompleteRead(b"", expected_bytes - received)
        if complete_length is not None and total < complete_length:
            raise IncompleteRead(b"", complete_length - total)
        return True


def _wait_and_refresh(req: _StreamTransferRequest, delay: float, current_url: str) -> tuple[bool, str]:
    req.sleep_fn(delay)
    if req.refresh_url is None:
        return False, current_url
    refreshed = req.refresh_url()
    if refreshed is None:
        return True, current_url
    return False, refreshed


def _stream_to_part_file(req: _StreamTransferRequest) -> None:
    """Download ``req.url`` into ``req.tmp_dest`` with bounded retry, URL refresh, and HTTP Range resume."""
    current_url = req.url
    max_attempts = len(req.retry_delays) + 1
    for attempt_idx in range(max_attempts):
        existing_size = req.tmp_dest.stat().st_size if req.tmp_dest.exists() else 0
        has_retry = attempt_idx + 1 < max_attempts
        try:
            if _download_stream_once(req, current_url, existing_size):
                return
            if not has_retry:
                raise WeightsFetchError(f"Weights download failed for {req.artifact_id!r}.")
        except WeightsFetchError:
            raise
        except HTTPError as exc:
            if not _handle_download_http_error(req, exc.code, (existing_size, has_retry)):
                raise WeightsFetchError(
                    f"Weights download returned HTTP {exc.code} for {req.artifact_id!r}."
                ) from None
        except (URLError, TimeoutError, OSError, IncompleteRead) as exc:
            if not has_retry:
                raise WeightsFetchError(f"Weights download failed for {req.artifact_id!r}: {exc}") from None
        completed, current_url = _wait_and_refresh(req, req.retry_delays[attempt_idx], current_url)
        if completed:
            return


def _handle_download_http_error(
    req: _StreamTransferRequest,
    status_code: int,
    retry_state: tuple[int, bool],
) -> bool:
    existing_size, has_retry = retry_state
    if _is_retryable_download_status(status_code, req.refresh_url is not None) and has_retry:
        return True
    if status_code == HTTPStatus.REQUESTED_RANGE_NOT_SATISFIABLE and existing_size > 0:
        req.tmp_dest.unlink(missing_ok=True)
        return has_retry
    return False


def stage_model_weights(
    *,
    base_url: str,
    job_token: str,
    job_id: str,
    attempt: str,
    artifact_id: str,
    expected_sha256: str,
    models_dir: Path = DEFAULT_MODELS_DIR,
    baked_dir: Path = DEFAULT_BAKED_MODELS_DIR,
    opener: Callable[..., object] | None = None,
    retry_delays: Sequence[float] = DEFAULT_RETRY_DELAYS,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> Path:
    """Stage and SHA-256 verify ``artifact_id`` into ``models_dir`` (or reuse verified baked file)."""
    if not _SAFE_SEGMENT_RE.fullmatch(artifact_id) or artifact_id in {".", ".."}:
        raise WeightsFetchError(f"Weights artifact name is malformed: {artifact_id!r}.")
    if not _SHA256_RE.fullmatch(expected_sha256):
        raise WeightsFetchError(f"Expected weights SHA-256 is malformed: {expected_sha256!r}.")

    # Option 1: baked-in-image weights (air-gapped / pre-baked release images)
    baked_candidate = (baked_dir / artifact_id).resolve()
    if baked_dir.is_dir():
        try:
            baked_candidate.relative_to(baked_dir.resolve())
        except ValueError as exc:
            raise WeightsFetchError("Baked weights path escaped models root.") from exc
        if baked_candidate.is_file():
            actual = _sha256_file(baked_candidate)
            if actual != expected_sha256:
                raise WeightsFetchError(
                    f"Baked weights digest mismatch for {artifact_id!r}: expected {expected_sha256}, got {actual}."
                )
            return baked_candidate

    # Option 2: capability-authenticated broker download (supports direct stream OR 60s S3 pre-signed redirect/JSON)
    _validate_transfer_url(base_url, "Weights broker")
    if not job_id or not attempt or not attempt.isdecimal() or int(attempt) <= 0:
        raise WeightsFetchError("Weights broker requires valid HONUA_JOB_ID and HONUA_JOB_ATTEMPT.")
    if not job_token:
        raise WeightsFetchError("Weights broker requires a redeemed job capability token.")

    url = (
        f"{base_url.rstrip('/')}/api/geoprocessing/jobs/"
        f"{quote(job_id, safe='')}/attempts/{attempt}/weights/{quote(artifact_id, safe='')}"
    )

    models_dir.mkdir(parents=True, exist_ok=True)
    dest = (models_dir / artifact_id).resolve()
    try:
        dest.relative_to(models_dir.resolve())
    except ValueError as exc:
        raise WeightsFetchError("Target weights path escaped models directory.") from exc
    tmp_dest = dest.with_suffix(dest.suffix + ".part")
    tmp_dest.unlink(missing_ok=True)

    open_fn = opener or _default_open
    broker_req = _BrokerFetchRequest(
        open_fn=open_fn,
        url=url,
        job_token=job_token,
        tmp_dest=tmp_dest,
        artifact_id=artifact_id,
        retry_delays=retry_delays,
        sleep_fn=sleep_fn,
    )

    def fetch_target() -> str | None:
        return _fetch_broker_target(broker_req)

    try:
        presigned_url = fetch_target()
        if presigned_url is not None:
            # Download from the short-lived pre-signed URL WITHOUT X-Api-Key, requesting a fresh URL on retry.
            _stream_to_part_file(_StreamTransferRequest(
                open_fn=open_fn,
                url=presigned_url,
                headers={},
                tmp_dest=tmp_dest,
                artifact_id=artifact_id,
                retry_delays=retry_delays,
                sleep_fn=sleep_fn,
                refresh_url=fetch_target,
            ))
    except WeightsFetchError:
        tmp_dest.unlink(missing_ok=True)
        raise

    actual = _sha256_file(tmp_dest)
    if actual != expected_sha256:
        tmp_dest.unlink(missing_ok=True)
        raise WeightsFetchError(
            f"Weights digest mismatch for {artifact_id!r}: expected {expected_sha256}, got {actual}."
        )

    os.replace(tmp_dest, dest)
    return dest
