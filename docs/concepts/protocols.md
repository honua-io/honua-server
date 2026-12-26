---
type: concept
title: "Protocols"
description: "Honua serves every published layer through multiple protocols at once — the same PostGIS table can be queried from a desktop GIS client, QGIS, Excel, a MapLibre web map, and an AI agent without ETL or duplication."
resource: "honua://capability/serve.sensorthings"
resources:
  - "honua://capability/serve.wps"
---
# Protocols

Honua serves every published layer through multiple protocols at once — the same PostGIS table can be queried from a desktop GIS client, QGIS, Excel, a MapLibre web map, and an AI agent without ETL or duplication. This page is the canonical protocol matrix. For per-operation support detail use the [client compatibility contract](../reference/compatibility/clients.md), [GeoServices parity](../reference/compatibility/geoservices-parity.md), and [OGC conformance evidence](../reference/compatibility/ogc-conformance.md).

## Protocol matrix

| Protocol | Base endpoint pattern | Typical clients | Use this when… |
|---|---|---|---|
| GeoServices FeatureServer | `/rest/services/{serviceId}/FeatureServer` | Desktop GIS clients, GIS client SDKs | GeoServices REST clients need feature query, editing, attachments, replicas |
| GeoServices MapServer | `/rest/services/{serviceId}/MapServer` | Desktop GIS clients, GeoServices REST map clients | GeoServices REST clients need rendered map images, identify, legends |
| GeoServices ImageServer | `/rest/services/{serviceId}/ImageServer` | GeoServices REST raster workflows | GeoServices REST clients need raster export, identify, tiles, statistics |
| GeoServices Geometry Service | `/rest/services/Utilities/Geometry/GeometryServer` | Served; no independent client proven yet | Clients need server-side buffer, project, intersect, etc. |
| GeoServices GPServer **(Preview)** | `/rest/services/{serviceId}/GPServer` | Served; no independent client proven yet | GeoServices REST clients run async geoprocessing jobs |
| GeoServices GeocodeServer | `/rest/services/{locatorName}/GeocodeServer` | Served; no independent client proven yet | GeoServices REST clients call `findAddressCandidates`-style geocoding against registered locators |
| GeoServices VectorTileServer | `/rest/services/{serviceId}/VectorTileServer` | GeoServices REST vector-tile clients, GeoServices REST SDKs | GeoServices REST clients render vector tiles (`/tile/{z}/{y}/{x}.pbf`) |
| GeoServices NAServer **(Pro)** | `/rest/services/{serviceId}/NAServer` | Served; no independent client proven yet | GeoServices REST clients solve routes, service areas, closest facility, OD cost matrices |
| GeoServices VersionManagementServer **(Pro, experimental opt-in)** | `/rest/services/{serviceId}/VersionManagementServer` | Served; no independent client proven yet | Named gdb versions with isolated edits and reconcile/post; enable `Capabilities:Experimental:versioning.branch:Enabled=true` |
| Portal token issuance | `/sharing/rest/generateToken` | Desktop GIS clients, GIS client SDKs | GeoServices REST clients authenticate with username/password tokens |
| OGC API Features | `/ogc/features` | QGIS, GDAL, any OGC client | Standards-based feature access and CRUD with CQL2 filtering |
| OGC API Maps | `/ogc/maps` | OGC map clients | Standards-based server-rendered map images |
| OGC API Tiles | `/ogc/tiles` | MapLibre, OGC tile clients; QGIS as an XYZ layer from `/ogc/tiles/collections/{collectionId}/tiles/WebMercatorQuad/{z}/{y}/{x}?f=mvt` (vector) or `?f=png` (raster) | Standards-based vector/raster tile access with tile matrix sets; QGIS does not read the OGC Tiles landing document, so add the per-collection template |
| OGC API Coverages **(Preview)** | `/ogc/coverages` | Science/raster tooling | REST/JSON raster coverage discovery and GeoTIFF export |
| OGC API Processes **(Preview)** | `/ogc/processes` | OGC processing clients | Standards-based async geoprocessing |
| OGC API Records | `/ogc/records` | Catalog/metadata search clients | Standards-based catalog discovery and record search |
| OGC API Environmental Data Retrieval (EDR) **(Preview; experimental opt-in)** | `/edr` | Environmental/scientific tooling | Query environmental data resources by position or cube. Disabled by default (returns HTTP 404 `honua:capability-experimental-disabled`); enable `Capabilities:Experimental:serve.ogc-api-edr:Enabled=true`. Preview: CRS, temporal-selection, output-format and coordinate-query corrections target 2027.1 |
| OGC API Styles | `/ogc/styles` | Style-aware map clients | Discover and fetch published layer styles and metadata |
| OGC SensorThings v1.1 | `/sta/v1.1` | IoT/observation clients | Service discovery and linked REST access to Things, Datastreams, Sensors, ObservedProperties, and Observations; FeaturesOfInterest and Locations are not exposed |
| WMS 1.3 / 1.1.1 | `/rest/services/{serviceId}/MapServer/WMS` or `/ogc/services/{serviceId}/wms` | QGIS, legacy OGC clients | Clients expect classic GetMap/GetFeatureInfo |
| WFS 2.0 / 1.1.0 / 1.0.0 | `/wfs` | QGIS, GDAL/OGR, legacy stacks | Clients expect classic GetFeature with GML output |
| WCS 2.0.1 / 1.0.0 | `/rest/services/{serviceId}/ImageServer/WCS`, `/ogc/services/{serviceId}/wcs`, or `/ogc/wcs/{serviceId}` for desktop GIS clients | Science/elevation tooling | Clients need raw subsetted coverage values |
| WMTS 1.0 **(Preview)** | `/rest/services/{serviceId}/MapServer/WMTS` or `/ogc/services/{serviceId}/wmts` | QGIS, legacy tile clients | Clients expect classic GetTile |
| WPS 2.0 **(Preview)** | `/wps` | Classic OGC processing clients | Clients expect classic WPS Execute/GetStatus/GetResult over the same job runtime |
| OData v4 | `/odata` | Excel, Power BI, Tableau | BI tools consume spatial tables as entity sets |
| STAC | `/stac` | STAC browsers, catalog tooling | Catalog discovery and item search with extension metadata |
| Vector tiles (MVT) + TileJSON | `/tiles/{layerId}/{z}/{x}/{y}.mvt`, `/tiles/{layerId}/tile.json` | MapLibre, OpenLayers, Leaflet | Web maps render features client-side |
| Terrain-RGB, quantized-mesh + elevation | `/terrain/{datasetId}/…`, `/elevation/{datasetId}/…` | MapLibre `raster-dem`, CesiumJS, field apps | Web terrain rendering or numeric elevation lookups |
| 3D Tiles scenes **(experimental opt-in)** | `/scenes/{sceneId}/tileset.json` | CesiumJS, 3D Tiles clients | Serving hosted or generated OGC 3D Tiles tilesets; enable `Capabilities:Experimental:serve.3d-tiles-scene:Enabled=true` ([all scene switches](../reference/protocols/3d-tiles-and-scenes.md#enable-the-3d-surfaces)) |
| OGC API - 3D GeoVolumes **(experimental opt-in, candidate draft)** | `/ogc/geovolumes` | OGC API clients looking for 3D content | Discovering published 3D scenes by three-dimensional extent; enable `Capabilities:Experimental:serve.3d-geovolumes:Enabled=true` ([details](../reference/protocols/3d-tiles-and-scenes.md#ogc-api---3d-geovolumes)) |
| gRPC (`geospatial.v1`) | port `8081` (h2c), gRPC-Web on `8080` | Honua SDKs, mobile, services | High-throughput programmatic access from SDK clients |
| MCP | `/mcp` | AI agents | Agents validate, plan, and run geoprocessing via JSON-RPC |
| PMTiles | `/api/v1/tiles/pmtiles/{artifactId}` | MapLibre, serverless tile hosting | Single-file tile archives served with HTTP range requests |
| Zarr datacube tiles | `/api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}` | MapLibre, web tile clients | Read-only PNG slice rendering from registered Zarr coverage stores (`/api/v1/admin/zarr-stores`) |
| Raster colormaps | `/api/v1/raster/colormaps`, `/api/v1/raster/colormaps/{colormapId}` | Map builders, web tile clients | Public list of the colormap ids that raster tile [render parameters](../reference/protocols/cloud-native-formats.md#render-parameters) accept, and the 256 colours of each |
| Cloud rasters (COG) | registered via admin API, served via ImageServer / WCS / OGC Coverages | Raster pipelines | Cloud-optimized GeoTIFFs in S3/Azure served without copying |

Protocols are enabled per service; a layer is reachable through every protocol its service lists. Read-only providers expose the same surfaces minus write operations. Raster layers are read-only: feature edits, attachments and version management apply to feature layers. See [Data model](data-model.md).

Surfaces marked **(Pro)** / **(Enterprise)** require a signed license; everything unmarked is Community. The machine-readable capability vocabulary behind this matrix is [`docs/gis/data/capability-keys.v1.json`](../gis/data/capability-keys.v1.json) (generated from `CapabilityKeyCatalog.cs`) — keep the matrix in sync with it, and query `/api/v1/capabilities/manifest` for what a running deployment supports.

## Cloud-native formats

Beyond the protocol endpoints, Honua works directly with the cloud-native geospatial format family — see the [cloud-native formats reference](../reference/protocols/cloud-native-formats.md) for endpoints and current status per format:

- **COG (Cloud-Optimized GeoTIFF)** — file import, plus in-place registration of rasters living in S3/Azure; served through ImageServer, WCS 2.0.1, and OGC API Coverages.
- **PMTiles** — tile archives produced by tile-operations jobs and served with HTTP range requests for serverless/CDN hosting.
- **GeoParquet / GeoArrow / FlatGeobuf** — import formats and FeatureServer query output formats (`f=parquet|arrow|fgb`) for analytics and notebook workflows.
- **Zarr** — store registration and catalog metadata (`/api/v1/admin/zarr-stores`) and read-only PNG slice tile serving at `/api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}` (does not advertise an OGC conformance class).
- **Cloud-optimized HDF5 / NetCDF4** — multidimensional coverage registration and catalog metadata (`/api/v1/admin/multidim-coverages`); the reader is build-optional and protocol serving is not yet exposed.
- **STAC** — the catalog surface (`/stac`) for discovering these assets.

## Where each protocol is documented

Each protocol has at most one reference page, and where it exists that page is its canonical
home. This page stays the matrix: what exists, where it lives, and which one to
reach for. Per-operation detail, request and response shapes, version
differences and limits live in the reference.

| Protocol family | Canonical reference |
|---|---|
| GeoServices REST — FeatureServer, MapServer, ImageServer, Geometry Service, GPServer, GeocodeServer, VectorTileServer, NAServer, VersionManagementServer, portal tokens | [GeoServices REST](../reference/protocols/geoservices-rest.md) |
| OGC API — Features, Maps, Tiles, Coverages, Processes, Records, Styles, EDR | [OGC APIs](../reference/protocols/ogc-apis.md) |
| Classic OGC — WMS, WFS, WCS, WMTS | [WMS, WFS, WCS & WMTS](../reference/protocols/wms-wfs-wcs-wmts.md) |
| Classic OGC — WPS 2.0 | Not yet documented separately; WPS is an adapter over the same job runtime as GPServer and OGC API Processes |
| OData v4 | [OData](../reference/protocols/odata.md) |
| STAC | [STAC](../reference/protocols/stac.md) |
| Vector tiles (MVT) + TileJSON, PMTiles | [Vector tiles](../reference/protocols/vector-tiles.md) |
| Terrain-RGB + elevation | [Terrain & elevation](../reference/protocols/terrain-and-elevation.md) |
| 3D Tiles scenes | [3D Tiles & scenes](../reference/protocols/3d-tiles-and-scenes.md) |
| gRPC (`geospatial.v1`) | [gRPC](../reference/protocols/grpc.md) |
| MCP | [AI agents and MCP](../guides/connect/ai-agents-mcp.md) |

Three surfaces are worth calling out because they are one runtime behind several
front doors, which is not obvious from the matrix:

- **GPServer, OGC API Processes, WPS and MCP are not four geoprocessing
  implementations.** They are four adapters over the same canonical process
  runtime — the same job lifecycle, the same cancellation, the same results. A
  geoprocessing bug is almost never in the protocol.
- **Authentication is shared.** Portal token issuance at
  `/sharing/rest/generateToken` mints tokens the other GeoServices surfaces
  accept; see [Authentication](../guides/secure/authentication.md).
- **Conformance evidence is separate from the contract.** For what a client can
  actually do today, use the [client compatibility
  contract](../reference/compatibility/clients.md), [GeoServices
  parity](../reference/compatibility/geoservices-parity.md) and [OGC conformance
  evidence](../reference/compatibility/ogc-conformance.md) rather than this
  matrix.

## Choosing a protocol

- **Existing GeoServices REST clients or workflows** — use the GeoServices REST surfaces; nothing changes on the client side.
- **Open-source GIS (QGIS, GDAL) and new integrations** — prefer OGC API Features/Tiles; fall back to WMS/WFS/WMTS only for clients that require them.
- **Web maps** — MVT + TileJSON with the auto-generated MapLibre style is the fastest path; add Terrain-RGB for 3D terrain.
- **BI and spreadsheets** — OData v4.
- **Programmatic/high-volume access** — gRPC via an SDK; REST otherwise.
- **AI agents** — MCP.

Standards-defined paths are stable and not version-prefixed by Honua; backward compatibility is defined by the upstream specification. Honua-specific extensions are additive only. Deprecations follow the [versioning and support policy](../reference/versioning-and-support.md).
