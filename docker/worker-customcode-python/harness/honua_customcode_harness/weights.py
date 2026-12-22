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


def _fetch_broker_target(
    *,
    open_fn: Callable[..., object],
    url: str,
    job_token: str,
    tmp_dest: Path,
    artifact_id: str,
    retry_delays: Sequence[float],
    sleep_fn: Callable[[float], None],
) -> str | None:
    """Request the broker endpoint; returns a pre-signed URL or None if streamed directly."""
    max_attempts = len(retry_delays) + 1
    for attempt_idx in range(max_attempts):
        req = Request(url, method="GET", headers={"X-Api-Key": job_token})
        try:
            with open_fn(req, timeout=180) as response:
                status = getattr(response, "status", HTTPStatus.OK)
                resp_headers = getattr(response, "headers", None) or {}
                if status in _REDIRECT_STATUSES:
                    location = resp_headers.get("Location") or resp_headers.get("location")
                    if not location:
                        raise WeightsFetchError(
                            f"Weights broker returned HTTP {status} without a Location header."
                        )
                    _validate_transfer_url(location, "Pre-signed weights redirect")
                    return location

                if status in _RETRYABLE_STATUSES and attempt_idx + 1 < max_attempts:
                    sleep_fn(retry_delays[attempt_idx])
                    continue

                if status != HTTPStatus.OK:
                    raise WeightsFetchError(
                        f"Weights broker returned HTTP {status} for {artifact_id!r}."
                    )

                content_type = str(resp_headers.get("Content-Type", "")).lower()
                if "application/json" in content_type:
                    expected_bytes = _expected_response_bytes(resp_headers)
                    raw_json = response.read(65536)
                    if expected_bytes is not None and len(raw_json) < expected_bytes:
                        raise IncompleteRead(raw_json, expected_bytes - len(raw_json))
                    doc = json.loads(raw_json.decode("utf-8"))
                    location = doc.get("url") if isinstance(doc, dict) else None
                    if not isinstance(location, str) or not location:
                        raise WeightsFetchError("Weights broker JSON response missing 'url'.")
                    _validate_transfer_url(location, "Pre-signed weights URL")
                    return location

                expected_bytes = _expected_response_bytes(resp_headers)
                total = 0
                with tmp_dest.open("wb") as out:
                    while True:
                        chunk = response.read(CHUNK_SIZE)
                        if not chunk:
                            break
                        total += len(chunk)
                        if total > MAX_WEIGHTS_BYTES:
                            raise WeightsFetchError(
                                f"Weights artifact {artifact_id!r} exceeded maximum size of {MAX_WEIGHTS_BYTES} bytes."
                            )
                        out.write(chunk)
                if expected_bytes is not None and total < expected_bytes:
                    raise IncompleteRead(b"", expected_bytes - total)
                return None
        except HTTPError as exc:
            if exc.code in _REDIRECT_STATUSES:
                location = exc.headers.get("Location") if exc.headers else None
                if not location:
                    raise WeightsFetchError(
                        f"Weights broker returned HTTP {exc.code} without a Location header."
                    ) from None
                _validate_transfer_url(location, "Pre-signed weights redirect")
                return location
            if exc.code in _RETRYABLE_STATUSES and attempt_idx + 1 < max_attempts:
                sleep_fn(retry_delays[attempt_idx])
                continue
            raise WeightsFetchError(
                f"Weights broker download failed for {artifact_id!r}: HTTP {exc.code}"
            ) from None
        except (URLError, TimeoutError, OSError, IncompleteRead) as exc:
            if attempt_idx + 1 < max_attempts:
                sleep_fn(retry_delays[attempt_idx])
                continue
            raise WeightsFetchError(
                f"Weights broker download failed for {artifact_id!r}: {exc}"
            ) from None
    raise WeightsFetchError(f"Weights broker download failed for {artifact_id!r}.")


