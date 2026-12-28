---
type: guide
title: "Publish 3D scenes"
description: "You'll have a 3D Tiles tileset served from Honua — generated from a PostGIS layer or hosted from existing files — and rendering in CesiumJS in about 15 minutes."
resource: "honua://capability/scene.catalog"
---
# Publish 3D scenes

See the [Honua vocabulary](../../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

You'll have a 3D Tiles tileset served from Honua — generated from a PostGIS layer or hosted from existing files — and rendering in CesiumJS in about 15 minutes.

**Prerequisites:** A running server ([quickstart](../../get-started/quickstart.md)) and admin credentials ([authentication](../secure/authentication.md)).

Honua serves OGC 3D Tiles through `/scenes/{sceneId}/...` so CesiumJS resolves every nested tile, glTF, and texture URI without URL rewriting. You can generate tilesets from feature layers or host tilesets produced elsewhere. For the full cross-surface picture across REST, JavaScript, Python, .NET, gRPC, MCP, and Console, see [3D in Honua](../3d-in-honua.md).

**Edition and lifecycle:** Existing serving, discovery, elevation, generation from feature layers, and archive and model import remain Community. Specialised CityGML/BIM and point-cloud ingest and I3S remain Enterprise. 3D is Experimental in 2026.1; this guide is for evaluation, with no production commitment. See [commercial boundaries](../../concepts/editions-and-licensing.md#commercial-boundaries-for-20261).

The scene routes are off by default: on a default install they are not mapped and return `404` with an empty body. Before step 1, set both experimental capabilities and restart the server:

- `Capabilities__Experimental__scene.catalog__Enabled=true` for the scene registry (`/api/v1/admin/scenes`) and scene discovery.
- `Capabilities__Experimental__serve.3d-tiles-scene__Enabled=true` for `POST /api/v1/admin/scenes/generate`, archive and model import, and 3D Tiles serving under `/scenes/{sceneId}/...`.

See [enable the 3D surfaces](../../reference/protocols/3d-tiles-and-scenes.md#enable-the-3d-surfaces) for the other scene capabilities.

## Steps

### 1. Generate a tileset from a PostGIS layer

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `POST /api/v1/admin/scenes/generate` with this body:

```json
{
  "layerId": 7,
  "sceneId": "downtown-buildings",
  "displayName": "Downtown buildings"
}
```

Returns `201 Created` with `tilesetUrl`, `featureCount`, and any `warnings`. The run is synchronous by default; when `SceneGeneration__EnableExperimentalAsyncJobs=true` is enabled on the server, pass `async=true` or `Prefer: respond-async` to receive `202 Accepted` with a `Location` header pointing at `GET /api/v1/admin/scenes/jobs/{jobId}`, and inspect the combined registry/job view at `GET /api/v1/admin/scenes/assets/{sceneId}` (see [experimental asynchronous scene jobs](../../reference/protocols/3d-tiles-and-scenes.md#experimental-asynchronous-scene-jobs)). Generation supports polygon/point/linestring layers in any PostGIS-transformable CRS, auto-registers the output with the scene registry, and gives the scene the access policies of the source layer and its services. A scene is readable without signing in only when those policies allow anonymous reads; when none is set, the scene requires authentication, as the layer does. The scene is a copy of the layer's current features taken at generation: after you tighten the layer's access, hide a field, or add a row filter or field mask policy, deactivate the scene and generate a new one. Number fields keep their full precision, and an empty value is marked as having no data instead of being written as zero. Optional fields: `description`, `includeAttributes` (attribute allowlist for the tileset metadata; fields that extrusion and symbology use are still read, but not published), `maxFeatureCount`, `cacheMaxAgeSeconds` (0–86400), `verticalUnit`.

Generation projects the size of the tiles from the features as it reads them, and refuses the job with `413` `SCENE_OUTPUT_LIMIT_EXCEEDED` as soon as the projection passes `MaxOutputBytes` ([scene limits](../../reference/protocols/3d-tiles-and-scenes.md#scene-limits-and-usage)), before any tile is built.

Geometry Z values are read as ellipsoidal heights (WGS 84) in metres. If the layer stores Z in another unit, set `verticalUnit` to `feet` or `usSurveyFeet` and generation converts every vertex Z to metres; any other value returns `SCENE_OPTIONS_INVALID`. Generation does not convert between vertical datums, so Z measured against a geoid or local datum (for example NAVD88) sits off by the geoid separation at that location.

### 2. Extrude flat footprints (optional)

2D layers produce flat geometry unless the layer's catalog metadata declares extrusion. Set an `extrusion` block on the layer with `PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion`:

```json
{
  "extrusion": {
    "heightField": "building_height_m",
    "baseHeightField": "ground_elevation_m",
    "unit": "meters",
    "defaultHeight": 3.0
  }
}
```

`heightField` must be a numeric field; `unit` is `meters` (default), `feet`, or `usSurveyFeet` and applies to the height and base fields only. A hidden height or base field is refused when you save the block, with `422` `EXTRUSION_HEIGHT_FIELD_HIDDEN` or `EXTRUSION_BASE_FIELD_HIDDEN`, because the extruded heights would show its values. During generation, a height that is not a finite number, or that is more than 100 km from zero after unit conversion, is replaced by `defaultHeight` (a base height by 0), and `warnings` reports how many features were affected. Without `baseHeightField`, a footprint with Z values is extruded upward from its lowest vertex Z; a footprint without Z starts at 0. The configuration also surfaces to clients as an `extrusionInfo` block on the FeatureServer layer metadata (`GET /rest/services/{serviceId}/FeatureServer/{layerId}`), and the generation pipeline consumes it to produce extruded GLB tiles. Misconfiguration returns `422` with stable codes such as `EXTRUSION_HEIGHT_FIELD_NOT_FOUND`. A later PUT without `extrusion` keeps the stored block; send a new block to change it, or `"clearExtrusion": true` to remove it. FeatureServer omits `extrusionInfo` when the height or base field is hidden.

The same route stores the layer's 3D symbology. Generated tiles use the color, opacity and visibility of the first rule that matches a feature, and the defaults when none does:

```json
{
  "symbology3D": {
    "defaultColor": { "red": 200, "green": 200, "blue": 200 },
    "defaultOpacity": 1.0,
    "rules": [
      {
        "attribute": "building_height_m",
        "comparison": "greaterThan",
        "value": 100,
        "color": { "red": 220, "green": 60, "blue": 40 }
      }
    ]
  }
}
```

`comparison` is `equals` (default), `notEquals`, `greaterThan`, `greaterThanOrEqual`, `lessThan` or `lessThanOrEqual`. Values are returned as text. A rule compares by its field's type: a number field compares numerically, and a string field compares the exact text, case included. The ordered comparisons (`greaterThan`, `greaterThanOrEqual`, `lessThan`, `lessThanOrEqual`) need a number field and a `value` that is a finite number; saving any other ordered rule returns `422` `SYMBOLOGY3D_INVALID`. If such a rule is stored anyway, for example because the field's type changed later, generation skips it and reports how many rules it skipped in `warnings`. A rule's `attribute` must be a visible integer, bigInteger, double, float or string field, because generated scenes carry no others. A layer takes at most 256 rules, and each attribute and value at most 256 characters. Generation skips a rule whose field was hidden later or is left out of `includeAttributes`, and reports it in `warnings`. `"clearSymbology3D": true` removes the stored symbology, and an invalid block returns `422` with code `SYMBOLOGY3D_INVALID`. Scenes that are already generated keep their look until you generate them again.

### 3. Host an existing tileset (alternative to generation)

To upload a tileset or model that is not on the server yet, import it. On a PostgreSQL-backed server, send `multipart/form-data` with a `file` field, or a `stagedReference` field that names a file you sent in an [upload session](../../reference/protocols/3d-tiles-and-scenes.md#scene-files-from-an-upload-session), to:

- `POST /api/v1/admin/scenes/ingest/archive` for a pre-tiled 3D Tiles ZIP or 3TZ archive (up to 256 MiB).
- `POST /api/v1/admin/scenes/ingest/model` for a georeferenced GLB, embedded glTF or OBJ model (up to 128 MiB), placed with the required `longitude` and `latitude` form fields.

Both return `201` with the scene id and tileset URL and register the scene for you. Add an optional `sceneId` and `displayName` to choose the scene's id and name. See [scene import](../../reference/protocols/3d-tiles-and-scenes.md#scene-import-admin-community) for every form field and the archive limits.

Externally produced tilesets that are already on the server's disk register through the scene dataset registry (`POST /api/v1/admin/scenes`), or via configuration for deployments without Postgres:

```json
{
  "Scenes": {
    "Datasets": [
      {
        "Id": "downtown",
        "Name": "Downtown massing model",
        "AssetRoot": "/var/lib/honua/scenes/downtown",
        "TilesetFileName": "tileset.json",
        "AccessPolicy": { "AllowAnonymous": false, "AllowedRoles": ["engineering"] }
      }
    ]
  }
}
```

`AssetRoot` is the directory containing `tileset.json`; omit `AccessPolicy` for a public scene. Republishing is idempotent — overwrite the files and the ETag updates on the next request. Manage registry records with `GET|POST /api/v1/admin/scenes` and `GET|PUT|DELETE /api/v1/admin/scenes/{datasetId}`. The path takes the record's `datasetId` GUID, not its `id` (the scene id); a scene id in the path returns `404`. `DELETE` deactivates the record.

### 4. Resolve and render in CesiumJS

Resolve the canonical endpoint from `GET /api/scenes/{sceneId}/resolve` (see [3D in Honua](../3d-in-honua.md#2-javascript--browser-cesiumjs-and-maplibre) for a full public and protected resolver example) or pass the resolved tileset URL directly for a public scene:

```html
<script>
  const viewer = new Cesium.Viewer("cesium");
  const tileset = await Cesium.Cesium3DTileset.fromUrl(
    "http://localhost:8080/scenes/downtown-buildings/tileset.json"
  );
  viewer.scene.primitives.add(tileset);
  await viewer.zoomTo(tileset);
</script>
```

For protected scenes, follow the `accessSession` POST affordance returned by `/api/scenes/{sceneId}/resolve` (`POST /scenes/{sceneId}/access-envelope`, using any standard Honua auth) and pass the returned token as `queryParameters: { token: envelope.token }` on the root `Cesium.Resource` — Cesium propagates it to every nested asset request inside the returned `assetScopes`.

## Verify

Open `http://localhost:8080/scenes/downtown-buildings/tileset.json` in a browser and compare the first fields with this response:

```json
{"asset":{"version":"1.1","generator":"honua-3dtiles-generator/1.0"},"geometricError":…
```

Nested assets resolve under the same prefix, for example `GET /scenes/downtown-buildings/tile_0000.glb`.

## Scene output storage

The packaged quickstart and production Compose configurations write generated scenes to
`/var/lib/honua/storage/scenes-generated` on the persistent storage volume. For a custom
container deployment, set `SceneGeneration__OutputRoot` to a writable persistent mount
and grant the server user write permission. The default relative directory is unsuitable
for a read-only container filesystem.

`SCENE_OUTPUT_UNWRITABLE` (500) means local scene output could not be written. Check
`SceneGeneration:OutputRoot`, mount permissions and free space before trying again.
The response omits filesystem paths and underlying exception details.

`SCENE_ASSET_STORE_UNWRITABLE` (500) means the object store refused to store the scene assets
for lack of permission. Check that the server's storage credentials (on AWS, the task role) can
write under the configured `FileStorage` bucket and key prefix. Retrying does not help until
access is fixed. On `/api/v1/admin/scenes/generate`, other object-store upload failures are
reported as `503` and can be retried.

When scenes are stored in an object store, a job that fails after uploading deletes the objects
it uploaded, unless a scene that was not deleted already names them. Every 15 minutes a background sweep
deletes stored output that no scene serves: objects a failed job could not delete, the output of
scenes that were deleted or moved to other assets, and the output of jobs whose server stopped
before they finished. Output is deleted one hour after the sweep first finds it unserved, so
readers that opened a scene just before it changed can finish. Deleting a scene therefore
deletes its stored files; to publish it again, generate or
import it under a new id and name. The sweep does not
remove the server's own copy under `SceneGeneration__OutputRoot`.

For single-node and horizontally scaled sizing recommendations, scene Prometheus metrics, the Grafana scene operations dashboard, and the seven release SLO scenarios, see [scene limits and usage](../../reference/protocols/3d-tiles-and-scenes.md#scene-limits-and-usage), [release SLO scenarios and evidence](../../reference/protocols/3d-tiles-and-scenes.md#release-slo-scenarios-and-evidence), and [capacity guidance](../../reference/protocols/3d-tiles-and-scenes.md#capacity-guidance).

## Troubleshoot

- **Bare `404` with an empty body on `/api/v1/admin/scenes`, `/api/v1/admin/scenes/generate` or `/scenes/{sceneId}/tileset.json`** — the experimental scene capabilities are off; set both variables listed above **Steps** and restart the server.
- **`SCENE_SOURCE_LAYER_RESTRICTED` (400)** — a row filter or field mask policy names the layer (or every layer). A scene holds the same rows and fields for every reader, so it cannot apply such a policy; generate from a layer that no such policy names.
- **`SCENE_SOURCE_TABLE_UNREADABLE` (400)** — the layer is published from a source table that generation cannot read as it is now, because the layer is not in a service or its data provider does not stream features. Publish the layer to a service, or import the data into Honua and generate from that layer.
- **`SCENE_OPTIONS_INVALID` (400) naming a hidden field** — the layer's extrusion or symbology uses a field that is hidden, and the heights or colors would show its values. Unhide the field, or stop using it for extrusion and symbology.
- **`SCENE_FEATURE_LIMIT_EXCEEDED` (400)** — the layer exceeds `SceneGeneration:MaxFeatureCount`; raise the cap or pass a smaller `maxFeatureCount` with a filtered source layer.
- **`413`, `422`, `429` or `507` with a `SCENE_` code** — a [scene limit](../../reference/protocols/3d-tiles-and-scenes.md#scene-limits-and-usage) stopped the job; the `limit` field names the limit and its value. Retry a `429` after the `Retry-After` delay; for the others use a smaller source or raise the limit.
- **`SCENE_REGISTRATION_CONFLICT` (409)** — the `sceneId` or display name collides with an existing (active or inactive) registration; pick a new id and name. `DELETE /api/v1/admin/scenes/{datasetId}` only deactivates a record, so it keeps its id and name.
- **Output is flat at Z=0** — the layer has no Z values and no `extrusion` block; configure step 2 and regenerate.
- **`401` on protected scene assets** — the access-envelope token is missing, expired, or bound to another scene; re-issue the envelope and refresh before `expiresAt`.
- **Warning that features have empty or non-finite coordinates** — the layer holds empty points or coordinates that are not numbers; the scene is generated without them, and a polygon that only misses a height at some vertices uses its lowest one there. Correct those rows and generate the scene again to include them.
- **Warning that the scene is not available as I3S** — the warning gives the reason, such as point geometry or too many buildings; the 3D Tiles are not affected. See [I3S limits](../../reference/protocols/3d-tiles-and-scenes.md#i3s-limits).
- **Non-convex polygons render with imperfect fills** — v1 uses fan triangulation; geometry is deterministic but complex rings may need preprocessing.
- **Warning that polygon features have interior rings** — holes such as courtyards are not cut yet, so those footprints render filled; split the polygon around the hole before generating if the hole must show.

More help: [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [3D in Honua](../3d-in-honua.md) — end-to-end 3D architecture, truth table, and cross-surface examples across REST, JavaScript, Python, .NET, gRPC, MCP, and Console.
- [Publish terrain and elevation](publish-terrain-and-elevation.md) — terrain under your scenes.
- [Publish layers](publish-layers.md) — publish the source feature layer.
- [Style maps](../style/style-maps.md) — 2D styling for the same layers.
- [Scale and tune performance](../deploy/scaling-and-performance.md#3d-scene-capacity-and-scaling) — size scene budgets and multi-replica object storage.
