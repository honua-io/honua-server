"""Shared read-only `gh api` helpers for CI scripts: one retrying GET and one checked paginator.

Writes (POST, PATCH, dispatches) stay with their callers and are never retried here, because a
retry of a request GitHub had already accepted repeats its side effect.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import time
from collections.abc import Callable, Iterator

DEFAULT_DELAYS = (10, 30, 60, 120)
LISTING_RETRY_DELAYS = (2, 5, 10)
PAGE_SIZE = 100


PERMANENT_FAILURES = ("HTTP 404", "HTTP 410", "HTTP 422")


def gh_api(args: list[str], stdin: str | None = None, binary: bool = False) -> subprocess.CompletedProcess:
    """One `gh api` call with colour and TTY output disabled; `binary` keeps stdout as bytes."""
    env = dict(os.environ, NO_COLOR="1", GH_FORCE_TTY="0")
    return subprocess.run(["gh", "api", *args], input=stdin, capture_output=True, text=not binary, env=env)


def failure_detail(result: subprocess.CompletedProcess) -> str:
    stderr = result.stderr or ""
    if isinstance(stderr, bytes):
        stderr = stderr.decode("utf-8", "replace")
    return " ".join(stderr.split())


def _get(path: str, error: type[Exception], delays: tuple[int, ...], binary: bool) -> str | bytes:
    """GET `path` with backoff on transient failures; a permanent or persistent failure raises `error`."""
    for attempt in range(len(delays) + 1):
        result = gh_api([path], binary=binary)
        if result.returncode == 0:
            return result.stdout
        detail = failure_detail(result)
        if attempt == len(delays) or any(status in detail for status in PERMANENT_FAILURES):
            raise error(f"gh api {path} failed: {detail}")
        print(f"::warning::gh api {path} failed ({detail}); retrying in {delays[attempt]}s", file=sys.stderr)
        time.sleep(delays[attempt])
    raise AssertionError("unreachable")


def get_json(path: str, error: type[Exception] = RuntimeError,
             delays: tuple[int, ...] = DEFAULT_DELAYS) -> object:
    """GET a JSON body; non-JSON raises `error`."""
    body = _get(path, error, delays, binary=False)
    try:
        return json.loads(body)
    except json.JSONDecodeError as exc:
        raise error(f"gh api {path} returned non-JSON ({exc})") from exc


def get_bytes(path: str, error: type[Exception] = RuntimeError,
              delays: tuple[int, ...] = DEFAULT_DELAYS) -> bytes:
    """GET a binary body such as an artifact archive."""
    return _get(path, error, delays, binary=True)


class _CountMismatch(Exception):
    """Internal signal for a transient total_count / row-count mismatch while paging."""


class Listing:
    """Paged GitHub listings read through `fetch`; malformed or truncated listings raise `error`."""

    def __init__(self, fetch: Callable[[str], object], error: type[Exception] = RuntimeError,
                 retry_delays: tuple[int, ...] = LISTING_RETRY_DELAYS) -> None:
        self.fetch = fetch
        self.error = error
        self.retry_delays = retry_delays

    def pages(self, path: str, key: str | None = None) -> Iterator[dict]:
        """Every row of a paged listing, newest page first.

        With `key` the response is an object holding the rows under `key`; its `total_count` must not
        move while paging and must match the rows seen. Transient mismatches (e.g. a workflow run
        changing status between count and page read) are retried according to `retry_delays` before
        raising `error`.
        """
        if not key:
            yield from self._stream_uncounted(path)
            return
        yield from self._read_counted(path, key)

    def _stream_uncounted(self, path: str) -> Iterator[dict]:
        separator = "&" if "?" in path else "?"
        page = 1
        while True:
            result = self.fetch(f"{path}{separator}per_page={PAGE_SIZE}&page={page}")
            rows, _ = self._rows(result, f"{path} page {page}", None)
            yield from rows
            if len(rows) < PAGE_SIZE:
                break
            page += 1

    def _read_counted_once(self, path: str, key: str) -> list[dict]:
        separator = "&" if "?" in path else "?"
        page, total = 1, None
        collected: list[dict] = []
        while True:
            result = self.fetch(f"{path}{separator}per_page={PAGE_SIZE}&page={page}")
            rows, count = self._rows(result, f"{path} page {page}", key)
            if total is not None and count != total:
                raise _CountMismatch(f"{path} total_count moved from {total} to {count} while paging")
            total = count
            collected.extend(rows)
            if len(rows) < PAGE_SIZE:
                break
            page += 1
        if isinstance(total, int) and len(collected) != total:
            raise _CountMismatch(f"{path} returned {len(collected)} of {total} {key}; refusing a truncated listing")
        return collected

    def _read_counted(self, path: str, key: str) -> list[dict]:
        for attempt in range(len(self.retry_delays) + 1):
            try:
                return self._read_counted_once(path, key)
            except _CountMismatch as exc:
                if attempt == len(self.retry_delays):
                    raise self.error(str(exc)) from None
                delay = self.retry_delays[attempt]
                print(f"::warning::listing {path} inconsistent ({exc}); retrying in {delay}s", file=sys.stderr)
                time.sleep(delay)
        raise AssertionError("unreachable")

    def _rows(self, result: object, label: str, key: str | None) -> tuple[list, object]:
        if not key:
            if not isinstance(result, list):
                raise self.error(f"{label} is not a list")
            return result, None
        if not isinstance(result, dict) or not isinstance(result.get(key), list):
            raise self.error(f"{label} has no {key} list")
        return result[key], result.get("total_count")
