---
type: reference
title: "Supported clients and known limitations"
description: "This page lists the clients Honua Server is tested against, the protocol each one uses, and the honest list of current gaps."
---
# Supported clients and known limitations

This page lists the clients Honua Server is tested against, the protocol each one
uses, and the honest list of current gaps. Tested versions come from the test evidence the project keeps with the
server; rows without checked-in evidence are marked accordingly rather than claimed. These are compatibility
tests, not certifications: Honua makes no certification claim for any client.

## Client × protocol matrix

| Client | Protocols | Tested version | Evidence and guides |
|---|---|---|---|
| ArcGIS Pro | GeoServices REST FeatureServer, MapServer | 3.4.0 (2026-04-02 evidence) | [Connect a desktop client](../../guides/connect/geoservices-desktop-clients.md) |
| QGIS | OGC API Features, WFS 2.0, WMS, WMTS | 3.40.0 (manual smoke) + nightly automated PyQGIS runs | [Connect QGIS](../../guides/connect/qgis.md) |
| MapLibre GL JS | Vector tiles (MVT), TileJSON, auto-generated styles | 4.7.1 baseline; retested automatically at the installed version | [Publish tiles](../../guides/publish/publish-tiles.md) |
| Esri Leaflet | FeatureServer, MapServer | 3.0.19 (lockfile-resolved, automated Playwright suite) | Automated browser suite |
| CesiumJS | WMS, WMTS, OGC API Tiles, OGC API Maps (imagery providers), hosted 3D Tiles | Automated Playwright suite; version not pinned in the evidence matrix | [Publish 3D scenes](../../guides/publish/publish-3d-scenes.md) |
| Power BI Desktop | OData v4 | 2.142.1053.0 (2026-04-02 evidence) | [Connect Excel and Power BI](../../guides/connect/excel-power-bi.md) |
| Excel | OData v4 | 2402 (Build 17328.20174) (2026-04-02 evidence) | [Connect Excel and Power BI](../../guides/connect/excel-power-bi.md) |
| Tableau | OData v4 | Not verified — no checked-in test evidence; the OData v4 surface Tableau consumes is the same one tested with Power BI/Excel | [OData v4 coverage](../protocols/odata.md) |
| GeoPandas / Python | OGC API Features, FeatureServer (incl. GeoParquet/GeoArrow query export), STAC | Automated pytest suite (server-side validation); client version not pinned | [Integration patterns](../integration-patterns.md) |
| GDAL/OGR (`ogrinfo`/`ogr2ogr`) | OGC API Features, WFS 2.0 | GDAL 3.4+ | [Migrating from GeoServer](../../guides/migrate/from-geoserver.md) |
| gRPC SDKs | `Geospatial.V1` gRPC surface | Generated from the stable proto contract; no per-client version matrix | [gRPC reference](../protocols/grpc.md) |
| AI agents / MCP | MCP over admin + query surfaces | — | [Connect AI agents](../../guides/connect/ai-agents-mcp.md) |

Desktop GeoServices REST client, QGIS (manual lane), Power BI, and Excel evidence is the 2026-04-02
test snapshot; the PyQGIS, MapLibre, Esri Leaflet, and Cesium lanes are
retested automatically in CI and nightly runs.

## Policies on resources sharing managed storage

Reads through explicit or resource-primary bindings apply the selected resource's
row and field policies, including FeatureServer and OData publications backed by
the managed shared feature table.

Bindings to the primary managed `features` relation must declare its `layer_id`
partition selector and a storage-layer value. Reads reject missing or incompatible
partition mappings before querying feature rows. Custom or external same-named
tables retain their declared source mapping.

OData writes through an explicit binding require the bound reader to verify the
managed writer's connection, physical table, column mapping and layer partition.
Custom tables on the default connection remain readable but reject OData writes
before mutation pre-reads. Connection-bound writes remain unsupported.

A numeric-only primary-provider operation cannot select a resource policy when
several resources bind the same actual storage layer identifier. Such operations
fail closed when any applicable permanent filter, row policy or field mask
exists. The numeric lookup conservatively considers metadata bindings sharing
that identifier across connections; it does not guess which physical data source
the caller intended. Policy-free duplicate bindings retain their previous
compatibility.

This restriction includes managed writes and mutation pre-reads/state-token
reads until a resource-bound writer contract is available. Publishing the same
canonical resource through multiple publications avoids a conflicting resource
identity at that boundary. Distinct public layer indexes do not resolve an
ambiguous actual storage layer identifier.

## Protected feature fields

Updates reject changes or removals of fields declared non-editable and the
resource's bound GlobalID, including null-valued merge-patch removals. Initial
create values follow each protocol's create contract.

