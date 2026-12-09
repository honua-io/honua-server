# Independent GeoParquet import controls

These two inputs were written by PyArrow 25.0.1 with Shapely 2.2.0 WKB, outside
Honua's Parquet writer and test factory. Regenerate them with
`generate-independent-fixtures.py` in a Python environment with those packages.
The dynamic CRS definition is read from Honua's authoritative EPSG:7912
PROJJSON catalog; the 1.0 input omits `crs` and uses the specification's
OGC:CRS84 default. Both include an unknown vendor metadata extension to verify
that optional extensions do not replace or invalidate required fields.

| File | SHA-256 | Expected content |
|---|---|---|
| `independent-v1.0.parquet` | `aa291444fa9ea1fecdeb35f1004d2b0dbacd4f1bcbf50b89bc195091fc07259e` | GeoParquet 1.0.0, POINT (-122.4194 37.7749), one row |
| `independent-epoch-v1.1.parquet` | `99e01ae71ad13f2d41cc569b7da3b268f20df77746d28748d18cb0cf3fe8cb40` | GeoParquet 1.1.0, EPSG:7912, epoch 2021.25, POINT Z (10 20 30), one row |

The Postgres unit controls read and preview both inputs. Server integration
controls upload the 1.0 input to PostGIS and upload, publish and export the
1.1 dynamic-epoch input.

## GeoParquet 2.0 writer controls

The `v2-*.parquet` inputs were written by current third-party writers with
native Parquet `GEOMETRY` or `GEOGRAPHY` columns: PyArrow 26.0.1 (Arrow C++
`geoarrow.wkb` extension metadata, no `geo` key), GeoPandas 1.2.1
(`schema_version="2.0.0"`), DuckDB 2.0.1 spatial (`GEOPARQUET_VERSION` `V2`
or `NONE`) and GDAL 3.13.1 with Arrow 23.0.1 (`USE_PARQUET_GEO_TYPES=YES`
writes a 1.1.0 `geo` key beside the native type; `ONLY` omits it). Regenerate
them with `generate-v2-writer-fixtures.py`. Each holds one point named
`Writer control`.

| File | `geo` key | Parquet `crs` | Import result |
|---|---|---|---|
| `v2-pyarrow-crs-omitted` | none | omitted | EPSG:4326 (OGC:CRS84 default) |
| `v2-pyarrow-projjson-3857` | none | PROJJSON | EPSG:3857 |
| `v2-pyarrow-srid-3857` | none | `srid:3857` | EPSG:3857 |
| `v2-pyarrow-srid-0` | none | `srid:0` | unknown CRS |
| `v2-pyarrow-epsg-3857` | none | `EPSG:3857` | EPSG:3857 |
| `v2-pyarrow-unprefixed-srid` | none | `3857` (Arrow's `srid` CRS type) | refused: unrecognized CRS string |
| `v2-pyarrow-geography` | none | omitted, `GEOGRAPHY` spherical | refused: non-planar edges |
| `v2-geopandas-4326` | 2.0.0, PROJJSON | omitted | EPSG:4326 |
| `v2-geopandas-3857` | 2.0.0, PROJJSON | PROJJSON | EPSG:3857 |
| `v2-geopandas-no-crs` | 2.0.0, `crs: null` | omitted | refused: `geo` and Parquet CRS conflict |
| `v2-duckdb-geo-crs84` | 2.0.0, omitted | PROJJSON (v0.5) | EPSG:4326 |
| `v2-duckdb-geo-3857` | 2.0.0, PROJJSON | PROJJSON (v0.5) | EPSG:3857 |
| `v2-duckdb-native-4326` | none | PROJJSON (v0.5) | EPSG:4326 |
| `v2-duckdb-native-untyped` | none | omitted | EPSG:4326 (OGC:CRS84 default) |
| `v2-gdal-geo-4326` | 1.1.0, omitted | omitted | EPSG:4326 (OGC:CRS84 default) |
| `v2-gdal-geo-3857` | 1.1.0, PROJJSON | PROJJSON | EPSG:3857 |
| `v2-gdal-geo-no-crs` | 1.1.0, `crs: null` | omitted | unknown CRS |
| `v2-gdal-native-4326` | none | omitted | EPSG:4326 (OGC:CRS84 default) |
| `v2-gdal-native-3857` | none | PROJJSON | EPSG:3857 |
| `v2-gdal-native-geography` | none | omitted, `GEOGRAPHY` spherical | refused: non-planar edges |
