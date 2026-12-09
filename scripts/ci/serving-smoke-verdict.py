#!/usr/bin/env python3
"""Carry the 'Protocol serving smoke' check run's conclusion into PR Gate.

protocol-serving-smoke.yml builds an image from the pull request, which the lean
PR Gate must not do, so the smoke runs beside it. When the proof plan says the
diff needs the smoke, PR Gate waits here for the smoke's newest check run on the
pull request head and fails unless it succeeded. Auto-merge then cannot pass a
red smoke, as it would pass a red advisory check.

Usage:
  serving-smoke-verdict.py --sha HEAD_SHA [--timeout-minutes N] [--poll-seconds N]
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from typing import Any, Callable, NamedTuple

CHECK_NAME = "Protocol serving smoke"
ACTIONS_APP = "github-actions"
START_GRACE_SECONDS = 600
FETCH_ATTEMPTS = 4
TRANSIENT_HTTP = {403, 429, 500, 502, 503, 504}


class Verdict(NamedTuple):
    done: bool
    passed: bool
    message: str


def newest_smoke_run(check_runs: list[dict[str, Any]]) -> dict[str, Any] | None:
    """The newest smoke check run GitHub Actions created; a rerun has a higher id."""
    smoke = [run for run in check_runs
             if run.get("name") == CHECK_NAME and (run.get("app") or {}).get("slug") == ACTIONS_APP]
    return max(smoke, key=lambda run: run["id"], default=None)


def judge(run: dict[str, Any] | None, waited_seconds: float) -> Verdict:
    if run is None:
        if waited_seconds < START_GRACE_SECONDS:
            return Verdict(done=False, passed=False, message=f"waiting for '{CHECK_NAME}' to start")
        return Verdict(done=True, passed=False, message=(
            f"'{CHECK_NAME}' never started for this head. Either its trigger paths and "
            ".github/protocol-change-proofs.json disagree, or the pull request changes more than 300 files, "
            "past which GitHub stops matching path filters; split it"))
    if run.get("status") != "completed":
        return Verdict(done=False, passed=False, message=f"'{CHECK_NAME}' is {run.get('status')}: {run.get('html_url', '')}")
    conclusion = run.get("conclusion")
    message = f"'{CHECK_NAME}' concluded {conclusion}: {run.get('html_url', '')}"
    return Verdict(done=True, passed=conclusion == "success", message=message)


def fetch_check_runs(repository: str, sha: str, token: str) -> list[dict[str, Any]]:
    """One transient API failure must not turn PR Gate red, so retry it a few times."""
    for attempt in range(1, FETCH_ATTEMPTS + 1):
        try:
            return request_check_runs(repository, sha, token)
        except urllib.error.HTTPError as error:
            if error.code not in TRANSIENT_HTTP or attempt == FETCH_ATTEMPTS:
                raise
        except urllib.error.URLError:
            if attempt == FETCH_ATTEMPTS:
                raise
        time.sleep(10 * attempt)
    raise AssertionError("unreachable")


def request_check_runs(repository: str, sha: str, token: str) -> list[dict[str, Any]]:
    query = urllib.parse.urlencode({"check_name": CHECK_NAME, "filter": "all", "per_page": 100})
    request = urllib.request.Request(
        f"https://api.github.com/repos/{repository}/commits/{sha}/check-runs?{query}",
        headers={"Authorization": f"Bearer {token}", "Accept": "application/vnd.github+json",
                 "X-GitHub-Api-Version": "2022-11-28"})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)["check_runs"]


def await_verdict(fetch: Callable[[], list[dict[str, Any]]], timeout_seconds: float,
                  poll_seconds: float) -> Verdict:
    started = time.monotonic()
    while True:
        waited = time.monotonic() - started
        verdict = judge(newest_smoke_run(fetch()), waited)
        if verdict.done:
            return verdict
        if waited >= timeout_seconds:
            return Verdict(done=True, passed=False, message=f"timed out after {int(waited)}s; last state: {verdict.message}")
        print(verdict.message, flush=True)
        time.sleep(poll_seconds)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--sha", required=True)
    parser.add_argument("--timeout-minutes", type=float, default=70)
    parser.add_argument("--poll-seconds", type=float, default=30)
    args = parser.parse_args(argv)
    repository = os.environ["GITHUB_REPOSITORY"]
    token = os.environ["GITHUB_TOKEN"]
    verdict = await_verdict(lambda: fetch_check_runs(repository, args.sha, token),
                            args.timeout_minutes * 60, args.poll_seconds)
    if verdict.passed:
        print(verdict.message)
        return 0
    print(f"::error::PR Gate needs the serving smoke for this diff: {verdict.message}")
    return 1


if __name__ == "__main__":
    sys.exit(main())
