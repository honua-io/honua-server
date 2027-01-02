#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Writes the CRS dimension table that CrsDimensionCatalog embeds.

Reads a PROJ proj.db database using Python's built-in sqlite3 module. Run from the repository root:
    python3 scripts/geoparquet/generate-crs-dimensions.py /path/to/proj.db [AUTHORITY ...]

Name the other authorities whose numeric codes the table also holds, such as the one that defines 102003.
An EPSG code wins over the same number from another authority.
"""

from collections import defaultdict
import sqlite3
import sys

from epsg_code_ranges import as_ranges

OUTPUT = "src/Honua.Core/Core/Features/Infrastructure/Crs/Resources/crs-dimensions.txt"

SINGLE_CRS_DIMENSIONS = """
    SELECT crs.code, cs.dimension
    FROM {table} crs
    JOIN coordinate_system cs
      ON cs.auth_name = crs.coordinate_system_auth_name
     AND cs.code = crs.coordinate_system_code
    WHERE crs.auth_name = ?
"""
COMPOUND_CRS_CODES = "SELECT code FROM compound_crs WHERE auth_name = ?"


def read_dimensions(con: sqlite3.Connection, authority: str) -> dict[int, int]:
    dimensions: dict[int, int] = {}
    for table in ("geodetic_crs", "projected_crs"):
        for code, dimension in con.execute(SINGLE_CRS_DIMENSIONS.format(table=table), (authority,)):
            dimensions[int(code)] = int(dimension)
    for (code,) in con.execute(COMPOUND_CRS_CODES, (authority,)):
        dimensions[int(code)] = 3
    return dimensions


def main() -> None:
    if len(sys.argv) < 2:
        raise SystemExit("Usage: generate-crs-dimensions.py /path/to/proj.db [AUTHORITY ...]")

    con = sqlite3.connect(sys.argv[1])
    try:
        dimensions: dict[int, int] = {}
        for authority in (*sys.argv[2:], "EPSG"):
            dimensions |= read_dimensions(con, authority)
    finally:
        con.close()

    grouped: dict[int, set[int]] = defaultdict(set)
    for code, dimension in dimensions.items():
        grouped[dimension].add(code)
    with open(OUTPUT, "w", encoding="utf-8", newline="\n") as output:
        for dimension, codes in sorted(grouped.items()):
            output.write(f"{dimension} {as_ranges(codes)}\n")


if __name__ == "__main__":
    main()
