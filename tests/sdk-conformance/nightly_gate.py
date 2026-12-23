#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Fail a pull request while the last nightly conformance run on the default branch is red, too old or missing.

A pull request that repairs the nightly run passes once the last run of that workflow on its own head commit is a
recent success. Cancelled and skipped runs prove nothing and are passed over.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import json
import os
import re
import sys
from typing import Any
from urllib.parse import quote, urlencode
from urllib.request import Request, urlopen

WITHOUT_VERDICT = frozenset({"cancelled", "skipped"})
RUNS_PER_REQUEST = 50


@dataclass(frozen=True)
class NightlyRuns:
    repository: str
    workflow: str

    def completed(self, **filters: str) -> list[dict[str, Any]]:
        """The completed runs in this repository that have a verdict, newest first."""
        query = urlencode({"status": "completed", "per_page": RUNS_PER_REQUEST, **filters})
        url = (f"{os.environ.get('GITHUB_API_URL', 'https://api.github.com')}/repos/{self.repository}"
               f"/actions/workflows/{quote(self.workflow, safe='')}/runs?{query}")
        request = Request(url, headers={"Accept": "application/vnd.github+json", "Authorization": f"Bearer {os.environ['GH_TOKEN']}"})
        with urlopen(request, timeout=30) as response:
            runs = json.load(response)["workflow_runs"]
        return sorted((run for run in runs if self.has_verdict(run)), key=lambda run: run["created_at"], reverse=True)

    def has_verdict(self, run: dict[str, Any]) -> bool:
        source = run["head_repository"] or {}
        return run["conclusion"] not in WITHOUT_VERDICT and source.get("full_name") == self.repository


def nightly_problem(runs: list[dict[str, Any]], now: datetime, longest_age: timedelta) -> str | None:
    if not runs:
        return "there is no finished nightly run"
    latest = runs[0]
    if latest["conclusion"] != "success":
        return f"the last nightly run ended with {latest['conclusion']}: {latest['html_url']}"
    if now - datetime.fromisoformat(latest["created_at"]) > longest_age:
        return f"the last nightly run is more than {longest_age.days} days old: {latest['html_url']}"
    return None


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--repository", required=True, help="owner/name")
    parser.add_argument("--workflow", required=True, help="file name of the nightly workflow")
    parser.add_argument("--branch", required=True, help="the default branch")
    parser.add_argument("--head-sha", required=True, help="head commit of the pull request")
    parser.add_argument("--max-age-days", type=int, default=3)
    options = parser.parse_args()
    if not re.fullmatch("[0-9a-f]{40}", options.head_sha):
        parser.error("--head-sha is not a full commit id")
    nightly = NightlyRuns(options.repository, options.workflow)
    now, longest_age = datetime.now(timezone.utc), timedelta(days=options.max_age_days)
    if nightly_problem(nightly.completed(head_sha=options.head_sha), now, longest_age) is None:
        print("The nightly workflow succeeded on this commit")
        return 0
    problem = nightly_problem(nightly.completed(branch=options.branch), now, longest_age)
    print(f"::error::Nightly conformance: {problem}" if problem else "The last nightly run succeeded")
    return 1 if problem else 0


if __name__ == "__main__":
    sys.exit(main())
