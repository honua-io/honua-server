#!/usr/bin/env python3
"""Select the trunk sha the nightly container build images: the newest CERTIFIED one.

honua-io/honua-release#376 R18 pins a server candidate only when the sha is both imaged
(`nightly-<sha7>`, `nightly-aot-<sha7>`, `nightly-lambda-aot-<sha7>-<arch>`) and certified by
a completed full-matrix `ci.yml` run. The nightly used to image HEAD-at-cron, which rarely
had a completed full matrix, while the sha that did certify was never imaged: the two sets
stopped intersecting on 2026-09-16 and the resolver had no qualifying candidate for 18 days.

Certification is judged the way the resolver judges it
(honua-release `certification/check_build_test.py::classify_full_matrix`):

* the candidate runs are this repository's `ci.yml` runs on exactly that head sha whose event
  is `schedule` or `workflow_dispatch`, except post-merge affected runs (titled
  `CI affected ...` by trunk-affected.yml): they verify a range selectively, never certify, and
  must not supersede a full matrix on the same sha;
* of those, only COMPLETED runs count, and the newest one (by `updated_at`, then run id)
  decides -- an older green full matrix does not survive a newer run that skipped lanes;
* every certification lane must have a check-run from THAT run whose latest attempt is
  `completed`/`success`, and the run's own conclusion must be `success`.

A routed run (`CI routed ...`, routed_certification.py) runs only the lanes its routable
range affects. It certifies only with its receipt artifact: the receipt must name this run and sha,
the range from the inherited sha must still be routable, the inherited sha must itself be certified
by exactly the run the receipt names, and a lane may be `skipped` here only when the receipt records
it as inherited. A routed run without a receipt never certifies.

The lane list is not declared here. It is `ci.yml`'s workflow-level `CERTIFICATION_LANE_JOBS`
(job ids), resolved to the check-run names those jobs publish, so ci.yml and this selector
cannot drift apart.

Usage:
  select-certified-nightly-sha.py --repository honua-io/honua-server [--branch trunk]
      [--limit 100] [--workflow .github/workflows/ci.yml] [--sha <40-hex>]

`--sha` images one named trunk sha instead of walking, and still requires it to be certified.
Prints the chosen sha and its certifying run, and writes `sha`, `sha7`, `run_id` and `run_url`
to $GITHUB_OUTPUT when set. Exits 1 naming the missing lanes of the newest candidates when no
sha in the newest `--limit` first-parent trunk commits qualifies.
"""

from __future__ import annotations

import argparse
import os
import re
import sys
from collections.abc import Callable, Iterable, Iterator
from pathlib import Path

import gh_api
from routed_certification import (RECEIPT_ARTIFACT, Receipt, ReceiptError, changed_paths, is_routed_run,
                                  read_archive, routable)
from trailing_selection import AFFECTED_RUN_TITLE_PREFIX

SHA = re.compile(r"[0-9a-f]{40}\Z")
RUN_URL = re.compile(r"/actions/runs/(\d+)(?:/|$)")
LANES_VARIABLE = "CERTIFICATION_LANE_JOBS"
# The events honua-release's full-matrix policy accepts for honua-server
# (certification/full-matrix-checks.yaml). merge_group and pull_request never certify.
CERTIFYING_EVENTS = frozenset({"schedule", "workflow_dispatch"})
REPORT_LIMIT = 10
# Routed runs inherit from the previous full verdict; the twice-daily full run ends every chain sooner.
MAX_INHERITANCE_DEPTH = 50


class SelectionError(RuntimeError):
    """No certified candidate, or the evidence could not be read."""


