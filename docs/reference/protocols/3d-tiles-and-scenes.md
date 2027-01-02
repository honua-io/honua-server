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

### Boundaries: product limits, deployment configuration, observed evidence, and commercial metering

Keep these four categories separate when operating or qualifying 3D scenes:

| Category | What it defines | Source of truth |
| --- | --- | --- |
| **Product limits** | Hard format, safety, and protocol ceilings enforced by the server regardless of hardware (for example: 128 MiB single archive entry, archive path depth 32, 200x compression-ratio guard, 50,000,000 generated vertices per layer, 64-character scene ID, `[0, 86400]` cache max-age, and the [I3S limits](#i3s-limits)). | Server code and this reference page |
| **Deployment configuration** | Operator-tuned capacity budgets (`SceneGeneration__Budgets__*`, `Scenes__ObjectOrigin__*`) that match a deployment's CPU, memory, scratch disk, and object-store headroom. | Runtime environment variables and `GET /api/v1/admin/scenes/usage` |
| **Observed evidence** | Empirical latency, throughput, memory, scratch, read-amplification, cache-hit, and teardown measurements collected at immutable server and client revisions against deterministic corpora. Release budgets in `eng/telemetry/scene-slo-scenarios.v1.json` are qualification **targets**, not performance claims, until matching receipts exist. | Live-cluster receipts archived in `honua-io/honua-release#1801` |
| **Commercial metering** | Future pricing, invoice reconciliation, or marketplace usage reporting. Out of scope for runtime scene metrics and `GET /api/v1/admin/scenes/usage`; operational counters are not billing records. | Commercial edition policy (`docs/concepts/editions-and-licensing.md`) |

### Scene metrics and Grafana dashboard

All scene Prometheus metrics export under the `honua_scene_*` prefix with `unit: null` so OpenTelemetry never appends unit suffixes to series names. Every label value comes from a closed enum — scene IDs, tenant IDs, asset paths, access tokens, signed URLs, and caller inputs never appear as metric labels. Detailed identities live only in authorized audit and application logs.

| Series | Type | Closed-enum labels | What it measures |
| --- | --- | --- | --- |
| `honua_scene_limit_rejections_total` | Counter | `source_kind`, `limit` | Requests and jobs refused or stopped by a budget |
| `honua_scene_jobs_finished_total` | Counter | `source_kind`, `outcome` | Completed jobs (`published`, `failed`, `limit_exceeded`, `cancelled`) |
| `honua_scene_job_duration_ms` | Histogram | `source_kind`, `outcome` | Job wall-clock run time in milliseconds (excluding queue wait) |
| `honua_scene_job_staged_bytes` | Histogram | `source_kind` | Final staged output tree size in bytes |
| `honua_scene_job_peak_scratch_bytes` | Histogram | `source_kind` | Peak staging/scratch directory size in bytes during publish or import |
| `honua_scene_validation_total` | Counter | `source_kind`, `outcome` | Validation runs (`valid`, `invalid`) |
| `honua_scene_validation_duration_ms` | Histogram | `source_kind`, `outcome` | Wall-clock validation duration in milliseconds |
| `honua_scene_tiling_cpu_ms` | Histogram | `source_kind` | Process CPU time spent tiling/normalizing geometry or point clouds in milliseconds |
| `honua_scene_source_bytes_total` | Counter | `source_kind` | Source bytes handed to jobs that started |
| `honua_scene_published_bytes_total` | Counter | `source_kind` | Published output bytes written |
| `honua_scene_published_objects_total` | Counter | `source_kind` | Published output object count |
| `honua_scene_stored_bytes` | Gauge | `state` | Deployment-wide stored bytes (`active`, `superseded`, `abandoned`, `in_flight`) |
| `honua_scene_stored_scenes` | Gauge | `state` | Deployment-wide revision counts (`active`, `superseded`, `abandoned`, `in_flight`) |
| `honua_scene_origin_requests_total` | Counter | `origin`, `operation`, `outcome` | Origin storage calls (`local` or `object_store`; `metadata`, `read`, `range_read`, `hydrate`, `upload`, `delete`) |
| `honua_scene_origin_bytes_total` | Counter | `origin`, `operation`, `outcome` | Origin bytes read or written (includes seek-skip bytes for read amplification) |
| `honua_scene_egress_bytes_total` | Counter | `surface`, `access_tier` | Response bytes sent (`tileset`, `asset`, `copc`, `openusd`, `i3s`, `geovolumes`, `terrain`; `public` or `protected`) |
| `honua_scene_cache_responses_total` | Counter | `surface`, `cache_outcome` | Serving and `hydration` cache outcomes (`hit`, `miss`, `not_modified`, `bypass`) |

Every instance samples `honua_scene_stored_bytes` and `honua_scene_stored_scenes` from the shared PostgreSQL ledger once per minute, so always aggregate them across replicas with `max(...) by (state)` — never `sum(...)`. They disappear while the ledger cannot be read so stale values never mask an outage.

Provision [`docker/monitoring/grafana/dashboards/honua-scene-operations.json`](../../../docker/monitoring/grafana/dashboards/honua-scene-operations.json) in Grafana to view storage reconciliation, job throughput, validation latency, tiling CPU, peak scratch, origin read amplification, egress, and cache health on one board.

## Release SLO scenarios and evidence

`eng/telemetry/scene-slo-scenarios.v1.json` defines the seven release qualification scenarios, their deterministic corpora, and target budgets across the required `local` and `s3` profiles (the independent Azure storage evidence cell is tracked separately in `#3456`). Live-cluster execution receipts are recorded in `honua-io/honua-release#1801`.

| Scenario ID | Surface / pipeline | Deterministic corpus | Throughput unit |
| --- | --- | --- | --- |
| `existing_tileset_import` | `POST /api/v1/admin/scenes/ingest/archive` | `scene-corpus-archive-v1` (`fixture-tileset` + `downtown-honolulu`) | `bytes_per_second` |
| `feature_to_3d_tiles` | `POST /api/v1/admin/scenes/generate` | `scene-corpus-feature-layer-v1` (seeded PostGIS extruded footprints) | `features_per_second` |
| `point_cloud_publish` | `POST /api/v1/admin/scenes/ingest/pointcloud` + `/copc` | `scene-corpus-pointcloud-v1` (LAS grid + `genuine-7.copc.laz`) | `points_per_second` |
| `model_tiling` | `POST /api/v1/admin/scenes/ingest/model` | `scene-corpus-model-v1` (`i3s-production` GLB meshes) | `bytes_per_second` |
| `public_protected_first_render` | `/api/scenes/{id}/resolve`, `/access-envelope`, `/tileset.json` | `scene-corpus-first-render-v1` (public + protected `downtown-honolulu`) | `requests_per_second` |
| `deep_nested_traversal` | `/scenes/{id}/tileset.json` -> nested sub-tilesets & leaf assets | `scene-corpus-deep-traversal-v1` (depth-6 hierarchy) | `requests_per_second` |
| `quantized_mesh_terrain` | `/terrain/{datasetId}/layer.json` + `.terrain` tiles | `scene-corpus-quantized-mesh-v1` (WGS-84 elevation GeoTIFF pyramid) | `requests_per_second` |

Every scenario records and grades twelve fail-closed dimensions against its profile target: `p50LatencyMs`, `p95LatencyMs`, `p99LatencyMs`, `firstByteMs`, `firstRenderMs`, `throughput`, `peakMemoryBytes`, `peakScratchBytes`, `readAmplificationRatio`, `cacheHitRatio`, `errorRate`, and `teardownSeconds`. Every receipt also pins immutable provenance (`serverRevision`, `serverImageDigest`, `clientRevision`, `corpusDigest`, `profile`, `topology`, and UTC `startedAt`/`endedAt`).

Validate the contract, generate an observations template, record a receipt, and re-verify an existing receipt with `scripts/qualification/record_scene_slo_evidence.py` (which fails closed on any missing scenario, missing/null measurement, malformed provenance, or budget breach):

```bash
python3 scripts/qualification/record_scene_slo_evidence.py validate-contract
python3 scripts/qualification/record_scene_slo_evidence.py init-template --profile s3 --topology multi_replica --out /tmp/scene-slo-obs.json
python3 scripts/qualification/record_scene_slo_evidence.py record --observations /tmp/scene-slo-obs.json --out /tmp/scene-slo-receipt.json
python3 scripts/qualification/record_scene_slo_evidence.py check --evidence /tmp/scene-slo-receipt.json
```

## Capacity guidance

Use the sizing baselines below as starting deployment configuration, then tune against your own observed `honua-scene-operations.json` metrics and SLO receipts.

### Single-node deployment (local disk + PostgreSQL)

Best suited for development, staging, or single-instance production where `SceneGeneration__OutputRoot` sits on a dedicated persistent volume (never an ephemeral container root filesystem).

- **Scratch and volume sizing:** Reserve at least `2.5 × MaxAdmittedBytes + MaxRunningJobs × MaxOutputBytes` of free scratch space in addition to active stored scene bytes so concurrent jobs can unpack archives, stage tiles, and promote atomically without exhausting disk.
- **CPU and memory:** Allocate at least 4 vCPU and 8 GiB RAM before running concurrent point-cloud or extruded feature-layer tiling. Keep `MaxRunningJobs` at or below `floor(vCPU / 2)` so serving traffic retains CPU headroom during tiling bursts.
- **Recommended baseline (`4 vCPU / 8 GiB RAM`, 100 GiB scene volume):**

```bash
SceneGeneration__OutputRoot=/var/lib/honua/storage/scenes-generated
SceneGeneration__Budgets__MaxRunningJobs=2
SceneGeneration__Budgets__MaxAdmittedJobs=4
SceneGeneration__Budgets__MaxAdmittedBytes=268435456
SceneGeneration__Budgets__MaxDeploymentJobs=4
SceneGeneration__Budgets__MaxDeploymentInFlightBytes=536870912
SceneGeneration__Budgets__MaxOutputBytes=536870912
SceneGeneration__Budgets__MaxOutputObjects=10000
SceneGeneration__Budgets__MaxStoredBytes=85899345920
Scenes__ObjectOrigin__MaxRangeReadBytes=16777216
Scenes__ObjectOrigin__MaxCopcFullResponseBytes=33554432
```

### Horizontally scaled multi-replica deployment (shared PostgreSQL + object storage + CDN)

For multiple replicas behind a load balancer, configure shared S3-compatible or Azure Blob storage alongside a shared PostgreSQL system database and place a CDN in front of public `/scenes/*` routes.

- **Direct object-origin streaming:** 3D Tiles (`/scenes/{sceneId}/tileset.json`, `/scenes/{sceneId}/{*assetPath}`) and COPC (`/scenes/{sceneId}/copc`) stream directly from object storage per request without hydrating the full scene tree on each replica, keeping read amplification near `1.0`.
- **Local hydration budget:** I3S `SceneServer`, gRPC `TileService`, and OpenUSD stage export hydrate the full scene locally on first authorized read. Size each replica's local `SceneGeneration__OutputRoot` volume to hold concurrent publish scratch (`MaxRunningJobs × MaxOutputBytes`) plus the working set of hydrated I3S/OpenUSD scenes, and monitor `honua_scene_cache_responses_total{surface="hydration"}` and `honua_scene_origin_bytes_total{operation="hydrate"}`.
- **Shared ledger quotas:** `MaxDeploymentJobs`, `MaxDeploymentInFlightBytes`, and `MaxStoredBytes` coordinate across all replicas through PostgreSQL. Set per-replica `MaxRunningJobs` and `MaxAdmittedBytes` to protect each container's CPU/RAM, and set deployment-wide ceilings to bound shared object-store growth and PostgreSQL load.
- **Recommended baseline (`N = 4` replicas, `4 vCPU / 8 GiB RAM` each, shared S3 + CDN):**

```bash
SceneGeneration__OutputRoot=/var/lib/honua/storage/scenes-generated
SceneGeneration__Budgets__MaxRunningJobs=2
SceneGeneration__Budgets__MaxAdmittedJobs=4
SceneGeneration__Budgets__MaxAdmittedBytes=536870912
SceneGeneration__Budgets__MaxDeploymentJobs=16
SceneGeneration__Budgets__MaxDeploymentInFlightBytes=2147483648
SceneGeneration__Budgets__MaxOutputBytes=536870912
SceneGeneration__Budgets__MaxOutputObjects=10000
SceneGeneration__Budgets__MaxStoredBytes=536870912000
Scenes__ObjectOrigin__MaxRangeReadBytes=16777216
Scenes__ObjectOrigin__MaxCopcFullResponseBytes=33554432
```

See [Scale and tune performance](../../guides/deploy/scaling-and-performance.md#3d-scene-capacity-and-scaling) for database connection-pool sizing across replicas and container GC defaults.

## gRPC scene access

`SceneService` (`ListScenes`, `GetScene`, `ResolveScene`), `TileService` (`GetTile`, `StreamTiles`), and `ElevationService` (`GetElevation`, `GetElevationProfile`) expose the same scene/tile/elevation reads over gRPC — see [gRPC](grpc.md) and [3D in Honua](../../guides/3d-in-honua.md#5-grpc-geospatialv1). `SceneService` needs `scene.catalog` and `TileService` needs `serve.3d-tiles-scene` ([enable the 3D surfaces](#enable-the-3d-surfaces)); `ElevationService` is always on.

`TileService` cannot send a tile's `transform`. A scene that positions any tile with one, in the main tileset or in a
nested tileset, is refused with `FAILED_PRECONDITION` and a message that names the tile. Read such a scene over HTTP,
which serves the original files. Scenes made from an imported model are positioned this way.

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
| `raster.terrain-rgb` | Community | Terrain-RGB tiles (`/terrain/{datasetId}/tile.json`, `.png`) | Not edition-gated |
| `serve.terrain-quantized-mesh` | Community | Quantized-mesh terrain (`/terrain/{datasetId}/layer.json`, `.terrain`) | Not edition-gated |
| `analytics.line-of-sight`, `analytics.viewshed`, `analytics.sun-shadow`, `analytics.slice` | Pro | Elevation surface-analysis routes (`POST /elevation/{datasetId}/*`) | `402` entitlement response |

## Guides that use this

- [3D in Honua](../../guides/3d-in-honua.md) — cross-surface upload-to-Cesium workflow, storage profiles, and examples across REST, JavaScript, Python, .NET, gRPC, MCP, and Console.
- [Publish 3D scenes](../../guides/publish/publish-3d-scenes.md) — generation, extrusion, hosting, and CesiumJS rendering.
- [Publish terrain and elevation](../../guides/publish/publish-terrain-and-elevation.md)
