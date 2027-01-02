---
type: reference
title: "OData v4"
description: "Honua exposes layers and features as an OData v4 service at /odata, so BI tools (Power BI, Excel, Tableau via connectors) and OData clients can query geospatial data with standard query options."
resource: "honua://capability/serve.odata"
---
# OData v4

Honua exposes layers and features as an OData v4 service at `/odata`, so BI tools (Power BI, Excel, Tableau via connectors) and OData clients can query geospatial data with standard query options.

## Base endpoints

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/odata` | Service document (entity sets). |
| GET | `/odata/$metadata` | EDMX metadata document. |
| GET | `/odata/Layers`, `/odata/Layers/$count`, `/odata/Layers({layerId})` | Layer catalog. |
| GET | `/odata/Layers({layerId})/Features`, `.../Features/$count` | Layer-scoped feature query. |
| GET | `/odata/Features`, `/odata/Features/$count` | Cross-layer feature query (requires a `LayerId` filter). |
| GET | `/odata/Features(LayerId={layerId},ObjectId={objectId})` | Single feature by canonical key (also `/$ref`). |
| POST | `/odata/Features`, `/odata/Layers({layerId})/Features` | Create feature. |
| PATCH | `/odata/Features(LayerId={layerId},ObjectId={objectId})` | Partial update. |
| PUT | `/odata/Features(LayerId={layerId},ObjectId={objectId})` | Replace feature. |
| DELETE | `/odata/Features(LayerId={layerId},ObjectId={objectId})` | Delete feature. |
| POST | `/odata/$batch` | Batch (JSON and multipart/mixed; atomicity groups supported). |

A batch part may name its resource relative to the service root, by absolute path, or by an absolute address on this service.

Each request in an atomicity group needs its own id. A group that repeats an id is refused with 400 before any of its writes run. In a multipart batch, the id is the part's `Content-ID`.

A batch part that returns a binary format, such as `$format=parquet`, carries its `Content-Type` header. A multipart batch returns the raw bytes. A JSON batch returns `body` as a base64url string (RFC 4648 section 5, without padding).

An ETag in the body of an OData 4.01 request (`@odata.etag`) is a condition like `If-Match`. A PUT that leaves out a required field is refused with 400. Other annotations in a request body are ignored.

Connection-bound publications use their configured provider for reads, including $search, $apply, and entity-by-key lookups. OData writes to connection-bound or secondary providers return HTTP 501 ProviderWriteNotSupported, including batch changesets, until binding-aware writes are supported. Managed layers retain CRUD support.

`{layerId}` is the `Id` that `/odata/Layers` lists for the layer: its storage layer id, which is unique across services. A GeoServices layer index is also accepted when exactly one layer you can read has it; when several services share that index the request returns `409 Conflict` with `AmbiguousIdentifier`, so use the listed `Id`.

PATCH, PUT, and DELETE are also available on the layer-scoped key form `/odata/Layers({layerId})/Features({objectId})` and the legacy form `/odata/Features({layerId},{objectId})`. Legacy aggregation/search routes `/odata/Features({layerId})/$apply` and `/$search` remain available.

On managed PostgreSQL layers, concurrent PATCH requests may return `409 Conflict`, preserving the competing edit. Read the current feature and retry the partial update. Requests whose `If-Match` or `If-None-Match` precondition fails return `412 Precondition Failed`. Fields hidden by field-level security are preserved when omitted from the PATCH. Conditional PUT requests can also return `409` if their read snapshot changes while `If-Match` still matches; a conditional header does not change which fields the replacement stores. Conditions are evaluated against the row snapshot captured under the lock that rejected the edit.

## Query options

| Option | Status | Notes |
| --- | --- | --- |
| `$filter` | Partial | Operators and functions limited to the implemented subset below. |
| `$select` | Implemented | Field projection; `*` returns all fields. |
| `$orderby` | Partial | Simple field names with `asc`/`desc`; no expressions. At most 100 terms. |
| `$top` / `$skip` | Implemented | Normalized by server limits; `$top` is capped to the server page size (`OData:MaxPageSize`, see below). |
| `$skiptoken` | Implemented | Opaque cursor paging; mutually exclusive with `$skip`. |
| `$count` | Implemented | `@odata.count` in payload; `/$count` routes return text. |
| `$expand` | Implemented | Relationship names on Features, as `$metadata` lists them; `*` expands every relationship of the layer. When a layer has two relationships with the same name, each is listed as `<name>_r<id>`. Nested expand paths are not supported. `Layers` refuses `$expand`: its `Features` navigation is not expandable, so read `Layers({id})/Features`. |
| `$compute` | Implemented | Arithmetic (`add`/`sub`/`mul`/`div`/`mod`) plus `floor`/`ceiling`/`round`; not combinable with `$apply` or `$search`. An alias that matches a visible field, `ObjectId`, `LayerId` or `Geometry` (ignoring case) is refused with 400. See [$compute and compute()](#compute-and-compute). |
| `$search` | Implemented | Full-text across string fields; AND/OR/NOT and quoted phrases. An empty phrase or an unmatched quote is refused with 400. |
| `$apply` | Implemented | `aggregate`, `groupby`, `filter`, `compute` transformations, composable into a `/`-separated pipeline. See [$apply aggregation](#apply-aggregation). |
| `$deltatoken` | Implemented | Durable authorized query snapshots via `@odata.deltaLink`; see change tracking below. |
| `$format` | Partial | `json` / `application/json`, and `parquet` for Features. A GeoParquet response holds one page (`$top`, capped to the server page size); when more rows remain, its `Link` header carries the `rel="next"` URL. |

## Change tracking

Send `Prefer: odata.track-changes` to obtain an initial collection baseline. Follow
each `@odata.nextLink` to its terminal `@odata.deltaLink`, then poll that link for
net changes. Baseline pages use the collection context; poll pages use `/$delta`.
Equal timestamps do not suppress updates. Deletes and filter exits produce
key-preserving `@removed` entries; clients remove those keys from their local state.
Repeating a terminal poll is idempotent, and durable tokens survive host restart.

Tracking requires PostgreSQL snapshot storage (migration 113) and a provider with
count capability. Without snapshot storage, tracking returns 503. A baseline is
limited to 10,000 rows and 16 MiB of projected JSON; narrow the filter/projection on
413. Incomplete provider results return 409 `DeltaSnapshotIncomplete`. Tracking
requires a positive page size and rejects initial skips, expansion, bbox and
Parquet; `$search` and `$apply` cannot be combined with tracking.

Snapshots expire after 24 hours. Version-2 cursors bind the query, actor, tenant,
schema, metadata and row/field policies; do not edit them or change those bindings
between pages. Malformed or query-mismatched tokens return typed 400 errors;
expired, missing, invalid-future, changed-scope and legacy timestamp tokens return
typed 410 recovery. Obtain an explicit new tracked baseline after 410; the server
never silently rebases. Creation-time validation tolerates five minutes of node
clock skew, while PostgreSQL enforces receipt expiry.

## Attribute types

Layer fields are dynamic properties of the open `Feature` type. Fields whose type JSON cannot
carry on its own are annotated, per OData JSON format §4.5.3: `date` fields with
`<field>@odata.type: "#Date"` (`2026-01-31`), timestamps with `"#DateTimeOffset"` (a value
stored without a zone is UTC and always carries an explicit offset), `numeric`/decimal fields
with `"#Decimal"` (every digit kept) and big integers with `"#Int64"`. Responses requested with
`odata.metadata=none` omit the annotations.

A request with `IEEE754Compatible=true` in `Accept` or `$format` receives `Int64` and `Decimal`
values and `@odata.count` as JSON strings. Integer and double fields stay JSON numbers. In a JSON
`$batch`, that `Accept` header also applies to each request that sends none of its own, and a
response whose encoding differs from the batch response carries its own `Content-Type` header.

## Server-driven paging

The server applies a page-size cap so a single request never tries to materialize an
unbounded result set. The effective page size is `min($top, OData:MaxPageSize)`
(default `1000`, configurable via the `OData:MaxPageSize` setting or the
`OData__MaxPageSize` environment variable). This is standard OData server-driven paging
and keeps ad hoc spatial queries (for example `geo.intersects` combined with `$select`)
from forcing a pathological database plan on a very large `LIMIT`.

`$top` limits the whole requested collection, not each page (OData 4.01 Part 1
§11.2.6.3 and §11.2.6.7). Following every `@odata.nextLink` returns at most `$top` items:

- `$top` at or below the page cap is answered in one response with no `@odata.nextLink`.
- `$top` above the cap returns the first page and an `@odata.nextLink` that carries the
  continuation and the remaining budget as `$top`. For example, with the default cap
  `$top=1500` returns 1000 items, then 500, then stops. A `$top` above
  `Limits:Query:MaxRecordCount` is a ceiling like any other; it is never refused.
- A request without `$top` has no ceiling. Its `@odata.nextLink` omits `$top`, and each
  page uses the server page size until the collection is exhausted.

Feature collections in the default `ObjectId` order continue with a keyset `$skiptoken`
that resumes after the last row returned. `ObjectId` here is the key of the stored row, also when
the table has a column of that name. Every such link can be followed to the
end of the layer, however large, and editing earlier rows during a refresh does not shift
later pages. `@odata.count` is reported on the first page. A request with an explicit
`$orderby` continues with `$skip` and is bounded by `Limits:Query:MaxOffset`
(default 1,000,000).

This applies to the `Layers` and feature collections, except `$apply` results, which are
answered in one response (see [$apply aggregation](#apply-aggregation)). Change-tracking baselines
(`Prefer: odata.track-changes` and `$deltatoken` continuations) use `$top` as their page
size and page through the whole tracked snapshot.

Opaque `$skiptoken` values are scoped to the query, resolved tenant, and authenticated
subject or API key that received them. Clients must not reuse a token after changing
identity or tenant. Treat emitted next links as short-lived: after a server upgrade that
changes cursor validation, restart pagination from the original query rather than
persisting an old token across deployments.

> **Behind a proxy/CDN:** `@odata.nextLink` (and all emitted links) use the configured
> public origin, not the inbound `Host` header. Set `PUBLIC_BASE_URL` (or `Public:BaseUrl`)
> so paging links resolve to the external URL. Clients that resolve `@odata.nextLink`
> relative to the request URL are unaffected.

Bound $search uses a structured literal search request translated by each SQL provider (PostGIS, SQL Server, MySQL, DuckDB, Oracle, Redshift, Snowflake, and Databricks). Other providers reject $search with HTTP 400 before reading. Existing provider restrictions on combined $filter expressions still apply.

Expanded children share an additional total row budget of `OData:MaxPageSize`
across all parents and requested relationships in the response. The provider reads
at most the remaining budget plus one overflow probe. An over-budget expansion
returns HTTP 400 in the OData error envelope: `error.code` is `InvalidQuery` for a
feature collection query (including the `$search` query option), or
`InvalidQueryOption` for the legacy `/odata/Features({layerId})/$search` route. No partial child array
is returned. Narrow the parent query or query the related layer separately with
paging. Child grouping observes request cancellation.

## $filter support

| Category | Supported |
| --- | --- |
| Logical | `and`, `or`, `not` |
| Comparison | `eq`, `ne`, `gt`, `ge`, `lt`, `le`, `in` (including `eq null` / `ne null`; an `in` list that contains `null` also matches null values) |
| Arithmetic | `add`, `sub`, `mul`, `div`, `mod` |
| String functions | `contains`, `startswith`, `endswith`, `substring`, `tolower`, `toupper`, `length`, `trim`, `indexof`, `replace`, `concat` |
| Numeric functions | `round`, `floor`, `ceiling`, `abs` |
| Date/time functions | `now`, `year`, `month`, `day`, `hour`, `minute`, `second` |
| Spatial functions | `geo.distance`, `geo.intersects`, and `geo.length` (geodesic length in meters) with `geography'SRID=4326;WKT'` / `geometry'SRID=####;WKT'` literals. Geometry requires an explicit SRID; geography without one retains the WGS84 shorthand. An SRID the server's coordinate reference system catalog does not know returns 400. `geo.length` takes the geography or geometry property, not a literal. |
| Typed literals | `date'...'`, `datetime'...'`/`datetimeoffset'...'`, `geography'...'`/`geometry'...'` |

Not supported (rejected with 400): `has`, `any`, `all` operators; `cast`/`isof`; any `geo.*` function beyond `geo.distance`, `geo.intersects`, and `geo.length`; `$levels`.

An `in` list in `$filter` accepts at most **2,000** values (shared across all `in` lists in a single filter expression). Exceeding that limit returns HTTP 400 with an error message reporting the maximum of 2,000 values. Each property or function call in a list expands to a null-safe comparison, so a long list of them can reach the filter's expression size limit first, which also returns HTTP 400.

## $apply aggregation

In-process transformations read at most OData:MaxApplyInputRows input rows (default 10,000; configurable from 1 to 100,000). A query exceeding that budget returns HTTP 400 with an OData error; it never returns a truncated aggregate. Narrow the input with a leading `filter(...)` transformation; a `$filter` query option narrows it only on the collection route described below.

`$apply` is a transformation pipeline. One or more transforms are chained with a top-level `/`
and applied left to right; the **last** transform decides whether the response is an aggregation
result or a feature set. Slashes inside parentheses or quoted literals (for example a WKT
`geography'…'` value) are not treated as pipeline separators.

`$apply` is available both as a query option on a feature query and on the dedicated route
`GET /odata/Features({layerId})/$apply?$apply=…`. When the route names the layer, a
`$filter` query option filters the rows `$apply` produces; use a leading `filter(...)` transform
inside `$apply` to narrow input rows before aggregation. On `/odata/Features`, where `$filter`
selects the layer with `LayerId eq {layerId}`, the whole `$filter` narrows the input rows instead.

On a feature query, `$orderby`, `$skip`, `$top` and `$count` apply to the rows `$apply` produces,
as OData Data Aggregation specifies: `$orderby` names a group-key field or an aggregate alias,
and `@odata.count` is the number of result rows before `$skip` and `$top`. The result is not
paged: `$top` is applied as given, and there is no `@odata.nextLink`.

### Transforms

| Transform | Form | Notes |
| --- | --- | --- |
| `aggregate` | `aggregate(<field> with <fn> as <alias>[, …])` and `aggregate($count as <alias>)` | Produces a single aggregate row. |
| `groupby` | `groupby((<field>[, <field>…])[, aggregate(<field> with <fn> as <alias>[, …])])` | One row per group; group-key fields are echoed in each row. The nested `aggregate(...)` is optional. |
| `filter` | `filter(<$filter expression>)` | Narrows rows before aggregation; uses the same operators/functions as `$filter`. Multiple `filter(...)` segments are combined with `AND`. |
| `compute` | `compute(<expr> as <alias>[, …])` | Adds derived numeric columns to each feature (see [compute()](#compute-and-compute)). |

### Aggregate functions

| Function | Result |
| --- | --- |
| `sum` | Sum of numeric values. |
| `avg` (alias `average`) | Arithmetic mean. |
| `min` / `max` | Minimum / maximum. |
| `count` / `$count` | Row count (`$count as <alias>` counts all rows). |
| `countdistinct` | Count of distinct values. |

`sum`, `avg`, `min` and `max` need a numeric field; naming a text or other non-numeric field is
refused with HTTP 400 naming the field, as is an unknown field or function. Aggregate aliases must
be unique and must not match a `groupby` field (compared case-insensitively), or the request is
refused with HTTP 400 naming the alias. `LayerId` resolves to the layer's public ID across
`groupby`, `aggregate`, `filter`, and `compute`; `filter(...)` and `compute(...)` rows emit
`ObjectId` and `LayerId` (without duplicating a stored lowercase `objectid` column) and resolve
field references case-insensitively. `count` and
`countdistinct` work on any visible attribute field, `ObjectId`, or `LayerId` (not `Geometry`). Null values are skipped. An empty input yields `0` for
`count`/`countdistinct` and `null` for the other functions.

## $compute and compute()

`$compute` (query option) and `compute(...)` (the `$apply` transform) share one grammar, so a
derived column behaves identically in either place. Each comma-separated segment has the form:

```
[<func>(] <operand> [ <op> <operand> ] [)] as <alias>
```

- **operand** — a numeric field name or a numeric literal.
- **op** — `add`, `sub`, `mul`, `div`, or `mod` (modulo). The operator is optional, so
  `compute(field as alias)` copies a value and `floor(field) as alias` bins a single column.
- **func** — an optional canonical OData v4 numeric function wrapping the value: `floor`,
  `ceiling`, or `round` (banker's rounding to the nearest integer).

`div` or `mod` by zero, and any segment referencing a missing field, yields `null` for that
column. Aliases must be unique within a single `$compute`/`compute(...)` and must not match a
visible schema field or reserved property (`ObjectId`, `LayerId`, `Geometry`, compared
case-insensitively), or the request is refused with HTTP 400.

### Histogram binning with floor()

`floor()` makes histogram/binning first-class. To bucket a value into fixed-width bins of width
`w`, divide by `w` and floor:

```
compute(floor(population div 1000000) as PopBin)
```

This replaces the older arithmetic workaround `compute(population sub (population mod 1000000) as PopBinStart)`,
which is still valid (`mod` is supported) but emits the bin's lower bound rather than the bin index.

## Examples

The examples use layer `1`; replace it with an `Id` from `/odata/Layers`.

Filtered, projected, and paged query:

```text
https://server.example.com/odata/Layers(1)/Features?$filter=population ge 1000000&$select=name,population&$orderby=population desc&$top=10
```

Features within 5 km of a point:

```text
https://server.example.com/odata/Layers(1)/Features?$filter=geo.distance(Geometry, geography'SRID=4326;POINT(-122.4 37.8)') lt 5000
```

To create a feature, bind an `@honua/sdk-js` OData source to `Layers(1)/Features` and call `source.applyEdits({ adds: [...] })` using this entity shape:

```json
{
  "Geometry": {
    "type": "Point",
    "coordinates": [-122.4, 37.8]
  },
  "name": "New point"
}
```

Aggregation:

```text
https://server.example.com/odata/Layers(1)/Features?$apply=groupby((state),aggregate(population with sum as totalPopulation))
```

Histogram binning into 1,000,000-wide buckets:

```text
https://server.example.com/odata/Layers(1)/Features?$apply=compute(floor(population div 1000000) as popBin)
```

Filter, then group and aggregate:

```text
https://server.example.com/odata/Layers(1)/Features?$apply=filter(population gt 500000)/groupby((state),aggregate($count as cityCount))
```

## Conformance

OData is not part of the OGC CITE matrix; overall standards status lives in the [API standards summary](../compatibility/ogc-conformance.md).

## Guides that use this

- [Connect from Excel and Power BI](../../guides/connect/excel-power-bi.md)
- [Query features](../../guides/query-analyze/query-features.md)
- [Work with time](../../guides/query-analyze/work-with-time.md)
