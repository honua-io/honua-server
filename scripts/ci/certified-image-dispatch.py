#!/usr/bin/env python3
"""Start the ECS-only Nightly Container Build for a trunk sha a full CI run just certified.

certified-image-dispatch.yml runs this when a full ci.yml run on trunk completes successfully.
It dispatches nightly-container-build.yml on trunk with `candidate_sha=<sha>` and
`ecs_only=true`. The nightly build proves certification again with
scripts/ci/select-certified-nightly-sha.py (every CERTIFICATION_LANE_JOBS lane successful in the
newest completed full run at that sha) and refuses an uncertified sha; this script does not judge
certification itself.

It skips the dispatch when a Nightly Container Build run at that sha already published the image
(a successful run carrying its Compose quickstart evidence artifact, the nightly's own proof) or
when one is still active (a second hand-off for the same sha would fail), and when a build started
now would overlap the runner quiet window; the 06:00 UTC nightly then images the newest certified sha.
"""

from __future__ import annotations

import argparse
import datetime as dt
import os
import re
import sys
from typing import Callable

import gh_api
import runner_quiet_window

NIGHTLY_WORKFLOW = "nightly-container-build.yml"
SHA = re.compile(r"[0-9a-f]{40}\Z")


class DispatchError(RuntimeError):
    pass


def evidence_artifact(sha: str) -> str:
    """The artifact a publishing nightly run uploads last; the nightly treats it as proof of a finished image."""
    return f"honua-compose-quickstart-{sha[:7]}"


def quiet_window_decision(now: dt.datetime) -> tuple[bool, str] | None:
    """A refusal when a build started now would reach the runner quiet window."""
    if runner_quiet_window.overlaps(now):
        return False, f"{runner_quiet_window.refusal()}; the 06:00 UTC nightly images the newest certified sha"
    return None


def decide(sha: str, nightly_runs: list[dict], has_evidence: Callable[[dict], bool]) -> tuple[bool, str]:
    """(dispatch, reason) given the Nightly Container Build runs whose head is `sha`.

    A successful run only counts as an image when it carries the evidence artifact: a trunk run
    that handed off to an older certified sha also succeeds at this head without imaging it.
    """
    active = [run for run in nightly_runs if run.get("status") != "completed"]
    if active:
        return False, f"Nightly Container Build run {active[0].get('html_url')} at {sha} is {active[0].get('status')}"
    for run in nightly_runs:
        if run.get("conclusion") == "success" and has_evidence(run):
            return False, f"Nightly Container Build run {run.get('html_url')} already imaged {sha}"
    return True, f"no Nightly Container Build run has imaged {sha}"


def builds_ecs_image(run: dict) -> bool:
    """Trunk and candidate-tag runs build the ECS image; branch runs are Lambda-only proofs."""
    ref = run.get("head_branch") or ""
    return ref == "trunk" or ref.startswith("nightly-candidate-")


def nightly_runs_at(repository: str, sha: str, fetch: Callable[[str], dict]) -> list[dict]:
    path = f"repos/{repository}/actions/workflows/{NIGHTLY_WORKFLOW}/runs?head_sha={sha}"
    runs = gh_api.Listing(fetch, DispatchError).pages(path, "workflow_runs")
    return [run for run in runs
            if (run.get("head_repository") or {}).get("full_name") == repository and builds_ecs_image(run)]


def run_has_evidence(repository: str, sha: str, fetch: Callable[[str], dict]) -> Callable[[dict], bool]:
    def check(run: dict) -> bool:
        listing = fetch(f"repos/{repository}/actions/runs/{run['id']}/artifacts?name={evidence_artifact(sha)}")
        return any(artifact.get("name") == evidence_artifact(sha) and not artifact.get("expired")
                   for artifact in listing.get("artifacts") or [])
    return check


def dispatch(repository: str, sha: str) -> str:
    """Dispatch once and return the new run's URL ('' when GitHub does not return it)."""
    result = gh_api.gh_api([
        f"repos/{repository}/actions/workflows/{NIGHTLY_WORKFLOW}/dispatches", "--method", "POST",
        "-f", "ref=trunk", "-f", f"inputs[candidate_sha]={sha}", "-f", "inputs[ecs_only]=true",
        "-F", "return_run_details=true", "--jq", ".html_url // empty"])
    if result.returncode != 0:
        raise DispatchError(f"dispatch of {NIGHTLY_WORKFLOW} failed: {gh_api.failure_detail(result)}")
    return result.stdout.strip()


def write_summary(lines: list[str]) -> None:
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if path:
        with open(path, "a", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--repository", default=os.environ.get("GITHUB_REPOSITORY", "honua-io/honua-server"))
    parser.add_argument("--sha", required=True, help="head sha of the successful full CI run")
    parser.add_argument("--certifying-run", default="", help="URL of that CI run, for the summary")
    args = parser.parse_args(argv)
    if not SHA.match(args.sha):
        print(f"::error::--sha must be a full lowercase commit sha, got {args.sha!r}")
        return 2

    def fetch(path: str) -> dict:
        return gh_api.get_json(path, DispatchError)

    should_dispatch, reason = quiet_window_decision(dt.datetime.now(dt.timezone.utc)) or decide(
        args.sha, nightly_runs_at(args.repository, args.sha, fetch), run_has_evidence(args.repository, args.sha, fetch))
    header = ["### Certified ECS image", "", f"Certified by full CI run {args.certifying_run or 'unknown'} at `{args.sha}`."]
    if not should_dispatch:
        print(f"::notice::no dispatch: {reason}")
        write_summary(header + ["", f"Not dispatched: {reason}."])
        return 0
    url = dispatch(args.repository, args.sha)
    print(f"::notice::dispatched ECS-only {NIGHTLY_WORKFLOW} for {args.sha}: {url or 'run URL not returned'}")
    write_summary(header + [
        "",
        f"Dispatched the ECS-only Nightly Container Build: {url or 'see the Nightly Container Build runs'}.",
        "It re-checks certification, builds at `refs/tags/nightly-candidate-" + args.sha[:7] + "` when the sha "
        "is not trunk head, publishes `nightly-aot-" + args.sha[:7] + "`, and its summary links the image digest.",
    ])
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except DispatchError as error:
        print(f"::error::certified-image-dispatch: {error}", file=sys.stderr)
        sys.exit(1)
