---
type: reference
title: "SQL Server provider"
description: "Serve SQL Server geometry and geography tables as feature layers in place (read-only by default, opt-in transactional editing for external AWS RDS connections)."
---
# SQL Server provider

Honua exposes SQL Server (`geometry` and `geography`) tables as feature layers
through the shared `IFeatureDataProvider` seam. Layers are read-only by default; opt-in
transactional editing for bound external AWS RDS SQL Server connections is gated by
`SqlServer:EnableTransactionalEditing` (default `false`) and a non-empty
`HONUA_AWS_SECRETS_VPCE_DNS` environment variable. SQL Server is the Tier 1 enterprise
backend for organizations standardized on Microsoft data platforms.

The default Honua image includes only the PostGIS store. To serve from this provider, use the JIT
full variant (`nightly-jit-full`, `nightly-jit-<sha7>-full` or a release's `-ecs-jit-full` tag) or
build with `HONUA_STORE_PROFILE=full`. The default image refuses this provider's configuration and
connections and names the full variant; see
[data-store variants](../../../guides/operate/nightly-images.md#data-store-variants).

This page describes the **read/query slice** and the gated **transactional editing** path for
bound AWS Secrets Manager connections. Native MVT, native FlatGeobuf/Geobuf/GML, statistics
aggregates, and admin UI integration are deliberately out of scope.

## Protocol routing

OData collection queries, counts, and streaming responses resolve this provider per layer from the
Metadata v2 storage binding. Providers without native streaming use the same routed reader through
a bounded, materialized page; Honua never falls back to the primary provider for that layer.
By default this provider is read-only (`IFeatureDataProvider.Writer` is `null`), so OData
create/update/delete requests (including `$batch` mutations) return `501 ProviderWriteNotSupported`
instead of dispatching to the primary provider. When `SqlServer:EnableTransactionalEditing=true`
is set for an eligible bound AWS RDS connection, edits execute through the per-binding writer;
see [Configuration](#configuration) and [Testing](#testing).

OGC API Tiles raster (`f=png`) tile requests resolve this provider per collection the same way,
through the provider router; Honua never falls back to the primary provider for a routed
collection's raster tiles. Vector (MVT) tile requests instead return a `501 Not Implemented`
problem response naming the collection and provider: native MVT generation is a per-provider
capability that only the PostGIS provider implements today.

## Supported Versions

| SQL Server | Status | Notes |
|---|---|---|
| 2016 and newer | Supported | Reference target. Uses `geometry::EnvelopeAggregate` / `geography::EnvelopeAggregate` for extent. |
| 2012, 2014 | Best-effort | `EnvelopeAggregate` is available since 2012, but the provider has not been validated on these versions. File a bug if you observe a regression. |
| 2008 R2 and earlier | Not supported | Missing required spatial functions. |
| Azure SQL Database / Managed Instance | Supported | Treat as 2016+ in this matrix. |

The provider does **not** require any feature flag at the database level beyond the
default spatial features that ship with SQL Server.

## When to Use

- **Tier 1 enterprise integrations** where SQL Server already holds authoritative spatial data.
- **Read-only publication** of existing spatial tables/views without copying data into PostGIS.
- **Cloud-hosted SQL Server** (Azure SQL DB, Managed Instance, RDS for SQL Server, GCP Cloud SQL).

The provider is **not** suitable for:

- Unbound editable feature layers or deployments without `SqlServer:EnableTransactionalEditing=true` and an eligible AWS Secrets Manager connection binding (use the PostgreSQL provider).
- Native MVT, FlatGeobuf, Geobuf, or GML emission (the in-process formatter handles these).
- Statistics, top-features, date bins, value bins, H3 aggregations, temporal extents,
  spatial analytics, or KNN/distance filters — these throw `NotSupportedException` and are
  reported as unsupported in `FeatureProviderCapabilities`.

## Configuration

Register the provider as an additional read backend by enabling the `SqlServer` section
in your `appsettings.json`. The provider plugs in alongside the primary backend (PostGIS or
DuckDB) and is selected per-layer based on the layer's `DataConnection` provider name.

```json
{
  "DataSource": { "Provider": "postgres" },
  "SqlServer": {
    "Enabled": true,
    "ConnectionString": "Server=mssql.example.com,1433;Database=geo;User Id=honua;Password=...;Encrypt=True;TrustServerCertificate=False",
    "CommandTimeoutSeconds": 60
  }
}
```

| Setting | Default | Description |
|---|---|---|
| `SqlServer:Enabled` | `true` | Set to `false` to skip provider registration even if the assembly is referenced. |
| `SqlServer:ConnectionString` | _none_ | Default connection string used when a layer's secure connection is unavailable. Prefer secret-store references in production. |
| `SqlServer:EnableTransactionalEditing` | `false` | Opt-in gate enabling per-binding transactional edits (`CreateWriterForBinding`) for active `sqlserver` connections backed by `aws:secretsmanager:` references (with `ConnectionStringEncrypted` unset). Also requires `HONUA_AWS_SECRETS_VPCE_DNS` to be set. Top-level `IFeatureDataProvider.Writer` remains `null`. |
| `HONUA_AWS_SECRETS_VPCE_DNS` (env var) | _none_ | Required private Secrets Manager VPC endpoint DNS name for transactional editing. `EditingEnabled` stays `false` (and `CreateWriterForBinding` returns `null`) when this variable is unset or whitespace. |
| `SqlServer:CommandTimeoutSeconds` | `60` | Per-command timeout in seconds. Must be positive. |

Connection pooling is handled by `Microsoft.Data.SqlClient` internally; the provider opens
a fresh `SqlConnection` per operation and lets the client library pool transparently.

### Per-Layer Storage Mapping

There is no top-level `Layers` configuration section. Declare a SQL Server layer in the Metadata v2
catalog: a data connection whose provider name resolves to `sqlserver` (alias `mssql`), and a
relational-table storage binding that references that connection and names the table and schema.
The binding's `options` map the columns:

| Option | Value |
|---|---|
| `primaryKeyColumn` | The key column. Defaults to the resource's ID field, then `OBJECTID`. |
| `geometryColumn` | The geometry column. Defaults to the resource's primary geometry field. |
| `storageSrid` (or `srid`) | The stored SRID. Defaults to the resource's storage CRS, then the resource's SRID. |
| `geometryType` | `geometry` (default) or `geography`; see below. |

The `geometryType` option accepts:

- `"geometry"` (default) — planar SQL Server `geometry` column. Distances are in CRS units.
- `"geography"` — geodetic SQL Server `geography` column. Distances are in meters on the
  reference spheroid; lat/lon datasets should explicitly opt in to this mode.

All identifiers configured on a layer (`TableName`, `SchemaName`, `CatalogName`,
`PrimaryKeyColumn`, `GeometryColumn`, plus any field referenced in WHERE/`OutFields`/
`OrderBy`) must match the regular SQL identifier pattern `[A-Za-z_][A-Za-z0-9_]*`. The
provider rejects any input that fails the allow-list and emits a problem-details response
through the shared exception pipeline.

## Supported Operations

| Operation | Status | Implementation |
|---|---|---|
| `IFeatureReader.GetAsync` | Supported | SELECT primary key + geometry (WKB) + attributes. |
| `IFeatureReader.QueryAsync` | Supported | SELECT with attribute/`ObjectIds`/spatial filters and OFFSET/FETCH paging. |
| `IFeatureReader.QueryObjectIdsAsync` | Supported | SELECT primary key only. |
| `IFeatureReader.CountAsync` | Supported | `SELECT COUNT_BIG(*)`. |
| `IFeatureReader.GetExtentAsync` | Supported | `geometry::EnvelopeAggregate` / `geography::EnvelopeAggregate`. |
| `IFeatureReader.GetEstimatesAsync` | Supported | Combines `CountAsync` + `GetExtentAsync`. |
| `IFeatureReader.QueryFlatGeobufAsync` | Returns `null` (fallback) | Server falls back to the in-process formatter. |
| `IFeatureReader.QueryStatisticsAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.GetTemporalExtentAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.QueryTopFeaturesAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.QueryDateBinsAsync` / `QueryBinsAsync` / `QueryH3Async` | Not supported | Throws `NotSupportedException`. |
| Edits (Create/Update/Delete) | Opt-in (gated) | Top-level `IFeatureDataProvider.Writer` is `null`. `CreateWriterForBinding` returns a transactional writer only when `SqlServer:EnableTransactionalEditing=true`, `HONUA_AWS_SECRETS_VPCE_DNS` is set to a non-whitespace value, and the layer uses an active `sqlserver` connection with `SecretType=aws`, an `aws:secretsmanager:` `SecretRef`, and no inline `ConnectionStringEncrypted`. |

### Spatial Filters

| `SpatialRelationship` | Translation (geometry) | Translation (geography) |
|---|---|---|
| `Intersects` | `geom.STIntersects(@filter) = 1` | `geom.STIntersects(@filter) = 1` |
| `EnvelopeIntersects` | `geom.STEnvelope().STIntersects(@filter.STEnvelope()) = 1` | **Not supported** — `STEnvelope` is geometry-only. Use `Intersects` instead, or convert the layer to `geometry`. |
| `Within` | `geom.STWithin(@filter) = 1` | `geom.STWithin(@filter) = 1` |
| `Contains` | `geom.STContains(@filter) = 1` | `geom.STContains(@filter) = 1` |
| `Disjoint` | `geom.STDisjoint(@filter) = 1` | `geom.STDisjoint(@filter) = 1` |
| `Crosses`, `Touches`, `Overlaps`, `Equals`, `WithinDistance`, `BeyondDistance`, `NearestNeighbor` | Not supported in this slice — request a follow-up if needed. | _(same)_ |

Filter geometries are parsed with `geometry::STGeomFromWKB(@wkb, @srid)` (or
`geography::STGeomFromWKB`). When the spatial filter does not specify an SRID, the
provider falls back to the layer's `StorageSrid` so the comparison is in a single CRS.

`GetExtentAsync` uses `geometry::EnvelopeAggregate` for planar layers and
`geography::EnvelopeAggregate` for geodetic layers. Corner extraction reads
`STPointN(n).STX` / `.STY` for `geometry` and `STPointN(n).Long` / `.Lat` for `geography`,
since SQL Server exposes a different point-coordinate API per spatial type.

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
re-parses the canonical `Where` text with its own SQL Server parser and ignores the
`SqlFilter`. The shared `ISqlFilterTranslator` pipeline currently only registers a
PostgreSQL translator, so `SqlFilter` fragments cannot be assumed to be valid T-SQL.

### Pagination

Pagination uses `OFFSET … ROWS FETCH NEXT … ROWS ONLY` (T-SQL standard since SQL Server
2012). When no `OrderBy` is provided, the provider falls back to ordering by the layer's
configured primary key column so paging is deterministic across requests. To detect
`HasMoreResults` without a separate `COUNT` round-trip, the provider over-fetches one
extra row beyond the requested limit, trims it, and reports `HasMoreResults` based on
whether the probe row arrived. `TotalCount` reflects the size of the returned page only;
callers that need the absolute total should use `CountAsync`.

## Observability

- Activity source: `Honua.SqlServer.FeatureStore` — emits spans named
  `sqlserver.feature.select`, `sqlserver.feature.count`, and `sqlserver.feature.extent`,
  each tagged with `layer.id`.
- Logging: source-generated structured events (`SqlServerFeatureLog`) emitted under the
  `Honua.Db.SqlServer.Features.FeatureStore.Services.SqlServerFeatureDataAccess` category
  (event ids `7000` for prepared queries, `7001` for unsupported-operation rejections).
  The provider does not emit raw SQL exception messages or connection strings.

## Testing

The provider is exercised nightly through the full HTTP stack (PostGIS primary plus SQL
Server as a secondary connection) against a SQL Server 2022 instance: GeoServices
FeatureServer, OGC API Features, OData, and OGC API Tiles raster (PNG) tiles. Vector (MVT)
tiles are not exercised — see the limitations below.

Opt-in transactional editing on external AWS RDS SQL Server publications requires passing the
protected ARM64 Native AOT qualification gate; see the
[RDS SQL Server edit qualification](../../../internal/ci/rds-sqlserver-qualification.md) runbook.

## Limitations and Known Gaps

- **Read-only by default.** Top-level `IFeatureDataProvider.Writer` is `null`. Transactional editing is opt-in via `SqlServer:EnableTransactionalEditing=true` plus a non-whitespace `HONUA_AWS_SECRETS_VPCE_DNS`, and is restricted to active `sqlserver` connections using `aws:secretsmanager:` secret references (with `ConnectionStringEncrypted` unset); see [Testing](#testing) for the ARM64 Native AOT qualification gate.
- **No native output formats.** MVT/FlatGeobuf/Geobuf/GML are produced by the shared
  in-process formatters using the WKB returned by SELECT.
- **No reprojection on output.** `OutputSrid` is ignored; results are returned in the
  layer's storage SRID.
- **No ad-hoc `bbox`-only fast paths.** The provider does not currently use
  `STEnvelope` indexing tricks beyond the explicit `EnvelopeIntersects` filter.
- **WHERE grammar is intentionally narrow.** Use the canonical filter pipeline
  (`SqlFragment`/`Filter`) for complex predicates rather than free-form SQL.
- **OGC API Tiles vector (MVT) requests do not reach SQL Server-backed layers.** Native MVT
  generation is a per-provider capability (`ITileProvider`) that only the PostGIS provider
  implements; a collection whose storage binding routes to SQL Server returns a
  `501 Not Implemented` problem response naming the collection/provider instead of silently
  serving PostGIS data for the same layer id. OData and OGC API Tiles raster (PNG) tiles do
  reach SQL Server-backed layers, routed per layer through `FeatureProviderQueryRouter`. The same MVT
  gap applies to every other secondary/additional provider (Oracle, Redshift, Snowflake,
  Databricks) — none of them implement `ITileProvider` either.
