"""Credential-free production artifact transport through the job-scoped broker."""

from __future__ import annotations

import os
import stat
import time
from dataclasses import dataclass
from pathlib import Path
from typing import BinaryIO
from urllib.error import HTTPError, URLError
from urllib.parse import urlparse
from urllib.request import HTTPRedirectHandler, Request, build_opener

from .context import Artifact, validate_artifact_path, validate_transport_artifact_name
from .events import EVENTS_FILE_NAME

_MAX_BROKER_ARTIFACT_BYTES = 64 * 1024 * 1024


def _open_regular_nofollow(path: Path, expected_size: int) -> tuple[BinaryIO, int]:
    flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_CLOEXEC", 0)
    try:
        fd = os.open(path, flags)
    except OSError as exc:
        raise ValueError(f"Artifact path cannot be opened safely: {exc}") from None
    try:
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode):
            raise ValueError("Artifact path must be a regular file.")
        if st.st_size > _MAX_BROKER_ARTIFACT_BYTES or st.st_size != expected_size:
            raise ValueError("Artifact size exceeds the broker limit or changed after registration.")
        return os.fdopen(fd, "rb"), st.st_size
    except Exception:
        os.close(fd)
        raise


@dataclass(frozen=True)
class UploadResult:
    name: str
    uri: str
    size_bytes: int


class ArtifactUploader:
    """Uploads artifacts to ``s3://bucket/prefix/<name>``.

    ``s3_put`` is an injectable callable ``(bucket, key, path) -> None``. The
    callback is required; production uses BrokerArtifactUploader.
    """

    def __init__(self, output_prefix: str, *, s3_put=None) -> None:
        parsed = urlparse(output_prefix)
        if parsed.scheme != "s3" or not parsed.netloc:
            raise ValueError(f"output_prefix must be s3://bucket/prefix, got {output_prefix!r}.")
        self._bucket = parsed.netloc
        self._prefix = parsed.path.lstrip("/")
        if s3_put is None:
            raise ValueError("Legacy S3 transport requires an explicit callback; production uses the job artifact broker.")
        self._s3_put = s3_put

    def _key_for(self, name: str) -> str:
        if self._prefix:
            return f"{self._prefix.rstrip('/')}/{name}"
        return name

    def upload(self, artifacts) -> list[UploadResult]:
        results: list[UploadResult] = []
        for artifact in artifacts:
            assert isinstance(artifact, Artifact)
            key = self._key_for(artifact.name)
            self._s3_put(self._bucket, key, str(artifact.path))
            results.append(
                UploadResult(
                    name=artifact.name,
                    uri=f"s3://{self._bucket}/{key}",
                    size_bytes=artifact.size_bytes,
                )
            )
        return results


class BrokerArtifactUploader:
    """Uploads only through the server's job/attempt-bound artifact capability."""

    def __init__(self, base_url: str, token: str, job_id: str, attempt: str) -> None:
        import re
        parsed = urlparse(base_url)
        if parsed.scheme != "https" and not (parsed.scheme == "http" and parsed.hostname in {"localhost", "127.0.0.1", "::1"}):
            raise ValueError("Artifact broker requires HTTPS (HTTP is permitted only for loopback tests).")
        if not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", job_id or "") or not attempt.isdecimal() or int(attempt) <= 0:
            raise ValueError("Artifact broker requires server-assigned HONUA_JOB_ID and HONUA_JOB_ATTEMPT.")
        self._base = base_url.rstrip("/") + "/api/geoprocessing/jobs/" + job_id + "/custom-artifacts/"
        self._token = token
        self._attempt = attempt
        self._workdir: Path | None = None
        self._events_path: Path | None = None

    def restrict_to_workdir(
        self,
        workdir: str | os.PathLike[str],
        events_path: str | os.PathLike[str] | None = None,
    ) -> "BrokerArtifactUploader":
        self._workdir = Path(workdir)
        self._events_path = Path(events_path) if events_path is not None else None
        return self

    def _validate_target(self, artifact: Artifact) -> Path:
        validate_transport_artifact_name(artifact.name)
        if artifact.name.casefold() == EVENTS_FILE_NAME.casefold():
            if artifact.path.is_symlink():
                raise ValueError("Event journal artifact cannot be a symbolic link.")
            resolved = artifact.path.resolve(strict=True)
            if self._events_path is not None:
                if resolved != self._events_path.resolve(strict=True):
                    raise ValueError("Reserved event journal name may only upload the harness journal.")
            elif self._workdir is not None:
                raise ValueError("Reserved event journal name is not permitted for user artifacts.")
            return resolved
        resolved, _ = validate_artifact_path(artifact.path, self._workdir)
        return resolved

    def _put_artifact(self, opener, artifact: Artifact, target_path: Path) -> UploadResult:
        uri = self._base + artifact.name + "?attempt=" + self._attempt
        deadline = time.monotonic() + 120
        while True:
            try:
                stream, actual_size = _open_regular_nofollow(target_path, artifact.size_bytes)
                with stream:
                    request = Request(uri, data=stream, method="PUT", headers={
                        "X-Api-Key": self._token,
                        "Content-Type": "application/octet-stream",
                        "Content-Length": str(actual_size),
                    })
                    with opener.open(request, timeout=30) as response:
                        if response.status not in (200, 201, 204):
                            raise RuntimeError("Artifact broker refused upload.")
                return UploadResult(artifact.name, uri, actual_size)
            except HTTPError as exc:
                exc.close()
                if exc.code not in {401, 403, 409, 429, 500, 502, 503, 504} or time.monotonic() >= deadline:
                    raise RuntimeError(f"Artifact broker refused upload (HTTP {exc.code}).") from None
                time.sleep(2)
            except (URLError, TimeoutError, ConnectionError):
                if time.monotonic() >= deadline:
                    raise RuntimeError("Artifact broker upload did not complete before its retry deadline.") from None
                time.sleep(2)

    def upload(self, artifacts) -> list[UploadResult]:
        class NoRedirect(HTTPRedirectHandler):
            def redirect_request(self, req, fp, code, msg, headers, newurl):
                return None

        opener = build_opener(NoRedirect())
        return [self._put_artifact(opener, artifact, self._validate_target(artifact)) for artifact in artifacts]
