#!/usr/bin/env python3
"""Fail-closed ratchet for JS/MJS/CJS and shell tests under scripts/ and .github/.

Discovers test files matching *.test.{js,mjs,cjs}, test-*.sh, *-test.sh, and *.test.sh,
checks each is referenced (directly or by glob) in CI workflows/actions/scripts, and
checks each wired test contains an assertion rather than only running a command.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

DEFAULT_SCHEMA = "honua.scripts-js-shell-tests-allowlist/v1"
DEFAULT_ALLOWLIST = Path("scripts/ci/scripts-js-shell-tests-allowlist.v1.json")
SKIP_PARTS = frozenset({"__pycache__", "node_modules", ".git"})
TEST_NAME_RE = re.compile(r"(?:\.test\.(?:js|mjs|cjs|sh)|^(?:test-.*|.*-test)\.sh)$")
ASSERT_RE = re.compile(r"\b(?:assert|expect|fail|die)\b|\b(?:exit|return)\s+[1-9]\d*\b")
GLOB_TOKEN_RE = re.compile(r"(?:scripts|\.github)/[A-Za-z0-9_./*-]*\*[A-Za-z0-9_./*-]*")
TEST_GLOB_RE = re.compile(r"(?:\.test\.|test-|.*-test\.sh)")


def discover_test_files(repo_root: Path) -> list[str]:
    """Return sorted repo-relative paths of JS/MJS/CJS and shell test files."""
    found: list[str] = []
    for base in ("scripts", ".github"):
        base_dir = repo_root / base
        if not base_dir.is_dir():
            continue
        for path in base_dir.rglob("*"):
            if not path.is_file() or SKIP_PARTS.intersection(path.parts):
                continue
            if TEST_NAME_RE.search(path.name):
                found.append(path.relative_to(repo_root).as_posix())
    return sorted(found)


def _strip_comments(text: str) -> str:
    return "\n".join(line for line in text.splitlines() if not line.lstrip().startswith("#"))


def _glob_to_regex(pattern: str) -> re.Pattern[str]:
    parts = re.split(r"(\*\*|\*)", pattern)
    out = [
        ".*" if part == "**" else "[^/]*" if part == "*" else re.escape(part)
        for part in parts
    ]
    return re.compile("^" + "".join(out) + "$")


def _reference_corpus(repo_root: Path) -> tuple[str, list[re.Pattern[str]]]:
    chunks: list[str] = []
    patterns = (
        (".github/workflows", "*.y*ml"),
        (".github/actions", "*.y*ml"),
        ("scripts/ci", "*.sh"),
        ("scripts/conformance", "*.sh"),
        ("scripts/qualification", "*.sh"),
        ("scripts/docker", "*.sh"),
        ("scripts/security", "*.sh"),
    )
    for rel_dir, glob in patterns:
        directory = repo_root / rel_dir
        if not directory.is_dir():
            continue
        for path in directory.rglob(glob):
            if path.is_file() and not SKIP_PARTS.intersection(path.parts):
                chunks.append(_strip_comments(path.read_text(encoding="utf-8", errors="ignore")))
    corpus = "\n".join(chunks)
    globs = [
        _glob_to_regex(g)
        for g in sorted(set(GLOB_TOKEN_RE.findall(corpus)))
        if TEST_GLOB_RE.search(g)
    ]
    return corpus, globs


def is_referenced(rel_path: str, corpus: str, globs: list[re.Pattern[str]]) -> bool:
    """Return True when rel_path is referenced directly or by a test-file glob."""
    return rel_path in corpus or any(pattern.match(rel_path) for pattern in globs)


def has_assertion(path: Path) -> bool:
    """Return True when the test file contains an explicit assertion or non-zero exit."""
    text = path.read_text(encoding="utf-8", errors="ignore")
    return ASSERT_RE.search(text) is not None


def load_allowlist(path: Path) -> tuple[set[str], set[str]]:
    """Load non_test_files and unwired_tests keys from the ratchet allowlist."""
    data = json.loads(path.read_text(encoding="utf-8"))
    if data.get("schema") != DEFAULT_SCHEMA:
        raise ValueError(f"Unexpected schema {data.get('schema')!r}; expected {DEFAULT_SCHEMA!r}.")
    non_test = data.get("non_test_files")
    unwired = data.get("unwired_tests")
    if not isinstance(non_test, dict) or not isinstance(unwired, dict):
        raise ValueError("Allowlist keys 'non_test_files' and 'unwired_tests' must be objects.")
    return set(non_test), set(unwired)


def _format_errors(groups: list[tuple[str, list[str]]]) -> list[str]:
    lines: list[str] = []
    for title, items in groups:
        if items:
            lines.append(title)
            lines.extend(f"  - {item}" for item in items)
    return lines


def check_repo(repo_root: Path, allowlist_path: Path) -> tuple[bool, list[str]]:
    """Validate JS/MJS/CJS and shell test wiring and assertions against the allowlist."""
    discovered = discover_test_files(repo_root)
    if not discovered:
        return False, ["No JS/MJS/CJS or shell test files discovered under scripts/ or .github/."]
    non_test, unwired_allowed = load_allowlist(allowlist_path)
    corpus, globs = _reference_corpus(repo_root)
    dead = {p for p in discovered if not is_referenced(p, corpus, globs)}
    new_dead = sorted(dead - non_test - unwired_allowed)
    stale_unwired = sorted(unwired_allowed - dead)
    stale_non_test = sorted(non_test - set(discovered))
    no_assert = sorted(
        p for p in discovered if p not in non_test and not has_assertion(repo_root / p)
    )
    errors = _format_errors([
        ("Unreferenced JS/shell test file(s) not on allowlist:", new_dead),
        ("Stale unwired_tests allowlist entries (now wired or deleted):", stale_unwired),
        ("Stale non_test_files allowlist entries (deleted):", stale_non_test),
        ("JS/shell test file(s) without an obvious assertion or failure exit:", no_assert),
    ])
    summary = (
        f"Checked {len(discovered)} JS/shell test file(s): "
        f"{len(discovered) - len(dead)} wired, {len(dead)} unreferenced "
        f"({len(unwired_allowed)} ratcheted, {len(non_test)} non-test/harness)."
    )
    return len(errors) == 0, [summary, *errors]


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[2])
    parser.add_argument("--allowlist", type=Path, default=None)
    args = parser.parse_args(argv)
    allowlist = args.allowlist or (args.repo_root / DEFAULT_ALLOWLIST)
    ok, lines = check_repo(args.repo_root, allowlist)
    stream = sys.stdout if ok else sys.stderr
    for line in lines:
        print(line, file=stream)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
