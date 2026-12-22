---
type: reference
title: "ADR-0024: Open-Core Edition Model"
description: "Defines Community, Pro, and Enterprise editions gated by runtime capability keys rather than protocols or SDKs."
---
# ADR-0024: Open-Core Edition Model

## Status
Accepted

> **Amendment (2026-12-21):** Verified against `origin/trunk` (`src/Honua.Core/Core/Features/Licensing/Domain/FeatureCatalog.cs`, `CapabilityKeyCatalog.cs`, `src/Honua.Hosting/Features/Licensing/LicenseGate.cs`, `src/Honua.Hosting/Features/Caching/OutputCachingRegistration.cs`, `src/Honua.Server/Features/Alerts/AlertEditionPolicy.cs`, `src/Honua.Hosting/Features/Authentication/RbacRoleClaims.cs`, [editions-and-licensing.md](../concepts/editions-and-licensing.md)). The three-edition runtime-capability model stands; the following historical details below are superseded:
> - **License:** Fair Core License (`FCL-1.0-ALv2`, see [LICENSE](../../LICENSE) and ADR-0080) supersedes ELv2.
> - **2026.1 default posture:** Ships with `Licensing__Mode=Disabled` (server default remains `Enabled`; see [editions-and-licensing.md](../concepts/editions-and-licensing.md)).
> - **Envelope & signing:** Upgraded from v1 / Ed25519 to `honua.license/v2` / **ML-DSA-65** (`FileBackedLicenseService.cs`, `MlDsaLicenseSignatureVerifier.cs`, ADR-0033).
> - **Retired external cache:** The former L2 cache, streams, and external-cache entitlement key are removed (including the 2026-11-09 known-exception note below — durable jobs and approvals are PostgreSQL-backed).
> - **Single-tenant only:** Multi-tenancy is not offered or supported for customer deployments.
> - **Federated queries experimental:** the Enterprise row below records the edition assignment. The capability exists on trunk only behind `Experimental:Features:FederatedQuery`, which is off by default.
> - **Rate limiting:** Volumetric rate limiting belongs at the edge/WAF (ADR-0004).
> - **Deployment:** ECS Fargate with the CloudFormation installer is the sole certified deployment target (Helm, Terraform, Lambda, and .NET Aspire references below are historical).
> - **No server-side model calls / Studio:** Honua Server makes no model calls, and Studio was retired by [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md) (superseding the "AI Spatial Agent" / "Private Operator Copilot" / Maputnik phrasing below).
> - **Removed links:** Deleted internal `unified-license-and-entitlement.md` and pinned commit-SHA archive links were removed. (ADR-0020 referenced under Supersedes below is obsolete and not restored.)

> **Licensing amendment (2026-10-23):** ADR-0080 (`0080-fair-core-license.md`) supersedes the ELv2 licensing references below. Current Honua Server releases use the Fair Core License (FCL-1.0-ALv2); prior releases remain under ELv2. See the repository [LICENSE](../../LICENSE) and [current licensing guide](../concepts/editions-and-licensing.md).

