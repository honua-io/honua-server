#!/usr/bin/env python3
"""Routed full CI: certify a CI-scripts-or-Python-tests-only merge on its affected lanes and inherit the rest.

full-ci-dispatch.py routes a per-merge full run when every path changed since the newest finished
full run is a CI script or a Python test (ROUTABLE_PREFIXES) and that run succeeded. It dispatches ci.yml
with `selective_base` set to that run's head and `inherit_verdict_from` set to its id. ci.yml titles
the run `CI routed ...`, runs the affected shards and lanes plus the always-run gates exactly as a
trunk affected run would, and its receipt job records the receipt defined here: the inherited run,
the routed range and the jobs this run skipped, which keep the inherited verdict.

select-certified-nightly-sha.py certifies a routed run only with a receipt whose claims it verifies
again. The twice-daily scheduled full run never routes.

Usage (ci.yml receipt job):
  routed_certification.py write --repository R --run-id N --attempt N --base SHA --head SHA
      --inherited-run N --output FILE
"""

from __future__ import annotations

import argparse
import io
import json
import sys
import zipfile
from collections.abc import Callable, Iterable
from dataclasses import asdict, dataclass
from pathlib import Path

import gh_api

FULL_RUN_TITLE_PREFIX = "CI full"
ROUTED_RUN_TITLE_PREFIX = "CI routed "
CERTIFYING_TITLE_PREFIXES = (FULL_RUN_TITLE_PREFIX, ROUTED_RUN_TITLE_PREFIX)
CI_WORKFLOW_PATH = ".github/workflows/ci.yml"
# The router never escalates these paths to run_all, so a routed run always passes affected admission.
ROUTABLE_PREFIXES = ("scripts/ci/", "tests/python/")
RECEIPT_ARTIFACT = "routed-certification-receipt"
RECEIPT_FILE = "routed-certification-receipt.json"
RECEIPT_SCHEMA = "honua.ci.routed-certification-receipt.v1"
# GitHub's compare endpoint lists at most this many files; a longer list may hide a runtime path.
COMPARE_FILE_LIMIT = 300


class ReceiptError(ValueError):
    """A receipt that is missing, malformed, or makes a claim the evidence does not support."""


def is_routed_run(run: dict) -> bool:
    return str(run.get("display_title", "")).startswith(ROUTED_RUN_TITLE_PREFIX)


def is_certifying_title(title: str) -> bool:
    return title.startswith(CERTIFYING_TITLE_PREFIXES)


def changed_paths(comparison: dict) -> list[str] | None:
    """Every path a base...head comparison touches, or None when head is not ahead or the list is truncated."""
    files = comparison.get("files")
    if comparison.get("status") != "ahead" or not isinstance(files, list) or len(files) >= COMPARE_FILE_LIMIT:
        return None
    paths = []
    for entry in files:
        paths.append(str(entry.get("filename", "")))
        if entry.get("previous_filename"):
            paths.append(str(entry["previous_filename"]))
    return paths


def routable(paths: Iterable[str] | None) -> bool:
    listed = list(paths or [])
    return bool(listed) and all(path.startswith(ROUTABLE_PREFIXES) for path in listed)


@dataclass(frozen=True)
class Receipt:
    run_id: int
    head_sha: str
    inherited_run_id: int
    inherited_sha: str
    changed_paths: list[str]
    inherited_jobs: list[str]

    def to_json(self) -> str:
        return json.dumps({"schema": RECEIPT_SCHEMA, **asdict(self)}, indent=2, sort_keys=True) + "\n"

    @classmethod
    def from_json(cls, text: str) -> Receipt:
        try:
            data = json.loads(text)
        except json.JSONDecodeError as exc:
            raise ReceiptError(f"receipt is not JSON ({exc})") from exc
        if not isinstance(data, dict) or data.get("schema") != RECEIPT_SCHEMA:
            raise ReceiptError(f"receipt schema is not {RECEIPT_SCHEMA}")
        try:
            receipt = cls(int(data["run_id"]), str(data["head_sha"]), int(data["inherited_run_id"]),
                          str(data["inherited_sha"]), [str(path) for path in data["changed_paths"]],
                          [str(job) for job in data["inherited_jobs"]])
        except (KeyError, TypeError, ValueError) as exc:
            raise ReceiptError(f"receipt is malformed ({exc})") from exc
        return receipt


