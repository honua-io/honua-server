#!/usr/bin/env python3
"""Fail-closed ratchet preventing new dead Python test files under scripts/.

Discovers Python test files under scripts/ (by filename convention or
TestCase inheritance) and verifies each one is referenced by a workflow,
composite action, shell script, Docker compose/Dockerfile, or transitively
by a wired Python runner (such as --self-test or re-export modules).

Existing unreferenced test files scheduled for wiring in P1.7 are pinned in
scripts/ci/scripts-python-tests-allowlist.v1.json. Any NEW unreferenced test
file fails, and any STALE allowlist entry (file deleted or now wired) fails
so the ratchet only shrinks.
"""

from __future__ import annotations

import argparse
import ast
import fnmatch
import json
import re
import sys
from collections import deque
from dataclasses import dataclass
from pathlib import Path

DEFAULT_ALLOWLIST = "scripts/ci/scripts-python-tests-allowlist.v1.json"
DEFAULT_SCHEMA = "honua.scripts-python-tests-allowlist/v1"
CORPUS_PATTERNS = (
    ".github/workflows/*.yml",
    ".github/workflows/*.yaml",
    ".github/actions/**/*.yml",
    ".github/actions/**/*.yaml",
    "scripts/**/*.sh",
    "docker/**/Dockerfile*",
    "docker/**/*compose*.yml",
    "docker/**/*compose*.yaml",
)

DISCOVER_WITH_DIR_RE = re.compile(
    r"""unittest\s+discover(?P<args>[^\n\\]*(?:\\\n[^\n\\]*)*)"""
)
WORKING_DIR_RE = re.compile(r"""^\s*working-directory:\s*['"]?([^'"\s]+)['"]?""", re.MULTILINE)
PATTERN_ARG_RE = re.compile(r"""(?:-p|--pattern)(?:\s+|=)['"]?([^'"\s]+)['"]?""")
START_DIR_ARG_RE = re.compile(r"""(?:-s|--start-directory)(?:\s+|=)['"]?([^'"\s]+)['"]?""")
UNITTEST_MOD_RE = re.compile(r"""unittest(?:\s+-[A-Za-z]+)*\s+([A-Za-z0-9_./-]+)""")
PATH_TOKEN_RE = re.compile(r"""[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*""")
DIRNAME_REL_RE = re.compile(
    r"""\$\((?:cd\s+"\$\(dirname\s+"?(?:\$\{BASH_SOURCE\[0\]\}|\$0)"?\)"\s*&&\s*pwd|dirname\s+"?(?:\$\{BASH_SOURCE\[0\]\}|\$0)"?)\)/([A-Za-z0-9_./-]+\.py)"""
)


@dataclass(frozen=True)
class CorpusIndex:
    repo_root: Path
    all_tokens: set[str]
    file_texts: list[tuple[str, set[str], list[str]]]
    discover_rules: list[tuple[str, str]]
    unittest_mods_by_dir: dict[str, set[str]]


@dataclass(frozen=True)
class TestLookup:
    repo_root: Path
    by_name: dict[str, list[str]]
    by_dir_stem: dict[tuple[str, str], str]


def is_test_filename(path: Path) -> bool:
    name = path.name
    return (
        name.startswith("test_")
        or name.startswith("test-")
        or name.endswith(".test.py")
        or name.endswith("_test.py")
    )


def has_testcase_class(path: Path) -> bool:
    try:
        tree = ast.parse(path.read_text(encoding="utf-8", errors="ignore"), filename=str(path))
    except SyntaxError:
        return False
    return any(_is_testcase_def(node) for node in ast.walk(tree))


def _is_testcase_def(node: ast.AST) -> bool:
    if not isinstance(node, ast.ClassDef):
        return False
    for base in node.bases:
        if isinstance(base, ast.Name) and base.id.endswith("TestCase"):
            return True
        if isinstance(base, ast.Attribute) and base.attr.endswith("TestCase"):
            return True
    return False


def discover_script_tests(repo_root: Path) -> list[str]:
    scripts_dir = repo_root / "scripts"
    if not scripts_dir.is_dir():
        return []
    found: list[str] = []
    for path in sorted(scripts_dir.rglob("*.py")):
        if "__pycache__" in path.parts:
            continue
        if is_test_filename(path) or has_testcase_class(path):
            found.append(path.relative_to(repo_root).as_posix())
    return found


def strip_comment_lines(text: str) -> str:
    return "\n".join(line for line in text.splitlines() if not line.lstrip().startswith("#"))


def normalize_dir(raw: str) -> str:
    return raw.strip().lstrip("./").rstrip("/")


def _iter_corpus_files(repo_root: Path) -> list[tuple[str, Path]]:
    seen: set[str] = set()
    files: list[tuple[str, Path]] = []
    for pattern in CORPUS_PATTERNS:
        for path in repo_root.glob(pattern):
            if not path.is_file():
                continue
            rel = path.relative_to(repo_root).as_posix()
            if rel not in seen:
                seen.add(rel)
                files.append((rel, path))
    return files


