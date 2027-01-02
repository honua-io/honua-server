---
type: reference
title: "GeoServices REST parity"
description: "Honua provides protocol-level compatibility at GeoServices REST paths for selected, operation-scoped workflows."
resource: "honua://capability/serve.geoservices-root"
resources:
  - "honua://capability/serve.geoservices-vectortileserver"
  - "honua://capability/routing.solve"
---
# GeoServices REST parity

Which GSR surfaces independent clients prove is generated in the [client compatibility matrix](client-matrix.md); this page records behaviour, not client proof.

For transformation selection and editing coverage, see [datum transformation parity](datum-transformation-parity.md)
and [editing parity conformance](editing-parity-conformance.md).

## Forbidden FeatureServer edits

Honua normally reports GeoServices operation errors in an HTTP 200 GeoServices REST JSON
envelope. The layer-level `addFeatures`, `updateFeatures`, `deleteFeatures` and
`applyEdits` routes, and the service-level `applyEdits` route, additionally return
HTTP 403 for an authorization refusal whose envelope code is 403. This lets
clients that inspect transport status, including the stock QGIS FeatureServer
editing provider, distinguish a denied save from a completed edit.

The same `error` envelope, permission checks and cache prevention remain in place;
no per-feature result is fabricated, and denial still precedes edit-body parsing.
Missing and invalid token challenges retain HTTP 200 with codes 499 and 498.
Read/query errors and other operation errors retain their existing behavior.
Endpoint regression coverage does not establish a native client certification
verdict; the original editing and scoped-key obligations require native replay.

## Attribute-only tables

Imported GeoServices REST tables publish as canonical Table resources. FeatureServer discovery
lists them in `tables`; their individual metadata identifies `type: Table` and
omits geometry type and spatial reference. They retain attribute query, count and
paging behavior without creating a geometry column or spatial index.

Data reconciliation uses the source's declared geometry capability: geometry and
extent checks are marked as not applicable for attribute-only sources, while row
count and attribute checks remain active. An absent geometry on a spatial source
still fails geometry validation. Importing a table alone does not establish its
cross-resource relationships; those bindings require separate migration evidence.

Honua provides protocol-level compatibility at GeoServices REST paths for
selected, operation-scoped workflows. Client support is bounded by this matrix;
it does not imply blanket compatibility with desktop GSR clients, the ArcGIS SDKs, Esri Leaflet,
or the ArcGIS API for Python. This page summarizes endpoint-level parity per service;
the machine-readable source is
[`docs/gis/data/geoservices-rest-parity.json`](../../gis/data/geoservices-rest-parity.json).

Which operations exist is derived from the server's own endpoint registry, so nothing is
listed here that Honua does not serve and nothing served is omitted. How completely each
operation is implemented is a human judgement, recorded alongside the machine-readable
matrix and checked against the registry on every build.

Status vocabulary:

- **Implemented** — the GeoServices REST operation exists at a compatible path and the documented behavior is supported.
- **Partial** — the operation exists, but only a subset of documented parameters or behavior is supported.
- **Preview** — the operation is available for evaluation but is not a GA contract in the current release. Preview is a lifecycle maturity, separate from the implementation-completeness status in the machine-readable matrix.
- **Stub** — the route exists and returns the spec-shaped response, but the backing data model is deferred; read-style stubs return empty/`false` results and mutation stubs return HTTP 400 rather than fabricating success.
- **Not implemented** — the operation is not exposed.

## Spatial query input budgets

FeatureServer and MapServer layer and service `query` routes, and ImageServer
`identify`, declare the `geometry` parameter as structured spatial input for both
GET and POST. Its
decoded UTF-8 size is bounded by `Limits:Geometry:MaxGeometrySize`, and coordinates
across all parts are bounded by `Limits:Geometry:MaxVerticesPerGeometry`.
The existing GeoServices geometry parser also validates shape and JSON depth;
positions must contain finite ordinates. These limits do not simplify geometry.

For POST, the same parameter validation applies to URL-encoded forms, multipart
forms and supported JSON media types, using the query handler's body conversion
rules. The body remains available to that handler after validation. Supported
true-curve filters retain their original definition in the request; validation
uses the existing densifier with an output-vertex budget shared across all parts.
Expansion stops at that budget rather than allocating an oversized result first.

Other text parameters and headers retain their existing limits and injection
validation. A parameter named `geometry` on an unrelated route does not receive
the spatial allowance. Clients should use the SDK's POST query transport for
large geometries because intermediary URL limits still apply to GET requests.
Oversized or invalid geometry returns the established validation error response
with the applicable budget or shape error. Admission alone does not establish
source-to-target result parity; migrated applications must reconcile their
spatial query results against their source services.

## Service summary

