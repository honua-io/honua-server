#!/usr/bin/env python3
"""Open Honua's GeoParquet 2.0 and 1.1 exports in GDAL, DuckDB, PyArrow and GeoPandas.

GeoParquetExportInteropTests writes the files when HONUA_GEOPARQUET_INTEROP_DIR is set. Each reader
must see the export's CRS and points; 2.0 files must carry a native GEOMETRY column whose geospatial
statistics bound every row group, and 1.1 files must not. GDAL and DuckDB also open a geodesic layer's
GEOGRAPHY export and an export of Z geometries beside empty ones.
"""

import argparse
import json
import subprocess
import sys
from pathlib import Path

import duckdb
import geopandas
import pyarrow.parquet as pq
import shapely

GDAL_IMAGE = "ghcr.io/osgeo/gdal:ubuntu-full-3.13.1@sha256:aff1d5515aa0e9b50be34ab11d6c0c2cfabc23cdcb7a2e0bc5748101eedb3e4a"
PLACES = {
    "San Francisco": ((-122.4194, 37.7749), (-13627665.27, 4547675.35)),
    "New York": ((-73.9857, 40.7484), (-8236045.11, 4975296.14)),
    "Sydney": ((151.2093, -33.8688), (16832706.03, -4011373.12)),
}
EXPORTS = [("2.0", 4326), ("2.0", 3857), ("1.1", 4326), ("1.1", 3857)]
POINT_TYPE_CODE = 1
GEOGRAPHY_EXPORT = "honua-2.0-geography.parquet"
Z_EMPTY_EXPORT = "honua-2.0-z-empty.parquet"
Z_POINTS = {"first": (1.0, 2.0, 3.0), "second": (4.0, -5.0, 6.0)}
Z_LINE = [(7.0, 8.0, -9.0), (10.0, 11.0, 12.0)]
EMPTY_NAMES = {"empty-a", "empty-b", "empty-c"}


def expected_points(srid: int) -> dict[str, tuple[float, float]]:
    return {name: lonlat if srid == 4326 else projected for name, (lonlat, projected) in PLACES.items()}


def check_pyarrow(path: Path, version: str, srid: int) -> list[str]:
    parquet = pq.ParquetFile(path)
    metadata = parquet.metadata
    column = parquet.schema_arrow.get_field_index("geometry")
    logical_type = str(metadata.schema.column(column).logical_type)
    problems = []
    geo_version = json.loads(metadata.metadata[b"geo"])["version"]
    if geo_version != f"{version}.0":
        problems.append(f"geo version {geo_version}")
    # read_table() types the column from the Arrow schema embedded in the footer, not the logical type.
    extension = pq.read_table(path).schema.field("geometry").metadata or {}
    if version == "1.1":
        if logical_type.startswith("Geometry"):
            problems.append(f"1.1 file has logical type {logical_type}")
        if b"ARROW:extension:name" in extension:
            problems.append("1.1 file declares a GeoArrow geometry field")
        return problems
    if extension.get(b"ARROW:extension:name") != b"geoarrow.wkb":
        problems.append(f"read_table() geometry field metadata {extension}")
    else:
        crs = json.loads(extension[b"ARROW:extension:metadata"])["crs"]
        crs_code = crs if srid == 4326 else crs.get("id", {}).get("code")
        if crs_code != ("OGC:CRS84" if srid == 4326 else srid):
            problems.append(f"read_table() geometry CRS {str(crs)[:80]}")
    expected_type = "Geometry(crs=)" if srid == 4326 else '"code":3857'
    if expected_type not in logical_type:
        problems.append(f"logical type {logical_type[:80]}")
    for row_group in range(metadata.num_row_groups):
        problems += check_row_group_statistics(parquet, row_group, column)
    return problems


def check_row_group_statistics(parquet: pq.ParquetFile, row_group: int, column: int) -> list[str]:
    statistics = parquet.metadata.row_group(row_group).column(column).geo_statistics
    if statistics is None:
        return [f"row group {row_group} has no geospatial statistics"]
    wkb = parquet.read_row_group(row_group, columns=["geometry"]).column(0).to_pylist()
    xmin, ymin, xmax, ymax = shapely.total_bounds(shapely.from_wkb(wkb))
    actual = (statistics.xmin, statistics.ymin, statistics.xmax, statistics.ymax, list(statistics.geospatial_types))
    expected = (xmin, ymin, xmax, ymax, [POINT_TYPE_CODE])
    return [] if actual == expected else [f"row group {row_group} statistics {actual} != {expected}"]


def check_geopandas(path: Path, srid: int) -> list[str]:
    frame = geopandas.read_parquet(path)
    problems = []
    crs_matches = frame.crs.equals("OGC:CRS84") if srid == 4326 else frame.crs.to_epsg() == srid
    if not crs_matches:
        problems.append(f"CRS {frame.crs}")
    points = {row["name"]: (row.geometry.x, row.geometry.y) for _, row in frame.iterrows()}
    if points != expected_points(srid):
        problems.append(f"points {points}")
    return problems


