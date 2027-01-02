---
type: guide
title: "Style map layers"
description: "Set a layer's symbology once, as a MapLibre Style Spec v8 document, so vector-tile clients, WMS and static-map rendering, and the `drawingInfo` response reads the same document. The server does not generate or paint label classes. An author-supplied drawingInfo, including labelingInfo, is stored and returned unchanged."
resource: "honua://capability/styling.defaults"
resources:
  - "honua://capability/styling.auto-suggest"
---
# Style map layers

Set a layer's symbology once, as a MapLibre Style Spec v8 document, so vector-tile clients, WMS and static-map rendering, and the `drawingInfo` response reads the same document. Generated feature labels are not part of that contract. An author-supplied `labelingInfo` is.

**Prerequisites:** a running server ([quickstart](../../get-started/quickstart.md)), a published layer ([publish layers](../publish/publish-layers.md)), and an admin API key ([authentication](../secure/authentication.md)).

Honua stores exactly one canonical style per layer — MapLibre JSON. `drawingInfo` and SLD are accepted as inputs and derived as outputs. Fill, line, and circle symbology is what those renderers share. Also available in Honua Console — UI guide coming soon.

## Feature labeling is not served

The styling capability keys are `styling.defaults`, `styling.auto-suggest`, and `styling.ogc-api-styles`. There is no labeling key. The server does not generate label classes and does not paint them. It does publish an author-supplied `labelingInfo` when one was stored.

- Server-side raster rendering (`SkiaFeatureDrawing.RenderStyledFeature`, used by WMS GetMap, static maps, and MapServer export) paints `fill`, `line`, `circle`, and MapLibre `symbol` icon layers (drawn as marker shapes on points when `layout.icon-image` is set). Text (`layout.text-field`) and stored `labelingInfo` are not drawn.
- Generated `drawingInfo` is a renderer. The default sets `labelingInfo` to null (`FeatureServerMetadataHandlers.BuildDefaultDrawingInfoV2`). `MapLibreToGeoServicesConverter.BuildDrawingInfo` writes a renderer, or a picture marker from `icon-image`, and does not synthesize `labelingInfo`.
- Author-supplied `drawingInfo` is passthrough, not generation. `AdminLayerAuthoringEndpoints.HandleSetDrawingInfo` stores the JSON object unchanged under `geoservices:drawingInfo` (`SetExtensionAsync`). `FeatureServerMetadataHandlers.ResolveDrawingInfoV2` returns that extension before a saved style encoding or the generated default, so an authored `labelingInfo` array is published in FeatureServer metadata. MapServer metadata reads the same extension (`ResolveMapServerDrawingInfo`).
- SLD import stores a `TextSymbolizer` whose label is an `ogc:PropertyName` as a `symbol` layer `text-field` (`SldToMapLibreConverter.BuildTextLayer`). `LabelPlacement` maps to symbol placement, anchor, offset and rotation (`SldParser.ParseLabelPlacement`, `SldToMapLibreConverter.ApplyTextFontAndPlacement`). That import does not emit `labelingInfo`. Tests of it check the stored JSON only.
- Source `labelingInfo` is recorded as migration diagnostics (`MigrationManifestTranslator.BuildResourceLabelClassDiagnostics`). Apply does not write a label style or `labelingInfo` from those diagnostics. A simple field token classified `automated` can still be reported as construct disposition `migrated`. An operator can still store an authored document on the drawing-info route above.
- When a stored style already contains a `symbol` layer, VectorTileServer points `glyphs` at one bundled sans-serif face covering ranges 0-255, 256-511, 512-767, and 8192-8447 (Basic Latin, Latin-1 Supplement, Latin Extended-A and -B, General Punctuation, and the euro sign); other valid ranges return an empty glyph stack. That face is for a client that implements text layout. Default styles omit symbol layers, and the server does not generate label classes.
- Visual certification `CERT-RNDR-LBL-01` has no substantiating lane.

A MapLibre client may paint `text-field` from the style document it fetches. That is the client's drawing, not generated `labelingInfo`. FeatureServer returns `labelingInfo` only when an author stored it in `drawingInfo`.

## Steps

1. Read the layer's current style. Layers that have never been styled return a deterministic default with `styleVersion: 0`:

   In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `GET /api/v1/admin/metadata/layers/{storageLayerId}/style`.

