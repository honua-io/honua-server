---
type: reference
title: "GeoServices REST"
description: "Honua serves a GeoServices REST surface under /rest/services, plus a Portal Sharing slice under /sharing/rest for token issuance and item discovery."
resource: "honua://capability/serve.geoservices-root"
resources:
  - "honua://capability/analytics.h3"
  - "honua://capability/analytics.spatial-join"
  - "honua://capability/serve.geoservices-featureserver"
  - "honua://capability/serve.geoservices-mapserver"
  - "honua://capability/serve.geoservices-geometry-service"
  - "honua://capability/identity.portal-sharing"
  - "honua://capability/editing.branch-versioning"
  - "honua://capability/printing.pdf-output"
  - "honua://capability/printing.layout-templates"
---
# GeoServices REST

Honua serves a GeoServices REST surface under `/rest/services`, plus a Portal Sharing slice under `/sharing/rest` for token issuance and item discovery. Compatibility is limited to the operations documented in the [GeoServices parity matrix](../compatibility/geoservices-parity.md) and the certified client workflows; it does not imply blanket compatibility with desktop GSR clients, ArcGIS Field Maps, Koop, or the ArcGIS Maps SDK for JavaScript.

Which of these surfaces independent clients prove is generated from client-lane runs in the [client compatibility matrix](../compatibility/client-matrix.md). Surfaces it lists as unproven are served without a compatibility claim.

## Catalog and portal routes

| Method | Path | Purpose |
| --- | --- | --- |
| GET, POST | `/rest/info` | Compatibility info (`currentVersion: 10.8`, SOAP URLs, and `authInfo`). When `Authentication:PortalToken:Enabled` is `true` (the default), `authInfo.isTokenBasedSecurity` is `true` and `tokenServicesUrl` points to `/sharing/rest/generateToken`; when `false`, `isTokenBasedSecurity` is `false` and `tokenServicesUrl` is omitted. |
| GET | `/rest/services` | Service catalog listing. |
| GET, POST | `/sharing/rest/generateToken` | GeoServices REST token issuance. |
| GET | `/sharing/rest/info` | Portal sharing info. |
| GET | `/sharing/rest/portals/self`, `/sharing/rest/community/self` | Portal/community self documents. For a signed-in worker with a durable identity, `community/self` also returns `actorId`. |
| GET | `/sharing/rest/search` | Portal item search. |
| GET | `/sharing/rest/content/items/{id}`, `.../{id}/data` | Portal item metadata and data. |
| GET, POST | `/sharing/rest/oauth2/authorize`, `/callback`, `/token` | Portal OAuth2 named-user bridge. |

> Open `https://server.example.com/rest/services?f=json` in a browser.

To assign work for offline discovery, store the worker’s opaque `actorId` as the task assignee. The worker can then pass the same value to `GET /api/v1/tasks?serviceId=…&assignee=…`. The filter compares the stored value exactly. A task previously assigned by login name or subject appears under that original value. A planner can reassign an assigned or in-progress task to the worker’s `actorId` to make it appear in that worker’s offline task list.

## FeatureServer

Base: `/rest/services/{serviceId}/FeatureServer` (service and `/{layerId}` metadata via GET or POST).

### Calendar dates and timestamps

GeoServices REST service imports preserve `esriFieldTypeDateOnly` as PostgreSQL `DATE` and
canonical `Date`. GeoServices metadata advertises `esriFieldTypeDateOnly`, and
JSON/PBF attributes carry ISO `yyyy-MM-dd` calendar dates or null. Calendar dates
have no time zone. Date-only filters use SQL `DATE` literals, for example
`DateOfFlight >= DATE '2026-01-11' AND DateOfFlight < DATE '2026-01-12'`.
Invalid non-null source dates count as failed import rows rather than silently
becoming null or text. Arrow queries encode declared calendar dates as Date32.

This corrects the previous output for existing canonical `Date` fields, which
advertised `esriFieldTypeDate` and emitted epoch milliseconds (or Arrow timestamps).
Clients must read the declared field type and retain calendar dates as dates.
Canonical `DateTime` fields continue to advertise `esriFieldTypeDate` and emit
epoch milliseconds. Existing imports whose date-only fields became text require
a fresh import; this correction does not rewrite those tables in place.

### Operations

