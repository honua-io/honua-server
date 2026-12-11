#!/usr/bin/env python3
"""Fail when a tracked file carries more competitor names than its committed baseline allows."""

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
from typing import NamedTuple

POLICY_PATH = Path(__file__).with_name("competitor-terms.v1.json")
BASELINE_PATH = Path(__file__).with_name("competitor-terms-baseline.v1.json")


class Policy(NamedTuple):
    terms: list
    allowed: re.Pattern
    excluded: set
    prescreen: tuple


def load_policy(path):
    policy = json.loads(path.read_text(encoding="utf-8"))
    if policy.get("version") != 1:
        raise ValueError("Expected a version 1 competitor-terms policy")
    terms = [(term["id"], re.compile(term["pattern"], re.IGNORECASE)) for term in policy["terms"]]
    prescreen = tuple(fragment.lower() for fragment in policy["prescreen"])
    allowed = re.compile("|".join(f"(?:{entry['pattern']})" for entry in policy["allowed"]), re.IGNORECASE)
    return Policy(terms, allowed, set(policy.get("excludedPaths", [])), prescreen)


def load_baseline(path):
    if not path.exists():
        return {}
    baseline = json.loads(path.read_text(encoding="utf-8"))
    if baseline.get("version") != 1 or not isinstance(baseline.get("files"), dict):
        raise ValueError("Expected a version 1 competitor-terms baseline")
    return baseline["files"]


def tracked_files(root):
    listing = subprocess.run(["git", "-C", str(root), "ls-files", "-z"], check=True, capture_output=True).stdout
    return [name for name in listing.decode("utf-8").split("\0") if name]


def find_hits(text, terms, allowed):
    hits = []
    for number, line in enumerate(text.splitlines(), start=1):
        remaining = allowed.sub(lambda match: " " * len(match.group(0)), line)
        for term_id, pattern in terms:
            hits.extend((number, term_id, match.group(0)) for match in pattern.finditer(remaining))
    return hits


def scan(root, policy):
    results = {}
    for name in tracked_files(root):
        if name in policy.excluded:
            continue
        path = root / name
        if not path.is_file() or path.is_symlink():
            continue
        data = path.read_bytes()
        if b"\0" in data[:8192]:
            continue
        text = data.decode("utf-8", errors="replace")
        lowered = text.lower()
        if not any(fragment in lowered for fragment in policy.prescreen):
            continue
        hits = find_hits(text, policy.terms, policy.allowed)
        if hits:
            results[name] = hits
    return results


def regressions(results, baseline):
    return {name: hits for name, hits in results.items() if len(hits) > int(baseline.get(name, 0))}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path.cwd())
    parser.add_argument("--policy", type=Path, default=POLICY_PATH)
    parser.add_argument("--baseline", type=Path, default=BASELINE_PATH)
    parser.add_argument("--write-baseline", action="store_true",
                        help="record current counts; only ever to lower them after a cleanup")
    arguments = parser.parse_args(argv)

    results = scan(arguments.root.resolve(), load_policy(arguments.policy))
    if arguments.write_baseline:
        files = {name: len(hits) for name, hits in sorted(results.items())}
        arguments.baseline.write_text(json.dumps({"version": 1, "files": files}, indent=2) + "\n", encoding="utf-8")
        print(f"Wrote {arguments.baseline} ({sum(files.values())} known uses in {len(files)} files)")
        return 0

    baseline = load_baseline(arguments.baseline)
    failures = regressions(results, baseline)
    for name, hits in sorted(failures.items()):
        allowance = int(baseline.get(name, 0))
        print(f"{name}: {len(hits)} competitor name(s), baseline allows {allowance}")
        for number, term_id, text in hits:
            print(f"  {name}:{number}: '{text}' ({term_id})")
    lowered = sorted(name for name, count in baseline.items() if len(results.get(name, [])) < int(count))
    if lowered:
        print(f"{len(lowered)} file(s) are below their baseline; lower it with --write-baseline.")
    if failures:
        print("Use the neutral name (MVT, the GL style specification, GSR). Wire identifiers and package "
              "names belong in the policy's allowed list.")
        return 1
    print(f"Competitor terms: no new uses ({sum(len(h) for h in results.values())} known uses remain).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
