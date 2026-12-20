---
type: reference
title: "Zarr tile plan explain contract"
description: "Versioned JSON schema and validator contract for Zarr tile plan explain responses."
---
# Zarr Tile Plan and Explain Contract (v1)

Tracking issue: `#9892`.

Canonical JSON Schema (draft 2020-12):
[`docs/developer/api-specs/zarr-tile-plan-explain.v1.schema.json`](../../developer/api-specs/zarr-tile-plan-explain.v1.schema.json).

Validator and unit tests:
[`scripts/ci/fixtures/validate_zarr_plan_explain.py`](../../../scripts/ci/fixtures/validate_zarr_plan_explain.py).

## Purpose

Defines the server-authored plan/explain payload for Zarr tile and window
requests so client SDKs can inspect which store, arrays, chunk ranges, and
estimated bytes the server will read — and why a request would be refused —
before issuing tile reads.

## Contract invariants

- **Multi-store disambiguation:** `store_selection.store_id` must be an opaque
  registered identifier present in `candidate_store_ids`, echoed on both the
  plan response and the tile route so clients never silently receive another
  store's tile.
- **Serving limits match runtime:** `totals` pins the documented limits from
  [`cloud-native-formats.md`](../../reference/protocols/cloud-native-formats.md):
  `4,096` requested chunks, `256 MiB` decoded output/chunk, `257 MiB`
  compressed chunk, and `8` concurrent chunk reads.
- **Fail-closed refusals:** `decision.outcome: "refuse"` requires at least one
  structured `refusal_reasons` entry; `outcome: "allow"` cannot exceed the
  documented limits.
- **Zero internal/secret leakage:** `additionalProperties: false` throughout;
  bucket names, storage URIs, filesystem paths, connection strings, and auth
  tokens are forbidden.
- **Tenant isolation:** requests targeting another tenant's Zarr registration
  must be refused at the shared authorization boundary (returning `not_found`).

## Validation

```bash
python3 scripts/ci/fixtures/validate_zarr_plan_explain.py --test
python3 scripts/ci/fixtures/validate_zarr_plan_explain.py
```

## Relationship to `#3270` and remaining work for `#9892`

- Criterion 3 of `#9892` (registrations surviving server restart) duplicates
  **`#3270`** (Postgres-backed `IZarrStore`). It is tracked there rather than
  duplicated here.
- Remaining in `#9892`: implement the live plan/explain endpoint over the Zarr
  subset planner, echo `store_id` on multi-store tile routes, add
  cross-tenant denial integration tests, and exercise via the JS SDK Zarr
  facade certification.
