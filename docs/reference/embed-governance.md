---
type: reference
title: "Embed governance"
description: "Reference for embed keys, runtime policy evaluation, redacted embed analytics ingestion, usage aggregation, storage, and security constraints."
---
# Embed governance

Embed governance issues scoped browser embed keys (`embk_...`), evaluates origin/service/content/tenant/rate-limit policy on behalf of embedded widgets, ingests redacted analytics events, and exposes aggregated usage reports to platform administrators.

## Routes

All routes use API version `1.0` (`/api/v{version:apiVersion}/...`).

### Admin routes (`EmbedGovernanceEndpoints`)

Mapped on the admin surface (`ServerSurfacePlaneEndpoints.cs`) with `TenantIndependentControlPlaneMetadata.Instance`:

| Method | Path | Additional auth beyond Admin + Platform admin authority | Purpose |
| --- | --- | --- | --- |
| `GET` | `/api/v1/admin/embed/keys/` | — | List embed keys (returns `EmbedKeyResponse[]`; raw secret is never returned) |
| `POST` | `/api/v1/admin/embed/keys/` | `AgentApprovalFilter.AccessGrants`, `RequireCredentialManagementAuthority` | Create an embed key (returns `201 Created` with one-time `key` secret) |
| `GET` | `/api/v1/admin/embed/keys/{id:guid}` | — | Fetch metadata for one embed key |
| `POST` | `/api/v1/admin/embed/keys/{id:guid}/rotate` | `AgentApprovalFilter.AccessGrants`, `RequireCredentialManagementAuthority` | Rotate an active/expired key (returns new one-time `key` secret; `404` if missing or revoked) |
| `POST` | `/api/v1/admin/embed/keys/{id:guid}/revoke` | `RequireAdminCredentialManagementAuthorization` | Revoke an embed key |
| `GET` | `/api/v1/admin/embed/usage/` | — | Query aggregated embed analytics |

Admin responses are wrapped in `ApiResponse<T>`. Key create, rotate, and revoke emit audit events (`embed_key.create`, `embed_key.rotate`, `embed_key.revoke`).

### Public embed routes (`EmbedPolicyEndpoints`)

Mapped with `AllowAnonymous()`, `RequireCors(CorsConfiguration.EmbedPolicy)`, and `CacheOutput(policy => policy.NoCache())`:

| Method | Path | Purpose |
| --- | --- | --- |
| `GET` | `/api/v1/embed/policy` | Evaluate the embed key against `Origin` and optional query params (`serviceId`, `contentId`, `tenantId`); returns `EmbedPolicyResponse` (not wrapped in `ApiResponse<T>`) |
| `POST` | `/api/v1/embed/analytics` | Ingest a batch of redacted analytics events (returns `ApiResponse<EmbedAnalyticsIngestResponse>`) |

Public routes authenticate with the raw embed key supplied via header `X-Honua-Embed-Key` (checked first) or query parameter `?key=`. Missing or invalid keys return `401 Unauthorized`.

Because browser CORS preflight is allowed from any origin under `CorsConfiguration.EmbedPolicy`, the handler's per-key origin allow-list is the authoritative gate. On an allowed `GET /api/v1/embed/policy` call with a non-empty `Origin` header, the handler echoes `Access-Control-Allow-Origin` and appends `Vary: Origin`. Output caching is explicitly disabled because responses depend on the embed key, `Origin`, revocation state, and rate budget.

---

## Embed keys and scopes

### Key format and status

- `EmbedKeyMaterial.Generate()` produces `embk_` followed by 32 random bytes encoded as unpadded base64url.
- Stored keys keep a SHA-256 hash (`KeyHash`) and a 14-character display prefix (`KeyPrefix`).
- `EmbedKeyStatus` values (serialized lowercase in `EmbedKeyResponse.status`): `active`, `expired` (`ExpiresAt <= now`), `revoked` (`RevokedAt != null`).

### Create request (`CreateEmbedKeyRequest`)

| Field | Type | Required | Constraints / defaults |
| --- | --- | --- | --- |
| `name` | string | Yes | Length `1..120` |
| `scope` | `EmbedKeyScopeDto` | Yes | See below |
| `expiresAt` | timestamp | No | Optional UTC expiration |

`EmbedKeyScopeDto`:

| Field | Type | Notes |
| --- | --- | --- |
| `allowedEmbedOrigins` | string[] | Required on creation; at least one valid `http` or `https` origin (scheme, host, and optional port only — no path, query, fragment, wildcards `*`, `?`, `#`, `@`, `\`, or control chars). Duplicates are removed case-insensitively. |
| `allowedServiceOrigins` | string[] | Optional. Empty list allows any service; non-empty restricts to listed entries (or `*`). |
| `allowedContentIds` | string[] | Optional. Empty list allows any content ID; non-empty restricts to listed entries (or `*`). |
| `tenantId` | string | Optional bound tenant. |
| `integrationId` | string | Optional integration identifier. |
| `edition` | string | Optional edition label surfaced in policy response. |
| `rateLimitRequestsPerWindow` | int | Must be `>= 0`. `0` disables rate limiting. |
| `rateLimitWindowSeconds` | int | Values `<= 0` default to `60`. |

> **Evaluator vs. API validation note:** `EmbedPolicyEvaluator` supports `*`, `*.example.com` subdomain suffixes, and bare host entries in `AllowedEmbedOrigins` (for example, when records are constructed directly in core/tests), whereas `POST /api/v1/admin/embed/keys/` strictly rejects wildcards and requires full `http`/`https` origins.

### Policy evaluation (`EmbedPolicyEvaluator`)

`GET /api/v1/embed/policy` evaluates in order:

1. Key must be `active` (`KeyInactive`).
2. Request `Origin` must satisfy `AllowedEmbedOrigins` (`OriginNotAllowed`). Empty allow-lists deny every origin.
3. `serviceId` must satisfy `AllowedServiceOrigins` (`ServiceNotAllowed`). When restricted, an omitted `serviceId` is denied.
4. `contentId` must satisfy `AllowedContentIds` (`ContentNotAllowed`). When restricted, an omitted `contentId` is denied.
5. If both key `tenantId` and query `tenantId` are present, they must match case-insensitively (`TenantMismatch`).
6. Requests consumed in the current window must not exceed `rateLimitRequestsPerWindow` when `> 0` (`RateLimited`).

Denied requests return `403 Forbidden` with `embed policy denied: <Reason>`, record a `PolicyDenial` analytics event, and emit an authorization audit event (`embed_policy.deny`).

Allowed policy responses include `capabilities: ["view", "search", "identify"]` alongside the key's scope fields and `rateLimit: { requestsPerWindow, windowSeconds }`.

---

## Analytics ingestion and usage queries

### `POST /api/v1/embed/analytics`

- Authenticates the embed key, checks key status, `Origin`, and rate budget (`EvaluateRequestAccess`).
- Accepts `{ "events": [ ... ] }` with `1..100` events (`MaxAnalyticsEventsPerRequest = 100`).
- Validation is **all-or-nothing**: if any event fails validation (`400`) or scope evaluation (`403`), no event in the batch is persisted.
- Each `EmbedAnalyticsEventDto` supports: `eventType` (required), `integrationId`, `tenantId`, `origin`, `serviceId`, `layerId`, `denyReason`, `occurredAt`.
- `eventType` enum values: `View`, `ConfigChange`, `Search`, `Identify`, `PolicyDenial` (parsed case-insensitively).
- `denyReason` enum values: `None`, `KeyInactive`, `OriginNotAllowed`, `ServiceNotAllowed`, `ContentNotAllowed`, `TenantMismatch`, `RateLimited` (parsed case-insensitively).
- **Redaction and anti-spoofing:**
  - Any string field containing `embk_` is rejected (`400`) before persistence.
  - `EmbedAnalyticsValidator` enforces a `512`-character max length on `IntegrationId`, `TenantId`, `Origin`, `ServiceId`, and `LayerId`.
  - Server overwrites `IntegrationId` and `TenantId` from the key's scope, sets `Origin` from the request's normalized `Origin` header, and clamps `occurredAt` to `±5 minutes` of server UTC time.
  - Each event's `serviceId`, `layerId` (checked as `contentId`), and client-supplied `tenantId` are verified against the key's scope (`EvaluateEventScope`).

### `GET /api/v1/admin/embed/usage/`

Query parameters:

| Parameter | Notes |
| --- | --- |
| `groupBy` | Optional `EmbedUsageDimension` (case-insensitive): `Integration`, `Tenant`, `Origin`, `Service`, `Layer`, `EventType` (default). Unknown values return `400`. |
| `integrationId`, `tenantId`, `origin`, `serviceId`, `layerId` | Optional equality filters |
| `eventType` | Optional `EmbedAnalyticsEventType` filter (case-insensitive). Unknown values return `400`. |

Response (`EmbedUsageResponse`) returns `{ groupBy, total, aggregates: [{ key, count }] }`. `EmbedUsageReport.MaxAggregates` caps returned buckets at `1000` (largest first); `total` still counts all matching events.

---

## Storage and background writer

Registration lives in `src/Honua.Server/Startup/ConsoleStateStoreRegistration.cs`:

- **With a system database:**
  - `PostgresEmbedKeyStore` persists embed key records via `ConsoleStateStorage` (`embed-key` document type) and shared per-key rate-window counters/last-used timestamps in `$HonuaSchema$.embed_key_usage` (migration `201_CreateEmbedKeyUsage.sql`).
  - `PostgresEmbedAnalyticsStore` persists redacted analytics in `$HonuaSchema$.embed_analytics_events` (migration `245_CreateEmbedAnalyticsEvents.sql`).
  - `IngestAsync`/`IngestBatchAsync` enqueue events off the request path so database slowdowns do not delay or fail embed requests. `QueueCapacity = 10_000` (a full queue drops whole incoming batches and logs dropped counts), `WriteBatchSize = 500`, `Retention = 90 days` (swept by `IExpiredRowSweep`), and `UsageQueryTimeoutSeconds = 15`.
  - `EmbedAnalyticsWriter` (hosted `BackgroundService`) drains the queue in batches, pauses `5 seconds` after write failures, and flushes remaining queued events on graceful shutdown.
- **Without a system database:**
  - Falls back to `InMemoryEmbedKeyStore` and `InMemoryEmbedAnalyticsStore`. `EmbedAnalyticsWriter` is a no-op.
