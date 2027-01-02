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
| `executed_requests` | Non-empty array of sanitized replayable protocol requests (`protocol`, `method`, `path`, optional `query_canonical` or `query_canonical_sha256`, optional `body_sha256`, required `response_sha256`, optional `partial_response`). |
| `result_digest` | Lowercase `sha256:<64 hex>` digest over the canonical serialized tool result payload. |
| `receipt_id` | Opaque receipt identifier resolvable through the Honua evidence surface. |
| `executed_at` | Timezone-aware RFC 3339 timestamp (`executed_at >= candidate.candidate_cut_at` when both are present). |

Optional fields:

- `evidence_receipt_schema`: `"honua.certification-evidence-receipt/v2"` when
  linked to a v2 certification/evidence receipt.
- `geoprocessing`: `{ job_id, status?, artifacts: [{ artifact_id, sha256?, bytes?, reference_sha256? }] }`
  for geoprocessing tool answers and terminal failure receipts. `sha256` and
  `bytes` describe the artifact content and appear only for inline artifacts,
  whose content the server holds while it answers. `reference_sha256` is the
  digest of the stored artifact reference, not of its content.
- `legacy_provenance_uri`: pointer to `honua://results/<id>/provenance`.

`query_canonical` is always complete. When the canonical query is longer than
4096 characters it is left out and `query_canonical_sha256` carries the digest
of the full string, so a reader can tell that the request had parameters that
the envelope does not list.

A `honua_render_map` answer that draws layers from several services records one
export request per service. No single request returns the combined image, so
each one sets `partial_response: true` and `response_sha256` is the digest of
the combined image.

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

## Runtime wiring and conformance

1. `McpDataAccessSurface.InvokeWithProvenanceAsync` wraps every `tools/call` in
   an `McpProvenanceScope` and attaches the validated
   `honua.mcp-answer-provenance/v1` envelope (`answerProvenance`) for layer
   reads (`honua_query_features`, `honua_describe_layer`, `honua_render_map`)
   and geoprocessing results (`honua_get_job_results`).
2. `PostgresMcpProvenanceReceiptStore` (table `mcp_provenance_receipts`,
   registered by `AddPostgresSharedState` with `IExpiredRowSweep` TTL cleanup)
   persists caller-scoped receipts across server instances and restarts for
   their 30-day TTL, resolvable via `honua://receipts/{receiptId}` with tenant
   and actor/admin isolation; hosts without a system database fall back to
   `InMemoryMcpProvenanceReceiptStore`.
3. The schema is pinned in the conformance schema index at
   `tests/dotnet/Honua.Ai.Tests/ConformanceSchemas/geospatial-mcp/index.json`
   (`common/answer-provenance.schema.json`, verified byte-identical to
   `docs/developer/api-specs/mcp-answer-provenance.v1.schema.json`).
4. `McpProvenanceReplayTests` (unit) and `McpAnswerProvenanceHttpReplayTests`
   (HTTP integration) verify envelope validation, receipt resolution, live
   protocol replay of `executed_requests`, and deterministic `result_digest`
   reproduction on the same candidate digest.

## Candidate identity environment variables

`DefaultMcpCandidateIdentityProvider` resolves `candidate` metadata once at
startup from environment variables:

- `HONUA_CANDIDATE_SOURCE_SHA`: 40-character lowercase hex Git commit SHA for
  `candidate.source_sha`. When unset, the provider falls back to the 40-character
  commit SHA stamped in assembly build metadata (`AssemblyInformationalVersion`).
  If unset with no assembly commit SHA, or if malformed, a warning is logged and
  the provider falls back to assembly metadata (when available) or the all-zero
  placeholder.
- `HONUA_CANDIDATE_IMAGE_DIGEST`: `sha256:<64 lowercase hex>` container image
  digest for `candidate.image_digest`. When unset or malformed, a warning is
  logged and the all-zero placeholder is used.
- `HONUA_CANDIDATE_CUT_AT`: optional RFC 3339 timestamp for
  `candidate.candidate_cut_at`.