Attribute replacement preserves omitted protected fields from the stored row,
including fields hidden by read policies. Other omitted attributes retain their
replacement deletion semantics. The same protection applies to DEFAULT and
named branch versions. An OGC Features merge patch with a null properties object
clears editable attributes while retaining protected fields.

Published form packages use the target layer's current field policy on each
submission. Marking a target field read-only or hidden prevents later form
submissions from writing it, including explicit null values.

## Row security on edits

Row policies apply to both the existing row and the resulting row. A caller cannot
update a hidden feature into a visible partition or delete a hidden feature by
its identifier. Create operations must produce a visible row. Checks use the
same transaction as the mutation, including named branch versions and published
form submissions.

## Public URL and host validation

Set `Public:BaseUrl` (or its `Public__BaseUrl` environment form) or
`PUBLIC_BASE_URL` to the public HTTP(S) origin used by desktop clients. A blank
`Public:BaseUrl` falls back to `PUBLIC_BASE_URL`; a nonblank primary setting takes
precedence. Request host validation, strict startup validation
(`HostValidation:RequireExplicitHosts=true`) and generated links use the same URL resolution.
An explicit host allowlist still takes precedence over the public URL, and
unrelated request hosts remain rejected when host validation is enabled.

## Publication tenant scope for imagery

WMS and WMTS discovery and layer selection exclude publications owned by another
tenant, even when the underlying resource is public. ImageServer numeric, default
and publication-specific routes apply the same publication scope before selecting
a source. A hidden primary publication does not shadow a visible alias. If a
previously selected publication is no longer visible, raster and tile requests
return not found without rebinding the request to another publication.

## Managed API keys and Portal token exchange

Managed API-key expiry rejects the credential while retaining its registry
metadata for administrative list, effective-permissions and revoke operations.
An expired or revoked record does not authorize a desktop request. Internal
approval replay credentials are removed at their expiry. See the [managed-key lifecycle guide](../../guides/secure/authentication.md).

The default local admin bridge for `/sharing/rest/generateToken` accepts bootstrap
admin credentials and managed keys with full administrative authority. Scoped
service/layer keys, narrow admin or operations keys, and approved-operation replay
keys receive a GeoServices REST `400` issuance error rather than an elevated admin token.
The restriction applies with both `admin` and other supplied usernames. Direct
API-key authorization retains the key's existing grants; configured OIDC token
issuance uses its existing identity projection.

