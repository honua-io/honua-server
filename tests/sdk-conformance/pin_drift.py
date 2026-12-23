#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Report every SDK repository whose pinned suite commit has fallen behind.

A pin is behind when the suite on the default branch differs from the pinned one, and it is reported once the first
change it lacks is older than the limit. A repository without a pin, with a pin that is not a full commit id of the
default branch, or with several different pins is reported at once, and so is a required count in sdks.v1.json that
disagrees with the scenario list. Run it in a checkout that has the whole history.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from typing import Iterator

from cases import count_problems
from check_results import InvalidInput, repository_suite

SUITE_PATHS = ("tests/sdk-conformance", ".github/actions/sdk-conformance")
REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
PIN = re.compile(r"^\s*-?\s*uses:\s*[\"']?honua-io/honua-server/\.github/actions/sdk-conformance(?:/[\w-]+)*@([^\s\"'#]+)", re.MULTILINE)
COMMIT_ID = re.compile(r"[0-9a-f]{40}")


def git(directory: Path, *arguments: str) -> str:
    result = subprocess.run(["git", "-C", str(directory), *arguments], text=True, capture_output=True)
    if result.returncode:
        raise InvalidInput(f"git {arguments[0]} failed: {result.stderr.strip()}")
    return result.stdout.strip()


def pins_in(checkout: Path) -> set[str]:
    """What the workflows and composite actions of a repository pin the suite to."""
    files = (path for pattern in ("*.yml", "*.yaml") for path in (checkout / ".github").rglob(pattern))
    return {pin for path in files for pin in PIN.findall(path.read_text(encoding="utf-8"))}


def pins_of(repository_url: str) -> set[str]:
    with tempfile.TemporaryDirectory() as directory:
        checkout = Path(directory) / "consumer"
        git(Path(directory), "clone", "--quiet", "--depth", "1", "--filter=blob:none", "--sparse", repository_url, str(checkout))
        git(checkout, "sparse-checkout", "set", ".github")
        return pins_in(checkout)


@dataclass(frozen=True)
class SuiteHistory:
    """The changes to the suite on the checked-out branch, as seen on one day."""

    root: Path
    now: datetime
    longest_lag: timedelta

    def holds(self, commit: str) -> bool:
        """Whether the branch itself was ever at this commit. A commit inside a merged topic branch does not count."""
        return commit in git(self.root, "rev-list", "--first-parent", "HEAD").splitlines()

    def changes_after(self, commit: str) -> list[datetime]:
        """When each change that the commit lacks reached the branch, oldest first."""
        if not git(self.root, "diff", "--name-only", commit, "HEAD", "--", *SUITE_PATHS):
            return []
        landed = git(self.root, "log", "--first-parent", "--reverse", "--format=%cI", f"{commit}..HEAD", "--", *SUITE_PATHS)
        return [datetime.fromisoformat(moment) for moment in landed.splitlines()]

    def problem_with(self, pins: set[str]) -> str | None:
        if not pins:
            return "does not use the suite"
        if len(pins) > 1:
            return f"pins several versions of the suite: {', '.join(sorted(pins))}"
        pin, = pins
        if not COMMIT_ID.fullmatch(pin):
            return f"pins {pin}, which is not a full commit id"
        if not self.holds(pin):
            return f"pins {pin}, which is not on the default branch"
        missing = self.changes_after(pin)
        if not missing or self.now - missing[0] <= self.longest_lag:
            return None
        return (f"pins {pin}, which lacks {len(missing)} suite changes, the first of them "
                f"{(self.now - missing[0]).days} days old (at most {self.longest_lag.days})")


def drift_problems(history: SuiteHistory, repository_urls: dict[str, str]) -> Iterator[str]:
    for repository, url in repository_urls.items():
        try:
            problem = history.problem_with(pins_of(url))
        except InvalidInput as error:
            problem = f"cannot be read: {error}"
        if problem:
            yield f"{repository} {problem}"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--max-lag-days", type=int, default=14, help="days a pin may lack a change to the suite")
    options = parser.parse_args()
    suite = repository_suite()
    history = SuiteHistory(REPOSITORY_ROOT, datetime.now(timezone.utc), timedelta(days=options.max_lag_days))
    repositories = [support["repository"] for support in suite.sdks.values()]
    problems = [*count_problems(suite), *drift_problems(
        history, {repository: f"https://github.com/{repository}.git" for repository in repositories})]
    for problem in problems:
        print(f"::error::{problem}")
    print(f"{len(repositories)} SDK repositories: {len(problems)} problems")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
