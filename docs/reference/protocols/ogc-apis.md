---
type: reference
title: "OGC APIs"
description: "Honua implements the modern OGC API family — Features, Maps, Tiles, Coverages, Processes, Records, and Styles — as JSON-first REST surfaces under /ogc/."
resource: "honua://capability/serve.ogc-api-features"
resources:
  - "honua://capability/serve.ogc-api-tiles"
  - "honua://capability/serve.ogc-api-maps"
  - "honua://capability/serve.ogc-api-records"
  - "honua://capability/serve.ogc-api-coverages"
  - "honua://capability/serve.ogc-api-edr"
  - "honua://capability/process.ogc-api-processes"
---
# OGC APIs

Honua implements the modern OGC API family — Features, Maps, Tiles, Coverages, Processes, Records, and Styles — as JSON-first REST surfaces under `/ogc/*`. Every API exposes a landing page, a `conformance` declaration, and an OpenAPI document.

## OpenAPI documents

| API | OpenAPI route |
| --- | --- |
| Features | `GET /openapi.json` (service-wide) and `GET /ogc/features/api` (OGC alias; `f=html` lists the operations for people) |
| Maps | `GET /ogc/maps/openapi.json` |
| Tiles | `GET /ogc/tiles/openapi.json` |
| Coverages | `GET /ogc/coverages/openapi.json` and `GET /ogc/coverages/api` |
| EDR (Preview) | `GET /edr/openapi.json` |
| Processes | `GET /ogc/processes/openapi.json` |
| Styles | `GET /ogc/styles/openapi.json` |
| Records | `GET /ogc/records/openapi.json` |

