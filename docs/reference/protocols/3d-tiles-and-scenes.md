---
type: reference
title: "3D Tiles and scenes"
description: "Hosted OGC 3D Tiles serving, scene discovery, the admin scene registry, Enterprise CityGML and point-cloud ingest, and the I3S SceneServer adapter."
resource: "honua://capability/serve.3d-tiles-scene"
resources:
  - "honua://capability/serve.i3s-scene"
  - "honua://capability/serve.3d-geovolumes"
  - "honua://capability/scene.bim-ingest"
  - "honua://capability/scene.pointcloud-ingest"
---
# 3D Tiles and scenes

Honua hosts registered 3D scene datasets as OGC 3D Tiles (`tileset.json` + assets) for CesiumJS and `<honua-scene>` clients, with an SDK-facing discovery API, a GeoServices REST I3S SceneServer adapter, and an admin registry for dataset lifecycle.

**Edition and lifecycle:** Existing 3D Tiles serving, scene discovery, elevation, and generation from feature layers remain **Community**. Specialised CityGML/BIM and point-cloud ingest and I3S remain **Enterprise**. These 3D surfaces remain **Experimental in 2026.1**; edition does not imply GA or production support. See [commercial boundaries](../../concepts/editions-and-licensing.md#commercial-boundaries-for-20261).

## Enable the 3D surfaces

Every scene surface on this page is off by default. On a default install,
`/api/v1/capabilities/manifest` reports `reasonCode: experimental-disabled`,
all 3D scene HTTP routes (`/api/scenes*`, `/scenes/{sceneId}/*`,
`/api/v1/admin/scenes*`, `/api/v1/admin/scenes/ingest/{archive,model,citygml,pointcloud}`)
are not mapped and return HTTP `404` (gRPC returns `UNIMPLEMENTED`), and
`/rest/services/{sceneId}/SceneServer` falls through to a GeoServices HTTP
`200` `error.code=404` envelope. Turn on each experimental capability you need
with its environment variable, then restart the server:

| Capability key | Environment variable | Maps |
| --- | --- | --- |
| `scene.catalog` | `Capabilities__Experimental__scene.catalog__Enabled=true` | [Scene discovery](#scene-discovery-public-sdk-compatible) (`/api/scenes*`), the [admin scene registry](#scene-dataset-registry-admin) (`/api/v1/admin/scenes*` except generate, ingest, jobs and assets), gRPC `SceneService` |
| `serve.3d-tiles-scene` | `Capabilities__Experimental__serve.3d-tiles-scene__Enabled=true` | [Hosted 3D Tiles serving](#hosted-3d-tiles-serving) (`/scenes/{sceneId}/tileset.json`, assets, `access-envelope`, OpenUSD export), `POST /api/v1/admin/scenes/generate`, [archive and model import](#scene-import-admin-community) (`POST /api/v1/admin/scenes/ingest/{archive,model}`), gRPC `TileService` |
| `serve.i3s-scene` | `Capabilities__Experimental__serve.i3s-scene__Enabled=true` | I3S `SceneServer` routes under `/rest/services/{sceneId}/SceneServer` and the `/scenes/{sceneId}/SceneServer` alias |
| `serve.3d-geovolumes` | `Capabilities__Experimental__serve.3d-geovolumes__Enabled=true` | [OGC API - 3D GeoVolumes](#ogc-api---3d-geovolumes) (`/ogc/geovolumes*`) |
| `scene.bim-ingest` | `Capabilities__Experimental__scene.bim-ingest__Enabled=true` | `POST /api/v1/admin/scenes/ingest/citygml` |
| `scene.pointcloud-ingest` | `Capabilities__Experimental__scene.pointcloud-ingest__Enabled=true` | `POST /api/v1/admin/scenes/ingest/pointcloud` |

`Capabilities__Experimental__Enabled=true` turns on every experimental
capability at once, including ones outside 3D. Enabling a switch maps the
routes; it does not grant an edition. The Enterprise routes still return `402`
without their entitlement. The scene switches need a build that includes the scene
module (the default `all` protocol profile); a restricted protocol-profile
build refuses to start when one of them, or the global switch, is set. Elevation (REST elevation, sun-shadow and slice
routes, gRPC `ElevationService`) and Terrain-RGB tiles have no switch and are
always on. The [job status and asset lifecycle](#scene-jobs-and-asset-lifecycle-admin)
routes (`/api/v1/admin/scenes/jobs*`, `/api/v1/admin/scenes/assets*`) are mapped
when any of `serve.3d-tiles-scene`, `scene.bim-ingest` or
`scene.pointcloud-ingest` is on and the server uses PostgreSQL. The resolve responses return tileset URLs, so enable
`serve.3d-tiles-scene` together with `scene.catalog` for a scene that clients
can both discover and load.

## Scene discovery (public, SDK-compatible)

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/api/scenes` | List scenes visible to the caller. |
| GET | `/api/scenes/{sceneId}` | Scene metadata. |
| GET | `/api/scenes/{sceneId}/resolve` | Serving metadata including the tileset URL. |

## Hosted 3D Tiles serving

| Method | Path | Purpose |
| --- | --- | --- |
| GET, HEAD | `/scenes/{sceneId}/tileset.json` | Root 3D Tiles tileset document. |
| GET, HEAD | `/scenes/{sceneId}/{*assetPath}` | Tile content and sub-tileset assets. |
| POST | `/scenes/{sceneId}/access-envelope` | Issue an access envelope for protected scenes. |
| GET | `/scenes/{sceneId}/exports/openusd/stage.usda` | OpenUSD stage export. |
| GET | `/scenes/{sceneId}/SceneServer` | GeoServices REST I3S SceneServer document (Enterprise-gated). |
| GET | `/scenes/{sceneId}/SceneServer/layers/{layerId}` | I3S scene layer (Enterprise-gated). |

`{sceneId}` is the registered URL slug (`[a-z0-9-]{1,64}`). Protected datasets (`requiresAuth`) refuse anonymous access; caching follows the dataset's `cachePolicy` (`maxAgeSeconds` bounded to `[0, 86400]`, or `noStore`).

### Object storage delivery

When file storage is Amazon S3 or Azure Blob Storage, a published scene's assets are read from the object store one at a time. A new server task serves a deep tile without downloading the rest of the scene, and files left in the local `assetRoot` are not consulted. The SceneServer, the gRPC tile service and the OpenUSD export still read local files, so their first authorized request on a task downloads the whole scene.

The server always streams the bytes itself. It never redirects to the bucket or returns a presigned URL, so the scene's access policy applies to every request and no storage address reaches a client. Absolute URIs inside a tileset are served as they were published; a client must check every URI, and every redirect, against the access envelope's `assetScopes` before it sends the token.

| Request for a tile or tileset | Response |
| --- | --- |
| One byte range inside the asset | `206` with `Content-Range` |
| One byte range outside the asset | `416` with `Content-Range: bytes */<length>` |
| Several ranges, a malformed range, or an object-store range longer than `Scenes:ObjectOrigin:MaxRangeReadBytes` (16 MiB) | `200` with the whole asset |
| `If-Range` with an old or weak `ETag` | `200` with the whole asset |
| `If-None-Match` or `If-Modified-Since`, asset unchanged | `304` |
| No range | `200` with the whole asset, at any size |
| Object replaced while the server was reading it | `503` with `Retry-After` and `Cache-Control: no-store` |

Changing `assetRoot` through the admin API points the scene at files you manage, so the scene stops using its published objects.

Registered COPC scenes use `GET, HEAD /scenes/{sceneId}/copc`. GET accepts one
byte range: explicit (`bytes=0-511`), open-ended (`bytes=100-`), or suffix
(`bytes=-512`). The server resolves the range against the object length and
returns `206` only when the resulting byte count fits
`Scenes:ObjectOrigin:MaxRangeReadBytes`. Invalid, multiple, out-of-file, and
over-ceiling ranges return `416` with `Content-Range: bytes */<object length>`;
over-ceiling ranges are rejected before opening the body read. Open-ended and
suffix ranges must fit the same ceiling. Requests without an effective range
use `Scenes:ObjectOrigin:MaxCopcFullResponseBytes` and return `413` when the
whole object exceeds that limit.

The I3S adapter derives descriptors, node pages, geometry, scalar attributes,
statistics, materials, and available PNG/JPEG textures from persisted B3DM/GLB
mesh content under both the canonical `/rest/services/{sceneId}/SceneServer/...`
family and the `/scenes` alias. Each advertised mesh resource belongs to the
same validated source revision. Malformed assets or unsupported mesh encodings
make that revision unavailable; the descriptor does not advertise resources
that cannot be decoded. This remains Experimental, and source implementation
does not establish stock GeoServices REST certification. Once opted in via
`Capabilities:Experimental`, all shipped I3S routes require the Enterprise
`serve.i3s-scene` entitlement and return HTTP `402` when it is unavailable
(without the experimental switch, `/scenes/{sceneId}/SceneServer` returns HTTP
`404` and `/rest/services/{sceneId}/SceneServer` falls through to a GeoServices
HTTP `200` `error.code=404` envelope).

The serving LOD conversion uses a 16-pixel screen-space error target and the
enclosing sphere of each actual mesh subtree: `lodThreshold = pi * (radius *
16 / geometricError)^2`, in projected square pixels. Multi-material leaves
are supported; multi-material replacement parents with refinement children
must be baked into compatible LOD meshes before publication. Additive parent
content remains in a persistent sibling branch; added content can appear
earlier at distance than a 3D Tiles client's SSE traversal. Scalar metadata
normalization, scale/offset, noData/default declarations and reflective mesh
transforms must be baked before publication; this adapter rejects them rather
than silently changing values or winding.

### I3S limits

A scene is served as I3S only when its tiles are triangle meshes within these limits. A
vertex counts once for each triangle that uses it, and detail levels count too.

| Limit | Value |
| --- | --- |
| Vertices in one tile | 250,000 |
| Vertices in one scene | 500,000 |
| Bytes in one scene, both its files and the I3S data built from them | 64 MiB |
| Tileset nodes in one scene | 4,096 |
| JSON names, values and brackets in the tilesets of one scene | 2,000,000 |

An extruded building with a square footprint has 36 vertices. Generation splits a polygon
layer into several tiles when one tile would pass the limit, so up to about 12,000 such
buildings fit in one scene. Publish a larger layer as several scenes. A single polygon over the
tile limit cannot be split.

For a scene outside these limits, or one with point or line geometry, the layer document has
no `nodePages`, its `description` gives the reason, and requests for node pages, geometry,
attributes, statistics and textures return `404` with the same reason. While `serve.i3s-scene`
is on, `POST /api/v1/admin/scenes/generate` also returns the reason in `warnings`. The 3D Tiles
of the scene are served as usual.

> Open `https://server.example.com/api/scenes/downtown/resolve`, `https://server.example.com/scenes/downtown/tileset.json` in a browser.

## Scene dataset registry (admin)

All routes require admin authorization and return `application/problem+json` errors.

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/api/v1/admin/scenes` | List active datasets (`?includeInactive=true` for all). |
| POST | `/api/v1/admin/scenes` | Register a dataset; returns `201` with the full record. |
| GET | `/api/v1/admin/scenes/{id}` | Get by `datasetId` (Guid primary key). |
| PUT | `/api/v1/admin/scenes/{id}` | Partial update; omitted/null fields keep current values, `clear*` sentinels clear nullable fields; `revision` increments. Changing `assetRoot` to another directory serves that directory as it is and detaches the published copy in object storage, so every node must be able to read the new directory. |
| DELETE | `/api/v1/admin/scenes/{id}` | Soft-deactivate (status `inactive`); returns `204`. The record stays; the background sweep deletes the scene's published files from object storage. |
| GET | `/api/v1/admin/scenes/{id}/resolve` | Serving metadata plus CesiumJS / `<honua-scene>` embed snippets. |
| POST | `/api/v1/admin/scenes/generate` | Run the 3D Tiles generation pipeline; auto-registers the produced tileset. |

Key record fields: `id` (URL slug), `name` (globally unique), `assetRoot` (server-side directory; traversal and shell metacharacters rejected), `tilesetFileName` (default `tileset.json`), `datasetType` (`hosted_tiles` or `terrain`), `extent` (WGS 84 bbox, all four bounds or none), `crs`, `cachePolicy`, `requiresAuth`/`isPublic` (exactly one true), `allowedRoles`, `status`, `revision`.

`extent` holds `xMin`, `yMin`, `xMax` and `yMax` in WGS84 degrees, and optionally `zMin`
and `zMax` in metres above the WGS84 ellipsoid; send both heights or neither. An update
replaces the whole extent, so an update that sends an extent without heights clears them.

In the authorized [API explorer](../openapi-and-explorer.md), run `POST /api/v1/admin/scenes` with `{"id":"downtown","name":"Downtown massing model","assetRoot":"/data/scenes/downtown","isPublic":true}`.

## Scene import (admin, Community)

These routes import an already-built 3D asset as a hosted 3D Tiles scene, register it in the scene dataset registry, and return `201` with the scene id, tileset URL and I3S URL. They need `serve.3d-tiles-scene` on a PostgreSQL-backed server (HTTP `404` otherwise) and admin authorization; they are not edition-gated. Both accept `multipart/form-data` with a `file` field or, for a file sent in an upload session, a [`stagedReference`](#scene-files-from-an-upload-session) field. A scene id or display name that is already registered returns `409`.

| Method | Path | Source → output | Upload limit |
| --- | --- | --- | --- |
| POST | `/api/v1/admin/scenes/ingest/archive` | Pre-tiled 3D Tiles ZIP or 3TZ archive → hosted 3D Tiles tileset | 256 MiB |
| POST | `/api/v1/admin/scenes/ingest/model` | Georeferenced GLB, embedded glTF or OBJ model → 3D Tiles 1.1 tileset | 128 MiB |

Common form fields: `file` or `stagedReference` (exactly one), `sceneId` (optional URL slug; derived when omitted), `displayName`, `description`, `editionGate`, `cacheMaxAgeSeconds`, `requiresAuth`. The archive route also takes `tilesetFileName` (default `tileset.json`). An archive is rejected with `400` above 128 MiB for one entry, path depth 32 or relative paths over 512 characters. An archive that declares more content or entries than the [scene output limit](#scene-limits-and-usage) allows is rejected with `413` before any file is written.

The model route places the model with `longitude` and `latitude` (required, degrees), and optional `height` (metres, default `0`), `headingDegrees`, `pitchDegrees`, `rollDegrees` (default `0`), and `scale` or per-axis `scaleX`/`scaleY`/`scaleZ` (default `1`).

## Scene ingest (admin, Enterprise)

Ingest endpoints convert a source document into a deterministic 3D Tiles tileset, register it in the scene dataset registry, and return the servable tileset URL. Once opted in via `Capabilities:Experimental` (`scene.bim-ingest` / `scene.pointcloud-ingest`; HTTP `404` otherwise), all routes require admin authorization, are gated by an Enterprise entitlement (a `402` upgrade response otherwise), and accept `multipart/form-data` with a `file` or [`stagedReference`](#scene-files-from-an-upload-session) field. Geographic, uncompressed LAS and CityGML conversion is managed in-process; compressed or projected point clouds use the configured out-of-process `pcloud.translate` worker. The tileset is materialised inline and promoted atomically to its asset root.

| Method | Path | Source → output | Entitlement |
| --- | --- | --- | --- |
| POST | `/api/v1/admin/scenes/ingest/citygml` | CityGML building model → Building Scene Layer (`.glb`) tileset | `scene.bim-ingest` |
| POST | `/api/v1/admin/scenes/ingest/pointcloud` | LAS point cloud → 3D Tiles point (`.pnts`) quadtree | `scene.pointcloud-ingest` |

Common form fields: `file` or `stagedReference` (exactly one), `sceneId` (optional URL slug; derived when omitted), `displayName`, `description`, `editionGate`, `cacheMaxAgeSeconds`, `requiresAuth`.

### Point cloud (`/pointcloud`)

Decodes a LAS point cloud into a quadtree of `.pnts` tiles plus `tileset.json`, preserving per-point **classification**, **intensity**, and **RGB**. Output is byte-stable for identical input.

- **Supported formats:** uncompressed ASPRS **LAS** 1.1–1.4, point data record formats 0, 1, 2, 3, 6, 7, 8. Compressed **LAZ** and **COPC**, plus projected-CRS LAS, dispatch through the configured `pcloud.translate` geoprocessing worker and then enter the managed tiler. When no decompressor/worker is registered, the request fails explicitly with `400`; Honua never treats compressed bytes as LAS.
- **CRS:** geographic source coordinates (EPSG:4326 / 4979 / OGC CRS84) enter the managed tiler directly. Axis order is selected by the optional `sourceCrsAxisOrder` field (`lonlat` default, or `latlon`). Provide projected input's EPSG identifier in `sourceEpsg`; Honua dispatches it through `pcloud.translate` for reprojection before managed tiling, or returns `400` when no worker is available. A LAS sent without `sourceEpsg` whose coordinates fall outside longitude -180..180 or latitude -90..90 is rejected with `400` (`SCENE_LAYER_CRS_UNKNOWN`) before any tiles are stored.
- **Limits:** upload capped at 256 MiB; the point count in the file header, for tiled and direct COPC output alike, is checked against the [point limit](#scene-limits-and-usage) before any point is read. Per-tile point budget and LOD depth follow the shared `SceneGeneration` tiling options.

Run `POST /api/v1/admin/scenes/ingest/pointcloud` with form values `file=cloud.las`, `sceneId=lidar-survey`, and `sourceCrsAxisOrder=lonlat`. Success returns `201` with the scene id and tileset URL.

The registered tileset serves through the standard [hosted serving](#hosted-3d-tiles-serving) routes and loads in CesiumJS like any other point tileset.

### Scene files from an upload session

Send a large or interruptible file in a [resumable upload session](../admin-api/imports-and-jobs.md#resumable-upload-sessions) first, then pass the `reference` it returns as the `stagedReference` form field in place of `file`. Every import and ingest route above accepts it, with the same upload limits; the file name given to the session is used where the format depends on it.

Only the caller who uploaded the file can use its reference; to any other administrator it does not exist (`404`, `upload.not_found`). An expired upload returns `410` (`upload.expired`). The job holds the upload until it succeeds, fails or is cancelled, so an upload that expires while its job waits or runs is kept until the job ends. The scene job stores only the reference, which its status shows as `sourceReference`; a compressed or projected point cloud is still passed by content to the worker that converts it. The same upload can be used again until it expires.

### Experimental asynchronous scene jobs

Scene generation and ingest return their results synchronously by default.
Setting `SceneGeneration__EnableExperimentalAsyncJobs=true` on the server enables
the experimental async preference and the admin job status routes. Request
async with `async=true` (query string or form field) or a
`Prefer: respond-async` header; the server returns `202` with the job id and a
`Location` header naming its status URL. With the setting disabled, explicit
async requests and the job status routes return HTTP 503.

The experimental queue is bounded by the [scene limits](#scene-limits-and-usage). A
full queue returns HTTP 429 with `Retry-After: 5`. A queued job that a limit stops
ends as `failed`, with the limit's code in `errorCode` and its values in `limit`. Poll the instance that accepted the job. Restarting
that instance loses accepted jobs and their status. Shared job
status across replicas and idempotent async submission remain future work.

## Scene jobs and asset lifecycle (admin)

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/api/v1/admin/scenes/jobs` | List asynchronous generation and ingest jobs on this instance (`503` when async jobs are disabled). |
| GET | `/api/v1/admin/scenes/jobs/{jobId}` | One job's status (`404` when this instance does not know it). |
| GET | `/api/v1/admin/scenes/assets` | Lifecycle view of each scene, combining registry state with its latest job. |
| GET | `/api/v1/admin/scenes/assets/{sceneId}` | One scene's lifecycle view (`404` when unknown). |
| GET | `/api/v1/admin/scenes/usage` | Scene limits, capacity in use and stored scene bytes for the deployment. |

A lifecycle view reports the scene id and dataset id, source kind, lifecycle and job status, latest job id, published revision, tileset and I3S URLs, byte size and file count, warnings, access flags, CRS, extent and timestamps.

## Scene limits and usage

Every scene generation, import and ingest passes the same limits, whether it runs
synchronously or as a job. Each setting below goes under `SceneGeneration__Budgets__`,
for example `SceneGeneration__Budgets__MaxStoredBytes=107374182400`. The server does
not start with a limit that is zero or negative.

| Setting | Default | Applies to | Response when reached |
| --- | --- | --- | --- |
| `MaxOutputBytes` | 512 MiB | Files one job stores | `413` `SCENE_OUTPUT_LIMIT_EXCEEDED` |
| `MaxOutputObjects` | 10,000 | Files one job stores | `413` `SCENE_OUTPUT_LIMIT_EXCEEDED` |
| `MaxPointCount` | 250,000,000 | Points in one point cloud | `413` `SCENE_POINT_LIMIT_EXCEEDED` |
| `MaxPreparationDuration` | `00:15:00` | Reading an upload and decompressing it, one second to one day | `422` `SCENE_DURATION_LIMIT_EXCEEDED` |
| `MaxJobDuration` | `00:30:00` | Run time of one job, one second to one day | `422` `SCENE_DURATION_LIMIT_EXCEEDED` |
| `MaxRunningJobs` | 4 | Queued jobs running at once on one instance | The job waits |
| `MaxAdmittedJobs` | 8 | Jobs queued and running on one instance | `429` `SCENE_CAPACITY_EXHAUSTED` |
| `MaxAdmittedBytes` | 512 MiB | Source bytes of those jobs | `429` `SCENE_CAPACITY_EXHAUSTED` |
| `MaxDeploymentJobs` | 32 | Jobs queued and running on all instances | `429` `SCENE_CAPACITY_EXHAUSTED` |
| `MaxDeploymentInFlightBytes` | 2 GiB | Source bytes of those jobs | `429` `SCENE_CAPACITY_EXHAUSTED` |
| `MaxStoredBytes` | No limit | Stored scene bytes for the deployment | `507` `SCENE_STORAGE_EXHAUSTED` |

A file over its route's upload limit returns `413` with `SCENE_SOURCE_TOO_LARGE`. So does
a source larger than all of `MaxAdmittedBytes` or `MaxDeploymentInFlightBytes`, because no
retry could admit it. `MaxOutputBytes` and `MaxOutputObjects` are also the only total limits
on an imported archive; each folder entry in the archive counts as one file.
A request that declares a body far above the limit is refused earlier, by the
server's general request size check, with a plain `413`.

A limit response is a problem document with `code`, `retryable` and `limit`, where
`limit` holds `name`, `scope` (`request`, `job`, `instance` or `deployment`), `maximum`
and, when it is known, `requested`. Only `429` is retryable; it carries `Retry-After`.
Capacity is checked against the declared upload size before the body is read, and
again with the size of the staged file when the request names one. An
upload without a `Content-Length` reserves, and may not exceed, the smallest of its route's
upload limit, `MaxAdmittedBytes` and `MaxDeploymentInFlightBytes`.

A time limit takes effect when the job next checks for cancellation. Conversion checks
between points, surfaces and tiles, but the step that encodes one tile is not interrupted,
so a job can run past its limit by the time that step takes. If the database that records scene jobs is unavailable, new scene
jobs return `503`.

The usage route reports `limits`, `inFlight` and `storage`. Stored bytes fall into four
groups, and a retried, cancelled or crashed job is never counted twice:

| Group | Meaning | Counts towards `MaxStoredBytes` |
| --- | --- | --- |
| `active` | Output of scenes that are being served | Yes |
| `superseded` | Output of scenes that were deactivated or moved to other assets, until the background sweep deletes it | Yes |
| `abandoned` | Output that a job reserved and may have left behind when it stopped | Yes |
| `reclaimed` | Output that is no longer in storage, or was never written | No |

`unmeteredScenes` counts registered scenes whose size the server does not know, such
as scenes registered from an existing asset root. In an object store, a background sweep
deletes output that no scene serves, a deactivated scene's included (see
[scene output storage](../../guides/publish/publish-3d-scenes.md#scene-output-storage)). A deployment that reaches `MaxStoredBytes` with only
served output needs a higher limit before it can publish again.

Scene metrics use only the fixed labels `source_kind`, `outcome`, `limit` and `state`:
`honua_scene_limit_rejections_total`, `honua_scene_jobs_finished_total`,
`honua_scene_job_duration_ms`, `honua_scene_job_staged_bytes`,
`honua_scene_source_bytes_total`, `honua_scene_published_bytes_total`,
`honua_scene_published_objects_total`, `honua_scene_stored_bytes` and
`honua_scene_stored_scenes`. The last two report the deployment's stored output by `state`
(`active`, `superseded`, `abandoned` or `in_flight`). Every instance samples them once a
minute, so do not add them up across instances. They are missing while the usage cannot be
read. These are operating measurements, not billing records.

## gRPC scene access

`SceneService`, `TileService`, and `ElevationService` expose the same scene/tile/elevation reads over gRPC — see [gRPC](grpc.md). `SceneService` needs `scene.catalog` and `TileService` needs `serve.3d-tiles-scene` ([enable the 3D surfaces](#enable-the-3d-surfaces)); `ElevationService` is always on.

## OGC API - 3D GeoVolumes

**Experimental.** This surface lets an OGC client discover published 3D scenes and
follow links to the 3D Tiles and I3S routes on this page. It is a read-only view of the
same scene registry: it stores nothing and serves no 3D content itself.

It follows OGC 22-029, *OGC API - 3D GeoVolumes*, edition 1.0.0, in the candidate
draft text dated 2026-09-30. That document is not an adopted OGC Standard, so paths,
link relations and conformance URIs here can change with it.

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/ogc/geovolumes` | Landing page. |
| GET | `/ogc/geovolumes/openapi.json` | API definition. |
| GET | `/ogc/geovolumes/conformance` | Conformance classes in effect. |
| GET | `/ogc/geovolumes/collections` | 3D GeoVolumes the caller can read. Parameters: `bbox` (4 or 6 numbers), `limit`, `offset`, `f`. |
| GET | `/ogc/geovolumes/collections/{collectionId}` | One 3D GeoVolume. The collection id is the scene id. |

The draft defines its resources as `/collections` under an API root. Honua publishes
each OGC API family under its own root, `/ogc/{family}`, so the root here is
`/ogc/geovolumes`. This keeps the draft's relative paths intact and keeps scenes out of
the feature collections at `/ogc/features/collections`.

### Which scenes appear

A scene appears when the caller can read it, its edition gate is met, and both of these
are true:

- It has a horizontal extent and both heights. The draft requires a three-dimensional
  bounding box, so Honua omits a scene without heights instead of guessing them.
- At least one representation can be served to this caller: 3D Tiles while
  `serve.3d-tiles-scene` is on, or I3S while `serve.i3s-scene` is on and entitled.

Terrain and COPC datasets, and scenes defined only in configuration, do not appear.
Requesting an omitted scene by id returns `404`; a scene that needs sign-in or another
role returns `401` or `403`.

Publishing from a Layer, CityGML, a model or a point cloud records the heights. An
archive import takes them from the root tile's bounding volume (`region`, or a `box` or
`sphere` placed on the globe). Scenes published or imported before heights were recorded
appear after you publish them again or set `extent.zMin` and `extent.zMax` in the
[scene registry](#scene-dataset-registry-admin). Set them the same way for an archive whose
root bounding volume gives no geographic extent.

The listing reads the registry and does not open scene files. A scene whose files are
missing or damaged can therefore be listed while its tileset link fails.

### GeoVolumes conformance

| Conformance class | Claimed |
| --- | --- |
| `core` | While 3D Tiles or I3S can be served |
| `3d-tiles` | While `serve.3d-tiles-scene` is on |
| `i3s` | No. The draft requires a vendor-specific I3S media type on the content, and SceneServer answers `application/json`. The link is still provided and carries the draft's type. |
| `2dtms-tiles`, `batched-3d-models-tiles`, `point-tiles`, OpenAPI 3.0 | No |

These claims are covered by Honua's own tests. No OGC compliance test suite has been run
against this surface.

## Conformance

Hosted tilesets follow the OGC 3D Tiles 1.x content format; the serving routes themselves are Honua surfaces and not CITE-covered. I3S SceneServer is a GeoServices REST-compatibility adapter (Enterprise-gated). OGC API - 3D GeoVolumes follows a candidate draft, and its claimed classes are listed [above](#geovolumes-conformance). Standards status: [API standards summary](../compatibility/ogc-conformance.md).

## Capability truth table

The routes stay shipped, but the 2026.1 release claim defers the 3D slice to 2027.1;
this table records runtime truth without promoting it. The six scene
capabilities also need their [experimental switch](#enable-the-3d-surfaces);
without it their routes return `404` whatever the edition.

| Capability key | Edition | Route/surface | Unlicensed result |
|---|---|---|---|
| `serve.3d-tiles-scene` | Community | `/scenes/{sceneId}/tileset.json` and assets; archive and model import | Not edition-gated (experimental switch required) |
| `serve.i3s-scene` | Enterprise | Canonical and alias `SceneServer` descriptors and persisted node geometry/attribute/texture/statistics resources | `402` |
| `serve.3d-geovolumes` | Community | `/ogc/geovolumes*` | Not edition-gated (experimental switch required); the I3S link is omitted without the Enterprise entitlement |
| `scene.catalog` | Community | `/api/scenes*` | Not edition-gated (experimental switch required) |
| `scene.bim-ingest` | Enterprise | `/api/v1/admin/scenes/ingest/citygml` | `402` entitlement response |
| `scene.pointcloud-ingest` | Enterprise | `/api/v1/admin/scenes/ingest/pointcloud` | `402` entitlement response |
| `serve.elevation` | Community | Elevation profile/value routes | Not edition-gated |
| `raster.terrain-rgb` | Community | Terrain-RGB tiles | Not edition-gated |

## Guides that use this

- [Publish 3D scenes](../../guides/publish/publish-3d-scenes.md) — generation, extrusion, hosting, and CesiumJS rendering.
- [Publish terrain and elevation](../../guides/publish/publish-terrain-and-elevation.md)
