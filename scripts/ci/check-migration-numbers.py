#!/usr/bin/env python3
"""Preserve trusted migration hashes, admit only migrations that sort after every landed one, and admit a
contract step only when the expand migration it completes has been released (ADR-0093)."""

import argparse
import json
from pathlib import PurePosixPath
import re
import subprocess

# In the order the migration runner uses for two scripts with the same number.
DIRECTORIES = ("src/Honua.Server/Migrations", "src/Honua.Db/Postgres/Migrations")
CLAIM_ROOT = "eng/schema/migration-numbers"
NEWEST_MIGRATION = f"{CLAIM_ROOT}/newest.txt"
EXPAND_CONTRACT_BASELINE = "eng/schema/expand-contract-baseline.txt"
RELEASED_SCHEMAS = "eng/schema/released-schemas.v1.json"
FULL_COMMIT = re.compile(r"[0-9a-f]{40}")
IMAGE_DIGEST = re.compile(r"ghcr\.io/honua-io/honua-server@sha256:[0-9a-f]{64}")
CONTRACT_MARKER = re.compile(r"^[ \t]*--[ \t]*honua:contract-completes\b[^\n]*", re.IGNORECASE | re.MULTILINE)
COMPLETED_MIGRATION = re.compile(r"migration[ \t]*=[ \t]*(\d+_[A-Za-z0-9_-]+\.sql)[ \t]*$", re.IGNORECASE)


def git_paths(*arguments):
    return subprocess.check_output(["git", *arguments]).decode().rstrip("\0").split("\0")


def numbered(paths):
    result = {}
    for path in paths:
        item = PurePosixPath(path)
        match = re.fullmatch(r"(\d+)_.+\.sql", item.name)
        if str(item.parent) in DIRECTORIES and match:
            result.setdefault((str(item.parent), int(match[1])), []).append(path)
    return result


def changed_existing_pins(ancestor, head, trunk):
    root = "eng/schema/migration-hashes"
    inherited = set(git_paths("ls-tree", "-r", "--name-only", "-z", ancestor, "--", root))
    candidate = set(git_paths("ls-tree", "-r", "--name-only", "-z", head, "--", root))
    # Ignore pins added only on newer trunk, which a stale branch need not carry.
    # Any trunk pin present on the branch must retain its trusted contents.
    changed = git_paths("diff", "--no-renames", "--diff-filter=MDTT", "--name-only", "-z", trunk, head, "--", root)
    return sorted(path for path in changed if path and path in inherited | candidate)


def claim_names_these_paths(trunk, path, expected):
    """A reservation names the migration that may land; any other path still collides."""
    if PurePosixPath(path).suffix != ".txt":
        return False
    claimed = subprocess.run(["git", "show", f"{trunk}:{path}"], capture_output=True, text=True)
    return claimed.returncode == 0 and claimed.stdout == expected


def reserved_numbers(trunk):
    """Claim files reserve a number even when the SQL has not landed yet."""
    result = {}
    for path in git_paths("ls-tree", "-r", "--name-only", "-z", trunk, "--", CLAIM_ROOT):
        item = PurePosixPath(path)
        if not re.fullmatch(r"\d+\.txt", item.name):
            continue
        directory = str(item.relative_to(CLAIM_ROOT).parent)
        result.setdefault((directory, int(item.stem)), []).append(path)
    return result


def file_at(ref, path):
    """The file's text at a commit, or None when that commit does not carry it."""
    shown = subprocess.run(["git", "show", f"{ref}:{path}"], capture_output=True)
    return shown.stdout.decode("utf-8-sig") if shown.returncode == 0 else None


def commit_is_on(commit, trunk):
    return subprocess.run(["git", "merge-base", "--is-ancestor", commit, trunk], capture_output=True).returncode == 0


def released_revisions(ref, trunk):
    """Return the listed trunk commits, and what is wrong with the entries that are not one."""
    text = file_at(ref, RELEASED_SCHEMAS)
    if text is None:
        return [], []
    try:
        entries = [(release["release"], release["serverRevision"], release["serverImage"])
                   for release in json.loads(text)["releases"]]
    except (ValueError, LookupError, TypeError):
        return [], [f"{RELEASED_SCHEMAS}: every release needs release, serverRevision and serverImage"]
    problems = [f"{RELEASED_SCHEMAS}: {name} must name a full trunk commit and an image digest"
                for name, revision, image in entries
                if not (FULL_COMMIT.fullmatch(str(revision)) and IMAGE_DIGEST.fullmatch(str(image)) and commit_is_on(revision, trunk))]
    return ([], problems) if problems else ([revision for _, revision, _ in entries], [])