def check_duckdb(path: Path, version: str, srid: int) -> list[str]:
    connection = duckdb.connect()
    connection.execute("INSTALL spatial; LOAD spatial;")
    rows = connection.execute(
        "SELECT name, ST_X(geometry), ST_Y(geometry), ST_CRS(geometry) FROM read_parquet(?)", [str(path)]).fetchall()
    problems = []
    # DuckDB reads an omitted Parquet crs as no CRS rather than as the OGC:CRS84 default.
    allowed_crs = {f"EPSG:{srid}"} if srid != 4326 else ({None, "OGC:CRS84"} if version == "2.0" else {"OGC:CRS84"})
    crs_values = {row[3] for row in rows}
    if not crs_values <= allowed_crs:
        problems.append(f"CRS {crs_values}")
    points = {row[0]: (row[1], row[2]) for row in rows}
    if points != expected_points(srid):
        problems.append(f"points {points}")
    return problems


def read_with_gdal(directory: Path) -> dict[str, dict]:
    script = ("import json, subprocess, sys\n"
              "out = {}\n"
              "for name in sys.argv[1:]:\n"
              "    out[name] = json.loads(subprocess.check_output(['ogrinfo', '-json', '-features', '/exports/' + name]))\n"
              "print(json.dumps(out))\n")
    names = [f"honua-{version}-{srid}.parquet" for version, srid in EXPORTS] + [GEOGRAPHY_EXPORT, Z_EMPTY_EXPORT]
    output = subprocess.run(
        ["docker", "run", "--rm", "--network", "none",
         "--mount", f"type=bind,source={directory.resolve()},target=/exports,readonly",
         GDAL_IMAGE, "python3", "-c", script, *names],
        check=True, capture_output=True, text=True).stdout
    return json.loads(output)


def check_gdal(report: dict, srid: int) -> list[str]:
    layer = report["layers"][0]
    problems = []
    identifier = layer["geometryFields"][0]["coordinateSystem"]["projjson"].get("id", {})
    if identifier != {"authority": "EPSG", "code": srid}:
        problems.append(f"CRS {identifier}")
    points = {feature["properties"]["name"]: tuple(feature["geometry"]["coordinates"]) for feature in layer["features"]}
    if points != expected_points(srid):
        problems.append(f"points {points}")
    return problems


def check_duckdb_geography(path: Path) -> list[str]:
    connection = duckdb.connect()
    connection.execute("INSTALL spatial; LOAD spatial;")
    rows = connection.execute(
        "SELECT name, ST_X(geometry::GEOMETRY), ST_Y(geometry::GEOMETRY) FROM read_parquet(?)", [str(path)]).fetchall()
    points = {row[0]: (row[1], row[2]) for row in rows}
    return [] if points == expected_points(4326) else [f"points {points}"]


def check_gdal_geography(report: dict) -> list[str]:
    return check_gdal(report, 4326)


def check_duckdb_z_empty(path: Path) -> list[str]:
    connection = duckdb.connect()
    connection.execute("INSTALL spatial; LOAD spatial;")
    rows = connection.execute(
        "SELECT name, ST_IsEmpty(geometry), ST_AsText(geometry) FROM read_parquet(?)", [str(path)]).fetchall()
    problems = []
    empties = {row[0] for row in rows if row[1]}
    if empties != EMPTY_NAMES:
        problems.append(f"empty rows {sorted(empties)}")
    shapes = {row[0]: row[2] for row in rows if not row[1]}
    expected = {name: f"POINT Z ({x:g} {y:g} {z:g})" for name, (x, y, z) in Z_POINTS.items()}
    expected["line"] = "LINESTRING Z (" + ", ".join(f"{x:g} {y:g} {z:g}" for x, y, z in Z_LINE) + ")"
    if shapes != expected:
        problems.append(f"shapes {shapes}")
    return problems


def check_gdal_z_empty(report: dict) -> list[str]:
    features = report["layers"][0]["features"]
    problems = []
    empties = {feature["properties"]["name"] for feature in features
               if not (feature["geometry"] or {}).get("coordinates")}
    if empties != EMPTY_NAMES:
        problems.append(f"empty rows {sorted(empties)}")
    shapes = {feature["properties"]["name"]: feature["geometry"]["coordinates"] for feature in features
              if feature["properties"]["name"] not in empties}
    expected = {name: list(point) for name, point in Z_POINTS.items()} | {"line": [list(vertex) for vertex in Z_LINE]}
    if shapes != expected:
        problems.append(f"shapes {shapes}")
    return problems


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    directory = parser.parse_args().directory
    gdal = read_with_gdal(directory)
    failures = 0
    for version, srid in EXPORTS:
        name = f"honua-{version}-{srid}.parquet"
        path = directory / name
        results = {
            "pyarrow": check_pyarrow(path, version, srid),
            "geopandas": check_geopandas(path, srid),
            "duckdb": check_duckdb(path, version, srid),
            "gdal": check_gdal(gdal[name], srid),
        }
        for reader, problems in results.items():
            failures += bool(problems)
            print(f"{name} {reader}: {'ok' if not problems else '; '.join(problems)}")
    extra = {
        GEOGRAPHY_EXPORT: {"duckdb": check_duckdb_geography(directory / GEOGRAPHY_EXPORT),
                           "gdal": check_gdal_geography(gdal[GEOGRAPHY_EXPORT])},
        Z_EMPTY_EXPORT: {"duckdb": check_duckdb_z_empty(directory / Z_EMPTY_EXPORT),
                         "gdal": check_gdal_z_empty(gdal[Z_EMPTY_EXPORT])},
    }
    for name, results in extra.items():
        for reader, problems in results.items():
            failures += bool(problems)
            print(f"{name} {reader}: {'ok' if not problems else '; '.join(problems)}")
    return int(failures > 0)


if __name__ == "__main__":
    sys.exit(main())
