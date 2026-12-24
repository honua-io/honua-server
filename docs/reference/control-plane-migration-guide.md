---
type: reference
title: "Control Plane API Migration Guide"
description: "How to generate a client from the checked-in admin OpenAPI contract, which paths have been removed and what replaced them, and how breaking changes reach you."
---
# Control Plane API Migration Guide

This guide covers migration for the Honua control-plane (admin) API only. For SDK support windows and
release-channel expectations, see [Server + SDK compatibility](../concepts/ecosystem.md).

## Retirement of Studio APIs and `POST /api/v1/admin/maps` (ADR-0081)

Per [ADR-0081](../adr/0081-supersede-studio-skills-primary-agent-sdk.md), the Studio control-plane surface (`/api/v1/studio/*`, `/api/v1/studio/ai/*`, and Studio collaboration endpoints), `docs/developer/api-specs/studio-api.json`, and the Studio-backed `POST /api/v1/admin/maps` (`publishMap`) endpoint are removed without aliases.

- Build custom map and application experiences directly against the Honua SDKs and SDK Skills instead of server-hosted Studio drafts.
- Publish hosted map documents via `POST /api/v1/console/publications` or the `honua_publish_map` MCP tool (backed by the canonical content publication registry and served at `GET /api/v1/published/{*routeSlug}`, whose `contentPayload` is the document exactly as published).
- Native Forms (`/api/v1/admin/forms`, `/api/v1/forms`), Analysis content (`/api/v1/analysis/**`), Layers, Services, Styles, and Console publications remain intact.
- Forward-only migration `263_RetireStudioTables.sql` drops retired `studio_*`, `saved_map_*`, and `package_drafts` tables and removes retired `studio_published_version` / `studio_published_route` rows from `promotion_deployments`.

## Import load mode

File imports no longer accept `OverwriteExisting`. There is no alias.

- `POST /api/v1/admin/import/upload` takes the form field `LoadMode`, and `ImportFileFromUrlRequest` and `ImportFileFromObjectStoreRequest` take `loadMode`: `CreateOnly` (the default), `Append` or `Replace`.
- An import into a table that already exists is refused with `409 Conflict` and code `import.target_exists` unless `loadMode` is `Append` or `Replace`. A client that relied on a repeat import adding rows sends `Append`; a client that sent `OverwriteExisting=true` sends `Replace`.

## Exports admin API

Paired publications move out of the tile-operations API and become Exports under `/api/v1/admin/exports` (read routes under `/api/v1/exports/{exportId}/...`). There are no aliases for the retired fields or routes.

- `POST /api/v1/admin/tile-operations/jobs` no longer accepts `operation: "paired-publish"` or `"export"`, and `TileOperationStartRequestPayload` drops `publicationId` and `identityField`. Use `POST /api/v1/admin/exports` instead.
- `TileOperationProgressView` drops `publishedPublication`, and the `TileOpsPublishedPublication` schema is removed. Read Export status, versions, and URLs from `GET /api/v1/admin/exports` and `GET /api/v1/admin/exports/{exportId}`, and unpublish with `DELETE /api/v1/admin/exports/{exportId}`.

## Map and App routes

Map publication and Studio draft generation use the Map and App names. There are no aliases for the retired routes, operation IDs or body members.

- `POST /api/v1/admin/packages` becomes `POST /api/v1/admin/maps` (operation `publishMap`). The request carries the Map document in `map` and the response returns `mapId` and `map`. The success status remains `202 Accepted`.
- `POST /api/v1/studio/map-packages/generate` becomes `POST /api/v1/studio/maps/generate` (operation `generateStudioMap`).
- `POST /api/v1/studio/app-packages/generate` becomes `POST /api/v1/studio/apps/generate` (operation `generateStudioApp`).
- `POST /api/v1/admin/packages/validate` becomes `POST /api/v1/admin/reviews/validate`, and `POST /api/v1/admin/packages/preview` becomes `POST /api/v1/admin/reviews/preview` (operation IDs `validatePackage` and `previewPackage` are unchanged).
- Analysis content routes move from `/api/v1/analysis/content/items` (and `/items/{itemId}/...`) to `/api/v1/analysis/content/definitions` (and `/definitions/{definitionId}/...`).
- The public MapLibre style route template parameter is renamed from `GET /api/styles/{publicationId}.json` to `GET /api/styles/{layerId}.json` (the path value remains the exact graph Layer ID).

