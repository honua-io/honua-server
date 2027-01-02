#!/usr/bin/env python3
"""Read the client lane manifest and check that every lane runs nightly and gates its shards.

The manifest docker/client-compat/lanes.json names every Docker client lane.
Commands:
  matrix        print the nightly lane matrix (every lane) as JSON
  pull-request  print the lanes a pull request runs as JSON, joined by commas per job: the routed
                protocol shards' client lanes, unless the change cannot reach the server image,
                plus every lane whose own or shared sources the change touches
  client-lanes  print the comma-separated client_lane values of the named lanes
  shard-results write each protocol shard's client-lane outcomes from staged evidence
  check         fail when compose.yml, the manifest, .github/ci-shards.json and
                expected-pairs.json disagree: a lane missing from the nightly or
                expected-pairs.json is a failure, not a silent gap
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path
from typing import NamedTuple

ROOT = Path(__file__).resolve().parents[2]
MANIFEST = ROOT / "docker/client-compat/lanes.json"
COMPOSE = ROOT / "docker/client-compat/compose.yml"
SHARDS = ROOT / ".github/ci-shards.json"
EXPECTED_PAIRS = ROOT / "tests/baselines/client-compat/expected-pairs.json"
MATRIX_PROFILE = "matrix"
LANES_PER_JOB = 6
SERVICE = re.compile(r"^  (?P<name>[a-z0-9-]+):\n(?P<body>(?:    .*\n|\n)*)", re.MULTILINE)
PROFILES = re.compile(r"^    profiles: \[(?P<profiles>[^\]]*)\]", re.MULTILINE)


def load_manifest(path: Path = MANIFEST) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def load_lanes(path: Path = MANIFEST) -> dict[str, dict]:
    lanes = load_manifest(path)["lanes"]
    if not isinstance(lanes, dict) or not lanes:
        raise ValueError(f"{path}: lanes must be a nonempty object")
    return lanes


def client_lane_of(lanes: dict[str, dict]) -> dict[str, str]:
    return {lane: entry["client_lane"] for lane, entry in lanes.items()}


def compose_matrix_services(text: str) -> set[str]:
    services = set()
    for match in SERVICE.finditer(text):
        profiles = PROFILES.search(match.group("body"))
        if profiles and f'"{MATRIX_PROFILE}"' in profiles.group("profiles"):
            services.add(match.group("name"))
    return services


def shard_client_lanes(shards: dict) -> dict[str, list[str]]:
    return {shard["name"]: shard["client_lanes"] for shard in shards["shards"] if shard.get("client_lanes")}


class LaneCheckInputs(NamedTuple):
    compose_text: str
    shards: dict
    expected_pairs: list[dict]


def load_expected_pairs(path: Path = EXPECTED_PAIRS) -> list[dict]:
    pairs = json.loads(path.read_text(encoding="utf-8")).get("expected_pairs")
    if not isinstance(pairs, list):
        raise ValueError(f"{path}: expected_pairs must be a list")
    return pairs


def _lane_entry_problems(lanes: dict[str, dict]) -> list[str]:
    found = []
    for lane, entry in sorted(lanes.items()):
        if not isinstance(entry.get("client_lane"), str) or not entry["client_lane"]:
            found.append(f"lane '{lane}' has no client_lane")
        if not isinstance(entry.get("paths"), list) or not entry["paths"]:
            found.append(f"lane '{lane}' needs its source paths, so a change to it runs it")
        allowance = entry.get("skip_allowance")
        if not isinstance(allowance, int) or isinstance(allowance, bool) or allowance < 0:
            found.append(f"lane '{lane}' needs a nonnegative integer skip_allowance")
    client_lanes = list(client_lane_of(lanes).values())
    if len(client_lanes) != len(set(client_lanes)):
        found.append("two lanes share a client_lane; envelopes would be attributed to the wrong lane")
    return found


def _shard_lane_problems(lanes: dict[str, dict], shards: dict) -> list[str]:
    return [
        f"shard '{shard}' names client lane '{lane}', which lanes.json does not define"
        for shard, shard_lanes in sorted(shard_client_lanes(shards).items())
        for lane in shard_lanes
        if lane not in lanes
    ]


def _expected_pair_problems(lanes: dict[str, dict], expected_pairs: list[dict]) -> list[str]:
    covered = {
        entry["client_lane"]
        for entry in expected_pairs
        if isinstance(entry, dict) and isinstance(entry.get("client_lane"), str) and entry["client_lane"]
    }
    found = []
    for lane, entry in sorted(lanes.items()):
        client_lane = entry.get("client_lane")
        if isinstance(client_lane, str) and client_lane and client_lane not in covered:
            found.append(f"lane '{lane}' (client_lane '{client_lane}') has no entries in expected-pairs.json")
    return found


def problems(lanes: dict[str, dict], inputs: LaneCheckInputs) -> list[str]:
    found = []
    services = compose_matrix_services(inputs.compose_text)
    for service in sorted(services - set(lanes)):
        found.append(f"compose service '{service}' has the matrix profile but is not in lanes.json, so the nightly skips it")
    for lane in sorted(set(lanes) - services):
        found.append(f"lanes.json lane '{lane}' has no compose service with the matrix profile")
    found.extend(_lane_entry_problems(lanes))
    found.extend(_shard_lane_problems(lanes, inputs.shards))
    found.extend(_expected_pair_problems(lanes, inputs.expected_pairs))
    return found


def lanes_touched(manifest: dict, changed_files: list[str]) -> list[str]:
    def touches(prefixes: list[str]) -> bool:
        return any(path.startswith(prefix) for path in changed_files for prefix in prefixes)

    if touches(manifest.get("shared_paths", [])):
        return list(manifest["lanes"])
    return [lane for lane, entry in manifest["lanes"].items() if touches(entry.get("paths", []))]


def pull_request_lanes(manifest: dict, routed: list[str], changed_files: list[str]) -> list[str]:
    if not reaches_server_image(manifest, changed_files):
        routed = []
    selected = set(routed + lanes_touched(manifest, changed_files))
    return [lane for lane in manifest["lanes"] if lane in selected]


def reaches_server_image(manifest: dict, changed_files: list[str]) -> bool:
    outside = tuple(manifest["paths_outside_server_image"])
    return not changed_files or any(not path.startswith(outside) for path in changed_files)


def lanes_by_job(lanes: list[str]) -> list[str]:
    return [",".join(lanes[start:start + LANES_PER_JOB]) for start in range(0, len(lanes), LANES_PER_JOB)]


def lane_outcome(lane_dir: Path) -> dict:
    totals = {"passed": 0, "failed": 0, "skipped": 0}
    envelopes = sorted(lane_dir.rglob("*.cert.json")) if lane_dir.is_dir() else []
    for path in envelopes:
        summary = json.loads(path.read_text(encoding="utf-8")).get("summary") or {}
        for key in totals:
            totals[key] += int(summary.get(key, 0))
    if not lane_dir.is_dir():
        verdict = "not-run"
    elif (lane_dir / "lane-exit-code.txt").exists() or not envelopes or totals["failed"]:
        verdict = "fail"
    else:
        verdict = "pass"
    return {"verdict": verdict, "envelopes": len(envelopes), **totals}


def shard_results(staged: Path, shards: dict) -> dict[str, dict[str, dict]]:
    return {shard: {lane: lane_outcome(staged / lane) for lane in shard_lanes}
            for shard, shard_lanes in sorted(shard_client_lanes(shards).items())}


def shard_results_markdown(results: dict[str, dict[str, dict]]) -> str:
    lines = ["## Client lanes by protocol shard", "",
             "| Shard | Lane | Verdict | Passed | Failed | Skipped |", "|---|---|---|---:|---:|---:|"]
    for shard, lanes in results.items():
        for lane, outcome in lanes.items():
            lines.append(f"| {shard} | {lane} | {outcome['verdict']} | {outcome['passed']} | "
                         f"{outcome['failed']} | {outcome['skipped']} |")
    return "\n".join(lines) + "\n"


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("matrix")
    pull_request = sub.add_parser("pull-request")
    pull_request.add_argument("--routed", required=True, help="JSON array of lanes the routed protocol shards name")
    pull_request.add_argument("--changed-files", type=Path, required=True, help="file listing changed paths, one per line")
    selected = sub.add_parser("client-lanes")
    selected.add_argument("lanes", help="comma-separated lane names")
    results = sub.add_parser("shard-results")
    results.add_argument("staged", type=Path, help="staged evidence root with one directory per lane")
    results.add_argument("--json", type=Path, required=True)
    results.add_argument("--markdown", type=Path, required=True)
    sub.add_parser("check")
    return parser


def print_matrix(args: argparse.Namespace, lanes: dict[str, dict]) -> int:
    print(json.dumps(sorted(lanes), separators=(",", ":")))
    return 0


def print_pull_request_lanes(args: argparse.Namespace, lanes: dict[str, dict]) -> int:
    changed = [line.strip() for line in args.changed_files.read_text(encoding="utf-8").splitlines() if line.strip()]
    selected = pull_request_lanes(load_manifest(), json.loads(args.routed), changed)
    print(json.dumps(lanes_by_job(selected), separators=(",", ":")))
    return 0


def print_client_lanes(args: argparse.Namespace, lanes: dict[str, dict]) -> int:
    names = [name for name in args.lanes.split(",") if name]
    unknown = [name for name in names if name not in lanes]
    if unknown:
        print(f"::error::Unknown client lane(s): {', '.join(unknown)}; known: {', '.join(sorted(lanes))}", file=sys.stderr)
        return 1
    print(",".join(lanes[name]["client_lane"] for name in names))
    return 0


def write_shard_results(args: argparse.Namespace, lanes: dict[str, dict]) -> int:
    outcomes = shard_results(args.staged, json.loads(SHARDS.read_text(encoding="utf-8")))
    args.json.parent.mkdir(parents=True, exist_ok=True)
    args.json.write_text(json.dumps(outcomes, indent=2) + "\n", encoding="utf-8")
    args.markdown.write_text(shard_results_markdown(outcomes), encoding="utf-8")
    return 0


def check(args: argparse.Namespace, lanes: dict[str, dict]) -> int:
    inputs = LaneCheckInputs(
        compose_text=COMPOSE.read_text(encoding="utf-8"),
        shards=json.loads(SHARDS.read_text(encoding="utf-8")),
        expected_pairs=load_expected_pairs(),
    )
    found = problems(lanes, inputs)
    for problem in found:
        print(f"::error::{problem}", file=sys.stderr)
    return 1 if found else 0


COMMANDS = {
    "matrix": print_matrix,
    "pull-request": print_pull_request_lanes,
    "client-lanes": print_client_lanes,
    "shard-results": write_shard_results,
    "check": check,
}


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    return COMMANDS[args.command](args, load_lanes())

if __name__ == "__main__":
    sys.exit(main())
