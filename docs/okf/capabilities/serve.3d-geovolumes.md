---
type: capability
title: "OGC API - 3D GeoVolumes"
description: "Discover published 3D scenes as OGC API - 3D GeoVolumes containers with three-dimensional extents and links to their 3D Tiles and, where entitled, I3S content. Follows a candidate draft, not an OGC Standard. Off by default: the routes return HTTP 404 until Capabilities:Experimental:serve.3d-geovolumes:Enabled is true."
resource: "honua://capability/serve.3d-geovolumes"
tags: [capability, serve, community]
---
<!-- GENERATED FILE - DO NOT EDIT. Regenerate with scripts/ci/generate-capability-concepts.py -->

# OGC API - 3D GeoVolumes

Discover published 3D scenes as OGC API - 3D GeoVolumes containers with three-dimensional extents and links to their 3D Tiles and, where entitled, I3S content. Follows a candidate draft, not an OGC Standard. Off by default: the routes return HTTP 404 until Capabilities:Experimental:serve.3d-geovolumes:Enabled is true.

| | |
| --- | --- |
| Capability key | `serve.3d-geovolumes` |
| Category | Serve |
| Edition | Community |
| Status | experimental |
| Surface maturity | 5 experimental |
| Registry entries | 5 |
| Proving tests | 31 |

The facts above come from the server's capability registry and capability matrix, which are generated from the server's own route catalog and test evidence rather than from prose.

## Documented in

- [3D in Honua](../../guides/3d-in-honua.md)
- [3D Tiles and scenes](../../reference/protocols/3d-tiles-and-scenes.md)

## Availability

Status is **experimental**.
Read the following runtime IDs in `GET /api/v1/capabilities/manifest` before calling their routes. `available: true` means the routes are served. `available: false` with `reasonCode: experimental-disabled` means they return 404 until the corresponding switch below is `true` (or the global `Capabilities:Experimental:Enabled`). Edition licensing still applies.

- `serve.3d-geovolumes`: `Capabilities:Experimental:serve.3d-geovolumes:Enabled`, or container environment variable `Capabilities__Experimental__serve.3d-geovolumes__Enabled`.

A POSIX shell cannot `export` a name containing `.` or `-`.
