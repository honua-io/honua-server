---
type: capability
title: "3D Tiles Scene Serving"
description: "Serve published 3D Tiles scene layers at /scenes/{sceneId}/tileset.json and its asset routes (plus archive and model import). Scene ingest (CityGML/point cloud) is Enterprise-gated separately."
resource: "honua://capability/serve.3d-tiles-scene"
tags: [capability, serve, community]
---
<!-- GENERATED FILE - DO NOT EDIT. Regenerate with scripts/ci/generate-capability-concepts.py -->

# 3D Tiles Scene Serving

Serve published 3D Tiles scene layers at /scenes/{sceneId}/tileset.json and its asset routes (plus archive and model import). Scene ingest (CityGML/point cloud) is Enterprise-gated separately.

| | |
| --- | --- |
| Capability key | `serve.3d-tiles-scene` |
| Category | Serve |
| Edition | Community |
| Status | experimental |
| Surface maturity | 17 experimental |
| Registry entries | 17 |
| Proving tests | 192 |

The facts above come from the server's capability registry and capability matrix, which are generated from the server's own route catalog and test evidence rather than from prose.

## Documented in

- [3D in Honua](../../guides/3d-in-honua.md)
- [3D Tiles and scenes](../../reference/protocols/3d-tiles-and-scenes.md)

## Availability

Status is **experimental**.
Read the following runtime IDs in `GET /api/v1/capabilities/manifest` before calling their routes. `available: true` means the routes are served. `available: false` with `reasonCode: experimental-disabled` means they return 404 until the corresponding switch below is `true` (or the global `Capabilities:Experimental:Enabled`). Edition licensing still applies.

- `serve.3d-tiles-scene`: `Capabilities:Experimental:serve.3d-tiles-scene:Enabled`, or container environment variable `Capabilities__Experimental__serve.3d-tiles-scene__Enabled`.

A POSIX shell cannot `export` a name containing `.` or `-`.