def certification_lanes(workflow_text: str) -> list[str]:
    """The check-run names of ci.yml's certification lanes, in declaration order.

    Reads `CERTIFICATION_LANE_JOBS` from the workflow-level `env:` block and maps every job id
    to that job's `name:`. A job id that does not exist, or a name that is an expression (and
    therefore not a stable check-run name), refuses rather than silently dropping a lane.
    """
    lines = workflow_text.splitlines()
    declared = None
    in_env = False
    for line in lines:
        if re.match(r"^env:\s*$", line):
            in_env = True
            continue
        if in_env and re.match(r"^\S", line):
            in_env = False
        if in_env:
            match = re.match(rf"^  {LANES_VARIABLE}:\s*(['\"]?)(.*?)\1\s*$", line)
            if match:
                declared = match.group(2).split()
    if not declared:
        raise SelectionError(f"workflow declares no top-level env {LANES_VARIABLE}")

    names: dict[str, str] = {}
    in_jobs = False
    current = None
    for line in lines:
        if re.match(r"^jobs:\s*$", line):
            in_jobs = True
            continue
        if in_jobs and re.match(r"^\S", line):
            in_jobs = False
        if not in_jobs:
            continue
        job = re.match(r"^  ([A-Za-z0-9_-]+):\s*$", line)
        if job:
            current = job.group(1)
            continue
        name = re.match(r"^    name:\s*(.+?)\s*$", line)
        if current and name and current not in names:
            names[current] = name.group(1).strip("'\"")

    lanes = []
    for job_id in declared:
        if job_id not in names:
            raise SelectionError(f"{LANES_VARIABLE} names job '{job_id}', which has no `name:` in the workflow")
        if "${{" in names[job_id]:
            raise SelectionError(f"certification lane '{job_id}' has an expression name ({names[job_id]}); "
                                 "a lane needs one stable check-run name")
        lanes.append(names[job_id])
    if len(set(lanes)) != len(lanes):
        raise SelectionError(f"{LANES_VARIABLE} resolves to duplicate check-run names {lanes}")
    return lanes


def gh_json(path: str) -> object:
    """`gh api <path>` with backoff on transient failures; a persistent refusal raises."""
    return gh_api.get_json(path, SelectionError)


def gh_bytes(path: str) -> bytes:
    return gh_api.get_bytes(path, SelectionError)


class GitHub:
    """The reads the selection needs. Tests substitute a recorded `fetch` and `download`."""

    def __init__(self, repository: str, fetch: Callable[[str], object] = gh_json,
                 download: Callable[[str], bytes] = gh_bytes) -> None:
        self.repository = repository
        self.fetch = fetch
        self.download = download

    def pages(self, path: str, key: str | None = None) -> Iterator[dict]:
        return gh_api.Listing(self.fetch, SelectionError).pages(path, key)

    def trunk(self, branch: str, limit: int) -> Iterator[str]:
        """The newest `limit` commits `branch` itself pointed at: its first-parent chain.

        The listing also returns every commit merged in from a pull-request branch. No trunk run has
        one of those as its head, so counting them spends the window on shas that cannot certify.
        """
        if limit <= 0:
            return
        first_parents: dict[str, str | None] = {}
        expected: str | None = None
        yielded = 0
        for row in self.pages(f"repos/{self.repository}/commits?sha={branch}"):
            sha = str(row.get("sha") or "")
            parents = row.get("parents") or []
            if not first_parents:
                expected = sha
            first_parents[sha] = str(parents[0].get("sha") or "") if parents else None
            while expected is not None and expected in first_parents:
                yield expected
                yielded += 1
                if yielded >= limit:
                    return
                expected = first_parents[expected]
            if expected is None:
                return

    def contains(self, branch: str, sha: str) -> bool:
        result = self.fetch(f"repos/{self.repository}/compare/{sha}...{branch}")
        return isinstance(result, dict) and result.get("status") in {"ahead", "identical"}

    def runs(self, sha: str, workflow: str) -> list[dict]:
        # Scoped to the certifying workflow: the repo-wide listing for a busy sha passes GitHub's
        # 1,000-result cap, after which total_count drops to 0 mid-walk and the walk refuses.
        name = workflow.rsplit("/", 1)[-1]
        return list(self.pages(f"repos/{self.repository}/actions/workflows/{name}/runs?head_sha={sha}",
                               "workflow_runs"))

    def check_runs(self, sha: str) -> list[dict]:
        return list(self.pages(f"repos/{self.repository}/commits/{sha}/check-runs", "check_runs"))

    def comparison(self, base: str, head: str) -> dict:
        result = self.fetch(f"repos/{self.repository}/compare/{base}...{head}")
        return result if isinstance(result, dict) else {}

    def receipt(self, run_id: str) -> Receipt | None:
        listing = self.fetch(f"repos/{self.repository}/actions/runs/{run_id}/artifacts?name={RECEIPT_ARTIFACT}")
        artifacts = [artifact for artifact in (listing.get("artifacts") or [] if isinstance(listing, dict) else [])
                     if artifact.get("name") == RECEIPT_ARTIFACT and not artifact.get("expired")]
        if not artifacts:
            return None
        newest = max(artifacts, key=lambda artifact: int(artifact.get("id") or 0))
        return read_archive(self.download(f"repos/{self.repository}/actions/artifacts/{newest['id']}/zip"))


def _run_marker(run: dict) -> tuple[str, int]:
    try:
        run_id = int(run.get("id") or 0)
    except (TypeError, ValueError):
        run_id = 0
    return str(run.get("updated_at") or run.get("created_at") or ""), run_id


