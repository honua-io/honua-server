---
type: reference
title: "Vector tiles"
description: "Honua serves MVT vector tiles per layer with TileJSON metadata and a generated MapLibre style, plus a range proxy for published PMTiles artifacts."
resource: "honua://capability/serve.vector-tiles"
---
# Vector tiles

Honua serves MVT vector tiles per layer with TileJSON metadata and a generated MapLibre style, plus a range proxy for published PMTiles artifacts.

## Base endpoints

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/tiles/{layerId}/{z}/{x}/{y}.mvt` | Vector tile for a layer (XYZ scheme, WebMercator). |
| GET | `/tiles/{layerId}/h3/{z}/{x}/{y}.mvt` | H3 hexagon-aggregated vector tile (returns `501` when the configured feature provider does not support H3). |
| GET | `/tiles/{layerId}/tile.json` | TileJSON 3.0 metadata for the layer. |
| GET | `/api/styles/{layerId}.json` | Generated MapLibre style document for the layer. |
| GET | `/api/styles/glyphs/{fontstack}/{range}.pbf` | Glyphs for the labels of a served style. Any font name is answered, with the bundled face when the server does not have that font. |
| GET, HEAD | `/api/v1/tiles/pmtiles/{*artifactId}` | Range-proxied access to a published PMTiles artifact. |

OGC API Tiles offers the standards-based equivalent of the XYZ routes — see [OGC APIs](ogc-apis.md). Cached raster tiles for GeoServices clients are served at `/rest/services/{serviceId}/MapServer/tile/{z}/{y}/{x}` ([GeoServices REST](geoservices-rest.md)).

## Key parameters

| Endpoint | Parameter | Notes |
| --- | --- | --- |
| `{z}/{x}/{y}.mvt` | `where` | SQL-style attribute filter applied before tiling. |
| `{z}/{x}/{y}.mvt` | `time` | Temporal filter for time-enabled layers; a non-empty filter requires the `temporal.time-series-tiles` entitlement. `time=null,null` applies no filter and requires no temporal entitlement. |
| `h3/{z}/{x}/{y}.mvt` | `where` | Attribute filter. |
| `h3/{z}/{x}/{y}.mvt` | `resolution` | H3 resolution for hexagon aggregation. |

Unknown query parameters, zoom levels outside the configured `Limits:Tiles` range, and out-of-range `x`/`y` coordinates are rejected with a GeoServices JSON error envelope (`{"error":{"code":400,...}}` in an HTTP `200` response). Missing or unauthorized layers return standard HTTP status codes (`401`/`403`/`404` `application/problem+json`). Tiles require the FeatureServer protocol to be enabled on the layer and respect layer access policies.

H3 tiles require the `analytics.h3` entitlement. An inactive entitlement returns a GeoServices error with code `402` in an HTTP `200` response, for both H3 aggregation and non-empty time filters.

Cache lifecycle: tile responses carry a `Cache-Control: max-age=N` header. The TTL is resolved per tileset — a per-tileset override from the `TileOptions:TilesetLifecycle` configuration (keyed `serviceId/layerId/tileMatrixSetId`) takes precedence, otherwise the global `TileOptions:CacheMaxAge` applies.

Metatiling: the seed/render path renders tiles in aligned N×N metatile blocks per pass, controlled by `TileOptions:MetatileFactor` (default `1`, which keeps the per-tile behavior). Larger factors group neighbouring tiles so the provider amortizes per-tile setup.

Scheduled invalidation: `TileCacheExpiry` (`Enabled`, `IntervalSeconds`, `Targets[]` of `serviceId`/`layerId`/`tileMatrixSetId`) periodically dispatches an `invalidate` tile operation per target — the time-based complement to the per-tileset TTL. Disabled by default; the sweep interval is clamped to a 60s minimum.

## PMTiles range proxy

`GET/HEAD /api/v1/tiles/pmtiles/{artifactId}` streams a published PMTiles artifact with `Accept-Ranges: bytes`, `ETag`, and `Last-Modified` headers so MapLibre/PMTiles browser clients can issue HTTP range requests against private object storage. Unknown artifacts return 404. Artifacts are produced by the publish pipeline — see [Publish tiles — PMTiles](../../guides/publish/publish-tiles.md#pmtiles).

The PMTiles proxy and the published COG artifact proxy authorize each read before evaluating
GET/HEAD preconditions. Matching `If-None-Match` returns 304; failed `If-Match` or
`If-Unmodified-Since` returns 412. Entity-tag conditions take precedence over their date
counterparts. `If-Range` resumes a byte range only for a matching strong ETag; stale, weak,
or date validators require a full response. The existing 4 MiB full-response limit still
applies when a range is ignored, returning 413 for larger artifacts.

Artifact ETags use persisted content or storage-generation identity. Byte acquisition is
conditional on that storage generation: a replacement between metadata lookup and reading
returns 412 without the stale validator; a missing object returns 404. Providers that cannot
fence a read return 501. Local storage publishes complete generations atomically; open file
handles retain their immutable bytes without blocking other readers or replacement. Failed
or cancelled replacements preserve the previous published bytes. These guarantees cover
managed publication and reads, not out-of-band edits
to local physical files or independent cloud-provider qualification.

## Examples

> Open `https://server.example.com/tiles/0/tile.json`, `https://server.example.com/tiles/0/12/655/1586.mvt?where=status%3D%27open%27` in a browser.

> Open `https://server.example.com/tiles/0/h3/8/40/98.mvt?resolution=7` in a browser.

> Open the `style` URL returned by TileJSON. It contains the graph Layer ID, which can differ from the numeric tile selector.

## Conformance

OGC API Tiles CITE: 16/16 — see the [API standards summary](../compatibility/ogc-conformance.md) and [cite-status.md](../../cite-status.md). The raw `/tiles` XYZ routes are a Honua convenience surface, not an OGC standard.

## Guides that use this

- [Publish tiles](../../guides/publish/publish-tiles.md)
- [MapLibre web maps](../../guides/connect/maplibre-web-maps.md)
- [Style maps](../../guides/style/style-maps.md)
