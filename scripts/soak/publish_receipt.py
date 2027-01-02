#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Publish a signed soak receipt at a stable, commit-pinned, anonymously fetchable HTTPS URL.

honua-release's `capacity-soak.yml` fetches the receipt with

    curl --fail --silent --show-error --proto '=https' --tlsv1.2 "$RECEIPT_URL" -o ...

with no `-L`. A GitHub release-asset URL answers 302 and would leave that curl writing an
empty file and exiting 0, so release assets are not a usable publication target for this
consumer. A `raw.githubusercontent.com` URL pinned to a commit answers 200 with the exact
bytes, needs no credentials to read, and cannot be moved afterwards — so the receipt is
committed to an orphan branch in this repository (the same repository whose attestation the
gate verifies) through the Git Data API, and the pinned raw URL of that commit is the
published location.

The branch is an orphan: it carries the receipts and nothing else, so publishing evidence
never rewrites, reverts or re-triggers anything on trunk.
"""

from __future__ import annotations

import argparse
import base64
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
import http.client
import json
import math
import os
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

API = "https://api.github.com"
RAW = "https://raw.githubusercontent.com"
RETRYABLE_STATUS_CODES = frozenset({429, 500, 502, 503, 504})
UNPROCESSABLE_STATUS_CODE = 422
MAX_RETRIES = 4
BASE_BACKOFF_SECONDS = 1.0
MAX_BACKOFF_SECONDS = 60.0


def _retry_delay(exc: urllib.error.HTTPError, attempt: int) -> float:
    header = exc.headers.get("Retry-After") if exc.headers else None
    if header is not None:
        raw = header.strip()
        try:
            delay = float(raw)
            if math.isfinite(delay) and delay >= 0:
                return min(delay, MAX_BACKOFF_SECONDS)
        except ValueError:
            try:
                retry_at = parsedate_to_datetime(raw)
                if retry_at.tzinfo is None:
                    retry_at = retry_at.replace(tzinfo=timezone.utc)
                return min(max(0.0, (retry_at - datetime.now(timezone.utc)).total_seconds()), MAX_BACKOFF_SECONDS)
            except (TypeError, ValueError):
                pass
    return min(BASE_BACKOFF_SECONDS * (2 ** attempt), MAX_BACKOFF_SECONDS)


def request(method: str, url: str, token: str, body: dict[str, Any] | None = None) -> Any:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(url, data=data, method=method)
    req.add_header("Authorization", f"Bearer {token}")
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("X-GitHub-Api-Version", "2022-11-28")
    if data is not None:
        req.add_header("Content-Type", "application/json")
    for attempt in range(MAX_RETRIES + 1):
        try:
            with urllib.request.urlopen(req, timeout=60) as response:  # noqa: S310 - fixed api.github.com host
                return json.loads(response.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            if exc.code not in RETRYABLE_STATUS_CODES or attempt == MAX_RETRIES:
                raise
            delay = _retry_delay(exc, attempt)
            exc.close()
            time.sleep(delay)
        except (OSError, http.client.IncompleteRead):
            if attempt == MAX_RETRIES:
                raise
            time.sleep(min(BASE_BACKOFF_SECONDS * (2 ** attempt), MAX_BACKOFF_SECONDS))
    raise AssertionError("unreachable")


def head_of(repo: str, branch: str, token: str) -> str | None:
    try:
        ref = request("GET", f"{API}/repos/{repo}/git/ref/heads/{branch}", token)
    except urllib.error.HTTPError as exc:
        if exc.code == 404:
            return None
        raise
    return ref["object"]["sha"]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--receipt", required=True, type=Path)
    parser.add_argument("--repo", required=True, help="owner/repo to publish into")
    parser.add_argument("--branch", default="soak-receipts")
    parser.add_argument("--path", required=True, help="path within the branch, e.g. capacity/<sha>-<run>.json")
    parser.add_argument("--message", required=True)
    parser.add_argument("--url-out", type=Path)
    args = parser.parse_args()

    token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    if not token:
        print("GH_TOKEN (or GITHUB_TOKEN) with contents:write on the receipts repository is required", file=sys.stderr)
        return 1

    content = args.receipt.read_bytes()
    blob = request(
        "POST",
        f"{API}/repos/{args.repo}/git/blobs",
        token,
        {"content": base64.b64encode(content).decode("ascii"), "encoding": "base64"},
    )
    parent = head_of(args.repo, args.branch, token)
    tree_body: dict[str, Any] = {
        "tree": [{"path": args.path, "mode": "100644", "type": "blob", "sha": blob["sha"]}]
    }
    if parent:
        tree_body["base_tree"] = request("GET", f"{API}/repos/{args.repo}/git/commits/{parent}", token)["tree"]["sha"]
    tree = request("POST", f"{API}/repos/{args.repo}/git/trees", token, tree_body)

    commit = request(
        "POST",
        f"{API}/repos/{args.repo}/git/commits",
        token,
        {
            "message": args.message,
            "tree": tree["sha"],
            "parents": [parent] if parent else [],
            "author": {"name": "Mike McDougall", "email": "mike@honua.io"},
            "committer": {"name": "Mike McDougall", "email": "mike@honua.io"},
        },
    )
    if parent:
        request("PATCH", f"{API}/repos/{args.repo}/git/refs/heads/{args.branch}", token,
                {"sha": commit["sha"], "force": False})
    else:
        try:
            request("POST", f"{API}/repos/{args.repo}/git/refs", token,
                    {"ref": f"refs/heads/{args.branch}", "sha": commit["sha"]})
        except urllib.error.HTTPError as exc:
            if exc.code != UNPROCESSABLE_STATUS_CODE or head_of(args.repo, args.branch, token) != commit["sha"]:
                raise

    url = f"{RAW}/{args.repo}/{commit['sha']}/{args.path}"
    print(url)
    if args.url_out:
        args.url_out.write_text(url + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
