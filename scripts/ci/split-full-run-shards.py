#!/usr/bin/env python3
"""Split a full-run server-test matrix between hosted runners and idle honua-light runners.

Reads the selected shard matrix file (test filters stay in that file) and writes
`hosted_include`, `light_include` and `light_max_parallel` to GITHUB_OUTPUT. Too few idle
runners, or a policy that sends nothing light, keeps the whole matrix hosted.
"""
import argparse
import json
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from shard_time_budget import light_runners, load_light_placement, place_light


def split(matrix, catalog, idle):
    placement = load_light_placement(catalog)
    runners = light_runners(placement, idle)
    target = catalog["shard_budget_policy"]["target_utilization"]
    hosted, light = place_light(matrix, placement, runners, target)
    return hosted, light, min(runners, len(light))


def summary(hosted, light, parallel, idle):
    hosted_minutes = sum(entry.get("dispatch_rank") or 0 for entry in hosted)
    light_minutes = sum(entry.get("dispatch_rank") or 0 for entry in light)
    return (f"Full-run shards: {len(hosted)} hosted ({hosted_minutes:.1f} measured minutes), "
            f"{len(light)} on honua-light ({light_minutes:.1f} measured minutes, "
            f"{parallel} of {idle} idle runners)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--catalog", type=Path, required=True)
    parser.add_argument("--matrix-file", type=Path, required=True)
    parser.add_argument("--idle", type=int, required=True)
    args = parser.parse_args()
    matrix = [{key: value for key, value in entry.items() if key != "filter"}
              for entry in json.loads(args.matrix_file.read_text())]
    hosted, light, parallel = split(matrix, json.loads(args.catalog.read_text()), args.idle)
    line = summary(hosted, light, parallel, args.idle)
    print(line)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as step_summary:
            step_summary.write(line + "\n")
    outputs = (f"hosted_include={json.dumps(hosted, separators=(',', ':'))}\n"
               f"light_include={json.dumps(light, separators=(',', ':'))}\n"
               f"light_max_parallel={max(parallel, 1)}\n")
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        output.write(outputs)


if __name__ == "__main__":
    main()
