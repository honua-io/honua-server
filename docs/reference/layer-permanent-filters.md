---
type: reference
title: "Per-layer permanent filters"
description: "Configure server-enforced definition queries on individual published layers, combine them with dataset filters and row-level security, and govern updates with approvals."
resource: "honua://capability/serve.ogc-api-features"
---
# Per-layer permanent filters

Honua supports two levels of server-enforced permanent filters so a single PostGIS dataset can back multiple published layers with distinct row subsets (also known as definition queries):

| Scope | Admin API route | Applies to |
| --- | --- | --- |
| Dataset-wide permanent filter | `GET`, `PUT /api/v1/admin/metadata/layers/{storageLayerId}/filter` | Every published layer backed by that dataset |
| Per-layer permanent filter | `GET`, `PUT /api/v1/admin/metadata/published-layers/{layerId}/filter` | Only the selected published layer (`MetadataV2Layer`) |

## Composition with dataset filters and row-level security

Every read path combines all active server-side filters with logical `AND` before applying caller query predicates:

```text
effective filter =
  dataset permanent filter
  AND published-layer permanent filter
  AND row-level security
  AND caller query filter
```

Callers cannot widen, override, or bypass a permanent filter through protocol query parameters. The combined filter is enforced across FeatureServer queries and statistics, MapServer rendering, OGC API Features, WFS 2.0, OData v4, gRPC feature reads, MVT vector tiles, realtime streams, attachments, replica conflict review, bulk exports, and MCP `honua_query_features`.

## Supported languages and validation

Both dataset and per-layer filter endpoints accept the same JSON payload shape:

```json
{
  "permanentFilter": {
    "expression": "status = 'active' AND region = 'west'",
    "language": "geoservices-sql"
  }
}
```

- Supported `language` values: `geoservices-sql` (default), `cql2-text`, and `cql2-json`. See [CQL2 and filtering](cql2-and-filtering.md) for the verified operator and predicate sets.
- Send `{"permanentFilter": null}` to clear the stored filter.
- Expressions are parsed, normalized, and translated against the dataset's declared schema fields before persistence. Unknown fields, invalid syntax, expressions over 4,096 characters, or non-feature/non-table datasets return `400 Bad Request` without modifying metadata.

## Publishing multiple filtered layers from one dataset

Publish two layers referencing the same underlying dataset and assign a distinct permanent filter to each publication's `layerId`:

1. Set a baseline dataset filter on `/api/v1/admin/metadata/layers/{storageLayerId}/filter` if every layer over the dataset must exclude archived or soft-deleted rows.
2. Set layer-specific filters on `/api/v1/admin/metadata/published-layers/{layerId}/filter` for each published layer (for example, `status = 'open'` on one layer and `status = 'closed'` on another).
3. Updating one publication's filter invalidates that layer's catalog cache without altering other publications over the same dataset.

## Caching and export safety

- Layers with an active dataset or per-layer permanent filter bypass shared MVT tile caching so filtered row subsets cannot leak into shared caches.
- Filtered layers are ineligible for unauthenticated public CDN export promotion.
- Live layer agent notes report that a server-enforced definition filter is active without disclosing raw filter SQL expressions.

## Governance and agent approval boundary

Permanent filter updates control row visibility and therefore enforce the access-grant approval boundary:

- Direct agent writes to `PUT /api/v1/admin/metadata/layers/{storageLayerId}/filter` and `PUT /api/v1/admin/metadata/published-layers/{layerId}/filter` are refused unless approved through a governed proposal.
- Administrators and Console users edit both the dataset filter and the published layer's own filter in the Layer settings view, with the inherited dataset filter shown alongside the layer filter so the combined `AND` semantics remain visible.
- See [How to approve an agent-proposed change](../guides/secure/approve-agent-changes.md) and [Connections and layers](admin-api/connections-and-layers.md#dataset-and-per-layer-permanent-filters) for the full admin route reference.

## Related pages

- [CQL2 and filtering](cql2-and-filtering.md)
- [Connections and layers (Admin API)](admin-api/connections-and-layers.md)
- [Control access to services and layers](../guides/secure/access-control.md)
