---
type: reference
title: "ADR-0092: Keep schemaFields empty on res-image-layer-* raster resources"
description: "Records that raster-dataset resources (res-image-layer-*) intentionally emit an empty schemaFields array rather than copying feature attributes."
---
# ADR-0092: Keep `schemaFields` empty on `res-image-layer-*` raster resources

## Status

Accepted (2026-12-20).

## Context

In the canonical certification fixture, `res-image-layer-*` resources expose an empty
`schemaFields` array. Clients that inspect attribute schemas before querying (`OWSLib`,
`sf`, `GeoPandas` via the OGC API - Features driver) see no feature fields on those
resources and declare schema-discovery cases not-applicable.

Inspection of `origin/trunk` shows this behaviour is shared by both production metadata
projection and certification raster seeding:

- `src/Honua.Db/Postgres/Features/Metadata/MetadataV2CompatSnapshotSql.cs` projects each
  layer row as a dual resource pair:
  - `res-layer-{layerId}` (vector feature dataset) populates `schemaFields` from table columns.
  - `res-image-layer-{layerId}` (`"type": "raster-dataset"`) sets `'schemaFields', '[]'::jsonb`.
- `certification/bounded-roster/fixture/roster-raster-fixture.sql` likewise emits
  `'type', 'raster-dataset'` with `'schemaFields', '[]'::jsonb` backed by `honua.raster_data`.
- `docs/gis/data/client-certification-fixture.v1.json` documents the dual identifier format
  (`resourceIdFormat: "res-layer-{layerId}"`, `imageResourceIdFormat: "res-image-layer-{layerId}"`).

Adding raster attribute-table support is an explicit non-goal of this decision.

## Decision

**Do not populate `schemaFields` on `res-image-layer-*` (`raster-dataset`) resources.**

An empty `schemaFields` array is correct by design because:

1. A `raster-dataset` represents gridded pixel data, not a tabular feature collection. It has no
   attribute columns or primary geometry column in the vector schema sense.
2. Copying the paired vector layer's `schemaFields` onto `res-image-layer-*` would advertise
   columns that cannot be queried on raster endpoints and would violate the dual-resource
   separation between `res-layer-{layerId}` (vector) and `res-image-layer-{layerId}` (raster).
3. Conflating raster bands or dimensions with `schemaFields` would misrepresent them as feature
   attributes and preempt any future, explicitly designed raster attribute-table contract.

## Consequences

- Client certification lanes that query feature schemas (`OWSLib`, `sf`, `GeoPandas`) continue to
  declare `res-image-layer-*` schema-field assertions **not-applicable** with a governed reason
  referencing this ADR and `CLIENT_CERTIFICATION_FIXTURE_CONTRACT.md`, rather than treating the
  empty array as an incidental gap.
- Feature-schema assertions apply to the paired `res-layer-{layerId}` resource, which owns the
  vector `schemaFields`.
- No changes are required to `docs/gis/data/client-certification-fixture.v1.json`, so its frozen
  `fixtureRevision`, `serverConfigRevision`, and `authPolicyRevision` remain unchanged.
- If raster attribute-table support is introduced in a future release, it should be modeled with
  an explicit raster metadata contract (rather than overloading vector `schemaFields`).
