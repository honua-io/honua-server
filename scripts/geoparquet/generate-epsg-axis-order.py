#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Writes the EPSG axis order list that EpsgAxisOrderCatalog embeds.

Needs the GDAL Python bindings with the EPSG database. Run it from the repository root.
"""

from osgeo import gdal, osr

OUTPUT = "src/Honua.Core/Core/Features/Infrastructure/Crs/Resources/epsg-axis-order.txt"


def as_ranges(codes: set[int]) -> str:
    ranges: list[list[int]] = []
    for code in sorted(codes):
        if ranges and code == ranges[-1][1] + 1:
            ranges[-1][1] = code
        else:
            ranges.append([code, code])
    return ",".join(str(first) if first == last else f"{first}-{last}" for first, last in ranges)


def main() -> None:
    osr.UseExceptions()
    gdal.SetConfigOption("OSR_USE_NON_DEPRECATED", "NO")
    latitude_first: set[int] = set()
    longitude_first: set[int] = set()
    northing_first: set[int] = set()
    for info in osr.GetCRSInfoListFromDatabase("EPSG"):
        code = int(info.code)
        crs = osr.SpatialReference()
        crs.ImportFromEPSGA(code)
        if crs.IsGeographic():
            (latitude_first if crs.EPSGTreatsAsLatLong() else longitude_first).add(code)
        elif crs.IsProjected() and crs.EPSGTreatsAsNorthingEasting():
            northing_first.add(code)

    with open(OUTPUT, "w", encoding="utf-8", newline="\n") as output:
        output.write(f"latitude-first {as_ranges(latitude_first)}\n")
        output.write(f"longitude-first {as_ranges(longitude_first)}\n")
        output.write(f"northing-first {as_ranges(northing_first)}\n")


if __name__ == "__main__":
    main()
