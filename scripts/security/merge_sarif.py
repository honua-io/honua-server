#!/usr/bin/env python3
"""Merge multiple per-image SARIF 2.1.0 documents into one platform SARIF upload."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

SARIF_SCHEMA = "https://json.schemastore.org/sarif-2.1.0.json"


def merge_sarif_files(paths: list[Path]) -> dict[str, Any] | None:
    """Combine all runs from matching SARIF files into a single SARIF 2.1.0 document."""
    if not paths:
        return None
    schema = SARIF_SCHEMA
    runs: list[dict[str, Any]] = []
    for path in sorted(paths):
        document = json.loads(path.read_text(encoding="utf-8"))
        if isinstance(document.get("$schema"), str) and document["$schema"]:
            schema = document["$schema"]
        file_runs = document.get("runs")
        if isinstance(file_runs, list):
            runs.extend(run for run in file_runs if isinstance(run, dict))
    return {"$schema": schema, "version": "2.1.0", "runs": runs}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input-dir", required=True, type=Path)
    parser.add_argument("--pattern", required=True)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args(argv)

    matched = sorted(path for path in args.input_dir.rglob(args.pattern) if path.is_file())
    merged = merge_sarif_files(matched)
    if merged is None:
        return 0
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(merged, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
