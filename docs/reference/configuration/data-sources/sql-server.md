---
type: reference
title: "SQL Server provider"
description: "Serve SQL Server geometry and geography tables in place and configure opt-in transactional editing on AWS RDS."
---
# SQL Server provider

Honua serves SQL Server `geometry` and `geography` tables as feature layers through
`IFeatureDataProvider`. Layers are read-only by default. External AWS RDS SQL Server
publications can opt into [transactional editing](#transactional-editing).

The default Honua image includes only the PostGIS store. To serve from this provider, use the JIT
full variant (`nightly-jit-full`, `nightly-jit-<sha7>-full` or a release's `-ecs-jit-full` tag) or
build with `HONUA_STORE_PROFILE=full`. The default image refuses this provider's configuration and
connections and names the full variant. See
[data-store variants](../../../guides/operate/nightly-images.md#data-store-variants)
for packaging options and the [RDS runbook](../../../internal/ci/rds-sqlserver-qualification.md)
for the separate ARM64 Native AOT build used to qualify editing.

## Protocol routing

OData collection queries, counts, and streaming responses resolve this provider per layer from the
Metadata v2 storage binding. Providers without native streaming use the same routed reader through
a bounded, materialized page. Read-only bindings return `501 ProviderWriteNotSupported`
for OData create, update, and delete requests, including `$batch` mutations. These
requests stay on the provider selected for the layer.

OGC API Tiles raster (`f=png`) tile requests resolve this provider per collection the same way,
through the provider router; Honua never falls back to the primary provider for a routed
collection's raster tiles. Vector (MVT) tile requests instead return a `501 Not Implemented`
problem response naming the collection and provider: native MVT generation is a per-provider
capability that only the PostGIS provider implements today.

## Supported Versions

| SQL Server | Status | Notes |
|---|---|---|
| 2016 and newer | Supported | Reference target. Uses `geometry::EnvelopeAggregate` for extents. |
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

- Editable feature layers outside the qualified RDS configuration.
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
| `SqlServer:CommandTimeoutSeconds` | `60` | Per-command timeout in seconds. Must be positive. |
| `SqlServer:EnableTransactionalEditing` | `false` | Opt into transactional edits for eligible RDS bindings. |

`Microsoft.Data.SqlClient` handles connection pooling. Each edit transaction uses
one connection for the duration of the transaction.

### Transactional editing

Before enabling edits for an external RDS SQL Server publication, qualify the
release candidate using the [RDS SQL Server edit qualification runbook](../../../internal/ci/rds-sqlserver-qualification.md).
The runbook covers GeoServices, OGC API Features, and WFS transactions.

Set `SqlServer:EnableTransactionalEditing` to `true` and configure the private Secrets
Manager endpoint through `HONUA_AWS_SECRETS_VPCE_DNS`. A writer is available only
for an active SQL Server connection with a nonempty connection ID, secret type `aws`,
an `aws:secretsmanager:` reference, and no inline encrypted connection string.
The provider creates the writer for that binding. The unbound
`IFeatureDataProvider.Writer` remains `null`.

### Per-Layer Storage Mapping

There is no top-level `Layers` configuration section. Declare a SQL Server layer in the Metadata v2
catalog. Use a data connection whose provider name resolves to `sqlserver` (alias `mssql`)
and a relational-table storage binding that references that connection and names the table
and schema. The binding's `options` map the columns.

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

Use names matching `[A-Za-z_][A-Za-z0-9_]*` for the table, schema, catalog,
and published key and geometry fields. Set a schema field's `sourceColumn` to map
a published name to a physical column. This works for the primary key, geometry
and scalar attributes. For example, `objectid` can map to `Record ID` and `status`
can map to `Inspection Status`. The provider quotes each physical name as one
identifier of up to 128 characters and escapes each `]` as `]]`.
Each published field must map to a distinct physical column. The provider compares
column names case-insensitively. Use published field names for filters, ordering,
and edits. The provider returns those names on reads, including locked reads
during edits.

Use one table per layer with a column per scalar attribute. The provider rejects
shared-table mappings with `layerDiscriminatorColumn` and JSON attribute mappings
with `attributesColumn`.

## Supported Operations

| Operation | Status | Implementation |
|---|---|---|
| `IFeatureReader.GetAsync` | Supported | SELECT primary key + geometry (WKB) + attributes. |
| `IFeatureReader.QueryAsync` | Supported | SELECT with attribute/`ObjectIds`/spatial filters and OFFSET/FETCH paging. |
| `IFeatureReader.QueryObjectIdsAsync` | Supported | SELECT primary key only. |
| `IFeatureReader.CountAsync` | Supported | `SELECT COUNT_BIG(*)`. |
| `IFeatureReader.GetExtentAsync` | Supported | `geometry::EnvelopeAggregate`, or `null` for a nonspatial layer. |
| `IFeatureReader.GetEstimatesAsync` | Supported | Combines `CountAsync` + `GetExtentAsync`. |
| `IFeatureReader.QueryFlatGeobufAsync` | Returns `null` (fallback) | Server falls back to the in-process formatter. |
| `IFeatureReader.QueryStatisticsAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.GetTemporalExtentAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.QueryTopFeaturesAsync` | Not supported | Throws `NotSupportedException`. |
| `IFeatureReader.QueryDateBinsAsync` / `QueryBinsAsync` / `QueryH3Async` | Not supported | Throws `NotSupportedException`. |
| Create, update, delete, and batch edits | Opt-in | [Binding-specific transactions on RDS](#transactional-editing). |

### Spatial Filters

| `SpatialRelationship` | Translation (geometry) | Translation (geography) |
|---|---|---|
| `Intersects` | `geom.STIntersects(@filter) = 1` | `geom.STIntersects(@filter) = 1` |
| `EnvelopeIntersects` | `geom.STEnvelope().STIntersects(@filter.STEnvelope()) = 1` | **Not supported** — `STEnvelope` is geometry-only. Use `Intersects` instead, or convert the layer to `geometry`. |
| `Within` | `geom.STContains(@filter) = 1` | `geom.STContains(@filter) = 1` |
| `Contains` | `geom.STWithin(@filter) = 1` | `geom.STWithin(@filter) = 1` |
| `Disjoint` | `geom.STDisjoint(@filter) = 1` | `geom.STDisjoint(@filter) = 1` |
| `Crosses`, `Touches`, `Overlaps`, `Equals`, `WithinDistance`, `BeyondDistance`, `NearestNeighbor` | Not supported in this slice — request a follow-up if needed. | _(same)_ |

`Within` and `Contains` describe the filter geometry relative to the feature.
For a planar `EnvelopeIntersects` request marked as a split antimeridian box,
the provider checks each half separately. With `IncludeNullGeometry`, rows
with SQL `NULL` geometry also qualify if they satisfy the other filters.
An empty spatial value is distinct from SQL `NULL`.

The provider passes plain WKB and an SRID to `geometry::STGeomFromWKB` or
`geography::STGeomFromWKB`. Filters without an SRID inherit the storage SRID.
A conflicting explicit SRID or positive SRID embedded in EWKB is rejected.
Equivalent Web Mercator identifiers such as 102100 and 3857 are accepted.
The provider uses the exact storage SRID for SQL predicates and writes.
Filter conversion preserves Z and M values using ISO WKB type codes. Edits
and returned feature geometries use two-dimensional WKB.

`GetExtentAsync` uses `geometry::EnvelopeAggregate` for both spatial types.
For `geography`, it first reads the coordinates into a planar `geometry` value.
A layer without a geometry column has a null extent and still supports row counts.

### WHERE Clause

The provider parses and parameterizes these simple WHERE expressions in-process.

- `field = literal`, `field <> literal`, `field != literal`
- `field <`, `<=`, `>`, `>=` `literal`
- `field LIKE 'pattern'`, `field NOT LIKE 'pattern'`
- `field IN (literal, literal)`
- `field IS [NOT] NULL`
- Any number of the above joined with `AND`

The parser rejects unsupported expressions with `ArgumentException`.

When a request supplies both `Where` and a translated `SqlFilter`, the provider
checks that the translation matches the canonical expression. It can extract
a supported object ID list into `ObjectIds`.

For standalone filters such as the OGC API Features CQL2 comparison
`type = 'commercial'`, the provider uses the original expression to generate
parameterized T-SQL. It combines that expression with saved and enforced
filters using `AND` and applies any object ID restriction as well. This requires
a complete expression and operators supported by the SQL Server translator.
Boolean literals can serve as conditions on their own or as values in comparisons.
The provider rejects unrecognized SQL fragments and incomplete translations.

### Pagination

Feature and object ID queries reject negative offsets and limits before opening a
database connection. Pagination uses `OFFSET … ROWS FETCH NEXT … ROWS ONLY` for
positive limits. A zero limit returns an empty page. The provider orders pages by
the requested fields and breaks ties with the configured primary key. With no requested
order, it sorts by the primary key alone. Distinct queries use the projected attributes
to break ties. Ordering stays stable across requests while the underlying data is unchanged.

For a limited feature query, the provider checks one extra row to determine
`HasMoreResults`. On a nonempty last page, `TotalCount` is the offset plus the
number of rows returned. The provider runs a separate count when another page
exists or when a positive offset returns an empty page.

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

- **No native output formats.** MVT/FlatGeobuf/Geobuf/GML are produced by the shared
  in-process formatters using the WKB returned by SELECT.
- **No reprojection.** By default, geometry reads and extents require the
  advertised layer CRS to match storage. A caller can request the native storage
  SRID explicitly for output. Counts, object IDs, and attribute-only reads
  do not require an output transformation. Edits with non-null geometry require
  matching layer and storage SRIDs and reject conflicting embedded SRIDs.
- **No ad-hoc `bbox`-only fast paths.** The provider does not currently use
  `STEnvelope` indexing tricks beyond the explicit `EnvelopeIntersects` filter.
- **WHERE grammar is limited.** Use the [supported expressions](#where-clause)
  and supply object IDs separately.
- **OGC API Tiles vector (MVT) requests do not reach SQL Server-backed layers.** Native MVT
  generation is a per-provider capability (`ITileProvider`) that only the PostGIS provider
  implements; a collection whose storage binding routes to SQL Server returns a
  `501 Not Implemented` problem response naming the collection/provider instead of silently
  serving PostGIS data for the same layer id. OData and OGC API Tiles raster (PNG) tiles do
  reach SQL Server-backed layers, routed per layer through `FeatureProviderQueryRouter`. The same MVT
  gap applies to every other secondary/additional provider (Oracle, Redshift, Snowflake,
  Databricks) — none of them implement `ITileProvider` either.