Scoped Portal-token authentication is therefore not available to desktop clients. See
[authentication setup and token revocation during upgrades](../../guides/secure/authentication.md#4-issue-geoservices-rest-compatible-tokens).

## Read-policy metadata availability

Service-scoped row-level security and field masks require metadata identifying the
resource's publishing services. If resolving that metadata fails, the operation
fails instead of returning a result constrained only by wildcard-service policies.
Retry after metadata availability is restored. A successfully resolved resource
without publications continues to use wildcard policies. Request cancellation
remains cancellation.

## OIDC audience identity

OIDC audience values must match the configured client ID or additional audience
exactly, including letter case. Tokens for a case-distinct audience are rejected
by bearer authentication, Portal token exchange, and provider-specific validation.
Issuer-to-audience bindings also retain exact issuer identity. Deployments that
previously relied on case-insensitive audience matching must align their issuer's
token audience with the configured value before upgrading.

## Realtime credentials and reconnects

Protected FeatureServer and SensorThings SSE/WebSocket subscriptions end when
their admitted credential expires, which is checked every second. On a server with
a database, every node consumes the realtime `security` and `catalog` events: a
permission, sharing, principal or credential change made on any node refreshes the
affected subscriptions on every node, and a revoked credential ends its streams
immediately. Each node also re-evaluates every subscription as a backstop at
`Realtime:SecurityBackstopInterval` (default and maximum 30 seconds); rotating the
administrator password reaches open streams through this backstop. Without a
database, subscriptions revalidate their credential every second instead. Each
check runs in a fresh authentication scope. Expiry, revocation, changed
identity/tenant/role claims, or validation failure ends the subscription. SSE sends `event: status` with
`{"status":"error","code":"authorization-ended"}` and closes; WebSocket closes
with code `1008` and reason `authorization-ended`. Clients must obtain a valid
replacement credential before reconnecting. OData polling authenticates each
request and rejects expired or revoked portal credentials with HTTP 401.

The five-second qualification bound requires zero issuer expiry leeway. Portal
tokens have no expiry leeway; OIDC deployments qualifying this bound must set
`TokenValidation.ClockSkew` to zero (the default is five minutes). Revocation is
observable through the configured authenticator's policy and backing store.

Feature-stream clients retain their last delivered cursor and reconnect with the
same authorized tenant scope; access policies are evaluated again before replay.
Changing credentials does not grant access to another tenant's resources.
SensorThings subscriptions require an explicit tenant claim for non-admin users
and replay committed observation batches within retained history. SSE batches use
`event: observations` and an `id` such as `observations:42`; WebSocket batches
include the same value in `cursor`. Reconnect with `Last-Event-ID` or the `cursor`
query parameter and the same tenant, schema, and optional `datastreamId` filter.
Without a cursor, subscriptions start live. Invalid cursors or conflicting header
and query cursors return HTTP 400. A `reset` frame ends a subscription when replay
is unavailable; refresh observations through OData before subscribing again.
A SensorThings subscription refused by an admission cap never opens a stream:
HTTP 429 means the caller's own credential or tenant already holds its share of
concurrent subscriptions (close one or wait), and HTTP 503 means the node is at
capacity. Both carry `Retry-After`; clients must honour it rather than reconnect
in a tight loop.

## Known limitations

Current gaps, stated as fact. Protocol-level GeoServices REST parity detail lives in
[GeoServices REST parity](geoservices-parity.md); OGC pass rates live in
[OGC conformance](ogc-conformance.md).

- **FeatureServer replication is MVP-scoped.** `createReplica`, `extractChanges`,
  `synchronizeReplica`, and `unRegisterReplica` are implemented, but the first sync
  reports the full add set and later syncs do not provide DB-level incremental
  change tracking. Suitable for short-lived sync and client validation, not a full
  ArcGIS offline-geodatabase replacement.
- **GeoServices 64-bit fields require client support.** Ordinary BigInteger
  fields use the GeoServices REST `esriFieldTypeBigInteger` type in layer metadata and JSON queries,
  and field enum 13 in PBF; object identifiers retain `esriFieldTypeOID`.
  Stock QGIS 3.40.15's ArcGIS REST provider does not recognize BigInteger fields.
  Native table/export testing retained a missing-column failure; correcting
  Honua's former invalid `esriFieldTypeInteger64` token does not establish a
  QGIS type-preservation pass. See [the server defect](https://github.com/honua-io/honua-server/issues/4551)
  and [the version-specific QGIS converter](https://github.com/qgis/QGIS/blob/final-3_40_15/src/core/providers/arcgis/qgsarcgisrestutils.cpp#L59).
- **WMS 1.1.1 passes its CITE profile.** It is served (with `SRS`, `X`/`Y`, and
  lon/lat EPSG:4326 BBOX order); both WMS 1.1.1 and WMS 1.3 have current
  all-pass CITE evidence.
- **WMTS serves the built-in WebMercatorQuad and WorldCRS84Quad tile matrix sets**,
  plus operator-configured custom sets, on the GeoServices `MapServer/WMTS` alias
  and the `/ogc` classic surface.
- **SensorThings discovery and navigation cover the five exposed entity sets.**
  Both `/sta/v1.1` and `/sta/v1.1/` list Things, Sensors, ObservedProperties,
  Datastreams and Observations. Follow links in either direction between a
  Datastream and its Thing/Sensor/ObservedProperty, and between an Observation
  and its Datastream. Related Datastream collections apply query options within
  the relationship, including counts and continuation links.
- **SensorThings query options are honoured or refused, never ignored.** `$filter`,
  `$orderby`, `$select`, `$top`, `$skip` and `$count` work on every entity set, and
  `$expand` works on Datastreams for `Thing`, `Sensor`, `ObservedProperty` and
  `Observations` (including nested `$top`/`$skip`/`$filter`/`$orderby`). Anything
  outside that surface fails the request rather than returning unfiltered data:
  expanding `Datastreams` from a Thing/Sensor/ObservedProperty, or `Datastream`/
  `FeatureOfInterest` from an Observation, returns HTTP 501. Follow the entity's
  `@iot.navigationLink` for supported relationships instead. FeaturesOfInterest
  and Locations are not exposed; observations omit FeatureOfInterest links even
  when a stored row carries an opaque FeatureOfInterest identifier. Explicit
  `$select=FeatureOfInterest` and `$expand=FeatureOfInterest` return HTTP 501. A `$filter` naming an unknown property, or carrying
  a literal of the wrong type for its property, returns HTTP 400. Collection-only
  options (`$filter`, `$orderby`, `$top`, `$skip`, `$count`) on single-entity routes,
  including singleton navigation, return HTTP 400 because they cannot apply.
- **OGC API Processes negotiates sync and async execution.** Omission runs a process
  synchronously when it advertises `sync-execute`; `Prefer: respond-async` requests a
  durable job. Document-mode JSON is the default, while synchronous single-output
  values may request raw mode. All execution modes currently submit through the durable
  job pipeline, so the durable job store in the system database is required for synchronous, asynchronous,
  and job routes.
- **OGC API Maps claims the styled-map conformance class**, while temporal
  raster mosaics use newest-batch semantics — layers with mixed-date scenes can show
  coverage gaps under a `datetime` filter until per-pixel temporal mosaicking lands.
- **WCS serves a bounded raster subset through KVP requests.** Versions 2.0.1
  and 1.0.0 share the service routes. The 2.0.1 adapter supports band selection,
  scaling, interpolation and temporal filtering, with a bounded registered-Zarr
  slice path. XML POST and NetCDF output are not supported. See the
  [WCS reference](../protocols/wms-wfs-wcs-wmts.md#wcs-versions) for parameters
  and the limits of each version.
- **ImageServer metadata retains native mosaic resolution.** `pixelSizeX` and
  `pixelSizeY` advertise the finest finite positive source geotransform scale
  on each axis. Aggregate extent rounding or offsets between source rasters
  do not change these values. If an axis has no usable geotransform scale,
  metadata retains the aggregate-extent/primary-dimension fallback. This
  contract is covered by HTTP regressions and is not a native QGIS or desktop
  GeoServices REST client raster compatibility test.
- **OGC API Coverages is Preview in 2026.1.** Single-raster collections serve
  GeoTIFF/PNG with bbox/CRS, band selection, spatial `subset` and bounded scaling.
  Zarr collections default to CoverageJSON and support bounded GeoTIFF slices;
  `datetime` requires a supported time axis and is rejected for single rasters.
  NetCDF and tiled coverage delivery are not implemented. See the
  [coverage reference](../protocols/ogc-apis.md#ogc-api-coverages) for format-specific
  subset semantics and limits. Collection discovery emits each accessible
  storage-layer identifier once even when feature and raster resources share
  that storage binding. Access filtering precedes deduplication, with a primary
  publication preferred among accessible aliases. Numeric collection detail URLs
  use the same storage identity and accessible-publication selection as discovery,
  including when publication IDs differ from the storage-layer ID. Other protocols
  retain their existing publication-identifier routing.
- **OData v4 delta tracking uses durable authorized query snapshots.** Clients
  apply key-preserving `@removed` entries for deletes and filter exits. Legacy
  timestamp tokens require a new baseline after typed 410 recovery. Tracking
  requires PostgreSQL snapshot storage, expires after 24 hours, and has bounded
  query shapes and capacity; see [OData change tracking](../protocols/odata.md#change-tracking).
- **GeoServices GPServer synchronous `execute` is limited to deterministic
  single-geometry tasks** (the `geometry.*` family and `conversion.geometry-format`,
  run inline over the canonical job runtime); heavyweight/layer-scoped tasks stay
  async-only and reject `execute` with a 400 pointing at `submitJob`. GP
  environment controls (`env:*`) are rejected on `submitJob` (sync `execute`
  honors `env:outSR`); heavyweight `surface.*` / `raster.*` processes are
  catalog/validation-only pending executor wiring.
- **I3S scene layers are a bounded Enterprise adapter, not a tested-client claim.**
  Service/layer descriptors, node pages, statistics, geometry buffers, and
  attribute buffers are served under the canonical `SceneServer` routes and
  `/scenes` aliases. The entitlement gate returns `402`. Broader I3S
  geometry/client testing remains 2027.1 work. CesiumJS-oriented 3D
  Tiles hosting and generation are also served; generation uses tiled LOD for
  larger inputs and the server-side feature limit, rather than the obsolete
  single-tile/50,000-feature description.
- **Terrain/elevation v1 limits**: one numeric elevation band and one usable CRS
  per dataset; no quantized mesh or hydrology; point and profile queries
  (`GET /elevation/{datasetId}/value`, `profile`) and Pro surface-analysis
  endpoints (`POST /elevation/{datasetId}/{line-of-sight,viewshed,sun-shadow,slice}`)
  operate on band 1 with no vertical datum transformation — see
  [Terrain and elevation](../protocols/terrain-and-elevation.md).
- **STAC API has no transaction extensions**; `bbox`/`intersects` remain CRS84.
- **OpenUSD/Omniverse export is a preview manifest only** (Pro-gated): no USD
  geometry conversion, USDZ packaging, or Nucleus publishing.

Esri, ArcGIS, and the Esri product names used here are trademarks, registered trademarks, or service
marks of Esri in the United States and other countries. They identify the products Honua is compatible
with; Honua is not affiliated with, sponsored by, or endorsed by Esri.
