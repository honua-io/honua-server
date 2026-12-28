#!/usr/bin/env python3
"""Fail-closed ratchet ensuring RequiredEnvironment*Fact switches are wired into CI.

Scans tests/dotnet/**/*.cs for [RequiredEnvironmentFact(...)] and
[RequiredEnvironmentVariablesFact(...)], resolves same-file const string identifiers,
and fails if a new switch appears in no workflow/action/CI script or if an allowlisted
switch has been wired into CI (stale ratchet entry).
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

DEFAULT_SCHEMA = "honua.required-env-switches-allowlist/v1"
DEFAULT_ALLOWLIST = Path("scripts/ci/required-env-switches-allowlist.v1.json")
ATTR_RE = re.compile(r"\[RequiredEnvironment(?:Variables)?Fact\(([^]]*)\)\]")
CONST_RE = re.compile(r'\bconst\s+string\s+(\w+)\s*=\s*"([^"]+)"')
SKIP_REASON_RE = re.compile(r'skipReason\s*:\s*"[^"]*"')
ENV_NAME_RE = re.compile(r"[A-Z][A-Z0-9_]{3,}\Z")


def discover_switches(repo_root: Path) -> dict[str, list[str]]:
    """Return mapping of env switch name -> sorted repo-relative source files."""
    tests_dir = repo_root / "tests/dotnet"
    if not tests_dir.is_dir():
        return {}
    switches: dict[str, set[str]] = {}
    for path in sorted(tests_dir.rglob("*.cs")):
        text = path.read_text(encoding="utf-8", errors="ignore")
        if "RequiredEnvironment" not in text:
            continue
        rel = path.relative_to(repo_root).as_posix()
        consts = dict(CONST_RE.findall(text))
        for name in _extract_from_text(text, consts):
            switches.setdefault(name, set()).add(rel)
    return {name: sorted(files) for name, files in sorted(switches.items())}


def _extract_from_text(text: str, consts: dict[str, str]) -> list[str]:
    names: list[str] = []
    for match in ATTR_RE.finditer(text):
        cleaned = SKIP_REASON_RE.sub("", match.group(1))
        for raw_token in cleaned.split(","):
            token = raw_token.strip()
            if not token:
                continue
            value = token[1:-1] if len(token) >= 2 and token[0] == '"' == token[-1] else consts.get(token, "")
            if ENV_NAME_RE.fullmatch(value):
                names.append(value)
    return names


def _strip_comments(text: str) -> str:
    return "\n".join(line for line in text.splitlines() if not line.lstrip().startswith("#"))


def _ci_corpus(repo_root: Path) -> str:
    chunks: list[str] = []
    sources = (
        (".github/workflows", "*.y*ml"),
        (".github/actions", "*.y*ml"),
        ("scripts/ci", "*.sh"),
    )
    for rel_dir, glob in sources:
        directory = repo_root / rel_dir
        if not directory.is_dir():
            continue
        for path in directory.rglob(glob):
            if path.is_file():
                chunks.append(_strip_comments(path.read_text(encoding="utf-8", errors="ignore")))
    return "\n".join(chunks)


def load_allowlist(path: Path) -> set[str]:
    """Load unwired_switches keys from the ratchet allowlist."""
    data = json.loads(path.read_text(encoding="utf-8"))
    if data.get("schema") != DEFAULT_SCHEMA:
        raise ValueError(f"Unexpected schema {data.get('schema')!r}; expected {DEFAULT_SCHEMA!r}.")
    unwired = data.get("unwired_switches")
    if not isinstance(unwired, dict):
        raise ValueError("Allowlist key 'unwired_switches' must be a JSON object.")
    return set(unwired)


def check_repo(repo_root: Path, allowlist_path: Path) -> tuple[bool, list[str]]:
    """Verify every RequiredEnvironment*Fact switch is wired into CI or allowlisted."""
    discovered = discover_switches(repo_root)
    if not discovered:
        return False, ["No RequiredEnvironment*Fact switches discovered under tests/dotnet/."]
    allowlisted = load_allowlist(allowlist_path)
    corpus = _ci_corpus(repo_root)
    unwired = {name for name in discovered if name not in corpus}
    new_unwired = sorted(unwired - allowlisted)
    stale = sorted(allowlisted - unwired)
    errors: list[str] = []
    if new_unwired:
        errors.append("Required environment switch(es) referenced by tests but in no CI job:")
        errors.extend(f"  - {name} ({', '.join(discovered[name])})" for name in new_unwired)
    if stale:
        errors.append("Stale required-env-switches allowlist entries (now wired or removed):")
        errors.extend(f"  - {name}" for name in stale)
    summary = (
        f"Checked {len(discovered)} required env switch(es): "
        f"{len(discovered) - len(unwired)} wired, {len(unwired)} allowlisted/unwired."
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
