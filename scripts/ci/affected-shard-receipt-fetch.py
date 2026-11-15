#!/usr/bin/env python3
"""Fetch one affected-shard receipt archive and extract it flat.

The artifact route redirects to a signed URL on another host. The bearer
token stays on the original authority and is not forwarded with that URL.
"""

from __future__ import annotations

import io
import json
import shutil
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from typing import Any

MAX_ARCHIVE_BYTES = 80 * 1024 * 1024
MAX_EXTRACTED_BYTES = 256 * 1024 * 1024
_JSON_BYTES = 8 * 1024 * 1024


class ReceiptSelectionError(Exception):
    """The receipt set cannot be downloaded without guessing."""


def _reject_bad_archive(body: bytes, label: str) -> None:
    if not isinstance(body, (bytes, bytearray)) or len(body) == 0:
        raise ReceiptSelectionError(f"{label} archive is empty")
    if len(body) > MAX_ARCHIVE_BYTES:
        raise ReceiptSelectionError(f"{label} archive exceeds its size budget")
    if not zipfile.is_zipfile(io.BytesIO(body)):
        raise ReceiptSelectionError(f"{label} archive is not a zip")


def _member_name(filename: str) -> str:
    parts = [part for part in filename.replace("\\", "/").split("/") if part not in ("", ".")]
    if not parts or any(part == ".." for part in parts):
        raise ReceiptSelectionError(f"unsafe archive member {filename}")
    return parts[-1]


def _write_member(archive: zipfile.ZipFile, info: zipfile.ZipInfo, target: Path) -> int:
    written = 0
    with archive.open(info) as source, target.open("wb") as sink:
        while True:
            chunk = source.read(1024 * 1024)
            if not chunk:
                return written
            written += len(chunk)
            if written > MAX_EXTRACTED_BYTES:
                raise ReceiptSelectionError(f"{target.parent.name} exceeds its extracted size budget")
            sink.write(chunk)


def _extract_members(body: bytes, staging: Path) -> None:
    names: set[str] = set()
    extracted = 0
    with zipfile.ZipFile(io.BytesIO(body)) as archive:
        for info in archive.infolist():
            if info.is_dir():
                continue
            name = _member_name(info.filename)
            if name in names:
                raise ReceiptSelectionError(f"receipt file collision on {name}")
            target = staging / name
            if target.parent != staging:
                raise ReceiptSelectionError("receipt extraction escaped the output directory")
            extracted += _write_member(archive, info, target)
            if extracted > MAX_EXTRACTED_BYTES:
                raise ReceiptSelectionError(f"{staging.name} exceeds its extracted size budget")
            names.add(name)
    if not names:
        raise ReceiptSelectionError(f"{staging.name} archive contains no files")


def extract_receipt(body: bytes, destination: Path) -> None:
    """Extract one receipt zip into ``destination``, flat, rejecting unsafe members."""
    _reject_bad_archive(body, destination.name)
    staging = destination.with_name(destination.name + ".partial")
    if staging.exists():
        shutil.rmtree(staging)
    staging.mkdir(parents=True)
    try:
        _extract_members(body, staging)
        if destination.exists():
            raise ReceiptSelectionError(f"{destination.name} already exists")
        staging.rename(destination)
    except Exception:
        shutil.rmtree(staging, ignore_errors=True)
        raise


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """Leave redirects to the caller so a signed URL does not receive the token."""

    def redirect_request(self, *_args):
        return None


def _opener() -> urllib.request.OpenerDirector:
    return urllib.request.build_opener(_NoRedirect)


def _request_without_foreign_token(request: urllib.request.Request, location: str) -> urllib.request.Request:
    """Follow one redirect, keeping the bearer token only on the same authority."""
    target = urllib.parse.urljoin(request.full_url, location)
    headers = {
        "Accept": request.get_header("Accept") or "application/vnd.github+json",
        "User-Agent": "honua-affected-shard-receipts",
        "X-GitHub-Api-Version": "2022-11-28",
    }
    origin = urllib.parse.urlsplit(request.full_url).netloc
    landed = urllib.parse.urlsplit(target).netloc
    if origin == landed:
        authorization = request.get_header("Authorization")
        if authorization:
            headers["Authorization"] = authorization
    return urllib.request.Request(target, headers=headers)


def _open_github(request: urllib.request.Request):
    """Open a GitHub URL, dropping Authorization when the authority changes.

    The artifact zip route answers 302 to a signed URL. urllib would forward
    the bearer token, and that host rejects the request.
    """
    opener = _opener()
    current = request
    for _hop in range(3):
        try:
            return opener.open(current, timeout=60)
        except urllib.error.HTTPError as error:
            if error.code not in (301, 302, 303, 307, 308):
                raise
            location = error.headers.get("Location")
            error.close()
            if not location:
                raise ReceiptSelectionError("GitHub redirect is missing Location") from error
            current = _request_without_foreign_token(current, location)
    raise ReceiptSelectionError("GitHub redirect limit exceeded")


def _read_capped(response, limit: int, label: str) -> bytes:
    chunks: list[bytes] = []
    total = 0
    while True:
        chunk = response.read(1024 * 1024)
        if not chunk:
            return b"".join(chunks)
        total += len(chunk)
        if total > limit:
            raise ReceiptSelectionError(f"{label} exceeds its size budget")
        chunks.append(chunk)


def _read_github(token: str, path: str, query: dict[str, Any] | None) -> bytes:
    url = f"https://api.github.com/{path}"
    if query:
        url = f"{url}?{urllib.parse.urlencode(query)}"
    request = urllib.request.Request(
        url,
        headers={
            "Authorization": f"Bearer {token}",
            "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": "2022-11-28",
            "User-Agent": "honua-affected-shard-receipts",
        },
    )
    try:
        response = _open_github(request)
        try:
            limit = MAX_ARCHIVE_BYTES if query is None else _JSON_BYTES
            return _read_capped(response, limit, path)
        finally:
            response.close()
    except urllib.error.HTTPError as error:
        detail = error.read().decode("utf-8", errors="replace")[:300]
        raise ReceiptSelectionError(f"GitHub {error.code} for {path}: {detail}") from error


def request_json(token: str, path: str, query: dict[str, Any]) -> dict[str, Any]:
    try:
        value = json.loads(_read_github(token, path, query).decode("utf-8"))
    except json.JSONDecodeError as error:
        raise ReceiptSelectionError(f"GitHub {path} did not return JSON") from error
    if not isinstance(value, dict):
        raise ReceiptSelectionError(f"GitHub {path} did not return an object")
    return value


def request_bytes(token: str, path: str) -> bytes:
    return _read_github(token, path, None)