def _attempt_marker(check: dict) -> tuple[int, str]:
    try:
        check_id = int(check.get("id") or 0)
    except (TypeError, ValueError):
        check_id = 0
    return check_id, str(check.get("started_at") or check.get("completed_at") or "")


def lane_succeeded(check: dict) -> bool:
    return check.get("status") == "completed" and check.get("conclusion") == "success"


def lane_skipped(check: dict) -> bool:
    return check.get("status") == "completed" and check.get("conclusion") == "skipped"


class Certifier:
    """Certifies shas by the resolver's full-matrix rule for one workflow and lane list.

    Verdicts are remembered per sha, so candidates sharing an inheritance chain walk it once. A chain
    cut short by the depth limit only ever turns a later verdict on that sha into a refusal.
    """

    def __init__(self, github: GitHub, workflow: str, lanes: Iterable[str]) -> None:
        self.github = github
        self.workflow = workflow
        self.lanes = list(lanes)
        self.verdicts: dict[str, tuple[bool, str, dict | None]] = {}

    def certify(self, sha: str, depth: int = 0) -> tuple[bool, str, dict | None]:
        """(certified, why, deciding run) for one sha."""
        if sha not in self.verdicts:
            self.verdicts[sha] = self._judge(sha, depth)
        return self.verdicts[sha]

    def _deciding_run(self, sha: str) -> tuple[dict | None, int]:
        """The newest completed certifying run at `sha`, and how many such runs are still running."""
        candidates = [
            run for run in self.github.runs(sha, self.workflow)
            if str(run.get("path", "")) == self.workflow and str(run.get("event", "")) in CERTIFYING_EVENTS
            and str(run.get("head_sha", "")) == sha
            and not str(run.get("display_title", "")).startswith(AFFECTED_RUN_TITLE_PREFIX)
        ]
        completed = [run for run in candidates if run.get("status") == "completed"]
        return (max(completed, key=_run_marker) if completed else None), len(candidates) - len(completed)

    def _latest_checks(self, sha: str, run_id: str) -> dict[str, dict]:
        latest: dict[str, dict] = {}
        for check in self.github.check_runs(sha):
            match = RUN_URL.search(str(check.get("details_url") or ""))
            if not match or match.group(1) != run_id:
                continue
            name = str(check.get("name", "")).strip()
            if name not in latest or _attempt_marker(check) > _attempt_marker(latest[name]):
                latest[name] = check
        return latest

    def _inherited_lanes(self, sha: str, run: dict, depth: int) -> set[str]:
        """The lanes a routed run may leave skipped, after re-verifying every claim of its receipt."""
        if depth >= MAX_INHERITANCE_DEPTH:
            raise ReceiptError(f"its inheritance chain is longer than {MAX_INHERITANCE_DEPTH} runs")
        run_id = str(run.get("id") or "")
        receipt = self.github.receipt(run_id)
        if receipt is None:
            raise ReceiptError(f"it has no {RECEIPT_ARTIFACT} artifact")
        if str(receipt.run_id) != run_id or receipt.head_sha != sha:
            raise ReceiptError(f"its receipt names run {receipt.run_id} at {receipt.head_sha[:12]}")
        if not routable(changed_paths(self.github.comparison(receipt.inherited_sha, sha))):
            raise ReceiptError(f"{receipt.inherited_sha[:12]}..{sha[:12]} is not a routable range")
        certified, why, deciding = self.certify(receipt.inherited_sha, depth + 1)
        if not certified:
            raise ReceiptError(f"inherited {receipt.inherited_sha[:7]} is not certified: {why}")
        if str((deciding or {}).get("id")) != str(receipt.inherited_run_id):
            raise ReceiptError(f"inherited run {receipt.inherited_run_id} is not the deciding run "
                               f"{(deciding or {}).get('id')} of {receipt.inherited_sha[:7]}")
        return {lane for lane in self.lanes if lane in receipt.inherited_jobs}

    def _judge(self, sha: str, depth: int) -> tuple[bool, str, dict | None]:
        workflow = self.workflow
        run, pending = self._deciding_run(sha)
        if run is None:
            return False, (f"no completed {workflow} schedule/workflow_dispatch run"
                           + (f" ({pending} still running)" if pending else "")), None
        run_id = str(run.get("id") or "")
        latest = self._latest_checks(sha, run_id)
        inherited: set[str] = set()
        if is_routed_run(run):
            try:
                inherited = self._inherited_lanes(sha, run, depth)
            except ReceiptError as exc:
                return False, f"{workflow} routed run {run_id} does not certify: {exc}", run
        missing = [lane for lane in self.lanes if lane not in latest]
        unsuccessful = [
            f"{lane}={latest[lane].get('conclusion') or latest[lane].get('status')}"
            for lane in self.lanes
            if lane in latest and not (lane_succeeded(latest[lane])
                                       or (lane in inherited and lane_skipped(latest[lane])))
        ]
        problems = []
        if missing:
            problems.append(f"missing lanes {missing}")
        if unsuccessful:
            problems.append(f"lanes not successful {unsuccessful}")
        if run.get("conclusion") != "success":
            problems.append(f"run conclusion={run.get('conclusion') or 'none'}")
        if problems:
            return False, f"{workflow} run {run_id} ({run.get('event')}) is not certifiable: " + "; ".join(problems), run
        return True, f"{workflow} run {run_id} ({run.get('event')}) completed with every certification lane successful", run