2. Update the style with a MapLibre document. The body is validated against the MapLibre v8 schema (400 on errors), and each successful write increments `styleVersion`:

   Run `PUT /api/v1/admin/metadata/layers/{storageLayerId}/style` with this body, replacing `1` with your layer id in the source name and the tile URL. The style layer must use the source named `layer-{storageLayerId}`, as the default style from step 1 does; otherwise the server answers `400 MapLibre style must include a layer using the Honua tile source.` The server sets that source's `tiles` to its own tile path, so the host you write there is not kept:

   ```json
   {
     "mapLibreStyle": {
       "version": 8,
       "sources": {
         "layer-1": {
           "type": "vector",
           "tiles": ["http://localhost:8080/tiles/1/{z}/{x}/{y}.mvt"]
         }
       },
       "layers": [
         {
           "id": "fill",
           "type": "fill",
           "source": "layer-1",
           "source-layer": "layer",
           "paint": { "fill-color": "#2D69A5", "fill-opacity": 0.6 }
         }
       ]
     },
     "changedBy": "mike",
     "changeSummary": "blue fill"
   }
   ```

   The same endpoint also accepts `{ "drawingInfo": { ... } }` with a `simple`, `uniqueValue`, or `classBreaks` renderer; it is converted to MapLibre, and anything that cannot be translated is reported in `unsupportedSymbolizers[]` in the response.

3. Ask the server to suggest a style instead of writing one by hand. The suggestion is advisory — apply it with the PUT above:

   Run `POST /api/v1/admin/metadata/layers/{storageLayerId}/suggest-style` with `{"preferredMethod":"Quantile","preferredPalette":"Viridis","classCount":5}`.

   The response contains a ready-to-apply `mapLibreStyle`, a matching `drawingInfo`, and legend metadata. All request fields are optional (`preferredField`, `preferredMethod` of `EqualInterval`/`Quantile`/`NaturalBreaks`/`UniqueValue`, `preferredPalette` of `Viridis`/`Bold`/`RdBu`, `classCount` 2–12). Unsupported method and palette preferences are ignored; `classCount` is clamped to 2–12. Field-based classification requires the Pro `styling.auto-suggest` entitlement; Community editions get geometry-aware defaults.

4. Serve themed variants from the style endpoint. Themes are derived on read — the stored style is untouched. On a default install the endpoint answers 401 without credentials, so the client needs read access ([authentication](../secure/authentication.md)):

   Open the `style` URL advertised by TileJSON and append `?theme=dark`. Its `layerId` is the graph Layer ID, independent of the numeric tile selector.

   Supported themes are `default`, `dark`, `colorblind-safe`, and `print`; an unknown value returns 400. The publication-keyed path identifies the published layer in the metadata graph. Use `GET /ogc/styles/{styleId}` to retrieve a named style, including derived SLD through `Accept` negotiation. Take `styleId` from the `id` values that `GET /ogc/styles` lists, or from a collection's `stylesheet` link: a layer's style id is its catalog id, so same-named layers in different services keep separate styles. The numeric OGC collection id is not a style id and returns 404.

5. Point clients at the one style. Nothing else to configure per protocol:

   - MapLibre/MVT clients fetch `GET /api/styles/{layerId}.json` and render tiles from `/tiles/{layerId}/{z}/{x}/{y}.mvt` client-side.
   - WMS GetMap, static maps, and MapServer `export` render server-side from the canonical document (themes are not applied on these raster paths).
   - FeatureServer clients receive a `drawingInfo` renderer derived from fill, line, and circle paint when no author-supplied document is stored. That derived document does not include `labelingInfo`. An authored document, including `labelingInfo`, is returned unchanged. See [Feature labeling is not served](#feature-labeling-is-not-served).

## Verify

Run `GET /api/v1/admin/metadata/layers/{storageLayerId}/style` again in the explorer.

Expected (trimmed): the document you wrote plus revision metadata.

```json
{ "mapLibreStyle": { "version": 8, "layers": [ { "id": "fill" } ] },
  "styleVersion": 1, "revisedBy": "mike", "changeSummary": "blue fill" }
```

## Troubleshoot

- **400 on PUT** — the MapLibre document failed schema validation; the response body names the offending property. Fix the document rather than retrying.
- **200 but `unsupportedSymbolizers[]` is non-empty** — a submitted `drawingInfo` used a renderer outside `simple`/`uniqueValue`/`classBreaks` (code `RENDERER_TYPE_UNSUPPORTED`); the layer falls back to a default style. Submit MapLibre directly for those cases.
- **`?theme=unknown` returns 400** — only `default`, `dark`, `colorblind-safe`, and `print` are valid theme values.
- **Suggestion ignores `preferredField`** — field-based classification needs the Pro `styling.auto-suggest` entitlement; Community responses say so in `observations`.
- **Style changes do not show up in tiles** — caches are tag-invalidated on write, but browsers may cache `/api/styles/{layerId}.json`; hard-reload the client. See [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Import SLD styles](import-sld-styles.md)
- [Connect MapLibre web maps](../connect/maplibre-web-maps.md)
- [Publish tiles](../publish/publish-tiles.md)