def _stream_to_part_file(
    *,
    open_fn: Callable[..., object],
    url: str,
    headers: dict[str, str],
    tmp_dest: Path,
    artifact_id: str,
    retry_delays: Sequence[float],
    sleep_fn: Callable[[float], None],
    refresh_url: Callable[[], str | None] | None = None,
) -> None:
    """Download ``url`` into ``tmp_dest`` with bounded retry, URL refresh, and HTTP Range resume."""
    current_url = url
    max_attempts = len(retry_delays) + 1
    for attempt_idx in range(max_attempts):
        existing_size = tmp_dest.stat().st_size if tmp_dest.exists() else 0
        req_headers = dict(headers)
        if existing_size > 0:
            req_headers["Range"] = f"bytes={existing_size}-"
        req = Request(current_url, method="GET", headers=req_headers)
        try:
            with open_fn(req, timeout=180) as response:
                status = getattr(response, "status", HTTPStatus.OK)
                resp_headers = getattr(response, "headers", None) or {}
                if status in _REDIRECT_STATUSES:
                    raise WeightsFetchError(
                        f"Weights download refused unexpected HTTP {status} redirect for {artifact_id!r}."
                    )
                complete_length: int | None = None
                if status == HTTPStatus.PARTIAL_CONTENT and existing_size > 0:
                    content_range = _parse_content_range(resp_headers)
                    if content_range is not None:
                        range_start, _range_end, complete_length = content_range
                        if range_start != existing_size:
                            raise WeightsFetchError(
                                f"Weights download returned unexpected Content-Range start {range_start} (expected {existing_size}) for {artifact_id!r}."
                            )
                    mode = "ab"
                    total = existing_size
                elif status == HTTPStatus.OK:
                    mode = "wb"
                    total = 0
                elif (status in _RETRYABLE_STATUSES or (status == HTTPStatus.FORBIDDEN and refresh_url is not None)) and attempt_idx + 1 < max_attempts:
                    sleep_fn(retry_delays[attempt_idx])
                    if refresh_url is not None:
                        refreshed = refresh_url()
                        if refreshed is None:
                            return
                        current_url = refreshed
                    continue
                else:
                    raise WeightsFetchError(
                        f"Weights download returned HTTP {status} for {artifact_id!r}."
                    )
                expected_bytes = _expected_response_bytes(resp_headers)
                received = 0
                with tmp_dest.open(mode) as out:
                    while True:
                        chunk = response.read(CHUNK_SIZE)
                        if not chunk:
                            break
                        received += len(chunk)
                        total += len(chunk)
                        if total > MAX_WEIGHTS_BYTES:
                            raise WeightsFetchError(
                                f"Weights artifact {artifact_id!r} exceeded maximum size of {MAX_WEIGHTS_BYTES} bytes."
                            )
                        out.write(chunk)
                if expected_bytes is not None and received < expected_bytes:
                    raise IncompleteRead(b"", expected_bytes - received)
                if complete_length is not None and total < complete_length:
                    raise IncompleteRead(b"", complete_length - total)
                return
        except WeightsFetchError:
            raise
        except HTTPError as exc:
            if (exc.code in _RETRYABLE_STATUSES or (exc.code == HTTPStatus.FORBIDDEN and refresh_url is not None)) and attempt_idx + 1 < max_attempts:
                sleep_fn(retry_delays[attempt_idx])
                if refresh_url is not None:
                    refreshed = refresh_url()
                    if refreshed is None:
                        return
                    current_url = refreshed
                continue
            if exc.code == HTTPStatus.REQUESTED_RANGE_NOT_SATISFIABLE and existing_size > 0:
                tmp_dest.unlink(missing_ok=True)
                if attempt_idx + 1 < max_attempts:
                    sleep_fn(retry_delays[attempt_idx])
                    if refresh_url is not None:
                        refreshed = refresh_url()
                        if refreshed is None:
                            return
                        current_url = refreshed
                    continue
            raise WeightsFetchError(
                f"Weights download returned HTTP {exc.code} for {artifact_id!r}."
            ) from None
        except (URLError, TimeoutError, OSError, IncompleteRead) as exc:
            if attempt_idx + 1 < max_attempts:
                sleep_fn(retry_delays[attempt_idx])
                if refresh_url is not None:
                    refreshed = refresh_url()
                    if refreshed is None:
                        return
                    current_url = refreshed
                continue
            raise WeightsFetchError(
                f"Weights download failed for {artifact_id!r}: {exc}"
            ) from None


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

    def fetch_target() -> str | None:
        return _fetch_broker_target(
            open_fn=open_fn,
            url=url,
            job_token=job_token,
            tmp_dest=tmp_dest,
            artifact_id=artifact_id,
            retry_delays=retry_delays,
            sleep_fn=sleep_fn,
        )

    try:
        presigned_url = fetch_target()
        if presigned_url is not None:
            # Download from the short-lived pre-signed URL WITHOUT X-Api-Key, requesting a fresh URL on retry.
            _stream_to_part_file(
                open_fn=open_fn,
                url=presigned_url,
                headers={},
                tmp_dest=tmp_dest,
                artifact_id=artifact_id,
                retry_delays=retry_delays,
                sleep_fn=sleep_fn,
                refresh_url=fetch_target,
            )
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
