#!/usr/bin/env python3
"""Merge multiple per-image SARIF 2.1.0 documents into one platform SARIF upload."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

SARIF_SCHEMA = "https://json.schemastore.org/sarif-2.1.0.json"


def _load_sarif_runs(path: Path) -> tuple[str | None, list[dict[str, Any]]]:
    document = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(document, dict):
        raise ValueError(f"{path}: SARIF root must be a JSON object")
    file_runs = document.get("runs")
    if not isinstance(file_runs, list) or not all(isinstance(run, dict) for run in file_runs):
        raise ValueError(f"{path}: SARIF 'runs' must be a list of objects")
    schema = document.get("$schema")
    return (schema if isinstance(schema, str) and schema else None), file_runs


def merge_sarif_files(paths: list[Path]) -> dict[str, Any] | None:
    """Combine all runs from matching SARIF files into a single SARIF 2.1.0 document."""
    if not paths:
        return None
    schema = SARIF_SCHEMA
    runs: list[dict[str, Any]] = []
    for path in sorted(paths):
        doc_schema, file_runs = _load_sarif_runs(path)
        if doc_schema is not None:
            schema = doc_schema
        runs.extend(file_runs)
    return {"$schema": schema, "version": "2.1.0", "runs": runs}


def _parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input-dir", required=True, type=Path)
    parser.add_argument("--pattern", required=True)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument(
        "--allow-empty",
        action="store_true",
        help="Exit 0 without writing output when no matching SARIF runs are present.",
    )
    return parser.parse_args(argv)


def _merge_or_error(args: argparse.Namespace) -> dict[str, Any] | None:
    if not args.input_dir.is_dir():
        raise ValueError(f"input directory not found: {args.input_dir}")
    matched = sorted(path for path in args.input_dir.rglob(args.pattern) if path.is_file())
    if not matched:
        if args.allow_empty:
            return None
        raise ValueError(f"no SARIF files matched '{args.pattern}' under {args.input_dir}")
    merged = merge_sarif_files(matched)
    if merged is None or not merged["runs"]:
        if args.allow_empty:
            return None
        raise ValueError(f"matched SARIF files contain zero runs for '{args.pattern}'")
    return merged


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        merged = _merge_or_error(args)
    except (OSError, json.JSONDecodeError, ValueError) as error:
        print(f"merge_sarif: {error}", file=sys.stderr)
        return 1
    if merged is None:
        return 0
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(merged, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