## OGC API Features

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/features` | Landing page. |
| GET | `/ogc/features/conformance` | Conformance classes. |
| GET | `/ogc/features/collections` | Collection list. A collection whose source is unavailable is left out; the request fails only when every collection is unavailable. |
| GET | `/ogc/features/collections/{collectionId}` | Collection metadata. |
| GET | `/ogc/features/collections/{collectionId}/queryables` | Filterable properties as JSON Schema. |
| GET | `/ogc/features/collections/{collectionId}/items` | Feature query. |
| GET | `/ogc/features/collections/{collectionId}/items/{featureId}` | Single feature. Accepts `f`, `crs` and `token`; any other query parameter returns `400`. To project properties, query `/items?ids={featureId}&properties=...`. |
| POST | `/ogc/features/query` | Feature query with the filter in a JSON body; see [Queries in a request body](#queries-in-a-request-body). |
| POST | `/ogc/features/collections/{collectionId}/items` | Create feature (GeoJSON). |
| POST | `/ogc/features/collections/{collectionId}/items/batch` | Batch create (Honua extension). |
| PUT, PATCH, DELETE | `/ogc/features/collections/{collectionId}/items/{featureId}` | Replace, merge-patch, delete. |
| POST | `/ogc/features/collections/{collectionId}/aggregate` | Named figures over the features an items query matches (Honua extension); see [Aggregate figures](#aggregate-figures). |
| GET | `/ogc/features/collections/{collectionId}/h3` | H3 aggregation (Honua extension; requires `resolution`; the response carries `"truncated": true` when more cells matched than the server's `MaxH3CellsPerQuery` limit, which the capability manifest reports; returns `501` when the configured provider does not support H3, when the PostGIS database lacks the h3-pg extensions, or for a source-backed PostGIS layer; `limits.analysis.h3Available` in the capability manifest reports database support). |
| POST | `/ogc/features/collections/{collectionId}/clusters`, `/spatial-join`, `/buffer-aggregate`, `/density` | Spatial analytics extensions (Pro tier; 402 when entitlement inactive; 501 for a source-backed PostGIS layer, as either the target or the join layer). |
| GET | `/ogc/features/schemas/honua-ogcapi-features.xsd` | GML application schema. |

On managed PostgreSQL layers, concurrent PATCH requests may return `409 Conflict`, preserving the competing edit. Read the current feature and retry the partial update. Requests whose `If-Match` precondition fails return `412 Precondition Failed`. Fields hidden by field-level security are preserved when omitted from the PATCH. Conditional PUT requests can also return `409` if their read snapshot changes while `If-Match` still matches; a conditional header does not change which fields the replacement stores. A PUT, or an `UPDATE` in a batch, that leaves out a required field is refused with 400 naming the field; fields that the server fills, such as those set by a calculation rule on update, and fields you may not see or edit can be left out. Conditions are evaluated against the row snapshot captured under the lock that rejected the edit.

### Items query parameters

| Parameter | Notes |
| --- | --- |
| `f` | `geojson`, `json`, `gml`, `csv`, `html`. |
| `limit`, `offset`, `cursor` | Paging, normalized by server limits. Default-order requests whose next page would pass `Limits:Query:MaxOffset` (default 1,000,000) continue via a keyset `next` link carrying `cursor=<last-id>` so every row remains reachable. Explicit `sortby` requests keep offset paging: a page that stops at the cap with rows remaining carries a `Honua-Paging-Limit` response header and no `next` link, and a larger `offset` returns 400 naming the setting. |
| `ids`, `properties`, `sortby` | ID filter, property projection, `+`/`-`/`asc`/`desc` sorting. |
| `bbox`, `bbox-crs` | 4 or 6 values; anti-meridian supported; any registry-resolvable EPSG CRS. |
| `crs` | Output CRS; response includes `Content-Crs`. Part 2 CRS conformance is advertised and exercised by the CITE evidence bundle. |
| `datetime` | RFC 3339 instant or interval; requires temporal fields. |
| `filter`, `filter-lang`, `filter-crs` | CQL2 filtering: `cql2-text` (default) and `cql2-json`; `cql-text` is a legacy desktop-client alias for the text parser. Part 3 queryables/filter/features-filter, the CQL2 basic/text/JSON classes and the three CQL2 spatial classes are advertised, plus the vendor `cql2-s-dwithin` class for meter distances ([CQL2 and filtering](../cql2-and-filtering.md)). |
| Queryable properties | Simple-valued queryables accepted directly as query parameters (combined with AND). |

WGS84 collections advertise longitude/latitude `storageCrs=CRS84`, with CRS84 first
in the supported CRS list. Default pages and single items use that axis order; an
explicit EPSG:4326 request still returns latitude/longitude. Queryables retain
the Part 3 JSON Schema and also expose a legacy property index and short link
relation for GDAL 3.8.4.

CQL2 parsing and translation support is broader than the currently advertised
classes. Unsupported operators and functions return 400; the specialized
comparison, temporal, array, and case/accent-insensitive classes remain
unadvertised until they are certified. Full operator tables:
[CQL2 and filtering](../cql2-and-filtering.md).

> Open `https://server.example.com/ogc/features/collections/roads/items?filter=S_INTERSECTS(geometry,POINT(-122.4%2037.8))&limit=10` in a browser.

### Features without a date

`datetime` also selects features that have no date, as OGC API Features Part 1 requires.
`numberMatched` counts them. A `filter` follows CQL2 instead: a feature without a value does not
match a comparison with it. To leave such features out, use a temporal predicate in `filter`.

### Paging and CSV links

The `next` link of GeoJSON, GML and CSV pages follows the primary key when the request names no
`sortby`, also when that key is not among the requested `properties`. A CSV body has no place for
links, so CSV responses carry `next`, `prev`, `self` and `alternate` in `Link` headers.

### Heights

Collections with Z values also list `http://www.opengis.net/def/crs/OGC/0/CRS84h`, longitude and
latitude in WGS 84 with ellipsoidal height, among their supported CRSs.

### Queries in a request body

`POST /ogc/features/query` reads one collection as `/items` does, with the filter in the body, so a
filter can be longer than a URL allows. It returns the same formats under the same access rules.

```json
{
  "collections": ["roads"],
  "filter": { "op": "=", "args": [{ "property": "surface" }, "gravel"] },
  "properties": ["name", "surface"],
  "sortby": ["-name"],
  "limit": 100
}
```

`filter` is a CQL2 JSON object or a CQL2 text string; `filter-lang` and `filter-crs` are optional.
`f`, `crs`, `bbox`, `datetime`, `offset` and queryable parameters stay in the URL. To get the next
page, send the same body to the `next` link. Unknown members and more than one collection return
`400`.

