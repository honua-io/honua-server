---
type: reference
title: "ADR-0047: Module Dependency Policy"
description: "Defines the canonical module layers, allowed ProjectReference dependency matrix, and ModuleDependencyPolicyTests enforcement."
---
# ADR-0047: Module Dependency Policy

## Status

Accepted

> **Amendment (2026-12-21):** Verified against `origin/trunk`:
> - `Honua.Ai` (`src/Honua.Ai/Honua.Ai.csproj`) now references only `Asp.Versioning.Http` —
>   `Microsoft.Extensions.AI*`, `AWSSDK.BedrockRuntime` (retired Studio AI proxy; see live
>   [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md)), and `BouncyCastle.Cryptography`
>   have been removed from `Honua.Ai` (the server makes no model calls; `BouncyCastle.Cryptography`
>   remains in `Honua.Hosting` for ML-DSA-65 license signing).
> - The satellites noted as "do not yet exist" below (`Honua.Geometry`, `Honua.Geocoding`,
>   `Honua.Routing`, `Honua.Cloud.Aws`, `Honua.Cloud.Azure`) now exist on `origin/trunk`
>   (cloud satellites under `src/Honua.Cloud/{Aws,Azure}/`).
> - `ModuleDependencyPolicyTests.cs` now also defines `ModuleRole` entries for
>   `GeoServicesRest`, `Redshift`, `Snowflake`, `Databricks`, `PluginsAbstractions`, `Plugins`,
>   `Scene`, `Io`, and `Import`.
> - `Honua.AppHost` (Aspire) has been removed. Companion docs `architecture-overview.md` and
>   `package-and-module-governance.md` no longer exist on `origin/trunk`.

## Context

ADRs 0041 (`Honua.Core.Abstractions` extraction), 0044
(`Honua.Server.Features.Infrastructure` decomposition into `Honua.Hosting`),
and 0046 (`IDatabaseSession` progressive migration) each describe *work*: the
sequenced refactors that produced today's project graph. New contributors,
however, do not need the history — they need an answer to two questions:

1. **Where does my new code go?**
2. **What may it reference?**

This ADR is the policy that answers both. It defines the module layers, the
dependency-direction matrix that governs which assembly may
`ProjectReference` which, and the decision tree that routes a new piece of
work to the correct layer. It is the canonical reference for module
boundaries; the predecessor ADRs remain authoritative for the rationale of
each individual carve. When the matrix here disagrees with one of those ADRs,
this ADR wins — but the disagreement should be reconciled in the same PR.

The ADR is enforced mechanically by
`tests/dotnet/Honua.Architecture.SourceTests/ModuleDependencyPolicyTests.cs`. The
matrix below and the test must be edited together.

## Decision

### Module layers

The repository has six conceptual layers. Each is a *role*, not necessarily a
single assembly — some layers (Storage Providers, Protocol Modules) have
several assemblies that share a role.

