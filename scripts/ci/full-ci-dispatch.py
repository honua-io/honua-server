#!/usr/bin/env python3
"""Dispatch one full ci.yml run on trunk on request, never beside another full run.

full-ci-dispatch.yml calls this when a person dispatches it; merges never do. Full runs otherwise
come only from ci.yml's twice-daily schedule. It dispatches a full run (`full_ci=true`, the same
scope as the scheduled run) unless trunk head already has a finished full run, any full run is
active or pending, or a run started now (budgeted at 90 minutes, the slowest recent full runs)
would overlap the 12:00-13:15 UTC runner quiet window.

Every full trunk run shares ci.yml's `ci-refs/heads/trunk` concurrency group without
cancel-in-progress, and GitHub cancels a pending run in that group when a newer one is queued.
Refusing while any full run is active keeps one full run at a time and never replaces a pending
scheduled run. A routed run uses its own `-routed` group, so it neither queues behind nor replaces
a full run.

When every path changed since the newest finished full (or routed) run is a CI script or a Python test
and that run succeeded, the dispatch is routed instead (routed_certification.py): ci.yml runs the
affected lanes since that run's head, as a trunk affected run would, plus the always-run gates, and
inherits that run's verdict for the lanes it skips. Any other range, a red previous verdict, or a
failure to read the history dispatches the full matrix. ci.yml's twice-daily scheduled runs stay full.

`--covered-base SHA` prints the head of the newest earlier full run that is an ancestor of SHA, so
a full run can name the commit range it covers.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import subprocess
import sys
import time
from dataclasses import dataclass
from typing import Callable
from urllib.parse import urlencode

import gh_api
import runner_quiet_window
from routed_certification import CERTIFYING_TITLE_PREFIXES, changed_paths, routable

FULL_EVENTS = frozenset({"schedule", "workflow_dispatch"})
# Lifecycle order: a run that advances between two listings is still caught by a later one.
ACTIVE_STATUSES = ("requested", "waiting", "pending", "queued", "in_progress")
# A full run lands at least daily (the ci.yml backstop), so a covered base is within this window.
COVERED_BASE_LOOKBACK = dt.timedelta(days=3)


class DispatchError(RuntimeError):
    pass


def parse_time(value: str) -> dt.datetime:
    return dt.datetime.fromisoformat(value.replace("Z", "+00:00"))


def is_full_run(run: dict, branch: str) -> bool:
    return (run.get("head_branch") == branch
            and run.get("event") in FULL_EVENTS
            and str(run.get("display_title", "")).startswith(CERTIFYING_TITLE_PREFIXES))


@dataclass(frozen=True)
class Policy:
    branch: str = "trunk"


@dataclass(frozen=True)
class Snapshot:
    now: dt.datetime
    runs: list[dict]
    trunk_head: str


def decide(snapshot: Snapshot, policy: Policy = Policy()) -> tuple[bool, str]:
    """(dispatch, reason) for one dispatch request."""
    if runner_quiet_window.overlaps(snapshot.now):
        return False, f"{runner_quiet_window.refusal()}; ci.yml's 13:23 UTC scheduled run catches up"
    head = snapshot.trunk_head
    full = [run for run in snapshot.runs if is_full_run(run, policy.branch)]
    active = [run for run in full if run.get("status") != "completed"]
    if active:
        return False, (f"full run {active[0].get('id')} at {str(active[0].get('head_sha'))[:12]} is "
                       f"{active[0].get('status')}; one full run at a time")
    at_head = [run for run in full if run.get("head_sha") == head]
    finished = sorted((run for run in at_head if run.get("conclusion") not in (None, "cancelled")),
                      key=lambda run: parse_time(run["created_at"]), reverse=True)
    if finished:
        return False, (f"trunk head {head[:12]} already has full result {finished[0].get('id')} "
                       f"({finished[0].get('conclusion')})")
    return True, f"no full run is active and trunk head {head[:12]} has no full result"


def finished_full_runs(runs: list[dict], head: str, branch: str) -> list[dict]:
    """Finished full runs at heads other than `head`, newest first."""
    return sorted((run for run in runs
                   if is_full_run(run, branch) and run.get("status") == "completed"
                   and run.get("conclusion") not in (None, "cancelled")
                   and run.get("head_sha") and run.get("head_sha") != head),
                  key=lambda run: parse_time(run["created_at"]), reverse=True)


def finished_full_heads(runs: list[dict], head: str, branch: str) -> list[str]:
    """Heads of finished full runs other than `head`, newest first."""
    return [run["head_sha"] for run in finished_full_runs(runs, head, branch)]


@dataclass(frozen=True)
class Routing:
    """Verify only what changed since `base` and inherit run `run_id`'s verdict for the rest."""
    base: str
    run_id: int
    head: str

    def inputs(self) -> dict[str, str]:
        return {"selective_base": self.base, "inherit_verdict_from": str(self.run_id),
                "merge_train_nonce": f"{self.base[:12]}..{self.head[:12]}"}


