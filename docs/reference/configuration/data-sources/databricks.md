---
type: reference
title: "Databricks provider (read-only, best-effort)"
description: "Serve tables from a Databricks SQL Warehouse as read-only feature layers over the Statement Execution REST API."
resource: "honua://capability/provider.databricks"
---
# Databricks provider (read-only, best-effort)

The Databricks provider serves Honua feature layers from tables/views in a Databricks
SQL Warehouse. It plugs in alongside the primary backend (PostGIS, DuckDB, or MySQL)
through the shared feature-provider router: any layer whose backing `DataConnection`
resolves to the `databricks` provider is read through this implementation.

The default Honua image includes only the PostGIS store. To serve from this provider, use the JIT
full variant (`nightly-jit-full`, `nightly-jit-<sha7>-full` or a release's `-ecs-jit-full` tag) or
build with `HONUA_STORE_PROFILE=full`. The default image refuses this provider's configuration and
connections and names the full variant; see
[data-store variants](../../../guides/operate/nightly-images.md#data-store-variants).

> **Status: best-effort, read-only.** Databricks has no first-class .NET ADO.NET
> driver, so this provider is an HTTP read-through adapter over the Databricks **SQL
> Statement Execution REST API**, closer in shape to the GeoServices REST provider than to
> the in-process RDBMS providers. A hardening follow-up is expected. Read the
> [limitations](#limitations) before relying on it in production.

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

## How it works

Each Honua query is translated to Databricks SQL text and submitted to a SQL Warehouse
over HTTPS with bearer-token (PAT/OAuth) authentication:

1. **Submit** — `POST /api/2.0/sql/statements/` with the SQL statement, the warehouse
   id, any named parameters, `disposition=INLINE`, `format=JSON_ARRAY`, and
   `wait_timeout=0s`, so the warehouse returns the statement id at once and Honua can cancel
   the statement by id if the request is aborted or times out. With
   `Databricks__CommandTimeoutSeconds=5` the submit instead waits up to 5 seconds on the
   warehouse (`on_wait_timeout=CANCEL`).
2. **Poll** — when the statement is `PENDING`/`RUNNING`, poll
   `GET /api/2.0/sql/statements/{statement_id}` after 50 ms, then double the delay up to the
   configured interval until the state is `SUCCEEDED` (or the command-timeout budget elapses).
3. **Page** — read the inline `result.data_array` rows and follow
   `result.next_chunk_internal_link` to collect additional chunks.

Geometry is requested as a WKB hex string via `hex(st_asbinary(<geometry-column>))` and
decoded to the canonical feature geometry without an external geometry library. Extent
queries use `st_xmin`/`st_ymin`/`st_xmax`/`st_ymax` aggregates. These `ST_*` functions
require a Databricks runtime / DBSQL with spatial-function support.

## Requirements

- A running **Databricks SQL Warehouse** and its warehouse id.
- A **personal access token** (PAT) or OAuth bearer token with read access to the
  target catalog/schema/tables.
- For geometry/extent: a Databricks runtime / DBSQL that exposes the spatial `ST_*`
  functions used above.

The admin connection test requires a public workspace address. It resolves and checks
addresses when opening each connection, connects directly without an environment proxy,
and does not follow redirects.

## Configuration

Bound from the `Databricks` configuration section (environment variables shown with the
`__` section separator):

| Key | Required | Description |
| --- | --- | --- |
| `Experimental__Features__DatabricksProvider` | yes | **Required opt-in.** Without it the provider is never registered, and setting `Databricks__Enabled=true` throws at startup. |
| `Databricks__Enabled` | no (default `true`) | Set `false` to compile the provider in but skip its DI registration. |
| `Databricks__Host` | yes | Absolute HTTPS workspace URL, e.g. `https://dbc-abc123.cloud.databricks.com`. |
| `Databricks__WarehouseId` | yes | SQL Warehouse id statements execute against. |
| `Databricks__Token` | yes | PAT / OAuth bearer token. Prefer a secret reference. Sent only as an `Authorization: Bearer …` header — never in a URL. |
| `Databricks__Catalog` | no | Unity Catalog catalog used to qualify tables when a layer does not override it. |
| `Databricks__Schema` | no | Schema (database) used to qualify tables when a layer does not override it. |
| `Databricks__CommandTimeoutSeconds` | no (default `120`) | Overall submit + poll budget. |
| `Databricks__PollIntervalMilliseconds` | no (default `750`) | Longest delay between status polls. The first poll comes after 50 ms and the delay doubles up to this value. |
| `Databricks__MaxRetryAttempts` | no (default `3`) | Automatic retries per Statement Execution HTTP call (submit, poll, chunk) on transient failures (HTTP 408/429/5xx, transient network faults). Set `0` to disable. |
| `Databricks__RetryBaseDelayMilliseconds` | no (default `500`) | Base delay for the exponential backoff (with jitter) applied between retries. |

### Layer mappings

Databricks exposes no Honua-aware service-metadata endpoint, so layer mappings are
configured explicitly (schema introspection is not performed in this slice). Each entry
under `Databricks:Layers` maps a Honua layer id to a physical table:

```jsonc
{
  // Required opt-in. Without it the provider is never registered, and
  // "Databricks:Enabled": true throws at startup.
  "Experimental": {
    "Features": {
      "DatabricksProvider": true
    }
  },
  "Databricks": {
    "Host": "https://dbc-abc123.cloud.databricks.com",
    "WarehouseId": "1234567890abcdef",
    "Token": "dapi_...",
    "Catalog": "main",
    "Schema": "gis",
    "Layers": [
      {
        "Id": 1,
        "Name": "parcels",
        "Table": "parcels",
        "GeometryColumn": "geom",
        "PrimaryKeyColumn": "id",
        "Srid": 4326,
        "GeometryType": "Polygon",
        "Attributes": ["name", "owner", "area_sqm"]
      }
    ]
  }
}
```

`Catalog`/`Schema` may be overridden per layer. Table, geometry, primary-key, and
attribute identifiers are validated against a simple-identifier allow-list at startup.

## Capabilities

| Capability | Supported |
| --- | --- |
| Query (where, object-ids, out-fields, order-by, paging) | Yes |
| Count | Yes |
| Extent (envelope) | Yes (requires `ST_*`) |
| Envelope/bbox spatial filter | Yes (`st_intersects`, requires `ST_*`) |
| Attribute/spatial `where` (canonical filter translation) | Yes (parsed to the shared AST, translated to parameterized Spark SQL) |
| Statistics (`outStatistics` + `groupByFieldsForStatistics`) | Yes (COUNT/SUM/MIN/MAX/AVG/STDDEV/VAR) |
| Top-features / date-bins / bins / H3 | No |
| Native MVT / FlatGeobuf / Geobuf / GML | No (shared formatters handle output) |
| Streaming GeoJSON | No |
| Edits (create/update/delete/transactions) | No — provider is read-only |

## Spatial functions

These `ST_*` functions are required for geometry reads and spatial filters. They depend on
the DBSQL runtime (Databricks Runtime 17.1 or newer geospatial SQL). They are not available
on Databricks SQL Classic warehouses. A warehouse without them fails geometry, extent, and
spatial-filter statements at execution time; Honua does not emulate them in-process.

| Use | Functions |
| --- | --- |
| Feature geometry | `hex`, `st_asbinary` |
| Extent | `st_xmin`, `st_ymin`, `st_xmax`, `st_ymax` |
| Envelope / bbox filter | `st_geomfromtext`, `st_intersects`, `st_contains`, `st_within`, `st_crosses`, `st_touches`, `st_overlaps`, `st_disjoint`, `st_equals` |
| Polygon, line, or point `geometry=` filter | `st_geomfromwkb`, `unhex`, `st_intersects`, `st_contains`, `st_within`, `st_disjoint`, `st_envelope` |
| `where` geometry literals | `st_geomfromwkb`, `unhex`, plus the same relationship functions as the envelope filter |

An axis-aligned envelope stays on the inline `st_geomfromtext('POLYGON((...))')` path.
Any other filter geometry is bound as a named string parameter (WKB hex) and parsed with
`st_geomfromwkb(unhex(:geomN), <srid>)`. The SRID literal is the filter SRID when it is
set and matches the layer; otherwise it is the layer SRID. A filter SRID that differs from
the layer SRID is rejected. This provider does not transform across SRIDs.

The `esriSpatialRelIntersects` and `esriSpatialRelDisjoint` operators lead with the feature column.
The `esriSpatialRelContains` and `esriSpatialRelWithin` operators lead with the filter geometry,
so the filter geometry is the first argument to `st_contains` and `st_within`.
The `esriSpatialRelEnvelopeIntersects` operator is
`st_intersects(st_envelope(column), st_envelope(filter))`. Distance and nearest-neighbor
relationships are not translated.

## Limitations

- **No writes.** The provider exposes no `IFeatureWriter`; all edit paths are rejected.
- **No native .NET driver.** Communication is over the REST Statement Execution API, so
  every request incurs submit + poll latency rather than a persistent connection.
- **Transient failures are retried automatically.** Each outbound Statement Execution call
  (submit, status poll, and result-chunk fetch) is fronted by the shared HTTP resilience
  policy: transient responses (HTTP 408/429/5xx) and transient network faults are retried
  with exponential backoff + jitter (`Databricks__MaxRetryAttempts`,
  `Databricks__RetryBaseDelayMilliseconds`), and a per-provider circuit breaker isolates
  Databricks failures from other backends. Non-transient errors (e.g. HTTP 400) are not
  retried.
- **Spatial-function availability is environment-dependent.** `ST_AsBinary`,
  `ST_GeomFromText`, `ST_Intersects`, and the `ST_*min/max` aggregates require a
  Databricks runtime / DBSQL build that ships the spatial functions. On warehouses
  without them, geometry, extent, and spatial-filter queries will fail. The full set
  used by polygon, line, and point filters is listed under
  [Spatial functions](#spatial-functions).
- **`WHERE` is re-parsed, not forwarded verbatim.** The GeoServices-style `where` clause is
  parsed into the shared filter AST and translated into parameterized Spark SQL
  (backtick-quoted identifiers, `:pN` bind markers). Literal operands are bound as
  parameters, and field names are validated against the configured columns, so the raw
  client string never reaches the warehouse SQL unparsed.
- **Statistics use the shared pipeline.** `outStatistics` (with optional
  `groupByFieldsForStatistics`) is translated to Spark aggregates (COUNT/SUM/MIN/MAX/AVG,
  plus `STDDEV_SAMP`/`VAR_SAMP`) honoring the same WHERE/spatial filters as the SELECT.
- **Unsupported query shapes fail loudly.** Enforced/security SQL filters, temporal filters,
  distance predicates, scalar SQL functions (EXTRACT/SUBSTRING/CAST, …), and cross-SRID
  spatial filters throw `NotSupportedException` rather than silently returning over-broad
  results. A pre-translated (Postgres-flavored) `SqlFilter` without the canonical `where`
  text is likewise rejected.
- **No schema introspection.** Attribute columns must be listed explicitly per layer.
- **Metadata-v2 binding.** A layer whose connection provider is `databricks` (aliases
  `databrickssql`, `dbsql`) resolves catalog, schema, table, geometry, and object-id
  columns from the Metadata v2 feature storage binding. `Databricks:Layers` remains a
  fallback, not the only configuration, and `POST /api/v1/admin/connections/{id}/test` probes
  the warehouse with `SELECT 1`. Top-features, date/value bins, and H3 aggregation remain unsupported.

Provider selection variables are listed in the
[environment variable reference](../environment-variables.md#database-and-providers).
