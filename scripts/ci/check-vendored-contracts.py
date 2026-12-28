#!/usr/bin/env python3
"""Verify SHA-256 checksums, completeness, and staleness of vendored cross-repo contracts."""
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import re
import sys
from pathlib import Path, PurePosixPath

SCHEMA = "honua.vendored-contracts/v1"
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
COMMIT_RE = re.compile(r"^[0-9a-f]{40}$")
DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
ALLOWED_OWNERS = {"producer", "honua-server"}
REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_MANIFEST = REPO_ROOT / "eng/contracts/vendored-contracts.v1.json"


def parse_safe_relpath(raw: object, label: str) -> str:
    if not isinstance(raw, str) or not raw or "\\" in raw:
        raise ValueError(f"{label}: path must be a non-empty POSIX relative string")
    if raw.startswith("/") or "\x00" in raw:
        raise ValueError(f"{label}: path must be relative: {raw!r}")
    parts = PurePosixPath(raw).parts
    if not parts or any(part in ("", ".", "..") for part in parts):
        raise ValueError(f"{label}: unsafe path segment in {raw!r}")
    return "/".join(parts)


def resolve_under_root(repo_root: Path, relpath: str) -> Path:
    root = repo_root.resolve()
    target = root / relpath
    if target.is_symlink():
        raise ValueError(f"{relpath}: symlinks are not allowed in vendored contract trees")
    resolved = target.resolve()
    try:
        resolved.relative_to(root)
    except ValueError as exc:
        raise ValueError(f"{relpath}: resolved path escapes repository root") from exc
    return resolved


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return digest.hexdigest()


def parse_iso_date(raw: object, label: str) -> dt.date:
    if not isinstance(raw, str) or not DATE_RE.match(raw):
        raise ValueError(f"{label}: pinnedAt must be YYYY-MM-DD, got {raw!r}")
    return dt.date.fromisoformat(raw)


def load_manifest(path: Path) -> dict:
    if not path.is_file():
        raise ValueError(f"manifest not found: {path}")
    data = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict) or data.get("schema") != SCHEMA:
        raise ValueError(f"manifest schema must be {SCHEMA!r}")
    groups = data.get("groups")
    if not isinstance(groups, list) or not groups:
        raise ValueError("manifest must declare a non-empty 'groups' list")
    return data


def _validate_group_meta(group: object, idx: int, today: dt.date) -> tuple[str, dt.date, list[str]]:
    if not isinstance(group, dict):
        raise ValueError(f"groups[{idx}]: entry must be an object")
    gid = group.get("id")
    if not isinstance(gid, str) or not gid.strip():
        raise ValueError(f"groups[{idx}]: missing non-empty 'id'")
    producer = group.get("producerRepository")
    if not isinstance(producer, str) or not producer.strip():
        raise ValueError(f"{gid}: missing non-empty 'producerRepository'")
    source_sha = group.get("sourceSha")
    if not isinstance(source_sha, str) or not COMMIT_RE.match(source_sha):
        raise ValueError(f"{gid}: 'sourceSha' must be a 40-char lowercase hex commit SHA")
    pinned_at = parse_iso_date(group.get("pinnedAt"), gid)
    max_age = group.get("maxAgeDays")
    if not isinstance(max_age, int) or isinstance(max_age, bool) or max_age <= 0:
        raise ValueError(f"{gid}: 'maxAgeDays' must be a positive integer")
    errors = [f"{gid}: pinnedAt {pinned_at.isoformat()} is in the future"] if pinned_at > today else []
    return gid, pinned_at, errors


def _check_group_staleness(group: dict, pinned_at: dt.date, today: dt.date) -> list[str]:
    gid = group["id"]
    max_age = group["maxAgeDays"]
    age_days = (today - pinned_at).days
    if age_days > max_age:
        return [f"{gid}: pin age {age_days}d exceeds maxAgeDays={max_age}"]
    return []


def _validate_exclusions(group: dict, gid: str) -> set[str]:
    raw_excl = group.get("excludedFiles", [])
    if not isinstance(raw_excl, list):
        raise ValueError(f"{gid}: 'excludedFiles' must be a list")
    excluded: set[str] = set()
    for idx, entry in enumerate(raw_excl):
        if not isinstance(entry, dict):
            raise ValueError(f"{gid}.excludedFiles[{idx}]: must be an object")
        rel = parse_safe_relpath(entry.get("path"), f"{gid}.excludedFiles[{idx}]")
        if not isinstance(entry.get("reason"), str) or not entry["reason"].strip():
            raise ValueError(f"{gid}.excludedFiles[{idx}]: missing 'reason'")
        excluded.add(rel)
    return excluded


