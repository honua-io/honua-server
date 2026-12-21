---
type: reference
title: "CoverageJSON 1.0 conformance certification"
description: "Pinned CoverageJSON 1.0 suite configuration, nightly validator lane, and digest-bound evidence contract."
---
# CoverageJSON 1.0 Conformance Lane

Tracking issue: `#3400` (parent: `#3386`).

This lane validates live OGC API - Environmental Data Retrieval (EDR) coverage
responses from the shared immutable candidate against CoverageJSON 1.0. It runs
outside PR CI as a nightly observation lane first, and stays diagnostic until
all live gaps below are fixed and consecutive nightly runs are green.

## Pinned upstream sources

All source pins live in
[`scripts/conformance/covjson/suite-pin.v1.json`](../../../scripts/conformance/covjson/suite-pin.v1.json):

| Role | Repository | Pinned ref / full commit SHA | Notes |
| --- | --- | --- | --- |
| Validator & schemas | `covjson/covjson-validator` | `b28a86e5e9c434e0977ceb5d9fec3017ad0c6a88` | Commit from `2026-03-12` (PR #42, runtime validation cases); based on tag `1.0.0` (`9c17b9844e6c2f1dcb9aeb6ab0b4acc117dc5a21`). |
| Standard specification | `opengeospatial/CoverageJSON` | `5e9b6f5e8eec77d60d6338b3d4d9a152f98429c0` | Tag `V1.0.0`. Bundled JSON schemas were added after `V1.0.0` in `V1.0.1-draft` (`568c5d1def36a616b3c32b3c0c5272590723b902`). |

## Governed operations and test IDs

All tests map to capability `serve.ogc-api-edr` (`surface: ogc-api-edr`) and
facet `media-schema`:

| Test ID | Operation | Query kind | Expected CoverageJSON shape |
| --- | --- | --- | --- |
| `covjson10.edr.position.point_series` | `GetEdrPosition` | `position` (`POINT`) | `Coverage` with `domainType: "PointSeries"` |
| `covjson10.edr.position.multipoint_collection` | `GetEdrPosition` | `position-multipoint` (`MULTIPOINT`) | `CoverageCollection` with `domainType: "PointSeries"` |
| `covjson10.edr.cube.grid_subset` | `GetEdrCube` | `cube` (`bbox`) | `Coverage` with `domainType: "Grid"` |

## Execution and evidence contract

Workflow: [`.github/workflows/coveragejson-conformance-nightly.yml`](../../../.github/workflows/coveragejson-conformance-nightly.yml).

- **No checked-in response fallback**: `validate_coveragejson.py run` queries
  the live shared candidate URL supplied at dispatch/call time.
- **No secret leakage**: bearer tokens are read only via `--auth-token-env` and
  are never written into raw results, evidence JSON, or sanitized request paths.
- **Raw + digest-bound outputs** (stored in CI artifacts, never committed under
  `evidence/`):
  - `raw/<test_id>.response.json`: exact captured response bytes.
  - `coveragejson-raw-results.json`: per-test status, media type, SHA-256,
    errors, validator commit SHA, candidate/producer SHAs, immutable image
    digest, fixture/auth revisions, and timezone-aware timestamps.
  - `coveragejson-evidence.json`: `honua.certification-evidence-receipt/v2`
    receipt bound with `evidence_digest` (`sha256:<hex>`) and
    `raw_results_sha256`.
- **Nightly dispatch identity**: the nightly certification orchestrator
  dispatches the workflow with `nightly_dispatch_id`, which titles the run
  `CoverageJSON 1.0 Conformance (Nightly) [<dispatch_id>]`. The lane admits the
  id only for this workflow under `workflow_dispatch` in honua-io/honua-server
  and records the exact five-field `producer_run` (repository, workflow, run id,
  attempt, dispatch id) in the receipt identity before it is hashed. A bad id
  stops the run before any request.
- **Fail-closed verification** (`validate_coveragejson.py verify`): rejects
  missing/mismatched `evidence_digest`, missing/tampered raw results or raw
  response files, partial or duplicate execution, clock inversion, stale
  evidence (`--max-age-seconds`), pinned SHA mismatches, and candidate identity
  mismatches.

Local verification commands:

```bash
python3 -m unittest discover -s scripts/conformance/covjson -p 'test_*.py' -v
python3 scripts/conformance/covjson/validate_coveragejson.py validate-doc \
  --input path/to/response.json \
  --expected-type Coverage \
  --expected-domain-type PointSeries
```

## Known live EDR CoverageJSON 1.0 schema gaps

Inspecting `src/Honua.Protocols/OgcApi/Edr/` when wiring this lane identified
three schema mismatches that the validator intentionally fails closed on:

1. `EdrObservedProperty.Label` (`EdrModels.cs`) serializes as a plain JSON
   string instead of a BCP 47 i18n object (e.g. `{"en": "band_1"}`).
2. `EdrParameter.Description` (`EdrModels.cs`) serializes as a plain JSON
   string instead of a BCP 47 i18n object.
3. `BuildReferencing()` (`EdrHandler.cs`) emits `TemporalRS` without the
   required `calendar` field (`"Gregorian"` or an `http(s)` URI).

These product fixes are out of scope for `#3400` and are why this lane remains
a nightly observation gate before promotion to a required release gate.

## Promotion criteria

Before changing `required_tier` from `nightly` to a required release gate:

1. Fix the live EDR CoverageJSON 1.0 schema mismatches above.
2. Have the nightly certification orchestrator dispatch
   `coveragejson-conformance-nightly.yml` with `nightly_dispatch_id`, immutable
   `server_image`, `source_sha`, `candidate_cut_at`, and seeded fixture
   coordinates. The workflow side of this contract is in place.
3. Confirm consecutive clean nightly runs with passing digest-bound evidence
   verification.