def read_archive(archive: bytes) -> Receipt:
    try:
        with zipfile.ZipFile(io.BytesIO(archive)) as bundle:
            return Receipt.from_json(bundle.read(RECEIPT_FILE).decode("utf-8"))
    except (zipfile.BadZipFile, KeyError) as exc:
        raise ReceiptError(f"receipt archive has no {RECEIPT_FILE} ({exc})") from exc


def require_inheritable(run: dict, base: str) -> None:
    """The inherited run must be a successful, completed full or routed ci.yml trunk run at the routed base."""
    problems = []
    if str(run.get("path", "")) != CI_WORKFLOW_PATH:
        problems.append(f"path={run.get('path')}")
    if run.get("head_branch") != "trunk":
        problems.append(f"branch={run.get('head_branch')}")
    if run.get("head_sha") != base:
        problems.append(f"head {run.get('head_sha')} is not the routed base {base}")
    if run.get("status") != "completed" or run.get("conclusion") != "success":
        problems.append(f"status={run.get('status')} conclusion={run.get('conclusion')}")
    if not is_certifying_title(str(run.get("display_title", ""))):
        problems.append(f"title {run.get('display_title')!r} is not a full or routed run")
    if problems:
        raise ReceiptError(f"run {run.get('id')} cannot pass on its verdict: " + "; ".join(problems))


def skipped_jobs(jobs: Iterable[dict]) -> list[str]:
    return sorted({str(job.get("name", "")) for job in jobs if job.get("conclusion") == "skipped"})


@dataclass(frozen=True)
class RoutedRun:
    repository: str
    run_id: int
    attempt: int
    base: str
    head: str
    inherited_run_id: int


def build_receipt(routed: RoutedRun, fetch: Callable[[str], object]) -> Receipt:
    repository = routed.repository
    require_inheritable(fetch(f"repos/{repository}/actions/runs/{routed.inherited_run_id}"), routed.base)
    paths = changed_paths(fetch(f"repos/{repository}/compare/{routed.base}...{routed.head}"))
    if not routable(paths):
        raise ReceiptError(f"{routed.base[:12]}..{routed.head[:12]} changes paths outside "
                           f"{', '.join(ROUTABLE_PREFIXES)} (or too many to list); it needs a full run")
    jobs = gh_api.Listing(fetch, ReceiptError).pages(
        f"repos/{repository}/actions/runs/{routed.run_id}/attempts/{routed.attempt}/jobs", "jobs")
    return Receipt(routed.run_id, routed.head, routed.inherited_run_id, routed.base, sorted(paths or []),
                   skipped_jobs(jobs))


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    commands = parser.add_subparsers(dest="command", required=True)
    write = commands.add_parser("write", help="validate the inherited run and write this run's receipt")
    write.add_argument("--repository", required=True)
    write.add_argument("--run-id", type=int, required=True)
    write.add_argument("--attempt", type=int, required=True)
    write.add_argument("--base", required=True)
    write.add_argument("--head", required=True)
    write.add_argument("--inherited-run", type=int, required=True)
    write.add_argument("--output", type=Path, required=True)
    args = parser.parse_args(argv)

    routed = RoutedRun(args.repository, args.run_id, args.attempt, args.base, args.head, args.inherited_run)
    try:
        receipt = build_receipt(routed, lambda path: gh_api.get_json(path, ReceiptError))
    except ReceiptError as exc:
        print(f"::error::{exc}", file=sys.stderr)
        return 1
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(receipt.to_json(), encoding="utf-8")
    print(f"Routed run {receipt.run_id} inherits run {receipt.inherited_run_id} at {receipt.inherited_sha[:12]} "
          f"for {len(receipt.inherited_jobs)} skipped job(s) over {len(receipt.changed_paths)} changed path(s).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