> **Commercial amendment (2026-10-03):** The [current commercial boundaries](../concepts/editions-and-licensing.md#commercial-boundaries-for-20261) supersede older tier descriptions below. Core branch versioning is Pro; organisational approval/policy is Enterprise; existing Community 3D serving/discovery/elevation/feature-layer generation stays Community; specialised ingest and I3S stay Enterprise. Customer deployments are single-tenant only. Essential secure operation and recoverability are baseline in all editions.

## Context

The manifesto commits to an open-core model with ELv2 licensing and enterprise
features funded by paid tiers. We need a clear, defensible boundary between what
ships free and what requires a license key — one that maximizes community adoption
while building a sustainable revenue stream.

Key design constraints:

1. **Never gate protocols.** Protocol pluralism (GeoServices REST, OGC, OData,
   MVT, gRPC) is the moat. Gating protocols would undermine the core value
   proposition and slow adoption. The commercial-boundaries amendment explicitly retains specialised I3S as Enterprise.
2. **Never gate deployment targets.** Docker, Helm, Terraform, serverless
   templates — all infrastructure that helps people run Honua must be open.
   Gating _where_ you deploy gates adoption. Gate _what runs_ instead.
3. **Never gate SDKs.** The JS, Python, and .NET SDKs are the developer
   adoption funnel. Gating client libraries creates friction at the exact
   moment a developer decides to evaluate Honua.
4. **The Community tier must replace a legacy enterprise GIS server for a single team.** If
   Community can't do that, the adoption story collapses.
5. **Align paid tiers to the EnterpriseReady framework** (enterpriseready.io):
   SSO, RBAC, Audit Logging, Change Management, Product Assurance, Deployment
   Options, Integrations, Support, and Reporting.
6. **Operator-grade AI DevOps tooling can be proprietary.** The open-core promise
   applies to the runtime, protocols, SDKs, deployment targets, and base MCP
   data-access surface. Higher-level operator/copilot tooling may remain private
   without undermining platform adoption.

## Decision

Three editions: **Community**, **Pro**, and **Enterprise**. The gate is runtime
capabilities, not infrastructure or protocols.

One additional boundary matters: Honua's operator-grade AI DevOps/copilot
tooling is not part of the open-core runtime. It may live in private enterprise
tooling on top of the public admin/control-plane APIs.

### Edition Boundaries

#### Community (Free, Self-Host, ELv2)

A complete, production-capable feature server for a single-process deployment.

| Area | Included |
|------|----------|
| **Protocols** | All — GeoServices REST (FeatureServer, MapServer, ImageServer, GeometryService), OGC API (Features, Tiles, Maps), WMS 1.3, WMTS 1.0, OData v4, MVT, gRPC (unary) |
| **Data** | PostGIS backend; GeoJSON, Shapefile, GeoPackage, GPX, KML, WKT, FlatGeobuf, File Geodatabase, GeoParquet import; public GeoServices REST layer import; legacy GIS migration inventory |
| **Query** | Full Filter AST (CQL2, OData `$filter`, WHERE), spatial queries, statistics, pagination |
| **Edits** | Full CRUD via the open protocols — OGC API Features, WFS-T, OData, gRPC — plus attachments and related records. The GeoServices FeatureServer *write dialect* (`applyEdits`/`addFeatures`/`updateFeatures`/`deleteFeatures`/`calculate`) is Pro (`editing.featureserver-edits`, #1591): a compatibility surface for deployed GeoServices REST clients, not the only edit path |
| **SDKs** | JS SDK, Python SDK, .NET SDK — full query + edit capabilities |
| **MCP Server** | AI-assisted discovery, query, statistics (REST transport) |
| **Admin UI** | Connections, layer publishing, JSON-based style editing with Maputnik visual editing tracked as backlog, map preview, import wizard, spatial SQL playground (query editor with autocomplete, inline map preview, EXPLAIN visualization) |
| **Rendering** | MVT + TileJSON + auto MapLibre styles, MapServer export/identify, WMS GetMap |
| **Geocoding** | Single-address forward (`geocoding.forward`) and reverse (`geocoding.reverse`) geocoding through the GeoServices GeocodeServer surface (`findAddressCandidates`/`reverseGeocode`/`suggest`) — the demo/adoption showcase path, free so a prospect can see geocoding work end to end before buying anything. Batch geocoding (`geocoding.batch`) is Enterprise; see that tier below (#2981) |
| **Caching** | In-memory cache (single process) |
| **Deployment** | Docker, Docker Compose, Helm, Terraform (all cloud modules), serverless (Lambda), .NET Aspire |
| **Migration** | `honua-migrate` scan, codemod, reconcile CLI |
| **Auth** | API key authentication, CORS |
| **Observability** | Health endpoints, structured logging, Prometheus metrics, OpenTelemetry traces |

Community on serverless works — each invocation is independent with its own
in-memory cache. It is functional at low-to-moderate concurrency. The natural
ceiling is cache coherence and connection pooling at scale, not an artificial gate.

Community explicitly includes the base MCP data-access surface. It does **not**
include private operator/copilot tooling for rollout automation or delegated ops.

#### Pro (Per-Node License)

For teams running production workloads that need scale, streaming, and advanced
analytics. The gate is **distributed coordination and advanced runtime capabilities**.

Everything in Community, plus:

| Area | Included | EnterpriseReady Pillar |
|------|----------|----------------------|
| **Distributed Cache** | Redis L2 cache with fallback, output caching, tile cache seeding — makes multi-node and serverless coherent | Deployment Options |
| **gRPC Streaming** | `QueryFeaturesStream` RPC for high-throughput binary streaming with server-side paging | Product Assurance |
| **MCP gRPC Transport** | MCP server over gRPC-Web (lower latency than REST) | Product Assurance |
| **CDC + Event Bus** | Feature change events via webhooks and Redis Streams — real-time notifications on edits | Integrations |
| **Real-Time Streaming** | WebSocket/SSE feature subscriptions with spatial and attribute filters | Integrations |
| **Spatial Analytics API** | Server-side clustering (DBSCAN), density heatmaps, spatial joins, buffer analytics, and data enrichment (which runs on spatial join) — PostGIS power as clean endpoints | Product Assurance |
| **AI Spatial Agent** | Natural language spatial query translation; anomaly detection (statistical outliers on geometry/attributes); auto-documentation (ISO 19115/FGDC metadata generation from layer schemas); schema suggestion (field type, index, and spatial reference recommendations for imported data) — all via enhanced MCP | Product Assurance |
| **Basic SSO** | Single-provider OIDC authentication with Azure AD, Google, Okta, Auth0, or generic OIDC, including the choice of which claims carry roles — no SSO tax for teams that only need one identity provider | Single Sign-On |
| **Offline Sync** | GeoPackage-based delta sync for field collection workflows | Product Assurance |
| **Style Engine** | Programmatic style generation, theme engine (dark, accessible, print), style versioning and diffing | Product Assurance |
| **Priority Support** | Email support, 48hr response SLA | Support |

**Why this is the gate**: distributed cache coordination is what makes
multi-node and high-concurrency serverless actually viable. Without it, each
process is an island. Teams that hit this ceiling have production traffic and
budget. The streaming and analytics features are high-value capabilities that
commercial GIS vendors typically charge extra for as separate products.

#### Enterprise (Per-Node License, Annual Contract)

For organizations with compliance, governance, and multi-team requirements.
Maps directly to the full EnterpriseReady framework.

Everything in Pro, plus:

| Area | Included | EnterpriseReady Pillar |
|------|----------|----------------------|
| **Identity Governance** | Multi-provider OIDC configuration, custom claim mappings and tenant mapping, SAML bridge, SCIM user/group provisioning | Single Sign-On |
| **RBAC governance** | Advanced organisational policy administration; essential authorization and isolation remain baseline in every edition | Role-Based Access Control |
| **Audit governance** | Advanced audit reporting and SIEM export; essential audit integrity remains baseline in every edition | Audit Logging |
| **Change Management** | Advanced GitOps automation, drift detection and organisational approval workflows; essential rollback/recovery remains baseline | Change Management |
| **Private Operator Copilot** | AI DevOps/operator tooling, rollout planning, delegated operations, and implementation workflows delivered through private enterprise tooling on top of the public control-plane API | Change Management / Support |
| **Compliance** | SOC 2 / FedRAMP evidence collection; data residency controls; encryption-at-rest key rotation | Product Assurance |
| **Federated Queries** | Cross-instance queries (Honua-to-Honua); external source proxy (GeoServices REST, OGC WFS). _Experimental and off by default as of 2026-12-21._ | Integrations |
| **Multi-Tenancy (internal)** | Used only on Honua's own demonstration infrastructure, its sole deployment. It is not offered for customer deployment and carries no availability, performance, or support claim. Cross-tenant disclosure remains a full-severity security defect on that stack. _Amended 2026-12-21: customer deployments are single-tenant only._ | Deployment Options |
| **Usage Analytics** | Dashboard — queries/sec, popular layers, slow queries, storage growth, user activity | Reporting |
| **Plugin SDK** | Custom endpoints, pre/post-edit hooks, validators, computed fields (.NET source-gen, AOT-safe) | Integrations |
| **Batch Geocoding** | Multi-address geocoding execution in a single request (`geocoding.batch`) over both the GeoServices `geocodeAddresses` HTTP operation and the MCP `honua_geocode_addresses` tool — the volume/enterprise geocoding workload, distinct from the Community single-address forward/reverse path (#2981) | Product Assurance |
| **Event Bus (Advanced)** | Kafka and NATS sink support; exactly-once delivery; dead letter queues | Integrations |
| **Secure Connections (baseline)** | Essential connection safety, credential protection and audit integrity apply in every edition; advanced governance is paid | Product Assurance |
| **App-Level Rate Limiting** | Per-tenant, per-user, per-API-key rate limits (beyond edge enforcement) | Product Assurance |
| **HA + DR automation** | Advanced failover and backup orchestration and reporting; essential backup/restore and recovery runbooks are baseline | Deployment Options |
| **Premium Support** | Dedicated Slack channel; 4hr response SLA; architecture reviews; migration assistance | Support |

### License Key Enforcement

Runtime license checking at startup:

- Community: no key required. Full functionality within the Community boundary.
- Pro/Enterprise: an offline signed JSON license file is loaded from
  `Licensing:LicensePath` at startup, or through the admin upload endpoint when
  `Licensing:AllowAdminUpload=true`; trusted Ed25519 public keys are configured
  under `Licensing:TrustedKeys:<keyId>`. Gated features return a clear error
  (HTTP 402 or gRPC `FAILED_PRECONDITION` with upgrade guidance) when accessed
  without an active entitlement.

License checks must be:
- **Offline-capable**: no phone-home requirement. Keys are self-contained
  signed envelopes with edition, expiry, and active entitlement keys encoded;
  see ADR-0033 for the canonical payload fields.
- **Transparent**: gated endpoints return actionable error messages, not
  silent failures.
- **Auditable**: license status is visible through the admin license status
  API and runtime health/monitoring payloads.

> The canonical runtime envelope (JSON envelope / ML-DSA-65, originally drafted as Ed25519), the BYOL and
> marketplace issuance flows, and the multi-key rotation contract are
> defined in ADR-0033 (`0033-unified-license-format.md`). Operational
> procedures are summarized in [editions-and-licensing.md](../concepts/editions-and-licensing.md).
>
> Per-node enforcement (a node-count claim plus runtime gating) is **not**
> in the v1 claim set defined by ADR-0033 — Pro and Enterprise are gated
> by `edition` and active entitlement keys only. Per-node accounting is deferred
> to a follow-up ticket and would be additive to the signed payload (a
> `node_count` claim, an `IPerNodeLicenseEnforcer`, and either a heartbeat
> aggregator or a reconciler that meters distinct hosts). It is **not**
> required to ship Pro / Enterprise in v1.

### The Mental Model

```
┌──────────────────────────────────────────────────────┐
│  Enterprise: WHO can do WHAT (governance)             │
│  ┌────────────────────────────────────────────────┐  │
│  │  Pro: HOW FAST and HOW MUCH (scale + power)    │  │
│  │  ┌──────────────────────────────────────────┐  │  │
│  │  │  Community: FULL FEATURE SERVER           │  │  │
│  │  │  All protocols, all SDKs, deploy anywhere │  │  │
│  │  │  Single-process, in-memory cache          │  │  │
│  │  └──────────────────────────────────────────┘  │  │
│  └────────────────────────────────────────────────┘  │
└──────────────────────────────────────────────────────┘
```

- **Community** = complete feature server, single process, deploy anywhere
- **Pro** = distributed coordination, streaming, analytics
- **Enterprise** = organisational governance, compliance automation, extensibility, and private operator tooling. Customer deployments are single-tenant only.

### EnterpriseReady Pillar Mapping

| Pillar | Community | Pro | Enterprise |
|--------|-----------|-----|-----------|
| Single Sign-On | API keys | Single-provider OIDC | Multi-provider OIDC, SAML, SCIM |
| Audit Logging | Essential audit integrity + structured logs | Same baseline | Advanced reporting + SIEM |
| RBAC | Essential authorization and isolation | Same baseline | Advanced organisational policy governance |
| Change Management | Manual config | Manual config | GitOps + drift detection + private operator copilot |
| Product Assurance | Essential secure operation and recoverability, AOT, TLS | Same baseline; paid analytics/automation | Advanced compliance/governance |
| Deployment Options | All targets, single-process | + Distributed cache | + Advanced HA/DR automation; customer deployments remain single-tenant |
| Integrations | SDKs, MCP (REST) | + CDC, real-time, MCP (gRPC) | + Federation, plugins, Kafka/NATS |
| Support | Community (GitHub) | Email, 48hr SLA | Dedicated Slack, 4hr SLA |
| Reporting | Health + Prometheus | Grafana dashboards | + Usage analytics |

## Consequences

### Positive

- **Generous Community tier drives adoption.** A free Honua replaces a commercial GIS server license for most single-team use cases. This fills the top of the
  funnel.
- **Clean gate boundaries.** "Distributed coordination" and "governance" are
  natural inflection points that correlate with organizational budget, not
  artificial feature crippling.
- **Serverless works at every tier.** Community users can deploy to Lambda; it
  just runs without shared cache. Pro makes it coherent at scale. No artificial
  block on deployment targets.
- **EnterpriseReady alignment.** The framework is well-understood by enterprise
  buyers. Mapping features to pillars makes the value proposition legible to
  procurement teams.
- **FCL-1.0-ALv2 protects the lane** (ELv2 in the original text; see ADR-0080). Competitors cannot offer Honua as a managed
  service, preserving the option for a future Honua Cloud offering.

### Negative

- **License key infrastructure is new work.** Requires signed-key generation,
  startup validation, per-endpoint gating middleware, and Admin UI integration.
- **Gray areas will emerge.** Some features will straddle tier boundaries (e.g.,
  "is a webhook a Pro CDC feature or a Community notification?"). These need
  case-by-case adjudication.
- **Community ceiling must feel natural, not punitive.** If Community users hit
  too many "upgrade to Pro" errors in normal workflows, it damages trust. The
  boundary must align with genuine scaling inflection points.

### Supersedes

- ADR-0020 (MVP Operational Deferrals): the deferrals described there (rate
  limiting, audit logs, compliance) are now scoped to the Enterprise tier rather
  than being indefinitely deferred.

## Amendments

### 2026-07-27 — OIDC, Alerts/Channels, and output-cache enforcement (#2997, #2998)

The 2026-07-22 local entitlement sweep (#2980) found three declared-but-unenforced
areas. Decisions, all "gate as declared" (no tier changes):

- **OIDC (#2997).** The provider admin surface (`/api/v1/admin/oidc/providers`)
  now gates `identity.oidc` (Pro) at the endpoint group, mirroring the #2978
  SAML/SCIM shape. Creating a provider when one already exists additionally
  requires `identity.oidc-multi-provider` (Enterprise), and that check runs
  first so the 402 names the entitlement actually being exceeded. Scoping: the
  JWT bearer / token-validation pipeline (`OidcAuthenticationExtensions`) is
  deliberately **not** gated — token validation for already-configured providers
  keeps working regardless of edition, and no eager boot-time validator is
  introduced. `identity.claims-mapping` (Enterprise) has no admin DTO surface;
  it is enforced as a config-driven soft-degrade in `OidcClaimsTransformation`:
  configured `CustomMappings`, including a mapped tenant, are skipped (default
  claims normalization still runs) when the entitlement is missing, so
  authentication never fails on edition.
  **Choosing which claims carry roles belongs to `identity.oidc` (Pro)** (founder
  decision, 2026-11-09, superseding the earlier rule here that classed a
  non-default `ClaimsMapping:RoleClaimType` as a custom mapping). `RoleClaimType`
  and `AdditionalRoleClaimTypes` are honoured under a live `identity.oidc`
  entitlement and skipped below Pro, so a Community deployment still cannot point
  them at a provider claim such as `groups` and have raw group values read as
  roles and match `AdminRoles`. A non-default `Rbac:RoleClaimType` follows the
  same rule.
  Gating the claim *gathering* is not sufficient on its own: the JWT/OIDC handlers
  install the configured type as `TokenValidationParameters.RoleClaimType`, so the
  identity resolves `IsInRole`/`[Authorize(Roles=…)]` against that claim directly
  and never consults the normalized `ClaimTypes.Role` claims. The transformation
  therefore **re-homes the identity onto `ClaimTypes.Role`** whenever a custom type
  is configured — per request, so the gate stays live rather than restart-scoped.
  Do not remove that re-home during later authentication work: it is also what
  makes the *entitled* path correct, since the `admin` role synthesized from
  `AdminRoles` is written as a `ClaimTypes.Role` claim that an identity keyed on
  `groups` could never resolve.
  **Roles that outlive the request are revalidated, not trusted.** The
  portal token exchange persists the transformed roles into a durable record and
  the restore path never re-runs the transformation, so a token minted while the
  entitlement was valid would keep satisfying role authorization after it expired.
  The transformation marks a principal whose roles depended on role claim selection
  or on a custom mapping, the exchange persists that provenance, and
  `PortalTokenIssuer` re-checks the matching live entitlement (`identity.oidc` for
  role claim selection alone, `identity.claims-mapping` once a custom mapping
  contributed a role) on every restore and introspection — dropping those roles
  when it is no longer active.
- **Alerts/Channels (#2998).** The standalone `Alerts:Edition` knob no longer
  defines the alert tier. `IAlertEditionPolicy` derives allowed triggers and
  channels from the active license entitlements
  (`alerts.enter-exit`/`alerts.evaluation`/`channels.webhook` = Pro;
  `alerts.dwell`/`alerts.threshold` and the remaining channels = Enterprise).
  `Alerts:Edition` is retained **only as a downward operational cap** (nullable,
  default null = license-derived); it can restrict below the license-derived
  tier but never grants above it. The tier itself (`EffectiveEdition`) comes from
  the edition the license snapshot declares, not from probing individual keys as
  tier proxies — signed payloads enumerate entitlement keys independently, so an
  Enterprise license granting `alerts.threshold` but not `alerts.dwell` must still
  resolve to Enterprise. Per-key entitlement is enforced separately for each
  trigger and channel. Admin rule mutations blocked by entitlement now return
  HTTP 402 naming each missing key; `POST /rules/test` gates `alerts.evaluation`.
  Like the OIDC gates, these checks read `ILicenseEntitlementService` at the point
  of use, so a license applied or expired at runtime changes alert behavior
  without a restart.
  **The two denial causes stay distinguishable.** `IAlertEditionPolicy` reports an
  `AlertEditionDenialReason` (`MissingEntitlement` vs `EditionCap`) alongside its
  allow predicates, because the remedies differ: a missing entitlement is fixed by
  a license, an `Alerts:Edition` cap by configuration. Only `MissingEntitlement`
  produces the 402 naming the key — a cap denial on a license that *does* grant the
  feature (e.g. an Enterprise license with `Alerts:Edition=Pro` requesting
  `alerts.dwell`) falls through to the ordinary configured-edition validation `400`,
  whose message says the cap is the cause. Reporting a cap denial as a missing key
  would send an operator to purchase or reinstall a license they already own. The
  same split drives the per-channel `unauthorized` validation messages, and it is
  the only way the `POST /rules/test` surface — which never runs the 402 gate — can
  attribute a denial at all. _Amended 2026-12-21: `POST /rules/test` now runs an
  endpoint-level `alerts.evaluation` 402 gate (`AlertAdminEndpoints.cs`) before it
  evaluates individual triggers or channels._
- **Output cache (#2998).** `caching.output-cache` (Pro) is evaluated **live, per
  request**, not captured at boot. `Program` wires `app.UseOutputCache()` inside
  an `app.UseWhen(...)` branch whose predicate is
  `LicenseGate.HasLiveEntitlement(context.RequestServices, FeatureCatalog.OutputCacheKey)`;
  that helper resolves `ILicenseEntitlementService` from the request container and
  reads `GetSnapshot().HasEntitlement(...)` on every request. **Applying or expiring
  a license therefore takes effect without a restart** — a Community process
  upgraded through `ILicenseManager.ApplyLicenseAsync` starts caching on the next
  request, and (the direction that matters) a Pro license that lapses at runtime
  stops serving cached responses immediately, because
  `FileBackedLicenseService.GetSnapshot` performs the lazy expiry transition and
  republishes an expired Community snapshot in place. Entries already written to
  the output-cache store are simply no longer read once the branch stops running;
  they age out on their own TTL. Unlike the `caching.redis` gate — which must run
  before DI exists and so consults the bootstrap snapshot helper — this gate needs
  no boot-time probe: it reads the same runtime `ILicenseEntitlementService` as
  every other entitlement check, so a `Licensing:DevGrantEdition` grant outside
  Production (#1787, registered last and therefore winning resolution) and a
  license loaded through the license-content secret resolvers (#1755) are both
  honored automatically. The predicate fails closed: a host with no licensing
  services registered does not cache. `AddOutputCache` registration remains
  unconditional, so when the branch is skipped the endpoint `CacheOutput` metadata
  is inert and Community deployments serve identical, uncached responses.

### 2026-11-09 — Lower-edition capabilities and higher-edition entitlements

A review found capabilities whose own edition was lower than an entitlement they
needed. Founder decisions:

- **`enrichment.datasets` is Pro.** Every enrichment route (catalog, run, dataset
  discovery, dataset registration) is gated by `analytics.spatial-join`, so the
  key is listed as Pro and declares that requirement.
- **OIDC role claim selection is Pro.** See the amended 2026-07-27 OIDC entry.
- **Declared requirements.** A capability lists the keys it requires
  (`CapabilityKeyDefinition.Requires`), and a unit test fails when a required key
  sits in a higher edition than the capability that requires it.
- **Historical note (resolved 2026-12-21).** The original 2026-11-09 amendment recorded a temporary exception while `jobs.durable-runtime` and `operations.proposals` depended on the retired external-cache entitlement; that cache has since been removed and durable job and approval state run on PostgreSQL (honua-server#6809).
