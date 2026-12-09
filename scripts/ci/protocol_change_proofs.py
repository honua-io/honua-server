#!/usr/bin/env python3
"""Select the proofs a protocol-facing pull request must run before merge.

The affected-shard ranking spends its cap on the shards that own the changed
tests. A change to a protocol adapter, layer naming, the catalog or the serving
path can still break tests no changed file names: the Admin shards request
layers through every protocol, the Python clients (GDAL/OGR, PySTAC and the
GeoServices clients) parse the protocol output, and the serving-format smoke
renders legends and tiles from a built image. Those proofs used to run only in
the trailing full matrix, after the merge.

`.github/protocol-change-proofs.json` declares, per protocol group, the path
prefixes that make a diff protocol-facing and the proofs that group requires.
This module turns a changed-file list into one plan:

  * `server_shards`: shard names compute-affected-shards.py ranks ahead of the
    rest of its selection;
  * `python_tests`: pytest paths under tests/python for 'PR Gate / Protocol
    client tests';
  * `serving_smoke`: whether the diff triggers the 'Protocol serving smoke'
    workflow, whose verdict PR Gate then requires: a serving-smoke group's
    paths, the map, the smoke workflow or the smoke script changed.

Usage:
  protocol_change_proofs.py [--changed-files PATH|-] [--base REV --head REV]
      [--github-output] [--json PATH]
  protocol_change_proofs.py --check
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
from pathlib import Path
from typing import Any, Iterable, NamedTuple, Sequence

CONTRACT = "honua.protocol-change-proofs/v1"
DEFAULT_MAP = ".github/protocol-change-proofs.json"
SHARD_MAP = ".github/ci-shards.json"
PYTHON_ROOT = "tests/python"
GROUP_FIELDS = ("name", "paths", "server_shards", "python_tests", "serving_smoke")
SERVING_SMOKE_SOURCES = (DEFAULT_MAP, ".github/workflows/protocol-serving-smoke.yml", "scripts/ci/smoke-serving-formats.sh")


class ProofMapError(ValueError):
    """The proof map is malformed or names a shard or test that does not exist."""


class ProofPlan(NamedTuple):
    """The proofs one diff requires; empty when it touches no protocol-facing path."""
    groups: list[str]
    server_shards: list[str]
    python_tests: list[str]
    serving_smoke: bool

    def to_json(self) -> dict[str, Any]:
        return {"contract": CONTRACT, **self._asdict()}


def repo_root() -> Path:
    return Path(__file__).resolve().parents[2]


def load_map(root: Path, path: str = DEFAULT_MAP) -> dict[str, Any]:
    proof_map = json.loads((root / path).read_text(encoding="utf-8"))
    if proof_map.get("contract") != CONTRACT:
        raise ProofMapError(f"{path} must declare contract {CONTRACT}")
    groups = proof_map.get("groups")
    if not isinstance(groups, list) or not groups:
        raise ProofMapError(f"{path} declares no groups")
    for group in groups:
        missing = [name for name in GROUP_FIELDS if name not in group]
        if missing:
            raise ProofMapError(f"group {group.get('name', '?')} is missing {', '.join(missing)}")
    return proof_map


def expand_python_tests(root: Path, patterns: Iterable[str]) -> list[str]:
    """Concrete pytest paths, sorted, with files under a selected directory folded into it."""
    python_root = root / PYTHON_ROOT
    paths: set[str] = set()
    for pattern in patterns:
        matches = sorted(python_root.glob(pattern))
        if not matches:
            raise ProofMapError(f"python test pattern {pattern} matches nothing under {PYTHON_ROOT}")
        paths.update(match.relative_to(python_root).as_posix() for match in matches)
    directories = {path for path in paths if (python_root / path).is_dir()}
    return sorted(path for path in paths
                  if not any(path.startswith(directory + "/") for directory in directories))


def plan(root: Path, proof_map: dict[str, Any], changed_files: Sequence[str]) -> ProofPlan:
    matched = [group for group in proof_map["groups"]
               if any(changed.startswith(tuple(group["paths"])) for changed in changed_files)]
    shards: list[str] = []
    for group in matched:
        shards.extend(name for name in group["server_shards"] if name not in shards)
    return ProofPlan(
        groups=[group["name"] for group in matched],
        server_shards=shards,
        python_tests=expand_python_tests(root, (p for group in matched for p in group["python_tests"])),
        serving_smoke=any(group["serving_smoke"] for group in matched)
        or any(changed in SERVING_SMOKE_SOURCES for changed in changed_files),
    )


def validate(root: Path, proof_map: dict[str, Any], shard_names: set[str]) -> list[str]:
    """Every problem with the map: unknown shards, empty patterns, missing source paths."""
    problems = []
    for group in proof_map["groups"]:
        name = group["name"]
        for shard in group["server_shards"]:
            if shard not in shard_names:
                problems.append(f"{name}: server shard {shard!r} is not in {SHARD_MAP}")
        for prefix in group["paths"]:
            if not any(root.glob(prefix.rstrip("/") + "*")):
                problems.append(f"{name}: path {prefix} matches nothing in the repository")
        try:
            expand_python_tests(root, group["python_tests"])
        except ProofMapError as error:
            problems.append(f"{name}: {error}")
    return problems


def git_changed_files(root: Path, base: str, head: str) -> list[str]:
    output = subprocess.run(["git", "diff", "--name-only", base, head], cwd=root,
                            check=True, capture_output=True, text=True).stdout
    return [line for line in output.splitlines() if line]


def read_changed_files(source: str) -> list[str]:
    text = sys.stdin.read() if source == "-" else Path(source).read_text(encoding="utf-8")
    return [line.strip() for line in text.splitlines() if line.strip()]


def append_github_output(proofs: ProofPlan) -> None:
    path = os.environ.get("GITHUB_OUTPUT")
    if not path:
        return
    with open(path, "a", encoding="utf-8") as handle:
        handle.write(f"groups={' '.join(proofs.groups)}\n")
        handle.write(f"python_tests={' '.join(proofs.python_tests)}\n")
        handle.write(f"serving_smoke={str(proofs.serving_smoke).lower()}\n")


def summary(proofs: ProofPlan) -> str:
    if not proofs.groups and not proofs.serving_smoke:
        return "### PR Gate / Protocol change proofs\n\nNo protocol, naming, catalog or serving path changed.\n"
    lines = [
        "### PR Gate / Protocol change proofs",
        "",
        f"- Groups: {', '.join(f'`{name}`' for name in proofs.groups)}",
        f"- Server shards ranked first: {', '.join(f'`{name}`' for name in proofs.server_shards) or 'none'}",
        f"- Python client tests: {', '.join(f'`{path}`' for path in proofs.python_tests) or 'none'}",
        f"- Serving format smoke: `{str(proofs.serving_smoke).lower()}`",
    ]
    return "\n".join(lines) + "\n"


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--changed-files", help="changed-file list ('-' for stdin) instead of git")
    parser.add_argument("--base", default="HEAD^1")
    parser.add_argument("--head", default="HEAD")
    parser.add_argument("--map", default=DEFAULT_MAP)
    parser.add_argument("--check", action="store_true", help="validate the map against the repository")
    parser.add_argument("--github-output", action="store_true")
    parser.add_argument("--json", dest="json_path")
    args = parser.parse_args(argv)

    root = repo_root()
    proof_map = load_map(root, args.map)
    if args.check:
        shard_map = json.loads((root / SHARD_MAP).read_text(encoding="utf-8"))
        problems = validate(root, proof_map, {shard["name"] for shard in shard_map["shards"]})
        for problem in problems:
            print(f"::error::{args.map}: {problem}", file=sys.stderr)
        return 1 if problems else 0

    changed = (read_changed_files(args.changed_files) if args.changed_files
               else git_changed_files(root, args.base, args.head))
    proofs = plan(root, proof_map, changed)
    if args.github_output:
        append_github_output(proofs)
    if args.json_path:
        Path(args.json_path).write_text(json.dumps(proofs.to_json(), indent=2) + "\n", encoding="utf-8")
    step_summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if step_summary:
        with open(step_summary, "a", encoding="utf-8") as handle:
            handle.write(summary(proofs))
    print(json.dumps(proofs.to_json(), indent=2))
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except ProofMapError as error:
        print(f"::error::protocol_change_proofs: {error}", file=sys.stderr)
        raise SystemExit(2)
