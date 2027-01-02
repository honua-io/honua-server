---
type: reference
title: "Enrichment catalog"
description: "Reference for the managed enrichment-dataset catalog: domain types, Postgres storage, configuration fallback, validation rules, cache invalidation, and REST contract."
resource: "honua://capability/enrichment.datasets"
---
# Enrichment catalog

The enrichment catalog backs the managed reference-layer registry used by the data enrichment API (`POST /api/enrich` and the async `enrichment.enrich` geoprocessing job). For usage walkthroughs, spatial-join semantics, and async job behavior, see the [Data enrichment API guide](../guides/operate/data-enrichment.md).

## Architecture and registration

| Layer | Type / file | Responsibility |
| --- | --- | --- |
| Core domain | `src/Honua.Core/Core/Features/EnrichmentCatalog/Domain/` | `EnrichmentDatasetRecord`, `EnrichmentDatasetDefinition`, `EnrichmentDatasetCategories`, `EnrichmentDatasetAlreadyExistsException` |
| Core abstractions | `src/Honua.Core/Core/Features/EnrichmentCatalog/Abstractions/` | `IEnrichmentDatasetCatalogStore`, `IEnrichmentDatasetResolver` |
| Postgres store | `src/Honua.Db/Postgres/Features/EnrichmentCatalog/` | `PostgresEnrichmentDatasetCatalogStore` (`honua.enrichment_datasets`, migration 072) and `AddPostgresEnrichmentDatasetCatalog` |
| Server services | `src/Honua.Server/Features/DataEnrichment/` | `EnrichmentDatasetCatalogService` (merges managed + config catalogs, caches), `EnrichmentCatalog` (config-only catalog), `EnrichmentDatasetResolver`, `EnrichmentDatasetValidation` |
| Server endpoints | `DataEnrichmentEndpoints.cs`, `EnrichmentDatasetAdminEndpoints.cs` | Mapped by `endpoints.MapDataEnrichmentEndpoints(plane)` in `FeatureRegistrationExtensions.cs` |

`AddPostgresEnrichmentDatasetCatalog` registers `IEnrichmentDatasetCatalogStore` only when `DataSource:Provider` is empty/whitespace or one of `postgres`, `postgresql`, or `postgis` (case-insensitive). On non-Postgres profiles, `EnrichmentDatasetAdminEndpoints` no-ops and only configuration-driven datasets are served.

## Routes, surface plane, and gating

