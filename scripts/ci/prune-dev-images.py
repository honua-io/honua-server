#!/usr/bin/env python3
"""Delete dev-<sha7> images older than the retention window from the GHCR package.

dev-image.yml publishes `dev-<sha7>` (index) and `dev-<sha7>-<arch>` for each green trunk merge.
A package version is pruned only when every tag it carries is such a dev tag and it was last
updated before the window. The newest published dev index is always kept, so a quiet week never
leaves the dev stack without one. So is every image that the SDK conformance suite has ever pinned, because an SDK
repository runs the suite at an older commit until it moves its own pin. Untagged versions are never touched: they may belong to nightly indexes.
"""

from __future__ import annotations

import argparse
import datetime as dt
import re
import subprocess
import sys
from collections.abc import Callable, Collection, Iterable
from pathlib import Path

import gh_api

DEV_TAG = re.compile(r"dev-(?P<sha7>[0-9a-f]{7})(?P<arch>-(?:amd64|arm64))?\Z")
RETENTION = dt.timedelta(days=7)
REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
SUITE_LOCK = "tests/sdk-conformance/server.lock.json"
PINNED_IMAGE = re.compile(r'"serverImage":\s*"[^"]*@(sha256:[0-9a-f]{64})"')


class PruneError(RuntimeError):
    pass


def tags(version: dict) -> list[str]:
    return list(((version.get("metadata") or {}).get("container") or {}).get("tags") or [])


def dev_sha7(version: dict) -> str | None:
    """The sha7 of a version whose tags are all dev tags of one sha, else None."""
    matches = [DEV_TAG.fullmatch(tag) for tag in tags(version)]
    shas = {match["sha7"] for match in matches if match}
    return shas.pop() if matches and all(matches) and len(shas) == 1 else None


def updated(version: dict) -> dt.datetime:
    return dt.datetime.fromisoformat(str(version["updated_at"]).replace("Z", "+00:00"))


def pinned_digests(repository: Path = REPOSITORY_ROOT) -> set[str]:
    """The digest of every server image in the history of the suite's lock file. Needs a checkout with full history."""
    history = subprocess.run(
        ["git", "-C", str(repository), "log", "--patch", "--format=", "--", SUITE_LOCK],
        capture_output=True, text=True, check=False)
    shallow = subprocess.run(
        ["git", "-C", str(repository), "rev-parse", "--is-shallow-repository"], capture_output=True, text=True, check=False)
    digests = set(PINNED_IMAGE.findall(history.stdout))
    if history.returncode or shallow.stdout.strip() != "false" or not digests:
        raise PruneError(f"cannot tell which images {SUITE_LOCK} has pinned: {history.stderr.strip() or 'incomplete history'}")
    return digests


def prunable(versions: Iterable[dict], now: dt.datetime, retention: dt.timedelta = RETENTION,
             pinned: Collection[str] = ()) -> list[dict]:
    dev = [version for version in versions if dev_sha7(version)]
    if not dev:
        return []
    indexes = [version for version in dev if any(not DEV_TAG.fullmatch(tag)["arch"] for tag in tags(version))]
    kept = {dev_sha7(version) for version in dev if version.get("name") in pinned}
    kept.add(dev_sha7(max(indexes or dev, key=updated)))
    return [version for version in dev if dev_sha7(version) not in kept and now - updated(version) > retention]


def main(argv: list[str] | None = None,
         delete: Callable[[str], object] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--org", required=True)
    parser.add_argument("--package", required=True)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args(argv)

    base = f"orgs/{args.org}/packages/container/{args.package}/versions"
    versions = list(gh_api.Listing(lambda path: gh_api.get_json(path, PruneError), PruneError).pages(base))
    expired = prunable(versions, dt.datetime.now(dt.timezone.utc), pinned=pinned_digests())
    remove = delete or (lambda path: gh_api.gh_api(["--method", "DELETE", path]))
    failures = []
    for version in expired:
        label = f"{version['id']} ({', '.join(tags(version))}, updated {version['updated_at']})"
        if args.dry_run:
            print(f"would delete {label}")
            continue
        result = remove(f"{base}/{version['id']}")
        if getattr(result, "returncode", 0) != 0:
            failures.append(f"{label}: {gh_api.failure_detail(result)}")
        else:
            print(f"deleted {label}")
    print(f"{len(expired)} dev image version(s) older than {RETENTION.days} days of {len(versions)} read.")
    for failure in failures:
        print(f"::error::could not delete {failure}", file=sys.stderr)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
