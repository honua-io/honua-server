---
type: guide
title: "3D in Honua"
description: "Cross-surface guide to 3D Tiles, terrain, elevation, and I3S in Honua: resumable upload to CesiumJS pipeline, capability truth table, storage profiles, and examples across REST, JavaScript, Python, .NET, gRPC, MCP, and Console."
resource: "honua://capability/serve.3d-tiles-scene"
resources:
  - "honua://capability/scene.catalog"
  - "honua://capability/serve.i3s-scene"
  - "honua://capability/serve.3d-geovolumes"
  - "honua://capability/scene.bim-ingest"
  - "honua://capability/scene.pointcloud-ingest"
  - "honua://capability/raster.terrain-rgb"
  - "honua://capability/serve.terrain-quantized-mesh"
  - "honua://capability/serve.elevation"
---
# 3D in Honua

See the [Honua vocabulary](../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

Honua serves **OGC 3D Tiles 1.1** as its canonical 3D scene representation alongside **quantized-mesh** and **Terrain-RGB** terrain, **numeric elevation and surface-analysis** routes, **OGC API - 3D GeoVolumes** discovery, and an Enterprise **I3S SceneServer** compatibility adapter. Every surface shares one catalog identity, one access-policy model, and one credential-free runtime resolver (`GET /api/scenes/{sceneId}/resolve`).

This guide walks through the end-to-end upload-to-render path, summarizes the runtime edition and maturity posture, and provides runnable examples for every client surface.

## Upload-to-CesiumJS workflow

The canonical publishing path starts with an upload or layer source, produces an immutable revision, exposes status through the scene job and asset lifecycle endpoints, and resolves credential-free runtime endpoints for CesiumJS or another viewer.

### 1. Enable the experimental scene switches

Terrain (`raster.terrain-rgb`, `serve.terrain-quantized-mesh`) and elevation (`serve.elevation`, plus Pro elevation analytics) are always mapped. All six 3D scene capabilities are **off by default** (returning HTTP `404` and gRPC `UNIMPLEMENTED` until enabled). Turn on the capabilities you need and restart the server:

```bash
Capabilities__Experimental__scene.catalog__Enabled=true
Capabilities__Experimental__serve.3d-tiles-scene__Enabled=true
# Optional: enable experimental asynchronous scene jobs (202 Accepted + /api/v1/admin/scenes/jobs)
SceneGeneration__EnableExperimentalAsyncJobs=true
```

Enable `Capabilities__Experimental__serve.i3s-scene__Enabled=true`, `Capabilities__Experimental__scene.bim-ingest__Enabled=true`, `Capabilities__Experimental__scene.pointcloud-ingest__Enabled=true`, or `Capabilities__Experimental__serve.3d-geovolumes__Enabled=true` only when you need those additional surfaces. See [enable the 3D surfaces](../reference/protocols/3d-tiles-and-scenes.md#enable-the-3d-surfaces).

### 2. Stage a large file in a resumable upload session

For large or interruptible 3D Tiles archives, 3D models, CityGML files, or point clouds, stage the file first through the shared [resumable upload sessions](../reference/admin-api/imports-and-jobs.md#resumable-upload-sessions) API:

1. `POST /api/v1/admin/upload-sessions` (with an `Idempotency-Key` header and the file's name, media type, byte size, and SHA-256 digest) returns `sessionId`, `partSizeBytes`, and `partCount`.
2. `PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}` uploads each part with its `Content-Digest` SHA-256 header. After an interruption, call `GET /api/v1/admin/upload-sessions/{sessionId}` and send only parts missing from `acknowledgedParts`.
3. `POST /api/v1/admin/upload-sessions/{sessionId}/complete` verifies the assembled digest and returns an opaque `reference` (for example `honua-staged:v1:…`).

The `stagedReference` holds no storage credentials or file paths. The caller who created the session passes it to any scene import or ingest route in place of a direct multipart `file`.

### 3. Import, ingest, or generate a 3D Tiles scene

Submit a scene build against PostgreSQL-backed admin routes (either synchronously for `201 Created`, or with `async=true` / `Prefer: respond-async` for `202 Accepted` plus a `Location` job URL when experimental async jobs are enabled):

| Input path | Route | Edition | Notes |
| --- | --- | --- | --- |
| Existing 3D Tiles archive (`.zip` / `.3tz`, up to 256 MiB) | `POST /api/v1/admin/scenes/ingest/archive` | Community | Validates archive safety (128 MiB per entry, depth 32, compression-ratio guard) and publishes immutable 3D Tiles output. Accepts `file` or `stagedReference`. |
| Georeferenced 3D model (`.glb`, embedded `.gltf`, `.obj`, up to 128 MiB) | `POST /api/v1/admin/scenes/ingest/model` | Community | Places the model using `longitude` and `latitude` (plus optional height, orientation, and scale) and tiles to 3D Tiles 1.1. Accepts `file` or `stagedReference`. |
| PostGIS feature Layer (points, lines, polygons) | `POST /api/v1/admin/scenes/generate` | Community | Supports extrusion, 3D symbology rules, attribute allowlists, and deterministic quadtree LOD. |
| CityGML building model | `POST /api/v1/admin/scenes/ingest/citygml` | Enterprise (`402`) | Produces Building Scene Layer `.glb` 3D Tiles. Accepts `file` or `stagedReference`. |
| LAS / LAZ / COPC point cloud (up to 256 MiB) | `POST /api/v1/admin/scenes/ingest/pointcloud` | Enterprise (`402`) | Geographic uncompressed LAS tiles in-process to `.pnts` 3D Tiles; compressed LAZ/COPC and projected LAS dispatch through the out-of-process `pcloud.translate` PDAL worker (fails with `400` if no worker is configured). Accepts `file` or `stagedReference`. |

### 4. Track job status, asset lifecycle, and capacity

When running asynchronously, poll the job and inspect the thin scene asset view and deployment capacity ledger:

- `GET /api/v1/admin/scenes/jobs/{jobId}` — job status on the accepting instance (`503` when experimental async jobs are disabled; `429` with `Retry-After` if the bounded queue is full).
- `GET /api/v1/admin/scenes/assets/{sceneId}` — thin lifecycle view combining scene catalog metadata, latest job state, published revision, byte size, file count, warnings, and URLs.
- `GET /api/v1/admin/scenes/usage` — active, superseded, abandoned, and in-flight byte totals against configured `SceneGeneration__Budgets__*` ceilings.

### 5. Resolve canonical endpoints and render in CesiumJS

Always call `GET /api/scenes/{sceneId}/resolve` to select the runtime endpoint rather than guessing URLs or inferring formats from `contentKind`:

```json
{
  "sceneId": "protected-campus",
  "servingFormat": "3d-tiles",
  "contentKind": "mesh",
  "tilesetUrl": "https://maps.example.test/scenes/protected-campus/tileset.json",
  "endpoints": [
    {
      "kind": "3d-tiles",
      "endpointFormat": "3d-tiles",
      "url": "https://maps.example.test/scenes/protected-campus/tileset.json",
      "mediaType": "application/json",
      "format": "3d-tiles",
      "requiresAuthentication": true,
      "accessSession": {
        "href": "https://maps.example.test/scenes/protected-campus/access-envelope",
        "method": "POST"
      }
    }
  ],
  "capabilities": ["3d-tiles"],
  "auth": {
    "requiresAuthentication": true,
    "schemes": ["Bearer", "ApiKey"]
  }
}
```

For public scenes, load `endpoint.url` directly in CesiumJS. For protected scenes, invoke the returned `endpoint.accessSession` (`POST /scenes/{sceneId}/access-envelope`) using your caller identity to receive a short-lived token bound to server-declared `assetScopes`, and attach it only to requests inside those scopes (`X-Honua-Token` header when supported, or `token` query parameter for browser nested-asset fetches). Never persist access-envelope tokens in saved configuration, logs, or serializable plans.

## Storage profiles, delivery, and maturity boundaries

### Object-store profiles and delivery

| Profile | Serving behavior | Notes |
| --- | --- | --- |
| **Local disk + PostgreSQL** | Generated and imported scenes are promoted atomically under `SceneGeneration__OutputRoot` on a persistent volume. | Best for single-node or development deployments. |
| **Shared S3-compatible / Azure Blob + PostgreSQL** | 3D Tiles (`/scenes/{sceneId}/*`) and COPC (`/scenes/{sceneId}/copc`) stream per object directly from object storage without whole-tree hydration; the server never returns presigned bucket URLs or redirects, so scene access policies apply to every byte. | A background sweep reclaims unserved objects after a 1-hour grace window. I3S `SceneServer`, gRPC `TileService`, and OpenUSD export hydrate the scene locally on first authorized read. Live S3 qualification receipts are tracked in `honua-io/honua-release#1801`; Azure Blob qualification is tracked independently in `#3456`. |

### Independent maturity axes and later depth

HTTP/CesiumJS 3D Tiles serving and quantized-mesh terrain advance independently of secondary protocol and storage profiles. **I3S, gRPC, COPC direct range serving, and Azure Blob qualification are not prerequisites for HTTP/JavaScript 3D Tiles maturity.**

- **Shipped today (within documented limits):** Feature-layer 3D Tiles generation with extrusion, symbology, and quadtree LOD; safe `.zip`/`.3tz` 3D Tiles archive import; georeferenced GLB/glTF/OBJ model tiling; CityGML and LAS/LAZ/COPC point-cloud ingest (Enterprise); Terrain-RGB PNG tiles; quantized-mesh terrain (`layer.json` + `.terrain`, proven by CesiumJS); elevation point/profile and Pro surface analysis (`line-of-sight`, `viewshed`, `sun-shadow`, `slice`); OGC API - 3D GeoVolumes (Experimental candidate draft); Enterprise I3S `SceneServer` descriptors and transcoded `.b3dm`/`.glb` node geometry/attributes/textures/statistics (Experimental; no third-party client certification claim yet).
- **Planned for later releases (not current claims):** Photogrammetry reality-mesh tiling (`#3449`), IFC design-model ingest with semantic 3D Tiles metadata (`#3450`), long-tail model formats beyond glTF/OBJ (`#3451`), multi-source versioned terrain fusion (`#3452`), offline 3D Tiles archive export (`#3453`), application-scoped scene grants (`#3454`), native engine Cesium integrations (`#3455`), Azure Blob qualification (`#3456`), and full I3S HLOD per-node geometry paging (`#3281`).

## Capability truth table

All six scene keys are **Experimental** (off by default until enabled via `Capabilities__Experimental__<key>__Enabled=true`). Terrain and elevation keys are **GA** and always mapped. Edition gates and experimental switches are independent: enabling an Enterprise switch maps the route, and unlicensed callers receive HTTP `402`.

| Capability key | Edition | Lifecycle | Route / surface | Unlicensed result |
| --- | --- | --- | --- | --- |
| `serve.3d-tiles-scene` | Community | Experimental | `/scenes/{sceneId}/tileset.json`, assets, `access-envelope`, `copc`, `generate`, `/ingest/{archive,model}`, gRPC `TileService` | Not edition-gated (experimental switch required) |
| `scene.catalog` | Community | Experimental | `/api/scenes*`, `/api/v1/admin/scenes*`, gRPC `SceneService`, MCP `honua_scene_*` | Not edition-gated (experimental switch required) |
| `serve.3d-geovolumes` | Community | Experimental | `/ogc/geovolumes*` (candidate draft 2026-09-30) | Not edition-gated (experimental switch required; I3S link omitted without Enterprise) |
| `serve.i3s-scene` | Enterprise | Experimental | `/rest/services/{sceneId}/SceneServer*` and `/scenes/{sceneId}/SceneServer*` descriptors and transcoded node geometry/attributes/textures/statistics within I3S limits | `402` |
| `scene.bim-ingest` | Enterprise | Experimental | `POST /api/v1/admin/scenes/ingest/citygml` | `402` |
| `scene.pointcloud-ingest` | Enterprise | Experimental | `POST /api/v1/admin/scenes/ingest/pointcloud` (LAS in-process; LAZ/COPC & projected LAS via `pcloud.translate` worker) | `402` |
| `raster.terrain-rgb` | Community | GA | `/terrain/{datasetId}/tile.json`, `/{z}/{x}/{y}.png` (MapLibre `raster-dem`) | Not edition-gated |
| `serve.terrain-quantized-mesh` | Community | GA | `/terrain/{datasetId}/layer.json`, `/{z}/{x}/{y}.terrain` (Cesium quantized-mesh-1.0) | Not edition-gated |
| `serve.elevation` | Community | GA | `/elevation/{datasetId}/value`, `/profile`, gRPC `ElevationService` | Not edition-gated |
| `analytics.line-of-sight`, `analytics.viewshed`, `analytics.sun-shadow`, `analytics.slice` | Pro | GA | `POST /elevation/{datasetId}/{line-of-sight,viewshed,sun-shadow,slice}` | `402` |

## Cross-surface examples

Every surface projects the same catalog, authorization, and resolution semantics. Substitute your server base URL and a scoped API key (`$HONUA_API_KEY`) or bearer token for protected scenes.

### 1. REST / HTTP

Use the authorized [API explorer](../reference/openapi-and-explorer.md) or any HTTP client against the canonical routes:

```http
# 1. Discover visible scenes (separated servingFormat and contentKind)
GET /api/scenes HTTP/1.1
Host: server.example.com
X-API-Key: <scoped-api-key>

# 2. Resolve runtime endpoints (authoritative selection contract)
GET /api/scenes/downtown-buildings/resolve HTTP/1.1
Host: server.example.com
X-API-Key: <scoped-api-key>

# 3. For protected scenes, exchange credentials for a short-lived scoped access envelope
POST /scenes/downtown-buildings/access-envelope HTTP/1.1
Host: server.example.com
X-API-Key: <scoped-api-key>

# 4. Fetch root 3D Tiles tileset (or quantized-mesh terrain manifest / I3S SceneServer)
GET /scenes/downtown-buildings/tileset.json HTTP/1.1
Host: server.example.com
X-Honua-Token: <access-envelope-token>

GET /terrain/dem/layer.json HTTP/1.1
Host: server.example.com

# Enterprise-gated I3S compatibility adapter (returns 402 without serve.i3s-scene entitlement)
GET /rest/services/downtown-buildings/SceneServer?f=json HTTP/1.1
Host: server.example.com
X-API-Key: <scoped-api-key>
```

### 2. JavaScript / browser (CesiumJS and MapLibre)

> **JS SDK posture:** The earlier `@honua/app-platform/scene-workspace` and `@honua/sdk-js/scene-workspace` helper modules were retired with Studio under [ADR-0081](../adr/0081-supersede-studio-skills-primary-agent-sdk.md). Browser apps call `/api/scenes/{sceneId}/resolve` and `POST /scenes/{sceneId}/access-envelope` directly and pass the resolved URLs straight to CesiumJS (for 3D Tiles and quantized-mesh terrain) or MapLibre GL JS (for Terrain-RGB).

```js
const baseUrl = "https://server.example.com";
const apiKey = "<scoped-api-key>";

// Resolve canonical 3D Tiles endpoint (public or protected)
const resolution = await fetch(`${baseUrl}/api/scenes/downtown-buildings/resolve`, {
  headers: { "X-API-Key": apiKey },
}).then((r) => r.json());

const endpoint = resolution.endpoints.find((e) => e.endpointFormat === "3d-tiles");
let tilesetSource = endpoint.url;

if (endpoint.requiresAuthentication) {
  const envelope = await fetch(endpoint.accessSession.href, {
    method: endpoint.accessSession.method,
    headers: { "X-API-Key": apiKey },
  }).then((r) => r.json());

  tilesetSource = new Cesium.Resource({
    url: endpoint.url,
    queryParameters: { token: envelope.token },
  });
}

const viewer = new Cesium.Viewer("cesium", {
  terrainProvider: await Cesium.CesiumTerrainProvider.fromUrl(`${baseUrl}/terrain/dem/layer.json`, {
    requestVertexNormals: true,
  }),
});
const tileset = await Cesium.Cesium3DTileset.fromUrl(tilesetSource);
viewer.scene.primitives.add(tileset);
await viewer.zoomTo(tileset);
```

For MapLibre GL JS 3D terrain, add a `raster-dem` source pointing at `/terrain/dem/tile.json` with `encoding: "mapbox"` — see [Publish terrain and elevation](publish/publish-terrain-and-elevation.md#3-add-the-source-to-maplibre).

### 3. Python (`honua-sdk`)

`HonuaClient.scenes()` (`SceneClient`) and `HonuaClient.elevation()` (`ElevationClient`) consume the canonical REST contracts and manage scoped protected asset sessions without serializing credentials:

```python
from honua_sdk import HonuaClient

with HonuaClient("https://server.example.com", api_key="<scoped-api-key>") as client:
    scenes = client.scenes().list_scenes()
    scene_id = scenes[0].id

    resolution = client.scenes().resolve_scene(scene_id)
    with client.scenes().open_scene(scene_id) as opened:
        tileset = opened.fetch_json(opened.endpoint.url)
        print(scene_id, resolution.serving_format, tileset["asset"]["version"])

    point = client.elevation().value("dem", x=-122.4194, y=37.7749)
    print("elevation_m:", point.elevation)
```

### 4. .NET (`Honua.Sdk.Scenes`)

`Honua.Sdk.Scenes` provides strongly typed canonical discovery and opaque, non-serializable `HonuaSceneAssetSession` handles that automatically refresh short-lived access envelopes within the server's `assetScopes`:

```csharp
using Honua.Sdk.Scenes;
using Honua.Sdk.Scenes.Extensions;

builder.Services.AddHonuaScenes(options =>
{
    options.BaseAddress = new Uri("https://server.example.com");
    options.ApiKey = "<scoped-api-key>";
});

var scenes = await sceneClient.ListSceneCatalogAsync(new HonuaSceneCatalogListRequest
{
    ServingFormat = HonuaSceneServingFormats.ThreeDTiles,
});

var resolution = await sceneClient.ResolveSceneCatalogAsync(scenes[0].Id);
var endpoint = resolution.SelectEndpoint(
    HonuaSceneEndpointFormats.ThreeDTiles,
    HonuaSceneEndpointFormats.Copc);

if (endpoint is { RequiresAuthentication: true })
{
    using var session = await sceneClient.OpenAssetSessionAsync(resolution, endpoint);
    using var assetHttp = new HttpClient(session.CreateMessageHandler());
    using var rootResponse = await assetHttp.GetAsync(endpoint.Url);
}
```

### 5. gRPC (`geospatial.v1`)

`SceneService` (`ListScenes`, `GetScene`, `ResolveScene` — gated by `scene.catalog`), `TileService` (`GetTile`, `StreamTiles` — gated by `serve.3d-tiles-scene`), and `ElevationService` (`GetElevation`, `GetElevationProfile` — always on) project the same catalog and resolution policy over gRPC. With `Honua.Sdk.Grpc`:

```csharp
using Honua.Sdk.Grpc;
using Honua.Sdk.Grpc.Models;

var list = await sceneGrpcClient.ListScenesAsync(new HonuaSceneGrpcListRequest { PageSize = 20 });
var resolution = await sceneGrpcClient.ResolveSceneAsync(list.Scenes[0].Id);

if (resolution.TrySelectTileDelivery(out var delivery))
{
    var tileClient = sceneGrpcClient.OpenTileDelivery(delivery);
    var tile = await tileClient.GetTileAsync(delivery.SceneId, "tileset.json");
}
```

See the [gRPC reference](../reference/protocols/grpc.md) for channel configuration, opaque `ListScenes` page tokens, and error mapping.

### 6. AI agents (MCP)

When `Capabilities__Experimental__scene.catalog__Enabled=true`, the server registers three read-only MCP scene tools (`honua_scene_list`, `honua_scene_get`, `honua_scene_resolve`) that mirror canonical REST discovery and never emit access tokens or credentials:

```json
{
  "tool": "honua_scene_list",
  "arguments": {
    "servingFormat": "3d-tiles",
    "contentKind": "buildings",
    "limit": 20
  }
}
```

```json
{
  "tool": "honua_scene_resolve",
  "arguments": {
    "sceneId": "downtown-buildings",
    "preferredFormats": ["3d-tiles", "copc"]
  }
}
```

The agent receives `endpoints[]` plus any credential-free `accessSession` POST affordance and hands them to the viewer host to establish its own ephemeral session. See [Connect AI agents (MCP)](connect/ai-agents-mcp.md).

### 7. Honua Console (`Operate → Scenes`)

Open **`/operate/scenes`** in Honua Console to manage scenes without writing requests by hand:

1. **Publish a 3D scene:** Switch between the **Generate from Layer**, **3D Tiles archive (`.zip`/`.3tz`) or 3D model (`.glb`/`.gltf`/`.obj`)**, **CityGML** (Enterprise), and **Point cloud (`.las`/`.laz`)** (Enterprise) tabs, choose whether sign-in is required, and submit.
2. **Scene jobs:** Watch queued/running async jobs when `SceneGeneration__EnableExperimentalAsyncJobs=true`.
3. **Scenes:** Browse active catalog scenes and open `/operate/scenes/{sceneId}` to inspect the published tileset directly in the embedded 3D Tiles viewer.

## Evidence and live verification

- **Client compatibility matrix:** [Client compatibility matrix](../reference/compatibility/client-matrix.md) — generated from nightly independent client runs (CesiumJS proves quantized-mesh terrain and terrain elevation; MapLibre GL JS proves Terrain-RGB; I3S SceneServer remains unproven by independent third-party clients).
- **Known client limitations:** [Supported clients and known limitations](../reference/compatibility/clients.md#known-limitations).
- **Release SLO scenarios and qualification receipts:** [Release SLO scenarios and evidence](../reference/protocols/3d-tiles-and-scenes.md#release-slo-scenarios-and-evidence) (`eng/telemetry/scene-slo-scenarios.v1.json`, `scripts/qualification/record_scene_slo_evidence.py`, and live-cluster S3 receipts tracked in `honua-io/honua-release#1801`).
- **Demo environment:** Hosted demo scene provisioning is tracked in `honua-io/honua-demo-infra#69`.

## Next steps

- [Publish 3D scenes](publish/publish-3d-scenes.md) — step-by-step generation, extrusion, 3D symbology, archive/model import, and CesiumJS setup.
- [Publish terrain and elevation](publish/publish-terrain-and-elevation.md) — Terrain-RGB for MapLibre, quantized mesh for CesiumJS, and elevation queries.
- [3D Tiles and scenes reference](../reference/protocols/3d-tiles-and-scenes.md) — full HTTP routes, upload/output limits, Prometheus metrics, and capacity sizing.
- [Terrain and elevation reference](../reference/protocols/terrain-and-elevation.md) — TileJSON, `layer.json`, elevation query parameters, and Pro surface-analysis endpoints.
- [ADR-0078: 3D Scene Architecture](../adr/0078-3d-scene-architecture.md) — canonical pipeline, access-session security model, and independent maturity axes.