| Method | Path | Surface plane | Auth | Notes |
| --- | --- | --- | --- | --- |
| `GET` | `/api/enrich/catalog` | Public | Anonymous | Config-driven catalog only (`DataEnrichment:Datasets`); back-compat |
| `GET` | `/api/enrich/datasets` | Public | Anonymous | Merged managed + config catalog, filtered to caller's edition (`minimumEdition <= edition`) |
| `GET` | `/api/enrich/datasets/{id}` | Public | Anonymous | Single dataset from merged catalog, edition-filtered (`404` if missing or above caller's edition) |
| `POST` | `/api/enrich/datasets` | Admin | `RequireAdminAuthorization`, `RequirePlatformAdminAuthority` | Register a managed dataset (`201 Created`, `409 Conflict` on duplicate ID); Postgres-only |
| `PUT` | `/api/enrich/datasets/{id}` | Admin | `RequireAdminAuthorization`, `RequirePlatformAdminAuthority` | Update an existing managed dataset (`200 OK`, `404` if missing); Postgres-only |
| `DELETE` | `/api/enrich/datasets/{id}` | Admin | `RequireAdminAuthorization`, `RequirePlatformAdminAuthority` | Deregister a managed dataset (`204 No Content`, `404` if missing); Postgres-only |
| `POST` | `/api/enrich` | Public | `RequireAuthorization` | Execute synchronous enrichment against a registered source layer |

Every route above enforces the `analytics.spatial-join` entitlement via `DataEnrichmentRequestHandlers.RequireEnrichmentEntitlement` and returns `402 Payment Required` without it.

## Managed vs. configuration-driven datasets

`EnrichmentDatasetCatalogService` merges two sources:

1. **Managed registry (`source: "managed"`):** Stored in `honua.enrichment_datasets`. Authoritative when a managed record shares an `id` with a config entry (case-insensitive).
2. **Configuration catalog (`source: "config"`):** Bound from `DataEnrichment:Datasets` (`EnrichmentCatalogOptions` / `EnrichmentDatasetOptions`). On duplicate config `key` values, last write wins. Config entries surface `minimumEdition: "Pro"` and `null` for `geometryType`, `provenance`, `attribution`, and `license`.

### Caching and invalidation

- `EnrichmentDatasetCatalogService` caches the full list of managed records under key `enrich:datasets:all` scoped via `CatalogCacheKeys.ScopeKeyAsync` with a `10-minute` TTL (`CacheTtl`).
- Register, update, and deregister call `InvalidateAsync`, which rotates the schema's generation key (`CatalogCacheKeys.GetGenerationStateKey`) with `CatalogCacheKeys.MetadataGenerationTtl`.
- `ResolveAsync(idOrKey)` queries `_store.GetAsync(idOrKey)` directly (falling back to `_configCatalog.Resolve(idOrKey)`).

## Dataset metadata and request DTOs

### `EnrichmentDatasetMetadata` (returned by `GET /api/enrich/datasets`, `GET /api/enrich/datasets/{id}`, `POST`, `PUT`)

| Field | Type | Notes |
| --- | --- | --- |
| `id` | string | Unique slug (or config `key`) |
| `title` | string | Display title (config fallback uses `displayName ?? key`) |
| `category` | string | `boundary`, `demographic`, or `poi` |
| `layerId` | int | Backing registered layer ID |
| `geometryType` | string? | Optional geometry type description |
| `attributes` | string[] | Joinable attributes (`join_attributes` column in Postgres) |
| `defaultPredicate` | string | `intersects` (default), `contains`, `within`, or `dwithin` |
| `distanceMeters` | double? | Default radius for `dwithin` |
| `provenance` | string? | Optional provenance note |
| `attribution` | string? | Provider attribution string downstream consumers must surface; `POST /api/enrich` emits it in `X-Honua-Data-Attribution` as printable ASCII (literal `%` escaped as `%25`, non-ASCII percent-encoded as UTF-8, and control characters in legacy rows collapsed to a single space) |
| `license` | string? | Optional license label |
| `minimumEdition` | string | `Community`, `Pro` (default), or `Enterprise` |
| `source` | string | `"managed"` or `"config"` |

### `RegisterEnrichmentDatasetRequest` (`POST`) / `UpdateEnrichmentDatasetRequest` (`PUT`)

`RegisterEnrichmentDatasetRequest` accepts all metadata fields above except `source`. `UpdateEnrichmentDatasetRequest` accepts the same fields except `id` and `source`; omitted (`null`) fields preserve the existing record's values.

### `EnrichmentCatalogResponse` (`GET /api/enrich/catalog`)

Returns `{ datasets: [{ key, displayName?, category?, defaultPredicate, attributes }] }` sourced solely from `DataEnrichment:Datasets`.

## Validation rules (`EnrichmentDatasetValidation`)

| Field | Rule |
| --- | --- |
| `id` | Required on `POST`; length `1..100`; matches `^[a-z0-9][a-z0-9-]*$` (lowercase slug starting with a letter or digit). |
| `title` | Required on `POST` (preserved if omitted on `PUT`); length `1..200`. |
| `category` | Optional (defaults to `boundary`); one of `boundary`, `demographic`, `poi` (normalized lowercase). |
| `layerId` | Required on `POST`; integer `>= 0`. |
| `defaultPredicate` | Optional (defaults to `intersects`); one of `intersects`, `contains`, `within`, `dwithin` (normalized lowercase). |
| `distanceMeters` | If provided, must be a finite number `> 0`. When `defaultPredicate` is `dwithin`, must not exceed `LimitsOptions.Analytics.MaxDWithinDistanceMeters`. |
| `minimumEdition` | Optional (defaults to `Pro`); exact enum name among `Community`, `Pro`, `Enterprise` (case-insensitive; numeric or composite values are rejected). |
| `attributes` | Optional; blank entries are dropped and remaining entries trimmed. |
| `attribution` | Optional; single line of printable characters without control characters (`char.IsControl`, U+2028, or U+2029). |
