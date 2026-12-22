---
type: reference
title: "ADR-0003: OData v4 Full CRUD in MVP"
description: "Includes full OData v4 CRUD (POST, PATCH, DELETE) alongside read queries on the shared edit pipeline."
---
# ADR-0003: OData v4 Full CRUD in MVP

## Status
Accepted

> **Amendment (2026-12-21):** Full OData v4 CRUD (`POST`, `PATCH`, `DELETE`) plus `$expand` and `$apply` remain live on `origin/trunk` (`src/Honua.Protocols/OData/Features/ODataEndpoints.cs`). The actual routes omit `/v4/` and use integer layer IDs: `/odata/Layers({layerId:int})/Features`, `/odata/Features`, and `/odata/Features(LayerId={layerId:int},ObjectId={objectId:long})` (with layer-scoped aliases). The "MVP"/"Beta" framing and `IFeatureStore` note below are historical.

## Context
Initial MVP plan had OData v4 as read-only, with write operations deferred to Beta. FeatureServer and OGC API Features already support full CRUD.

Questions raised:
- Is read-only OData sufficient for MVP?
- Does excluding writes create inconsistency across protocols?

## Decision
Include full CRUD operations (POST, PATCH, DELETE) in OData v4 for MVP.

**Historical MVP endpoint sketch (see Amendment above for live trunk routes):**
```
POST   /odata/v4/Layers('{id}')/Features        → Create
PATCH  /odata/v4/Layers('{id}')/Features({oid}) → Update
DELETE /odata/v4/Layers('{id}')/Features({oid}) → Delete
```

## Consequences

### Positive
- Consistent capabilities across all three protocols
- Uses same `IFeatureStore` abstraction (no new backend code)
- Complete story for Power BI/Excel users who need to edit data
- Reduces Beta scope

### Negative
- Slightly more MVP implementation work
- OData CRUD less commonly used than query (most BI tools are read-only)

### Notes
- `$expand` and `$apply` are implemented (nested expand paths and advanced aggregation methods are not supported)
- CRUD implementation reuses existing transaction logic
- Same validation and error handling as other protocols
