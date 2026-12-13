#!/usr/bin/env python3
"""Name the shards PR Gate deferred to trunk for the merges of one trunk push.

PR Gate runs at most its cap of affected shards within its time budget and names every other
affected shard under `deferred_to_trunk`. That selection is a pure function of the merge's diff and
the shard map, so trunk repeats it for each first-parent commit the push adds, with PR Gate's own
router, cap and time budget, and trunk-affected.yml runs the union right after the merge.
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Callable, Sequence

ROOT = Path(__file__).resolve().parents[2]
PR_GATE = ROOT / ".github/workflows/pr-gate.yml"
ROUTER = ROOT / "scripts/ci/compute-affected-shards.py"
NULL_SHA = "0" * 40
CAP_PATTERN = re.compile(r"^\s*AFFECTED_SHARDS_CAP:\s*'?(\d+)'?\s*$", re.MULTILINE)

Selector = Callable[[str], list[str]]


def pr_gate_cap(workflow: Path = PR_GATE) -> int:
    match = CAP_PATTERN.search(workflow.read_text(encoding="utf-8"))
    if match is None:
        raise ValueError(f"{workflow} declares no AFFECTED_SHARDS_CAP")
    return int(match.group(1))


def git(*args: str) -> str:
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def is_ancestor(base: str, head: str) -> bool:
    return subprocess.run(["git", "merge-base", "--is-ancestor", base, head], cwd=ROOT,
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0


def pushed_merges(before: str, after: str) -> list[str]:
    """First-parent commits the push added, oldest first; one merge each, as PR Gate saw it."""
    if before and before != NULL_SHA and is_ancestor(before, after):
        listed = git("rev-list", "--first-parent", "--reverse", f"{before}..{after}")
        return listed.split() if listed else []
    return [after]


def router_deferrals(cap: int) -> Selector:
    def deferred(commit: str) -> list[str]:
        with tempfile.TemporaryDirectory() as scratch:
            receipt = Path(scratch) / "selection.json"
            subprocess.run(
                [sys.executable, str(ROUTER), "--cap", str(cap), "--time-budget",
                 "--base", f"{commit}^1", "--head", commit, "--json", str(receipt)],
                cwd=ROOT, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            result = json.loads(receipt.read_text(encoding="utf-8"))
        return [entry["name"] for entry in result["deferred_to_trunk"]]

    return deferred


def union_of_deferrals(merges: Sequence[str], deferred: Selector) -> list[str]:
    shards: dict[str, None] = {}
    for commit in merges:
        shards.update(dict.fromkeys(deferred(commit)))
    return list(shards)


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before", help="the push's previous trunk head (all zeros for none)")
    parser.add_argument("after", help="the pushed trunk head")
    args = parser.parse_args(argv)
    shards = union_of_deferrals(pushed_merges(args.before, args.after), router_deferrals(pr_gate_cap()))
    print(json.dumps(shards, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