def deciding_run(runs: list[dict], sha: str, branch: str) -> dict | None:
    """The run the nightly selector judges `sha` by: its newest completed full or routed run, cancelled included."""
    completed = [run for run in runs
                 if is_full_run(run, branch) and run.get("status") == "completed" and run.get("head_sha") == sha]
    return max(completed, key=lambda run: (str(run.get("updated_at") or run.get("created_at") or ""),
                                           int(run.get("id") or 0)), default=None)


def route(history: Snapshot, branch: str, compare: Callable[[str, str], dict]) -> Routing | None:
    """A routing over the newest finished full run on trunk head's history when it succeeded, is still its
    sha's deciding run and only routable paths changed."""
    head = history.trunk_head
    for run in finished_full_runs(history.runs, head, branch):
        comparison = compare(run["head_sha"], head)
        if comparison.get("status") != "ahead":
            continue
        if run.get("conclusion") != "success" or not routable(changed_paths(comparison)):
            return None
        if deciding_run(history.runs, run["head_sha"], branch) is not run:
            return None
        return Routing(run["head_sha"], int(run["id"]), head)
    return None


def covered_base(candidates: list[str], head: str, is_ancestor: Callable[[str, str], bool]) -> str:
    """The first candidate on `head`'s history, or ''."""
    return next((candidate for candidate in candidates if is_ancestor(candidate, head)), "")


