---
type: reference
title: "ADR-0078: 3D Scene Architecture — Canonical 3D Tiles, I3S Projection, and Runtime Resolution"
description: "Establishes OGC 3D Tiles 1.1 as the canonical hosted scene format, I3S as a compatibility projection, independent catalog axes, and non-serializable host auth sessions."
---
# ADR-0078: 3D Scene Architecture — Canonical 3D Tiles, I3S Projection, and Runtime Resolution

## Status

Accepted (2026-08-22); amended 2026-12-21, 2026-12-26, 2026-12-28. Tracked by
[#3278](https://github.com/honua-io/honua-server/issues/3278) and the 3D epic
[#3249](https://github.com/honua-io/honua-server/issues/3249). This ADR is the
architecture input to the 2026.1 capability truth pass in
[#3279](https://github.com/honua-io/honua-server/issues/3279); it does not promote
any deferred capability to implemented.

> **Amendment (2026-12-21):** Verified against `origin/trunk`.
> - `QuantizedMeshTerrainEndpoints.cs` now exists at
>   `src/Honua.Server/Features/Protocols/Terrain/QuantizedMesh/QuantizedMeshTerrainEndpoints.cs`
>   (no longer solely deferred).
> - `ISceneNodeGeometryProvider` still has no production implementation in
>   `src/`, so I3S remains a descriptor/node-metadata preview (`404` on
>   geometry).
> - Saved-map collaboration sessions referenced in Context were retired with
>   Studio per [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md).
> - Competitor prose flagged by `scripts/ci/competitor-terms.v1.json` has been
>   neutralized.

> **Amendment (2026-12-26):** Verified against `origin/trunk`.
> - Corrects the stale 2026-12-21 note on I3S geometry: `II3sSceneResourceProvider`
>   has a production implementation, `HostedI3sSceneResourceProvider`
>   (`src/Honua.Scene/Assets/HostedI3sSceneResourceProvider.cs`), registered as a
>   singleton in `src/Honua.Protocols/Scene/SceneServiceCollectionExtensions.cs`.
>   It decodes hosted `.b3dm`/`.glb` tilesets into I3S node geometry, attributes,
>   materials, PNG/JPEG textures, and statistics under both
>   `/rest/services/{sceneId}/SceneServer/...` and `/scenes/{sceneId}/SceneServer/...`
>   within the documented I3S scene limits.
> - `ISceneNodeGeometryProvider` remains an optional unregistered extension hook;
>   when absent, `I3sSceneServerEndpoints` uses `II3sSceneResourceProvider` for
>   hosted scenes. `serve.i3s-scene` remains Enterprise-gated (`402` when
>   unlicensed) and Experimental (off by default until
>   `Capabilities:Experimental:serve.i3s-scene:Enabled=true`).

> **Amendment (2026-12-28):** Verified against `origin/trunk` (`#3288` / `#3443–#3448`).
> - **Shared upload-to-resolve delivery pipeline:** Large or interruptible scene
>   sources enter through the shared resumable upload-session contract
>   (`/api/v1/admin/upload-sessions/*`, returning an opaque, credential-free
>   `stagedReference`) consumed by `POST /api/v1/admin/scenes/ingest/{archive,model,citygml,pointcloud}`
>   alongside feature-layer `POST /api/v1/admin/scenes/generate`. Each job runs
>   through `SceneGeneration` under shared PostgreSQL quota/storage accounting
>   (`GET /api/v1/admin/scenes/usage`), promotes an attempt-fenced immutable
>   object revision (streamed per object on S3-compatible / Azure Blob origins
>   without whole-tree hydration, with a 1-hour grace sweep for unserved objects),
>   and projects lifecycle state through the thin `GET /api/v1/admin/scenes/assets*`
>   view over catalog + job state (no second asset table or duplicate workflow
>   state machine). Runtime clients consume the canonical credential-free resolver
>   (`GET /api/scenes/{sceneId}/resolve`, gRPC `SceneService.ResolveScene`, and
>   MCP `honua_scene_resolve`) and, when protected, bind an ephemeral host-local
>   session via `POST /scenes/{sceneId}/access-envelope`.
> - **Independent maturity axes:** HTTP/CesiumJS 3D Tiles serving (including
>   archive/model import, feature-layer generation, and quantized-mesh terrain),
>   gRPC `SceneService`/`TileService`, Enterprise I3S `SceneServer`, direct COPC
>   range serving (`/scenes/{sceneId}/copc`), OGC API - 3D GeoVolumes
>   (Experimental candidate draft), and Azure Blob storage qualification
>   (`#3456`) advance on independent maturity and evidence axes. I3S, gRPC,
>   COPC, and Azure qualification do not block HTTP/JavaScript 3D Tiles maturity.
> - **Client SDK alignment:** `@honua/app-platform/scene-workspace` and
>   `@honua/sdk-js/scene-workspace` were retired under
>   [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md); browser apps
>   consume `/api/scenes/{sceneId}/resolve` + `POST /scenes/{sceneId}/access-envelope`
>   directly with CesiumJS and `/terrain/{datasetId}/tile.json` with MapLibre.
>   `HonuaSceneGrpcService.ResolveScene` is shipped on `origin/trunk`. See the
>   cross-surface guide in [3D in Honua](../guides/3d-in-honua.md).

## Context

Honua already has several substantial but uneven 3D surfaces:

- hosted 3D Tiles routes, protected-asset access envelopes, and a scene registry;
- deterministic generation from PostGIS features, CityGML/BIM ingest, and
  LAS/LAZ/COPC point-cloud ingest;
- public scene list, metadata, and resolve routes plus gRPC projections;
- I3S service, layer, node-page, statistics, geometry, and attribute routes;
- Terrain-RGB tiles and numeric elevation/terrain-analysis endpoints.

The presence of a route is not proof that its capability is renderable or
release-ready. In particular, I3S has no production
`ISceneNodeGeometryProvider`, so its geometry and geometry-backed attribute
routes return an honest `404`. Its descriptor and node metadata are a preview,
not a renderable I3S claim. The public scene contracts are not yet published as
versioned cross-SDK fixtures. Hosted 3D Tiles also lacks a governed client
evidence lane. Those facts require 2026.1 maturity demotions even though much of
the server implementation exists.

The domain model also conflates two independent questions. `SceneDatasetType`
currently mixes how bytes are served (`HostedTiles`, `Terrain`) with what those
bytes mean (`Building`, `PointCloud`). That ambiguity leaks into discovery and
I3S layer-type selection. At the same time, summary and metadata DTOs expose a
tileset URL even though endpoint choice must account for representation,
authentication, and client support. Without an authority for that choice, SDKs
can invent incompatible resolution behavior.

Finally, protected 3D assets are a cascade: a renderer loads the root document
and then many nested resources. A serializable plan containing an API key,
Bearer token, or signed access-envelope token would leak credentials through
saved maps, collaboration logs, receipts, telemetry, and retries. Authentication
therefore has to be a runtime host resource rather than scene-plan data.

## Decision

### 1. Canonical hosted representation and I3S projection

**Decision:** OGC 3D Tiles 1.1 is the canonical representation for a hosted
Honua scene. I3S is an Enterprise compatibility projection of the same catalog
record and semantic content, never a second source of truth.

`/scenes/{sceneId}/tileset.json` and its asset tree are the canonical hosted
scene. CityGML/BIM and point-cloud ingest produce 3D Tiles. Generation from a
feature layer also produces and registers 3D Tiles. A scene's identity,
authorization policy, extent, content kind, and lifecycle remain catalog facts;
an I3S adapter projects those facts into SceneServer documents.

For 2026.1, the honest I3S posture is **descriptor/node-metadata preview**:
service and layer documents, node pages, statistics, and the available attribute
metadata may be projected, but renderable geometry is deferred until a real
provider and real-client evidence exist. A mapped geometry route that returns
`404` without a production provider is not an implemented rendering capability.

I3S geometry work may transcode from canonical scene content, but must not create
an independently managed I3S scene registry or let I3S metadata diverge from the
catalog. Per-node geometry, textures, and paging are later implementation work.

### 2. Ingest and native-process boundary

**Decision:** CityGML and LAS are accepted through admin ingest and materialized
as 3D Tiles. LAZ/COPC decompression and projected point-cloud reprojection run
through the out-of-process native `pcloud.translate` worker; PDAL and other
native point-cloud libraries do not enter the AOT web-server image.

The native-profile worker performs only the work that needs PDAL: decompressing
LAZ/COPC to uncompressed LAS and, when requested, reprojecting to EPSG:4979. The
managed server pipeline then parses LAS and builds the same PNTS/3D-Tiles output
as an uncompressed upload. This keeps tiling, catalog registration, policy, and
output determinism in the managed scene pipeline.

When no compatible worker is configured, compressed or projected input fails
explicitly; it must not be accepted as if conversion occurred. Documentation
must describe worker-configured dispatch and the honest failure path. Direct
COPC range serving is a separate future representation, not evidence that COPC
ingest or 3D-Tiles generation completed.

### 3. Separate serving representation from semantic content

**Decision:** The catalog models its canonical `servingFormat` and semantic
`contentKind` as independent axes. Runtime resolution separately identifies the
format of each endpoint projection. Protocol adapters and clients must not infer
any one of these values from another.

The initial vocabulary is:

| Axis | Values | Meaning |
| --- | --- | --- |
| `servingFormat` | `3d-tiles`, `quantized-mesh`, `copc` | The canonical persisted representation registered by the catalog. |
| `contentKind` | `3d-object`, `building`, `point-cloud`, `terrain`, `unclassified` | The semantic kind used for presentation and compatibility projection; `unclassified` is the explicit migration-safe wire value when legacy provenance cannot prove a semantic kind. |

Examples make the distinction load-bearing: CityGML registers
`3d-tiles/building`; LAS registers `3d-tiles/point-cloud`; an ordinary mesh is
`3d-tiles/3d-object`; a future Cesium terrain endpoint is
`quantized-mesh/terrain`. I3S `layerType` and store profile derive from
`contentKind`, never from `servingFormat`.

Resolution uses a distinct closed `endpointFormat` vocabulary: `3d-tiles`,
`i3s`, `quantized-mesh`, and `copc`. It describes the protocol/representation at
the returned endpoint, not catalog storage. For example, a scene whose canonical
`servingFormat` is `3d-tiles` may also resolve to an `i3s` compatibility
projection; that projection does not register I3S as another canonical store.

The existing enum/database/JSON values require a compatibility migration without
record loss, but their semantic axis cannot always be backfilled losslessly.
`HostedTiles` identifies the serving representation for existing mesh, CityGML,
and point-cloud publications, and configuration-defined scenes may carry no
semantic provenance at all. [#3409](https://github.com/honua-io/honua-server/issues/3409)
therefore maps `servingFormat` independently and assigns a classified
`contentKind` only when durable publish provenance or validated asset metadata
proves it. Otherwise list and metadata contracts return the exact
`contentKind: "unclassified"` wire value until an operator reclassifies the
record. That record stays discoverable through its canonical 3D-Tiles
representation, but `unclassified` never maps to an I3S layer/store profile or
another semantic projection. Migration must never guess `HostedTiles` to mean
`3d-object`. Unknown future values likewise fail or remain opaque rather than
silently falling back to `3DObject` in a public contract.

### 4. Canonical discovery and runtime resolution contracts

**Decision:** Scene list, scene metadata, and scene resolution are three distinct
canonical REST contracts. `GET /api/scenes/{sceneId}/resolve` is the sole
authority for runtime endpoint selection.

- `GET /api/scenes` returns compact summaries for discovery and filtering.
- `GET /api/scenes/{sceneId}` returns descriptive metadata and stable links.
- `GET /api/scenes/{sceneId}/resolve` returns the endpoints usable for the
  current scene. Each endpoint includes `endpointFormat`, media type, and
  authentication requirement plus a discriminated delivery affordance. An HTTP
  delivery contains its credential-free asset URL and, when protected, an
  `access-session` HTTP affordance (`href` plus `method: POST`) that a host
  invokes to establish access. A gRPC delivery instead contains the
  credential-free target, authority, transport profile, scene binding, and
  typed operation identifiers defined in Decision 10; it does not contain an
  HTTP access-session affordance. Methods and transport profiles are part of the
  versioned contract and golden fixtures, not implicit client defaults. Neither
  delivery embeds its resulting credential.

The existing `GET /api/v1/admin/scenes/{id}/resolve` route is a compatibility
projection, not another selection authority. It must delegate to the same shared
canonical resolver and preserve the same endpoint formats, availability
suppression, authorization, and typed delivery affordances. Operator-only embed
hints may be added around that result, but every HTTP URL or gRPC target must
derive from the canonical result rather than a second convention. If that
convergence cannot be preserved, the admin route is deprecated and removed.
[#3410](https://github.com/honua-io/honua-server/issues/3410) owns the convergence
and regression fixtures.

URLs retained in list or metadata shapes for compatibility are hints, not an
invitation for a client to choose a renderer or synthesize nested-asset URLs.
They must agree with resolution, but new endpoint selection behavior is added to
`/resolve`. A client selects from the resolution result according to its actual
provider support; it does not derive an endpoint from `contentKind`, a capability
label, or a URL convention.

The closed `endpointFormat` vocabulary defines schema values, not a claim that
every projection is currently available. Resolution returns an endpoint only
when its production provider and complete asset route are active, the current
request passes the capability entitlement and resource-authorization gates, and
the evidence posture permits advertising it as usable. In 2026.1 it must omit
I3S because descriptor/node metadata without production geometry is not
renderable, and it must omit COPC because no direct range-serving route exists.
I3S becomes selectable only after its geometry provider, Enterprise entitlement
gate, and real-client evidence land; COPC becomes selectable only after its
serving route, policy, and evidence land. Section 6 applies the same suppression
rule to quantized mesh.

Each contract gets its own versioned schema and golden JSON. Additive and
breaking-change rules apply per contract, rather than treating their different
shapes as accidental drift. [#3410](https://github.com/honua-io/honua-server/issues/3410)
owns the contract pack and drift gates.

### 5. Protected assets use a non-serializable host session

**Decision:** Serializable scene plans contain identity, presentation intent,
and authentication requirements, but never credentials. A renderer host owns an
opaque, non-serializable resource/session that resolves, obtains, refreshes, and
attaches credentials at request time.

The prohibition covers API keys, Bearer tokens, signed access-envelope tokens,
cookie material, prebuilt `Authorization` headers, and credential-bearing URLs.
None may appear in a saved map/app specification, authoring operation, SDK plan,
MCP result intended for persistence, collaboration record, receipt, or log.

The POST response has its own versioned runtime access-session contract. Along
with the opaque token, expiry/refresh timestamps, and allowed methods, it returns
structured request-credential transports. Each transport states its kind
(`header` or `query`), parameter name, and token value template. The canonical
header option is `X-Honua-Token`; the `token` query option remains available for
browser/WebView renderers that cannot attach headers to nested 3D-Tiles fetches.
The response also binds each transport to server-authoritative asset scopes,
expressed as an exact scheme, host, effective port, and canonical path-prefix
boundary. Hosts prefer the header when supported and attach either credential
only after canonicalizing the target URL and matching one of those scopes. They
strip the credential before following a redirect and re-evaluate the redirect
target; user-info URLs, foreign origins, sibling path prefixes, and other
out-of-scope nested resources receive no Honua credential. Template substitution
happens only inside the non-serializable host session: a query-token URL is never
placed in a plan, fixture, receipt, log, or collaboration record, and retains the
protected asset route's private/no-store cache treatment.

[#3433](https://github.com/honua-io/honua-server/issues/3433) owns the versioned
response fixture and transport drift tests.

For a protected HTTP scene delivery, the host:

1. calls the canonical resolve contract and observes the auth requirement;
2. invokes the returned credential-free `access-session` POST affordance, using
   its configured identity to acquire a short-lived asset session or access
   envelope rather than synthesizing a server route or assuming GET semantics;
3. selects a returned credential transport that its renderer supports and
   applies its request template only to root and nested asset requests inside the
   returned origin/path scopes, without mutating the serializable plan or leaking
   the credential to an absolute/cross-origin URI or redirect; and
4. refreshes or disposes the session independently of plan lifetime.

A protected gRPC delivery does not execute this HTTP acquisition flow. Its host
creates a channel from the returned credential-free target/authority/profile and
attaches configured call credentials at invocation time, outside the serializable
resolution and scene plan.

Language SDKs may expose this as an opaque handle, callback, interceptor, or
renderer resource. Whatever the spelling, serialization must omit it and a
deserialized plan must require a host to rebind authentication.

### 6. Terrain and elevation client paths

**Decision:** Terrain-RGB and raster DEM remain MapLibre/raster paths. Cesium
terrain consumes quantized mesh; Honua must not advertise a Cesium terrain
provider until a real quantized-mesh producer/provider and client evidence
exist.

Terrain-RGB is a raster encoding for MapLibre / GL `raster-dem` sources. Numeric
elevation value/profile endpoints and their higher-order analyses operate on the
raster catalog independently of a 3D renderer. A `Terrain` enum value or a
TileJSON endpoint does not constitute quantized-mesh support, and wrapping a
Terrain-RGB URL in a Cesium provider is not an acceptable compatibility shim.

Quantized-mesh generation/serving from DEM rasters is deferred to
[#3285](https://github.com/honua-io/honua-server/issues/3285). Until that lands,
`/resolve` must not offer a `quantized-mesh` endpoint. Elevation value/profile
remain Community; Pro terrain analyses retain their separate analytics keys and
license gates.

### 7. Edition and unlicensed-response contract

**Decision:** The seven existing capability keys use the editions and canonical
unlicensed responses below. Enterprise I3S and ingest denial is `402` through
`LicenseGate.RequireEntitlement`, not an ad hoc `403`.

| Capability key | Edition | Canonical unlicensed response | Scope note |
| --- | --- | --- | --- |
| `serve.3d-tiles-scene` | Community | N/A — Community has no lower unlicensed edition | Hosted 3D Tiles routes; maturity remains a separate evidence decision. |
| `serve.i3s-scene` | Enterprise | `402 Payment Required` | I3S compatibility projection, currently metadata preview. |
| `scene.catalog` | Community | N/A — Community has no lower unlicensed edition | List, metadata, and resolve; cross-SDK maturity is separately deferred. |
| `scene.bim-ingest` | Enterprise | `402 Payment Required` | CityGML/BIM ingest to canonical 3D Tiles. |
| `scene.pointcloud-ingest` | Enterprise | `402 Payment Required` | LAS and worker-backed LAZ/COPC ingest to canonical 3D Tiles. |
| `serve.elevation` | Community | N/A — Community has no lower unlicensed edition | Numeric value/profile serving; Pro analytics use their own keys. |
| `raster.terrain-rgb` | Community | N/A — Community has no lower unlicensed edition | MapLibre / GL `raster-dem` path, not Cesium terrain. |

`403 Forbidden` remains appropriate for an authenticated identity that lacks
resource authorization after it has the required product entitlement. It is not
the response for a missing edition entitlement. Capability maturity and edition
are independent: Community does not mean GA, and a deferred capability must not
be advertised as implemented merely because its edition is decided.

No generic `scene.generate` capability key is introduced by this ADR. Feature
layer generation is an admin operation producing Community 3D Tiles; typed BIM
and point-cloud ingest retain their existing Enterprise keys. A future product
boundary may add a key through the capability-registry process rather than an
endpoint-local check.

### 8. SLPK reader disposition

**Decision:** Delete the call-site-free `ReadFromSlpk` and `ConvertFromSlpk`
entry points and their dedicated tests in the truth pass. Do not publish an SLPK
import claim or capability key.

Those methods have no production route, no capability key, and do not provide a
complete geometry import pipeline. Keeping them creates a false impression that
an SLPK can be imported into a renderable scene. A future SLPK proposal must
start with a user-facing route, explicit edition decision, bounded archive
handling, full geometry/texture output, and real-client evidence; it can reuse
general I3S parsing primitives that remain useful.

### 9. Durable generation with deterministic LOD

**Decision:** 3D Tiles generation and CityGML/point-cloud ingest are durable,
job-based operations. Canonical submission returns `202 Accepted` plus a job
status URL; generated output is promoted and registered only after the complete
tileset succeeds validation.

For multipart CityGML/LAS/LAZ/COPC input, the endpoint first creates or claims a
durable staging reservation scoped to the tenant, submitter, and submission
idempotency key. That reservation has an independently discoverable identifier,
lease generation, and expiry in a staging index or provider lifecycle policy;
its cleanup does not depend on a job record existing. Request-level validation,
streaming into immutable staging, and digest verification complete before the
endpoint returns `202` or exposes a dispatchable job. The job persists only an
opaque input reference plus integrity metadata, never request streams, upload
bytes, credentials, or a machine-local temporary path. A live submitter/worker
renews or claims the lease. If the API dies after upload but before job creation,
an orphan sweeper/provider expiry reclaims the unclaimed stage; terminal jobs
schedule idempotent cleanup after the configured diagnostic/retry retention.

Async multipart submission requires the shared idempotency key. Its canonical
request fingerprint covers normalized form fields, target scene identity, and
the staged content digest/size/media type, and is scoped to the tenant and
submitter. Job creation conditionally binds that key and fingerprint to exactly
one staged digest and status URL. A retry with the same key and fingerprint
returns the existing job/reference, even after a lost `202`; a different
fingerprint returns a conflict, and neither path dispatches a duplicate job.
Any losing duplicate stage is aborted or left to its bounded orphan lease.

Feature-layer generation applies the same immutability rule without multipart:
submission pins a provider snapshot/version and includes it in the request
fingerprint. If the provider cannot retain a stable readable snapshot for the
job lifetime, submission materializes the bounded source into job-owned durable
staging before `202`. A retry never re-queries an unversioned live layer whose
features may have changed since admission.

Admission also captures the submitting principal's
`OperationAuditInfo.SubmitterSecurityContext` and a versioned, integrity-bound
`JobAuthorizationConstraint` beside that source snapshot. The authorization
constraint records the admission-time policy semantics as a canonical typed row
expression, exact visible-field allowlist, source/schema identity, and policy
revisions. Its digest is part of the request fingerprint. It does not serialize
raw SQL, and policy identifiers alone are insufficient because their definitions
are mutable.

Admission identifies every claim type referenced by the pinned row policy. A
deferred read is permitted only when an authoritative, replica-independent
identity source can re-resolve the stable principal and every one of those
non-role attributes as well as role membership. Otherwise admission materializes
the bounded authorized view into job-owned durable staging before returning
`202`; a captured claim value is never treated as current merely because role
membership was refreshed.

Before a deferred read, the background executor re-resolves every claim used by
both the pinned and then-current row policies and resolves the current field-mask
policy. The canonical query pipeline intersects the pinned row constraint with a
current predicate built from those live attributes, and intersects the pinned
and current field allowlists while reading the immutable source snapshot.
Tightening either policy removes access; a later role or attribute grant or a
relaxed row/mask definition can never add rows or fields to the admission-time
view. An inactive identity, removed role, changed/unresolvable referenced claim,
absent/stale context, deleted or untranslatable policy, incompatible schema
change, or unsupported intersection fails closed rather than falling back to a
service-wide catalog read. A worker reads an admission materialization only when
admission selected that path before `202`; it never switches to a stale captured
attribute after dispatch.

Admission also derives and pins an explicit output audience/access policy and
includes it in the request fingerprint. That policy must be provably no broader
than the principals whose canonical row predicate and field mask are equivalent
to the materialized view. It must never mechanically copy a source layer's
coarse `AccessPolicy`: an administrator's unmasked snapshot of an otherwise
public layer cannot become a public scene. If the scene policy model cannot
represent a safe audience, submission fails closed (or uses a representable
submitter-only private audience); it never widens the output. The catalog
candidate and protected asset session bind the pinned policy, normal scene reads
revalidate it, and later grants do not expand the audience of an existing static
scene.

The current synchronous `201` generation endpoint is transitional. An optional
bounded wait mode may preserve compatibility for small inputs, but it is not the
canonical contract and must converge on the same job/result record. Scene jobs
reuse the shared `ExecutionJobStatus` lifecycle from ADR-0031 unchanged:
`Queued`, `Provisioning`, `Running`, `Succeeded`, `Failed`, and `Cancelled`.
They do not introduce a scene-specific status enum or mapping. Jobs also expose
stable error codes, progress, and the final scene identity/resolve link.

[#3284](https://github.com/honua-io/honua-server/issues/3284) adds a dedicated
`ExecutionJobKind.SceneGeneration` and one unambiguous executor for that kind;
scene generation and staged scene ingest must not masquerade as `TileCache` or
reuse its executor. The scene executor may orchestrate the separately profiled
`pcloud.translate` native step from Decision 2, but the durable parent job keeps
its scene-generation identity and lifecycle.

Submission also pins the managed scene-generation execution contract in the
durable `ExecutionJobSpec`: `ContractVersion` names the serving/worker contract,
and `Artifact` is an immutable build or image digest rather than a moving tag.
Every automatic retry reuses both pins. A worker that cannot run them fails
closed, and changing either pin requires an explicitly submitted new job. When a
native translation is required, its child specification independently pins the
`pcloud.translate` contract version and immutable worker artifact digest.

The native child is idempotent with its parent. Before submitting translation,
the scene job derives a deterministic child operation/idempotency key and request
fingerprint from the parent operation id, step identity, staged input digest,
normalized translation arguments, and the pinned native contract/artifact. The
parent durably records that child reference and submits with the deterministic
key, never a random plan id plus a null idempotency key. After a crash, a retry
verifies the fingerprint and reattaches to the existing child/result instead of
dispatching another translation; a mismatch fails and requires a new parent job.

Native translation crosses the job boundary only by durable typed artifact
reference. The child reads the parent's immutable staged LAZ/COPC reference
directly and never receives base64 input in its plan. It publishes an immutable,
integrity-bound LAS reference with locator/version, size, media type, and digest,
never a `data:` URI or whole-file `byte[]` result. The parent durably binds that
reference before consumption and holds/renews its retention through every parent
retry; it cannot expire before parent terminalization plus the configured retry
or diagnostic window. Parent terminal cleanup releases both input and translated
artifact leases idempotently.

Parent cancellation/abandonment is a durable child-operation signal, not only a
one-time parent cleanup pass. It propagates cooperative cancellation to the
recorded child and identifies the expected parent operation generation/fencing
token. Child result publication conditionally verifies that the parent is still
active at that generation before binding or retaining an LAS artifact. A late or
racing result after parent terminalization is rejected/quarantined and reclaimed
by an independently retrying child-output reconciler or bounded provider expiry;
it cannot create or renew an unbound retained object. Parent cleanup remains
idempotent until the child acknowledges cancellation or any fenced late output
has been reclaimed.

The promoted asset tree and active catalog registration are required members of
one job-wide, attempt-fenced output-set manifest governed by ADR-0031 and
ADR-0071. Before dispatch, the coordinator prepares idempotent sink intents for
both members and captures their expected destination versions. An attempt writes
only to its immutable staged asset tree and a non-public catalog candidate. The
conditional `Running` to `Finalizing` handoff freezes the complete manifest to
the winning attempt/fencing token; a publication reconciler then advances both
sink intents under the same completion token. A changed or concurrently reserved
normalized scene destination fails its expected-version check; publication never
refreshes the expectation or falls back to last-writer-wins. Public asset/catalog
readers and job result projections expose neither member until the durable
manifest is `Complete`, and the job cannot become `Succeeded` before that point.
A crash or partial sink commit is reconciled idempotently for the same winning
attempt, never re-executed as a competing publication; cancellation/failure
aborts or quarantines the incomplete set without changing the previously
visible scene.

Large inputs retain deterministic quadtree LOD: stable partitioning, bounded
features per tile and depth, decreasing geometric error, and byte-stable asset
names for identical inputs. Validation covers the whole LOD tree and referenced
glTF assets, not only a single-tile fixture. Cancellation or failure cannot
leave a discoverable partial scene. [#3284](https://github.com/honua-io/honua-server/issues/3284)
owns this transition and its durable multi-level fixture.

### 10. MCP, gRPC, and SDKs are projections

**Decision:** MCP scene tools, gRPC scene services, and language SDKs project the
canonical REST list/metadata/resolve semantics. They do not define competing
scene contracts or independently infer runtime URLs.

Server adapters may call the shared catalog/domain service directly rather than
looping through HTTP, but their observable fields and endpoint-selection
behavior are governed by the versioned REST contract pack. MCP uses distinct
list/get/resolve operations. SDKs consume the same fixtures and treat resolution
as a runtime action. A projection may be idiomatic for its transport while
preserving scene identity, the two catalog axes, endpoint format/media type,
authentication requirement, and stable links.

Credential handling follows Decision 5 on every transport. A gRPC message or
MCP result may advertise that authentication is required; it must not turn an
ephemeral asset credential into serializable scene data.

Canonical resolution also chooses the delivery transport. An HTTP asset
endpoint carries its URL and, when protected, the credential-free
`access-session` POST affordance from Decision 5. A gRPC-capable endpoint instead
carries a typed TileService affordance: an absolute credential-free target URI,
explicit authority, closed transport profile (`grpc` or `grpc-web`), TLS
requirement, resolved scene binding, and the fully qualified
`geospatial.v1.TileService/GetTile` unary and
`geospatial.v1.TileService/StreamTiles` server-streaming operations. The target
selects the deployed public host and port; the client does not recover them from
out-of-band server configuration. The server derives it from trusted public
endpoint configuration, never an untrusted request `Host` or internal bind
address, and fails closed for a user-info-bearing, non-public, or profile/port
inconsistent target. The host creates the indicated channel and attaches its
configured call credentials only at invocation time. No call credential, HTTP
access-session result, or signed target enters protobuf. A client must not
discover TileService out of band and treat it as a way around the canonical
endpoint availability, entitlement, authorization, or evidence decision.

The currently published geospatial-grpc `SceneService` exposes only
`ListScenes` and `GetScene`, and their `SceneMetadata` omits both
`servingFormat` and `contentKind`, so even those operations cannot yet preserve
the canonical catalog axes. Protocol parity is blocked on
[geospatial-grpc#90](https://github.com/honua-io/geospatial-grpc/issues/90),
which owns additive `servingFormat` and `contentKind` fields/vocabularies on the
existing list/get metadata (including the exact `unclassified` representation)
plus an additive `ResolveScene` contract carrying endpoint format, media type,
auth requirement, and a typed delivery choice for the credential-free HTTP
`access-session` POST affordance or a credential-free target/authority/profile
for the existing TileService operations. After a new protocol package is
published,
[#3437](https://github.com/honua-io/honua-server/issues/3437) updates
Honua.Server's `Geospatial.Grpc` dependency and projects the same shared resolver
and resource-policy decision into gRPC before TileService or gRPC scene parity is
claimed. Neither gRPC scene parity nor cross-SDK parity may be claimed before
those changes land.

## 2026.1 truth posture

This ADR fixes architecture and licensing; it does not waive evidence. The
2026.1 truth pass records:

| Capability | 2026.1 maturity truth |
| --- | --- |
| `serve.i3s-scene` | Deferred — descriptor/node metadata preview; no production geometry provider. |
| `scene.catalog` | Deferred — canonical cross-SDK wire fixtures/evidence are absent. |
| `serve.3d-tiles-scene` | Deferred — server routes exist, but the governed client lane is absent. |
| `scene.bim-ingest` | Deferred. |
| `scene.pointcloud-ingest` | Deferred. |
| `serve.elevation` | Implemented as an independent server analysis capability. |
| `raster.terrain-rgb` | Implemented for MapLibre/raster use, not Cesium terrain. |

[#3279](https://github.com/honua-io/honua-server/issues/3279) applies these
truth labels, aligns the capability catalog and I3S license gate, corrects
LAZ/COPC documentation, and removes the dead SLPK entry points.

## Consequences

### Improved

- One catalog identity and one canonical hosted representation govern all scene
  projections.
- Renderer endpoint selection has a single versioned authority.
- Saved scene state is safe to persist because credentials are host resources,
  not plan properties.
- BIM and point-cloud semantics survive conversion to the same wire format.
- Terrain claims distinguish the MapLibre path that exists from the Cesium path
  that does not.
- Edition failures become consistent with the product-wide licensing contract.
- Capability truth can remain conservative without undoing architectural work.

### Costs

- The catalog needs a compatibility migration from the mixed dataset enum to two
  axes.
- Four separate public contract schemas and downstream fixture consumers must
  be maintained.
- SDK/rendering hosts need an explicit ephemeral resource/session abstraction.
- I3S remains a preview until production geometry and real-client evidence land.
- Generation and ingest need durable job state and atomic output promotion.

### Rejected alternatives

- **Make I3S an independent canonical store.** This would duplicate identity,
  policy, and lifecycle state and permit protocol drift.
- **Infer content from serving format.** Both buildings and point clouds are
  served as 3D Tiles, so the inference loses required semantics.
- **Treat Terrain-RGB as Cesium terrain.** Cesium's terrain provider contract is
  quantized mesh; relabeling raster tiles would be a false compatibility claim.
- **Put access tokens in resolved plans.** That makes short-lived secrets durable
  and observable in every consumer of the plan.
- **Keep the SLPK helpers as latent support.** Call-site-free metadata conversion
  is not a product capability and obscures the missing geometry pipeline.
- **Keep synchronous generation canonical.** Large LOD builds and native-worker
  conversion do not fit an HTTP request lifetime and cannot expose durable
  progress, cancellation, or retry semantics.

## Follow-up ownership

- [#3279](https://github.com/honua-io/honua-server/issues/3279): 2026.1 truth,
  licensing alignment, documentation correction, and SLPK removal.
- [#3409](https://github.com/honua-io/honua-server/issues/3409): catalog axes and
  compatibility migration.
- [#3410](https://github.com/honua-io/honua-server/issues/3410): versioned
  list/metadata/resolve contract pack and admin-resolve convergence.
- [#3433](https://github.com/honua-io/honua-server/issues/3433): versioned
  access-session response and credential-transport request templates.
- [geospatial-grpc#90](https://github.com/honua-io/geospatial-grpc/issues/90):
  additive list/get catalog axes plus `ResolveScene` protocol contract, typed
  HTTP/TileService delivery choices, and published package.
- [#3437](https://github.com/honua-io/honua-server/issues/3437): consume that
  package and project canonical resolution, authorization, and TileService
  transport selection in Honua.Server.
- [honua-sdk-js#1393](https://github.com/honua-io/honua-sdk-js/issues/1393),
  [#1394](https://github.com/honua-io/honua-sdk-js/issues/1394), and
  [#1396](https://github.com/honua-io/honua-sdk-js/issues/1396): consume the
  REST contract, bind protected renderer resources, and produce installed JS
  evidence in that order.
- [honua-sdk-dotnet#312](https://github.com/honua-io/honua-sdk-dotnet/issues/312):
  consume the versioned discovery/access-session fixtures and produce installed
  .NET package evidence; its scene certification feeds
  [#308](https://github.com/honua-io/honua-sdk-dotnet/issues/308).
- [honua-sdk-python#212](https://github.com/honua-io/honua-sdk-python/issues/212):
  consume the same fixtures, enforce scoped host-session attachment, and produce
  installed Python package evidence.
- [#3381](https://github.com/honua-io/honua-server/issues/3381): run the final
  coordinating lane against exact installed JS/.NET/Python packages, the exact
  server image/source, the gRPC package/server projection, and fixture revision;
  this is the promotion evidence owner rather than any repository-local smoke.
- [#3280](https://github.com/honua-io/honua-server/issues/3280): production I3S
  geometry, if/when the deferred lane resumes.
- [#3284](https://github.com/honua-io/honua-server/issues/3284): durable jobs and
  validated LOD fixture.
- [#3285](https://github.com/honua-io/honua-server/issues/3285): quantized-mesh
  terrain provider.
- [#3286](https://github.com/honua-io/honua-server/issues/3286): MCP projections
  after the canonical contract pack.

Release ordering is fail-closed: catalog migration lands first; REST and
access-session fixtures and the gRPC protocol/server projection all land next;
each repository then publishes its consumer package; #3381 runs the final
installed-candidate evidence against the exact server image/source, gRPC package,
and fixture revision. The SDK-local lanes feed #3381 but cannot promote maturity
by themselves. `scene.catalog` remains deferred until that coordinating lane
proves the JS, .NET, and Python consumers against the same versioned
list/get/resolve pack and proves canonical HTTP/TileService selection. Protected
host parity additionally requires their scope/redirect and credential-leak
evidence; examples or server-local SDK-shaped mocks do not satisfy it.
