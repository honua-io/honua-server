#!/usr/bin/env python3
"""Dispatch the full ci.yml matrix on trunk after merges, coalesced to one running and one queued run.

full-ci-dispatch.yml calls this on every trunk push after a short debounce. It dispatches a full run (`full_ci=true`, the same scope as the scheduled
run) unless trunk head already has an active or finished full run, or the time is inside the
12:00-13:15 UTC runner quiet window.

The bound on full runs comes from ci.yml's concurrency group: every full trunk run shares
`ci-refs/heads/trunk` without cancel-in-progress, so at most one full run is in progress and one
is pending, and a newer dispatch replaces the pending one before it starts. A burst of merges
therefore starts at most two full runs (the one already running and one at the newest head), and
continuous merging starts at most one full run per full-run duration plus one. This script never
dispatches while a full run at trunk head is active, so it does not churn the pending slot either.
A routed run uses its own `-routed` group, so it neither queues behind nor replaces a full run.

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
    """The UTC runner quiet window in which nothing dispatches a full run."""
    branch: str = "trunk"
    quiet_start: dt.time = dt.time(12, 0)
    quiet_end: dt.time = dt.time(13, 15)


@dataclass(frozen=True)
class Snapshot:
    now: dt.datetime
    runs: list[dict]
    trunk_head: str


def in_quiet_window(now: dt.datetime, policy: Policy) -> bool:
    moment = now.astimezone(dt.timezone.utc).time()
    return policy.quiet_start <= moment < policy.quiet_end


def decide(snapshot: Snapshot, policy: Policy = Policy()) -> tuple[bool, str]:
    """(dispatch, reason) for one trunk push."""
    if in_quiet_window(snapshot.now, policy):
        return False, (f"inside the {policy.quiet_start:%H:%M}-{policy.quiet_end:%H:%M} UTC runner quiet window; "
                       "ci.yml's 13:23 UTC scheduled run catches up")
    head = snapshot.trunk_head
    full = [run for run in snapshot.runs if is_full_run(run, policy.branch)]
    at_head = [run for run in full if run.get("head_sha") == head]
    active = [run for run in at_head if run.get("status") != "completed"]
    if active:
        return False, f"full run {active[0].get('id')} at trunk head {head[:12]} is {active[0].get('status')}"
    finished = sorted((run for run in at_head if run.get("conclusion") not in (None, "cancelled")),
                      key=lambda run: parse_time(run["created_at"]), reverse=True)
    if finished:
        return False, (f"trunk head {head[:12]} already has full result {finished[0].get('id')} "
                       f"({finished[0].get('conclusion')})")
    running = [run for run in full if run.get("status") != "completed"]
    if running:
        return True, (f"trunk head {head[:12]} has no full run; it queues behind full run "
                      f"{running[0].get('id')} ({running[0].get('status')}) and replaces any pending one")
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
    if not in_quiet_window(now, policy):
        head = gh_json(f"repos/{target.repository}/commits/{target.branch}")["sha"]
        runs = RunHistory(gh_json, target).collect(head)
    dispatch, reason = decide(Snapshot(now, runs, head), policy)
    if not dispatch:
        print(f"::notice::no dispatch: {reason}")
        return 0
    routing = routing_for(target, head)
    scope = (f"routed over {routing.base[:12]}..{head[:12]}, inheriting run {routing.run_id},"
             if routing else "full")
    if routing:
        reason = f"trunk head {head[:12]} has no full or routed result; a routed run has its own concurrency group"
    if args.dry_run:
        print(f"::notice::dry run, would dispatch {scope} {target.workflow} on {target.branch}: {reason}")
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
