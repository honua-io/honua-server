#!/usr/bin/env python3
"""Synchronize or verify the V1->V2 compat compile query in test seeds from MetadataV2CompatSnapshotSql.cs."""

from __future__ import annotations

import argparse
import difflib
from pathlib import Path
import re
import sys
import textwrap
from typing import NamedTuple

SOURCE_REL_PATH = Path("src/Honua.Db/Postgres/Features/Metadata/MetadataV2CompatSnapshotSql.cs")
BEGIN_MARKER = "-- BEGIN GENERATED FROM MetadataV2CompatSnapshotSql.BuildDocumentFromV1Catalog"
END_MARKER = "-- END GENERATED FROM MetadataV2CompatSnapshotSql.BuildDocumentFromV1Catalog"


class SeedTarget(NamedTuple):
    path: Path
    indent_spaces: int


TARGETS: tuple[SeedTarget, ...] = (
    SeedTarget(Path("tests/seed/base-schema.sql"), 8),
    SeedTarget(Path("tests/seed/server.yaml"), 14),
)

RAW_STRING_HEADER = re.compile(
    r'internal\s+const\s+string\s+BuildDocumentFromV1Catalog\s*=\s*\r?\n(?P<indent>[ \t]*)(?P<quotes>"{3,})\r?\n'
)


def extract_canonical_sql(source_text: str) -> str:
    """Extract and dedent the C# raw string literal BuildDocumentFromV1Catalog."""
    match = RAW_STRING_HEADER.search(source_text)
    if match is None:
        raise ValueError("Could not locate BuildDocumentFromV1Catalog raw string literal.")

    quotes = match.group("quotes")
    body_start = match.end()
    closing_pattern = re.compile(rf"^(?P<indent>[ \t]*){re.escape(quotes)};\s*$", re.MULTILINE)
    closing = closing_pattern.search(source_text, body_start)
    if closing is None:
        raise ValueError("Could not locate closing raw string delimiter for BuildDocumentFromV1Catalog.")

    common_indent = closing.group("indent")
    raw_body = source_text[body_start:closing.start()]
    lines: list[str] = []
    for raw_line in raw_body.splitlines():
        if not raw_line.strip():
            lines.append("")
            continue
        if raw_line.startswith(common_indent):
            lines.append(raw_line[len(common_indent):].rstrip())
        else:
            lines.append(raw_line.rstrip())
    return textwrap.dedent("\n".join(lines)).strip("\n")


def render_seed_sql(canonical_sql: str, indent_spaces: int) -> str:
    """Render canonical SQL for honua.seed_metadata_v2_compat_snapshot() with target indentation."""
    sql = canonical_sql.replace("__CATALOG_SCHEMA__", "honua").replace("@environment::text", "target_environment")
    prefix = " " * indent_spaces
    rendered: list[str] = []
    for line in sql.splitlines():
        stripped = line.lstrip()
        if stripped.startswith("--"):
            continue
        if not stripped:
            if rendered and rendered[-1] != "":
                rendered.append("")
            continue
        rendered.append(f"{prefix}{line.rstrip()}")
    while rendered and rendered[-1] == "":
        rendered.pop()
    return "\n".join(rendered)


def apply_generated_block(target_text: str, generated_sql: str, target: SeedTarget) -> str:
    """Replace the generated marker block in target_text with generated_sql."""
    prefix = " " * target.indent_spaces
    begin_line = f"{prefix}{BEGIN_MARKER}"
    end_line = f"{prefix}{END_MARKER}"
    pattern = re.compile(
        rf"^{re.escape(begin_line)}\r?\n.*?^{re.escape(end_line)}$",
        re.MULTILINE | re.DOTALL,
    )
    matches = list(pattern.finditer(target_text))
    if len(matches) != 1:
        raise ValueError(
            f"{target.path}: expected exactly one generated block delimited by '{BEGIN_MARKER}' / '{END_MARKER}', "
            f"found {len(matches)}."
        )
    replacement = f"{begin_line}\n{generated_sql}\n{end_line}"
    start, end = matches[0].span()
    return target_text[:start] + replacement + target_text[end:]


def render_target_update(root: Path, canonical_sql: str, target: SeedTarget) -> tuple[str, str]:
    """Read target file and return (original, updated) contents."""
    original = (root / target.path).read_text(encoding="utf-8")
    generated_sql = render_seed_sql(canonical_sql, target.indent_spaces)
    updated = apply_generated_block(original, generated_sql, target)
    return original, updated


def check_repository(root: Path) -> list[str]:
    """Verify all seed targets under root match MetadataV2CompatSnapshotSql.cs."""
    canonical_sql = extract_canonical_sql((root / SOURCE_REL_PATH).read_text(encoding="utf-8"))
    errors: list[str] = []
    for target in TARGETS:
        try:
            original, updated = render_target_update(root, canonical_sql, target)
        except ValueError as exc:
            errors.append(str(exc))
            continue
        if updated != original:
            diff = "".join(
                difflib.unified_diff(
                    original.splitlines(keepends=True),
                    updated.splitlines(keepends=True),
                    fromfile=str(target.path),
                    tofile=f"{target.path} (expected)",
                    n=2,
                )
            )
            errors.append(f"{target.path} is out of sync with {SOURCE_REL_PATH}:\n{diff}")
    return errors


def write_repository(root: Path) -> list[str]:
    """Rewrite all seed targets under root from MetadataV2CompatSnapshotSql.cs."""
    canonical_sql = extract_canonical_sql((root / SOURCE_REL_PATH).read_text(encoding="utf-8"))
    errors: list[str] = []
    for target in TARGETS:
        try:
            original, updated = render_target_update(root, canonical_sql, target)
        except ValueError as exc:
            errors.append(str(exc))
            continue
        if updated != original:
            (root / target.path).write_text(updated, encoding="utf-8")
    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true", help="Fail if any seed file diverges from MetadataV2CompatSnapshotSql.cs (default).")
    mode.add_argument("--write", action="store_true", help="Rewrite generated blocks in seed files from MetadataV2CompatSnapshotSql.cs.")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[2])
    args = parser.parse_args(argv)

    root = args.root.resolve()
    errors = write_repository(root) if args.write else check_repository(root)
    if errors:
        for message in errors:
            print(message, file=sys.stderr)
        print(
            "Run: python3 scripts/ci/sync-metadata-v2-compat-seed.py --write",
            file=sys.stderr,
        )
        return 1

    action = "Synchronized" if args.write else "Verified"
    print(f"{action} metadata v2 compat seed SQL ({len(TARGETS)} target files).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