def _extract_tokens(rel: str, text: str) -> set[str]:
    tokens = {t.lstrip("./") for t in PATH_TOKEN_RE.findall(text)}
    if rel.endswith(".sh"):
        sh_parent = Path(rel).parent
        for rel_target in DIRNAME_REL_RE.findall(text):
            tokens.add((sh_parent / rel_target).as_posix())
    return tokens


def _extract_discover_rules(text: str, working_dirs: list[str]) -> list[tuple[str, str]]:
    rules: list[tuple[str, str]] = []
    for match in DISCOVER_WITH_DIR_RE.finditer(text):
        args = match.group("args").replace("\\\n", " ")
        start_match = START_DIR_ARG_RE.search(args)
        pat_match = PATTERN_ARG_RE.search(args)
        pat = pat_match.group(1) if pat_match else "test*.py"
        if start_match:
            rules.append((normalize_dir(start_match.group(1)), pat))
        else:
            rules.extend((wd, pat) for wd in working_dirs)
    return rules


def build_corpus_index(repo_root: Path) -> CorpusIndex:
    all_tokens: set[str] = set()
    file_texts: list[tuple[str, set[str], list[str]]] = []
    discover_rules: list[tuple[str, str]] = []
    unittest_mods_by_dir: dict[str, set[str]] = {}

    for rel, path in _iter_corpus_files(repo_root):
        text = strip_comment_lines(path.read_text(encoding="utf-8", errors="ignore"))
        tokens = _extract_tokens(rel, text)
        all_tokens.update(tokens)
        working_dirs = [normalize_dir(wd) for wd in WORKING_DIR_RE.findall(text)]
        file_texts.append((rel, tokens, working_dirs))
        discover_rules.extend(_extract_discover_rules(text, working_dirs))
        if working_dirs:
            mods = {m.group(1) for m in UNITTEST_MOD_RE.finditer(text)}
            for wd in working_dirs if mods else ():
                unittest_mods_by_dir.setdefault(wd, set()).update(mods)

    return CorpusIndex(repo_root, all_tokens, file_texts, discover_rules, unittest_mods_by_dir)


def _discover_matches(repo_root: Path, start_dir: str, rel_path: str) -> bool:
    parent = Path(rel_path).parent.as_posix()
    if start_dir == parent:
        return True
    prefix = f"{start_dir}/"
    if not parent.startswith(prefix):
        return False
    # unittest discover recurses only through importable subpackages (__init__.py).
    cur = repo_root / start_dir
    for part in parent[len(prefix):].split("/"):
        cur = cur / part
        if not (cur / "__init__.py").is_file():
            return False
    return True


def is_direct_corpus_hit(rel_path: str, index: CorpusIndex) -> bool:
    p = Path(rel_path)
    name = p.name
    parent = p.parent.as_posix()
    dotted = rel_path[:-3].replace("/", ".") if rel_path.endswith(".py") else rel_path.replace("/", ".")

    if rel_path in index.all_tokens or dotted in index.all_tokens:
        return True
    if any(fnmatch.fnmatchcase(name, pat) and _discover_matches(index.repo_root, d, rel_path) for d, pat in index.discover_rules):
        return True
    dir_mods = index.unittest_mods_by_dir.get(parent)
    if dir_mods and (p.stem in dir_mods or name in dir_mods):
        return True
    return name in index.all_tokens and _has_scoped_name_hit(p, index.file_texts)


def _has_scoped_name_hit(path: Path, file_texts: list[tuple[str, set[str], list[str]]]) -> bool:
    parent = path.parent.as_posix()
    name = path.name
    for _src_rel, tokens, working_dirs in file_texts:
        if name not in tokens:
            continue
        if parent in working_dirs or parent in tokens:
            return True
    return False


def _sibling_loader_targets(tree: ast.AST) -> list[str]:
    targets: list[str] = []
    for node in ast.walk(tree):
        if (
            isinstance(node, ast.Call)
            and isinstance(node.func, ast.Attribute)
            and node.func.attr == "with_name"
            and len(node.args) == 1
            and isinstance(node.args[0], ast.Constant)
            and isinstance(node.args[0].value, str)
            and node.args[0].value.endswith(".py")
        ):
            targets.append(node.args[0].value)
    return targets


def _import_targets(tree: ast.AST) -> list[str]:
    targets: list[str] = []
    for node in ast.walk(tree):
        if isinstance(node, ast.ImportFrom) and node.module:
            targets.append(node.module.split(".")[-1])
        elif isinstance(node, ast.Import):
            targets.extend(alias.name.split(".")[-1] for alias in node.names)
    return targets


def python_module_references(lookup: TestLookup, src_rel: str) -> list[str]:
    path = lookup.repo_root / src_rel
    try:
        tree = ast.parse(path.read_text(encoding="utf-8", errors="ignore"), filename=str(path))
    except (OSError, SyntaxError):
        return []
    src_parent = Path(src_rel).parent.as_posix()
    refs: list[str] = []
    for fname in _sibling_loader_targets(tree):
        sibling_rel = f"{src_parent}/{fname}"
        if sibling_rel != src_rel and sibling_rel in lookup.by_name.get(fname, ()):
            refs.append(sibling_rel)
    for mod_stem in _import_targets(tree):
        cand = lookup.by_dir_stem.get((src_parent, mod_stem))
        if cand and cand != src_rel:
            refs.append(cand)
    return refs