Regenerate SDKs from the matching server contract and upgrade the server, MCP contract and clients together. The [rc.2 release notes](release-notes/2026.1-rc.2.md) list the model, field and format renames.

## Forms routes and operation names

Forms authoring routes move from `/api/v1/admin/forms/packages` to
`/api/v1/admin/forms`; runtime routes move from `/api/v1/forms/packages` to
`/api/v1/forms`. Append the same Form ID, Version and action suffixes to the new
base. Version path parameters are named `formVersion` instead of `packageVersion`.
There are no aliases for the retired routes or operation names.

Regenerate SDKs from the matching server contract and update Console and direct
HTTP callers together. The persisted `honua.form-package.v1` document schema and
its wire fields retain their current names; this route change does not migrate
stored documents.

| Previous operation | Operation |
| --- | --- |
| `ListFormPackages` | `ListForms` |
| `CreateFormPackageDraft` | `CreateFormDraft` |
| `GetCurrentFormPackage` | `GetCurrentForm` |
| `ListFormPackageVersions` | `ListFormVersions` |
| `GetFormPackageVersion` | `GetFormVersion` |
| `UpdateFormPackageDraft` | `UpdateFormDraft` |
| `ValidateFormPackageDraft` | `ValidateFormDraft` |
| `PublishFormPackageDraft` | `GoLiveFormDraft` |
| `ReopenFormPackageVersion` | `ReopenFormVersion` |
| `GetPublishedFormPackage` | `GetReleasedForm` |
| `GetPublishedFormPackageVersion` | `GetReleasedFormVersion` |
| `GetFormPackageCompatibility` | `GetFormCompatibility` |
| `SubmitFormPackage` | `SubmitForm` |

The curated admin snapshot uses lower-camel-case operation IDs. Its validation
and publish operations become `validateFormDraft` and `goLiveFormDraft`.
`GetFormOfflinePolicy` keeps its name.

## rc.2 Layer selectors

Regenerate clients against the matching rc.2 admin contract. Global metadata and Connection routes accept `storageLayerId`; Service-scoped routes accept `serviceLayerIndex` with the Service. Publishing receipts expose `storageLayerId`, while a resolved native publish operation can also report its Service-local `serviceLayerIndex`. These numbers can differ; do not substitute one for the other.

The same change removes storage-derived public WFS, Records and style identifiers. Follow the [Layer identifier migration guide](../guides/migrate/public-layer-identifiers.md) and [breaking release note](release-notes/2026.1-rc.2.md) before qualifying SDKs or saved integrations against the candidate.

## Withdrawal of the COG publication endpoint

The revert of PR #5027 in PR #5042 withdraws the newly added
`POST /api/v1/admin/raster-artifacts/cog` endpoint and its
`CogArtifactDescriptor` and `CogArtifactPublishRequest` contract schemas.
The landing caused regressions in the trailing integration matrix, so its
additions are being withdrawn together before they are reintroduced.

Clients built against that trunk revision must stop calling this endpoint and
regenerate from the restored admin contract. There is no replacement admin
endpoint for this publication operation in the restored contract; defer workflows
that depend on it until a validated implementation is available. Existing raster
import and serving operations retain their previous contracts.

## Cache health without Redis fallback

The cache now runs in process memory on every node, so the Redis fallback it used to
report no longer exists. `GET /api/v1/admin/operations/cache/health` drops the
`fallbackEnabled` and `retryIntervalSeconds` properties from `OpsCacheHealthResponse`.
The other properties keep their names and meaning.

Clients that read either property should stop reading it and regenerate from the
current admin contract. There is no replacement, because no fallback or reconnect
interval remains to report.

## Cache server diagnostics withdrawn

