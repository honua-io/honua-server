---
type: reference
title: "Styles"
description: "Reference for managing layer styles."
resource: "honua://capability/styling.defaults"
---
# Styles

Reference for managing layer styles. The canonical style document is MapLibre Style Spec v8 JSON; the server back-generates a GeoServices `drawingInfo` renderer from it so MapServer and FeatureServer symbology stay in sync. That generated snapshot does not include `labelingInfo`. The server does not generate or paint label classes. An author-supplied `drawingInfo`, including `labelingInfo`, is stored unchanged and returned on FeatureServer metadata. See [Feature labeling is not served](../../guides/style/style-maps.md#feature-labeling-is-not-served).

All admin endpoints require admin authentication — see [Authentication](../../guides/secure/authentication.md).

## Layer style read and write

These two routes are deprecated aliases and return deprecation headers. Use the canonical `/ogc/styles/{styleId}` routes for new integrations. A style ID identifies the style; it is not the layer's storage handle.

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/metadata/layers/{storageLayerId}/style` | Get the layer style (MapLibre + cached `drawingInfo` + revision metadata) |
| PUT | `/api/v1/admin/metadata/layers/{storageLayerId}/style` | Update the layer style; accepts optional `changedBy` and `changeSummary`, reports `unsupportedSymbolizers[]` with stable codes |

The MapLibre payload must be a valid Style Spec v8 document with at least one layer; an empty `layers` array returns `400`. Layers that omit `source` default to the auto-injected tile source `layer-{layerId}` (source-layer `layer`). `changeSummary` is capped at 1000 characters. Unsupported symbolizer codes are `RENDERER_TYPE_UNSUPPORTED`, `SYMBOL_TYPE_UNSUPPORTED`, `PICTURE_MARKER_PARTIAL`, and `RENDERER_PAYLOAD_INCOMPLETE`; the request still succeeds with a best-effort fallback.

In the authorized [API explorer](../openapi-and-explorer.md), run `PUT /api/v1/admin/metadata/layers/{storageLayerId}/style` with this body:

```json
{
  "mapLibreStyle": {
    "version": 8,
    "sources": {},
    "layers": [
      {
        "id": "parcels-fill",
        "type": "fill",
        "paint": { "fill-color": "#2D69A5", "fill-opacity": 0.4 }
      }
    ]
  },
  "changeSummary": "Initial parcels style"
}
```

## SLD import and export

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/metadata/layers/{storageLayerId}/style/import-sld` | Convert an SLD/SE 1.0 or 1.1 XML document to MapLibre style JSON and store it (1 MiB body cap) |
| GET | `/api/v1/admin/metadata/layers/{storageLayerId}/style/export-sld` | Export the stored MapLibre style as an `application/xml` SLD 1.0 document; diagnostic count in `X-Sld-Diagnostic-Count` |

Run `POST /api/v1/admin/metadata/layers/{storageLayerId}/style/import-sld` and use `parcels.sld` as the XML request body.

## Style suggestions

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/metadata/layers/{storageLayerId}/suggest-style` | Generate a suggested style for a layer from its schema and data |

Run `POST /api/v1/admin/metadata/layers/{storageLayerId}/suggest-style` with `{}`.

## Public style fetch and themes

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/styles/{layerId}.json` | Public MapLibre style fetch; optional `?theme=default\|dark\|colorblind-safe\|print` applies a deterministic theme transform |
| GET | `/api/styles/glyphs/{fontstack}/{range}.pbf` | Glyphs for style labels; needs no credential |

`layerId` is the exact graph Layer ID, independent of its storage handle and Service-local index. Follow the style URL advertised by TileJSON or the OGC Features collection.

MapLibre refuses a style that uses `text-field` without `glyphs`. When a stored style names no `glyphs`, the served document points to the glyph route above; a `glyphs` URL in the stored style is kept. The route draws every font with one bundled sans-serif face that covers Basic Latin, Latin-1, Latin Extended and general punctuation. Characters outside those ranges are not drawn, so name your own `glyphs` server when you need other scripts or the original typeface.

The output cache varies per theme; the admin update endpoint invalidates every variant on each revision.

## OGC API Styles

Named styles are also exposed through the standards-based OGC API Styles surface:

| Method | Path | Purpose |
|---|---|---|
| GET | `/ogc/styles` | List styles |
| GET | `/ogc/styles/{styleId}` | Fetch a style. The strong `ETag` is the stored version plus the canonical MapLibre content hash, and every encoding of that style returns the same tag. |
| GET | `/ogc/styles/{styleId}/impact` | Associations and map or app consumers of the style in the caller's tenant, with the same `ETag` and an impact hash. Requires the same rights as the style PUT. `impactComplete` is false when the scan is capped. |
| GET | `/ogc/styles/{styleId}/metadata` | Fetch style metadata |
| POST | `/ogc/styles` | Create a style |
| PUT | `/ogc/styles/{styleId}` | Replace a style. `If-Match` and `X-Honua-Style-Impact` are optional; when either is sent, a mismatch returns 412 and the body is not stored. Saves that send either header are serialized per stored style, and each is checked against the style as the previous save left it: of two saves sent with the same entity tag, one is stored and the other returns 412. A save that waits more than two seconds for another save of the same style returns 409; reload and retry. Conditional saves also check the stored version atomically when writing: another write that commits after the precondition check causes the conditional save to return 412. A request that sends neither header remains an unconditional replace. |
| DELETE | `/ogc/styles/{styleId}` | Delete a style |

## Related guides

- [Style maps](../../guides/style/style-maps.md) — how MVT, MapServer, and WMS consume the canonical style document
- [Import SLD styles](../../guides/style/import-sld-styles.md)