def _build_lookup(repo_root: Path, discovered: list[str]) -> TestLookup:
    by_name: dict[str, list[str]] = {}
    by_dir_stem: dict[tuple[str, str], str] = {}
    for rel in discovered:
        p = Path(rel)
        by_name.setdefault(p.name, []).append(rel)
        by_dir_stem[(p.parent.as_posix(), p.stem)] = rel
    return TestLookup(repo_root, by_name, by_dir_stem)


def _wired_non_test_roots(repo_root: Path, discovered_set: set[str], index: CorpusIndex) -> list[str]:
    roots: list[str] = []
    for path in sorted((repo_root / "scripts").rglob("*.py")):
        if "__pycache__" in path.parts:
            continue
        rel = path.relative_to(repo_root).as_posix()
        if rel not in discovered_set and is_direct_corpus_hit(rel, index):
            roots.append(rel)
    return roots


def _expand_wired(lookup: TestLookup, seeds: list[str], initial_wired: set[str]) -> set[str]:
    wired = set(initial_wired)
    queue: deque[str] = deque(seeds)
    while queue:
        cur = queue.popleft()
        for ref in python_module_references(lookup, cur):
            if ref not in wired:
                wired.add(ref)
                queue.append(ref)
    return wired


def find_dead_tests(repo_root: Path) -> tuple[list[str], list[str]]:
    discovered = discover_script_tests(repo_root)
    if not discovered:
        return [], []
    index = build_corpus_index(repo_root)
    discovered_set = set(discovered)
    lookup = _build_lookup(repo_root, discovered)
    direct_wired = {rel for rel in discovered if is_direct_corpus_hit(rel, index)}
    non_test_roots = _wired_non_test_roots(repo_root, discovered_set, index)
    wired = _expand_wired(lookup, sorted(direct_wired) + non_test_roots, direct_wired)
    return discovered, sorted(discovered_set - wired)


def load_allowlist(path: Path) -> tuple[set[str], set[str]]:
    data = json.loads(path.read_text(encoding="utf-8"))
    if data.get("schema") != DEFAULT_SCHEMA:
        raise ValueError(f"Unexpected allowlist schema {data.get('schema')!r}; expected {DEFAULT_SCHEMA!r}.")
    non_test = data.get("non_test_files", {})
    dead_ratchet = data.get("unwired_tests", {})
    if not isinstance(non_test, dict) or not isinstance(dead_ratchet, dict):
        raise ValueError("Allowlist keys 'non_test_files' and 'unwired_tests' must be JSON objects mapping path -> reason.")
    return set(non_test.keys()), set(dead_ratchet.keys())


def check_repo(repo_root: Path, allowlist_path: Path) -> tuple[bool, list[str]]:
    discovered, dead = find_dead_tests(repo_root)
    if not discovered:
        return False, ["No Python test files discovered under scripts/ (expected > 0)."]

    non_test_allowed, unwired_allowed = load_allowlist(allowlist_path)
    allowed_all = non_test_allowed | unwired_allowed
    dead_set = set(dead)
    discovered_set = set(discovered)

    errors: list[str] = []
    overlap = sorted(non_test_allowed & unwired_allowed)
    if overlap:
        errors.append(f"Paths listed in both non_test_files and unwired_tests: {overlap}")

    for heading, items in (
        ("New unreferenced Python test file(s) under scripts/ (wire into CI or validate-ci-router.sh):", sorted(dead_set - allowed_all)),
        ("Stale unwired_tests allowlist entry/entries (now wired or removed; delete from allowlist):", sorted(unwired_allowed - dead_set)),
        ("Stale non_test_files allowlist entry/entries (no longer discovered; delete from allowlist):", sorted(non_test_allowed - discovered_set)),
    ):
        if items:
            errors.append(heading)
            errors.extend(f"  - {item}" for item in items)

    summary = [
        f"Checked {len(discovered)} Python test file(s) under scripts/: "
        f"{len(discovered) - len(dead)} wired, {len(dead)} unreferenced "
        f"({len(unwired_allowed)} ratcheted, {len(non_test_allowed)} non-test/support)."
    ]
    return len(errors) == 0, summary + errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[2])
    parser.add_argument("--allowlist", type=Path, default=None)
    parser.add_argument("--print-dead", action="store_true", help="Print currently unreferenced files as JSON array and exit 0.")
    args = parser.parse_args(argv)

    repo_root = args.repo_root.resolve()
    allowlist_path = args.allowlist.resolve() if args.allowlist else (repo_root / DEFAULT_ALLOWLIST)

    if args.print_dead:
        discovered, dead = find_dead_tests(repo_root)
        print(json.dumps({"discovered_count": len(discovered), "unreferenced": dead}, indent=2))
        return 0

    ok, lines = check_repo(repo_root, allowlist_path)
    stream = sys.stdout if ok else sys.stderr
    for line in lines:
        print(line, file=stream)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
