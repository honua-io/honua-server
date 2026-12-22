---
type: index
title: "Architecture Decision Records"
description: "Index of Honua Server Architecture Decision Records."
---
# Architecture Decision Records

| ADR | Title | Status |
|---|---|---|
| [ADR-0074](0074-evidence-driven-ci-pipeline.md) | Evidence-driven CI pipeline | Proposed (amended 2026-12-21) |
| [ADR-0075](0075-ui5-web-components-application-chrome.md) | UI5 Web Components for Application Chrome, Vega-Lite for Charting | Accepted (amended 2026-12-21) |
| [ADR-0078](0078-3d-scene-architecture.md) | 3D Scene Architecture — Canonical 3D Tiles, I3S Projection, and Runtime Resolution | Accepted (amended 2026-12-21) |
| [ADR-0079](0079-protocol-route-scoping.md) | A protocol's route is scoped by its own addressable unit | Accepted |
| [ADR-0080](0080-fair-core-license.md) | Adopt the Fair Core License (FCL-1.0-ALv2) | Accepted (amended 2026-12-21) |
| [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md) | Supersede Studio and App-Building MCP Interfaces; Adopt Compile-Gated SDK Skills as the Primary Agent-Enabling Standard | Accepted |
| [ADR-0082](0082-postgres-control-plane-state.md) | PostgreSQL holds all shared state; Redis is removed | Proposed (implemented; amended 2026-12-21) |
| [ADR-0083](0083-cdn-is-the-shared-cache.md) | The CDN is the shared cache | Proposed (implemented; amended 2026-12-21) |
| [ADR-0084](0084-task-first-asset-management.md) | Task-first asset management on ordinary layers | Proposed (core implemented; amended 2026-12-21) |
| [ADR-0085](0085-postgres-realtime-event-log.md) | Cross-node realtime runs on a PostgreSQL event log behind one fan-out provider | Proposed (implemented; amended 2026-12-21) |
| [ADR-0086](0086-one-generation-for-configuration-and-caches.md) | One source of truth and one generation number for configuration and caches | Accepted (amended 2026-12-21) |
| [ADR-0087](0087-native-client-protocols.md) | Native client protocols are gRPC and cloud-native files; OGC API and GeoServices REST are compatibility surfaces | Proposed (amended 2026-12-21) |
| [ADR-0088](0088-explicit-datum-selection-and-observation-epochs.md) | Explicit datum selection and observation epochs | Accepted |
| [ADR-0089](0089-one-operation-definition.md) | One operation definition for governed transports and recovery | Proposed (amended 2026-12-21) |
| [ADR-0090](0090-certified-reference-architecture.md) | One certified reference architecture | Needs founder review |
| [ADR-0091](0091-one-write-concurrency-model-across-protocols.md) | One write-concurrency model across protocols | Proposed |
| [ADR-0092](0092-image-layer-empty-schema-fields.md) | Keep `schemaFields` empty on `res-image-layer-*` raster resources | Accepted |
| [ADR-0093](0093-postgres-job-substrate.md) | PostgreSQL is the durable job substrate | Proposed (implemented; renumbered from ADR-0081) |
| [ADR-0094](0094-one-first-party-field-sync-contract.md) | One first-party field sync contract | Proposed (renumbered from duplicate ADR-0088) |

## Numbering notes

- **0030** is reserved / withdrawn and intentionally unused in `honua-server` (references to `ADR-0030` in docs and tests refer to the external `geospatial-mcp` standard).
- **0072** is unused (no record exists in repository history).
- **0081** is occupied by [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md); the restored PostgreSQL job-substrate record was renumbered to [ADR-0093](0093-postgres-job-substrate.md). (Hash-locked migration `147_CreateJobSubstrate.sql` retains its original `ADR-0081` header comment because journaled migrations are immutable.)
- **0088** previously had two records; [ADR-0088](0088-explicit-datum-selection-and-observation-epochs.md) keeps `0088` and the field-sync contract was renumbered to [ADR-0094](0094-one-first-party-field-sync-contract.md).
- Superseded and obsolete ADRs (`0006`, `0007`, `0010`, `0017`, `0020`, `0021`, `0023`, `0026`, `0052`, `0055`, `0069`, `0073`, `0076`, `0077`) remain in git history at `94a000659d0^`.