| # | Layer | Assemblies | Role | Allowed package neighbourhoods |
|---|-------|-----------|------|--------------------------------|
| 1 | **Abstractions** | `Honua.Core.Abstractions` | Pure contracts — interfaces, DTOs, records, option types, attribute markers. No implementation logic beyond trivial defaults. | `Microsoft.Extensions.*` only. **Banned:** `NetTopologySuite`, `Npgsql`, `AWSSDK.*`, `Azure.*`, `Parquet.*`, `FlatGeobuf`. |
| 2 | **Core** | `Honua.Core` | Cross-cutting domain logic — filter AST, metadata graph, security helpers, validation primitives. Provider-agnostic; protocol-neutral. May reference Abstractions. | `Microsoft.Extensions.*`, `Polly` only. The heavy refs (`NetTopologySuite`, `AWSSDK.*`, `Parquet.*`, `FlatGeobuf`) have been migrated out to Geometry / Geocoding / Aws; new code must not reintroduce them here. |
| 3 | **Geospatial / Cloud satellites** | `Honua.Geometry` (NTS), `Honua.Geocoding` (AWS Location), `Honua.Routing` (pgRouting), `Honua.Cloud.Aws` (S3 / etc.), `Honua.Cloud.Azure` (Blob / etc.) | Heavy-package-coupled domain stacks. Each is dedicated to one external SDK family / engine so the rest of the graph stays light. May reference Abstractions (and Core where needed). *(At authoring time these assemblies did not yet exist; all five now exist on `origin/trunk`.)* The policy reserves their slots so the migration target is unambiguous. `Honua.Routing` (#1266) houses the pgRouting route / service-area solve engine behind `IRoutingProvider`; it depends on Abstractions only (the `IDatabaseConnectionProvider` surface), is consumed by the GeoServices NAServer protocol adapter, and must never reference a storage provider or back-reference Server. | The relevant SDK family + Abstractions/Core. No other satellite. |
| 4 | **Hosting** | `Honua.Hosting` | ASP.NET-coupled host plumbing: authentication, caching, events, helpers, models, validation, the protocol-module plug-in surface. The only project (besides Server) that references `Microsoft.AspNetCore.*`. Owns the `IGeometryService` abstraction surface, so it also consumes NetTopologySuite via Geometry. | `Microsoft.AspNetCore.*`, `NetTopologySuite` (via Geometry) + Abstractions / Core / Geometry / ServiceDefaults. |
| 4 | **Jobs** | `Honua.Jobs` | Durable job-execution substrate (claim / lease / heartbeat / reconciliation). Carved out of Server in the jobs-split refactor; sits alongside Hosting in tier 4 because the cloud satellites (`Honua.Cloud.Aws`, `Honua.Cloud.Azure`) and Worker.Gdal reuse it. | `Npgsql` for the PostgreSQL-backed job substrate + Abstractions / Core / Hosting / ServiceDefaults. |
| 4 | **Ai** | `Honua.Ai` | Carved AiBuilder + Grounding + NlQuery + AnalysisContent surface (the four feature subtrees that previously sat in `Honua.Server/Features/`). Sits alongside Hosting / Jobs in tier 4 so Server can depend on it without re-introducing a cycle. Grounding / AnalysisContent orchestrate analysis jobs through `IGeoprocessingJobService`, so Ai also references Geoprocessing; the MCP geocode/route tools (#1597) additionally adapt the canonical `IGeocodeCoordinatorService` / `IRoutingProvider` pipelines, so Ai references the Geocoding and Routing satellites. **Must not reference Honua.Server** — `HonuaAiIsolationTests` guards the one-way edge. | `Asp.Versioning.Http` *(former `Microsoft.Extensions.AI*`, `AWSSDK.BedrockRuntime`, and `BouncyCastle.Cryptography` refs removed — server makes no model calls)* + Abstractions / Core / Geocoding / Routing / Hosting / Jobs / Geoprocessing / ServiceDefaults. |
| 4 | **Geoprocessing** | `Honua.Geoprocessing` | Canonical process / analysis runtime (plan validation, dry-run, job submission/lifecycle) carved out of Server in the geoprocessing-split refactor so the OGC API Processes / GeoServices GPServer protocol adapters — and Ai's analysis orchestration — can reference it without pulling Server transitively. Sits alongside Hosting / Jobs / Ai in tier 4. Canonical durable routing processes consume the tier 3 `Honua.Routing` engine through `IRoutingProvider`, preserving one executor for GPServer, OGC API Processes and workflows. **Must not reference Honua.Server** — `GeoprocessingIsolationTests` guards the one-way edge. | Abstractions / Core / Geometry / Routing / Hosting / Jobs / ServiceDefaults. |
| 4 | **Io** | `Honua.Io` | File input/output surface carved out of Server in the io-split refactor: file storage (local disk + cloud stream helpers, upload-progress stores, retention cleanup) and export writers (Shapefile / GeoPackage / CSV); the generic upload primitives are a planned follow-on increment. ASP.NET-coupled like Hosting; sits alongside Hosting / Jobs / Ai / Geoprocessing in tier 4. **Must not reference Honua.Server** — `HonuaIoIsolationTests` guards the one-way edge. The NTS file-format *readers* deliberately stay in Geometry so storage providers can consume them without pulling this ASP.NET surface; the export *writers* live here as part of the HTTP export feature. | `Microsoft.AspNetCore.*`, `NetTopologySuite` (via Geometry) + Abstractions / Core / Geometry / Hosting / ServiceDefaults. |
| 4 | **Import** | `Honua.Import` | Data-ingest / migration HTTP surface carved out of Server in the import-split refactor: Migration endpoints + job managers (ArcGIS / GeoServer / OGC API Features / WFS / coverage), file-import upload plumbing (multipart parsing, streaming upload, network-address validation), raster-import endpoints. ASP.NET-coupled; sits alongside Hosting / Jobs / Ai / Geoprocessing / Io in tier 4. **Must not reference Honua.Server** — `HonuaImportIsolationTests` guards the one-way edge. The provider-agnostic ingest *domain* (REST source clients, abstractions, evidence model) stays in Core because the storage providers consume it; the NTS readers stay in Geometry. | `Microsoft.AspNetCore.*`, `Asp.Versioning.Http` + Abstractions / Core / Geometry / Hosting / ServiceDefaults. |
| 4 | **Scene** | `Honua.Scene` | 3D scene capability (3D Tiles generation, scene dataset registry, publishing executor, and the gRPC scene / tile / elevation service implementations) carved out of Core / Server in the scene-module refactor so the protocol adapter (`Honua.Protocols.Scene`) and the Server host can consume it without it living inside the Core or Server graphs. Sits alongside Hosting / Jobs / Ai / Geoprocessing / Io / Import in tier 4. References Hosting so the gRPC scene/tile services enforce the same shared `AccessPolicyHelpers` per-scene authorization the HTTP/I3S surfaces use. **Must not reference Honua.Server** — `SceneIsolationTests` guards the one-way edge. Scene *domain* records stay in Abstractions (MetadataV2 references them). | Abstractions / Core / Geometry / Hosting / ServiceDefaults. |
| 5 | **Storage Providers** | `Honua.Db.Postgres` (+ planned sub-assemblies `Honua.Db.Postgres.{Migrations, Catalog, FeatureStore, Streaming, Outbox}`), `Honua.Db.DuckDB`, `Honua.Db.MySql`, `Honua.Db.SqlServer`, `Honua.Db.Oracle`, plus the HTTP read-through providers `Honua.Db.GeoServicesRest` and `Honua.Db.Databricks` | One assembly per backend. Implements Core abstractions over a specific provider SDK (or, for the read-through providers, an HTTP REST API). Never references Hosting, Server, or another storage provider. | Provider SDK (`Npgsql`, `DuckDB.NET`, `MySqlConnector`, `Microsoft.Data.SqlClient`, `Oracle.ManagedDataAccess.Core`) or `System.Net.Http`/`System.Text.Json` (GeoServicesRest, Databricks) + Abstractions/Core. |
| 6 | **Protocol Modules** | `Honua.Protocols.{OData, Scene, OgcApi}`, the shared `Honua.Protocols.Ogc.Shared` foundation, and the planned siblings `Honua.Protocols.{OgcClassic, GeoServices, Stac}` (MCP lives in `Honua.Ai`, not a standalone protocol assembly) | One assembly per HTTP / RPC surface. Depend on Abstractions + Core + Geometry + Hosting + ServiceDefaults; the OGC API Processes / GeoServices GPServer adapters also reference Jobs + Geoprocessing (they adapt the canonical job/process runtime), and the GeoServices NAServer adapter references `Honua.Routing` (it adapts the canonical `IRoutingProvider` pipeline). Never reference Server. Protocol-to-protocol references are limited to a shared foundation (`Ogc.Shared`) and the specific edges allowed by `CrossProtocolIsolationTests` (e.g. OgcClassic → OgcApi, Stac → OgcApi). | Format-specific packages (`Microsoft.OData.*` for OData, etc.) + Abstractions/Core/Geometry/Hosting/ServiceDefaults. |
| 6 | **Plugin SDK** | `Honua.Plugins.Abstractions` (PluginsAbstractions role — public contract surface), `Honua.Plugins` (Plugins role — host runtime) | Enterprise plugin/extension SDK (#347, ADR-0024), split into two roles so protocol modules can consume the contract surface without coupling to the host runtime. **PluginsAbstractions** is the lean, AOT-safe contract surface third-party plugins reference (depends on Abstractions only, for the canonical `Feature` type); protocol edit handlers consume it via `IPluginEditPipeline` to fire plugin validators/hooks. **Plugins** is the host runtime that registers and gates plugins; it depends on Core (license-entitlement gate + audit sink) and the contract surface, and is composed only by Server. Neither references Server or a storage provider. | `Microsoft.Extensions.*` + Abstractions / Core. |
| 7 | **Composition root** | `Honua.Server` | Wires every storage provider + every protocol module into an executable host. The only assembly allowed to reference everything below it. Feature code only lives here when it cannot fit a lower tier. | Anything the runtime needs. |

`Honua.ServiceDefaults` is a sideways utility shared by Hosting and Server
for telemetry and health-check defaults. The former `Honua.AppHost` Aspire
orchestration project has been removed; `Honua.Server` remains the composition
root. `Honua.Worker.Gdal` is a
separate side-car GDAL process that, per ADR-0038, deliberately does **not**
reference `Honua.Server` (so the worker image does not pull in the whole
host); it depends on `Honua.Core.Abstractions`, `Honua.Core`, `Honua.Jobs`,
and the AWS/Azure satellites for configured license secret resolution.
ServiceDefaults and Worker.Gdal sit outside the main stack and have their own
matrix entries but do not participate in the tier topology. Runnable sample applications live
in `honua-samples` and build independently of the server.

### Dependency direction matrix

Rows are consumers; columns are providers. A `✓` means the row's
`.csproj` is allowed to `ProjectReference` the column's `.csproj`. Empty
cells are forbidden and are caught by `ModuleDependencyPolicyTests`.

| Consumer ↓ \ Provider → | Abstr | Core | Geo | Gcod | Aws | Azure | Hosting | Jobs | Ai | Gproc | Io | Imp | Postgres | DuckDB | MySql | SqlServer | Oracle | Protocols.X | Server | SvcDef |
|--------------------------|:-----:|:----:|:---:|:----:|:---:|:-----:|:-------:|:----:|:--:|:-----:|:---:|:---:|:--------:|:------:|:-----:|:---------:|:------:|:-----------:|:------:|:------:|
| **Abstractions**         |       |      |     |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **Core**                 |   ✓   |      |     |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **Geometry**             |   ✓   |  ✓   |     |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **Geocoding**            |   ✓   |  ✓   |     |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **Routing**              |   ✓   |      |     |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **Aws**                  |   ✓   |  ✓   |     |      |     |       |    ✓    |  ✓   |    |       |       |       |          |        |       |           |        |             |        |   ✓    |
| **Azure**                |   ✓   |  ✓   |     |      |     |       |    ✓    |  ✓   |    |       |       |       |          |        |       |           |        |             |        |   ✓    |
| **Hosting**              |   ✓   |  ✓   |  ✓  |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |   ✓    |
| **Jobs**                 |   ✓   |  ✓   |     |      |     |       |    ✓    |      |    |       |       |       |          |        |       |           |        |             |        |   ✓    |
| **Ai**                   |   ✓   |  ✓   |     |  ✓   |     |       |    ✓    |  ✓   |    |   ✓   |       |       |          |        |       |           |        |             |        |   ✓    |
| **Geoprocessing**        |   ✓   |  ✓   |  ✓  |      |     |       |    ✓    |  ✓   |    |   ✓   |       |       |          |        |       |           |        |             |        |   ✓    |
| **Scene**                |   ✓   |   ✓   |   ✓   |       |       |       |   ✓   |       |       |       |       |       |       |       |       |       |       |       |       |   ✓   |
| **Io**                   |   ✓   |   ✓   |   ✓   |       |       |       |   ✓   |       |       |       |       |       |       |       |       |       |       |       |       |   ✓   |
| **Import**               |   ✓   |   ✓   |   ✓   |       |       |       |   ✓   |       |       |       |       |       |       |       |       |       |       |       |       |   ✓   |
| **Postgres**             |   ✓   |  ✓   |  ✓  |      |  ✓  |       |         |      |    |       |       |       |    ✓     |        |       |           |        |             |        |        |
| **DuckDB**               |   ✓   |  ✓   |  ✓  |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **MySql**                |   ✓   |  ✓   |  ✓  |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **SqlServer**            |   ✓   |  ✓   |  ✓  |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **Oracle**               |   ✓   |  ✓   |  ✓  |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |
| **Protocols.\<X\>**      |   ✓   |  ✓   |  ✓  |      |     |       |    ✓    |  ✓   |    |   ✓   |       |       |          |        |       |           |        |      ✓      |        |   ✓    |
| **Server**               |   ✓   |  ✓   |  ✓  |  ✓   |  ✓  |   ✓   |    ✓    |  ✓   | ✓  |   ✓   |   ✓   |   ✓   |    ✓     |   ✓    |   ✓   |     ✓     |   ✓    |      ✓      |        |   ✓    |
| **ServiceDefaults**      |   ✓   |  ✓   |     |      |     |       |         |      |    |       |       |       |          |        |       |           |        |             |        |        |

Reading the matrix:

- **No back edges.** Abstractions row is empty: the contract surface depends
  on nothing in the repo.
- **Storage providers are siblings.** Postgres / DuckDB / MySql / SqlServer /
  Oracle never reference each other. The matrix has no row crossing them.
- **Protocol modules are siblings.** They never reference each other; cross-
  protocol code goes into a neutral Core / Hosting / Geometry service that
  both adapt to. (See `CrossProtocolIsolationTests` for the runtime-source
  ratchet on this.)
- **Server is the only row with a ✓ in every column below it.** Composition
  is its job.
- **Geometry is the seam under storage and protocols.** Storage providers
  need NTS for spatial filter translation, and protocol modules need NTS for
  geometry serialization; both reference Geometry directly rather than
  pulling it transitively through Core.
- **The two "future" columns (Geocoding / Azure) only have ✓s from Server
  today.** Until a satellite is created, the matrix permission is dormant; the
  arch test ignores it because there is no `.csproj` for it yet.
- **Geoprocessing has an intra-module self-edge (Gproc → Gproc).** The GP
  Devkit's golden-file test SDK (`Honua.Geoprocessing.Testing`, #2127) is a
  dev/test-support library that lives under `src/` and references the runtime
  `Honua.Geoprocessing` it wraps (the headless `GeoprocessingLocalRunner`). It
  is deliberately NOT packed or AOT-published — nothing in `Honua.Server`
  references it, so it never enters the server's publish graph. Because the
  arch test classifies it by the `Honua.Geoprocessing.` prefix it is treated as
  a Geoprocessing-role consumer, so the self-cell is permitted. The no-cross-
  module rule is unaffected; its engine dependencies point to lower-tier satellites.
- **Geoprocessing reaches Routing for canonical durable solves (#5192).**
  The precise enforced matrix cell is `(Geoprocessing, Routing)`, alongside
  the existing `(Geoprocessing, Geometry)` engine dependency. `RoutingJobExecutor`
  adapts the shared `IRoutingProvider` contract through the canonical job
  publication fence; GPServer, OGC API Processes and workflows retain the same
  execution path. Routing continues to reference Abstractions only, with no
  back edge to Geoprocessing, Server, protocols or storage providers. Public
  routing contracts and their assembly identity remain unchanged.
- **Ai reaches the Geocoding and Routing satellites (#1597).** The MCP
  geocode/route operator tools are thin adapters over the canonical
  `IGeocodeCoordinatorService` / `IRoutingProvider` pipelines - the same shape
  as the Protocols -> Routing edge the GeoServices NAServer adapter uses.
  Neither satellite references Ai, so both edges are acyclic. (`Honua.Routing`
  predates a dedicated column in the table above; the enforced source of truth
  is the tuple matrix in `ModuleDependencyPolicyTests`.)

#### Out-of-stack assemblies

| Consumer ↓ \ Provider → | Abstr | Core | Aws | Azure | Hosting | Jobs | Server | SvcDef |
|--------------------------|:-----:|:----:|:---:|:-----:|:-------:|:----:|:------:|:------:|
| **Worker.Gdal**          |   ✓   |  ✓   |  ✓  |   ✓   |         |  ✓   |        |        |

`Worker.Gdal` is the GDAL/OGR
side-car process; per ADR-0038 it deliberately does **not** reference
`Honua.Server` and composes Abstractions + Core + Jobs and the cloud satellites.

**2026-09-05 strict-license amendment:** the native worker is an executable
composition root for its own license lifecycle. It may reference Aws and Azure
to register the existing license secret resolvers, so the same configured secret
source works at API and worker startup and during renewal. Cloud SDK behavior
stays in those satellites; license validation remains in Hosting, consumed through
the existing job substrate. Neither cloud satellite references the worker, and
this adds no worker-to-server or protocol dependency. New satellites of this kind
require an ADR amendment, not just a test allow-list entry.

### Decision tree for new code

> *"I'm adding a new feature. Where does the code go?"*

Walk these questions in order; the first `yes` chooses your layer.

1. **Is the new code a pure contract — an interface, DTO, or option record
   with no behaviour beyond trivial property accessors?**
   → `Honua.Core.Abstractions`. Example: `IFeatureChangeOutboxRepository`
   (ADR-0041 outbox cluster).

2. **Does it depend on a heavy package family (NTS, AWS, Azure, Parquet,
   FlatGeobuf, …)?**
   → The dedicated satellite. NTS code → `Honua.Geometry`. AWS-Location code
   → `Honua.Geocoding`. AWS-SDK storage → `Honua.Cloud.Aws`. Azure-SDK storage →
   `Honua.Cloud.Azure`. **Never add a new heavy-package PackageReference to
   `Honua.Core`** — the matrix forbids it and the arch test will catch it.
   Example: a new tile renderer that needs NTS belongs in `Honua.Geometry`,
   not Core.

3. **Is it provider-specific persistence (`Npgsql`, `DuckDB.NET`,
   `MySqlConnector`, `Microsoft.Data.SqlClient`)?**
   → The matching storage-provider assembly. Postgres-specific repository →
   `Honua.Db.Postgres` (or one of its planned sub-assemblies — see the
   "Postgres sub-assemblies" note below). Implement a Core abstraction; do
   not invent a new provider-specific abstraction at the Server tier.
   Example: a new `Honua.Db.Postgres.Outbox` implementation of
   `IFeatureChangeOutboxRepository`.

4. **Is it ASP.NET-coupled host plumbing — middleware, an authentication
   handler, response-cache key derivation, a content negotiator, a request-
   shape validator, an OpenAPI helper, a protocol-module composition
   helper?**
   → `Honua.Hosting`. Do not put it in Server (where it would force protocol
   modules to back-reference Server, recreating the cycle ADR-0044 broke).
   Example: a new `IClaimsTransformation` belongs in `Honua.Hosting`.

5. **Is it the wire-format / protocol-mapping surface for one specific HTTP
   or RPC protocol?**
   → `Honua.Protocols.<X>`. Cross-protocol behaviour is a smell —
   extract a Core or Hosting service that both adapters share. Example: a
   new STAC filter coercion goes in `Honua.Protocols.Stac`; if OGC API needs
   the same coercion, the shared piece moves to Core, not into the protocol
   adapter.

6. **Is it a background service, hosted service, or scheduled job whose
   composition wires multiple feature slices together?**
   → `Honua.Server`. Only the composition root may freely reference storage
   providers + protocol modules + hosting at once. Example: a new feature-
   change-replay orchestrator that fans out across storage providers and
   protocol-driven notification sinks.

7. **Is it a cloud integration that only Server consumes (cloud control-plane
   client, secret-store client, cloud-IAM identity mapper)?**
   → Today: `Honua.Server`. As cloud satellites land, move it to
   `Honua.Cloud.Aws` / `Honua.Cloud.Azure` and have Server depend on the satellite.

If the answer to all seven is "no", the code is probably a Core domain
primitive — provider-agnostic, protocol-neutral, free of heavy SDK refs.
That belongs in `Honua.Core`.

#### Postgres sub-assemblies (planned)

`Honua.Db.Postgres` is large enough that it will eventually split along the
seams identified in the structural audit: `Honua.Db.Postgres.Migrations`,
`Honua.Db.Postgres.Catalog`, `Honua.Db.Postgres.FeatureStore`,
`Honua.Db.Postgres.Streaming`, `Honua.Db.Postgres.Outbox`. Until that split lands,
new code in any of those domains goes into the monolithic `Honua.Db.Postgres`;
when the split happens, the matrix gains five rows (each: `✓ Abstr | ✓ Core
| ✓ Geometry`) and the arch test gains the corresponding csproj entries.
The policy does not change shape — only the granularity tightens.

### Rules of thumb

- **Abstractions never reference Core.** The contract surface is upstream
  of every implementation. (Enforced today by
  `CoreAbstractionsIsolationTests.AbstractionsCsproj_ShouldNotReference_HonuaCore`.)
- **Heavy package dependencies (NTS, AWS, Azure, Parquet, FlatGeobuf) belong
  in their dedicated satellite, not in Core.** Adding such a reference to
  Core's `.csproj` is the single most common mistake. The migration is
  complete — Core carries none of them today and the TechDebt ratchet in the
  test is empty — so the matrix forbids any reintroduction outright.
- **Protocol modules depend on Hosting, not on Server.** Server is the
  composition root; if a protocol module needs something that today lives in
  Server, the answer is to move that something into Hosting (or Core), not
  to add a back-edge.
- **Server is a composition root.** New feature code rarely belongs at the
  top tier. If you find yourself adding files under `Honua.Server/Features/`,
  ask whether the code is genuinely composition-only or whether it should
  live one layer down.
- **If a type seems to belong in two places, it belongs in the lower (more
  abstract) layer.** A type pulled toward both Postgres and a protocol
  module belongs in Core. A type pulled toward both Core and Hosting belongs
  in Abstractions. The lower a type sits, the more consumers it serves and
  the fewer dependencies it transitively imposes.
- **Storage providers and protocol modules are sibling sets, not
  hierarchies.** Postgres does not depend on DuckDB; OData does not depend
  on OgcApi. Cross-sibling work is a refactor signal: extract the shared
  piece to the layer that both siblings can reach.

### Enforcement

The matrix is enforced by
`tests/dotnet/Honua.Architecture.SourceTests/ModuleDependencyPolicyTests.cs`,
which:

1. Enumerates every `.csproj` under `src/`, `tests/` and `benchmarks/`.
2. Classifies each csproj into one of the matrix roles by name pattern
   (`Honua.Core.Abstractions`, `Honua.Core`, `Honua.Geometry`,
   `Honua.Geocoding`, `Honua.Cloud.Aws`, `Honua.Cloud.Azure`, `Honua.Hosting`,
   `Honua.Db.Postgres*`, `Honua.Db.DuckDB`, `Honua.Db.MySql`, `Honua.Db.SqlServer`,
   `Honua.Db.Oracle`,
   `Honua.Protocols.*`, `Honua.Server`, `Honua.ServiceDefaults`,
   `Honua.Worker.*`). Unclassified csprojs (benchmarks
   and tests) fall through to a default policy that permits any
   reference — they are tooling, not part of the runtime topology.
3. For every `<ProjectReference>` in a runtime csproj, looks up the
   `(consumer-role, provider-role)` cell in the matrix and asserts the cell
   is allowed.

Pre-existing violations (i.e. csproj references that were valid under the
historical layering before this ADR formalised the matrix) are encoded as
`TechDebt` ratchet entries in the test, identical in shape to the ratchet
used by `CrossProtocolIsolationTests`. Each ratchet entry pins a
`(consumer, provider, MaxCount)` triple and may only shrink — the same
mechanism that keeps cross-protocol coupling burning down.

**To intentionally change the policy:** update the matrix in this ADR and
the cell allow-set in `ModuleDependencyPolicyTests` in the same PR. A PR
that touches only the test risks silently drifting from the policy; a PR
that touches only the ADR will fail the arch test. The two artefacts are
linked in writing, in code, and (when reviewing) in the diff.

## Consequences

### Positive

- New contributors have a single document to consult for "where does my
  code go?" — they no longer need to read six predecessor ADRs.
- The matrix is mechanically enforced, so policy drift is caught at PR time
  rather than during a downstream refactor that uncovers an unexpected
  transitive dependency.
- The future satellites (`Honua.Geometry`, `Honua.Geocoding`, `Honua.Cloud.Aws`,
  `Honua.Cloud.Azure`, Postgres sub-assemblies) have reserved slots in the matrix.
  When they land, the test gains entries; the policy doesn't shift.
- The TechDebt ratchet ensures the heavy-package refs currently in
  `Honua.Core` migrate out monotonically; they cannot grow.

### Negative

- Every new top-level assembly requires an ADR update. The cost is
  intentional: structural changes warrant a structural decision record.
- The matrix is a single-source-of-truth artefact. Conflicting edits in
  parallel PRs will collide in the cell-allow-list literal in the arch test.
  The collision is mechanical (a textual merge conflict in one C# array
  literal) and is resolved by re-running the test after merge.

### Neutral

- The policy formalises invariants that the existing tests
  (`CoreAbstractionsIsolationTests`, `DependencyRulesTests`,
  `CrossProtocolIsolationTests`) already enforced piecewise. The new test
  subsumes none of them — each guards a complementary concern (heavy
  packages / specific dependency direction / cross-protocol leakage). The
  module-dependency test guards the macro shape; the others guard the
  micro-rules within each tier.

## Cross-links

- [ADR-0041](0041-core-abstractions-extraction.md) — why `Honua.Core.Abstractions` exists and what it contains.
- [ADR-0042](0042-per-protocol-test-project-split.md) — the test-side mirror of the protocol-module tier.
- [ADR-0043](0043-modularization-ci-rework.md) — how the CI shards line up with the tiers in this matrix.
- [ADR-0044](0044-server-infrastructure-decomposition.md) — how `Honua.Hosting` was carved out of `Honua.Server`.
- [ADR-0046](0046-audit-c3-database-session-progressive-migration.md) — the progressive de-leak pattern used when shrinking the Abstractions surface.
- *(Historical, removed from repo: `docs/contributor/architecture-overview.md`, `docs/contributor/package-and-module-governance.md`.)*