| Operation group | Routes | Notes |
| --- | --- | --- |
| Query | `/{layerId}/query` (GET, POST), `/query` (service level) | `where`, `objectIds`, `geometry`, `geometryType`, `inSR`, `spatialRel`, `outFields`, `outSR`, `returnGeometry`, `orderByFields`, `resultOffset`, `resultRecordCount`, `outStatistics`, `groupByFieldsForStatistics`, `returnCountOnly`, `returnIdsOnly`, `time`, `f`. See [GeoServices parity — FeatureServer](../compatibility/geoservices-parity.md#featureserver) for full parameter semantics. |
| Edits | `applyEdits` (service and layer), `/{layerId}/addFeatures`, `updateFeatures`, `deleteFeatures` | POST only. |
| Attachments | `/{layerId}/queryAttachments`, `/{layerId}/{featureId}/attachments`, `addAttachment`, `updateAttachment`, `deleteAttachments`, `attachments/{attachmentId}` | |
| Related records | `/{layerId}/queryRelatedRecords` (GET, POST), `/relationships` | |
| Offline sync | `createReplica`, `extractChanges`, `synchronizeReplica`, `unRegisterReplica`, `replicas`, `replicas/{replicaId}` | Preview/opt-in in 2026.1, with service-local `Sync` capability required (declare or withdraw it via the admin service settings-caps endpoint with `syncEnabled: true` or `false`; services with non-managed/source-backed layers are refused). Security/isolation and lifecycle truth are in scope; broader parity is deferred to release/2027.1. |
| Branch versioning (Pro; Preview in 2026.1) | `/rest/services/{serviceId}/VersionManagementServer` — `versions`, `create`, per-version operations and jobs | Experimental and off by default; routes return 404 until `versioning.branch` is enabled. |
| Bulk and SQL | `append` (service and layer), `/{layerId}/calculate`, `validateSQL`, `queryDomains`, `getEstimates` | |
| Temporal and binning | `/{layerId}/queryTopFeatures`, `queryDateBins`, `temporalExtent`, `queryBins` | |
| Spatial analytics (Pro tier) | `/{layerId}/queryH3` (GET, POST), `queryClusters`, `spatialJoin`, `queryBufferAggregate`, `queryDensity` (POST) | Return 402 when the entitlement is inactive (POST operations validate required parameters with 400 first); `queryH3` returns 501 when the configured feature provider does not support H3, when the PostGIS database lacks the h3-pg extensions, or for a source-backed PostGIS layer; `queryClusters`, `spatialJoin`, `queryBufferAggregate` and `queryDensity` also return 501 for a source-backed PostGIS layer (target or join layer); `limits.analysis.h3Available` in the capability manifest reports database support. |
| Renderer | `/{layerId}/generateRenderer` (GET, POST) | |

Registered read-only or no-op stubs (return HTTP `200` empty/default documents rather than fabricating stored state): `sharedTemplates` and `sharedTemplates/query` (`{"sharedTemplates":[]}`), `htmlPopup` (`esriServerHTMLPopupTypeNone`), `/{layerId}/hasAssets` (`{"hasAssets":false}`), `/{layerId}/queryAssets` (`{"assets":[],"exceededTransferLimit":false}`), and `/{layerId}/cleanupAssets`. Registered but **not implemented** (return a GeoServices JSON error envelope in an HTTP `200` response — `{"error":{"code":400,...}}`): `POST sharedTemplates/add`, `update`, and `delete`, `/{layerId}/uploadAssets`, `/{layerId}/convert3D`, `/{layerId}/query3D`, and `POST /{layerId}/metadata/update`; `GET image` returns `{"error":{"code":404,...}}` in an HTTP `200` response. GET-only `queryContingentValues` is implemented and returns graph-backed definitions (or an empty collection).

### Layer index

`{layerId}` in these paths is the layer's `serviceLayerIndex`: the `id` listed for it in the service document at `/rest/services/{serviceId}/FeatureServer?f=json`. It is an integer scoped to one service. New services default to the next free integer starting at `0`, a publish request may name an unused `serviceLayerIndex`, and GeoServices migration preserves each layer's source number. Existing installs keep their current indexes, so read `id` from the service document when targeting an existing service.

> Open `https://server.example.com/rest/services/roads/FeatureServer?f=json` in a browser, take a layer `id`, then open `https://server.example.com/rest/services/roads/FeatureServer/{id}/query?where=1%3D1&outFields=*&resultRecordCount=10&f=json`.

### Editing from the SDK

Use the `@honua/sdk-js` FeatureLayer client and call `applyEdits({ adds: [{ geometry: { x: -122.4, y: 37.8 }, attributes: { name: "New point" } }] })`.

## MapServer

Base: `/rest/services/{serviceId}/MapServer` (service and `/{layerId}` metadata via GET or POST).

### Publication drawing mode

Set `options.mapServerDrawingMode` on the canonical metadata service to `"cached"`
or `"dynamic"`. The option applies to every map publication in that service.
An absent option preserves cached drawing. Values are case-insensitive strings;
explicit nulls, unknown modes and other JSON types fail metadata graph validation.

```json
{
  "options": {
    "mapServerDrawingMode": "dynamic"
  }
}
```

Cached services advertise `singleFusedMapCache: true` and `tileInfo`, and provide
cached tiles, MapServer WMTS and tile-package export. Dynamic services advertise
`singleFusedMapCache: false`, omit `tileInfo`, and disable tile export. Their tile
and tile-export requests return 400; MapServer WMTS requests return 404. Map
export, identify, legend, find and REST query remain available in both modes.
This option does not enable the separate GeoServices REST `dynamicLayers` contract.

The canonical `/ogc/services/{serviceId}/wmts` publication remains independent
of MapServer drawing mode when the service enables WMTS. To expose cached and
dynamic maps over the same data, create two services whose publications reference
the same resources and storage bindings, with the corresponding drawing modes.

| Operation | Routes | Notes |
| --- | --- | --- |
| Export map | `/export` (GET, POST) | `bbox`, `bboxSR`, `imageSR`, `size`, `format`, `transparent`, `layers`, `layerDefs`, `time`, `f`. |
| Identify | `/identify` (GET, POST) | `geometry`, `geometryType`, `sr`, `layers`, `tolerance`, `mapExtent`, `imageDisplay`. |
| Legend | `/legend` (GET, POST) | |
| Find | `/find` (GET, POST) | `searchText`, `searchFields`, `layers`, `contains`. |
| Generate KML | `/generateKml` (GET, POST) | |
| Query | `/{layerId}/query`, `/query` (GET, POST) | Same query parameters as FeatureServer. |
| Layer metadata | `/layers`, `/allLayersAndTables`, `/queryDomains` (GET, POST); `/{layerId}/{featureId}` (GET) | |
| Related/attachments | `/{layerId}/queryRelatedRecords`, `/{layerId}/queryAttachments`, `/{layerId}/generateRenderer` | |
| Cached tiles | `/tile/{z}/{y}/{x}` | |
| OGC pass-through | `/WMS`, `/WMTS`, `/WMTS/{**restPath}` | See [WMS, WFS, WCS, WMTS](wms-wfs-wcs-wmts.md). |

Map export accepts `bbox` as either `xmin,ymin,xmax,ymax` or a GeoServices REST JSON envelope
with those four properties, including the envelope representation that desktop GIS
clients emit. Both representations use CRS x/y coordinate order and the same finite
coordinate, extent and geographic-range validation. `bboxSR` controls the input
CRS and defaults to the service CRS when omitted.

> Open `https://server.example.com/rest/services/roads/MapServer/export?bbox=-122.5,37.7,-122.3,37.9&size=800,600&format=png&f=image` in a browser.

See [GeoServices parity — MapServer](../compatibility/geoservices-parity.md#mapserver--wms--wmts) for parameter-level coverage.

## ImageServer

ImageServer is **GA in 2026.1** (2026-10-24 operator ruling, superseding the
2026-09-03 Preview ruling for ImageServer only). ImageServer WMTS routes stay
**Preview in 2026.1**; their non-security parity work is deferred to release/2027.1.
See the [lifecycle and contract](../compatibility/geoservices-parity.md#imageserver),
including the explicit unavailable-export error behavior.

Base: `/rest/services/{serviceId}/ImageServer` (raster-backed services).

| Operation | Routes | Notes |
| --- | --- | --- |
| Export image | `/exportImage` (GET, POST) | `bbox`, `bboxSR`, `imageSR`, `size`, `format`, `mosaicRule`, `renderingRule`, `f`. |
| Identify | `/identify` (GET, POST) | Pixel value lookup. |
| Cached tiles | `/tile/{level}/{row}/{col}` | |
| Catalog query | `/query` (GET, POST) | |
| Statistics | `/computeStatisticsHistograms`, `/computeHistograms`, `/computeClassStatistics`, `/statistics`, `/histograms`, `/getSamples` (GET, POST) | |
| Metadata | `/keyProperties`, `/rasterAttributeTable`, `/rasterFunctionInfos`, `/multidimensionalInfo`, `/slices`, `/legend`, `/conf.json` | |
| OGC pass-through | `/WCS` | WCS 2.0.1 and 1.0.0 KVP; see [WMS, WFS, WCS, WMTS](wms-wfs-wcs-wmts.md). |

> Open `https://server.example.com/rest/services/dem/ImageServer/exportImage?bbox=-122.5,37.7,-122.3,37.9&size=512,512&format=tiff&f=image` in a browser.

### Tiled-consumption metadata (`tileInfo`)

By default an ImageServer advertises a **dynamic** service (`singleFusedMapCache: false`, no `tileInfo`). This keeps the descriptor — which the .NET GIS client SDK native runtime reads verbatim from `/conf.json` — compatible with the dynamic `exportImage` load path; advertising a cache makes that native runtime treat the service as cached and reject the configuration.

The `/tile/{level}/{row}/{col}` route is always served; while no cache is advertised it accepts levels up to 28. To let tiled GeoServices REST clients that use `metadata.tileInfo.lods` consume it directly, opt in to the static WebMercatorQuad cache descriptor:

| Setting | Default | Effect |
| --- | --- | --- |
| `GeoServices:ImageServer:TileMetadata:Enabled` | `false` | When `true`, ImageServer metadata reports `singleFusedMapCache: true` plus a WebMercatorQuad `tileInfo` block (256×256 tiles, origin `(-20037508.34, 20037508.34)`, spatial reference 102100/3857, and the standard level-of-detail array). |
| `GeoServices:ImageServer:TileMetadata:MaxLevel` | `23` | Highest zoom level emitted in `tileInfo.lods`. When `Enabled` is `true`, the tile route refuses deeper levels with error `400`; WMTS keeps its own tile matrix set (levels 0-22). |

Enable it only for deployments that primarily serve tiled GeoServices REST clients; the native .NET GIS client SDK dynamic `exportImage` path expects the default (dynamic) contract.

See [GeoServices parity — ImageServer](../compatibility/geoservices-parity.md#imageserver).

## Geometry service

Base: `/rest/services/Utilities/Geometry/GeometryServer` (all operations accept GET and POST).

Implemented operations: `buffer`, `simplify`, `project`, `intersect`, `union`, `clip`, `difference`, `areasAndLengths`, `lengths`, `distance`, `relation`, `densify`, `convexHull`, `generalize`, `labelPoints`, `cut`, `trimExtend`, `offset`, `autoComplete`, `reshape`, `findTransformations`, `toGeoCoordinateString`, `fromGeoCoordinateString`.

`areasAndLengths`, `lengths` and `distance` take `calculationType`. `calculationType=planar` selects the planar compatibility result: when `lengthUnit`/`areaUnit` is omitted, results stay in the request CRS's native units (raw degrees and square degrees on a geographic CRS such as EPSG:4326, or native linear units on a projected CRS). When an explicit `lengthUnit` or `areaUnit` is supplied on a geographic CRS, both axes are scaled using the mean Earth radius (6,371,000 m) without scaling longitude by cos(latitude) before converting to the requested unit. `calculationType=ground` selects the ground result for the same input: length and area are measured on the WGS 84 spheroid, so a longitude span at high latitude is a ground distance. `calculationType=geodesic` is the vertex-geodesic measure. `calculationType=preserveShape` measures the shape sampled in the request CRS: edges are densified in that CRS, the samples are transformed to geographic, and the spheroidal length and area path measures them.

> Open `https://server.example.com/rest/services/Utilities/Geometry/GeometryServer/buffer?geometries=-122.4,37.8&inSR=4326&distances=100&unit=9001&f=json` in a browser.

See [GeoServices parity — Geometry Service](../compatibility/geoservices-parity.md#geometry-service).

## GPServer (geoprocessing)

| Method | Path | Purpose |
| --- | --- | --- |
| GET, POST | `/rest/services/{serviceId}/GPServer`, `.../GPServer/{taskName}` | Service and task metadata. |
| GET, POST | `.../GPServer/{taskName}/execute` | Synchronous execution. |
| GET, POST | `.../GPServer/{taskName}/submitJob` | Asynchronous job submission. |
| GET | `.../GPServer/{taskName}/jobs/{jobId}`, `.../jobs/{jobId}/results/{paramName}` | Job status and results. |
| GET, POST | `.../GPServer/{taskName}/jobs/{jobId}/cancel` | Job cancellation. |
| GET, POST | `/rest/services/Utilities/PrintingTools/GPServer/Export Web Map Task/execute`, `/submitJob`, `/jobs/{jobId}`, `/jobs/{jobId}/results/Output_File` | Print service (Export Web Map Task). |
| GET | `/rest/services/Utilities/PrintingTools/GPServer/Get Layout Templates Info Task/execute` | Layout templates. |

A print draws each operational layer with its saved presentation, as MapServer export does, and draws a map service's layers in MapServer export order. It applies `visibleLayers`, `layerDefinition.definitionExpression` and the per-sublayer `layers[].layerDefinition.definitionExpression`; an expression naming a field the caller may not see is rejected. `baseMap` and `layerDefinition.drawingInfo` overrides are not applied and are reported as warnings.

## GeocodeServer

Base: `/rest/services/{locatorName}/GeocodeServer` and the default `/rest/services/GeocodeServer` (GET and POST).

Operations: `findAddressCandidates`, `reverseGeocode`, `suggest`, `geocodeAddresses`.

## NAServer (network analysis)

Route and ServiceArea solves are available over GET and POST; ClosestFacility, ODCostMatrix, and LocationAllocation solves are POST-only. All five live under `/rest/services/{serviceId}/NAServer` and read query-string or form parameters; see the parity matrix for per-solver limitations. Route and closest-facility `Total_Length` and OD cost matrix `Total_Distance` are in kilometres, the unit of the advertised `Kilometers` distance attribute. Directions lengths follow `directionsLengthUnits` (`esriNAUMeters`, `esriNAUKilometers`, `esriNAUFeet`, `esriNAUYards`, `esriNAUMiles` or `esriNAUNauticalMiles`; default kilometres, as the layer metadata advertises).

The synchronous `FindRoutes` subset is available at both `GPServer/FindRoutes/execute` and `NAServer/FindRoutes/execute` over GET and POST, with task metadata at the corresponding `FindRoutes` URL. It visits stops in input order and reports travel time in minutes. `Measurement_Units` supports only `Minutes`; `Reorder_Stops_to_Find_Optimal_Routes` supports only `false`. Other units, reordering, unknown options and conflicting aliases return errors before solving. An omitted `Travel_Mode` uses the provider default; supplied modes and barriers must be supported by that provider. This subset does not establish compatibility with every native routing client (tracked in #5192).

## SceneServer (I3S)

`GET /scenes/{sceneId}/SceneServer` and `.../SceneServer/layers/{layerId}` serve GeoServices REST I3S scene layers only when experimental capability `serve.i3s-scene` is enabled. The default is 404; an enabled route without the Enterprise entitlement returns 402. See [3D Tiles and scenes](3d-tiles-and-scenes.md).

## Conformance

GeoServices REST parity is tracked per surface in [GeoServices parity](../compatibility/geoservices-parity.md); OGC conformance status lives in the [API standards summary](../compatibility/ogc-conformance.md) backed by [cite-status.md](../../cite-status.md).

## Guides that use this

- [Migrate from GeoServices REST server](../../guides/migrate/from-geoservices-rest.md)
- [Connect a desktop client](../../guides/connect/geoservices-desktop-clients.md)
- [Query features](../../guides/query-analyze/query-features.md)
- [Edit features](../../guides/edit/edit-features.md)
- [Run geoprocessing](../../guides/query-analyze/run-geoprocessing.md)
- [Work with time](../../guides/query-analyze/work-with-time.md)
- [Client compatibility](../compatibility/clients.md)

Esri, ArcGIS, and the Esri product names used here are trademarks, registered trademarks, or service
marks of Esri in the United States and other countries. They identify the products Honua is compatible
with; Honua is not affiliated with, sponsored by, or endorsed by Esri.
