---
type: reference
title: "Zarr tile plan explain contract"
description: "Versioned JSON schema and validator contract for Zarr tile plan explain responses."
---
# Zarr Tile Plan and Explain Contract (v1)

Canonical JSON Schema (draft 2020-12):
[`docs/developer/api-specs/zarr-tile-plan-explain.v1.schema.json`](../../developer/api-specs/zarr-tile-plan-explain.v1.schema.json).

Validator and unit tests:
[`scripts/ci/fixtures/validate_zarr_plan_explain.py`](../../../scripts/ci/fixtures/validate_zarr_plan_explain.py).

## Purpose

Defines the server-authored plan/explain payload for Zarr tile and window
requests so client SDKs can inspect which store, arrays, chunk ranges, and
estimated bytes the server will read — and why a request would be refused —
before issuing tile reads.

## Routes

| Route | Returns |
| --- | --- |
| `GET /api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}/plan` | The plan for one tile |
| `GET /api/v1/datacubes/{layerId}/plan?bbox=minX,minY,maxX,maxY&crs=EPSG:<code>` | The plan for a window |

Both accept the `variable`, `datetime`, `elevation` and `storeId` parameters, and
both refuse a caller who may not read the layer (`401` or `403`) before any store
is looked up. A request the server would not serve still answers `200`, with
`decision.outcome: "refuse"`.

## Contract invariants

- **Multi-store disambiguation:** `store_selection.store_id` is an opaque
  registered identifier from `candidate_store_ids`. The tile route returns the
  id of the store it read in the `X-Honua-Zarr-Store-Id` response header, which
  browsers on an allowed origin can read, and both routes accept `?storeId=` to
  pick one, so clients never silently receive another store's tile.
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
