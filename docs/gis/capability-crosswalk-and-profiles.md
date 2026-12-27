---
type: reference
title: "SDK capability crosswalk and profile fixtures"
description: "Distinguishes server-provided capabilities from SDK consumption and models four-axis raster, geoprocessing, 3D, warehouse, and Operate profiles."
---
# SDK Capability Crosswalk and Profile Fixtures

This page documents the machine-readable artifacts separating capability
definition, effective runtime availability, release maturity, and certification
evidence across Honua's first-party SDKs and representative deployment profiles.

## SDK `provides` vs `consumes` Crosswalk

Machine-readable source:
[`docs/gis/data/sdk-capability-crosswalk.v1.json`](data/sdk-capability-crosswalk.v1.json).

- `provides` lists what `honua-server` exposes to clients in that SDK family.
- `consumes` lists whether the published SDK wraps it (`consumed`, `partial`, or
  `not-consumed`) with its package entrypoint and rationale.
- Every `capabilityKey` resolves in
  [`docs/gis/data/capability-keys.v1.json`](data/capability-keys.v1.json), and
  every non-null `manifestId` resolves in
  [`docs/gis/data/capability-manifest-crosswalk.v1.json`](data/capability-manifest-crosswalk.v1.json).
- An SDK cannot list a `consumes` entry that is absent from its `provides` list.

## Configured and Unconfigured Profile Fixtures

Machine-readable sources:

- Raster & GP: [`scripts/ci/fixtures/capabilities-raster-gp-profiles.v1.json`](../../scripts/ci/fixtures/capabilities-raster-gp-profiles.v1.json)
- 3D, Warehouse & Operate: [`scripts/ci/fixtures/capabilities-3d-warehouse-operate-profiles.v1.json`](../../scripts/ci/fixtures/capabilities-3d-warehouse-operate-profiles.v1.json)

Each profile carries four independent axes:

1. `definition` — `capabilityKey`, optional `manifestId`, `kind`, and `category`.
2. `availability` — `available` or `unavailable`, with a stable `reasonCode` from
   `CapabilityReasonCodes` and optional dependency identifier from
   `CapabilityUnavailableCodes` (never secrets, connection strings, or paths).
3. `maturity` — exact member name from `CapabilityMaturity`.
4. `certification` — independent `required` flag and `evidenceStatus`
   (`verified`, `missing`, `stale`, or `not-required`).

## Validation

Run the drift check, fail-closed GA release evidence gate, and offline unit tests with:

- `python3 scripts/ci/generate-capability-projection.py --check`
- `python3 scripts/ci/generate-capability-matrix.py --validate-release`
- `python3 scripts/ci/fixtures/validate-capability-crosswalk-and-fixtures.py`
- `python3 scripts/ci/fixtures/validate-capability-crosswalk-and-fixtures.py --test`
