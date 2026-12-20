---
type: reference
title: "MCP answer provenance contract"
description: "Versioned JSON schema and offline validator contract for MCP answer provenance envelopes."
---
# MCP Answer Provenance Envelope v1

Tracking issue: `#4716`.

Canonical JSON Schema (draft 2020-12):
[`docs/developer/api-specs/mcp-answer-provenance.v1.schema.json`](../../developer/api-specs/mcp-answer-provenance.v1.schema.json).

Validator and unit tests:
[`scripts/ci/fixtures/validate_mcp_answer_provenance.py`](../../../scripts/ci/fixtures/validate_mcp_answer_provenance.py).

## Purpose

Every MCP tool answer that reads or computes over layers must be verifiable
against the exact server candidate, layer versions, and protocol requests that
produced it. This envelope binds MCP tool answers using the same immutable
identity discipline as `honua.certification-evidence-receipt/v2`, while staying
additive alongside the existing `geospatial-mcp` `ProvenanceRecord` resource
(`honua://results/{result_package_id}/provenance`,
`tests/dotnet/Honua.Ai.Tests/ConformanceSchemas/geospatial-mcp/resources/provenance.schema.json`).

## Required fields

| Field | Contract |
| --- | --- |
| `schema` | Constant `"honua.mcp-answer-provenance/v1"`. |
| `candidate` | Immutable `source_sha` (40-char lowercase hex), `image_digest` (`sha256:<64 hex>`), and optional timezone-aware `candidate_cut_at`. |
| `layers` | Non-empty array of unique `{ layer_id, version, resource_uri?, source_revision? }` entries. |
| `executed_requests` | Non-empty array of sanitized replayable protocol requests (`protocol`, `method`, `path`, optional `query_canonical`, optional `body_sha256`, required `response_sha256`). |
| `result_digest` | Lowercase `sha256:<64 hex>` digest over the canonical serialized tool result payload. |
| `receipt_id` | Opaque receipt identifier resolvable through the Honua evidence surface. |
| `executed_at` | Timezone-aware RFC 3339 timestamp (`executed_at >= candidate.candidate_cut_at` when both are present). |

Optional fields:

- `evidence_receipt_schema`: `"honua.certification-evidence-receipt/v2"` when
  linked to a v2 certification/evidence receipt.
- `geoprocessing`: `{ job_id, status?, artifacts: [{ artifact_id, sha256, bytes? }] }`
  for geoprocessing tool answers and terminal failure receipts.
- `legacy_provenance_uri`: pointer to `honua://results/<id>/provenance`.

## Security rules

- `additionalProperties: false` at every object level so secret headers, stack
  traces, paths, and ad-hoc fields fail closed.
- `executed_requests[*].path` forbids query strings and fragments.
- Credential fields (`authorization`, `cookie`, `x-api-key`, `api_key`, `token`,
  `access_token`, `secret`) and credential query parameters are rejected.

## Validation

```bash
python3 scripts/ci/fixtures/validate_mcp_answer_provenance.py --test
python3 scripts/ci/fixtures/validate_mcp_answer_provenance.py
```

## Remaining work for `#4716`

1. Emit `honua.mcp-answer-provenance/v1` blocks from MCP tool handlers in
   `src/Honua.Ai/` for layer reads and geoprocessing results.
2. Pin the schema in `geospatial-mcp`'s `index.json` conformance catalog.
3. Add a replay conformance integration test that re-executes
   `executed_requests` against the same `candidate.image_digest` and verifies
   the reproduced `result_digest`.
