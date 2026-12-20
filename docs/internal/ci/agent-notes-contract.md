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
python3 scripts/ci/fixtures/generate_agent_notes.py
```

## Remaining work for `#4715`

1. Serve generated per-layer notes at stable URLs alongside OGC/GeoServices
   metadata links and expose both layer and GP operation notes as MCP
   resources.
2. Link every generated note from the OKF bundle `llms.txt`.
3. Wire `generate_agent_notes.py` into the docs gate once generated note
   snapshots are published.
