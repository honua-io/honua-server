# GeoServices REST — VectorTileServer

Honua exposes a GeoServices REST **VectorTileServer** adapter under
`/rest/services/{serviceId}/VectorTileServer`. It is a thin protocol adapter over the shared
vector-tile, style, and metadata pipelines — it parses Esri-shaped requests, resolves the service
by **name** against the Metadata v2 graph, and formats Esri/Mapbox-compatible responses. It does
not reimplement tile rendering, style storage, or catalog logic.

The service is read-only and follows the service access policy. An anonymous caller can read a
public service. For a private service, the descriptor, tile and style routes return the GeoServices
error `499` (authentication required) to anonymous callers and `403` to signed-in callers without
access. The sprite,
glyph and tilemap resources hold no layer data (the tilemap is computed from the tile grid) and
answer without credentials, so a CDN may keep them for any service; the descriptor and style are
kept only for a public service. Clients read service
metadata with `GET` or with `POST {"f":"json"}` (Esri clients use the latter).

Errors use the GeoServices error envelope, except the tile size limit, which answers with HTTP 413: the HTTP status is 200 and the body is
`{"error":{"code":<code>,"message":...,"details":[...]}}`. In the table below, "→ 400", "→ 404" and
"→ 422" name that `error.code`.

## Per-operation route matrix

| Operation | Method | Route | Response | Notes |
|---|---|---|---|---|
| Service metadata | GET / POST | `/rest/services/{serviceId}/VectorTileServer` | `application/json` | Esri VectorTileServer descriptor: `tiles` template, `tileInfo` (512px WebMercatorQuad), `defaultStyles`, `capabilities: TilesOnly`, `type: indexedVector`, min/max LOD, full/initial extent. |
| Tile | GET | `/rest/services/{serviceId}/VectorTileServer/tile/{z}/{y}/{x}.pbf` | `application/vnd.mapbox-vector-tile` (200), empty (204) | Mapbox Vector Tile with one vector layer per readable layer of the service, up to 32 layers; a service with more readable layers → 400. Layers render at most four at a time. When the layers together pass the tile size limit, the larger layers are rendered again within a share of the limit, dropping attributes and then detail, so every layer stays in the tile. A layer that cannot fit even alone → HTTP 413. Esri `{z}/{y}/{x}` maps directly onto the canonical `(tileCol=x, tileRow=y, zoom=z)` tuple (shared top-left WebMercatorQuad origin). Out-of-range zoom / bad coordinates → 400. |
| Default styles | GET | `/rest/services/{serviceId}/VectorTileServer/resources/styles` | `application/json` | Mapbox GL v8 style (`root.json`) composed from the layer's stored style (or a deterministic geometry-aware default). The vector source is rewritten onto this service: `url` is the service descriptor (from which clients read the full extent) and `tiles` is the service's tile route. |
| Style resource | GET | `/rest/services/{serviceId}/VectorTileServer/resources/styles/{**resourcePath}` | `application/json` | Serves `root.json` (and the bare path). Any other style sub-resource → 404. |
| Sprite resource | GET | `/rest/services/{serviceId}/VectorTileServer/resources/sprites/{spriteResource}` | `application/json` / `image/png` | Scoped-minimal: `sprite.json` / `sprite@2x.json` → empty sprite index (`{}`); `sprite.png` / `sprite@2x.png` → 1×1 transparent PNG. Unknown sprite resource → 404. |
| Glyph range | GET | `/rest/services/{serviceId}/VectorTileServer/resources/fonts/{fontstack}/{range}.pbf` | `application/x-protobuf` | Signed-distance-field glyphs from one bundled sans-serif face (DejaVu Sans), labelled with the requested fontstack. Every fontstack is served with that face, because a renderer drops the whole tile when a glyph request fails. The `0-255`, `256-511`, `512-767` and `8192-8447` ranges are bundled (Latin-1, Latin Extended-A and -B, General Punctuation and the euro sign); any other 256-codepoint range is an empty glyph stack. A range that is not a 256-codepoint window → 404. |
| TileMap (block) | GET | `/rest/services/{serviceId}/VectorTileServer/tilemap/{z}/{y}/{x}/{width}/{height}` | `application/json` | Row-major availability flags for the requested `width × height` block. Tiles overrunning the gridset edge are `0`. Levels outside the LOD scheme → 422; invalid dimensions → 400. |

