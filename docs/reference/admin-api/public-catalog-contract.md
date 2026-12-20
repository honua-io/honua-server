---
type: reference
title: "Public catalog contract (post-ADR-0081)"
description: "Surviving service and layer listing contract for the public catalog API, grounded in PublishedMetadataProjection and ADR-0081."
---
# Public Catalog Contract (Post-ADR-0081)

This page reconciles the public catalog contract for services and layers against
what is implemented on `trunk` and against
[ADR-0081](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md).

## Scope Reconciliation (ADR-0081)

- **Retired / void:** The earlier requirement to list published **Studio apps** and
  maintain bidirectional Studio-app-to-service lineage is void under ADR-0081, which
  retired Studio, its `studio_*` / `package_drafts` tables, and `IStudioPackageStore`.
- **Surviving:** Listing and discovery of **services and layers** (plus hosted
  content publications where explicitly published via `IContentPublicationService`)
  remains active and builds on the shared metadata projection.

If application entries are later desired in the public catalog, a new contract
must specify their authoritative non-Studio source (for example, hosted
publications under `/api/v1/console/publications`).

## Existing Foundation on `trunk`

The catalog builds on one read projection rather than a second write path or
access vocabulary:

| Component | Source | Role |
|---|---|---|
| `PublishedMetadataProjection` | `src/Honua.Core/Core/Features/Metadata/Services/PublishedMetadataProjection.cs` | Projects routable services and publications from Metadata v2 using `IAccessPolicyEvaluator` and `IPortalResourceReadAuthorizer`. Reuses `PortalAccessLevels` (`public`, `org`, `private`) and `MetadataV2ServicePaths` URL logic. |
| `ConsoleContentEndpoints` | `src/Honua.Server/Features/Console/ConsoleContentEndpoints.cs` | Authenticated content listing, search, item read, and provenance at `/api/v1/console/content` (`ProjectedConsoleContentStore`). |
| `ConsoleOpenDataPublicEndpoints` | `src/Honua.Server/Features/Console/ConsoleOpenDataPublicEndpoints.cs` | Anonymous open-data projection at `/api/v1/open-data/datasets` and `/api/v1/open-data/stac` (`AllowAnonymous`, `NoCache`, gated by `RuntimeServerSettings.PublicCatalogEnabled`). |
| `ContentPublicationEndpoints` | `src/Honua.Server/Features/Console/Publications/ContentPublicationEndpoints.cs` | Native hosted publication lifecycle backed by `IContentPublicationService` at `/api/v1/console/publications`. |
| `OgcRecordsEndpoints` | `src/Honua.Protocols/OgcApi/Records/OgcRecordsEndpoints.cs` | Standards-based catalog surface at `/ogc/records` (`collections`, `items`, `items/{recordId}`). |

## Surviving Service and Layer Listing Contract

1. **Single access vocabulary and no leakage**
   - Every visible item derives its access tier (`public`, `org`, `private`) through
     `PublishedMetadataProjection.DeriveAccessTier` using the same access-policy
     evaluator and portal resource read authorizer as the Portal facade.
   - Restricted, unknown, ineligible, unpublished, and missing items return the same
     `404` envelope (`"Open-data dataset not found."` on `/api/v1/open-data/*`) with
     no title or identity disclosure.
   - Facet counts, search results, and paging totals must be computed strictly over
     the caller's visible set so restricted items never leak through counts.
   - Anonymous open-data routes run with `NoCache` and honor
     `RuntimeServerSettings.PublicCatalogEnabled=false` by answering `404` as if
     nothing were published.

2. **Distributable item types**
   - Surviving anonymous open-data distributable types in
     `ConsoleOpenDataPublicEndpoints` are `Layer`, `Service`, and `OpenData`.
   - Studio apps are excluded permanently.

3. **Service and layer projection shape**
   - Per service: `title`, `description`, `owner`, timestamps, folder path, spatial
     extent, visible layer list, and canonical protocol endpoint links derived from
     `MetadataV2ServicePaths` and active protocol capabilities (GeoServices REST,
     OGC API Features/Tiles/Maps, WMS, WMTS, WFS, STAC, vector tiles).
   - Bounded paging applies on list endpoints (`DefaultListLimit = 25`,
     `MaxListLimit = 50` on `/api/v1/open-data/datasets`).

4. **Hidden-from-catalog semantics**
   - Layers marked hidden from catalog remain directly requestable on their data
     endpoints while staying omitted from catalog listings, search results, facet
     counts, and `/ogc/records`.

## Remaining Implementation Work

The following items remain to be implemented or verified against live HTTP tests:

- Unified anonymous/authenticated catalog search with text, type, protocol, folder,
  tag, and owner facets (with leak-free counts), plus bbox and time filters.
- Enforcement and integration tests proving hidden-from-catalog layers stay omitted
  from listings and `/ogc/records` while remaining directly requestable.
- Typed SDK client support for the surviving service/layer listing contract.
- Optional non-Studio application-source definition if hosted publications should
  appear alongside services and layers.
