---
type: reference
title: "MySQL/MariaDB provider"
description: "Honua supports MySQL 8.0.12+ and MariaDB 10.6+ as a read-only spatial feature provider."
---
# MySQL/MariaDB provider

Honua supports MySQL 8.0.12+ and MariaDB 10.6+ as a **read-only** spatial feature
provider. This is a thin slice intended for serving spatial data that already
lives in MySQL/MariaDB tables.

The default Honua image includes only the PostGIS store. To serve from this provider, use the JIT
full variant (`nightly-jit-full`, `nightly-jit-<sha7>-full` or a release's `-ecs-jit-full` tag) or
build with `HONUA_STORE_PROFILE=full`. The default image refuses this provider's configuration and
connections and names the full variant; see
[data-store variants](../../../guides/operate/nightly-images.md#data-store-variants).

Use the [PostGIS provider](README.md) for full read/write,
edits, statistics, MVT, and analytics. Use the
[DuckDB provider](duckdb.md) for analytical Parquet workflows.

## Supported Operations

| Operation                                    | Supported? |
|----------------------------------------------|-----------|
| `QueryAsync` (feature read with attributes)  | Yes       |
| `CountAsync`                                 | Yes       |
| `GetExtentAsync` (Point and Polygon/MultiPolygon layers) | Yes       |
| `QueryObjectIdsAsync`                        | Yes       |
| `GetAsync` (single feature by id)            | Yes       |
| `QueryPageAsync` (paged read without count)  | Yes       |
| Spatial filters: Intersects, Within, Contains, Crosses, Touches, Overlaps, Disjoint, Equals, EnvelopeIntersects | Yes |
| Distance filters (Point/MultiPoint layers only) | Yes. MySQL EPSG:4326 uses ellipsoidal `ST_Distance`. MariaDB and SRID 0 keep the visible sphere fallback |
| Attribute `Where`, `SqlFilter`, `ObjectIds`  | Yes       |
| Pagination, `OrderBy`                        | Yes       |
| Edits (Create / Update / Delete)             | **No**    |
| Aggregate statistics, top features, bins     | **No**    |
| Native MVT, FlatGeobuf, Geobuf, GML          | **No**    |
| Streaming GeoJSON                            | **No**    |
| Streaming Feature/Batches (buffered, paged)  | Yes       |
| Temporal / `datetime` filters                | **No** (rejected with `NotSupportedException`) |
| Nearest-neighbor / KNN                       | **No**    |
| Cross-SRID `ST_Transform` of filter geometry | **No**    |
| Replicas / change tracking                   | **No** (no-op stubs)    |

The capability set is published at
`Honua.Core.Features.FeatureStore.Domain.FeatureProviderCapabilities.ReadOnlyMySql`.
Callers must check `SupportsStatistics`, `SupportsNativeMvt`, etc. before
invoking those paths; the provider raises `NotSupportedException` with a
descriptive message for any unsupported operation. The FeatureServer query
handler maps these client-driven capability/shape mismatches to **HTTP 400
Bad Request** rather than HTTP 500, matching the existing `f=fgb`,
WHERE-field, and `Category=MySql` integration-test conventions.

## Version Floor

| Engine | Minimum Version | Notes |
|--------|-----------------|-------|
| MySQL  | 8.0.12 (8.0.18 for `MultiPoint` distance) | EPSG:4326 point extents use `ST_Longitude`/`ST_Latitude`, added in 8.0.12. That release also redefined `ST_X`/`ST_Y` to follow SRS axis order, so 8.0.11 is not a safe floor. On EPSG:4326, distance filters use geodetic `ST_Distance` (WGS 84 ellipsoid, metres); `MultiPoint` distance filters require MySQL 8.0.18+. |
| MariaDB | 10.6 LTS       | No spheroid distance function. Distance filters keep `ST_Distance_Sphere` with the mean radius visible in the SQL. |

MySQL 5.7 is **not** supported; spatial function semantics changed
significantly between 5.7 and 8.0 and the test matrix targets 8.0+.

## Configuration

The service and layer catalog is stored only in a PostgreSQL/PostGIS system database, so a host whose primary data source is MySQL or MariaDB refuses to start, with a message saying so, in any environment other than Development or Test.

Set `DataSource:Provider` to `mysql` (or its alias `mariadb`) and add a `MySql`
section to `appsettings.json`:

```json
{
  "DataSource": {
    "Provider": "mysql"
  },
  "MySql": {
    "ConnectionString": "Server=localhost;Database=honua;User=honua_ro;Password=${MYSQL_PASSWORD};SslMode=Required",
    "EngineFlavor": "Mysql",
    "Layers": [
      {
        "Id": 1,
        "Name": "Parcels",
        "Description": "Parcel boundaries",
        "Schema": "honua",
        "Table": "parcels",
        "GeometryColumn": "geom",
        "PrimaryKeyColumn": "id",
        "Srid": 4326,
        "GeometryType": "Polygon",
        "Attributes": ["name", "area", "type"],
        "AttributeTypes": {
          "name": "VARCHAR",
          "area": "DOUBLE",
          "type": "VARCHAR"
        }
      }
    ],
    "Services": [
      {
        "Name": "ParcelService",
        "Description": "Parcel data service",
        "LayerIds": [1],
        "Capabilities": ["Query"],
        "EnabledProtocols": ["FeatureServer", "OgcFeatures", "Grpc"]
      }
    ]
  }
}
```

### Configuration Reference

| Setting              | Required | Default  | Description |
|----------------------|----------|----------|-------------|
| `ConnectionString`   | Yes      | —        | MySqlConnector connection string. Prefer secret-backed configuration in production. |
| `EngineFlavor`       | No       | `Mysql`  | `Mysql` or `MariaDb` (case-insensitive). Controls per-engine WKB axis-order handling — see [Engine Flavor and Axis Order](#engine-flavor-and-axis-order) below. |
| `Layers`             | Yes      | —        | At least one layer mapping. |

#### Layer settings

| Setting             | Required | Default | Description |
|---------------------|----------|---------|-------------|
| `Id`                | Yes      | —       | Positive integer Honua layer ID (must be unique). |
| `Name`              | Yes      | —       | Display name. |
| `Description`       | No       | `null`  | Catalog description. |
| `Table`             | Yes      | —       | MySQL/MariaDB table or view name. |
| `Schema`            | No       | `null`  | Optional database/schema qualifier. |
| `GeometryColumn`    | Yes      | `geom`  | Geometry column name. |
| `PrimaryKeyColumn`  | Yes      | `id`    | Primary key / object-id column. |
| `Srid`              | Yes      | `4326`  | Storage SRID; must match `ST_SRID(geom)`. `0` is accepted (the MySQL/MariaDB "no SRS" sentinel — distance filters then assume Cartesian lon/lat). Negative values are rejected at startup. |
| `GeometryType`      | No       | `Point` | Used for catalog metadata and to gate distance/extent filters. Accepted: `Point`, `MultiPoint`, `LineString`, `MultiLineString`, `Polygon`, `MultiPolygon`, `GeometryCollection`. `None` is rejected at startup — the provider always selects the geometry column. |
| `Attributes`        | Yes      | `[]`    | Explicit attribute column list. **No schema introspection in this slice.** |
| `AttributeTypes`    | No       | `{}`    | Optional column-type hints for catalog field-type mapping. |

#### Service settings

| Setting             | Default | Description |
|---------------------|---------|-------------|
| `Name`              | —       | Service URL segment. |
| `Description`       | `null`  | Catalog description. |
| `LayerIds`          | `[]`    | Layer IDs in this service. |
| `Capabilities`      | `["Query"]` | `Create`, `Update`, `Delete`, and `Extract` are stripped at startup. |
| `EnabledProtocols`  | `null`  | Optional protocol filter (e.g. `["FeatureServer", "OgcFeatures"]`). |

## Schema Requirements

The provider expects user-managed tables with the following shape:

1. A primary-key column (BIGINT or INT, NOT NULL) named per
   `PrimaryKeyColumn`.
2. A geometry column with the configured `Srid` declared (MySQL 8.0+ supports
   per-column SRID in DDL, and MariaDB 10.6 reads SRID via `ST_SRID`).
3. Optional attribute columns listed under `Attributes`.

A `SPATIAL INDEX` on the geometry column is strongly recommended for
`MBRIntersects`-eligible filters (`Intersects`, `EnvelopeIntersects`). Spatial
indexes require `NOT NULL` on the indexed column. Without a spatial index the
provider falls back to a full table scan; this is functionally correct but
slow.

Example DDL:

```sql
CREATE TABLE parcels (
    id BIGINT PRIMARY KEY,
    geom POLYGON NOT NULL SRID 4326,
    name VARCHAR(64),
    area DOUBLE,
    type VARCHAR(32),
    SPATIAL INDEX(geom)
) ENGINE=InnoDB;
```

## Spatial Filter Mapping

The MySQL provider follows MySQL 8.0+ / MariaDB 10.6+ canonical spatial
function names. The same mapping is applied to `FeatureQuery.SpatialFilter`
and to filter expressions translated through `MySqlSqlFilterTranslator`.

| Honua relationship    | MySQL/MariaDB SQL |
|-----------------------|-------------------|
| `Intersects`          | `MBRIntersects(col, ST_GeomFromWKB(?, srid)) AND ST_Intersects(col, ST_GeomFromWKB(?, srid))` |
| `EnvelopeIntersects`  | `MBRIntersects(col, ST_GeomFromWKB(?, srid))` (index-only, no exact check) |
| `Within`              | `ST_Within(col, ST_GeomFromWKB(?, srid))` |
| `Contains`            | `ST_Contains(col, ST_GeomFromWKB(?, srid))` |
| `Crosses` / `Touches` / `Overlaps` / `Disjoint` / `Equals` | matching `ST_*` function |
| `WithinDistance` (MySQL, EPSG:4326, Point/MultiPoint) | `ST_Distance(col, ST_GeomFromWKB(?, 4326, 'axis-order=long-lat')) <= ?` |
| `BeyondDistance` (MySQL, EPSG:4326, Point/MultiPoint) | `ST_Distance(col, ST_GeomFromWKB(?, 4326, 'axis-order=long-lat')) > ?` |
| `WithinDistance` (MariaDB, or SRID 0) | `ST_Distance_Sphere(col, ST_GeomFromWKB(?, srid), 6371008.8) <= ?` |
| `BeyondDistance` (MariaDB, or SRID 0) | `ST_Distance_Sphere(col, ST_GeomFromWKB(?, srid), 6371008.8) > ?` |
| `NearestNeighbor`     | `NotSupportedException` — not implemented |

On MySQL 8 with a geographic layer, a bounding-box filter is a plain longitude/latitude rectangle:
exact relationships compare it with the feature on planar coordinates, at any width up to the whole
world. Boxes that cross the antimeridian are sent as one polygon on each side of it.

On MySQL 8 with an EPSG:4326 layer, `ST_Distance` is the host geodetic
distance on the WGS 84 ellipsoid and the result is metres. A distance of a
few kilometres, including one degree of longitude at 60°N, stays within
0.05% of that spheroid. MariaDB has no spheroid function, and SRID 0 has
no ellipsoid, so those queries keep `ST_Distance_Sphere` with the mean
Earth radius 6371008.8 m written in the SQL. That sphere is the fallback,
not the EPSG:4326 path, and it is not a WGS 84 spheroid.

Distance filters on layers whose geometry type is anything other than
`Point` or `MultiPoint` raise `NotSupportedException` (`MultiPoint` distance
filters on MySQL EPSG:4326 require MySQL 8.0.18+). When the sphere fallback
(`ST_Distance_Sphere`) is selected on MariaDB or SRID 0, non-`Point` filter
geometries also raise `NotSupportedException`. Buffered distance (`distance > 0`)
on non-distance spatial relationships (`Contains`, `Intersects`, etc.) is not
supported and raises `NotSupportedException`. The guards are applied uniformly
in `MySqlFeatureQueryBuilder.Spatial` and `MySqlSqlFilterTranslator`.

Distance filters also require the layer SRID to be **EPSG:4326** (WGS84)
or **SRID 0** (Cartesian, lon/lat-assumed). The sphere function raises
`ER_INVALID_GIS_DATA` on projected SRSes such as EPSG:3857, and other
geographic SRSes are a different ellipsoid. The provider rejects them at
the query builder / filter-translator boundary so callers get a
descriptive `NotSupportedException` rather than an engine error. Pre-project
the layer to EPSG:4326 before issuing distance filters.

## Engine Flavor and Axis Order

MySQL 8 and MariaDB 10.6 differ in how they encode WKB for geographic SRSes. The
provider exposes an `EngineFlavor` setting so the right WKB I/O option is picked
at startup:

| `EngineFlavor` | Apply when                  | WKB I/O behaviour                                                                                                              |
|----------------|----------------------------|-------------------------------------------------------------------------------------------------------------------------------|
| `Mysql`        | Oracle MySQL 8.0.12+        | The provider emits `'axis-order=long-lat'` on `ST_AsWKB` and `ST_GeomFromWKB` so geographic SRSes (e.g. EPSG:4326) produce and consume canonical X/Y WKB regardless of the SRS-defined axis order. The option is permitted-but-ignored on projected SRSes (e.g. EPSG:3857). |
| `MariaDb`      | MariaDB 10.6+               | The provider uses the 2-argument `ST_GeomFromWKB(wkb, srid)` form. MariaDB does not support the third axis-order argument and does not enforce SRS-based axis order, so WKB-natural X/Y already matches the canonical Honua contract. |

**Symptom of a wrong flavor.** With `EngineFlavor=MariaDb` against MySQL 8 (or
the inverse), filter geometries and returned feature geometries are interpreted
in the wrong axis order. On EPSG:4326 this manifests as features near
"Antarctica" returning when the caller asked for North America (the bounding
box is interpreted as `(lat, lon)` instead of `(lon, lat)`), or as a hard
runtime error if the engine rejects the unsupported argument count.

**Connecting through PlanetScale or another MySQL-compatible proxy** typically
warrants `Mysql`. Confirm by running `SELECT VERSION()`; values containing
"MariaDB" indicate the MariaDB flavor.

## SRID Handling

MySQL/MariaDB do not provide a portable `ST_Transform`. The provider
**rejects** spatial filters whose `Srid` differs from the layer SRID:

```
NotSupportedException: Cross-SRID spatial filters are not supported by the
MySQL/MariaDB provider (layer SRID is 4326, filter SRID is 3857). Pre-project
filter geometries to the layer SRID before querying.
```

Output SRID transforms (`FeatureQuery.OutputSrid`) are likewise rejected.
Callers must pre-project geometries before invoking the provider.

## Extent Behaviour and Limitations

`GetExtentAsync` is supported for two geometry-type families, each with its own
SQL pattern:

- **Point layers** — `MIN/MAX(ST_X(geom))` and `MIN/MAX(ST_Y(geom))` aggregated
  over the (filtered) table.
- **Polygon / MultiPolygon layers** — `ST_PointN(ST_ExteriorRing(ST_Envelope(geom)), 1)`
  for the lower-left corner and `... PointN(..., 3)` for the upper-right, each
  aggregated with `MIN`/`MAX`.

Other geometry types (MultiPoint, LineString, MultiLineString,
GeometryCollection) raise `NotSupportedException`. The slice rejects them
because:

- `ST_X` / `ST_Y` are documented as Point-only on MySQL.
- `ST_Envelope` of a degenerate (vertical or horizontal) LineString returns a
  LineString rather than a Polygon, so `ST_ExteriorRing` returns NULL.
- The two-argument `ST_SRID(geom, srid)` "retag" form used previously is
  **MySQL-only** — MariaDB only exposes the read accessor. Avoiding it keeps the
  emitted SQL portable.

Compute extents in the application layer or migrate to a PostGIS-backed layer
when the rejected types are needed.

The aggregation is **O(n)** on the table or filtered subset, even for the
supported types. For large tables, cache the extent with the layer metadata;
do not call `GetExtentAsync` on every request.

### Axis order

`ST_X` / `ST_Y` return the first / second stored axis. For a geographic SRS such
as EPSG:4326, MySQL 8 reports values in the SRS's declared axis order
(latitude-first), while MariaDB reports them in WKB order. The provider does
not normalise this — extent values are returned "as stored". Callers that need
canonical longitude-first results should configure the layer SRID accordingly
or post-process the extent.

## Identifier Quoting

All table, schema, primary-key, geometry-column, attribute-column, and
`OrderBy` field identifiers are backtick-quoted. Configuration is validated
at startup: any identifier containing characters outside `[a-zA-Z0-9_]` is
rejected with a descriptive message. Embedded backticks in catalog names
(rare) are doubled per MySQL convention.

Field references inside the legacy `Where` string are checked against the
configured layer mapping (primary-key, geometry, attribute columns;
case-insensitive match) **before** SQL is generated. A reference to an
undeclared column raises `ArgumentException` so protocol adapters return
HTTP 400 instead of leaking the eventual MySQL error as HTTP 500. Use
explicit `Attributes` configuration to expose every column you intend to
filter on.

## Connection Pooling

The provider builds a singleton `MySqlConnector.MySqlDataSource` from the
configured connection string. Configure pooling on the connection string
(`Pooling=true;MinimumPoolSize=...;MaximumPoolSize=...`); the provider does
not override these knobs.

## Telemetry

Each query opens a `mysql.<operation>` activity span on the
`Honua.MySql.FeatureDataAccess` `ActivitySource`, tagged with
`db.system=mysql`, `db.operation`, and `layer.id`. Failures set
`ActivityStatusCode.Error` with the underlying exception message and emit a
structured `MySqlLog.QueryFailed` event (EventId 8902).

The `Honua.MySql.FeatureDataAccess` source is registered with the central
OpenTelemetry tracer in `Honua.ServiceDefaults`, so spans are exported to the
configured OTLP endpoint when tracing is enabled.

## Readiness Probe

The `/healthz/ready` endpoint resolves the provider's `IDatabaseHealthChecker`
and runs a `SELECT 1` against the same pooled `MySqlDataSource` the feature
store uses. Health-check failures (EventId 8903, level Warning) flip readiness
to `Database unavailable` (HTTP 503, body `Not Ready`). Command timeout is
fixed at 5 seconds. No registration is required beyond setting
`DataSource:Provider=mysql`/`mariadb`; the checker is wired alongside the rest
of the MySQL services.

## Testing

The provider is exercised nightly through the full HTTP stack against a MySQL 8
instance: GeoServices FeatureServer, OGC API Features, OData, and tiles (TileJSON plus a
raster PNG tile; vector MVT is out of scope, see the limitations below). MySQL 8 is the
canonical engine; MariaDB 10.6 is supported via the same SQL surface and verified
manually.

## Limitations Summary

- Read-only. No `applyEdits`, no replicas, no change tracking. The provider
  registers no-op stubs for `IFeatureWriter`, `IReplicaRepository`, and
  `IChangeTracker` so DI activation succeeds for protocol handlers that expect
  them; calls to write-shaped APIs raise `NotSupportedException`.
- No schema introspection — declare attribute columns in configuration.
- No native MVT, FlatGeobuf, Geobuf, GML; no streaming GeoJSON.
  FeatureServer rejects `f=fgb` with HTTP 400 (`Unsupported output
  format`) when the layer is backed by MySQL/MariaDB; the provider
  does not implement `IFlatGeobufFeatureStore`, and the dispatch
  guard mirrors the existing `f=geobuf` check.
- Streaming `Feature` / batch paths are supported as a buffered, paged fallback
  over the standard select path (no native MySQL cursor). Use small batches for
  large datasets.
- **Deterministic pagination.** When the caller does not supply a
  `FeatureQuery.OrderBy` and the query has a `Limit` or `Offset`, the provider
  emits `ORDER BY <primary key> ASC` automatically. This applies uniformly to
  `QueryAsync`, `QueryPageAsync`, `QueryObjectIdsAsync`, and the
  `IStreamingFeatureStore` paths so consumers cannot accidentally observe
  duplicated or skipped rows when they advance through pages. Caller-supplied
  `OrderBy` is honored verbatim; non-paginated reads do not gain an injected
  sort.
- **Offset without limit.** `Offset > 0` with no `Limit` (e.g. OData `$skip`
  without `$top`) is rewritten as `LIMIT 18446744073709551615 OFFSET <n>` —
  the canonical MySQL "skip N, take all remaining" idiom from the [MySQL
  reference](https://dev.mysql.com/doc/refman/8.4/en/select.html). MySQL
  rejects bare `OFFSET` without `LIMIT` as a syntax error, so the builder
  emits the BIGINT UNSIGNED max as a sentinel literal. Combined `Limit` +
  `Offset` is unaffected.
- No statistics, top-features, bins, H3, density, cluster, buffer-aggregate, or
  spatial-join paths.
- No temporal (`datetime`) filters — OGC API Features `datetime`, STAC
  temporal search, and OData time-window predicates raise
  `NotSupportedException`. Apply temporal filtering in the calling layer or
  use a PostGIS-backed layer.
- No KNN / nearest-neighbor.
- No `ST_Transform`; cross-SRID filters fail with a descriptive error.
- Distance filters require Point/MultiPoint geometry. The point-only guard is
  enforced both for `FeatureQuery.SpatialFilter` and for CQL2 distance
  predicates translated through `MySqlSqlFilterTranslator`.
- Distance filters require the layer SRID to be EPSG:4326 or SRID 0.
  Other SRIDs raise `NotSupportedException` ("Distance spatial filters
  require the layer SRID to be EPSG:4326 or SRID 0"). The same dual-guard
  contract applies — both `FeatureQuery.SpatialFilter` and CQL2 distance
  predicates are checked.
- Extent queries are supported only for Point, Polygon, and MultiPolygon
  layers. MultiPoint, LineString, MultiLineString, and GeometryCollection
  layers raise `NotSupportedException`.
- Per-row extent is O(n); cache the result.
- Invalid `GeometryType` configuration values are rejected at startup (no
  silent fallback to `Point`); `None` is also rejected because the provider
  unconditionally selects the geometry column.
- WKB axis order is engine-specific. `EngineFlavor=Mysql` adds the
  `'axis-order=long-lat'` option to `ST_AsWKB` and `ST_GeomFromWKB`;
  `EngineFlavor=MariaDb` uses the 2-argument forms. Misconfiguration produces
  swapped lon/lat at runtime. Default is `Mysql`.

## Cloud-Hosted Deployment Notes

- **Amazon RDS for MySQL / MariaDB** — supported. Use SSL/TLS by setting
  `SslMode=Required` (or `VerifyCA`) in the connection string.
- **Amazon Aurora MySQL-compatible** — supported with the cluster writer
  endpoint. Aurora's serverless v2 mode works for read traffic.
- **Azure Database for MySQL Flexible Server** — supported. Enforce TLS via
  parameter `require_secure_transport` and use the public endpoint or
  Private Endpoint.
- **Google Cloud SQL for MySQL** — supported. Enable Private IP and use the
  Cloud SQL Auth Proxy for IAM-based authentication.
- **PlanetScale (Vitess)** — best-effort. PlanetScale's spatial support
  depends on the underlying MySQL major version; confirm 8.0.12+ before
  enabling.

In all hosted environments, prefer secret-backed configuration for
`ConnectionString` (e.g. `aws:secretsmanager:...`, `env:...`, Azure Key
Vault) and a dedicated read-only database role.
