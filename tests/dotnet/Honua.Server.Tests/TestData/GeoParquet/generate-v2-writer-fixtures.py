"""Regenerate the GeoParquet 2.0 import controls written by current third-party writers.

Use a Python environment with pyarrow 26.0.1, geopandas 1.2.1, shapely 2.2.0,
pyproj 3.8.0 and duckdb 2.0.1, plus Docker for the pinned GDAL image. Each file
holds one point feature with a `name` attribute. The files are checked in so the
.NET import tests read independently written native Parquet GEOMETRY and
GEOGRAPHY columns without adding Python, DuckDB or GDAL to the test runner.
"""

import json
import os
import subprocess
import tempfile
from pathlib import Path

import duckdb
import geopandas as gpd
import pyarrow as pa
import pyarrow.parquet as pq
import shapely
from pyproj import CRS

HERE = Path(__file__).resolve().parent
GDAL_IMAGE = "ghcr.io/osgeo/gdal:ubuntu-full-3.13.1@sha256:aff1d5515aa0e9b50be34ab11d6c0c2cfabc23cdcb7a2e0bc5748101eedb3e4a"
LONLAT = (-122.4194, 37.7749)
MERCATOR = (-13627665.27, 4547675.35)
NAME = "Writer control"


class GeoArrowWkb(pa.ExtensionType):
    """geoarrow.wkb with caller-chosen metadata, so Arrow writes that exact Parquet crs and edges."""

    def __init__(self, metadata: bytes):
        self.metadata = metadata
        super().__init__(pa.binary(), "geoarrow.wkb")

    def __arrow_ext_serialize__(self):
        return self.metadata

    @classmethod
    def __arrow_ext_deserialize__(cls, storage_type, serialized):
        return cls(serialized)


def write_pyarrow(name: str, extension_metadata: dict, point: tuple[float, float]) -> None:
    wkb = pa.array([shapely.to_wkb(shapely.Point(*point))], pa.binary())
    geometry = pa.ExtensionArray.from_storage(GeoArrowWkb(json.dumps(extension_metadata).encode()), wkb)
    table = pa.table({"name": [NAME], "geometry": geometry})
    pq.write_table(table, HERE / name, compression="NONE", store_schema=False)


def write_geopandas(name: str, crs: str | None, point: tuple[float, float]) -> None:
    frame = gpd.GeoDataFrame({"name": [NAME]}, geometry=[shapely.Point(*point)], crs=crs)
    frame.to_parquet(HERE / name, schema_version="2.0.0", compression=None, index=False)


def write_duckdb(name: str, geometry_sql: str, geoparquet_version: str) -> None:
    connection = duckdb.connect()
    connection.execute("INSTALL spatial; LOAD spatial;")
    connection.execute(
        f"COPY (SELECT '{NAME}' AS name, {geometry_sql} AS geometry) TO '{HERE / name}' "
        f"(FORMAT parquet, COMPRESSION uncompressed, GEOPARQUET_VERSION '{geoparquet_version}')")


def write_gdal(cases: list[tuple[str, tuple[float, float], list[str]]]) -> None:
    with tempfile.TemporaryDirectory() as scratch:
        commands = []
        for index, (name, point, options) in enumerate(cases):
            source = Path(scratch) / f"source-{index}.geojson"
            source.write_text(json.dumps({"type": "FeatureCollection", "features": [{
                "type": "Feature", "properties": {"name": NAME},
                "geometry": {"type": "Point", "coordinates": list(point)}}]}))
            commands.append(" ".join(["ogr2ogr", "-f", "Parquet", f"/out/{name}", f"/in/{source.name}",
                                      "-lco", "COMPRESSION=NONE", *options]))
        subprocess.run(["docker", "run", "--rm", "--network", "none", "--user", f"{os.getuid()}:{os.getgid()}",
                        "--mount", f"type=bind,source={scratch},target=/in,readonly",
                        "--mount", f"type=bind,source={HERE},target=/out",
                        GDAL_IMAGE, "sh", "-ec", " && ".join(commands)], check=True)


mercator_projjson = json.loads(CRS.from_epsg(3857).to_json())
write_pyarrow("v2-pyarrow-crs-omitted.parquet", {}, LONLAT)
write_pyarrow("v2-pyarrow-projjson-3857.parquet", {"crs": mercator_projjson}, MERCATOR)
write_pyarrow("v2-pyarrow-srid-3857.parquet", {"crs": "srid:3857"}, MERCATOR)
write_pyarrow("v2-pyarrow-srid-0.parquet", {"crs": "srid:0"}, MERCATOR)
write_pyarrow("v2-pyarrow-epsg-3857.parquet", {"crs": "EPSG:3857", "crs_type": "authority_code"}, MERCATOR)
write_pyarrow("v2-pyarrow-unprefixed-srid.parquet", {"crs": "3857", "crs_type": "srid"}, MERCATOR)
write_pyarrow("v2-pyarrow-geography.parquet", {"edges": "spherical"}, LONLAT)
write_geopandas("v2-geopandas-4326.parquet", "EPSG:4326", LONLAT)
write_geopandas("v2-geopandas-3857.parquet", "EPSG:3857", MERCATOR)
write_geopandas("v2-geopandas-no-crs.parquet", None, MERCATOR)
write_duckdb("v2-duckdb-geo-crs84.parquet", f"ST_Point{LONLAT}::GEOMETRY('OGC:CRS84')", "V2")
write_duckdb("v2-duckdb-geo-3857.parquet", f"ST_Point{MERCATOR}::GEOMETRY('EPSG:3857')", "V2")
write_duckdb("v2-duckdb-native-4326.parquet", f"ST_Point{LONLAT}::GEOMETRY('EPSG:4326')", "NONE")
write_duckdb("v2-duckdb-native-untyped.parquet", f"ST_Point{LONLAT}", "NONE")
write_gdal([
    ("v2-gdal-geo-4326.parquet", LONLAT, ["-a_srs", "EPSG:4326", "-lco", "USE_PARQUET_GEO_TYPES=YES"]),
    ("v2-gdal-geo-3857.parquet", MERCATOR, ["-a_srs", "EPSG:3857", "-lco", "USE_PARQUET_GEO_TYPES=YES"]),
    ("v2-gdal-geo-no-crs.parquet", MERCATOR, ["-a_srs", "None", "-lco", "USE_PARQUET_GEO_TYPES=YES"]),
    ("v2-gdal-native-4326.parquet", LONLAT, ["-a_srs", "EPSG:4326", "-lco", "USE_PARQUET_GEO_TYPES=ONLY"]),
    ("v2-gdal-native-3857.parquet", MERCATOR, ["-a_srs", "EPSG:3857", "-lco", "USE_PARQUET_GEO_TYPES=ONLY"]),
    ("v2-gdal-native-geography.parquet", LONLAT,
     ["-a_srs", "EPSG:4326", "-lco", "USE_PARQUET_GEO_TYPES=ONLY", "-lco", "EDGES=SPHERICAL"]),
])