def unreleased_contract_steps(paths, head, trunk):
    """Judge steps by trunk's releases, so a pull request cannot declare its own expand step released."""
    revisions, _ = released_revisions(trunk, trunk)
    _, failures = released_revisions(head, trunk)
    for path in paths:
        markers = CONTRACT_MARKER.findall((file_at(head, path) or "").replace("\r\n", "\n"))
        if not markers:
            continue
        completed = COMPLETED_MIGRATION.search(markers[0]) if len(markers) == 1 else None
        if completed is None:
            failures.append(f"{path}: a contract step names exactly one migration: "
                            "-- honua:contract-completes migration=<file name of the released expand migration>")
            continue
        expand = f"{PurePosixPath(path).parent}/{completed[1]}"
        if not any(file_at(revision, expand) is not None for revision in revisions):
            failures.append(f"{path}: {expand} is not in any release listed in {RELEASED_SCHEMAS}. "
                            "Ship the contract step in a release after the one that ships its expand step.")
    return failures


def widened_baseline(head, trunk):
    trusted, candidate = (file_at(ref, EXPAND_CONTRACT_BASELINE) for ref in (trunk, head))
    if trusted is None or candidate is None:
        return []
    return sorted(set(candidate.splitlines()) - set(trusted.splitlines()))


def run_order(key):
    directory, number = key
    return number, DIRECTORIES.index(directory)


def out_of_order(additions, landed, head):
    """New installations run migrations by number, upgraded ones run what they lack last. Both orders must agree."""
    if not additions:
        return []
    failures = []
    newest_landed = max(landed, key=run_order, default=None)
    if newest_landed is not None:
        next_number = max(number for _, number in landed.keys() | additions.keys()) + 1
        failures = [f"{', '.join(paths)}: must sort after {', '.join(landed[newest_landed])}, which is already on trunk; "
                    f"next free number: {next_number:03d}. Renumber the new migration, its claim and its hash pin."
                    for key, paths in additions.items() if run_order(key) < run_order(newest_landed)]
    # Every new migration edits this one file, so of two pull requests that both passed, the second conflicts in Git.
    newest = max(additions[max(additions, key=run_order)])
    if file_at(head, NEWEST_MIGRATION) != newest + "\n":
        failures.append(f"Set {NEWEST_MIGRATION} to exactly {newest} followed by a newline")
    return failures


def check(base, head, trunk):
    ancestor = subprocess.check_output(["git", "merge-base", base, head], text=True).strip()
    additions = numbered(git_paths("diff", "--no-renames", "--diff-filter=A", "--name-only", "-z", ancestor, head, "--", *DIRECTORIES))
    existing = numbered(git_paths("ls-tree", "-r", "--name-only", "-z", trunk, "--", *DIRECTORIES))
    order_failures = out_of_order(additions, existing, head)
    for key, paths in reserved_numbers(trunk).items():
        existing.setdefault(key, []).extend(paths)
    failures = order_failures + unreleased_contract_steps(sorted(path for paths in additions.values() for path in paths), head, trunk)
    exempted = widened_baseline(head, trunk)
    if exempted:
        failures.append(f"{EXPAND_CONTRACT_BASELINE} is frozen; it cannot exempt: " + ", ".join(exempted))
    changed_pins = changed_existing_pins(ancestor, head, trunk)
    if changed_pins:
        failures.append("Existing migration hash pins are immutable: " + ", ".join(changed_pins))
    claims = git_paths("diff", "--no-renames", "--diff-filter=MDTT", "--name-only", "-z", ancestor, head, "--", CLAIM_ROOT)
    changed_claims = [path for path in claims if re.fullmatch(r"\d+\.txt", PurePosixPath(path).name)]
    if changed_claims:
        failures.append("Migration number claims are immutable: " + ", ".join(changed_claims))
    for (directory, number), paths in additions.items():
        # A shared number claim makes concurrent successful PRs conflict in Git
        # when one lands, even with non-strict branch protection.
        claim = f"{CLAIM_ROOT}/{directory}/{number:03d}.txt"
        expected = "\n".join(sorted(paths)) + "\n"
        actual = subprocess.run(["git", "show", f"{head}:{claim}"], capture_output=True, text=True)
        if actual.returncode or actual.stdout != expected:
            failures.append(f"Add {claim} containing exactly the new migration path followed by a newline: {', '.join(paths)}")
        collisions = [
            path for path in existing.get((directory, number), [])
            if not claim_names_these_paths(trunk, path, expected)
        ]
        if collisions or len(paths) > 1:
            next_number = max(value for _, value in existing.keys() | additions.keys()) + 1
            failures.append(
                f"{', '.join(paths)}: migration number {number:03d} is already used by "
                f"{', '.join(collisions or paths)}; next free number: {next_number:03d}. "
                "Renumber the new migration and its hash pin."
            )
    return failures


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", required=True)
    parser.add_argument("--head", default="HEAD")
    parser.add_argument("--trunk", default="origin/trunk")
    args = parser.parse_args()
    failures = check(args.base, args.head, args.trunk)
    for failure in failures:
        print(failure)
    return int(bool(failures))


if __name__ == "__main__":
    raise SystemExit(main())