The request follows the query extension in the draft of OGC API Features Part 10. The draft can
still change, so `/ogc/features/conformance` lists the operation under a Honua identifier and not
under an OGC one.

### Aggregate figures

OGC API Features defines no aggregate operation. Honua adds one as an extension.

`POST /ogc/features/collections/{collectionId}/aggregate` answers several dashboard figures in one
request. The query string takes the same `filter`, `filter-lang`, `filter-crs`, `bbox`, `bbox-crs`,
`datetime` and queryable parameters as `/items`; other parameters return `400`. The JSON body names
the figures:

| `kind` | Reads | Options | Result |
| --- | --- | --- | --- |
| `count` | features | none | `value`: number of matching features |
| `sum`, `mean` | a numeric `field` | none | `value` |
| `min`, `max` | a numeric or temporal `field` | none | `value` |
| `distinct` | any non-geometry `field` | `limit` (default 25), `orderBy` `value-asc` (default) or `value-desc` | `values`; `truncated` when more values matched |
| `grouped-count` | any non-geometry `field` | `limit` (default 25), `orderBy` `count-desc` (default), `count-asc`, `value-asc`, `value-desc` | `groups`: `{value, count}`; `truncated` when more groups matched, and `otherCount`, the features in those groups |
| `histogram` | a numeric `field` | `bins` (default 10); `min` and `max` together, or neither to use the matching values' range | `bins`: `{min, max, count}`, equal width, the value equal to `max` counted in the last bin |

The response returns every figure under its name with `status` `ok` or `error`. A figure that
cannot be computed (an unknown field, a field of the wrong type, a field the caller may not read,
out-of-range options) carries `error.code` (`invalid-figure`, `field-not-found`,
`field-type-unsupported`, `field-restricted`, `unsupported`, `figure-failed`) and the other figures
still return. `value` is omitted when no matching feature has a value.

Every figure reads through the collection's access policy, permanent filter, row filters and field
masks, the same as `/items`. Limits, reported under `limits.analysis` in the capability manifest:
`Limits:Analytics:MaxAggregateFigures` (default 20 figures per request),
`Limits:Analytics:MaxAggregateGroups` (default 1,000 values per `distinct` or `grouped-count`) and
`Limits:Analytics:MaxAggregateHistogramBins` (default 200). Scalar figures share one database
query; each other figure takes one. Under database pressure anonymous aggregate requests receive a
retryable `503`, like the other analytics routes. The manifest declares the route as `query.aggregate`
when the PostGIS feature store is configured.

## OGC API Maps

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/maps`, `/ogc/maps/conformance` | Landing page, conformance. |
| GET | `/ogc/maps/collections/{collectionId}` | Collection description: extent and map links, for every collection that serves a map. |
| GET | `/ogc/maps/collections/{collectionId}/map` | Rendered map for one collection. |
| GET | `/ogc/maps/collections/{collectionId}/styles/{styleId}/map` | Rendered map with a named style. |
| GET | `/ogc/maps/collections/{collectionId}/map/tiles`, `.../map/tiles/{tileMatrixSetId}` | Map tileset metadata. |
| GET | `/ogc/maps/map` | Dataset map (multi-collection via `collections=`). |

Key parameters: `bbox`, `bbox-crs`, `crs`, `width`/`height` (1–4096, default 256), `f` (`png`, `jpeg`, `tiff` — `tiff` is supported for raster collections only; vector collections support `png` and `jpeg`, returning `404` on `/map` and `400` on `/styles/{styleId}/map` when `tiff` is requested), `transparent` (default true), `bgcolor` (`0xRRGGBB`), `datetime`, `quality`.

Map rendering and map tileset metadata observe the end-to-end `Limits__Connections__RequestTimeout` budget. An expired budget cancels metadata lookup and rendering through the shared request token and returns the existing HTTP 408 timeout response. Once the rendered image starts to send, the budget no longer applies, so a slow client still receives the whole image. Client disconnects also propagate cancellation.

> Open `https://server.example.com/ogc/maps/collections/roads/map?bbox=-122.5,37.7,-122.3,37.9&width=800&height=600&f=png` in a browser.

