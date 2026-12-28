#!/usr/bin/env python3
"""Delete dev-<sha7> images older than the retention window from the GHCR package.

dev-image.yml publishes `dev-<sha7>` (index) and `dev-<sha7>-<arch>` for each green trunk merge.
A package version is pruned only when every tag it carries is such a dev tag and it was last
updated before the window. The newest published dev index is always kept, so a quiet week never
leaves the dev stack without one. Untagged versions are never touched: they may belong to nightly indexes.
"""

from __future__ import annotations

import argparse
import base64
import datetime as dt
import json
import re
import sys
from collections.abc import Callable, Iterable
from dataclasses import dataclass

import gh_api


@dataclass(frozen=True)
class PinnedImages:
    sha7s: frozenset[str] = frozenset()
    digests: frozenset[str] = frozenset()

DEV_TAG = re.compile(r"dev-(?P<sha7>[0-9a-f]{7})(?P<arch>-(?:amd64|arm64))?\Z")
HEX_SHA = re.compile(r"[0-9a-f]{7,40}\Z")
DIGEST = re.compile(r"sha256:[0-9a-f]{64}\Z")
CONFORMANCE_LOCK_PATH = "tests/sdk-conformance/server.lock.json"
RETENTION = dt.timedelta(days=7)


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


def _pinned_from_lock(document: object, ref: str) -> tuple[set[str], set[str]]:
    if not isinstance(document, dict):
        raise PruneError(f"{CONFORMANCE_LOCK_PATH} at {ref} is not a JSON object")
    sha7s: set[str] = set()
    digests: set[str] = set()
    commit = document.get("serverSourceCommit")
    if isinstance(commit, str) and HEX_SHA.fullmatch(commit.strip().lower()):
        sha7s.add(commit.strip().lower()[:7])
    image = document.get("serverImage")
    if isinstance(image, str) and "@" in image:
        digest = image.rsplit("@", 1)[1].strip().lower()
        if DIGEST.fullmatch(digest):
            digests.add(digest)
    return sha7s, digests


def read_pinned_images(
    get_json: Callable[[str], object],
    repo: str,
    lock_path: str = CONFORMANCE_LOCK_PATH,
) -> tuple[set[str], set[str]]:
    """Read every serverSourceCommit sha7 and image digest named in the conformance lock history."""
    commits = list(gh_api.Listing(get_json, PruneError).pages(f"repos/{repo}/commits?path={lock_path}"))
    if not commits:
        raise PruneError(f"cannot verify pinned conformance images: no commit history for {lock_path}")
    sha7s: set[str] = set()
    digests: set[str] = set()
    for index, entry in enumerate(commits):
        commit_sha = entry.get("sha") if isinstance(entry, dict) else None
        if not isinstance(commit_sha, str) or not HEX_SHA.fullmatch(commit_sha):
            raise PruneError(f"invalid commit entry while reading {lock_path} history")
        payload = get_json(f"repos/{repo}/contents/{lock_path}?ref={commit_sha}")
        if not isinstance(payload, dict) or payload.get("encoding") != "base64" or not isinstance(payload.get("content"), str):
            raise PruneError(f"unreadable {lock_path} at {commit_sha}")
        try:
            document = json.loads(base64.b64decode(payload["content"]).decode("utf-8"))
        except (ValueError, UnicodeDecodeError) as exc:
            raise PruneError(f"invalid JSON in {lock_path} at {commit_sha}: {exc}") from exc
        found_shas, found_digests = _pinned_from_lock(document, commit_sha)
        if index == 0 and not found_shas and not found_digests:
            raise PruneError(f"{CONFORMANCE_LOCK_PATH} at {commit_sha} names neither serverSourceCommit nor serverImage digest")
        sha7s.update(found_shas)
        digests.update(found_digests)
    return sha7s, digests


def prunable(
    versions: Iterable[dict],
    now: dt.datetime,
    pinned: PinnedImages | None = None,
) -> list[dict]:
    dev = [version for version in versions if dev_sha7(version)]
    if not dev:
        return []
    keep_digests = {digest.lower() for digest in (pinned.digests if pinned else ())}
    keep_shas = {sha[:7].lower() for sha in (pinned.sha7s if pinned else ())}
    keep_shas.update(dev_sha7(version) for version in dev if str(version.get("name", "")).lower() in keep_digests)
    indexes = [version for version in dev if any(not DEV_TAG.fullmatch(tag)["arch"] for tag in tags(version))]
    keep_shas.add(dev_sha7(max(indexes or dev, key=updated)))
    return [version for version in dev if dev_sha7(version) not in keep_shas and now - updated(version) > RETENTION]


def main(argv: list[str] | None = None,
         delete: Callable[[str], object] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--org", required=True)
    parser.add_argument("--package", required=True)
    parser.add_argument("--repo", default=None)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args(argv)

    repo = args.repo or f"{args.org}/{args.package}"
    get_json = lambda path: gh_api.get_json(path, PruneError)
    pinned_sha7s, pinned_digests = read_pinned_images(get_json, repo)
    pinned = PinnedImages(frozenset(pinned_sha7s), frozenset(pinned_digests))
    base = f"orgs/{args.org}/packages/container/{args.package}/versions"
    versions = list(gh_api.Listing(get_json, PruneError).pages(base))
    expired = prunable(versions, dt.datetime.now(dt.timezone.utc), pinned)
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