def git_is_ancestor(base: str, head: str) -> bool:
    return subprocess.run(["git", "merge-base", "--is-ancestor", base, head],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0


def gh_json(path: str) -> dict:
    """GET with backoff on transient failures; a persistent refusal raises."""
    return gh_api.get_json(path, DispatchError)


@dataclass(frozen=True)
class Target:
    repository: str
    workflow: str
    branch: str


class RunHistory:
    """Filtered, fully paged ci.yml run listings on the target branch."""

    def __init__(self, fetch: Callable[[str], dict], target: Target,
                 retry_delays: tuple[int, ...] = gh_api.LISTING_RETRY_DELAYS) -> None:
        self.listing = gh_api.Listing(fetch, DispatchError, retry_delays=retry_delays)
        self.target = target

    def runs(self, **filters: str) -> list[dict]:
        query = urlencode({"branch": self.target.branch, **filters})
        path = f"repos/{self.target.repository}/actions/workflows/{self.target.workflow}/runs?{query}"
        return list(self.listing.pages(path, "workflow_runs"))

    def active(self) -> list[dict]:
        return [run for status in ACTIVE_STATUSES for run in self.runs(status=status)]

    def collect(self, head: str) -> list[dict]:
        """The runs decide() reads: active ones and those at trunk head.

        Each comes from its own filtered, fully paged listing, so affected runs dispatched by trunk
        pushes cannot push an active full run off an unfiltered first page.
        """
        runs = self.active() + self.runs(head_sha=head)
        return list({run.get("id"): run for run in runs}.values())

    def since(self, moment: dt.datetime) -> list[dict]:
        return self.runs(created=f">={moment.astimezone(dt.timezone.utc):%Y-%m-%dT%H:%M:%SZ}")


def routing_for(target: Target, head: str) -> Routing | None:
    """The routing for `head`, or None (full matrix) when the history cannot be read."""
    now = dt.datetime.now(dt.timezone.utc)
    try:
        runs = RunHistory(gh_json, target).since(now - COVERED_BASE_LOOKBACK)
        return route(Snapshot(now, runs, head), target.branch,
                     lambda base, tip: gh_json(f"repos/{target.repository}/compare/{base}...{tip}"))
    except DispatchError as exc:
        print(f"::warning::cannot read the routing evidence ({exc}); dispatching the full matrix", file=sys.stderr)
        return None


def dispatch_once(target: Target, routing: Routing | None = None) -> None:
    """POST the dispatch exactly once: a retry GitHub had already accepted would queue a second full run."""
    body = {"ref": target.branch, "inputs": routing.inputs() if routing else {"full_ci": "true"}}
    result = gh_api.gh_api([f"repos/{target.repository}/actions/workflows/{target.workflow}/dispatches",
                            "--method", "POST", "--input", "-"], json.dumps(body))
    if result.returncode != 0:
        raise DispatchError(f"dispatch of {target.workflow} failed: {gh_api.failure_detail(result)}")


def gh_json_once(path: str) -> dict:
    """GET without backoff, so polling after the dispatch stays inside the job timeout."""
    return gh_api.get_json(path, DispatchError, delays=())


def wait_for_new_run(target: Target, known: set) -> dict | None:
    """Wait for the run to appear so the next serialized dispatcher sees it as active."""
    history = RunHistory(gh_json_once, target, retry_delays=())
    for _ in range(36):
        time.sleep(5)
        try:
            new = [run for run in history.active()
                   if run.get("id") not in known and is_full_run(run, target.branch)]
        except DispatchError as exc:
            print(f"::warning::listing after dispatch failed ({exc}); polling again", file=sys.stderr)
            continue
        if new:
            return new[0]
    return None


def describe_dispatch(routing, head: str, reason: str) -> tuple[str, str]:
    if not routing:
        return "full", reason
    return (f"routed over {routing.base[:12]}..{head[:12]}, inheriting run {routing.run_id},",
            f"trunk head {head[:12]} has no full or routed result; a routed run has its own concurrency group")


def full_run_started(target: Target) -> bool:
    """Routing reads take seconds, and a scheduled run can start meanwhile; look again just before dispatching."""
    started = [run for run in RunHistory(gh_json, target).active() if is_full_run(run, target.branch)]
    if started:
        print(f"::notice::no dispatch: full run {started[0].get('id')} started while routing; one full run at a time")
    return bool(started)


def print_covered_base(target: Target, head: str) -> int:
    since = dt.datetime.now(dt.timezone.utc) - COVERED_BASE_LOOKBACK
    runs = RunHistory(gh_json, target).since(since)
    print(covered_base(finished_full_heads(runs, head, target.branch), head, git_is_ancestor))
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--repository", default=os.environ.get("GITHUB_REPOSITORY", "honua-io/honua-server"))
    parser.add_argument("--workflow", default="ci.yml")
    parser.add_argument("--branch", default="trunk")
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--covered-base", metavar="SHA",
                        help="print the head of the newest earlier full run that SHA contains, then exit")
    args = parser.parse_args(argv)

    target = Target(args.repository, args.workflow, args.branch)
    if args.covered_base:
        return print_covered_base(target, args.covered_base)
    policy = Policy(branch=target.branch)
    now = dt.datetime.now(dt.timezone.utc)
    head, runs = "", []
    if not runner_quiet_window.overlaps(now):
        head = gh_json(f"repos/{target.repository}/commits/{target.branch}")["sha"]
        runs = RunHistory(gh_json, target).collect(head)
    dispatch, reason = decide(Snapshot(now, runs, head), policy)
    if not dispatch:
        print(f"::notice::no dispatch: {reason}")
        return 0
    routing = routing_for(target, head)
    scope, reason = describe_dispatch(routing, head, reason)
    if args.dry_run:
        print(f"::notice::dry run, would dispatch {scope} {target.workflow} on {target.branch}: {reason}")
        return 0
    if full_run_started(target):
        return 0
    dispatch_once(target, routing)
    run = wait_for_new_run(target, {run.get("id") for run in runs})
    if run is None:
        # Red, so a possible duplicate dispatch by the next serialized run is visible.
        print(f"::error::dispatched {scope} {target.workflow} on {target.branch} but the run is not listed after 180 s")
        return 1
    print(f"::notice::dispatched {scope} {target.workflow} run {run.get('id')} on {target.branch}: {reason}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
