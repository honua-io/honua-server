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
| `PublishedMetadataProjection` | `src/Honua.Core/Core/Features/Metadata/Services/PublishedMetadataProjection.cs` | Projects routable, advertised services and publications from Metadata v2 using `IAccessPolicyEvaluator` and `IPortalResourceReadAuthorizer`. Reuses `PortalAccessLevels` (`public`, `org`, `private`) and `MetadataV2ServicePaths` URL logic. |
| `PublicCatalogEndpoints` | `src/Honua.Server/Features/Catalog/PublicCatalogEndpoints.cs` | Unified anonymous-capable and authenticated catalog listing and per-service detail at `/api/v1/catalog` and `/api/v1/catalog/services/{serviceId}` (`PublicCatalogQueryService`, `ServiceProtocolLinkBuilder`, `NoCache`, gated for anonymous callers by `RuntimeServerSettings.PublicCatalogEnabled`). |
| `ConsoleContentEndpoints` | `src/Honua.Server/Features/Console/ConsoleContentEndpoints.cs` | Authenticated content listing, search, item read, and provenance at `/api/v1/console/content` (`ProjectedConsoleContentStore`). |
| `ConsoleOpenDataPublicEndpoints` | `src/Honua.Server/Features/Console/ConsoleOpenDataPublicEndpoints.cs` | Anonymous open-data projection at `/api/v1/open-data/datasets` and `/api/v1/open-data/stac` (`AllowAnonymous`, `NoCache`, gated by `RuntimeServerSettings.PublicCatalogEnabled`). |
| `ContentPublicationEndpoints` | `src/Honua.Server/Features/Console/Publications/ContentPublicationEndpoints.cs` | Native hosted publication lifecycle backed by `IContentPublicationService` at `/api/v1/console/publications`. |
| `OgcRecordsEndpoints` | `src/Honua.Protocols/OgcApi/Records/OgcRecordsEndpoints.cs` | Standards-based catalog surface at `/ogc/records` (`collections`, `items`, `items/{recordId}`). |

## Surviving Service and Layer Listing Contract

1. **Single access vocabulary and no leakage**
   - Every visible item derives its access tier (`public`, `org`, `private`) through
     `PublishedMetadataProjection.DeriveAccessTier` using the same access-policy
     evaluator and portal resource read authorizer as the Portal facade.
   - Restricted, unknown, ineligible, unpublished, unadvertised, and missing items return
     `404` (`"Catalog resource not found."` on `/api/v1/catalog/*`, `"Open-data dataset not found."`
     on `/api/v1/open-data/*`) with no title or identity disclosure.
   - Facet counts (`types`, `protocols`, `folders`, `tags`, `owners`), search results,
     folder service counts, and paging totals are computed strictly over the caller's
     visible, advertised set so restricted or hidden items never leak through counts.
   - Responses emit `Cache-Control: private, no-store` with `Vary: Authorization, Cookie, X-API-Key`
     and honor `RuntimeServerSettings.PublicCatalogEnabled=false` for anonymous callers by
     answering `404` as if nothing were published.

2. **Unified search, filters, and paging (`/api/v1/catalog`)**
   - Supports `q` (text), `type` (`service`, `layer`, `folder`), `protocol`, `folder`,
     `tag`, `owner`, `bbox` (`minX,minY,maxX,maxY`), `datetime` (or `time`, ISO-8601
     instant or interval), `sort` (`title`, `-title`, `-updated`, `-created`),
     `limit` (`1..50`, default `25`), and opaque `cursor` continuation tokens.
   - Folders appear only when they contain at least one service visible and advertised
     to the caller.

3. **Per-service detail and protocol links (`/api/v1/catalog/services/{serviceId}`)**
   - Per service: `title`, `description`, `owner`, timestamps (`createdAt`, `updatedAt`),
     folder path, spatial extent, temporal extent, visible advertised layer list, and
     canonical protocol endpoint links intersected with the public capability manifest
     and per-layer `disabledProtocols` settings (GeoServices REST, OGC API Features/Tiles/Maps,
     WMS, WMTS, WFS, WCS, STAC, vector tiles, OData, gRPC).

4. **Hidden-from-catalog semantics (`advertised: false`)**
   - Publications (`MetadataV2Layer`) carry an optional `advertised` boolean (default `true`).
   - When `advertised` is `false`, the layer is omitted from `/api/v1/catalog`, facet counts,
     `/ogc/records`, Portal/Console browse projections, GeoServices service/catalog metadata,
     OGC API Features/Tiles/Maps collections lists, WMS/WMTS/WFS/WCS `GetCapabilities`, and
     STAC catalog/collection listings, while remaining directly requestable by name/id on
     its data endpoints under the same access policy.
   - Setting lifecycle/enable status off (`status.lifecycle` disabled/retired) remains the
     hard off switch that blocks direct data requests as well.

## Follow-up Outside `honua-server`

- Typed SDK client bindings for `/api/v1/catalog` and `/api/v1/catalog/services/{serviceId}`
  belong in the client SDK repositories.
- Optional non-Studio hosted application entries remain gated on a separate product decision.
