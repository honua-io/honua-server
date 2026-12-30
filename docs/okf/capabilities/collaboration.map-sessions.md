---
type: capability
title: "Map Collaboration Sessions"
description: "Collaborative saved-map session operations (comments, activity, shared editing coordination)."
resource: "honua://capability/collaboration.map-sessions"
tags: [capability, collaboration, community]
---
<!-- GENERATED FILE - DO NOT EDIT. Regenerate with scripts/ci/generate-capability-concepts.py -->

# Map Collaboration Sessions

Collaborative saved-map session operations (comments, activity, shared editing coordination).

| | |
| --- | --- |
| Capability key | `collaboration.map-sessions` |
| Category | Collaboration |
| Edition | Community |
| Status | experimental |
| Surface maturity | 3 experimental |
| Registry entries | 3 |
| Proving tests | 5 |

The facts above come from the server's capability registry and capability matrix, which are generated from the server's own route catalog and test evidence rather than from prose.

## Documented in

- [Feature locks (collaborative editing)](../../reference/collaboration/feature-locks.md)

## Availability

Status is **experimental**.
These runtime IDs are **enabled by default** (no `Capabilities:Experimental:*:Enabled` switch is required). Check `GET /api/v1/capabilities/manifest` for runtime availability; edition licensing still applies.

- `collaboration.feature-locks`: enabled by default.
- `collaboration.feature-locks.cross-node`: enabled by default.
