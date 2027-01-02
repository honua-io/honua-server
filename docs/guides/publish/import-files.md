---
type: guide
title: "Import data from files"
description: "You'll have a geospatial file loaded into a PostGIS table, ready to publish, in about 5 minutes."
resource: "honua://capability/import.file"
---
# Import data from files

See the [Honua vocabulary](../../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

You'll have a geospatial file loaded into a PostGIS table, ready to publish, in about 5 minutes.

**Prerequisites:** A running server ([quickstart](../../get-started/quickstart.md)) and admin credentials ([authentication](../secure/authentication.md)).

For the rc.2 keep-source behavior and its availability requirements, see
[choose an import coordinate system](choose-import-coordinate-system.md).
The explicit `targetSrid: 4326` example below requests WGS 84 storage; do not
use it when your goal is to retain a projected source's coordinates.

The admin import API accepts a single file per request, streams it into PostGIS, reprojects to your target SRID, and queues large uploads as background jobs automatically. Imports land as database tables — publish them as layers afterward (see [Publish layers](publish-layers.md)).

> Prefer an SDK? The same endpoints are wrapped by `honua-sdk-js` and `honua-sdk-dotnet`. Also available in Honua Console — UI guide coming soon.

## Steps

### 1. Check supported formats

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `GET /api/v1/admin/import/formats`.

Returns the live extension list for your build (`.geojson`, `.json`, `.esrijson`, `.zip`, `.gpkg`, `.gpx`, `.kml`, `.kmz`, `.gml`, `.wkt`, `.wkb`, `.csv`, `.fgb`, `.gdb.zip`, `.parquet`, `.geoparquet`).

### 2. Preview before importing (optional)

Run `POST /api/v1/admin/import/preview` and attach `parcels.geojson` to the `file` form field.

Preview reports detected format, fields, and a `warnings` array without writing any data.

### 3. Upload and import

Run `POST /api/v1/admin/import/upload` with these form values:

| Field | Value |
| --- | --- |
| `file` | `parcels.geojson` |
| `tableName` | `parcels` |
| `targetSrid` | `4326` |

An import creates a new table. When `tableName` already names a table, the import answers `409 Conflict` with code `import.target_exists` and changes nothing, unless `loadMode` says what to do: `Append` adds the file's rows to the table and `Replace` replaces its contents (`CreateOnly` is the default). The result's `targetChange` gives the load mode used, whether the table existed, and its row count before and after the import, and the saved import report records the load mode. The MCP `honua_ingest_dataset` tool takes the same choice as `loadMode` (`createOnly`, `append` or `replace`) and returns `loadMode`, `targetExisted`, `rowsBefore` and `rowsAfter`. When layers are already published from the table, a replacement file must keep every published field with a value that fits its type; otherwise the import fails, names the layers and fields, and leaves the table as it was. A column the replacement leaves empty, whole numbers under a decimal field and numbers under a text field keep the published type; decimal numbers under a whole-number field change the field to decimal numbers, as an append does. Text under a number field is refused. Layer extents follow the new data. Without a key field, a replacement renumbers object IDs in file order, so IDs that clients saved before the replacement can point at different features afterwards.

A Dataset can store one key field: the attribute that identifies each feature across imports. Name it with the `keyField` form value (or JSON property) on a create or a replace. The import checks that every row has a value and that no two rows share one, and fixes the key's type from the column: whole numbers or text (decimal numbers and dates cannot be keys). Whole-number keys match by value: `1.0` matches `1` only in formats with no whole-number type (CSV, KML, GPX, WKT), and text such as `01` never matches a whole-number key. Text keys match byte for byte, with no change of case or spacing. A row without a key value, with a value of the other type, or repeating a key in the same file is rejected and listed in the import report, which also names the key field. Once a Dataset has a key field, later imports use it: naming no key field uses the stored one, and naming a different one is refused with both names. A replacement of a keyed Dataset keeps the object ID of every feature whose key is still present, gives new keys new IDs, and never reuses the ID of a dropped key. An append into a keyed Dataset is refused when a row repeats a key the Dataset already has. Existing Datasets have no key field until an import names one.

Optional form fields: `keyField` (see above), `sourceSrid` (when CRS auto-detection fails), `sourceLayer` (the feature layer to import from a multi-layer GeoPackage, the feature class to import from a file geodatabase, or the shapefile to import from a zip that holds several), `encoding` (CSV only: the text encoding, such as `windows-1252`, `shift_jis` or a code page number such as `1252`), `targetSchema`, `forceBackground`. `targetSchema` must be a configured operational schema: the default (`honua_data`, set by `Database__DefaultOperationalSchema`), `public`, or a schema listed in `Database__OperationalSchemas__0`, `Database__OperationalSchemas__1`, and so on. Any other schema, and always the server metadata schema (`honua`) and PostgreSQL system schemas, returns `400 Bad Request`. Files above the background-job threshold (see `GET /api/v1/admin/import/limits`) return `202 Accepted` with a `jobId` instead of a synchronous result.

An append keeps the column types the table already has, and checks every appended value against them before anything is written. A value marking a missing entry (`NA`, `N/A`, `#N/A`, `NULL`, `NaN`, `-`, `--` or `.`) is stored as empty, and the result warns with the count. Decimal numbers appended to a whole-number column change that column, and the fields of layers published from it, to decimal numbers when every value stays exact (whole numbers up to 2^53, at most 15 significant digits): the type one import of all the rows would have chosen, so the order of the files does not change the result. Any other value that does not fit, such as text in a number column, fails the append and names the column, the number of values and the first features; nothing is appended.

A background append that is interrupted after its rows were stored is finished on the next attempt without adding them again. For an append that runs within the request, send an `Idempotency-Key` header: a retry of the same request with the same key returns the first answer, or finishes the import, and never adds the rows twice. To add the same file again on purpose, use a new key. An append into a table Honua did not create writes in batches and has no such protection.

A Dataset keeps its geometry kind (points, lines or polygons) across appends and replacements, and a replacement keeps the coordinate system of the layers published from it. A file that would change either is refused before anything is written; the message names both kinds or both coordinate systems, and the layers. To change them, import the file as a new Dataset and publish it. A column that first appears in an appended or replacement file is added to the layers already published from the Dataset; columns left out when a layer was published stay out.

### 4. Poll the job (background imports only)

Run `GET /api/v1/admin/import/jobs/{jobId}`, substituting the `jobId` returned by the upload.

Wait for the completed status before publishing. The completed receipt carries
`schema`, `physicalTableName`, and `featuresProcessed`. Use the physical identifiers
in the publish request; `tableName` is the requested logical name. `connectionId`
identifies the unique active registered connection matching the import database.
If no unique match exists, it is null and `warnings` explains that a matching
connection must be registered or selected before publishing. Queued, processing,
failed and cancelled jobs do not expose a usable publication receipt.

Cancel with `POST /api/v1/admin/import/jobs/{jobId}/cancel`; list active jobs with `GET /api/v1/admin/import/jobs`.

#### Where background imports run

The server that accepts the upload stages the file in its configured file storage. Where the import then runs depends on the deployment. The job status reports it as `runner`, together with the `instanceId` of the process running the import:

| Deployment | Runner | `runner` |
|---|---|---|
| Durable job store, with a batch workload (AWS Batch on `aws-serverless`) | The import becomes a durable execution job. A batch worker downloads the staged file from file storage and imports it. | `batch` |
| Durable job store, long-lived servers (ECS, EKS, Compose) | The import becomes a durable execution job. Any server replica's job worker runs it. | `in-process` |
| No durable job store, long-lived server | The server that accepted the upload runs the import. | `in-process` |
| Lambda without a batch runner (no durable job store, or no batch workload) | A background import is refused with `503 Background import service not available` before anything is staged. Imports below the background threshold still run synchronously. | n/a |

The durable job store and its queue are tables in the server's system PostgreSQL database, so a server configured with that database has them; no other service is needed.

A Lambda instance is frozen as soon as it returns a response, so it never runs a background import itself. A batch runner needs shared file storage (`FileStorage__Provider=AwsS3` or `AzureBlob`): a worker on another machine cannot read the API host's local disk. `GET /api/v1/capabilities/manifest` reports the runner this deployment uses as the `import.background` capability.

### 5. Import from a public object URL (alternative to upload)

Run `POST /api/v1/admin/import/upload-url` with this JSON body:

```json
{
  "sourceUrl": "https://s3.amazonaws.com/example-bucket/parcels.gdb.zip",
  "tableName": "parcels",
  "targetSrid": 4326,
  "loadMode": "Replace"
}
```

The server downloads the object directly; redirecting URLs are rejected. `POST /api/v1/admin/import/preview-url` previews the same way.

## Verify

A synchronous import returns the result inline:

```json
{"success": true, "tableName": "parcels", "featureCount": 1250, "format": "GeoJson", "detectedSrid": 4326, "warnings": [], …}
```

`detectedSrid` confirms CRS auto-detection. The table is now discoverable via `GET /api/v1/admin/connections/{id}/tables` and ready to publish.

## Published attributes

File imports promote supported scalar attributes into typed database columns for
filtering and sorting. The `properties` JSON document also retains the source
attributes, including nested objects that cannot become scalar columns.

When you publish both a promoted column and `properties`, both values appear in
feature responses. For example, GeoJSON and OGC feature output can contain
`properties.name` and `properties.properties.name`; FeatureServer output can
contain `attributes.name` and `attributes.properties.name`.

Use the promoted field as the authoritative value for queries, filters, and
sorting. The retained JSON document is a separate field: edits to one database
column do not automatically update the other. If they differ, the server returns
both stored values and evaluates filters and sorting against the promoted field.
Publish only the fields your clients need if you do not want the retained
document in responses. Source attributes that were not promoted remain available
inside that document.

## Detailed polygons

Default imports accept up to 100,000 vertices and 1,000 rings per feature,
subject to the independent 1 MiB geometry WKB limit. All limits apply together;
exceeding one rejects the geometry rather than removing rings or simplifying it.
These bounds accommodate detailed zoning and coastal multipolygons without
requiring a direct database load.

Operators can set `Import__Limits__MaxVertices`, `Import__Limits__MaxRings`, and
`Import__Limits__MaxWkbSize` (bytes) to positive values for their deployment's
resource budget. An error identifies the exceeded bound; review the source
geometry and deployment limits before retrying. `GET /api/v1/admin/import/limits`
reports the effective bounds as `maxVertices`, `maxRings`, and `maxWkbSize`,
alongside the file limits.

A single GeoJSON feature object is also limited to 64 MiB while it streams
(`maxSingleFeatureBytes` in the same response, set with
`Import__Limits__MaxSingleFeatureBytes`). A larger feature is rejected rather
than buffered; split the input or raise the limit.

## Source fields

A source attribute named `created_at` (case insensitive) is kept in the stored
properties document, but the published field of that name is the ingestion audit
timestamp, so the import warns that the source values are hidden. Rename the source
field (for example to `source_created_at`) and import again to publish its values.

Source `objectid` attributes remain source attributes; the storage primary key
and the published layer's primary identifier can be different fields. A file
geodatabase keeps each row's `OBJECTID` as an attribute, including the gaps
deleted rows leave. A GeoServices migration stores each source `OBJECTID` as the
feature's object ID, so IDs held by apps keep resolving to the same features, and
new features continue after the highest one.

## Per-format notes

| Format | Extension | Notes |
| --- | --- | --- |
| GeoJSON | `.geojson`, `.json` | Assumed WGS 84 per the GeoJSON spec. A file holding a single Feature, a bare geometry or a top-level array of features is read as a collection, with a warning. A feature with unreadable geometry (an unclosed ring, empty coordinates, an unknown type, a missing `geometry` member, too many vertices) fails only its own row; create-only imports refuse the file instead. |
| GSR JSON | `.esrijson` | A GSR feature set (attributes and GSR geometry). CRS read from `spatialReference` (`latestWkid`, then `wkid`); without it, `sourceSrid` is required. A feature that is not a JSON object, or whose geometry has an unreadable point or vertex (`null`, `"NaN"`, fewer than two numbers, a number too large to store), fails only its own row; the vertex is never skipped. |
| Shapefile | `.zip` | Must be a zip containing `.shp`/`.dbf`/`.shx`/`.prj`; a raw `.shp` upload is rejected. CRS read from `.prj`, including GSR-style projected definitions with no EPSG code (State Plane, national grids, Transverse Mercator, Lambert and Albers projections), which are matched to the EPSG CRS with the same projection parameters, unit and datum. A definition whose datum is not recognised is not matched; supply `sourceSrid`. Text is decoded in the encoding the `.cpg` file names, or else the one the `.dbf` language driver declares; an encoding the server cannot read fails the import. A shapefile that declares no encoding is read as UTF-8 when its text is valid UTF-8, and otherwise as Windows-1252 with a warning in the result. A zip with several shapefiles needs `sourceLayer` set to one of their names; without it the import fails with a message listing them. The `__MACOSX/` folder, `._` resource forks and `.DS_Store` files that macOS adds to zips are ignored. |
| GeoPackage | `.gpkg` | CRS read from the GeoPackage metadata. Metadata and feature layers must be ordinary SQLite tables. A GeoPackage with several feature layers needs `sourceLayer` set to one layer's table name; without it the import fails with a message listing the layers. BOOLEAN cells may hold `0`/`1` or `true`/`false`; DATETIME cells may use a space or `T` and omit the zone (read as UTC); an empty DATE or DATETIME is a missing value. Any other unreadable cell, or an unreadable geometry blob, fails only its own row, with the column and the expected value. |
| GPX | `.gpx` | WGS 84 by definition. |
| KML / KMZ | `.kml`, `.kmz` | WGS 84 by definition. A file that is not well-formed XML, for example with an unescaped `&`, fails the import with the line and position of the error. `Model` geometries are not supported and fail only their own row; `ExtendedData` fields named `name` or `description` are renamed with a warning so the placemark's own `name` and `description` are preserved. |
| GML | `.gml` | Supply `sourceSrid` when the import reports `import.source_srid_required`. When a `posList` has no `srsDimension` and its number count fits both two and three dimensions, the declared CRS or `sourceSrid` decides; with neither, it is read as two-dimensional WGS 84. A property with several nested values is stored as JSON; a single nested value stays text. A geometry with no members fails its own row. `CompositeSurface` and `CompositeCurve` import as multi-geometries; unsupported aggregates (`PolyhedralSurface`, `Tin`, `TriangulatedSurface`, solids, and topology aggregates) fail only their own row rather than keeping a single member. |
| WKT | `.wkt` | Plain WKT carries no CRS: supply `sourceSrid`, or it is read as WGS 84 with a warning when its coordinates fit. An EWKT `SRID=<n>;` prefix is read. |
| WKB | `.wkb` | One or more concatenated Well-Known Binary geometries, without attributes. A geometry over a size, vertex or ring limit fails only its own row; a malformed or truncated geometry fails the file. The import does not read a CRS from the file; `sourceSrid` is required. |
| CSV | `.csv` | Needs lon/lat columns or a WKT geometry column. A complete `lon`/`lat` or `x`/`y` pair is used before a mixed one such as `x`/`lat`. When a file has both complete pairs, `lon`/`lat` is used, or `x`/`y` when `sourceSrid` is a projected CRS. The delimiter (comma, semicolon, tab or pipe) is detected; in a semicolon-separated file, decimal-comma coordinates such as `11,575490` are read as decimals. Text is read as UTF-8 (or as UTF-16 or UTF-32 with a byte order mark); a file that is not valid UTF-8 is read as Windows-1252, the encoding Excel on Windows saves CSV in, with a warning in the result. Set `encoding` for any other encoding. A column whose values have leading zeros (ZIP codes, FIPS codes) or more digits than a number type holds exactly stays text. |
| FlatGeobuf | `.fgb` | Upload directly, no archive. CRS read from the header; if absent, `sourceSrid` is required or the import is rejected. A feature with an invalid or unsupported geometry fails only its own row. |
| FileGDB | `.gdb.zip` | Zip exactly one `.gdb` directory with its internal files intact (do not flatten). SRID detected from geodatabase metadata when present. One target table per request: when the geodatabase holds more than one feature class, or a feature class and tables that cannot be read, set `sourceLayer` to the feature class to import; without it the import fails with a message naming them. Domains, relationship classes, subtypes, topology rules, and network datasets are detected but not imported; they surface in `warnings`. |
| GeoParquet | `.parquet`, `.geoparquet` | GeoParquet 1.0.0/1.1.0/2.0.0 with one WKB geometry column and planar edges, including native Parquet `GEOMETRY` columns with or without `geo` metadata. Null-geometry rows retain their attributes. An `INTERVAL` column becomes ISO 8601 duration text such as `P1M2DT3.5S`. See the [input contract](#geoparquet-input-contract). |

Homogeneous imports retain their stored geometry family (Point, LineString, Polygon,
and their Multi forms) and target SRID in PostGIS constraints. Table discovery and
publication use those facts for FeatureServer geometry metadata, OGC Features
collection `geometryType` and `storageCrs`, and MCP layer catalog/description metadata.
Null geometries do not change the inferred family. Mixed imports remain generic
`GEOMETRY`. Publishing a mixed table without a `geometryType` fails validation with
`mixed-geometry` rather than advertising a single type. Name one type (`Point`,
`LineString` or `Polygon`; the Multi form selects the same family) and that family's
rows publish as their own layer through a `<table>__honua_pt`, `__honua_ln` or
`__honua_pg` view in the source schema. Validation then reports `mixed-geometry` as a
warning with the row count that will publish, and the layer declares the Multi form
when any of its rows is multi-part. Publish once per type to expose every family. A
replace import of the table keeps these views and recreates them over the new rows;
the views need permission to create a view in the source schema. Existing typed
attribute columns and the complete properties document remain available. Older imports gain these constraints when reimported; republish
existing layers to refresh their catalog geometry metadata.

### GeoParquet input contract

Preview and import validate the required `version`, `primary_column`, per-column `encoding`, and `geometry_types` metadata. The primary geometry name must match the Parquet column exactly, including case. Unknown extension metadata does not substitute for required fields. UTF-8 `geo` metadata is limited to 1 MiB, each explicit CRS definition to 256 KiB, and JSON nesting to 32 levels.

Only WKB geometry encoding is currently accepted. Valid GeoParquet 1.1 native geometry encodings are refused with an explicit WKB-only diagnostic, including geometry stored as a nested Parquet structure. Multiple geometry columns are refused before import writes or preview sampling, rather than discarding secondary geometries. Omitted edges mean `planar`, and malformed edge values are rejected. For explicit or omitted planar edges, import preserves the long-side Cartesian shape of antimeridian-crossing polygons rather than cutting them into short-side coverage. Explicit `edges: "spherical"` in a geographic CRS imports with a warning: vertices are kept unchanged, each edge is stored as a straight segment and an edge crossing the antimeridian is cut there. Spherical edges in a projected CRS and the other non-planar edge models are refused.

An explicit `crs` must be a structurally valid, complete PROJJSON CRS definition that resolves to a supported canonical storage CRS. An authority identifier alone, legacy GeoJSON `crs.properties.name`, or an identifier conflicting with the definition is rejected. A valid definition that cannot be resolved produces an unsupported-CRS diagnostic. Omitting `crs` means OGC:CRS84 (longitude, latitude), stored as SRID 4326. Explicit `crs: null` means unknown CRS and requires an operator-supplied `sourceSrid`; `targetSrid` does not establish the source CRS.

A GeoParquet 2.0 file stores geometry in a native Parquet `GEOMETRY` column and may omit `geo` metadata; the column's Parquet `crs` is then the source of truth. An omitted Parquet `crs` means OGC:CRS84. PROJJSON, `projjson:<key>`, `EPSG:<code>`, `OGC:CRS84` and `srid:<n>` resolve when the CRS is supported; `srid:0` means unknown CRS and needs a `sourceSrid`. Any other CRS string is refused, as is a `geo` CRS that disagrees with the Parquet `crs`. A spherical `GEOGRAPHY` column imports like `edges: "spherical"`; other edge algorithms are refused. A `GEOMETRY` or `GEOGRAPHY` column nested inside a struct is refused, because GeoParquet geometry is a top-level column.

Rows with null geometry remain rows: their IDs and attributes are counted and can be sampled in preview, and are stored on import. Representable struct, list and map attributes retain their JSONB structure, including null versus empty containers. The importer validates every bounded source row before opening the database write path, so a later unsupported nested value or malformed geometry cannot leave earlier append/upsert batches committed. Parquet row groups are read one at a time, subject to the configured memory budget.

Finite coordinate epochs from supported dynamic CRS files are retained through import, durable spatial metadata, publication and same-CRS GeoParquet export. Append and upsert reject an epoch mismatch before changing target rows; failed replacement rolls back the rows and epoch registration together. Export in a different CRS is rejected when an epoch is attached because epoch-aware reprojection is not supported.

Declared XY/XYZ dimensions survive empty WKB geometries. Measured, nonlinear and malformed WKB are refused explicitly; the accepted GeoParquet geometry subset is planar XY/XYZ WKB with one geometry column. Native geometry encodings, non-spherical curved edges and additional geometry columns remain unsupported format capabilities.

When the server cannot detect a source CRS and no `sourceSrid` was supplied, the import fails with the stable error code `import.source_srid_required`.

## Troubleshoot

- **`Shapefile uploads must be a .zip containing .shp and .dbf files.`** (preview) — zip the full shapefile sidecar set instead of uploading `.shp` alone.
- **`Unsupported file format`** or **`File extension '…' is not allowed`** (preview) — the extension is not in your build's `GET /formats` list; convert to a supported format.
- **`Multipart import request is invalid.`** (upload) — the upload endpoint gives this one answer for a raw `.shp`, an unsupported extension and a malformed form. Run the same file through `POST /api/v1/admin/import/preview` to see which it is.
- **Import fails with `import.source_srid_required`** — the file carries no CRS information, or its projected `.prj` matches no EPSG CRS (or several); re-run with `sourceSrid` set to the EPSG code of the source data.
- **A GeoJSON feature has `"geometry": null`** — the feature is imported without geometry and the result's `validationErrors` array carries an `import.geometry_missing` entry with the feature's 1-based `featureIndex`; nothing is added to `warnings`. A feature with no `geometry` member at all is still rejected.
- **`Background import service not available` (503)** — the file exceeds the synchronous size limit (or `forceBackground` was set) and this host has no runner for background imports: a Lambda host without a durable job store and a batch workload, or a host without an import job service. Check `GET /api/v1/admin/import/limits` and the `import.background` capability in `GET /api/v1/capabilities/manifest`; its `reasonCode` is `durable-runner-required` or `shared-file-storage-required`.
- **FileGDB import succeeds but data looks incomplete** — check the `warnings` array; advanced geodatabase constructs are not preserved.

More help: [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Publish layers](publish-layers.md) — turn the imported table into a live layer.
- [Import from GeoServices REST services](import-from-geoservices-rest.md) — import from a live service instead of a file.
- [Publish rasters](publish-rasters.md) — GeoTIFF and other raster imports use a separate endpoint.

## Replacing tables and legacy imports

Imports mark newly created tables with the database comment `honua:import-owned:v1`.
Replacement and abandoned staging cleanup refuse unmarked tables, including tables
published from an existing database. Synchronous file, WFS, and OGC API Features
imports return HTTP `409` with `errorCode: IMPORT_TARGET_NOT_OWNED` and a message
naming the target. Ownership refusal in the file import database helper uses internal/log SQLSTATE
`HN409`; clients should use the stable `errorCode`.
Queued file imports still return HTTP `202`; their terminal job document reports
`Failed` and the same stable `errorCode`, with guidance to choose another target
or explicitly adopt a verified legacy import. Ordinary provider errors remain
sanitized. Validation and authorization failures retain their usual responses.

Tables imported before this ownership marker are **not adopted automatically**.
A layer catalog entry or an `imported_`/`wfs_` name does not prove that an import
created a table. Use a new target name, or have the database owner verify the old
import's provenance and dependencies, take a backup, and explicitly opt in:

```sql
BEGIN;
LOCK TABLE honua_data.imported_example IN EXCLUSIVE MODE;
COMMENT ON TABLE honua_data.imported_example IS 'honua:import-owned:v1';
COMMIT;
```

Substitute the verified physical schema and table name. This grants future imports
permission to replace that table; never apply it to an unrelated customer table.
Existing table comments must be recorded before this explicit adoption replaces them.
New imported tables retain the marker through successful staging promotion. WFS
imports retain the stable `wfs_` prefix for derived target names.

## Coordinate systems

Direct file imports keep the detected source coordinate system when `targetSrid` is omitted
or null. Supply a supported positive `targetSrid` to request reprojection. An explicit
`sourceSrid` overrides the interpretation of input coordinates while `detectedSrid` continues
to report the file metadata. Results report `sourceSrid`, `storedSrid` and `reprojected`.

GeoJSON without a legacy CRS declaration, KML and GPX use their format-defined WGS 84
coordinate system. GeoParquet without a CRS member uses its format-defined CRS84 default.
Plain WKT, GML and CSV without embedded CRS metadata are read as WGS 84 longitude/latitude, with a
warning, when their coordinates fit; the preview reports the same assumption as `assumed`. When most
coordinates cannot be degrees they require `sourceSrid`; a target does not substitute for an unknown source.
In any geographic source system, a row with a longitude beyond ±180 or a latitude beyond ±90 is rejected
and listed in the import report. Unsupported or heterogeneous source systems must be
resolved or split before importing. Existing callers that explicitly send a target retain
that choice.

An edge that spans more than 180° of longitude is read as the shorter path across the ±180°
antimeridian. A shape that crosses it is split there, and is checked for validity after the split.
The result carries a warning, and the import report counts these rows under `antimeridian-split`.
To keep an edge that goes the long way round, add vertices along it. In GeoParquet with planar
edges, such an edge is not read as the shorter path.

In a Web Mercator shapefile, File Geodatabase or GeoServices JSON file, the holes of a polygon that
crosses the antimeridian can be lost. Export such data in longitude and latitude (EPSG:4326).

The Admin preview includes `coordinateSystem` with detected-source provenance, an optional
registry name, the effective source and planned storage SRID, and whether an override is
required. The authenticated read-only coordinate-system lookup,
`GET /api/v1/admin/coordinate-systems`, accepts a code, an EPSG
identifier or literal name text through `q` (1–128 trimmed characters), with `limit` from
1 to 50 (default 20). Registry entries include `code`, `name`, `unit` and `area`; unavailable
registry metadata is null. The MCP `honua_ingest_dataset` tool accepts the same optional
source and target choices. Server-side address geocoding supplies a known source CRS.