## OGC API Tiles

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/tiles`, `/ogc/tiles/conformance` | Landing page, conformance. |
| GET | `/ogc/tiles/collections`, `.../collections/{collectionId}` | Collection discovery. The list leaves out a collection whose source is unavailable; it fails only when every collection is unavailable. |
| GET | `/ogc/tiles/collections/{collectionId}/tiles`, `.../tiles/{tileMatrixSetId}` | Per-collection tileset metadata. |
| GET | `/ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}` | Tile retrieval (vector or raster). |
| GET | `/ogc/tiles/tiles`, `.../tiles/{tileMatrixSetId}`, `.../tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}` | Dataset-level tilesets and tiles. A PNG dataset tile combines at most 16 collections; choose them with `collections=a,b,…`. Without `collections`, the advertised tile template names the first 16. Collections are drawn in the order the request names them, the last on top. |
| GET | `/ogc/tiles/tileMatrixSets`, `.../tileMatrixSets/{tileMatrixSetId}` | Tile matrix set registry: the reserved built-ins (`WebMercatorQuad`, `WorldCRS84Quad`) plus any operator-defined custom gridsets. |

Custom tile matrix sets, including opt-in grids from the built-in catalogue ([Tile matrix sets](../configuration/tile-matrix-sets.md)), are merged in from the `TileMatrixSets` configuration section (validated for unique IDs, no reserved-ID collision, monotonic scale denominators, positive tile dimensions, and a valid SRID). Custom gridsets are advertised through the registry and served by `GetTile` as both PNG (raster) and MVT (vector): the vector-tile provider derives the tile envelope and target SRID from the gridset geometry and reprojects the stored geometry into the gridset CRS with `ST_Transform`. The `crs`/`subset-crs` request parameters accept the gridset's own CRS for custom gridsets (tiles are delivered in the gridset CRS). Built-in gridset output (WebMercatorQuad / WorldCRS84Quad) is byte-identical to before. The per-dataset / per-collection tileset-metadata documents (`/ogc/tiles/.../tiles/{tileMatrixSetId}` and the tileset lists) advertise custom gridsets as `vector`: each custom gridset is emitted with its own CRS/URI and full-coverage per-level tile-matrix limits derived from the gridset geometry, threaded through the `ITileMatrixSetRegistry`; the two built-ins keep the byte-identical static-descriptor path. Tile requests accept a vertical/elevation subset (`subset=Z(...)` / `elevation(...)` / `height(...)`): the value is parsed, validated, and recorded, but does not change raster or vector output. Zarr-slice render binding is deferred. Non-vertical or unknown subset axes (e.g. `E(0:1)`) still return 400.

> Open `https://server.example.com/ogc/tiles/collections/roads/tiles/WebMercatorQuad/12/1586/2412` in a browser.

## OGC API Coverages

