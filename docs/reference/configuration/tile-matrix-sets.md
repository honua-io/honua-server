---
type: reference
title: "Tile matrix sets"
description: "Configure built-in catalogue grids, OGC Two Dimensional Tile Matrix Set JSON files, and custom tile matrix sets."
---
# Tile matrix sets

Honua always serves two tile matrix sets: `WebMercatorQuad` (EPSG:3857) and `WorldCRS84Quad` (CRS84).
Operators can add more in the `TileMatrixSets` configuration section, in three ways:

| Key | Default | What it adds |
|---|---|---|
| `TileMatrixSets:Catalog` | `[]` | Built-in grids from the embedded catalogue, by id, or `["*"]` for every catalogue grid. |
| `TileMatrixSets:CustomJsonFiles` | `[]` | Paths to OGC Two Dimensional Tile Matrix Set 2.0 JSON files supplied by the operator. |
| `TileMatrixSets:Custom` | `[]` | Grids typed level by level in configuration. |

Every added grid is advertised next to the two built-ins in the OGC API - Tiles tile matrix set list,
the tileset lists for datasets and collections, and WMTS capabilities. With nothing configured, those
documents are unchanged. ImageServer WMTS is the exception: it has [its own list](#imageserver-wmts).

## Choosing catalogue grids

```json
{
  "TileMatrixSets": {
    "Catalog": ["NZTM2000Quad", "UTM33NWGS84Quad"]
  }
}
```

As environment variables, list entries are indexed:
`TileMatrixSets__Catalog__0=NZTM2000Quad`, `TileMatrixSets__Catalog__1=UTM33NWGS84Quad`.
Use `TileMatrixSets__Catalog__0=*` to register the whole catalogue (129 grids).

An id that is not in the catalogue stops the server at startup with a message naming it.

### Catalogue ids

These grids are OGC TMS 2.0 encodings of the OGC 2D Tile Matrix Set registry (OGC 17-083r4), embedded
unchanged. Their `uri` is the one in the source definition.

| Id | CRS |
|---|---|
| `WGS1984Quad` | EPSG:4326 |
| `WorldMercatorWGS84Quad` | EPSG:3395 |
| `EuropeanETRS89_LAEAQuad` | EPSG:3035 |
| `CanadianNAD83_LCC` | EPSG:3978 |
| `NZTM2000Quad` | EPSG:2193 |
| `LINZAntarticaMapTilegrid` | EPSG:5482 |
| `UPSArcticWGS84Quad` | EPSG:5041 |
| `UPSAntarcticWGS84Quad` | EPSG:5042 |
| `UTM31WGS84Quad` | EPSG:32631 |

### Honua-generated UTM grids

Honua also generates one grid per UTM zone and hemisphere from `UTM31WGS84Quad`:

| Id | CRS |
|---|---|
| `UTM01NWGS84Quad` … `UTM60NWGS84Quad` | EPSG:32601 … EPSG:32660 |
| `UTM01SWGS84Quad` … `UTM60SWGS84Quad` | EPSG:32701 … EPSG:32760 |

UTM coordinates are relative to each zone with the same 500,000 m false easting, so north-zone grids
reuse the `UTM31WGS84Quad` levels unchanged. South-zone grids move the origin north by the
10,000,000 m false northing. These grids are defined by Honua, not by the OGC registry: their `uri` is
`https://honua.io/def/tms/<id>`, for example `https://honua.io/def/tms/UTM33SWGS84Quad`.

## Supplying a grid as a JSON file

```json
{
  "TileMatrixSets": {
    "CustomJsonFiles": ["/etc/honua/tms/my-grid.json"]
  }
}
```

Each file holds one OGC TMS 2.0 definition (`id`, `crs`, optional `orderedAxes`, and `tileMatrices`).
Startup validation applies the same rules as for grids typed in configuration: a positive SRID taken
from the `crs`, positive tile sizes, at least one level, scale denominators that decrease as the level
increases, and a cell size consistent with each scale denominator. All levels must share one point of
origin and one tile size.

## ImageServer WMTS

The WMTS endpoint of an image service (`/rest/services/{id}/ImageServer/WMTS`) serves only
`WebMercatorQuad` until a grid is also named in `GeoServices:ImageServer:TileMatrixSets:Enabled`:

```json
{
  "TileMatrixSets": {
    "Catalog": ["NZTM2000Quad"]
  },
  "GeoServices": {
    "ImageServer": {
      "TileMatrixSets": {
        "Enabled": ["NZTM2000Quad", "WorldCRS84Quad"]
      }
    }
  }
}
```

As environment variables: `GeoServices__ImageServer__TileMatrixSets__Enabled__0=NZTM2000Quad`.

A catalogue or custom grid needs both settings; `WorldCRS84Quad` is built in and needs only this one.
List grids by id: `*` has no meaning here. An id that is not registered is ignored without an error,
so check the service's WMTS capabilities after a change. Enable a grid only once every running server
has it registered, or a server still starting up can refuse a tile another one advertised.

## Rejected definitions

Startup fails, with a message naming the grid, when:

- a custom grid (from `Custom` or `CustomJsonFiles`) uses `WebMercatorQuad` or `WorldCRS84Quad` as its id;
- a custom grid uses the id of a catalogue grid; the message names the custom entry and the catalogue
  grid it collides with, whether or not that catalogue grid is opted in;
- two custom grids share an id;
- a JSON file is missing, cannot be parsed, or uses `variableMatrixWidths`. Grids whose matrix width
  varies by row (for example `CDB1GlobalGrid` and `GNOSISGlobalGrid`) are not supported.

## Related

- [OGC API reference](../protocols/ogc-apis.md)
- [WMS, WFS, WCS and WMTS reference](../protocols/wms-wfs-wcs-wmts.md)
- [Environment variables](environment-variables.md)
