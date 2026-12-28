#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Writes the EPSG projected CRS linear-unit table that EpsgLinearUnitCatalog embeds.

Reads a PROJ proj.db database using Python's built-in sqlite3 module. Run from the repository root:
    python3 scripts/geoparquet/generate-epsg-linear-units.py /path/to/proj.db
"""

from collections import defaultdict
import sqlite3
import sys

OUTPUT = "src/Honua.Core/Core/Features/Infrastructure/Crs/Resources/epsg-linear-units.txt"


def as_ranges(codes: set[int]) -> str:
    ranges: list[list[int]] = []
    for code in sorted(codes):
        if ranges and code == ranges[-1][1] + 1:
            ranges[-1][1] = code
        else:
            ranges.append([code, code])
    return ",".join(str(first) if first == last else f"{first}-{last}" for first, last in ranges)


def read_linear_units(db_path: str) -> dict[tuple[int, float], set[int]]:
    con = sqlite3.connect(db_path)
    try:
        rows = con.execute(
            """
            SELECT p.code, u.code, u.conv_factor
            FROM projected_crs p
            JOIN axis a
              ON a.coordinate_system_auth_name = p.coordinate_system_auth_name
             AND a.coordinate_system_code = p.coordinate_system_code
            JOIN unit_of_measure u
              ON u.auth_name = a.uom_auth_name
             AND u.code = a.uom_code
            WHERE p.auth_name = 'EPSG'
              AND u.type = 'length'
            GROUP BY p.code, u.code, u.conv_factor
            ORDER BY p.code
            """
        ).fetchall()
    finally:
        con.close()

    by_code: dict[int, tuple[int, float]] = {}
    for epsg_code, uom_code, conv_factor in rows:
        if epsg_code in by_code and by_code[epsg_code][0] != uom_code:
            raise SystemExit(f"EPSG:{epsg_code} has mixed axis units")
        by_code[int(epsg_code)] = (int(uom_code), float(conv_factor))

    grouped: dict[tuple[int, float], set[int]] = defaultdict(set)
    for epsg_code, key in by_code.items():
        grouped[key].add(epsg_code)
    return grouped


def main() -> None:
    if len(sys.argv) != 2:
        raise SystemExit("Usage: generate-epsg-linear-units.py /path/to/proj.db")

    grouped = read_linear_units(sys.argv[1])
    with open(OUTPUT, "w", encoding="utf-8", newline="\n") as output:
        for (uom_code, conv_factor), codes in sorted(
            grouped.items(),
            key=lambda item: (-len(item[1]), item[0][0]),
        ):
            factor = "1" if uom_code == 9001 else f"{conv_factor:.17g}"
            output.write(f"{uom_code} {factor} {as_ranges(codes)}\n")


if __name__ == "__main__":
    main()
