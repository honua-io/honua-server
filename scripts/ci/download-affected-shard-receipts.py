#!/usr/bin/env python3
"""Download the highest-attempt receipt for each selected affected shard.

Shard jobs upload ``pr-gate-affected-shard-<suffix>-attempt-<N>``.
A failed-job or aggregate-only rerun leaves successful shards on their earlier
attempt and uploads a new attempt only for the shards it repeated. Downloading
the name pattern fetches every attempt, including a replaced attempt whose
signed URL then 404s and drops the whole set.

This selects one artifact id per selected suffix: the greatest attempt number,
then the newest ``created_at``, then the greatest id. It does not keep only the
current run attempt, so a shard the rerun did not repeat still contributes its
earlier receipt. The verdict keeps its missing, digest and TRX checks.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import sys
from datetime import datetime
from pathlib import Path
from typing import Any, Callable

PREFIX = "pr-gate-affected-shard-"
PAGE_SIZE = 100
MAX_PAGES = 20


def _load_fetch():
    path = Path(__file__).with_name("affected-shard-receipt-fetch.py")
    spec = importlib.util.spec_from_file_location("affected_shard_receipt_fetch", path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"missing {path.name}")
    loaded = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(loaded)
    return loaded


_fetch = _load_fetch()
ReceiptSelectionError = _fetch.ReceiptSelectionError
extract_receipt = _fetch.extract_receipt
request_json = _fetch.request_json
request_bytes = _fetch.request_bytes
_open_github = _fetch._open_github
_read_capped = _fetch._read_capped


def parse_matrix(raw: str) -> list[dict[str, Any]]:
    text = raw.strip()
    if text == "":
        return []
    try:
        value = json.loads(text)
    except json.JSONDecodeError as error:
        raise ReceiptSelectionError("SELECT_MATRIX is not JSON") from error
    if not isinstance(value, list):
        raise ReceiptSelectionError("SELECT_MATRIX is not a list")
    for entry in value:
        if not isinstance(entry, dict) or not isinstance(entry.get("shard_name"), str) or entry["shard_name"] == "":
            raise ReceiptSelectionError("selected matrix entry lacks shard_name")
    return value


def require_count(raw: str, actual: int) -> None:
    text = raw.strip()
    if text == "":
        if actual != 0:
            raise ReceiptSelectionError("SELECT_COUNT is empty while the matrix names shards")
        return
    if not text.isascii() or not text.isdigit():
        raise ReceiptSelectionError("SELECT_COUNT is not a number")
    if int(text) != actual:
        raise ReceiptSelectionError(f"SELECT_COUNT {text} does not match {actual} selected shards")


def artifact_suffixes(matrix: list[dict[str, Any]], shards: list[dict[str, Any]]) -> list[str]:
    """Resolve selected shard names to unique artifact suffixes, longest first."""
    lookup: dict[str, str] = {}
    for shard in shards:
        name = shard.get("shard_name")
        suffix = shard.get("artifact_suffix")
        if not isinstance(name, str) or name == "" or not isinstance(suffix, str) or suffix == "":
            continue
        if "/" in suffix or "\\" in suffix or suffix.strip() != suffix or " " in suffix:
            raise ReceiptSelectionError(f"unsafe artifact suffix for {name}")
        previous = lookup.get(name)
        if previous is not None and previous != suffix:
            raise ReceiptSelectionError(f"shard map has two suffixes for {name}")
        lookup[name] = suffix
    suffixes: list[str] = []
    seen: set[str] = set()
    for entry in matrix:
        suffix = lookup.get(entry["shard_name"])
        if suffix is None:
            raise ReceiptSelectionError(f"selected shard {entry['shard_name']} has no artifact suffix")
        if suffix in seen:
            raise ReceiptSelectionError(f"duplicate artifact suffix {suffix}")
        seen.add(suffix)
        suffixes.append(suffix)
    return suffixes


def _created_at(row: dict[str, Any]) -> datetime:
    value = row.get("created_at")
    if not isinstance(value, str) or not value.endswith("Z"):
        raise ReceiptSelectionError(f"artifact {row.get('id')} created_at is not UTC")
    try:
        return datetime.fromisoformat(value[:-1] + "+00:00")
    except ValueError as error:
        raise ReceiptSelectionError(f"artifact {row.get('id')} created_at is not a timestamp") from error


def _identity(row: dict[str, Any]) -> tuple[Any, ...]:
    artifact_id = row.get("id")
    if type(artifact_id) is not int or artifact_id <= 0:
        raise ReceiptSelectionError("artifact id is not a positive integer")
    return (_created_at(row), artifact_id)


def _attempt(name: str, suffixes: list[str]) -> tuple[str, int] | None:
    """Match a receipt name against known suffixes, longest suffix first."""
    for suffix in sorted(suffixes, key=len, reverse=True):
        marker = f"{PREFIX}{suffix}-attempt-"
        attempt = name[len(marker):] if name.startswith(marker) else ""
        if attempt.isascii() and attempt.isdigit() and int(attempt) > 0 and str(int(attempt)) == attempt:
            return suffix, int(attempt)
    return None


def select_receipts(artifacts: list[dict[str, Any]], suffixes: list[str]) -> list[dict[str, Any]]:
    """Return one catalog row per suffix: the highest attempt, then the newest upload.

    Attempt number is the generation the verdict already counts. ``created_at``
    only breaks a tie between two uploads of that same attempt. Rows for other
    names, including a lower attempt of a selected shard, are not returned.
    """
    if not suffixes:
        return []
    chosen: dict[str, tuple[tuple[Any, ...], dict[str, Any]]] = {}
    for row in artifacts:
        if not isinstance(row, dict) or not isinstance(row.get("name"), str):
            raise ReceiptSelectionError("artifact catalog row is invalid")
        parsed = _attempt(row["name"], suffixes)
        if parsed is None:
            continue
        suffix, attempt = parsed
        identity = (attempt, *_identity(row))
        current = chosen.get(suffix)
        if current is None or identity > current[0]:
            chosen[suffix] = (identity, row)
    missing = [suffix for suffix in suffixes if suffix not in chosen]
    if missing:
        raise ReceiptSelectionError("missing receipt artifacts: " + ", ".join(missing))
    return [chosen[suffix][1] for suffix in suffixes]


def list_run_artifacts(
    fetch: Callable[[str, dict[str, Any]], dict[str, Any]],
    repository: str,
    run_id: str,
) -> list[dict[str, Any]]:
    if not isinstance(repository, str) or repository.count("/") != 1 or " " in repository:
        raise ReceiptSelectionError("REPOSITORY is not owner/name")
    if not isinstance(run_id, str) or not run_id.isascii() or not run_id.isdigit() or int(run_id) <= 0:
        raise ReceiptSelectionError("RUN_ID is not a positive integer")
    rows: list[dict[str, Any]] = []
    total: int | None = None
    for page in range(1, MAX_PAGES + 1):
        payload = fetch(
            f"repos/{repository}/actions/runs/{run_id}/artifacts",
            {"per_page": PAGE_SIZE, "page": page},
        )
        if not isinstance(payload, dict) or not isinstance(payload.get("artifacts"), list):
            raise ReceiptSelectionError("artifact catalog page is invalid")
        if total is None:
            reported = payload.get("total_count")
            if type(reported) is not int or reported < 0:
                raise ReceiptSelectionError("artifact catalog omitted total_count")
            total = reported
        batch = payload["artifacts"]
        rows.extend(batch)
        if len(batch) < PAGE_SIZE:
            break
    else:
        raise ReceiptSelectionError(f"artifact catalog exceeded {MAX_PAGES} pages")
    if total is not None and len(rows) != total:
        raise ReceiptSelectionError(f"artifact catalog returned {len(rows)} of {total}")
    return rows


def download_selected(output: Path, rows: list[dict[str, Any]], fetch_bytes: Callable[[int], bytes]) -> None:
    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        raise ReceiptSelectionError(f"{output} is not empty")
    for row in rows:
        name = row["name"]
        if "/" in name or name.startswith(".") or not name.startswith(PREFIX):
            raise ReceiptSelectionError(f"refusing to create a directory named {name}")
        extract_receipt(fetch_bytes(row["id"]), output / name)
        print(f"downloaded artifact {row['id']} {name} created {row['created_at']}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--config", type=Path, default=Path(".github/ci-shards.json"))
    parser.add_argument("--matrix", default=os.environ.get("SELECT_MATRIX", ""))
    parser.add_argument("--count", default=os.environ.get("SELECT_COUNT", ""))
    parser.add_argument("--repository", default=os.environ.get("REPOSITORY", ""))
    parser.add_argument("--run-id", default=os.environ.get("RUN_ID", ""))
    args = parser.parse_args(argv)
    try:
        matrix = parse_matrix(args.matrix)
        require_count(args.count, len(matrix))
        if not matrix:
            args.output.mkdir(parents=True, exist_ok=True)
            print("no selected shards; no receipts to download")
            return 0
        config = json.loads(args.config.read_text(encoding="utf-8"))
        shards = config.get("shards")
        if not isinstance(shards, list):
            raise ReceiptSelectionError("shard map has no shards list")
        suffixes = artifact_suffixes(matrix, shards)
        token = os.environ.get("GH_TOKEN", "")
        if token == "":
            raise ReceiptSelectionError("GH_TOKEN is required to download receipts")
        artifacts = list_run_artifacts(
            lambda path, query: request_json(token, path, query),
            args.repository,
            args.run_id,
        )
        rows = select_receipts(artifacts, suffixes)

        def fetch_zip(artifact_id: int) -> bytes:
            return request_bytes(token, f"repos/{args.repository}/actions/artifacts/{artifact_id}/zip")

        download_selected(args.output, rows, fetch_zip)
    except ReceiptSelectionError as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
