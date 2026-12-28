---
type: guide
title: "Publish terrain and elevation"
description: "You'll have a DEM served as Terrain-RGB tiles for MapLibre 3D terrain, plus numeric elevation queries, in about 10 minutes."
resource: "honua://capability/serve.elevation"
resources:
  - "honua://capability/raster.terrain-rgb"
  - "honua://capability/serve.terrain-quantized-mesh"
---
# Publish terrain and elevation

See the [Honua vocabulary](../../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

You'll have a DEM served as Terrain-RGB tiles for MapLibre 3D terrain, plus numeric elevation queries, in about 10 minutes.

**Prerequisites:** A running server ([quickstart](../../get-started/quickstart.md)), admin credentials ([authentication](../secure/authentication.md)), and a single-band DEM GeoTIFF. Raster storage needs the `postgis_raster` extension in the server's database. Without it, as on the feature-only quickstart, `POST /api/v1/admin/import/raster` returns `503` with that operator action (enable `postgis_raster`, then restart the server), and terrain and elevation requests return `404`.

Honua encodes registered single-band raster sources as Terrain-RGB PNG tiles and Cesium quantized-mesh tiles, and exposes the same data through point/profile elevation endpoints. This guide covers the workflow; the full endpoint contract lives in the [terrain and elevation reference](../../reference/protocols/terrain-and-elevation.md).

## Steps

### 1. Import the DEM into a layer

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `POST /api/v1/admin/import/raster` with form values `file=dem.tif`, `layerId=1`, and `name=City DEM`.

Terrain requires exactly one numeric elevation band and a consistent source CRS across the layer's rasters (see [Publish rasters](publish-rasters.md) for import options). Band values are treated as meters when no vertical unit is declared.

### 2. Fetch the terrain TileJSON

Open `http://localhost:8080/terrain/{layerId}/tile.json` in a browser, substituting the layer id.

`{layerId}` accepts the numeric layer id or the layer's name (its collection id, not the service name). The response is TileJSON 3.0 plus Honua `encoding`, `source`, and `noData` extensions; check `"supported": true` before wiring up clients.

### 3. Add the source to MapLibre

```js
map.addSource("dem", {
  type: "raster-dem",
  url: "http://localhost:8080/terrain/1/tile.json",
  encoding: "mapbox",
  tileSize: 256
});
map.setTerrain({ source: "dem" });
```

Tiles use the standard formula `elevationMeters = -10000 + ((R * 256 * 256 + G * 256 + B) * 0.1)`. No-data and uncovered pixels have RGBA `[0, 0, 0, 0]`; honor alpha `0` as missing data. A valid `-10000 m` sample has RGB `[0, 0, 0]` with alpha `255`.

For a Cesium quantized-mesh client, use the same dataset's `/terrain/{layerId}/layer.json` manifest and check `supported` and `available`. Its `.terrain` tiles use geographic EPSG:4326 TMS coordinates, with rows increasing from south to north; use the manifest's tile templates rather than the MapLibre PNG coordinates. See the [quantized-mesh contract](../../reference/protocols/terrain-and-elevation.md#quantized-mesh-terrain) for compression and optional vertex normals.

### 4. Query elevation values

Open `http://localhost:8080/elevation/{layerId}/value?x=-122.45&y=37.76` in a browser.

Coordinates default to WGS 84; pass `srid` for projected input and `mosaicRule` (`newest`, `oldest`, `average`, `max`, `min`) to override the layer's mosaic default for the point lookup.

### 5. Sample an elevation profile

Open `http://localhost:8080/elevation/1/profile?line=LINESTRING(-122.45%2037.76,-122.40%2037.80)&sampleCount=100` in a browser (or call `client.elevation().profile("1", line="LINESTRING(-122.45 37.76, -122.40 37.80)", sample_count=100)` with the Python SDK).

Returns ordered distance/elevation samples along the line (geodesic distances, PostGIS 3.4+ required). `sampleCount` defaults to 100, capped by `Limits:Elevation:MaxSampleCount`.

## Verify

Open `http://localhost:8080/terrain/{layerId}/12/655/1583.png` in a browser. The response should be:

```text
200 image/png
```

A fully uncovered (but valid) tile coordinate still returns a valid transparent PNG rather than `404`.

## Troubleshoot

- **`tile.json` reports `"supported": false`** — read `unsupportedReasons`: the usual causes are a multi-band source, an unusable SRID (such as `0`), or mixed CRSs across the layer's rasters.
- **Tile requests return `422`** — same source requirements as above; metadata can return `200` while tiles fail, so diagnose from `tile.json` first.
- **`404` for the dataset** — the layer id is unknown or has no registered raster source; confirm the step 1 import succeeded.
- **Terrain looks flat or spiky at edges** — ensure the client honors PNG alpha `0` as missing data. Do not filter solely by RGB `[0, 0, 0]`: a valid `-10000 m` elevation retains alpha `255`.
- **Stale tiles after re-importing the DEM** — raster import invalidates the `terrain` cache tag automatically; if a proxy caches tiles, honor `Cache-Control` or purge it.

More help: [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [3D in Honua](../3d-in-honua.md) — cross-surface 3D Tiles, terrain, elevation, and I3S overview.
- [Terrain and elevation reference](../../reference/protocols/terrain-and-elevation.md) — full response contracts, caching, and limits.
- [Publish rasters](publish-rasters.md) — raster import options and mosaic strategies.
- [Publish 3D scenes](publish-3d-scenes.md) — 3D Tiles on top of your terrain.