def select(github: GitHub, *, branch: str, limit: int, workflow: str, lanes: list[str],
           sha: str | None = None, log: Callable[[str], None] = print) -> tuple[str, dict]:
    """The newest certified trunk sha (or the named one) and its deciding run, or a refusal."""
    log(f"Certification lanes (from {workflow} {LANES_VARIABLE}): {', '.join(lanes)}")
    certifier = Certifier(github, workflow, lanes)
    if sha:
        if not SHA.fullmatch(sha):
            raise SelectionError(f"--sha must be a full 40-hex commit sha, not {sha!r}")
        if not github.contains(branch, sha):
            raise SelectionError(f"{sha} is not on {branch}")
        certified, why, run = certifier.certify(sha)
        if not certified:
            raise SelectionError(f"requested {sha[:7]} is not certified: {why}")
        return sha, run

    skipped: list[str] = []
    for candidate in github.trunk(branch, limit):
        if not SHA.fullmatch(candidate):
            raise SelectionError(f"{branch} listing returned a non-immutable revision {candidate!r}")
        certified, why, run = certifier.certify(candidate)
        if certified:
            if skipped:
                log(f"Skipped {len(skipped)} newer {branch} commit(s) that are not certified:")
                for line in skipped[:REPORT_LIMIT]:
                    log(f"  {line}")
                if len(skipped) > REPORT_LIMIT:
                    log(f"  ... {len(skipped) - REPORT_LIMIT} older skipped commit(s) not listed")
            return candidate, run
        skipped.append(f"{candidate[:7]}: {why}")
    report = "\n".join(f"  {line}" for line in skipped[:REPORT_LIMIT])
    raise SelectionError(
        f"no {branch} commit in the newest {limit} is certified by a completed full-matrix {workflow} run "
        f"with every certification lane successful ({', '.join(lanes)}). Newest candidates:\n{report}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("--repository", required=True)
    parser.add_argument("--branch", default="trunk")
    parser.add_argument("--limit", type=int, default=100)
    parser.add_argument("--workflow", default=".github/workflows/ci.yml",
                        help="repo-relative path of the certifying workflow; also read for its lane list")
    parser.add_argument("--sha", default="", help="image this certified trunk sha instead of the newest one")
    args = parser.parse_args(argv)

    try:
        lanes = certification_lanes(Path(args.workflow).read_text(encoding="utf-8"))
        sha, run = select(GitHub(args.repository), branch=args.branch, limit=args.limit,
                          workflow=args.workflow, lanes=lanes, sha=args.sha.strip() or None)
    except SelectionError as exc:
        for line in str(exc).splitlines():
            print(f"::error::{line}" if not line.startswith("  ") else line, file=sys.stderr)
        return 1

    run_id = str(run.get("id"))
    run_url = str(run.get("html_url") or f"https://github.com/{args.repository}/actions/runs/{run_id}")
    print(f"Selected {sha} (nightly-{sha[:7]}), certified by {args.workflow} run {run_id} "
          f"({run.get('event')}): {run_url}")
    outputs = {"sha": sha, "sha7": sha[:7], "run_id": run_id, "run_url": run_url}
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as handle:
            handle.writelines(f"{key}={value}\n" for key, value in outputs.items())
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as handle:
            handle.write("### Nightly candidate\n\n"
                         f"Imaging `{sha}` (`nightly-{sha[:7]}`), "
                         f"{'the requested' if args.sha.strip() else 'the newest'} certified `{args.branch}` sha.\n"
                         f"Certifying run: [{run_id}]({run_url}) ({run.get('event')}).\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
