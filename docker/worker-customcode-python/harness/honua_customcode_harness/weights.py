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
import os
import re
from collections.abc import Callable
from http import HTTPStatus
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlparse
from urllib.request import Request, urlopen

DEFAULT_MODELS_DIR = Path("/work/models")
DEFAULT_BAKED_MODELS_DIR = Path("/opt/honua-models")
MAX_WEIGHTS_BYTES = 8 * 1024 * 1024 * 1024  # 8 GiB hard stream ceiling
CHUNK_SIZE = 1024 * 1024  # 1 MiB streaming chunks
_SHA256_RE = re.compile(r"\Asha256:([0-9a-f]{64})\Z")
_SAFE_SEGMENT_RE = re.compile(r"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\Z")


class WeightsFetchError(RuntimeError):
    """Raised when model weights cannot be fetched or fail SHA-256 verification."""


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(CHUNK_SIZE), b""):
            h.update(chunk)
    return "sha256:" + h.hexdigest()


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

    # Option 2: capability-authenticated broker download
    parsed = urlparse(base_url)
    if parsed.scheme != "https" and not (
        parsed.scheme == "http" and parsed.hostname in {"localhost", "127.0.0.1", "::1"}
    ):
        raise WeightsFetchError("Weights broker requires HTTPS (HTTP permitted only for loopback tests).")
    if not job_id or not attempt or not attempt.isdecimal() or int(attempt) <= 0:
        raise WeightsFetchError("Weights broker requires valid HONUA_JOB_ID and HONUA_JOB_ATTEMPT.")
    if not job_token:
        raise WeightsFetchError("Weights broker requires a redeemed job capability token.")

    url = (
        f"{base_url.rstrip('/')}/api/geoprocessing/jobs/"
        f"{quote(job_id, safe='')}/attempts/{attempt}/weights/{quote(artifact_id, safe='')}"
    )
    req = Request(url, method="GET", headers={"X-Api-Key": job_token})

    models_dir.mkdir(parents=True, exist_ok=True)
    dest = (models_dir / artifact_id).resolve()
    try:
        dest.relative_to(models_dir.resolve())
    except ValueError as exc:
        raise WeightsFetchError("Target weights path escaped models directory.") from exc
    tmp_dest = dest.with_suffix(dest.suffix + ".part")

    open_fn = opener or urlopen
    hasher = hashlib.sha256()
    total = 0
    try:
        with open_fn(req, timeout=180) as response:
            status = getattr(response, "status", HTTPStatus.OK)
            if status != HTTPStatus.OK:
                raise WeightsFetchError(f"Weights broker returned HTTP {status} for {artifact_id!r}.")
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
                    hasher.update(chunk)
                    out.write(chunk)
    except WeightsFetchError:
        tmp_dest.unlink(missing_ok=True)
        raise
    except (HTTPError, URLError, TimeoutError, OSError) as exc:
        tmp_dest.unlink(missing_ok=True)
        raise WeightsFetchError(f"Weights broker download failed for {artifact_id!r}: {exc}") from None

    actual = "sha256:" + hasher.hexdigest()
    if actual != expected_sha256:
        tmp_dest.unlink(missing_ok=True)
        raise WeightsFetchError(
            f"Weights digest mismatch for {artifact_id!r}: expected {expected_sha256}, got {actual}."
        )

    os.replace(tmp_dest, dest)
    return dest