The cache runs in process memory on every node, so there is no external cache server
left to inspect. The admin operation that reported that server's connection metrics is
removed with no replacement and now returns `404`. `OpsCacheHealthResponse` drops its
server information, and `OpsCacheStatisticsResponse` drops its server database size and
memory properties. The other properties keep their names and meaning.

Clients that call the removed operation or read those properties should stop and
regenerate from the current admin contract.

## Tile cache inventory and license capacity withdrawn

Generated tiles are no longer tracked in a shared index, and Honua does not meter
capacity. These admin operations are removed with no replacement:

- `POST /api/v1/admin/tile-operations/evict` and
  `GET /api/v1/admin/tile-operations/cache/inventory`.
- The `expire` and `delete` tile operations, and the `format` field of the tile
  operation request. `invalidate` clears response and CDN caches; it does not
  remove or expire generated tiles in object storage. Those tiles can still be
  served until their existing TTL expires. There is no admin replacement for
  `expire` or `delete`. A `format` value that clients still send is ignored.
- `GET /api/v1/admin/license/capacity`, `POST /api/v1/admin/license/capacity/surge`
  and the `capacity` property of the license status. Licenses that carry capacity
  terms are still accepted; the terms are ignored.

Clients that call these operations should stop calling them and regenerate from the
current admin contract.

## Tile operation response names

Responses from `/api/v1/admin/tile-operations/jobs` and its job, cancel and retry
routes use camelCase property names (`jobId`, `status`, `publishedArtifact`,
`archiveFileId`), like the other admin APIs. Earlier rc.2 builds sent PascalCase
names (`JobId`, `Status`). `status` is still the numeric `OperationStatus` value.
In `publishedArtifact`, `urlStrategy` and `storageProvider` are enum names such
as `PublicUrl` and `Local`, which the server already sent; the contract now
records them as strings.

The generic progress routes under `/api/v1/admin/operations` keep PascalCase
names for the same job record. Clients that read tile jobs through
`/api/v1/admin/tile-operations/jobs` should switch to the camelCase names and
regenerate from the current admin contract. The `@honua/sdk-js` PMTiles
lifecycle client already reads the camelCase names.

## Import scan result types

The import scan response schema uses `oneOf` to describe the default inventory
payload and the wrapper selected by `artifactSet=all`. Both response forms already
exist at runtime; this schema correction documents the existing choices. Callers
requesting the same artifact set continue to receive the same JSON shape.

When generating a client from the curated contract, select the response type that
matches the requested artifact set. See the [import and job reference](admin-api/imports-and-jobs.md)
for the request fields and artifact selections.

## Human approval of pending operations