def _check_single_entry(entry: object, tracked_roots: list[str], repo_root: Path) -> tuple[str | None, list[str]]:
    if not isinstance(entry, dict):
        raise ValueError("file entry must be an object")
    rel = parse_safe_relpath(entry.get("path"), "files[]")
    errors: list[str] = []
    if entry.get("owner") not in ALLOWED_OWNERS:
        errors.append(f"{rel} has invalid owner {entry.get('owner')!r}")
    expected = entry.get("sha256")
    if not isinstance(expected, str) or not SHA256_RE.match(expected):
        return rel, [*errors, f"{rel} has invalid sha256 {expected!r}"]
    if not any(rel == root or rel.startswith(root + "/") for root in tracked_roots):
        return rel, [*errors, f"{rel} lies outside trackedRoots"]
    target = resolve_under_root(repo_root, rel)
    if not target.is_file():
        return rel, [*errors, f"missing file {rel}"]
    actual = sha256_file(target)
    if actual != expected:
        errors.append(f"checksum drift in {rel} (expected {expected}, got {actual})")
    return rel, errors


def _find_unmanifested_files(
    tracked_roots: list[str],
    allowed: set[str],
    repo_root: Path,
) -> list[str]:
    errors: list[str] = []
    root_resolved = repo_root.resolve()
    for root_rel in tracked_roots:
        root_dir = resolve_under_root(repo_root, root_rel)
        if not root_dir.is_dir():
            errors.append(f"trackedRoot directory missing: {root_rel}")
            continue
        for candidate in sorted(root_dir.rglob("*")):
            if candidate.is_dir():
                continue
            rel = candidate.relative_to(root_resolved).as_posix()
            if candidate.is_symlink():
                errors.append(f"symlink forbidden inside trackedRoot: {rel}")
            elif rel not in allowed:
                errors.append(f"unmanifested file inside trackedRoot: {rel}")
    return errors


def _check_group_files(group: dict, gid: str, repo_root: Path) -> tuple[int, list[str]]:
    roots_raw = group.get("trackedRoots")
    if not isinstance(roots_raw, list) or not roots_raw:
        raise ValueError(f"{gid}: 'trackedRoots' must be a non-empty list")
    tracked_roots = [parse_safe_relpath(r, f"{gid}.trackedRoots") for r in roots_raw]
    files = group.get("files")
    if not isinstance(files, list) or not files:
        raise ValueError(f"{gid}: 'files' must be a non-empty list")
    excluded = _validate_exclusions(group, gid)
    manifested: set[str] = set()
    errors: list[str] = []
    for entry in files:
        rel, entry_errors = _check_single_entry(entry, tracked_roots, repo_root)
        if rel in manifested:
            errors.append(f"{gid}: duplicate manifest path {rel}")
            continue
        if rel is not None:
            manifested.add(rel)
        errors.extend(f"{gid}: {err}" for err in entry_errors)
    unmanifested = _find_unmanifested_files(tracked_roots, manifested | excluded, repo_root)
    errors.extend(f"{gid}: {err}" for err in unmanifested)
    return len(manifested), errors


def _run_verification(
    repo_root: Path,
    manifest_path: Path,
    day: dt.date,
) -> tuple[int, int, list[str], list[str]]:
    data = load_manifest(manifest_path)
    errors: list[str] = []
    stale_errors: list[str] = []
    seen_groups: set[str] = set()
    total_files = 0
    for idx, group in enumerate(data["groups"]):
        gid, pinned_at, meta_errors = _validate_group_meta(group, idx, day)
        if gid in seen_groups:
            errors.append(f"duplicate group id: {gid}")
            continue
        seen_groups.add(gid)
        errors.extend(meta_errors)
        stale_errors.extend(_check_group_staleness(group, pinned_at, day))
        count, file_errors = _check_group_files(group, gid, repo_root)
        total_files += count
        errors.extend(file_errors)
    return len(seen_groups), total_files, errors, stale_errors


def verify_checksums(
    repo_root: Path,
    manifest_path: Path,
    today: dt.date | None = None,
) -> tuple[int, int, list[str]]:
    groups, files, errors, _ = _run_verification(repo_root, manifest_path, today or dt.date.today())
    return groups, files, errors


def verify_with_staleness(
    repo_root: Path,
    manifest_path: Path,
    today: dt.date | None = None,
) -> tuple[int, int, list[str]]:
    groups, files, errors, stale_errors = _run_verification(
        repo_root, manifest_path, today or dt.date.today()
    )
    return groups, files, [*errors, *stale_errors]


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify vendored cross-repo contract manifests.")
    parser.add_argument("--repo-root", type=Path, default=REPO_ROOT)
    parser.add_argument("--manifest", type=Path, default=DEFAULT_MANIFEST)
    parser.add_argument("--check-staleness", action="store_true")
    args = parser.parse_args(argv)
    checker = verify_with_staleness if args.check_staleness else verify_checksums
    try:
        groups, files, errors = checker(args.repo_root, args.manifest)
    except (ValueError, OSError, json.JSONDecodeError) as exc:
        print(f"Vendored contracts FAIL: {exc}", file=sys.stderr)
        return 1
    if errors:
        print("Vendored contracts FAIL:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    mode = "checksums+staleness" if args.check_staleness else "checksums"
    print(f"Vendored contracts OK ({mode}): {groups} group(s), {files} file(s) verified.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
