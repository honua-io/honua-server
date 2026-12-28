---
type: reference
title: "Agent notes contract"
description: "Versioned JSON schema and generator contract for capability-derived agent notes."
---
# Per-Layer and Per-Operation Agent Notes Contract (v1)

Tracking issue: `#4715`.

Canonical JSON Schema (draft 2020-12):
[`docs/developer/api-specs/agent-note.v1.schema.json`](../../developer/api-specs/agent-note.v1.schema.json).

Generator, drift validator, and unit tests:
[`scripts/ci/fixtures/generate_agent_notes.py`](../../../scripts/ci/fixtures/generate_agent_notes.py).

## Principle: derive, never hand-write

Per-layer and per-operation agent notes (`AGENTS.md`-equivalent) are derived
mechanically from the authoritative catalog (`docs/gis/data/capability-matrix.v1.json`
for operations; live metadata catalog for published layers). Every generated
note pins `source_catalog.path` and `source_catalog.sha256` so drift between a
note and the catalog fails closed.

## Contract shape (`honua.agent-note/v1`)

- Common required fields: `schema`, `kind` (`"layer"` or `"operation"`), `id`,
  `title`, `source_catalog`, `declared_capabilities` (unique non-empty list),
  `stable_urls` (`metadata` path + `mcp_resource` `honua://...` URI),
  `query_patterns`, `caveats`.
- `kind: "layer"` requires `layer_details`: `storage_srid`,
  `reprojection_policy`, `id_allocation`, `fields` (`name`, `type`, `nullable`),
  and optional `license`/`attribution`.
- `kind: "operation"` requires `operation_details`: `capability_key`,
  `category`, `edition`, optional `status`, `maturity_implemented`,
  `maturity_experimental`, and `entry_count`.
- `additionalProperties: false` throughout; credential/token keys are rejected.

## Validation

```bash
python3 scripts/ci/fixtures/generate_agent_notes.py --test
python3 scripts/ci/fixtures/generate_agent_notes.py --check-published
python3 scripts/ci/generate-llms-txt.py --check
```

## Shipped endpoints, resources, and published notes

- Live per-layer HTTP endpoint: `GET /ogc/features/collections/{collectionId}/agents`
  (honors tenant visibility, access policies, disabled protocols, and caller field masks with `Cache-Control: no-store`).
- Live per-process HTTP endpoint: `GET /ogc/processes/processes/{processId}/agents`
  (linked via `rel="describedby"` from `GET /ogc/processes/processes/{processId}`).
- Live MCP resources: `honua://layers/{layerId}/agents` and `honua://operations/{operationId}/agents`.
- Published operation notes: `docs/reference/agent-notes/operations.v1.json` and
  `docs/reference/agent-notes/operations.md`, linked from `docs/llms.txt` and drift-gated in
  `.github/workflows/docs-link-gate.yml`.