OGC API Coverages is **Preview in 2026.1** and retains its existing default route availability. It has no GA support commitment. Security, tenant isolation, and truthful lifecycle reporting remain required.

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/coverages`, `/ogc/coverages/conformance` | Landing page, conformance. |
| GET | `/ogc/coverages/collections`, `.../collections/{collectionId}` | Raster-backed collection discovery. |
| GET | `/ogc/coverages/collections/{collectionId}/schema` | Band fields (`band_1`, `band_2`, …) as JSON Schema. |
| GET | `/ogc/coverages/collections/{collectionId}/coverage` | Coverage bytes (GeoTIFF default, PNG via `f=png` or `Accept`). |

Key coverage parameters: `f` (`geotiff`/`tiff`/`png` and MIME forms), `bbox`, `bbox-crs`, `crs` (output CRS), `properties` (band selection, order-preserving), and exactly one scaling control per request — `resolution`, `scale-factor`, or `scale-size` (max 8192 px per axis). `datetime` (RFC 3339 instant or interval) applies temporal subsetting to Zarr multidimensional coverages that declare an evenly-spaced time axis — an instant rounds to the nearest index, an interval is resolved by ceil/floor over the index range; coverages with no time axis, an irregular axis, or a conflicting `subset` over time return 400. `scale-axes` remains unsupported and returns 400. Single-raster `subset` accepts finite trims such as `Lon(-123:-121),Lat(37:39)` in either axis order, or repeated `subset` parameters. Longitude/latitude labels use CRS84; `x`/`y` use the storage CRS. An omitted axis is unrestricted. Unknown, duplicate, non-finite, or reversed axes return 400, as does combining `subset` with `bbox`. The legacy GDAL `scaleSize` spelling is accepted for `scale-size` and permits named scale axes in either order; `scale-size` retains its x-then-y convention. Coverage discovery links identify GeoTIFF as `image/tiff; application=geotiff`. Unrotated raster collections also expose native grid bounds/resolution in `domainset.generalGrid` and band types in `rangetype`, so clients can request native-sized windows.

Native-resolution coverage exports, including `bbox` and `subset` windows, are limited to 8192 pixels on either axis before the provider exports the image. Select a smaller window or supply a bounded scaling control for larger rasters. A `bbox` or `subset` that crosses the antimeridian is exported as one image that includes the gap between its two parts, so its width counts as the full span of the raster; request each side separately to avoid this.

Zarr-backed (multidimensional) collections serve CoverageJSON by default. There `subset` takes storage-CRS coordinates on the spatial axes, as a single value or a `low:high` range that selects every cell it overlaps, and coordinate values on declared vertical or named axes. Other axes, and every axis of a store without a CRS, take grid indices. Horizontal axes are written as `x` and `y`. With `f=geotiff` (or `Accept: image/tiff; application=geotiff`) they return one 2D slice as a single-band GeoTIFF in the source data type: spatial `subset` trims use storage-CRS coordinates on the `domainset` axis labels (`Lon`/`Lat` for EPSG:4326 stores, otherwise `x`/`y`), `scale-size` or `scaleSize` names both spatial axes, `datetime` selects the time step (the first step by default), and at most one other axis takes a single-position `subset`. Without a scaling control the trim is clipped to the coverage and served at the native cell size. These collections advertise a GeoTIFF coverage link, `domainset` and a `rangetype` for the default variable, which is what GDAL's OGC API driver needs to open them; the link is omitted for lat/long-ordered CRSs other than EPSG:4326 and for data types GeoTIFF output cannot carry, and the `rangetype` widens 8-bit signed and 64-bit integers to types GDAL maps. GeoTIFF output is limited to 8192 pixels per axis and 16 MiB, and one request reads at most 64 MiB of native cells.

> Open `https://server.example.com/ogc/coverages/collections/0/coverage?bbox=-122.5,37.7,-122.3,37.9&properties=band_1` in a browser.

## OGC API Processes

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/processes`, `/ogc/processes/conformance` | Landing page, conformance. |
| GET | `/ogc/processes/processes`, `.../processes/{processId}` | Process list and description. |
| POST | `/ogc/processes/processes/{processId}/execution` | Execute synchronously by omission when the process advertises `sync-execute` (200), or asynchronously with `Prefer: respond-async` (201 + `Location`). |
| GET | `/ogc/processes/jobs`, `.../jobs/{jobId}`, `.../jobs/{jobId}/results` | Job list (active only, `limit`), status, results. |
| DELETE | `/ogc/processes/jobs/{jobId}` | Dismiss (cancel) a job. |

The process list includes the canonical `honua-geoprocessing` plan runner and individually projected job-callable catalog processes. Omit `Prefer` for bounded synchronous execution when a process advertises `sync-execute`; send `Prefer: respond-async` for a durable asynchronous job. Async-only processes remain asynchronous when the header is omitted. Catalog inputs accept bare values, qualified values such as `{ "value": 100 }`, and `href` references (public HTTPS URLs or bounded data URIs). Layer, raster and enrichment-dataset references are resolved as bounded identifier lookups (at most 4 KiB each) after process authorization. Resource authorization precedes other HTTPS input downloads; authorized resource bindings are retained through submission. When a reference and its HTTP response omit a media type, the catalog parameter type supplies the interpretation; specify a media type for binary inputs. Catalog outputs advertise value transmission: document responses inline each output (with media-type and base64 qualifiers where needed), while `response: "raw"` returns the native representation from either a synchronous execution or the asynchronous job results endpoint. The canonical `honua-geoprocessing` plan runner requires document mode and retains its artifact document. All current execution modes and job endpoints require PostgreSQL-backed durable storage (503 otherwise).

In the [API explorer](../openapi-and-explorer.md), run `POST /ogc/processes/processes/geometry.buffer/execution` with `Prefer: respond-async` and this body:

```json
{
  "inputs": {
    "wkb": "AQEAAAAAAAAAAAAAAAAAAAAAAAAA",
    "srid": 4326,
    "distance": 100
  },
  "response": "document"
}
```

The example supplies a complete little-endian WKB point at `(0, 0)` and the
catalog process's required `srid` and `distance` inputs, so it can be submitted
verbatim. Replace the WKB value and distance for a useful buffer operation.

## OGC API Records

Read-only catalog discovery over published services and layers (record ids `layer:{graph Layer ID}`, the id of the resource's primary publication rather than the numeric layer index, and `service:{serviceName}`).

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/records`, `/ogc/records/conformance` | Landing page, conformance (read-only core + GeoJSON classes). |
| GET | `/ogc/records/openapi.json` | OpenAPI document, linked from the landing page as `service-desc`. |
| GET | `/ogc/records/collections`, `.../collections/{collectionId}` | Single `honua-catalog` collection. |
| GET | `/ogc/records/collections/{collectionId}/items`, `.../items/{recordId}` | GeoJSON records. |