| Service | Parity | Implemented surface | Headline gaps |
| --- | --- | --- | --- |
| [FeatureServer](#featureserver) | Partial | Query (7 output formats), edits, attachments, related records, domains, replication with incremental change tracking, contingent values (service operation + layer `contingentValuesDefinition`), subtype-derived layer `types`/editing templates, 3D (Z/M) queries + `hasZ`/`hasM` layer advertisement, true-curve input densification (circular-arc/Bézier `curvePaths`/`curveRings` → linear), estimates, calculate, validateSQL, append, bins/date bins/top features, generateRenderer, spatial analytics extensions (Pro) | Standalone shared-template store and utility-network/asset data models (deferred — no canonical backing), lossless true-curve storage/re-emission (input densifies, output stays linear), automated contingent-value import |
| [MapServer](#mapserver--wms--wmts) | Partial | Export, identify, find, legend/queryLegends, query, mapLayer + allowlisted workspace (`dataLayer`) dynamicLayers, allowlisted `joinTable` dynamicLayers joins (left-outer/inner, application-side, surfaced through identify + dynamicLayer metadata), tiles with cloud-storage cache, storage-backed exportTiles (synchronous ZIP + GeoServices REST exploded-cache TPK; asynchronous GeoServices REST Compact Cache V2 / TPKX with a durable job lifecycle), generateKml, WMS 1.3/1.1.1, WMTS 1.0 (WebMercatorQuad + WorldCRS84Quad gridsets) | GeoServices REST compact/generated tile-cache *management* (seeding, expiry, quota) for the live tile cache, dynamicLayers `queryTable` (raw SQL) data sources, image/KML-image child resources |
| [ImageServer](#imageserver) | GA in 2026.1 (partial parity) | Service metadata, exportImage, identify (including registered-Zarr point-slice reads), tile with cloud-storage cache, catalog query/item and item image/info resources, find (orientation-ranked when sensor metadata present), measure (Basic + DEM-backed height), statistics/histograms, getSamples (including registered-Zarr slice sampling), queryBoundary, computePixelLocation, project (incl. RPC image-CS warp), storage-backed exportTiles (synchronous ZIP + GeoServices REST exploded-cache TPK; asynchronous GeoServices REST Compact Cache V2 / TPKX with a durable job lifecycle), dynamic computeCacheInfo, legend, colormap resource (renderer-driven), Colormap renderingRule (explicit stops, named ColorrampName, or inline algorithmic/multipart Colorramp), raster item thumbnail, DEM-backed calculateVolume, control-point computeTiePoints, computeClassStatistics, admin raster CRUD (delete/update via admin API), WMTS 1.0 GetCapabilities/GetTile/GetFeatureInfo, WCS 2.0.1 KVP including native-CRS PNG reads of registered Zarr slices | Source-native raster item metadata XML and KML image, shadow/photogrammetric height analytics, GeoServices REST compact/generated tile-cache *management*, multi-factor camera-model find scoring, transformed registered-Zarr slice output (TIFF/JPEG, reprojection, advanced interpolation, and multi-coordinate additional-axis trims), non-allowlisted (raw sensor/orientation) mosaic inputs, automatic seamline generation/editing; ImageServer WMTS is WebMercatorQuad only |
| [Geometry Service](#geometry-service) | Complete | Root metadata plus all 23 GeoServices REST geometry operations | None at operation level; parameter-level caveats only |
| GeocodeServer | Partial | REST/SOAP catalog discovery of the configured named locator, service metadata, findAddressCandidates, reverseGeocode (incl. provider-dependent `distance`/`featureTypes`), suggest, geocodeAddresses, `outFields` projection, `outSR` reprojection, `magicKey` suggest→candidate round-trip (self-issued signed token, all providers), `category` filtering (all providers, on provider-supplied address type) | `forStorage`/`matchOutOfRange` (re-deferred; no backing provider models them) |
| GPServer | Partial | PrintingTools; generic adapter over 98 seeded processes with catalog-backed task metadata, 37 additive GeoServices REST-conventional name aliases, async submitJob, synchronous `execute` for the deterministic single-geometry `geometry.*`/`conversion.geometry-format` family (inline over the canonical job runtime), job status/cancel, and durable named-result retrieval | Aliases retain canonical Honua parameters rather than adapting the same-named GeoServices REST tool's wire contract; heavyweight/layer-scoped tasks stay async-only (their `execute` returns a 400 pointing at submitJob); both routes honor `env:outSR`, `env:workspace`, and `env:overwriteOutput`, while processing-CRS overrides (`env:processSR` / `context.processSR`) and other unsupported `env:*` controls return 400 before execution or job submission — see [run geoprocessing](../../guides/query-analyze/run-geoprocessing.md) |
| [NAServer](#naserver) | Partial | GET/POST route and POST-only service-area, closest-facility, OD-cost-matrix (cost-only), and location-allocation (minimize-impedance / maximize-coverage) solves over the shared routing provider, incl. point/line/polygon barriers and dataset-backed `travelMode`; addressable network-dataset registry with admin editing of the dataset mapping/metadata | OD-matrix geometry output, additional location-allocation problem types, and edge/vertex/turn-restriction feature editing with topology rebuild are deferred; the built-in topology remains driving-only unless operators map additional verified cost columns |
| [VectorTileServer](#vectortileserver) | Partial | Service metadata with a real LOD table, MVT tiles over the canonical tile pipeline, tilemap availability document, Mapbox GL style resource composed from the layer's stored style | Tilemap availability is grid arithmetic and never consults the tile store; no sprite store (sprite resources are content-free placeholders); an authored symbol layer may use one bundled sans-serif glyph face for Basic Latin and Latin-1 only; the server does not generate or paint label classes and does not synthesize `labelingInfo`, while an author-supplied `drawingInfo` is returned unchanged; service metadata hardcodes `capabilities`/`type`/`exportTilesAllowed` and always reports `minLOD` 0 |
| [VersionManagementServer](#versionmanagementserver-branch-versioning) | Partial (**experimental — off by default**) | Version list/info with an access policy, create/alter/delete, durable read/edit sessions (`startReading`/`stopReading`/`startEditing`/`stopEditing` with `sessionId`) and `purgeLock`, `differences`, `restoreRows`, reconcile/post with conflict policy and async jobs, inspectConflicts three-way diffs, resolveConflicts, async job polling | `stopEditing` has no `saveEdits` semantics (edits land per request via `gdbVersion`); `create` ignores `parentVersion`; `restoreRows` rejects arbitrary non-base historical moments; Postgres-only — other providers return 501 on mutations and empty results for reads. **Every route 404s unless the `versioning.branch` experimental capability is enabled; not part of the first-release surface.** |
| [Catalog / REST Info](#catalog--rest-info) | Partial | Shared RBAC-filtered `/rest/services` (with `folders`) and SOAP `/services` discovery, SOAP 1.1/1.2 WSDL and REST handoffs, and live `/rest/info` (`currentVersion: 10.8`, `owningSystemUrl`, `soapUrl`, `secureSoapUrl`, and configuration-driven `authInfo`) | `/rest/info` reports `currentVersion: 10.8`, while service catalogs and service descriptors omit server version fields |
| [Portal Sharing](#portal-sharing) | Partial | `generateToken` opaque tokens consumable on `/rest/services/*`; `/sharing/rest/info` auth discovery; OAuth2 **named-user** flow at `/sharing/rest/oauth2/{authorize,callback,token}` — `authorization_code` + PKCE and rotating `refresh_token` (OIDC-delegated) — the opt-in `client_credentials` grant with optional IdP/OIDC federation, optional JWT access tokens + RFC 7662 `oauth2/introspect` (#1890, opt-in), RFC 7009 `oauth2/revoke`, and read/search/community projections over the Metadata v2 graph | Portal/community `self` and item documents are partly hardcoded (portal id/name, `role`, item `owner`); `search` honours a small `q` grammar and ignores `bbox`/`filter`/`categories`; eligible group sharing grants reads through the canonical tenant/key/resource-policy path. The Postgres profile persists groups and audiences across restarts and replicas; profiles without a durable sharing binding refuse group/item sharing mutations with protocol error code 501. `/content/items/{id}/data` returns the item document, not the data payload — see [authentication](../../guides/secure/authentication.md) |

## Catalog authorization and metadata handoffs

REST and SOAP catalog discovery and FeatureServer, MapServer and VectorTileServer
metadata use the canonical permission resolver for the Metadata operation. An
administrator grant applies consistently when opening a discovered service and
its FeatureServer or MapServer layer metadata; tenant visibility remains enforced
before permission grants. Matching read roles retain access, and wrong-role and
anonymous callers receive the existing denial documents without layer or task
metadata. GPServer service and task metadata retain their shared service gate.
These server integration checks do not establish a native desktop certification pass.

## FeatureServer

GeoServices REST spec: Feature Service.

### Operations

| Operation(s) | Status | Notes |
| --- | --- | --- |
| Service metadata; layer metadata | Implemented | Dynamic capabilities string; `editFieldsInfo`, `editingInfo`, `timeInfo`, `allowGeometryUpdates`, `supportsStatistics`, normalized `supportedQueryFormats` incl. binary formats. Subtype-bearing layers surface GeoServices REST-style editing `types` (one per subtype, each carrying per-field `domains` and an editing template whose `prototype` seeds the subtype code + field default values) and a layer-level `contingentValuesDefinition`, both projected from the canonical Metadata v2 graph and omitted byte-stably when unauthored. The layer-root `templates` array stays empty (in the GeoServices REST model, subtype-driven templates live inside `types[]`; no standalone template authoring exists on the canonical graph). |
| Query (service + layer), queryDomains, relationships, getEstimates (service + layer) | Implemented | Service-level query delegates to a target layer via `layerId`/`layers`. |
| applyEdits (service + layer), addFeatures, updateFeatures, deleteFeatures, append (service + layer), calculate, validateSQL | Implemented | Multi-layer batch edits; `rollbackOnFailure` defaults `true` everywhere, and a service-level applyEdits with it set rolls back every layer when any edit fails; deleteFeatures supports `objectIds`, `where`, and spatial filters, returns 400 for an unknown body parameter or a JSON parameter given more than once, and returns 409 when the rows matching a filter keep changing through five attempts. |
| queryRelatedRecords, queryAttachments | Implemented | Full filter facets (`attachmentTypes`, `keywords`, `size`, `definitionExpression`); `queryRelatedRecords` supports both `objectIds` and `globalIds` (when the source layer has a configured `globalIdField`; returns 400 when absent), while `queryAttachments` rejects `globalIds` with 400 (integer object IDs only). Attachment parent visibility resolves through the publication's storage binding, including queries without `definitionExpression`. Per-feature attachment reads and mutations use the same bound reader for parent existence and owner-policy checks; stale rows in the default snapshot cannot authorize access to a deleted bound parent. Canonical composite relationships retain `composite: true` in layer metadata and require reciprocal declarations. They are read-only: shared resource/write authorization denies mutations even with write grants, and graph validation rejects enabling edits. Automated composite migration and editable ownership/cascade semantics remain unsupported. |
| addAttachment, updateAttachment, deleteAttachments, attachment infos, attachment download | Implemented | All attachment operations are **per-feature**: the route carries `{featureId}` — `POST .../{layerId}/{featureId}/addAttachment`, `.../updateAttachment`, `.../deleteAttachments`. Multipart form-data upload; `GET .../{layerId}/{featureId}/attachments` lists `attachmentInfos`; binary download at `.../{layerId}/{featureId}/attachments/{attachmentId}`. |
| createReplica, extractChanges, synchronizeReplica, unRegisterReplica | Preview | Explicit opt-in Preview surface in 2026.1. Security/isolation and lifecycle truth are maintained. `createReplica` returns the replica data embedded, scoped by `geometry`, `layerQueries` (`queryOption`, `where`, `useGeometry`) and `replicaSR`, and persists that scope for every later sync; `syncModel` is `perReplica`, `perLayer` or `none` (data without registration). `extractChanges` honors `layerServerGens`, `serverGens` `[min,max]` and `returnInserts`/`returnUpdates`/`returnDeletes`, and answers with the GeoServices REST `layerServerGens`/`edits` envelope beside the legacy `layerChanges`. Backlogs above `Limits:Replica:MaxChangesPerLayer` per layer arrive in consecutive generation windows flagged `exceededTransferLimit` instead of failing. `async=true`, non-JSON `dataFormat` (no runtime geodatabase), attachments, `includeRelated=true` and `replicaOptions` are rejected with 400. An unsupported `dataFormat` on `createReplica` carries that 400 as the HTTP status too, because some desktop clients read only the transport status; every other replica rejection keeps the GeoServices HTTP 200 envelope. `esriTransportTypeUrl` is answered with the embedded transport, which the response declares. Broader GeoServices REST offline-sync parity is deferred to release/2027.1. |
| generateRenderer | Implemented | Simple renderer by default; `classificationDef` generates class-breaks (equal interval, quantile, natural breaks, standard deviation) or unique-value renderers. |
| queryBins, queryDateBins, queryTopFeatures | Implemented | queryDateBins requires the `temporal.histogram` entitlement. |
| queryClusters, spatialJoin, queryBufferAggregate, queryDensity, temporalExtent | Implemented (Honua extensions) | No equivalent in the protocol surface. Analytics operations require the `analytics.*` entitlement (HTTP 402 when inactive), return GeoJSON in EPSG:4326, and are bounded by configurable limits. Return 501 on stores without an analytics reader (DuckDB, MySQL/MariaDB). |
| queryContingentValues; layer `contingentValuesDefinition` | Implemented | Serves per-layer contingent value definitions (cross-field value-combination constraints) from the Metadata v2 graph (`contingentValueGroups` on each resource); layers with none, and services with none, return an empty `contingentValuesDefinitions` collection. The same definition is also surfaced on the layer metadata document as `contingentValuesDefinition` (omitted when the layer has none), mirroring how GeoServices REST exposes contingent values at the layer level. Authored through the layer metadata graph; automated import of contingent values from GeoServices REST sources is not yet wired (deferred). |
| sharedTemplates (+ query/add/update/delete), htmlPopup, image | Stub | Routes exist and return spec-shaped documents, but Honua has no shared-template, popup, or feature-image store — reads return empty documents; mutations return 400. |
| hasAssets, queryAssets, cleanupAssets, uploadAssets, convert3D, query3D, metadata/update | Stub | No layer asset store or 3D pipeline; reads return empty/`false`, mutations/conversions return 400. The full utility-network/asset data model (asset groups/types, association rules) is deferred: there is no canonical Metadata v2 model backing it, so no empty layer-level asset descriptor is fabricated. The portion of the data model the canonical graph *does* carry — field domains, subtypes, subtype-derived `types`/templates, and contingent values — is surfaced on the layer metadata (see the layer-metadata and `contingentValuesDefinition` rows). |
| cleanupChangeTracking | Not implemented | No change-tracking tables exist to clean up. |

### Layer query parameters

| Area | Status | Notes |
| --- | --- | --- |
| `where`, `objectIds`, spatial filters (`geometry`, `geometryType`, `spatialRel`, `distance`, `units`), `inSR`/`outSR`, pagination, `outFields`, `orderByFields`, output flags (`returnGeometry`, `returnCentroid`, `returnIdsOnly`, `returnCountOnly`, `returnExtentOnly`, `returnZ`, `returnM`), `returnDistinctValues`, `outStatistics` + `groupByFieldsForStatistics` + `having`, `time`/`timeRelation`, `geometryPrecision`, `maxAllowableOffset`, `nearestCount`/`returnDistance` | Implemented | GeoServices REST SQL `where` parser (comparison/logical/arithmetic operators, `IS [NOT] NULL`, `[NOT] LIKE [ESCAPE 'c']`, `[NOT] IN`, `[NOT] BETWEEN`, searched/simple `CASE WHEN … THEN … [ELSE …] END`; string/math/date-time functions including `SUBSTRING(x FROM s [FOR n])`, `POSITION(sub IN str)`, `EXTRACT(field FROM source)` over an allowlisted field set (`YEAR`, `MONTH`, `DAY`, `HOUR`, `MINUTE`, `SECOND`, plus `DOW`, `DOY`, `QUARTER`, `WEEK`, `EPOCH`), and `CAST(value AS type)` over an allowlisted type set; all operands — including `CASE` branch values, the `LIKE` escape character, and simple-`CASE` selector comparisons — parameterized). An explicit empty `objectIds=` parameter returns no rows (omitting `objectIds` leaves rows unfiltered); `resultRecordCount=0` returns an empty result with `exceededTransferLimit` indicating whether matching rows exist. Re-deferred: subqueries (correlation, planning-cost, and injection surface make a parameter-safe, bounded implementation a separate effort), and `EXTRACT` fields outside the allowlist above. KNN via `nearestCount`; statistics support COUNT/SUM/MIN/MAX/AVG/STDDEV/VAR with GROUP BY and post-aggregation HAVING. `returnCentroid` emits polygon centroids for GeoServices JSON and PBF responses and advertises `supportsReturningGeometryCentroid` on polygon layers. |
| Output formats `f=json/pjson/geojson/pbf/fgb/geobuf/parquet/arrow` | Implemented | GeoJSON answers in WGS84 longitude/latitude as RFC 7946 requires for any valid horizontal `outSR`, and then ignores `geometryPrecision` and `maxAllowableOffset` given in a projected `outSR`'s units; GeoArrow requires EPSG:4326 when geometry is present; GeoParquet honours `outSR` for any CRS with a resolvable PROJJSON definition, emitting the authoritative PROJJSON `crs` in the `geo` metadata (EPSG:4326 uses the OGC:CRS84 default; an unresolvable `outSR` errors); without `outSR` it writes the layer CRS when it has a PROJJSON definition and EPSG:4326 otherwise, naming the written CRS in a `Content-Crs` header; `parquet`/`arrow` always strip M values; `fgb`/`geobuf` need native store support and ignore precision/simplification parameters; special query modes always return JSON. |
| `resultType`, `sqlFormat`, `gdbVersion`, `quantizationParameters`, `datumTransformation` | Partial | `quantizationParameters` is honored for `f=json`: the featureSet emits a `transform` (`originPosition`/`scale`/`translate`, `upperLeft` or `lowerLeft`) and geometry coordinates become integer grid deltas; layer metadata advertises `supportsCoordinatesQuantization=true`, and `f=pbf` likewise returns a quantized `transform`. Without the parameter, `f=pbf` uses the default `upperLeft` origin, and in every `f=pbf` response X and Y are deltas while Z and M are absolute at each vertex. Quantization is ignored for `f=geojson` (GeoJSON has no quantization). `gdbVersion`/`datumTransformation` are accepted for client compatibility and ignored. |
| `returnExceededLimitFeatures` | Accepted (no-op) | Accept-and-ignore for interop: the .NET GIS client SDK always sends it. Honua already returns the truncated page plus `exceededTransferLimit=true`, so both the default and an explicit `false` return the same page and flag. |
| `returnZ`, `returnM` (3D/measured queries) | Implemented (Postgres) | `returnZ`/`returnM` carry the higher ordinates through the storage read: the Postgres geometry read switches to extended WKB (EWKB) when either flag is set, so stored Z/M survive to the output and are emitted on the GeoServices JSON/PBF geometry; without the flag the read stays 2D OGC WKB (byte-identical to prior behavior). The layer descriptor advertises `hasZ`/`hasM` from the layer's geometry column: its declared type when it has one, otherwise the stored geometries, at publish and at every field refresh (emitted only when true, so 2D layer documents stay byte-stable). Layers do not advertise `enableZDefaults`, so an add or update on a layer with `hasZ` whose geometry has no z is refused for that feature instead of storing a made-up elevation; send the z values the layer returns with `returnZ=true`. GeoJSON output still rejects `returnM=true` (RFC 7946 has no M); `parquet`/`arrow` strip M. A line or polygon that passes the antimeridian and is requested in Web Mercator has the part past 180 degrees moved to the other edge of the map, and is returned without Z and M. |
| `returnTrueCurves` | Partial | **Input** is densified: true-curve geometry supplied as `curvePaths`/`curveRings` on `applyEdits` or a query spatial filter is densified to linear vertices before storage — circular-arc (`{"c":…}`), center-form circular/elliptic-arc (`{"a":…}`), and cubic-Bézier (`{"b":…}`) segments are interpolated with a bounded vertex count; generated vertices preserve and interpolate Z/M ordinates. **Output** stays linear: NTS/WKB cannot represent a true curve, so densified geometry is what is stored and queried back — there is no `curve` re-emission from stored linear geometry. The parse↔serialize round-trip is proven at the converter level (`CurveGeometryConverter.Parse`/`Serialize`). On query, `returnTrueCurves=true` is accepted but returns the densified linear geometry with correct `hasZ`/`hasM`; Honua still advertises `supportsTrueCurve=false`. Lossless curve storage/re-emission remains deferred (requires a sidecar curve-storage design). |

### applyEdits parameters

`adds`/`updates`/`deletes` and `rollbackOnFailure` are implemented (object-ID-keyed and `useGlobalIds=true` when the target layer has a configured `globalIdField`; requests with `useGlobalIds=true` against a layer without a `globalIdField` return 400).
`rollbackOnFailure` defaults to `true`. On a service-level applyEdits it spans every layer in the
request: all layers write in one transaction, so a failed edit in any layer leaves no layer changed.
The failing layer reports its own errors and every other edit reports code `1003` (rolled back).
Edits to a named `gdbVersion` across several layers need `rollbackOnFailure=false`.
`returnEditMoment=true` adds `editMoment` (server clock, epoch milliseconds, taken when the
edits were applied; an `Idempotency-Key` replay returns the original moment) to the layer
response and to each layer of a service-level response. `sessionID`, `trueCurveClient`,
`usePreviousEditMoment`, `timeReferenceUnknownClient`, and `returnEditResults` are accepted on
the query string or in the body and have no effect. `gdbVersion` and
`datumTransformation` are rejected with 400, as are a non-empty `attachments` or `assetMaps`
payload, `async=true`, `useUniqueIds=true`, and any `editsUploadId` or `editsUploadFormat`, so
an edit is never silently dropped; empty arrays and `false` are accepted. queryRelatedRecords
rejects `gdbVersion` and `historicMoment` with 400 and accepts/ignores `returnTrueCurves`.

#### Idempotency (at-most-once edits)

`applyEdits`, `addFeatures`, `updateFeatures`, and `deleteFeatures` (layer-level) honour
an optional `Idempotency-Key` request header so a client can retry an edit on a transient
failure without creating duplicate features. When the header is present, the first
request that commits at least one row records its full response keyed by the
`(caller, serviceId, layerId, key)` tuple; any later request that repeats the same key
within the dedupe window (24 hours) replays that original response — the same `objectId`s,
with `success: true` — instead of re-applying the edit. `append`, `calculate` and the
service-level `applyEdits` honour the header in the same way. This is the server-side contract the
Honua SDKs and field clients rely on for true at-most-once semantics.

Contract details:

- The key is a client-generated, stable string of at most 200 characters with no control
  characters; an empty, oversized, or malformed header is rejected with a 400.
- The key is scoped to the caller, service, and layer. The caller is the scheme- and
  issuer-qualified identity, the same binding gRPC `ApplyEdits` uses, so one caller's key can
  never replay another caller's response, and the same key on a different layer is a distinct
  edit. An authenticated caller whose identity cannot be bound (no subject, name or valid API
  key id) is refused with a 400 when it sends a key.
- Only requests that committed rows are recorded; a fully-failed/no-op request is not
  recorded, so it can be retried fresh.
- On managed layers the response is committed in the same transaction as the edit, so a retry
  gets it for the whole window, also after a server restart, a lost commit acknowledgement or
  on another server. A layer stored in an external database cannot do this: its key stays
  reserved for the whole window until the response is recorded. If the outcome is not known,
  for example because the server stopped in between, a retry keeps receiving `409`; query the
  layer to see whether the edit was applied before you send it with a new key. An edit that
  failed before its commit frees the key of that layer; a service-level request can keep its
  own key reserved for a short time, and a retry receives `409` until then. If the key cannot
  be reserved, the edit is refused with `503` and nothing is written.
- A service-level `applyEdits` with `rollbackOnFailure=false` commits each layer separately.
  A retry returns the recorded response, including the layers that failed. If the server
  stopped before it recorded that response, a retry returns the result of each layer that
  committed and applies the others.
- The store is in the system database when one is configured (durable and atomic across
  replicas) and falls back to an in-process window otherwise. While an edit is executing, its key is
  *reserved*: a second request carrying the same key while the first is still in flight is
  rejected with error code `409` instead of executing a duplicate edit. The reserve is
  atomic across replicas in the system database (a conditional insert) and atomic within a
  single process on the fallback, so a multi-replica deployment without a system database
  keeps only the single-node guarantee.
- A reservation is released when the request is known to have changed no rows — for example,
  an exception before write dispatch, an explicit read-only provider rejection, a
  `rollbackOnFailure` validation failure, a confirmed rollback, or a completed write that
  changed no rows. A sequential retry then re-attempts the edit instead of colliding with a
  finished request's leftover reservation. If a write was dispatched but failed without a
  definitive outcome (for example, cancellation or a transport fault), the reservation is
  retained and an immediate same-key retry receives `409`. Once the reservation expires, a
  retry returns the committed response, or applies the edit if nothing was committed.

#### synchronizeReplica directions and restarts

- A `syncDirection` on a `syncLayers` entry (`download`, `upload`, `bidirectional` or `none`) overrides the
  request's `syncDirection` for that layer. When only the entries carry a direction, layers without one are
  not synchronized. Edits for a layer that does not upload are rejected with a 400. Only a
  `perLayer` replica can download some of its layers; a `perReplica` replica rejects that with a 400.
- A layer that does not download keeps the generation the client sent for it. `layerServerGens` leaves out a
  layer that the request neither synchronizes nor sends a `serverGen` for. Send the `serverGen` of every
  layer, so that the replica's cursor can advance past changes the client already holds.
- `fullResyncRequired: true` marks the response that starts a full resync. A client that never received it
  repeats the request with the same `serverGen` for every layer and gets the start again, marked the same way.
  The exception is a first window that ends exactly at the generation the client held before the resync: the
  repeated request then continues from there without the mark.
  The start resets every layer of the replica, including layers the request does not download. From then on,
  send the generation that the response reports for every layer. Stating the lowest generation held before the
  resync starts it again. A client that sends no generation cannot ask for a lost start again.
- An upload that states a generation above 0 from before the change log was compacted is rejected with a 409, because
  its conflicts can no longer be detected. Do a full download first, then upload the edits.
- The client's own uploads are not sent back to it, including those made while a windowed initial download
  or a full resync is running. A full resync does return the rows the client uploaded before it started,
  because the client discards them at the start.

#### synchronizeReplica upload retries

`synchronizeReplica` uploads (`syncDirection=upload` or `bidirectional`) are at-most-once too. Field clients on flaky links re-send an upload whose response they never received, and
that retry used to insert its adds a second time. The first upload that applies is recorded for
the dedupe window (24 hours). A retry returns the recorded `appliedAdds`, `appliedUpdates`,
`appliedDeletes`, `conflicts` and, with `returnIdsForAdds=true`, `editResults` instead of applying
the edits again. A bidirectional retry still assembles its download half fresh.

- A client key identifies the upload: the `Idempotency-Key` header or the GeoServices REST `editsUploadID`
  parameter, under the key rules above. When both are sent they must match. A key already used for
  different edits is rejected with a 400. Edits differ when their `syncDirection`,
  `rollbackOnFailure`, `conflictHandling` or `edits` differ.
- Without a key, a fingerprint of those same inputs, taken at the replica's upload cursor, identifies
  the upload. A retry therefore replays, while identical edits sent again after another upload apply
  as new data. A client that deliberately sends identical edits back to back should send a new key
  each time.
- A replayed bidirectional retry acknowledges the live server generation of the download half it
  delivers, so the next download does not repeat it.
- An upload that fails after committing some rows is recorded too. This happens only in the opt-in
  best-effort mode (`rollbackOnFailure=false`). Like GeoServices REST, `rollbackOnFailure` defaults to `true`, so
  an upload that omits it rolls back each failing layer's whole batch. Its retry returns the
  same error instead of applying the committed rows again. An upload that provably committed nothing frees its key, so the retry
  runs fresh.
- The key is scoped to the principal, the replica's service and the replica. A retry reaches the same
  record whatever the casing of the service in the path.
- A `409` answers an identical upload that is still in flight. Its reservation lasts the configured
  `Limits:Connections:RequestTimeout` plus 30 seconds, and never less than 60 seconds. A request that
  outlives its reservation never overwrites another request's reservation or record. The database or
  in-process backing follows the applyEdits contract above.

### applyEdits per-feature error codes

`applyEdits` (and the standalone `addFeatures`/`updateFeatures`/`deleteFeatures`
endpoints) return HTTP 200 with a per-feature result in `addResults`/`updateResults`/
`deleteResults`. A failed result carries `success:false` and an `error` object
`{ "code": <int>, "description": "<safe message>" }`. The `code` is a **stable,
machine-readable classification** so clients can branch on the *kind* of failure without
parsing `description` (descriptions are sanitized free-form text and may change). These
codes are the contract; once published, a code does not change meaning.

| `error.code` | Class | Meaning |
| ---: | --- | --- |
| `1000` | Generic | Unclassified / fallback failure (unexpected provider error). |
| `1003` | Rolled back | The operation was otherwise applicable but the transaction rolled back because a sibling operation failed under `rollbackOnFailure=true`. |
| `1007` | Not permitted | Denied by an owner-based edit policy (non-owning/non-admin or anonymous caller). |
| `1011` | Object is missing | The `update` or `delete` target feature does not exist (already removed or hidden by row-level security). |
| `3001` | Invalid object id | Update/delete object id missing, non-numeric, or the object-id field could not be resolved (request-shape error). |
| `3002` | Update conflict (update-update) | Optimistic-concurrency / version mismatch: the row changed since the caller read it. Clients may re-read and retry. |
| `3003` | Locked | The feature is locked by another editor/session (HTTP 423 semantics). Reserved for lock-aware providers; the default edit path produces no locks yet. |
| `3004` | Validation failed | Invalid attributes/geometry, attribute-rule violation, or invalid contingent-value combination (request-shape error). |
| `3005` | Commit outcome unknown | Commit acknowledgement was lost; the row may have been written, so callers must not blindly retry. |

The classification is deterministic: it is derived from the edit pipeline's typed outcome
(e.g. a writer precondition failure → `3002`), never from the error message. Codes `1003` and
`1011` align with the published feature service error table; `3001`–`3005` are Honua-specific
codes for failures without an entry in that table. See the
[2026.1-rc.3 release note](../release-notes/2026.1-rc.3.md) for the old-to-new mapping.

## MapServer + WMS / WMTS

Background tile exports and print jobs retain the submitter's security context for
feature reads. Tile-package reuse is scoped to the captured identity, tenant, and
policy claims. When any row-level or field-mask policies are configured, map exports
render a fresh package for each job so queued work evaluates current read policies.
Jobs created without a security snapshot must be submitted again after upgrade.

Print layer authorization uses the shared query permission and tenant checks.
Authenticated print-job status and result polling requires the submitting durable
identity or an administrator in the same tenant. Anonymous print-job polling remains
available within the submission tenant. Older print progress records without ownership
metadata must be submitted again.

The `layers` and `allLayersAndTables` metadata resources accept GET and POST.
Both verbs return the same layer/table document through the existing metadata
access checks. These server contract tests do not establish native client certification.

WMTS is **Preview in 2026.1**, including the MapServer and OGC service aliases.

GeoServices REST spec: Map Service.

### Operations

| Operation(s) | Status | Notes |
| --- | --- | --- |
| Service metadata, layer metadata, allLayersAndTables, queryDomains, feature child resource | Implemented | Includes `drawingInfo`, `tileInfo`, scale ranges; `parentLayerId`/`subLayerIds` are always flat (`-1`/`null`) — no group layers. |
| dynamicLayer child resource | Partial | `GET .../MapServer/dynamicLayer` returns layer metadata for `source.type=mapLayer` and `source.type=dataLayer` definitions, including request-scoped `id`, `definitionExpression`, and `drawingInfo`. A `dataLayer` source references a registered workspace (`dataSource.workspaceId`) and table (`dataSource.dataSourceName`); it is accepted only when `GeoServices:MapServer:DynamicLayers:WorkspaceLayersEnabled` is set, the workspace is allowlisted, and the table is already materialized by a published resource on that workspace (RBAC is enforced through the shared pipeline). A `dataSource.type=joinTable` joins two such allowlisted layers on `leftTableKey`/`rightTableKey` (`joinType` left-outer/inner); the merged field schema is reported with right-source fields qualified as `{table}.{field}`, and the right layer's access policy is enforced. Dynamic query tables (`dataSource.type=queryTable`, raw SQL) remain deferred. |
| export | Implemented | `bbox` (comma-delimited coordinates or GeoServices REST JSON envelope, in CRS x/y order), `size`, `dpi`, `format` (png/png8/png24/png32/jpg/jpeg), `transparent`, `layers`, `bboxSR`/`imageSR`, `layerDefs`, `dynamicLayers`, `time`/`layerTimeOptions`, `backgroundColor`, `f=image\|json\|pjson`. `dynamicLayers` supports `source.type=mapLayer`, allowlisted `source.type=dataLayer` workspace data layers, and allowlisted `joinTable` joins, request-scoped `definitionExpression`, and `drawingInfo.renderer` overrides for simple, unique-value, and class-breaks renderers. For a `joinTable` source, export renders the left (geometry) layer and enforces both layers' access policies; joined right-source attributes only affect attribute-bearing operations (identify, dynamicLayer metadata), not the rendered image. `gdbVersion`, `maxAllowableOffset`, `geometryPrecision`, `returnZ`, `returnM` are accepted but ignored. |
| identify, find | Implemented | All geometry types, `mapExtent`, `imageDisplay`, `tolerance`, `layerDefs`, `dynamicLayers` (`mapLayer`, allowlisted `dataLayer` workspace sources, and allowlisted `joinTable` joins), `time`/`timeRelation`. For a `joinTable` source, identify returns the left feature's attributes plus the first matching right row's attributes qualified as `{table}.{field}` (inner joins drop unmatched left features); the join is materialized application-side via a parameter-safe key lookup and both layers' access policies are enforced. `find` searches string fields with SQL LIKE. |
| Layer query, service query, generateRenderer (service + per layer), queryRelatedRecords, queryAttachments | Implemented | Thin adapters delegating to the FeatureServer handlers — same parameter coverage as the [FeatureServer section](#featureserver). Service-level `generateRenderer` selects the target layer via `layer` or `layerId`. |
| legend, queryLegends, generateKml, tile | Implemented | Legend swatch images at both legend routes, including dynamic layer `drawingInfo.renderer` overrides for simple, unique-value, and class-breaks renderers; `f=kml`/`f=kmz`; dynamic PNG tiles at `.../MapServer/tile/{z}/{y}/{x}` use configured cloud file storage (`local`, S3, Azure Blob) as a deterministic loose-object read-through/write-through cache. |
| estimateExportTilesSize, exportTiles | Partial | Estimates and exports bounded WebMercatorQuad PNG tiles to configured cloud file storage (`local`, S3, Azure Blob). **Synchronous:** `storageFormat=zip` (default) writes a flat `{z}/{x}/{y}.png` ZIP; `storageFormat=tpk` (or `tilePackage=true`) writes a tile-service exploded-cache **TPK** package (`v101/<cache>/_alllayers/Lzz/Rrrrrrrrr/Cccccccc.png` + `conf.xml`/`conf.cdi`) readable by desktop GIS clients, native application runtimes, and QGIS. **Asynchronous:** an explicit Compact Cache V2 negotiation — `storageFormatType=esriMapCacheStorageModeCompactV2`, or `storageFormat=tpkx`/`compact`/`compactv2` — submits a durable job and returns the GeoServices REST `{ jobId, jobStatus }` envelope; the artifact is a **TPKX 1.0** archive of Compact Cache V2 `.bundle` files, and `estimateExportTilesSize` reports that package for the same request. Track it through the job child resources below. The durable path requires the tile-export job runtime (an execution job store); where that is not configured the request is rejected rather than silently downgraded. Partial because the export stays bounded to WebMercatorQuad and `gdbVersion`-style parameters are accepted and ignored. |
| exportTiles job child resources (`jobs/{jobId}`, `.../cancel`, `.../results/out_service_url`) | Implemented | Durable asynchronous exportTiles lifecycle: job status, cancel, and the `out_service_url` result resource, over the shared tile-export job service. Status, cancellation, and results require the effective submission tenant and either the durable submitting actor or an authenticated administrator in that tenant. Actor identity includes authentication scheme, issuer and subject, or the API-key identifier; display names do not qualify. Keyed retries are scoped to actor and tenant, so different submitters may use the same key independently. Jobs without tenant metadata or a durable recorded owner require resubmission for owner access. |
| WMS | Implemented | WMS 1.3.0 and 1.1.1 GetCapabilities/GetMap/GetFeatureInfo (KVP) at `.../MapServer/WMS` and `/ogc/services/{serviceId}/wms`. Time-aware layers advertise a `time` dimension. The WMS 1.3 and 1.1.1 CITE profiles pass 216/216 and 127/127 respectively. |
| WMTS | Partial | GetCapabilities/GetTile/GetFeatureInfo (KVP + RESTful) at `.../MapServer/WMTS` and `/ogc/services/{serviceId}/wmts`. GetTile and GetFeatureInfo both resolve the requested tile matrix set through the shared `ITileMatrixSetRegistry`, so the built-in WebMercatorQuad and WorldCRS84Quad (CRS84/EPSG:4326) gridsets and operator-defined custom gridsets are served end-to-end; GetFeatureInfo computes the clicked pixel from the gridset's own origin, cell size and matrix dimensions rather than Web Mercator constants, and unsupported gridsets are rejected with `InvalidParameterValue`. WebMercatorQuad behaviour is byte-identical to the prior implementation. WMTS 1.0 passes the official OGC CITE test suite (60/60). |
| queryAnalytic, image/KML-image child resources, `exts/*` | Not implemented | |

Asynchronous MapServer exports select publications visible to the submitting tenant both
at submission and from the pinned metadata revision during rendering. Jobs created before
the publication policy update require resubmission: their source checks refuse execution
and result retrieval refuses to issue a new download URL. New jobs use a distinct artifact
identity, so they do not reuse packages rendered under the previous policy. Previously
issued storage URLs remain subject to their existing storage expiry.

## ImageServer

**2026.1 lifecycle: GA (Implemented)** for the ImageServer REST and SOAP surface, by the
2026-10-24 operator ruling. The ruling pulled #5238, #6492 and #3558 into 2026.1 and
resolves them before the cut. GA here means the lifecycle claim only; the parity
table above still lists the partial-parity gaps. The routes were already served by
default and still need no opt-in flag; their manifest entry now reports Implemented.

Decision record: the 2026-09-03 operator ruling (honua-release#266 / #264) made
ImageServer Preview in 2026.1. The 2026-10-24 ruling supersedes it for ImageServer
only. WMTS (including ImageServer WMTS) and OGC API Coverages stay **Preview** in
2026.1 under the 2026-09-03 ruling, with non-security parity work deferred to
release/2027.1.

`exportImage` returns a GeoServices error envelope with code `501` when the
configured raster provider cannot load the requested output driver. Transient
database export outages return code `503`; provider details are not exposed.
These envelopes retain the GeoServices HTTP 200 transport convention.

GeoServices REST spec: Image Service.
Routes are layer-scoped: `{id}` in `GET /rest/services/{id}/ImageServer` is the
raster layer identifier.

### Operations

| Operation(s) | Status | Notes |
| --- | --- | --- |
| Service metadata | Implemented | Aggregate mosaic extent/statistics, `timeInfo` when acquisition dates exist, output-cached. Dynamic (`singleFusedMapCache: false`) by default; opt in to a WebMercatorQuad `tileInfo` for tiled GeoServices REST clients via `GeoServices:ImageServer:TileMetadata:Enabled`. `objectIdField`/`fields`/`rasterFunctionInfos` root properties not yet populated. |
| tile | Implemented | PNG/JPEG/TIFF tiles, zoom 0–28, multi-raster mosaic. Dynamically generated tiles auto-apply a MinMax display stretch when the source raster is not 8-bit (elevation/analytic/float), so analytic layers are viewable; at low zoom levels the tile read path prefers a persisted reduced-resolution overview pyramid and otherwise coarsens the source on-the-fly toward the tile's ground resolution before resampling; pre-rendered cached tiles are served as stored. Tile GETs use configured cloud file storage (`local`, S3, Azure Blob) as a deterministic loose-object read-through/write-through cache. |
| computeHistograms, getSamples | Partial | `computeHistograms` returns per-band histograms **without** the parallel statistics array, over the same `rasterIds`/`bandIds`/`mosaicRule`/`time`/`histogramParameters.size` selection path as `computeStatisticsHistograms`; an AOI geometry clips the analysis (polygon rings are clipped as polygons, not only the bounding envelope) and `renderingRule` execution remains deferred. `getSamples` samples pixel values at point, multipoint, polyline/polygon vertex, or envelope-centre locations through the shared raster identify pipeline and caps `sampleCount` at 1000. For layers mapped to a registered Zarr coverage, `multidimensionalDefinition` resolves time, vertical/elevation, or other declared coordinate values through the shared axis indexer and reads the pinned slice through the Zarr subset pipeline. Layers without a readable Zarr backing store return an explicit 501 rather than silently sampling a dimension-collapsed raster. |
| conf.json | Partial | Interop route, **not** GeoServices REST tile-cache configuration document: it returns the ImageServer service descriptor. Honua's ImageServer is dynamic, so no fused cache is advertised by default. It exists because the .NET GIS client SDK native runtime probes `conf.json` while loading an `ImageServiceRaster` and treats a 404 as fatal (#1456, #1648). |
| WMTS | Partial | OGC WMTS 1.0 GetCapabilities/GetTile (KVP + RESTful) at `.../ImageServer/WMTS` for numeric and service-name ImageServer routes. Uses the ImageServer tile/cloud-cache pipeline, advertises `WebMercatorQuad`, serves `image/png`, `image/jpeg`, and `image/tiff` tiles, answers GetFeatureInfo (application/json or text/xml) with the pixel band values at the requested tile pixel, and advertises a `TIME` dimension for temporal layers (GetTile/GetFeatureInfo honour a `TIME` parameter). Non-WebMercator matrix sets are deferred. |
| exportImage | Partial | JSON envelope with temporary `href` by default; `f=image` streams bytes. For a registered Zarr coverage, `multidimensionalDefinition` performs one bounded native-CRS 2D slice read and emits a grayscale PNG through the shared managed Zarr planner/renderer. This first slice requires `format=png`, `interpolation=RSP_NearestNeighbor`, one coordinate per selected dimension, and bbox/image SR equal to the coverage CRS; it rejects transforms, partial-outside bboxes, `renderingRule`, `bandIds`, `noData`, `time`, and `mosaicRule` explicitly. JPEG/TIFF, reprojection, advanced interpolation, and raster-function chains are tracked by #2717. For ordinary rasters, `bandIds`, mosaic + single-instant `time` are supported. Raw pixel blocks of the stored samples are served as `format=bsq`, `bip`, and lossless `lerc` (one LERC2 blob per band). Explicit `noData` overrides, and `pixelType` values other than `UNKNOWN` or the service's own pixel type, return 501 rather than being ignored. `renderingRule` executes Stretch, Colormap, Clip, ExtractBand, fixed BandArithmetic, and terrain functions on single and mosaic paths as described below. BandArithmetic takes the published `Method` numbers for NDVI (`1`, the default), SAVI (`2`, soil factor `0.5` only) and NDWI (`18`), with `BandIndexes` as a space-delimited string of one-based bands: `"NIR Red"`, `"NIR Red L"` and `"NIR Green"`. Other stretch types, histogram-equalize / unrecognized-colorramp-name / extract-band-by-name variants, and unrecognized band-arithmetic methods return 501; unknown functions return 400. When a chain nests two Stretch or two Colormap functions, the outer one applies; nesting two Clip, two BandArithmetic, or two terrain functions returns 501. SOAP `ExportImage` and `GetImage` apply `ImageDescription.RenderingRule` the same way. `bmp`/`gif` are rejected with 400. |
| identify | Partial | Point/envelope/polygon (area geometries identify at the envelope centroid); `returnCatalogItems`; `pixelSize` (a number, an `x,y` pair or a point object) echoed unrounded but pyramid selection deferred; GET and POST read parameters the same way, so an unparseable `pixelSize`, `returnGeometry` or `returnCatalogItems` is ignored. `geometry` follows the [spatial query input budgets](#spatial-query-input-budgets). `multidimensionalDefinition` performs a bounded point read from a registered Zarr slice through the same canonical reader as getSamples; unknown/out-of-range selections return 400 and unavailable registrations/readers return 501. Slice reads currently require coordinates in the store CRS and reject `renderingRule`, `time`, and `mosaicRule` combinations rather than silently serving the collapsed raster. For ordinary rasters, `renderingRule` is applied: the returned value reflects the **rendered** pixel (post clip/extract-band/band-arithmetic/terrain/stretch/colormap, matching exportImage) instead of the raw source value. Omitting `renderingRule` preserves the raw-value contract. Unsupported chains surface 400/501 exactly as on exportImage. An `ExtractBand` index outside the source band range returns 400. |
| query (raster catalog) | Partial | GeoServices REST-compatible catalog features with `where`, spatial filter, `outSR`, `orderByFields`, `outFields`, paging, and shaping flags. Filters run in-memory at footprint-envelope granularity. |
| raster catalog item (`{rasterId}`) | Implemented | Returns one catalog item as a GeoServices REST feature with the canonical catalog attributes and footprint geometry. Supports numeric-layer and service-name routes and applies the same access policy and field masking as catalog query. |
| raster catalog item children (`{rasterId}/image`, `{rasterId}/info`, `{rasterId}/info/keyProperties`, `{rasterId}/info/histograms`) | Implemented | Item image delivery pins the requested raster through the canonical export pipeline. Item metadata comes from the canonical raster store, uses the same layer access policy, validates JSON response formats, and returns a GeoServices REST 404 document for unknown raster IDs. |
| find | Partial | Finds raster catalog images whose footprints contain `toGeometry`, with `objectIds`, `where`, `inSR`, `fromGeometry` validation, and `maxCount` support. Results are **orientation-ranked** when candidates carry exterior-orientation metadata (`raster_sensor_metadata.exterior_orientation`): images are ordered by smallest off-nadir angle, then footprint distance, then ObjectId. When no candidate has orientation metadata (the common case for plain COGs), it falls back to pure footprint-distance ranking. Distance is geodesic for a geographic reference and planar otherwise; a `toGeometry` without a spatial reference is measured in each image's own reference, and an image without a known reference ranks last when `toGeometry` declares one. Ranking covers at most 1,000 matching catalog rows: `exceededTransferLimit` is `true` when more matched, so a closer image may be missing. Multi-factor camera-model scoring and per-request tunable weighting are deferred. |
| measure | Partial | Supports Basic map-space point, distance/azimuth, area/perimeter, and centroid measurements over point, envelope, and polygon GeoServices REST JSON. **DEM-backed height** (`esriMensurationHeightFromBaseAndTop`) is supported for rasters whose `raster_sensor_metadata.dem_source` resolves to a DEM layer: it differences the sampled ground elevation at the base and top points and emits the real `sensorName`. An area or centroid over the [fixed limits](../configuration/environment-variables.md#fixed-request-limits) on boundary length and rings returns 400. Shadow-based height (`*Shadow`), photogrammetric height, and the other 3D mensuration operations still return 501; height ops also return 501 when the raster has no DEM/sensor metadata or the DEM does not cover the supplied points (never a faked value). |
| computeStatisticsHistograms | Implemented | Per-band stats + histograms with `rasterIds`, `bandIds` (Honua extension), `mosaicRule`, `time`, `histogramParameters.size`. An AOI `geometry` clips the analysis to that area (polygon rings are clipped as polygons, not only the bounding envelope) for both single rasters and mosaics; without a geometry the full selected raster/mosaic is analysed. `renderingRule` is now applied: the `Stretch`/`Colormap`/`Clip` chain exportImage/identify execute is run against the pixels before per-band stats/histograms are computed, so the reported values describe the rendered output (the stretch is bounded from the source raster's persisted statistics, matching exportImage). Omitting `renderingRule` preserves the raw-source statistics contract. `ExtractBand`/`BandArithmetic` (which change the band set) and the same unsupported chains as exportImage return 501; unknown functions return 400. |
| queryBoundary | Implemented | Returns GeoServices REST `shape` + approximate `area` from the aggregate raster footprint extent, with `outSR` honoured when the shared CRS pipeline can transform the extent. NoData-trimmed boundaries are deferred. |
| computePixelLocation | Implemented | Converts point geometries to raster pixel column/row coordinates using the raster geotransform, with extent fallback and `rasterId`/input SR support. |
| project | Partial | Reprojects GeoServices REST JSON geometry arrays between supported spatial references via the shared CRS pipeline and returns the Image Service `{ "geometries": [...] }` response shape. Envelope geometry remains envelope-shaped. `datumTransformation` is honored: a client-supplied geotransformation WKID (or composite `geoTransforms`) is resolved through the shared GeoServices REST WKID → PROJ pipeline catalog and applied via 3-argument `ST_Transform`, matching the Geometry Service; an unknown/inapplicable WKID returns 400. The image-coordinate-system `transformation` parameter now warps **point** geometries between image (pixel sample/line) space and map space using the raster's RPC sensor model (`raster_sensor_metadata.rpc`): geometries are treated as image coordinates, mapped to ground (EPSG:4326) via the RPC polynomial (or north-up offset/scale fallback when no coefficient arrays are stored), then reprojected into `outSR`. It returns 400 when the layer's raster carries no RPC metadata, when RPC polynomial coefficient arrays are partial or malformed, or when a coordinate cannot be inverted by the RPC model, and supports points only for the first increment (non-RPC sensor models and polygon/multi-step chaining are deferred). |
| estimateExportTilesSize, exportTiles | Partial | Estimates and exports bounded WebMercatorQuad image tiles to configured cloud file storage (`local`, S3, Azure Blob). **Synchronous:** `storageFormat=zip` (default) writes a flat `{z}/{x}/{y}.ext` ZIP; `storageFormat=tpk` (or `tilePackage=true`) writes a tile-service exploded-cache **TPK** package (`v101/<cache>/_alllayers/...` + `conf.xml`/`conf.cdi`). **Asynchronous:** an explicit Compact Cache V2 negotiation (`storageFormatType=esriMapCacheStorageModeCompactV2`, or `storageFormat=tpkx`/`compact`/`compactv2`) submits a durable job returning the GeoServices REST `{ jobId, jobStatus }` envelope and produces a **TPKX 1.0** archive of Compact Cache V2 `.bundle` files. The durable path requires the tile-export job runtime (an execution job store). `exportTiles` applies `mosaicRule` in both modes: `esriMosaicLockRaster` packages only the pinned rasters and ignores `time`, and a malformed rule returns 400. `esriMosaicSeamline`, `esriMosaicCenter`, `esriMosaicViewpoint` and unsupported attribute sorts return 501 however many rasters the layer has, because tiles are not clipped to seamlines. |
| exportTiles job child resources (`jobs/{jobId}`, `.../cancel`, `.../results/out_service_url`) | Implemented | Durable asynchronous exportTiles lifecycle on both the numeric-layer and service-name routes. |
| computeCacheInfo | Partial | Returns a spec-shaped `cacheInfo` extent for dynamic ImageServer layers and intentionally omits `tileInfo`/`cacheType` until a formal GeoServices REST-style raster tile cache is configured. The loose-object tile GET cache is operational storage, not advertised cache metadata. |
| computeClassStatistics | Partial | Computes per-class statistical signatures over the `classDescriptions` training AOIs: per-class pixel count, per-band mean vector, per-band min/max/stddev, and the band-by-band **sample** covariance matrix (divided by n-1). Reads AOI pixels through the shared raster analytics path (the same clip+merge primitive `computeStatisticsHistograms` uses); a single raster or a layer mosaic (`rasterIds` + `mosaicRule`) and a `bandIds` subset are supported. Per-class analysis is memory-bounded by a configurable pixel budget (`GeoServices:ImageServer:ClassStatistics:MaxPixelsPerClass`) — an AOI whose bounding box exceeds it is rejected rather than truncated. Merging the areas of the classes has [fixed limits](../configuration/environment-variables.md#imageserver-training-areas); a request over them returns 400. `renderingRule` and `multidimensionalDefinition` are explicitly rejected (501): signatures are computed on source pixels. Tile-streaming an AOI larger than the budget is deferred follow-up. |
| raster-function chain validation | Not implemented (no route) | **There is no `computeClass` route** — GeoServices REST has no such operation, and Honua's chain analyzer is an internal helper, deliberately not exposed (`ImageServerAnalyzeHandler`). Chain validation is reached *through* the operations that execute a chain: a `renderingRule` is validated and planned as part of `exportImage`/`identify`/`computeStatisticsHistograms` (`Identity`, `Stretch`, `Colormap`, `Clip`, `ExtractBand`, depth ≤ 8), where `exportImage` and `identify` execute the `Stretch`, `Colormap` (explicit stops, named `ColorrampName`, or an inline algorithmic/multipart `Colorramp` object), `Clip` (including `ClippingType=1` keep-inside and `ClippingType=2` keep-outside), and `ExtractBand` portions. Unknown functions return 400; recognized-but-unsupported chains return 501. |
| calculateVolume | Partial | Computes cut/fill volumes and the 2D surface area of each area-of-interest polygon against the layer's associated DEM (`raster_sensor_metadata.dem_source`), integrating `Σ (elevation − basePlane) · pixelArea` over the DEM pixels inside the AOI through the same shared clip primitive `computeClassStatistics` uses. Only a **constant base plane** is supported; the AOI is bounded by a per-operation pixel budget (over-budget returns 400); a raster with no modeled DEM returns 501 rather than a fabricated volume. |
| computeTiePoints | Partial | Returns the raster's **pre-registered control points / GCPs** from its sensor metadata, passed through verbatim and bounded to 10,000 points per response. Automatic feature detection / descriptor matching (how GeoServices REST *derives* tie points) needs a computer-vision dependency this repository bars, so it is out of scope by design: a raster with no modeled control points returns 501 rather than a fabricated result. |
| addRasters, deleteRasters, updateRaster, uploads, downloadRasters, computeMultidimensionalInfo, validate | Not implemented (admin-API equivalents) | Raster ingestion and mutation happen through the canonical Honua admin API instead of the GeoServices REST ImageServer admin surface. `addRasters` → `POST /api/v1/admin/import/raster` (+ `POST /api/v1/admin/cloud-rasters` for COGs); **`deleteRasters` → `DELETE /api/v1/admin/import/raster/{rasterId}`** (cascades to statistics/tiles/sensor metadata); **`updateRaster` → `PATCH /api/v1/admin/import/raster/{rasterId}`** (name/description/acquisitionDate). The remaining ops (uploads/downloadRasters/validate/computeMultidimensionalInfo) and a GeoServices-REST mutation shim remain deferred/by-design. See [ImageServer admin-op mapping](imageserver-admin-mapping.md). |

### Child resources

| Resource(s) | Status | Notes |
| --- | --- | --- |
| keyProperties, multidimensionalInfo, statistics, histograms, rasterFunctionInfos, rasterAttributeTable | Implemented | Spec-shaped documents from the shared raster store; non-applicable cases return spec-correct empty documents (e.g. `{"variables": []}`), not 404s. For a layer whose imagery is only registered cloud COGs, `statistics` is computed from their coarsest overviews; it returns 402 without the cloud COG serving entitlement, 501 when the COGs have too many bands or no overview coarse enough to read within the tile limit, and 503 when a COG cannot be read. `histograms` that outlast the synchronous time budget return a retryable 503. |
| legend | Partial | Without a `renderingRule` the legend shows what the default image draws: five equal-interval classes of band 1 in the greys the image uses (samples inside 0–255 unchanged, other ranges stretched), or one swatch per display channel for a colour raster. Tiles of a 16-bit cloud COG are each stretched over their own samples, so across several tiles its legend is approximate. A `renderingRule` with a `Colormap` (explicit stops, named `ColorrampName`, or an inline algorithmic/multipart `Colorramp` object) is honoured: the legend emits one swatch per colour stop so it matches the rendered image. Other renderer overrides are ignored. |
| colormap | Implemented (renderer-driven) | Honua rasters are continuous with no intrinsic source colormap, so the read-only `colormap` resource reflects the **active renderer**: a `renderingRule` whose `Colormap` function resolves a colormap (explicit stops, named `ColorrampName`, or an inline algorithmic/multipart `Colorramp`) returns the GeoServices REST `{ "colormap": [[value, r, g, b], ...] }` document (consistent with what `exportImage`/`legend` render); a malformed/unsupported `renderingRule` surfaces its reason, and any other request returns the not-available response. |
| WCS | Partial | WCS 2.0.1 KVP GetCapabilities/DescribeCoverage/GetCoverage over the primary raster (`image/tiff`/`png`/`jpeg`, `SUBSET`/`BBOX`, `OUTPUTCRS`). `RANGESUBSET` selects coverage bands (`band1`..`bandN`, comma list and `band1:bandN` intervals). The Scaling extension is supported in full: `SCALESIZE` (explicit per-axis size `x(w),y(h)`), `SCALEFACTOR` (uniform factor), `SCALEAXES` (per-axis factors `x(f),y(f)`), and `SCALEEXTENT` (per-axis grid intervals `x(low,high),y(low,high)`) — at most one operator per request, resolved against the subset-trimmed base grid. `SUBSET=phenomenonTime("instant")` / `("start","end")` applies temporal subsetting against the coverage acquisition time (non-intersecting windows return `InvalidSubsetting`). For a readable registered Zarr coverage, a single coordinate-valued additional-axis `SUBSET` is translated into the canonical bounded slice reader and returned as native-CRS, nearest-neighbor grayscale PNG. Out-of-range coordinates return `InvalidSubsetting`; undeclared axes return `InvalidAxisLabel`; unavailable registrations/readers and unsupported formats or transforms return `OperationNotSupported`. Multi-coordinate additional-axis trims remain unsupported. WCS 2.0 core passes the official OGC CITE test suite (82/82); no new extension conformance class is advertised by this slice path. |
| slices | Implemented | Returns enumerable multidimensional slice definitions, or a spec-shaped empty `slices` array for non-multidimensional rasters. |
| raster item thumbnail (`{rasterId}/thumbnail`) | Implemented | Renders a small thumbnail of the raster item through the shared export pipeline; honours `f=json` for an `href` envelope. Note the served path is `{rasterId}/thumbnail`, not `{rasterId}/info/thumbnail`. |
| raster item imageSupportData (`{rasterId}/imageSupportData`) | Partial | Returns the GeoServices REST-shaped `imageSupportData` — sensor name, camera model, interior/exterior/RPC orientation presence flags, and DEM source — projected from the raster sensor-metadata companion. Only rasters with a modeled sensor-metadata row carry support data; a plain COG reports not-available rather than a fabricated empty support-data document. |
| raster item source file (`{rasterId}/rasterFile`) | Stub | The route exists and resolves the raster item, then returns a precise capability-honest not-available response: Honua stores raster pixels in the provider (PostGIS raster / analytic stores) rather than referencing a downloadable source file, so there is no file to stream. Never a fabricated payload. |
| image/KML-image child resource (`/ImageServer/kml/image.kmz`) | Implemented | Service-level KML2/KMZ resource for the ImageServer extent. The payload is an OGC KMZ (doc.kml) with one GroundOverlay and an icon href back to the service-level `exportImage` route. |
| raster item metadata XML (`{rasterId}/info/metadata`) | Not implemented | Source-native metadata and support files require an explicit canonical storage contract; Honua does not synthesize or leak provider files when that source data is unavailable. |

Mosaic semantics: rasters are selected by footprint intersection. The
`mosaicRule.mosaicMethod` sets the pixel-selection ordering on overlap —
`esriMosaicAttribute` over an acquisition/date field (newest- or oldest-first by
sort order), `esriMosaicAttribute` over an allowlisted NON-date attribute (#1870 —
`sortField` resolves to a vetted physical raster-catalog column: `OBJECTID`→`id`,
`BandCount`/`num_bands`→`band_count`, `width`, `height`, `SRID`; the highest value
wins by default, lowest when `ascending` is set; non-allowlisted/sensor fields stay
unsupported), `esriMosaicNorthwest` (the upper-left-most raster wins),
`esriMosaicLockRaster` (only the pinned raster IDs participate, newest-acquisition
tiebreak), `esriMosaicSeamline` (each raster is clipped to its persisted
seamline/cutline before the union, so a contested pixel is resolved by the
per-raster seamline geometry; rasters without a seamline contribute their full
footprint, and the seam falls back to a newest-acquisition tiebreak), and
`esriMosaicNadir` (the raster acquired closest to straight-down wins,
ranked by the off-nadir angle persisted in the per-raster sensor/orientation
metadata `raster_sensor_metadata.exterior_orientation` (`offNadirAngle`); rasters
with no recorded off-nadir angle rank last, with a newest-acquisition tiebreak among
equal/unknown angles); an `id ASC` tiebreaker is always appended for determinism. A
per-raster footprint and a default seamline (equal to the footprint) are persisted at
import; automatic seamline generation/editing is out of scope. The merge strategy
(pixel-resolution operation) is the request `mosaicRule.operation`, then the layer
default, then `newest` (`newest`/`oldest`/`average`/`max`/`min` via PostGIS
`ST_Union`). `esriMosaicAttribute` over a non-allowlisted (e.g. raw
sensor/orientation) field and the remaining unmodeled methods (`esriMosaicCenter`,
`esriMosaicViewpoint`) return 501 when more than one raster is selected; `exportTiles`
is stricter, as its row above says. Temporal
`time` filters use newest-batch semantics (see
[known limitations](clients.md#known-limitations)).

## Geometry Service

GeoServices REST spec: Geometry Service.
All operations are served at the canonical GeoServices REST route
`/rest/services/Utilities/Geometry/GeometryServer/<operation>` (GET + POST) over
NetTopologySuite, a PROJ-backed projection service, and a geography-based geodesic
measurement path. The live surface was verified end-to-end through a Python GIS client.

| Operation(s) | Status | Notes |
| --- | --- | --- |
| Root `GeometryServer` metadata | Implemented | Descriptor with `serviceDescription`, `maxBufferCount`, and `maxSimplifyCount`; it intentionally omits `currentVersion`. |
| buffer, simplify, project, intersect, union, clip, difference, areasAndLengths, lengths, distance, relation, densify, convexHull, generalize, labelPoints, cut, trimExtend, offset, autoComplete, reshape, findTransformations, toGeoCoordinateString, fromGeoCoordinateString | Implemented | Full GeoServices REST operation set: geodesic buffer/area/length/distance, datum transforms (e.g. 4326 → 4267), DE-9IM relations, MGRS/USNG round-trips, the `bufferSR` cascade. No operation-level gaps. |

Geometry Service request budgets:

- `densify` inserts vertices from a length and a spacing. One geometry may gain at most
  `Limits:Geometry:MaxVerticesPerGeometry` vertices (default 50,000). One request may
  gain that many in total when the caller is not signed in, and four times that when the
  caller is signed in. The whole request is checked before any geometry is densified; a
  request over either budget returns a 400 error that names `maxSegmentLength`.
- Shape-preserving measurement (`calculationType=preserveShape` on `lengths` and
  `areasAndLengths`) samples each geometry. Each geometry is checked against the same
  per-geometry vertex limit before it is sampled; a geometry over it returns a 400 error.
  `distance` samples both geometries under the same limit, and also returns a 400 error
  when their sampled vertex counts multiply to more than 10,000,000.
  A planar `distance` has a [fixed limit](../configuration/environment-variables.md#fixed-request-limits)
  on the comparisons it makes.
- Every operation that returns geometries counts the result geometries it builds. One
  request may build twice the geometry text it sent, or an allowance if that is larger:
  `Limits:Edits:MaxPayloadSize` for a signed-in caller and a quarter of it for a caller
  that is not signed in. `buffer` checks the input geometries times the number of
  distances before buffering. A request over the budget returns a 400 error.
- Operations that node geometries add a vertex wherever two segments cross: `intersect`,
  `difference`, `clip`, `union`, `cut`, `autoComplete`, `reshape`, `trimExtend`,
  `generalize`, `simplify`, `relation`, and `buffer` with its `unionResults` step. Before
  each of these runs on a geometry or pair, the segment pairs that could cross are counted,
  up to `Limits:Geometry:MaxOverlayCandidatePairs` (default 2,000,000) for a signed-in
  caller and a quarter of it for a caller that is not signed in. Past that count the
  request returns a 400 error before that geometry or pair is computed. `offset` counts the
  curves it draws around each geometry, which can cross more often than the geometry does,
  in the same way before it joins them; `buffer` counts its input geometries.
- Each server process runs a bounded number of Geometry Service operations at once
  (twice its processor count, between 8 and 32) and bounds the request bytes they hold
  together to one and a quarter times `Limits:Edits:MaxPayloadSize`; a signed-in request
  up to the payload limit always runs when no other is in progress. Callers that are not
  signed in share half of each bound: their request body is limited to half of the byte
  bound (larger bodies return 413), and each of their requests may hold its place,
  response included, for twice `Limits:Connections:RequestTimeout` before the
  connection is closed. A request that does not fit waits up to 250 ms for a place, then
  gets the standard retry response with `Retry-After: 1`. The service description is not
  counted.
- Under database pressure, every Geometry Service operation from a caller that is not
  signed in is shed with a retry response whose `Retry-After` is spread over 1 to 3 seconds. The service description stays available.

Known parameter-level caveats:

- `areasAndLengths` and `lengths`: `calculationType=planar` selects the compatibility result (geographic axes use equatorial radius 6,371,000 m and do not apply cos(latitude); projected linear units are unchanged). `calculationType=ground` selects the ground result on the WGS 84 spheroid. `calculationType=geodesic` is the vertex-geodesic measure. `calculationType=preserveShape` measures the shape sampled in the request CRS on the spheroid.
- `f` supports `json`/`pjson` only; `f=html` is rejected.
- `clip` uses the envelope of the clip geometry, not its full shape.
- `findTransformations` returns the applicable default from the shared GeoServices REST datum
  transformation catalog when the pair has a WKID-backed entry. `extentOfInterest`
  ranking and vertical transformations remain unsupported.
  A transformation the catalog holds for the opposite direction is listed as a composite:
  `{"geoTransforms":[{"wkid":...,"transformForward":false}]}`.
- `toGeoCoordinateString`/`fromGeoCoordinateString` support `MGRS` and `USNG`;
  `UTM`, `GARS`, `GEOREF`, `DD`, `DDM`, and `DMS` return a clear 400.
- `distance` takes the same `calculationType` values as `lengths`. When it is omitted, `geodesic=true` measures on the spheroid; otherwise the distance is planar.
- Without a unit, `densify` with `geodesic=true`, `areasAndLengths` with `calculationType=geodesic`
  or `preserveShape`, and `distance` measured on the spheroid use the unit of a projected `sr` (squared for areas),
  and metres on a geographic one. `lengths`, and `areasAndLengths` with `calculationType=ground`, stay in metres.
- `buffer` answers in `outSR`, else `bufferSR`, else `inSR`.
- `trimExtend` extends both ends of each path. Of the `trimExtend.extendHow` flags, only 8 (keep the first
  end) and 16 (keep the last end) are applied. A polyline that is neither trimmed nor
  extended comes back empty.
- `offset` draws mitred corners up to 10 times the distance and does not use `bevelRatio`;
  `offset.simplifyResult` is accepted but not applied.
- `project` honors the GeoServices REST `transformation`/`transformForward` controls for
  WKID-backed transformations in the shared catalog; custom WKT and multi-step
  composite transformations remain unsupported.
- `relation` rejects line-coincidence relations, and empty geometry arrays are rejected instead of producing GeoServices REST operation-specific empty results.

## NAServer

GeoServices REST spec: Network Analyst Service.
`Route/solve` accepts GET query parameters or POST form parameters; `ServiceArea`, `ClosestFacility`, `ODCostMatrix`, and
`LocationAllocation` solves are served over POST only. All routes live under `/rest/services/{serviceId}/NAServer` and adapt to
the shared `IRoutingProvider` routing pipeline.

Input coordinates are interpreted in the `spatialReference` that the GeoServices REST FeatureSet (or each of its geometries)
declares on `stops`, `facilities`, `incidents`, `origins`, `destinations`, `demandPoints`, and the barrier parameters,
exactly as GeoServices REST clients send them. Only the inputs the solve operation consumes are read, and `latestWkid`
takes precedence over a legacy GeoServices REST `wkid`. Web Mercator aliases such as `102100` resolve to EPSG:3857. The Honua
`inSR` extension applies only to input that declares no reference, and otherwise defaults to `outSR`. A request whose
inputs declare different references, or whose `inSR` contradicts a declared reference, is rejected with a GeoServices
400 rather than solved in a guessed reference.

| Operation(s) | Status | Notes |
| --- | --- | --- |
| Route/solve (GET, POST) | Implemented | Parses query-string or form `stops`, `inSR`/`outSR`, `returnRoutes`, `returnDirections`, `barriers`/`polylineBarriers`/`polygonBarriers`, and `travelMode` through one handler; delegates to the configured routing provider and returns GeoServices REST route/directions feature sets. Stops are visited in input order over the TravelTime impedance: every solve returns a GeoServices 400 for `findBestSequence=true`, `useTimeWindows=true` or an `impedanceAttributeName` other than `TravelTime`. |
| ServiceArea/solveServiceArea | Implemented | GET query parameters and POST form parameters use the same handler. Parses `facilities`, `defaultBreaks`, `inSR`/`outSR`, `travelDirection`, `barriers`/`polylineBarriers`/`polygonBarriers`, and `travelMode`; honours provider-advertised FromFacility/ToFacility support and returns GeoServices REST `saPolygons`. |
| ClosestFacility/solveClosestFacility | Implemented | Parses `incidents`, `facilities`, `defaultTargetFacilityCount`, `travelDirection`, `defaultCutoff`/`cutoff`, barriers, and `travelMode`; ranks facilities per incident by the selected dataset-backed profile impedance over `pgr_dijkstraCost` and materializes the closest routes, returning ranked GeoServices REST routes (`IncidentID`/`FacilityID`/`FacilityRank`/`Total_*`) plus optional directions. Bounded by `Routing:MaxIncidents`/`Routing:MaxClosestFacilities`. |
| ODCostMatrix/solveODCostMatrix | Partial (cost-only + straight lines) | Parses `origins`, `destinations`, `inSR`/`outSR`, `defaultCutoff`, `defaultTargetDestinationCount` (k-nearest), `outputType`, barriers, and `travelMode`; computes an origins×destinations impedance matrix via `pgr_dijkstraCost`. `esriNAODOutputNoLines` preserves the attribute-only fast path. `esriNAODOutputStraightLines` adds a two-vertex GeoServices REST polyline from each original origin to destination in the requested `outSR`; the pgRouting provider batch-transforms all returned cells through PostGIS in one query, while providers that do not advertise straight-line support receive a precise 400. `esriNAODOutputTrueShape` and `esriNAODOutputTrueShapeWithMeasure` return a precise GeoServices 400 until bounded provider path geometry is implemented. Bounded by `Routing:MaxOrigins`/`Routing:MaxDestinations`. Asymmetric per-mode impedance remains deferred. |
| LocationAllocation/solveLocationAllocation | Partial (minimize-impedance + maximize-coverage + minimize-facilities) | Parses candidate `facilities`, weighted `demandPoints`, `problemType`, `numberFacilitiesToFind`, and `impedanceCutoff`; builds a candidate×demand cost matrix over `pgr_dijkstraCost` and returns chosen facilities plus per-demand allocations. `esriMFPMinimizeFacilities` requires a cutoff and uses deterministic greedy set cover: O(F²D) time, O(D) memory, and the standard H(D)-approximation bound on facility count (exact for a single candidate/pick), with cancellation checks and configured facility/demand caps. The remaining GeoServices REST inventory is intentionally rejected with a precise GeoServices 400 because the canonical request lacks required semantics: maximize-attendance needs impedance transformation model/factor, maximize-capacitated-coverage needs facility capacities, and maximize/target-market-share need competitor facilities and attractiveness weights. This inventory follows the GeoServices REST Location Allocation REST contract. |
| Service metadata | Not implemented | Route, service-area, closest-facility, OD-cost-matrix, and location-allocation solves are the routing scope. Unsupported provider capabilities return GeoServices 400 error envelopes rather than fabricated solves. |

### Solve parameters

These are parameter facets of the solve operations above, not operations of their own.

| Parameter | Status | Notes |
| --- | --- | --- |
| `barriers`, `polylineBarriers`, `polygonBarriers` | Implemented (pgRouting) | Point, line, and polygon barriers are parsed from GeoServices REST FeatureSets and threaded into Route and ServiceArea solves. The pgRouting provider honours them by excluding the graph edges each barrier restricts: a point barrier blocks the single nearest edge; line/polygon barriers block every intersecting edge. Barriers are restrictions only: a feature whose `BarrierType` is not 0, or whose `Attr_*` cost adjustment is not the default, returns a GeoServices 400 instead of being treated as a closure. A provider that does not advertise a barrier kind (e.g. the straight-line mock) returns a GeoServices 400 rather than silently ignoring the barrier. Bounded by `Routing:MaxBarriers` (default 1000). |
| `travelMode` | Partial (dataset-backed) | `travelMode` (bare token or GeoServices REST travel-mode object `name`) is parsed and validated against the selected dataset's asynchronously resolved profile capabilities; unsupported modes return a GeoServices 400 and an absent mode uses `driving`. Migration 083 adds `honua.network_datasets.travel_profiles`, mapping each lowercase profile to validated forward/reverse edge impedance columns. A profile is advertised only when both columns exist. The pgRouting provider aliases the selected columns into the canonical `cost`/`reverse_cost` graph for Route, ServiceArea (including correctly swapped reverse traversal), ClosestFacility, OD matrix, and LocationAllocation. The seeded default remains driving-only, so existing deployments behave identically. |

### Adjacent surface: the network-dataset registry

Not a GeoServices operation — it is the Honua Admin API that backs the routing network,
recorded here because the NAServer gaps above depend on it.

| Surface | Status | Notes |
| --- | --- | --- |
| Network dataset (registry + editing + rebuild + promotion) | Partial (addressable registry + registry editing + transactional content edits + durable rebuild + atomic promotion/rollback + multi-node fencing) | A first-class `honua.network_datasets` registry (migration 062) makes the routing network addressable: the pgRouting provider resolves edge/vertex table names per `Routing:NetworkDatasetId`, defaulting to a seeded `default` dataset mapping to the existing `public.ways` topology (zero behaviour change). The dataset registry is **editable** through the admin API (`/api/v1/admin/network-datasets`, migration 066 adds description + audit columns): list/get/register/update/delete a dataset's source-table mapping, SRID, status, and metadata, gated by the admin authorization policy with safe schema-qualified-identifier validation on the edge/vertex table names. Migration 084 and the provider-neutral routing domain define immutable, optimistic-concurrency-protected topology generations and safely backfill the existing mapping as the sole active generation; a database-owned insert trigger atomically creates the initial generation for registrations from both old and new replicas during a rolling upgrade. Migration 086 adds a batched **edge and turn-restriction content-edit** admin surface (`/api/v1/admin/network-datasets/{id}/generations`, `POST .../generations/{generation}/edits`): allocate a `draft` generation, which starts with every edge of the active generation (source-table edges use their `gid` as the edge id), then submit an all-or-nothing add/update/delete batch (bounded size, `Idempotency-Key` at-most-once replay, `If-Match` optimistic concurrency) that stages edge geometry/attributes and turn restrictions in per-generation tables, validates the #2655 travel-profile cost-column allowlist and referential integrity between staged edges and restrictions, and atomically bumps the source revision and transitions the generation from `draft`/`dirty` to `dirty`. Migration 087 adds a **durable isolated shadow-topology rebuild** (`POST .../generations/{generation}/rebuild`, `GET .../rebuild/{attempt}`): a `NetworkTopologyRebuild` execution job (shared job infra, in-process worker) materializes a generation-scoped pgRouting-shaped edge/vertex shadow topology directly from the staged edits (not from `pgr_createTopology` geometry-snapping — the edits already carry explicit stable vertex references), checkpoints each stage (snapshot/build/analyze/validate/cleanup) so a restarted worker resumes cleanly, and transitions the generation `building` → `ready`/`failed`. Every rebuild-attempt mutation is fenced by a monotonic lease token (multi-node safe); an expired lease is either handed to a fresh worker or the attempt is failed and its orphan shadow tables cleaned by a self-healing reconciler. Migration 088 adds **atomic promotion/rollback** (`POST .../promote`, `POST .../rollback`, `GET .../promotions`): one Postgres transaction verifies a `ready` candidate's shadow-topology evidence (or a `retired` rollback target's artifacts still exist), atomically retires the old active generation, activates the target, and repoints `honua.network_datasets` to the target's own tables so the read-only `INetworkDatasetResolver` resolves every routing solve family from one consistent snapshot on its next read — no resolver code changes required. `Idempotency-Key`-scoped replay and an immutable promotion-history table back every call. Active/ready/building/failed/retired generations reject content edits with a sanitized 409; only this promotion path ever changes the active generation pointer. Multi-node chaos/scale coverage (simulated database outage, rolling-deployment overlap, remote batch-compute backends) is deferred. |

Operators add a real profile only after adding its numeric forward/reverse columns to
the selected edge table, then updating the registry metadata, for example:

```sql
UPDATE honua.network_datasets
SET travel_profiles = '[
  {"name":"driving","forwardCostColumn":"cost","reverseCostColumn":"reverse_cost"},
  {"name":"walking","forwardCostColumn":"walking_cost","reverseCostColumn":"walking_reverse_cost"}
]'::jsonb
WHERE id = 'default';
```

Profile and column identifiers are validated before SQL construction, and the
registry checks both columns against `information_schema.columns`; only primitive
PostgreSQL numeric types (`smallint`, `integer`, `bigint`, `numeric`, `real`, and
`double precision`) are accepted. Domains are rejected deliberately so routing does
not depend on implicit domain coercion; expose a primitive numeric view/generated
column instead. Missing, nonnumeric, unsafe, or driving-less mappings fail closed and
are never advertised.

## VectorTileServer

GeoServices REST spec: Vector Tile Service.

| Operation(s) | Status | Notes |
| --- | --- | --- |
| Service metadata | Partial | Emits a real LOD table and a unioned extent for the resolved service, but `capabilities` (`"TilesOnly"`), `type`, the `tiles` template, and `exportTilesAllowed=false` are hardcoded; `minLOD` is always 0 even though the tile route rejects zooms below the configured minimum; the extent projects each resource bbox into the tiling scheme's spatial reference, labels the union with the `tileInfo` spatial reference, and leaves out a bbox that cannot be projected; only `f=json`/`pjson` are accepted. |
| `tile/{z}/{y}/{x}.pbf` | Implemented | Renders genuine MVT through the canonical tile provider with zoom and coordinate validation. A multi-layer service packs every readable layer into each tile, one vector layer per service layer. |
| `tilemap`, `tilemap/{z}/{y}/{x}/{dim}/{dim2}` | Partial | Returns a spec-shaped availability document, but availability is computed **arithmetically from the grid** (in-range implies available) and never consults the tile store, so an empty tile is still reported as present. The root form is hardcoded to the 1x1 top of the pyramid; `adjusted` is always `false`; the block edge is capped at 32; a zoom above the service `maxLOD` returns 400. |
| `resources/styles` | Implemented | Composes a Mapbox GL v8 style document from each layer's stored MapLibre style through the shared style projection, rewriting source, sprite, and glyph URLs onto this service (each vector source carries the service URL and the tile template); falls back to a deterministic default style when the layer has none stored. |
| `resources/styles/{resourcePath}` | Partial | Only the empty path and `root.json` resolve, both to the composed style document above; every other style sub-resource returns HTTP 200 with a GeoServices JSON error envelope (code 404). |
| `resources/sprites/{spriteResource}` | Stub | Routes exist and return spec-shaped assets with no content: `sprite.json`/`sprite@2x.json` return `{}` and `sprite.png`/`sprite@2x.png` a 1x1 transparent PNG (`@2x` returns the identical 1x asset). No sprite store backs them. |
| `resources/fonts/{fontstack}/{range}.pbf` | Partial | Returns signed-distance-field glyphs for the requested `fontstack` and range, labelled with the requested fontstack, from one bundled sans-serif face (DejaVu Sans). Any fontstack naming a common sans-serif family is served with that face, so weights and styles are not distinguished; other fontstacks return HTTP 200 with a GeoServices JSON error envelope (code 404). The `0-255`, `256-511`, `512-767` and `8192-8447` ranges are bundled (Latin-1, Latin Extended-A and -B, General Punctuation and the euro sign). |

## VersionManagementServer (branch versioning)

GeoServices REST spec: Version Management Service.

> **Experimental, off by default.** Every route below is gated by the `versioning.branch`
> capability and returns **404** unless `Capabilities:Experimental:versioning.branch:Enabled=true`
> (or the global experimental switch) is set. It is **not** part of the first-release
> surface. The `"maturity": "experimental"` on each operation in the JSON is derived from
> that capability descriptor, not asserted by hand.

Core branch versioning is **Pro**; organisational approval/policy controls are **Enterprise**. The 2026.1 release posture is **Preview**, with the existing experimental opt-in described above retained. See [commercial boundaries](../../concepts/editions-and-licensing.md#commercial-boundaries-for-20261).

Branch versioning is backed by Postgres only; other providers register a no-op version
manager whose mutations return **501** rather than fabricating success.

| Operation(s) | Status | Notes |
| --- | --- | --- |
| Service metadata | Implemented | Validates service read access, Pro entitlement, and `HasAccessibleBranchVersionedPublicationsAsync` (returning **501** when no accessible publication supports branch versioning). Returns `defaultVersionName` `"sde.DEFAULT"`, `defaultVersionGuid`, and a `capabilities` object driven by `IVersionManager.SupportsVersioning`. |
| `versions`, `versions/{versionGuid}` | Implemented | Lists and resolves real versions, filtered by the access policy (private versions are visible to owner/admin only). A non-visible version returns 404 rather than 403, so existence is not leaked; an invalid GUID returns 400. Providers without versioning return an empty list rather than an error. |
| `create` | Partial | Creates a real version and maps a duplicate name to 409, but **`parentVersion` is accepted and ignored** (always null), so a version can only be branched from DEFAULT. |
| `versions/{versionGuid}/alter`, `.../delete` | Implemented | Alter updates name/access/description; delete removes the version and returns 409 rather than deleting mid-reconcile/post. Both owner-or-admin gated. The returned `moment` is wall-clock time, not a branch generation. |
| `reconcile`, `post`, `resolveConflicts`, `inspectConflicts` | Implemented | Real reconcile/post over the Postgres version manager: `conflictResolution`/`resolutionPolicy`/`abortIfConflicts` and `conflictDetection` (including the GeoServices REST tokens) are honoured, `withPost=true` posts inline, and `async=true` returns 202 with a pollable job; lock contention returns 409 and an unsupported policy 400. `inspectConflicts` returns the pending conflict set with three-way base/DEFAULT/version images and per-field diffs; `resolveConflicts` applies per-feature `{layerId, objectId, choice}` resolutions. When the service publishes one dataset as layers with different filters, a resolution without a `serviceLayerId` goes through the primary layer of the dataset, and is refused when there is none. To use another layer, give one of the `serviceLayerIds` that `inspectConflicts` lists for the conflict as `serviceLayerId`. The named layer must allow updates and show every image of the row. Otherwise the resolution is refused; use a layer without a filter or a reconcile policy. |
| `versions/{versionGuid}/jobs/{jobId}` | Implemented | Polls the durable job runner for an async reconcile/post; a job GUID belonging to another service or version returns 404. |
| `startReading`, `stopReading`, `startEditing`, `stopEditing`, `purgeLock` | Partial | Durable multi-reader / single-writer session rows stored in `honua.version_sessions`, returning `sessionId` and the durable branch generation as `moment` for renewal and multi-replica enforcement. `startEditing` enforces owner-or-admin access and returns **409** on conflicting edit sessions or mid-reconcile/post; `purgeLock` force-releases active sessions (owner/admin gated and audit-logged). `stopEditing` has no `saveEdits` semantics because edits land per request via `gdbVersion`. |

`post` and `restoreRows` take `rows` as `[{layerId, objectIds}]`; `[{layerId, objectId}]` is accepted
too. A `post` with `rows` posts the named rows only and leaves the rest of the version pending. Without
`rows` it posts the whole version. A pending conflict on any row of the version blocks both. The
layer that a request names must show every named row, before and after its edit. Otherwise the request is
refused as a whole with a 403; a `post` with `async=true` returns 202 and its job ends as failed. Rows of
one dataset named through layers with different filters are refused with a 400: send one request for each layer.

## Catalog / REST Info

GeoServices REST spec: Catalog and REST Info.

| Operation(s) | Status | Notes |
| --- | --- | --- |
| `GET /rest/services` | Implemented | Graph-backed service directory, RBAC-filtered per principal, listing every supported GeoServices REST service type a publication exposes. Emits `folders` (including `"Utilities"` plus any configured service folders). When every available service is denied, the GeoServices JSON envelope carries GeoServices REST error code `499` (anonymous) or `403` (authenticated) and no service entries. |
| `GET /services`, `GET /services?wsdl` | Implemented | Public WSDL for the GeoServices REST service catalog. It publishes document/literal SOAP 1.1 (`text/xml`) and SOAP 1.2 (`application/soap+xml`) bindings at the same externally resolved `/services` address. The bare site-root form returns the same document as the `wsdl` query flag, so desktop GIS client's site-root server connection resolves. |
| `POST /services` | Implemented | Supports `GetServiceDescriptions`, `GetServiceDescriptionsEx`, `GetFolders`, `GetMessageVersion`, `GetMessageFormats`, `GetTokenServiceURL`, and `RequiresTokens` for SOAP 1.1 and 1.2. Discovery uses the exact REST directory projection, including routability, RBAC, licensing, ImageServer availability, and public-origin resolution. `FeatureServer`, `MapServer`, `ImageServer`, `GPServer`, `VectorTileServer`, the configured anonymous `GeocodeServer`, and Enterprise `SceneServer` are eligible; other types are omitted. A disabled, missing, or failing geocoder provider is omitted without hiding other services. Every record carries `RestUrl`; ImageServer retains its implemented SOAP `Url`, while REST-only types use the REST handoff for both. `GetFolders` returns `"Utilities"` plus any configured service folders when at least one service is visible, and folder-scoped discovery returns the services in that folder. Denied-only discovery, `GetFolders` included, returns a SOAP fault with HTTP 401 (anonymous) or 403 (authenticated); malformed/unsupported requests return a version-matched sender/client fault. |
| `/rest/info` | Implemented | Returns `currentVersion: 10.8`, `owningSystemUrl`, `soapUrl`, `secureSoapUrl`, and live `authInfo` (`isTokenBasedSecurity` driven by `Authentication:PortalToken:Enabled`, plus `tokenServicesUrl` when enabled). |

Only `/rest/info` advertises the compatibility value `currentVersion: 10.8`.
The service catalog and service descriptors omit GeoServices REST server version fields; clients
that branch on those documents must treat the absence as "unknown", not as a version floor.

SOAP arguments on `POST /services` and the per-service GPServer and ImageServer SOAP
endpoints bind by local name. The unqualified arguments that desktop GIS clients and their Python geoprocessing APIs send
(`elementFormDefault="unqualified"`), arguments qualified with the operation's
namespace, and a default-namespace operation whose arguments inherit it are the
same request. A fault for an unrecognised argument names the element.

GPServer SOAP `GetJobStatus` accepts the optional `GetProgressMsg` hint that desktop GIS clients send
with XML boolean values (`true`, `false`, `1`, or `0`). It always returns the scalar
job status. A `true` hint is tolerated for client compatibility but does not inline
progress messages; clients retrieve those through `GetJobMessages`. Malformed,
duplicate, or nested values are rejected, and the hint is not accepted on other
job operations. This supports the observed desktop-client polling request without claiming
support for an undocumented progress-message response extension.

## Portal Sharing

GeoServices REST spec: GeoServices REST API - Users, groups, and items.

The read surface (`info`, `portals/self`, `community/self`, `search`, `content/items/*`)
and the whole community/sharing surface are gated by `Sharing:ReadSurface:Enabled` plus
the `identity.portal-sharing` entitlement - both return **404** when off. Token issuance
and the OAuth2 surface are gated by `Authentication:PortalToken:Enabled` plus the
`identity.portal-token` entitlement.

| Operation(s) | Status | Notes |
| --- | --- | --- |
| `generateToken` | Implemented | Opaque tokens consumable on `/rest/services/*`. |
| `info` | Implemented | Emits `isTokenBasedSecurity` from the live portal-token configuration plus a real `tokenServicesUrl`. `currentVersion`/`fullVersion` are deliberately omitted (policy) - an intentional divergence from the GeoServices REST document. |
| `portals/self` | Partial | `username` and `fullName` come from the caller's claims. `helperServices` advertises supported synchronous route, service-area, closest-facility, and OD-cost-matrix layers under the configured public URL. Unsupported helpers are omitted; provider failure is logged and leaves the helper block empty. The portal id, name, `portalName`, `isPortal`, and `role` are **hardcoded**; org settings, `urlKey`, `allSSL`, basemaps, and privileges are absent. Sufficient for client bootstrap, not for portal administration. |
| `community/self` | Partial | Returns `id`, `username`, `fullName`, and `groups` from claims and group membership; `role` is **hardcoded** `"org_user"` rather than derived from RBAC. `email`/`orgId`/`privileges` are not emitted. Anonymous callers receive HTTP 200 with GeoServices JSON error code `499`. |
| `search` | Partial | Honours `q`, `start`, `num` (capped at 100), `sortField` (title/created/modified/owner only) and `sortOrder`. The `q` grammar supports `type:`/`owner:`/`tags:`/`id:`/`title:` plus free text; unknown qualifiers **silently degrade to free text**, and boolean operators, wildcards, and ranges are unsupported. `bbox`, `filter`, `categories`, `countFields`, and `restrict` are ignored. The item universe is FeatureServer/MapServer/ImageServer graph services only. |
| `content/items/{id}`, `.../data` | Partial | Projects a graph service into a GeoServices REST item document; RBAC-correct (404 for unknown and hidden alike). `owner` falls back to a hardcoded value when unauthored; `numViews` is emitted, while `size`/`thumbnail`/`licenseInfo`/`ownerFolder`/`protected`/`appCategories` are absent. **`/data` currently returns the same item description document rather than the item's data payload** (web map JSON / file bytes) - a known divergence. |
| `content/items/{itemId}/share`, `.../unshare` | Partial | Validates a routable FeatureServer/MapServer/ImageServer item, its publisher or administrator, the tenant and eligible groups. Applied group audiences affect item discovery and underlying service reads; resource policy and scoped credentials still apply. Postgres persists audiences across replicas and restarts; profiles without a durable sharing binding return protocol error code 501 on mutation. `notSharedWith` reports rejected everyone/org or ineligible groups. `confirmItemControl`, bulk `items`, and folder remain unsupported. |
| `community/createGroup`, `groups/{id}`, `.../addUsers`, `.../removeUsers`, `.../delete` | Partial | Postgres persists tenant-bound groups and membership across replicas and restarts; profiles without a durable sharing binding return protocol error code 501 on mutation. Membership contributes to eligible item/service reads and removal revokes it on the next request. `createGroup` accepts `title`/`description`/`access`/`tags` and defaults an unknown `access` to private. `addUsers`/`removeUsers` take **subject IDs** (`NameIdentifier` / `sub`), not display names or email addresses; group management, member lists, a user's own groups, and shared reads all match on the subject ID. `addUsers`/`removeUsers` ignore `admins` and return `{success, groupId, members}` rather than GeoServices REST `notAdded`/`notRemoved`. Private-group existence is not leaked; the owner cannot be removed; owner-or-admin gated. |
| `oauth2/authorize`, `oauth2/callback` | Implemented (opt-in) | Authorization-code + PKCE bridge delegating the user leg to the operator's OIDC provider. Returns HTTP 200 with a GeoServices JSON error envelope (code 404) until an OIDC provider is configured, and **every `redirect_uri` is rejected until `Authentication:PortalToken:OAuth2:AllowedRedirectUris` is populated**. PKCE required by default. |
| `oauth2/token` | Implemented | `authorization_code` and `refresh_token` grants with rotating refresh tokens; Basic-auth client credentials accepted. POST only. The `client_credentials` grant is opt-in (default off, returns `unsupported_grant_type`), as is its IdP/OIDC federation. |
| `oauth2/introspect` | Implemented (off by default) | RFC 7662 over opaque, JWT, and refresh tokens, admin-authorized; returns HTTP 200 with a GeoServices JSON error envelope (code 404) when disabled. Emits `active`, `sub`, `username`, `scope`, `token_type`, `exp`; `client_id`, `iat`, `nbf`, `aud`, `iss`, `jti` are not emitted. |
| `oauth2/revoke` | Implemented | RFC 7009 for opaque, JWT, and refresh tokens; always returns 200 per section 2.2. |

## Related

- [Supported clients](clients.md) — which GeoServices REST clients are certified against this surface.
- [Run geoprocessing](../../guides/query-analyze/run-geoprocessing.md) and [authentication](../../guides/secure/authentication.md) — drill-downs for the services not detailed on this page.

Esri, ArcGIS, and the Esri product names used here are trademarks, registered trademarks, or service
marks of Esri in the United States and other countries. They identify the products Honua is compatible
with; Honua is not affiliated with, sponsored by, or endorsed by Esri.
