---
type: reference
title: "Data formats"
description: "Import and export format matrix: which formats Honua ingests, and which output formats each query surface serves."
resource: "honua://capability/format.geoarrow"
---
# Data formats

Import and export format matrix: which formats Honua ingests, and which output formats each query surface serves. All lists below are verified against the running format registries; the live lists are also served at `GET /api/v1/admin/import/formats`, `GET /api/v1/admin/import/raster/formats`, and `GET /api/v1/admin/import/limits`.

## Vector import formats

Uploaded via `POST /api/v1/admin/import/upload` (or `upload-url`, with `preview`/`preview-url` for inspection first).

| Format | Extensions | Notes |
| --- | --- | --- |
| GeoJSON | `.geojson`, `.json` | FeatureCollection, Feature, or bare geometry. |
| GSR JSON | `.esrijson` | GeoServices REST JSON feature set. |
| Shapefile | `.zip` | Must be a zip containing `.shp`/`.dbf` (plus `.shx`/`.prj`); bare `.shp` uploads are rejected. |
| GeoPackage | `.gpkg` | OGC SQLite-based format. BOOLEAN, DATE and DATETIME column types are preserved on import/export. DATETIME output uses UTC timestamps ending in `Z` and retains fractional precision; timestamps without an offset are treated as UTC. GeoServices epoch-millisecond date values are converted to UTC without rounding fractional milliseconds. DATE values use `yyyy-MM-dd`; DATETIME input must include the ISO date and time components. Invalid logical or temporal values produce validation errors. Source attributes named `fid` or `geom` retain their names; generated structural columns use unused names. |
| GPX | `.gpx` | GPS exchange format. Track segment boundaries are preserved as separate lines; singleton segments remain points, with a geometry collection for mixed tracks. Track and route elevations are preserved as Z ordinates; absent elevation remains absent, and invalid elevation rejects the import. |
| KML / KMZ | `.kml`, `.kmz` | Keyhole Markup Language, plain or zipped. |
| GML | `.gml` | Geography Markup Language vector features. |
| WKT | `.wkt` | Well-known text geometries. |
| WKB | `.wkb` | Well-known binary geometries. |
| CSV | `.csv`, `.tsv`, `.txt` | Needs lon/lat columns or a WKT geometry column; without sourceSrid, longitude/latitude values are read as WGS 84 with a warning, and the preview reports that assumption. A row whose coordinates lie outside the range of a geographic source system (longitude ±180, latitude ±90) is rejected and listed in the import report. The delimiter is detected, or taken from an Excel `sep=` first line. A column is stored as numbers, dates, date-times or true/false when at least 80% of its non-empty values in the first 1,000 rows parse as that type; rows whose value does not parse are rejected and listed with the column and value. Below that share the column is stored as text with a warning naming it. In typed columns the missing-value markers `NA`, `N/A`, `#N/A`, `NULL`, `NaN`, `-`, `--` and `.` (any case) are stored as empty values and counted in a warning. A source `id` column is kept as `source_id`, and repeated values are reported as a warning. WKT geometry preserves XY, Z and M ordinates on import and bulk export. Bulk, OGC API Features and WFS CSV output share null/empty string escaping. |
| FlatGeobuf | `.fgb` | Compact binary format. |
| File Geodatabase | `.gdb.zip` | Zipped File Geodatabase (`.gdb`) directory. |
| GeoParquet | `.parquet`, `.geoparquet` | GeoParquet 1.0.0/1.1.0/2.0.0 (including native Parquet `GEOMETRY` columns with or without `geo` metadata), one WKB geometry column, planar edges; null-geometry rows retain attributes. CRS validation and outstanding nested/epoch/dimension fidelity work are described in the [input contract](../guides/publish/import-files.md#geoparquet-input-contract). |

New import tables enforce the requested SRID; existing append/upsert tables keep their declared geometry constraints. Dimension preservation is format-specific (for example, GPX elevations above); GeoParquet declared empty-geometry dimensions remain under verification in the linked input contract.

Format detection uses the extension plus content magic numbers (ZIP, SQLite, FlatGeobuf, Parquet signatures), so mislabeled files are caught early.

CSV preserves quoted empty strings (`""`) and whitespace-only attribute values. Unquoted empty and missing fields represent null. Leading blank padding before a header is ignored; whitespace-only data rows after it remain present.

### Import size limits

| Limit | Default | Variable |
| --- | --- | --- |
| Preview of an uploaded file (returns at most the preview feature count) | 500 MiB | `Limits__Imports__MaxImportSize` |
| Preview of a URL (the file is downloaded first) | 10 MiB | `Import__Limits__MaxPreviewSizeBytes` |
| Upload or URL import run in the request | 10 MiB | `Import__Limits__BackgroundJobThresholdBytes` |
| Any upload or URL import | 500 MiB | `Limits__Imports__MaxImportSize` |
| GeoServices JSON and WKB files (parsed whole in memory) | 100 MiB | `Import__Limits__MaxMemoryBytes` |
| Preview feature count | 100 | `Import__Limits__MaxPreviewFeatures` |

Files above the in-request threshold return `202 Accepted` and run as background jobs (`/api/v1/admin/import/jobs`). A file above a size limit is refused with `413` naming the limit before any job is queued.

## Raster import formats

Uploaded via `POST /api/v1/admin/import/raster` (sync limit `Limits__Imports__MaxSyncImportSize`).

| Format | Extensions | Notes |
| --- | --- | --- |
| GeoTIFF / COG | `.tif`, `.tiff` | Embedded CRS and geotransform; cloud-optimized GeoTIFF accepted. |
| PNG + world file | `.png` (+ `.pgw`) | Requires sidecar georeferencing. |
| JPEG + world file | `.jpg`, `.jpeg` (+ `.jgw`) | Requires sidecar georeferencing. |

Cloud-optimized HDF5 (`.h5`/`.hdf5`) and NetCDF4 multidimensional coverages are not file-uploaded; they are registered by URL via `POST /api/v1/admin/multidim-coverages` and served through OGC API Coverages. Metadata extraction for them requires a build with the HDF/NetCDF reader enabled.

## Export and output formats by query surface

### GeoServices REST (`/rest/services/.../FeatureServer/{layer}/query`, `f=` parameter)

| `f` value | Media type | Notes |
| --- | --- | --- |
| `json`, `pjson` | `application/json` | GeoServices REST JSON feature sets (default). |
| `geojson` | `application/geo+json` | GeoJSON FeatureCollection. |
| `pbf` | `application/x-protobuf` | GeoServices REST FeatureCollection protocol buffers. |
| `fgb` | `application/vnd.flatgeobuf` | Encoded export; PostGIS-backed layers, including source-backed (provider-routed) layers. |
| `geobuf` | `application/geobuf` | Encoded export; PostGIS-backed layers, including source-backed (provider-routed) layers. |
| `parquet` | `application/vnd.apache.parquet` | GeoParquet 1.1.0, WKB geometry + `geo` metadata. Honors resolved `outSR` values; EPSG:4326 uses the GeoParquet default OGC:CRS84 when `crs` is omitted, while projected output includes PROJJSON CRS metadata. Rejects unresolvable `outSR`. Without `outSR`, writes the layer CRS when it has a PROJJSON definition and EPSG:4326 otherwise; the `Content-Crs` response header names the CRS written, as for the admin GeoParquet export. `returnGeometry=false` short-circuits feature re-projection. Requires a glibc-based runtime image (see [runtime requirement](#geoparquet-runtime-requirement)). |
| `arrow` | `application/vnd.apache.arrow.stream` | Arrow IPC stream with `geoarrow.wkb` extension type and GeoParquet-style `geo` schema metadata. When returning geometry, non-4326 `outSR` requests return a GeoServices error with code 400. Pure-managed encoder (Apache.Arrow); no native runtime dependency. |

`fgb`, `geobuf`, `parquet`, and `arrow` are advertised in `supportedQueryFormats` only when the backing feature store can emit encoded output (PostGIS); other providers return HTTP 400 for them. `fgb`/`geobuf` work on both natively-stored and source-backed (provider-routed) PostGIS layers. FlatGeobuf encodes the authorized query result through a shared writer; Geobuf uses `ST_AsGeobuf` over the mapped table. Content negotiation via `Accept` headers maps to the same formats. Binary formats carry no `exceededTransferLimit` flag — page with `resultOffset`/`resultRecordCount` for complete exports.

GeoParquet (`f=parquet` and OData `$format=parquet`) and GeoArrow (`f=arrow`) DateTime columns are Arrow timestamps in UTC with microsecond resolution, matching PostgreSQL `timestamptz`. Integer attributes that already mean Unix epoch milliseconds stay milliseconds. Time-of-day columns use Arrow Time64 values with microsecond resolution, matching PostgreSQL `time`. GeoParquet writes `numeric`/`decimal` columns with declared precision 1–28 as Parquet `DECIMAL(p,s)`; unbounded `numeric`/`decimal` columns (or precision above 28) are written as UTF-8 `STRING` with invariant decimal text so whole numbers above 2^53 and high-precision decimals do not lose exactness.

When published with `exactTypes: true`, PostgreSQL `numeric`/`decimal` columns map to `MetadataV2FieldType.Decimal` and carry additive optional `precision` and `scale` metadata in `MetadataV2Field` and GeoServices field descriptors (omitted when unset). WFS 2.0 (`xsd:decimal`), OData (`Edm.Decimal`), gRPC (`Decimal`), and GeoJSON/edit storage keep exact decimal values; formats without an exact decimal type (GeoServices REST JSON numbers, Shapefile DBF, GeoPackage REAL, FlatGeobuf) emit IEEE 754 `double`.

FlatGeobuf responses include a readable header even when no rows match. The header describes the selected fields and the CRS of the returned coordinates. Null attributes retain their column identities. A DateTime column carries UTC ISO-8601 text ending in `Z` with seven fractional digits (28 bytes), which stays inside the 32-byte value GDAL's FlatGeobuf reader accepts. Standalone times and UUIDs use strings. Null and empty geometries retain their rows. Responses include a packed spatial index when every returned geometry has a nonempty, finite bounding box; otherwise the index is omitted.

#### GeoParquet runtime requirement

`f=parquet` (and OData `$format=parquet`) is encoded by the managed Parquet.Net library, so GeoParquet output needs no native library and works on every runtime image, including a custom Alpine/musl build. The footer stores the Arrow schema (`ARROW:schema`), so Arrow readers restore the UTC time zone and the `geoarrow.wkb` geometry extension type. The nightly AOT build requests `f=parquet` from the candidate before it publishes any tag. OData `$format=parquet` keeps a Z ordinate when the stored WKB declares one. Measures are omitted. FeatureServer `f=parquet` still follows the request `returnZ` flag. GeoParquet time-of-day columns are Arrow Time64 values with microsecond resolution, matching PostgreSQL `time`. GeoArrow time columns use that same type.

### OGC API Features (`/ogc/features/collections/{id}/items`, `f=` parameter or `Accept`)

| `f` value | Media type |
| --- | --- |
| `geojson` (default) | `application/geo+json` |
| `json` | `application/json` |
| `gml` | GML 3.2 (`application/gml+xml`) |
| `csv` | `text/csv` |
| `html` | `text/html` |

### WFS 2.0 (`/wfs`, `outputFormat` parameter)

| Format | Notes |
| --- | --- |
| GML 3.2 | Default (`application/gml+xml; version=3.2`); the only format for the `GetFeatureById` stored query. |
| GeoJSON | `application/geo+json`. |
| JSON | `application/json`. |
| CSV | `text/csv` (or `csv`). Uses shared CSV escaping: null is an unquoted blank; an empty string is `""`. |

### OData v4 (`/odata`)

JSON (`application/json`) responses by default; geometry is emitted as GeoJSON-shaped values inside the JSON payload. `$format=parquet` exports GeoParquet via the shared writer (same [glibc runtime requirement](#geoparquet-runtime-requirement) — returns HTTP 501 on a musl image). Like FeatureServer `f=parquet` without `outSR`, it writes the layer CRS when it has a PROJJSON definition and EPSG:4326 otherwise, and names the CRS written in a `Content-Crs` header. See the [OData reference](protocols/odata.md).

### Admin layer export (`GET /api/v1/admin/services/{service}/layers/{layerId}/export?format=...`)

| Format | Notes |
| --- | --- |
| `csv` | Attribute + geometry text export. |
| `geojson` | Streaming RFC 7946 `FeatureCollection` (`application/geo+json`). Defaults to WGS 84 (`OGC:CRS84`) when `outSR` is omitted; reports the written CRS in the `Content-Crs` header. Background jobs support WGS 84 (`EPSG:4326`) only. |
| `shapefile` | Zipped shapefile; rejected for mixed-geometry layers. |
| `gpkg` | GeoPackage. |
| `geoparquet` | GeoParquet 2.0: native Parquet `GEOMETRY` column with its CRS, geospatial statistics, `geo` metadata and a `bbox` covering column. |
| `geoparquet-1.1` | GeoParquet 1.1.0 (WKB in a plain binary column) for readers without Parquet geospatial types. |

Large exports queue as background jobs. See [export data guide](../guides/query-analyze/export-data.md).

The capability registry and `GET /api/v1/capabilities/manifest` distinguish `format.read.<name>` (file import) from
`format.write.<name>` (admin file export). Five built-in writers have implemented file-write descriptors: `csv`,
`geojson`, `shapefile`, `geopackage` (endpoint token `gpkg`), and `geoparquet` (also accepts `geoparquet-1.1` and
`parquet`). The other eight file-write descriptors are planned, known implementation gaps in the built-in writer
registry. The live manifest also includes licensed, enabled plugin writers, including a plugin that fills a built-in
format gap. Its request-scoped `available` field checks admin permissions (import requires write authority; synchronous
export allows admin read authority). Readers also require the active provider to register the file-import service and the
import entitlement; a missing service reports `dependency-unavailable`.

The original `format.<name>` identifiers describe shared codec and protocol format support. They do not promise a
writer at the admin export endpoint for formats that remain read-only or protocol-only.

### Tiles, maps, and coverages

| Surface | Output |
| --- | --- |
| Vector tiles (`/ogc/tiles`, TileJSON) | MVT vector tiles (protobuf), extent 4096, buffer 256. |
| MapServer `/export`, WMS `GetMap` | Rendered map images. |
| ImageServer `/exportImage`, OGC API Coverages, WCS 2.0.1 | Raster/coverage output. |
| MapServer KML (`generateKml`) | KML / KMZ. |

See the protocol pages for parameters: [vector tiles](protocols/vector-tiles.md), [WMS/WFS/WCS/WMTS](protocols/wms-wfs-wcs-wmts.md), [GeoServices REST](protocols/geoservices-rest.md).

### gRPC

`geospatial.v1.FeatureService` streams protobuf-encoded features; see the [gRPC reference](protocols/grpc.md).

## Characters an output format cannot carry

A stored text value can hold characters that a format has no way to write. Every output replaces each such character with U+FFFD (the replacement character), keeps the rest of the value, and stays valid:

- XML outputs (GML 2, 3.1 and 3.2, WFS responses, KML, capabilities documents, ISO 19139 and 19115-3 metadata) replace every character XML 1.0 cannot carry: control characters other than tab, line feed and carriage return, unpaired surrogates, U+FFFE and U+FFFF.
- CSV, Shapefile (DBF) and GeoPackage outputs replace NUL and unpaired surrogates.
- JSON outputs write NUL as `\u0000` and replace unpaired surrogates.

## Statistics over numbers that are not finite

FeatureServer `outStatistics` (with or without `groupByFieldsForStatistics`), OGC API Features `aggregate` and OData `$apply` leave NaN and infinite values in Float, Double and Decimal fields out of statistics, the same way they leave out NULL: `count` does not count them, and a group that holds only such values reports a count of 0 and null for the other statistics. FeatureServer and OGC API Features compute these statistics as exact numerics in the database and report each result as a double, so a sum carries no binary rounding and very large `numeric` values do not overflow. OData `$apply` computes them in double precision.

## Rows with an empty or missing geometry

Every output serves a row whose geometry is NULL or empty (for example `POINT EMPTY`); the row is never dropped and never fails the response. An empty geometry is written the way the format writes a missing one: no geometry element in GML and KML, a null geometry in JSON, GeoJSON and gRPC, and a Null Shape record in Shapefile.

In `f=geobuf` a row whose geometry is NULL carries an empty geometry collection with the Layer's declared dimensions, so a 3D Layer keeps Z on every row and a 2D Layer stays 2D.

## Values a format has no type for

A binary format writes a value its column type cannot hold as text instead of failing the response:

- A date or timestamp outside the range the format can carry (`infinity`, year 10000, a BC date) keeps the database's text. A reader that parses dates strictly (for example GDAL) may read that value as empty.
- An array or JSON value in a column without a JSON type is written as its JSON text.

Shapefile export writes a layer without geometry as its attribute table (`.dbf`) alone. When some rows carry Z, every row is written with Z, and rows without Z get Z = 0. A value or a column count the DBF cannot hold (a number wider than the numeric field, more than 255 columns) refuses the export with HTTP 400 and a message naming the field or the limit; a background export job reports the same message as its failure reason.

## Related pages

- [Import files guide](../guides/publish/import-files.md)
- [Export data guide](../guides/query-analyze/export-data.md)
- [Environment variables — imports and limits](configuration/environment-variables.md#imports-and-limits)