`/items` parameters: `limit` (cap 1000), `offset`, `ids`, `type` (`service`/`dataset`), `externalIds`, `q`, `bbox`, `datetime`, and `custom.{name}` for each custom field the environment declares. `custom.{name}` takes a comma-separated list of values; put a value that contains a comma in double quotes, as in `custom.theme="Roads, paved",Rivers`. Record create/update/delete, harvesting, and CQL filtering are not implemented.

A single record (`.../items/{recordId}`) is also served in standard metadata encodings, written from the record's resolved descriptive metadata. Ask for one with `f=` or the matching `Accept` type. The GeoJSON record links each encoding as `alternate`.

| `f=` | Media type | Records |
| --- | --- | --- |
| `iso19139` | `application/vnd.iso.19139+xml` | Datasets (`layer:`) |
| `iso19115-3` | `application/vnd.iso.19115-3+xml` | Datasets (`layer:`) |
| `dcat` | `application/ld+json` (DCAT-AP 3) | Datasets and services |

Without `f=`, the highest-quality `Accept` type the record can be served as wins. `application/geo+json`, `application/json`, `application/*` and `*/*` select GeoJSON, and a service record skips the ISO types. An `Accept` header with nothing available returns `406`, as does `f=iso19139` or `f=iso19115-3` for a service record. An unknown `f=` returns `400`. Characters XML cannot carry are replaced with U+FFFD in the ISO encodings.

## OGC API - Environmental Data Retrieval (EDR) — Preview

The `/edr` surface is Preview in release 2026.1 and requires
`Capabilities:Experimental:serve.ogc-api-edr:Enabled=true`. Functional CRS, temporal
selection, output-format, and MULTIPOINT coordinate corrections are deferred to
release 2027.1.

## OGC API Styles

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/styles`, `/ogc/styles/conformance` | Style list, conformance. |
| GET | `/ogc/styles/{styleId}`, `.../{styleId}/metadata` | Style document and metadata. On the style document, `f` (`mapbox`, `maplibre`, `glstyle`, `sld10`, `sld11`, `drawinginfo`) selects the encoding and takes precedence over `Accept`; an unknown value returns 400. |
| POST, PUT, DELETE | `/ogc/styles`, `/ogc/styles/{styleId}` | Style management. |

## Conformance

OGC API Features CITE: 137/137; OGC API Tiles CITE: 16/16. Authoritative status: [API standards summary](../compatibility/ogc-conformance.md) and [cite-status.md](../../cite-status.md). Per-API conformance class URIs are served live at each `/conformance` route.

## Guides that use this

- [Query features](../../guides/query-analyze/query-features.md)
- [Run geoprocessing](../../guides/query-analyze/run-geoprocessing.md)
- [Work with time](../../guides/query-analyze/work-with-time.md)
- [Publish rasters](../../guides/publish/publish-rasters.md)
- [Connect from QGIS](../../guides/connect/qgis.md)