Approval now requires one authorized person in a live interactive browser session (password or OIDC).
The requester may approve their own proposal. An API key, ordinary bearer or
agent token cannot approve, even when it has an admin or approve grant. Move
approval clients to the private human review flow described in
[authentication](../guides/secure/authentication.md#human-operation-approval).
A client or model confirmation does not establish human approval.

Regenerate clients from the Admin OpenAPI contract. Proposal details now include
`version`, `initiation` and `requiresReproposal`. Read the exact proposal or
coordinated-release gate review before deciding; the short-lived capability is
bound to its session, target version and plan. Refresh and review again after a
real change. Unchanged gate polling preserves the review.

Drain old approval writers and workers during deployment. Pending legacy
proposals need fresh proposals, and unpassed legacy coordinated-release gates
need fresh human reviews. Already claimed legacy executions and submitted child
operations retain their recorded authority and may drain. Deploy Server before
the Console companion; automation can continue proposing and monitoring work.

## Browser session CSRF protection

Cookie-authenticated clients must fetch `GET /api/v1/admin/auth/csrf` over HTTPS
and send its `requestToken` in the `X-Honua-CSRF` header for unsafe requests,
including sign-in, bearer issuance and logout. Keep cookies on the same origin.
Fetch a fresh token after password or OIDC sign-in because the token is bound to
the current identity. Coordinate this server update with the Console client.
See [browser sign-in](../guides/secure/authentication.md) for the session and
separate-origin bearer flows.

## Audit verification anchor status

`GET /api/v1/admin/observability/audit/verify` now always returns `anchorStatus` in
`ObservabilityAuditIntegrity`: `Checked`, `NotPublished`, `NotConfigured`, `Unavailable`
or `Rejected`. Clients generated from an earlier contract must be regenerated, because
the property is required. A strict client that rejects unknown properties must accept it.
See [Verify the audit trail](../guides/secure/compliance.md#verify-the-audit-trail) for what each value means.

## Migration Baseline

Before regenerating or upgrading SDK artifacts:

1. Confirm the target server release channel and admin API major.
2. Select the matching SDK line for JavaScript/TypeScript, Python, or .NET.
3. Review release notes for admin contract changes, deprecations, auth changes,
   and SDK regeneration requirements.
4. Continue with the generation and validation steps below.

## Generate a client

The first-party SDKs (`honua-admin` on PyPI, `@honua/sdk-js` on npm, `Honua.Sdk.Admin` on
NuGet) already wrap this API. To generate your own client, use the checked-in admin
OpenAPI contract with [OpenAPI Generator](https://openapi-generator.tech/):

```bash
openapi-generator generate -i docs/developer/api-specs/admin-api.json -g typescript-fetch -o ./honua-admin-client
```

The same file is served by a running deployment at `GET /api/v1/admin/openapi.json`. The
examples below show generated clients of that shape.

## SDK Usage Examples

### TypeScript

```ts
import { Configuration, ConnectionsApi } from "./typescript";

const config = new Configuration({
  basePath: "https://your-honua.example.com/api/v1/admin",
  headers: { "X-API-Key": process.env.HONUA_ADMIN_API_KEY ?? "" }
});

const api = new ConnectionsApi(config);
const connections = await api.getConnections();
console.log(connections);
```

### Python

```python
from honua_control_plane_sdk import Configuration, ApiClient
from honua_control_plane_sdk.api.connections_api import ConnectionsApi

config = Configuration(
    host="https://your-honua.example.com/api/v1/admin"
)
config.api_key["ApiKeyAuth"] = "your-api-key"

with ApiClient(config) as client:
    api = ConnectionsApi(client)
    print(api.get_connections())
```

### .NET (C#)

```csharp
using Honua.ControlPlane.Sdk.Api;
using Honua.ControlPlane.Sdk.Client;

var config = new Configuration
{
    BasePath = "https://your-honua.example.com/api/v1/admin",
    DefaultHeaders = { ["X-API-Key"] = "your-api-key" }
};

var api = new ConnectionsApi(config);
var connections = api.GetConnections();
Console.WriteLine(connections);
```

## When a breaking change ships

Breaking changes to the admin API arrive only in a new major path (`/api/v2/admin/*`),
except for emergency security fixes, and are announced in release notes with their
replacements ([versioning and support](versioning-and-support.md)). After upgrading:

1. Read the release notes for admin contract changes, deprecations and authentication changes.
2. Regenerate your client from the new contract and update your integrations.
3. Verify write-path behaviour against your automation (publish, update and import operations).

## GeoServices REST admin names

Regenerate admin clients from `docs/developer/api-specs/admin-api.json` after upgrading an evaluation build. These names moved together:

| Previous | Current |
|---|---|
| `/api/v1/admin/import/arcgis/migrations`, plus the manifest and parity routes under it | `/api/v1/admin/import/geoservices-rest/migrations`, with the same subpaths |
| Schema and operation names beginning `ImportArcGisMigration` or `ArcGisMigration` | The same names beginning `ImportGeoServicesMigration` or `GeoServicesMigration` |
| `sourceKind` value `arcgis-geoservices-rest` | `geoservices-rest`. A scan request still accepts `arcgis-geoservices-rest` |
| Diagnostic codes `ARCGIS_*` | `GEOSERVICES_*`. Reports already stored keep the codes they were written with |
| File-import preview format `EsriJson` | `GeoServicesJson` |
| Configuration section `ArcGisRest` | `GeoServicesRest`. Startup fails while `ArcGisRest` is set and names this replacement |

Migration 144 rewrites stored source-kind values to `geoservices-rest`. An older server refuses that database. The refusal points at [Rollback boundaries](../guides/deploy/upgrade-and-rollback.md#rollback-boundaries). Restore the backup taken before that migration, then start the older image.

## Service and layer lists

Regenerate admin clients from `docs/developer/api-specs/admin-api.json` after upgrading an evaluation build. `GET /api/v1/admin/services` and `GET /api/v1/admin/connections/{id}/layers` return one page instead of a `data` array.

| Query | Meaning |
|---|---|
| `page` | One-based page. Defaults to 1. Values below 1 return 400. |
| `pageSize` | Defaults to 100. Values outside 1 to 100 return 400. |
| `q` | Case-insensitive name contains. Longer than 200 characters returns 400. |
| `folderId` | Service list only. Omit for every folder. `root` selects services without a folder. An unknown folder returns 404. |

The service page is `items`, `page`, `pageSize`, `total`, and `layerTotal`. `total` counts services matching `q` and `folderId`. `layerTotal` is the sum of those services' layer counts, including services on other pages. The layer page is `items`, `page`, `pageSize`, and `total`. `total` counts layers matching `q` for that connection and `serviceName`. `serviceName` is unchanged.

## Removed Contract Paths

Endpoints removed from the published admin OpenAPI spec because they were already
removed at runtime. Clients calling these paths already receive `404`; removing them from
the spec prevents generated clients from emitting calls that cannot succeed.

| Removed path/schema | Replacement |
|---|---|
| `POST /api/v1/admin/manifest/apply` (`ManifestApplyRequest`, `ApiResponseManifestApplyResult`, `ManifestApplyResult`, `ManifestApplySummary`, `ManifestApplyEntry`) | GitOps release manifests; no mutating manifest-apply route remains |
| `GET /api/v1/admin/manifest` (`ApiResponseMetadataManifest`, `MetadataManifest`) | Read-only `GET /api/v1/admin/metadata/release-packages/{packageId}/gitops-manifest` and `GET /api/v1/capabilities/manifest` |
| `GET`/`POST`/`PUT`/`DELETE` `/api/v1/admin/gitops/watch`, `GET /api/v1/admin/gitops/changes`, `GET /api/v1/admin/gitops/changes/{id}`, `GET /api/v1/admin/gitops/changes/{id}/diff` (`ApiResponseGitOpsWatchConfigResponse`, `GitOpsWatchConfigRequest`, `GitOpsWatchConfigResponse`, `ApiResponseGitOpsChangeRecordResponse`, `ApiResponseGitOpsChangeRecordResponseArray`, `GitOpsChangeRecordResponse`, `ApiResponseGitOpsChangeDiffResponse`, `GitOpsChangeDiffResponse`) | GitOps release packages under `/api/v1/admin/metadata/release-packages/**` |
| `GET`/`POST` `/api/v1/admin/metadata/resources`, `GET`/`PUT`/`DELETE` `/api/v1/admin/metadata/resources/{kind}/{namespace}/{name}` (`ApiResponseMetadataResource`, `ApiResponseMetadataResourceArray`, `MetadataResource`, `MetadataResourceIdentifier`, `ResourceMetadata`) | Metadata v2 release packages and the layer authoring routes under `/api/v1/admin/metadata/layers/**` |


## Service time info withdrawn from the published operations

`PUT /api/v1/admin/services/{serviceName}/timeinfo` is not supported and answers `501`.
The API description no longer lists a `200` or `404` for it, and the operation
`admin.services.timeinfo.set` and its MCP tool are no longer offered. Set `timeInfo` on
each layer with `PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata`
(operation `admin.services.layer-metadata.set`).

## Folder proposal authorization

Folder proposals check the requester's current access to every affected Service
before acceptance. The server seals evidence of that check without retaining
caller role claims and revalidates it before execution. Changed or expired
authority requires a fresh proposal; refresh the catalog and submit again.
Role-policy changes conservatively invalidate pending Folder proposals, and
previously stored Folder proposals without this evidence must be submitted again.

## Deprecation rules

Deprecations follow the [versioning and support policy](versioning-and-support.md):
replacements are announced and documented, deprecated operations are preserved through the
grace period and answer with `Deprecation` and `Sunset` headers, and removal happens only in
the next major path.