All routes resolve the service by name and return error code **404** for an unknown service.

Error statuses in this table (400, 404, 422) are GeoServices error codes. The server sends them
as HTTP 200 with a JSON `error` object whose `code` carries the status, as on the other
GeoServices REST endpoints, including the tile and resource routes. Read `error.code`, not the
HTTP status. A layer whose data provider cannot generate vector tiles answers the tile route
with `error.code` 501 the same way. Successful tiles use the real HTTP status: 200 with the
Mapbox Vector Tile, or 204 when the tile is empty.

## Design decisions

These decisions were ratified under epic **#1776** (VectorTileServer) and its child tickets:

- **512px WebMercatorQuad gridset.** `tileInfo` advertises a 512×512 pixel tiling scheme on the
  WebMercatorQuad tile matrix set (`wkid 102100` / `latestWkid 3857`), top-left origin, `pbf`
  format, with Esri's 96 DPI scale ladder for 512px tiles (`295828763.7958` at level 0, halved per level).
- **One vector source, one tile layer per service layer.** The composed style emits exactly one
  vector source (id `esri`) whose `url` is this service's absolute descriptor URL and whose `tiles[]`
  is its absolute tile template. Clients that resolve the source through the service read the dataset
  full extent from the descriptor; clients that use the template fetch tiles directly. A
  stored source `url` is always replaced. The tile and style handlers share one resolver for the
  routable publications the caller may read (resource and service access policy, tenant scope), so
  `root.json` always describes the layers the tile route renders. A single-layer service's tiles carry
  one vector layer named `layer`, styled from that layer's stored style. A multi-layer service packs
  every readable layer into each tile, in layer order, each named for its layer (made unique with a
  numeric suffix); `root.json` holds each layer's stored style layers (or a default by geometry type)
  bound to that `source-layer`, with ids prefixed by the layer name. Layers the caller cannot read are
  left out of both. Only a single-layer service's tiles are generation-addressed, because a generation
  follows one layer's edits.
- **`EsriVectorTileLayer` publication type.** VectorTileServer services publish their tiled layer
  under the `EsriVectorTileLayer` Metadata v2 publication type (wire value `esri-vector-tile-layer`),
  which is the preferred publication type the adapter resolves.
- **No tilemap document.** Every tile inside the grid is drawn on request, so no tile is a leaf
  above the last level. The published tilemap quadtree marks leaf tiles, and a client draws nothing
  more detailed below one, so the descriptor names no `tileMap` and the bare `tilemap` resource is
  not offered. The block form remains for clients that ask for it directly.
- **Stored sources that are not vector tiles stay as stored.** A GeoJSON source of a stored style
  keeps its data and the style layers bound to it. In a multi-layer service its id is prefixed with
  the layer name.
- **Sprites scoped-minimal, glyphs from one bundled face.** Honua does not author per-service
  sprite sheets or glyph stacks. The `resources/sprites/*` routes serve deterministic in-process
  stubs (empty sprite index, 1×1 transparent PNG). The `resources/fonts/*` route serves real glyphs
  for the `0-255`, `256-511`, `512-767` and `8192-8447` ranges from one bundled face
  (`src/Honua.Hosting/Features/Rendering/Glyphs`, regenerated by its `generate_glyphs.py`) for every
  fontstack, and an empty glyph stack for any other range; a codepoint the face does not map is left
  out of its range.
  The composed `root.json` references `sprite`/`glyphs` **only when the style has at least one
  `symbol` layer** (the only Mapbox GL layer type that consumes a sprite or glyph stack); otherwise
  they are omitted so the served document never advertises a reference the client cannot use.

## Implementation

- Endpoints: `src/Honua.Protocols/GeoServices/VectorTileServer/VectorTileServerEndpoints*.cs`
- Style composition: `src/Honua.Protocols/GeoServices/VectorTileServer/Services/VectorTileStyleComposer.cs`
- Sprite stubs: `src/Honua.Protocols/GeoServices/VectorTileServer/Services/VectorTileEmbeddedAssets.cs`
- Bundled glyph ranges: `src/Honua.Hosting/Features/Rendering/BundledGlyphs.cs`
- Route catalog: `src/Honua.Server/EndpointRegistry.cs`
- Integration tests: `tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/VectorTileServer/`
