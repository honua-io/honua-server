---
type: reference
title: "Oracle provider"
description: "Serve standard Oracle Spatial SDO_GEOMETRY tables as read-only feature layers in place; ArcSDE formats are detected and refused."
---
# Oracle provider

Honua exposes standard Oracle Spatial (`SDO_GEOMETRY`) tables as read-only feature layers
through the shared `IFeatureDataProvider` seam. Oracle is the dominant enterprise-geodatabase
backend and the most-requested connect-in-place target after PostGIS / SQL Server / MySQL.

The default Honua builds and shipped container images omit `Honua.Oracle` and
`Oracle.ManagedDataAccess.Core` so default distributions carry no proprietary Oracle assemblies.
To serve from Oracle, opt in explicitly at build time with `-p:HonuaIncludeOracle=true` (or build
a custom JIT container image with `--build-arg HONUA_STORE_PROFILE=full --build-arg HONUA_INCLUDE_ORACLE=true`).
The default PostGIS image refuses this provider's configuration and connections; see
[data-store variants](../../../guides/operate/nightly-images.md#data-store-variants).

This page describes the **read/query slice**. Edits, native MVT, native
FlatGeobuf/Geobuf/GML, statistics aggregates, and enterprise geodatabase proprietary formats are deliberately
out of scope.

## Protocol routing

OData collection queries, counts, and streaming responses resolve this provider per layer from the
Metadata v2 storage binding. Providers without native streaming use the same routed reader through
a bounded, materialized page; Honua never falls back to the primary provider for that layer.
This provider is read-only, so OData create/update/delete requests (including `$batch` mutations)
return `501 ProviderWriteNotSupported` instead of dispatching to the primary provider.

OGC API Tiles raster (`f=png`) tile requests resolve this provider per collection the same way,
through the provider router; Honua never falls back to the primary provider for a routed
collection's raster tiles. Vector (MVT) tile requests instead return a `501 Not Implemented`
problem response naming the collection and provider: native MVT generation is a per-provider
capability that only the PostGIS provider implements today.

## Supported Sources

| Source | Status | Notes |
|---|---|---|
| Oracle Spatial `SDO_GEOMETRY` tables | Supported | Reference target. Standard 2D `SDO_GEOMETRY` columns; `SDO_UTIL.TO_WKBGEOMETRY` returns 2D WKB and any Z/M ordinates are dropped. |
| Oracle Locator (subset of Spatial) | Supported | Same code path; functions used here (`SDO_RELATE`, `SDO_AGGR_MBR`, `SDO_UTIL.*`) are part of Locator. |
| enterprise geodatabase `ST_Geometry` (binary or non-`SDO_GEOMETRY`) | **Refused** | The provider detects non-`SDO_GEOMETRY` column types at first execution and throws `NotSupportedException`. enterprise geodatabase bytes are never decoded. |
| enterprise geodatabase versioned tables (`GDB_FROM_DATE`, `GDB_TO_DATE`, `SDE_STATE_ID`) | **Refused** | Detected from `ALL_TAB_COLUMNS` and rejected with `NotSupportedException`. |

The provider does **not** require any Oracle option beyond Oracle Spatial (or Locator) and
the `ALL_TAB_COLUMNS` SELECT privilege used by the SDO/versioning detection guard.

## Required Oracle Versions

| Oracle | Status | Notes |
|---|---|---|
| 12c and newer | Supported | `OFFSET … FETCH NEXT … ROWS ONLY` pagination requires 12c. |
| 11g R1 | Best-effort | `SDO_UTIL.FROM_WKBGEOMETRY` is available from 11g R1, but pagination falls outside the standard syntax. File a bug if needed. |
| 11g R2 and earlier without `OFFSET/FETCH` | Not supported | The provider emits ANSI pagination; backport requests can fall back to a `ROWNUM` rewrite in a future slice. |

## When to Use

- **Enterprise geodatabase serving** where Oracle holds authoritative `SDO_GEOMETRY` spatial data.
- **Connect-in-place** read publication of existing Oracle tables/views without copying data into PostGIS.
- **Co-existence with enterprise geodatabase-managed schemas** where standard Oracle Spatial layers can be
  served safely while enterprise geodatabase-versioned/`ST_Geometry` layers are intentionally excluded.

The provider is **not** suitable for:

- Editable feature layers (use the PostgreSQL provider).
- enterprise geodatabase proprietary formats (`ST_Geometry`, SDE-binary) — these are refused by design
  for both functional and IP/clean-room compliance reasons.
- enterprise geodatabase versioned tables — versioned-table delta reconciliation is out of scope.
- Native MVT, FlatGeobuf, Geobuf, or GML emission (the in-process formatter handles these).
- Statistics, top-features, date bins, value bins, H3 aggregations, temporal extents,
  KNN/distance filters — these throw `NotSupportedException`.

## Configuration

Register the provider as an additional read backend by enabling the `Oracle` section in your
`appsettings.json`. The provider plugs in alongside the primary backend (PostGIS, DuckDB,
MySQL, SQL Server) and is selected per-layer based on the layer's `DataConnection` provider
name.

```json
{
  "DataSource": { "Provider": "postgres" },
  "Oracle": {
    "Enabled": true,
    "ConnectionString": "User Id=honua;Password=...;Data Source=oracle.example.com:1521/ORCL",
    "CommandTimeoutSeconds": 60
  }
}
```

| Setting | Default | Description |
|---|---|---|
| `Oracle:Enabled` | `true` | Set to `false` to skip provider registration even if the assembly is referenced. Disable for Native AOT publishing profiles. |
| `Oracle:ConnectionString` | _none_ | Default connection string used when a layer's secure connection is unavailable. Prefer secret-store references in production. |
| `Oracle:CommandTimeoutSeconds` | `60` | Per-command timeout in seconds. Must be positive. |

Connection pooling is handled by `Oracle.ManagedDataAccess.Core` (ODP.NET) internally; the
provider opens a fresh `OracleConnection` per operation and lets the driver pool transparently.

### Native AOT note

`Oracle.ManagedDataAccess.Core` uses internal reflection and is **not** Native AOT-compatible.
Deployments published with Native AOT must set `Oracle:Enabled=false` (or otherwise exclude
the assembly). Other relational providers (`Microsoft.Data.SqlClient`, `MySqlConnector`,
`Npgsql`) carry partial trim/AOT limitations as well; this is the most restrictive of the four.

### Per-Layer Storage Mapping

There is no top-level `Layers` configuration section. Declare a Oracle layer in the Metadata v2
catalog: a data connection whose provider name resolves to `oracle` (alias `oracledb`), and a
relational-table storage binding that references that connection and names the table and schema.
The binding's `options` map the columns:

| Option | Value |
|---|---|
| `primaryKeyColumn` | The key column. Defaults to the resource's ID field, then `OBJECTID`. |
| `geometryColumn` | The geometry column. Defaults to the resource's primary geometry field. |
| `storageSrid` (or `srid`) | The stored SRID. Defaults to the resource's storage CRS, then the resource's SRID. |

All identifiers configured on a layer (`TableName`, `SchemaName`, `PrimaryKeyColumn`,
`GeometryColumn`, plus any field referenced in `Where`/`OutFields`/`OrderBy`) must match the
regular identifier pattern `[A-Za-z_][A-Za-z0-9_]*`. Configured names are double-quoted in
emitted SQL, so they are case-preserving (configure them exactly as they exist in Oracle).
The provider rejects any input that fails the allow-list and emits a problem-details response
through the shared exception pipeline.

The enterprise geodatabase / versioning guard (`ALL_TAB_COLUMNS` probe) compares against the configured
identifier values verbatim, so the same case-preserving rule applies to the SDO detection
path. Conventional unquoted Oracle tables (e.g. `CREATE TABLE parcels (...)`) are stored
upper-case in the catalog, so configure them as `PARCELS`. Quoted mixed/lower-case tables
(e.g. `CREATE TABLE "Parcels" (...)`) keep their exact case, so configure them as
`"Parcels"` would appear — `Parcels` here. A case mismatch makes the guard report the
table as non-`SDO_GEOMETRY` and refuse the read.

## enterprise geodatabase / Versioning Detection

At first query execution per binding, the provider probes Oracle's `ALL_TAB_COLUMNS` catalog
once and caches the result:

1. **Column type check.** Reads `DATA_TYPE` for the configured geometry column. Anything
   other than `SDO_GEOMETRY` (BLOB, `ST_GEOMETRY`, etc.) causes the read to throw
   `NotSupportedException` before any geometry bytes are fetched.
2. **Versioning column check.** Looks for `GDB_FROM_DATE`, `GDB_TO_DATE`, or `SDE_STATE_ID`
   on the same table. Any match causes the read to throw `NotSupportedException` naming the
   detected columns.

The guard is the IP / clean-room enforcement point: enterprise geodatabase proprietary formats must never be
decoded. The cache key is the storage layer id; there is no TTL because schema metadata is
stable for the lifetime of a deployment. The connecting user must have SELECT on
`ALL_TAB_COLUMNS` (granted by default).

## Supported Operations

| Operation | Status | Implementation |
|---|---|---|
| `IFeatureReader.GetAsync` | Supported | SELECT primary key + geometry (WKB) + attributes. |
| `IFeatureReader.QueryAsync` | Supported | SELECT with attribute/`ObjectIds`/spatial filters and OFFSET/FETCH paging. |
| `IFeatureReader.QueryObjectIdsAsync` | Supported | SELECT primary key only. |
| `IFeatureReader.CountAsync` | Supported | `SELECT COUNT(*)`. |
| `IFeatureReader.GetExtentAsync` | Supported | `SDO_AGGR_MBR` with `SDO_ORDINATES` extraction. |
| `IFeatureReader.GetEstimatesAsync` | Supported | Combines `CountAsync` + `GetExtentAsync`. |
| `IFeatureReader.QueryFlatGeobufAsync` | Returns `null` (fallback) | Server falls back to the in-process formatter. |
| `IFeatureReader.QueryStatisticsAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.GetTemporalExtentAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.QueryTopFeaturesAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.QueryDateBinsAsync` / `QueryBinsAsync` / `QueryH3Async` | Not supported | Throws `NotSupportedException`. |
| Edits (Create/Update/Delete) | Not supported | `IFeatureDataProvider.Writer` is `null`. |

### Spatial Filters

| `SpatialRelationship` | Translation |
|---|---|
| `Intersects` | `SDO_RELATE(geom, SDO_UTIL.FROM_WKBGEOMETRY(:p), 'mask=ANYINTERACT') = 'TRUE'` |
| `EnvelopeIntersects` | `SDO_RELATE(SDO_GEOM.SDO_MBR(geom), SDO_UTIL.FROM_WKBGEOMETRY(:p), 'mask=ANYINTERACT') = 'TRUE'` |
| `Within` | `SDO_RELATE(geom, SDO_UTIL.FROM_WKBGEOMETRY(:p), 'mask=INSIDE+COVEREDBY') = 'TRUE'` |
| `Contains` | `SDO_RELATE(geom, SDO_UTIL.FROM_WKBGEOMETRY(:p), 'mask=CONTAINS+COVERS') = 'TRUE'` |
| `Disjoint` | `NOT (SDO_RELATE(geom, SDO_UTIL.FROM_WKBGEOMETRY(:p), 'mask=ANYINTERACT') = 'TRUE')` |
| `Crosses`, `Touches`, `Overlaps`, `Equals`, `WithinDistance`, `BeyondDistance`, `NearestNeighbor` | Not supported in this slice — request a follow-up if needed. |

Filter geometries are constructed in-database with `SDO_UTIL.FROM_WKBGEOMETRY(:p)`.
The table above shows the relationship mask. When the filter or layer SRID is a positive
integer, the second geometry argument is that WKB wrapped in the `SDO_GEOMETRY`
constructor `(SDO_GTYPE, SRID, SDO_POINT, SDO_ELEM_INFO, SDO_ORDINATES)` so the filter
carries an explicit SRID. `SDO_CS.MAKE_2D` is not used: Oracle defines it for geometries
with more than two dimensions, and this slice rejects Z/M filters. The two-argument
`FROM_WKBGEOMETRY(blob, srid)` form is not used either: that argument is absent on
Oracle 12c, 18c, and 21c, which this provider supports. `SDO_RELATE` requires a spatial
index on the geometry column — configure one in Oracle before publishing the layer.

`GetExtentAsync` uses `SDO_AGGR_MBR` to compute a layer-wide MBR and reads the
`SDO_ORDINATES` varray (`(minX, minY, maxX, maxY)`) directly.

### WHERE Clause

Simple WHERE expressions are parsed and parameterized in-process. Supported tokens:

- `field = literal`, `field <> literal`, `field != literal`
- `field <`, `<=`, `>`, `>=` `literal`
- `field LIKE 'pattern'`, `field NOT LIKE 'pattern'`
- `field IS [NOT] NULL`
- Any number of the above joined with `AND`

Anything outside this grammar is rejected with `ArgumentException`; full-CQL2 / OData /
GeoServices REST expression translation is not part of this slice.

When a request supplies both `Where` and a translated `SqlFilter`, the provider always
re-parses the canonical `Where` text with its own Oracle parser and ignores the
`SqlFilter`. The shared `ISqlFilterTranslator` pipeline currently registers a PostgreSQL
translator only, so `SqlFilter` fragments cannot be assumed to be valid Oracle SQL.

When a request supplies only a translated `SqlFilter` (no canonical `Where`), the provider
throws `NotSupportedException` rather than pasting Postgres-flavored SQL into an Oracle
query. In practice this means:

- **GeoServices FeatureServer**: works — the handler populates the canonical `Where` text
  alongside the translated `SqlFilter`, so the provider takes the Oracle parser path.
- **WFS 2.0 FES filters, OGC API Features/STAC CQL2 filters, OData `$filter`**: rejected
  at query-build time for Oracle layers in this slice. Either expose the layer through a
  GeoServices/FeatureServer endpoint, or restrict filter usage to providers that register
  their own `ISqlFilterTranslator` (PostGIS, MySQL). Native Oracle/CQL2 filter translation
  is tracked as a follow-up.

### Pagination

Pagination uses `OFFSET … ROWS FETCH NEXT … ROWS ONLY` (Oracle 12c+). When no `OrderBy` is
provided, the provider falls back to ordering by the layer's configured primary key column so
paging is deterministic across requests. To detect `HasMoreResults` without a separate
`COUNT` round-trip, the provider over-fetches one extra row beyond the requested limit,
trims it, and reports `HasMoreResults` based on whether the probe row arrived. `TotalCount`
reflects the size of the returned page only; callers that need the absolute total should use
`CountAsync`.

## Observability

- Activity source: `Honua.Oracle.FeatureStore` — emits spans named
  `oracle.feature.select`, `oracle.feature.count`, `oracle.feature.extent`, and
  `oracle.feature.objectids`, each tagged with `db.system=oracle`, `db.operation=<op>`,
  and `layer.id=<id>`.
- Logging: source-generated structured events (`OracleFeatureLog`) emitted under the
  `Honua.Db.Oracle.Features.FeatureStore.Services.OracleFeatureDataAccess` category and the
  `Honua.Db.Oracle.Features.FeatureStore.Services.OracleSpatialGuard` category. Event ids:
  `7100` (prepared queries), `7101` (unsupported-operation rejection), `7102` (non-SDO
  surface rejection), `7103` (versioned-table rejection). The provider does not emit raw
  Oracle exception messages or connection strings.

## Limitations and Known Gaps

- **Read-only.** Edits, transactions, and `applyEdits` are not implemented.
- **No write-through to enterprise geodatabases.** Out of scope (functional and IP).
- **No enterprise geodatabase format support.** `ST_Geometry`, SDE-binary, and versioned tables are
  detected and refused, never parsed.
- **2D only.** `SDO_UTIL.TO_WKBGEOMETRY` returns 2D WKB; Z/M ordinates on 3D/4D geometries
  are dropped. Matches the behavior of other relational providers.
- **No native output formats.** MVT/FlatGeobuf/Geobuf/GML are produced by the shared
  in-process formatters using the WKB returned by SELECT.
- **No reprojection on output.** `OutputSrid` is ignored; results are returned in the
  layer's storage SRID.
- **WHERE grammar is intentionally narrow.** Use the canonical filter pipeline
  (`SqlFragment`/`Filter`) for complex predicates rather than free-form SQL.
- **Native AOT incompatible.** ODP.NET reflection blocks Native AOT; disable the provider
  in AOT-published images.
