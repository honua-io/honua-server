---
type: reference
title: "gRPC"
description: "Honua hosts a versioned gRPC surface from the `Geospatial.Grpc` protocol package (geospatial.v1 protobuf package, Geospatial.V1 .NET namespace) for high-throughput feature, geoprocessing, spec, and scene access."
resource: "honua://capability/serve.grpc"
---
# gRPC

Honua hosts a versioned gRPC surface from the [`Geospatial.Grpc`](https://github.com/honua-io/geospatial-grpc) protocol package (`geospatial.v1` protobuf package, `Geospatial.V1` .NET namespace) for high-throughput feature, geoprocessing, spec, and scene access.

## .NET package installation

gRPC remains **supported for 2026.1**. `Geospatial.Grpc` is published to
[nuget.org](https://www.nuget.org/packages/Geospatial.Grpc/) and installs
anonymously:

```bash
dotnet add package Geospatial.Grpc
```

No feed configuration, package-source mapping, or token is needed. Pin the exact
version certified for your server release if you need reproducibility; the
server's own dependency pin is described under [versioning](#versioning-and-deprecation-policy)
below.

The producer attests tag-built package bytes before publishing. Verify a
downloaded archive with:

```bash
gh attestation verify Geospatial.Grpc.X.Y.Z.nupkg --repo honua-io/geospatial-grpc
```

Installing this package does not upgrade the server dependency or expand its
certified operations.

## Connection

| Item | Value |
| --- | --- |
| Port | 8081, HTTP/2 cleartext (h2c) — `Kestrel:Endpoints:Grpc:Url = http://+:8081` (Docker images expose 8080 HTTP + 8081 gRPC; `HONUA_GRPC_PORT` in docker-compose). |
| Health | gRPC health checks enabled (`grpc.health.v1.Health`). |
| Reflection | Server reflection enabled in Development only; production clients should use the published protobuf descriptors. |
| Compression | gzip response compression negotiated by default. |
| Message size | 16 MiB send/receive default; `Grpc:MaxReceiveMessageSize` / `Grpc:MaxSendMessageSize` to override. A message sent without a credential is at most 1 MiB (`Limits:Query:MaxReadOnlyPayloadSize`), also after decompression. |
| Message content | A request message that is malformed, or that sets a singular message field or a `oneof` more than once, is refused with `INVALID_ARGUMENT`. The [request limits](../configuration/environment-variables.md#fixed-request-limits) also bound the entries of a message. |
| Streaming page size | `Grpc:StreamBatchSize` (default 1000 features per message). |

## Browser authentication

Same-origin gRPC-Web clients can authenticate with the Console's browser session
over HTTPS. Obtain a fresh token from `GET /api/v1/admin/auth/csrf` after sign-in
and send it in `X-Honua-CSRF` on each gRPC-Web request, including read RPCs that use
HTTP POST. Keep the token in memory. Missing or invalid CSRF protection returns
gRPC status `7` (`PermissionDenied`) with a `grpc-message` explaining the required
header.

Clients using an explicit API key or bearer validate that credential independently
of any ambient session cookie. Successful explicit authentication reaches the RPC
without a session CSRF token; invalid credentials do not fall back to the cookie.
See [browser administrator sessions](../../guides/secure/authentication.md#browser-administrator-sessions)
for session lifecycle and CSRF requirements.

## Services (geospatial.v1)

| Service | RPCs | Purpose |
| --- | --- | --- |
| `FeatureService` | `DescribeService`, `DescribeLayer`, `QueryFeatures`, `QueryFeaturesStream` (server streaming), `QueryRelatedRecords`, `DownloadReplicaPage`, `ApplyEdits`, `ApplyServiceEdits`, `ListAttachments`, `GetAttachmentUrl`, `UploadAttachment`, `BeginAttachmentUpload`, `UploadAttachmentChunk`, `CommitAttachmentUpload`, `AbortAttachmentUpload`, `DeleteAttachment` | Feature query, related records, and single- or multi-layer edits; respects per-service protocol enablement and access policy. |
| `ProcessService` | `ValidatePlan`, `DryRunPlan`, `SubmitJob`, `GetJob`, `GetJobResult`, `CancelJob` (`ExecutePlan` and `ExecutePlanStream` currently return `UNIMPLEMENTED`) | Canonical geoprocessing runtime (same backend as GPServer and OGC API Processes). Use `SubmitJob` for asynchronous execution; synchronous and streaming plan execution are not yet implemented. |
| `SpecService` | `PlanSpec`, `ApplySpec` (server streaming), `CancelApply` | Spec plan/apply engine. |
| `SceneService` | `ListScenes`, `GetScene` | Scene dataset discovery. Experimental: registered only when `Capabilities__Experimental__scene.catalog__Enabled=true`; otherwise `UNIMPLEMENTED`. |
| `TileService` | `GetTile`, `StreamTiles` (server streaming) | Tile retrieval. Experimental: registered only when `Capabilities__Experimental__serve.3d-tiles-scene__Enabled=true`; otherwise `UNIMPLEMENTED`. See [enable the 3D surfaces](3d-tiles-and-scenes.md#enable-the-3d-surfaces). |
| `ElevationService` | `GetElevation`, `GetElevationProfile` | Elevation point and profile queries. |

```bash
# In Development, list services and call a query via reflection
grpcurl -plaintext server.example.com:8081 list
grpcurl -plaintext -d '{"serviceId":"roads","layerId":0,"where":"1=1"}' \
  server.example.com:8081 geospatial.v1.FeatureService/QueryFeatures
```

## Native metadata discovery

Use unary `DescribeService` followed by `DescribeLayer` to discover the feature
surface over gRPC or gRPC-Web. Neither operation reads feature rows or needs a
GeoServices REST metadata request. The descriptors come from the same canonical
metadata snapshot and authorization policy as feature access.

`DescribeService` lists routable layers visible to the caller in ascending public
layer-id order. `page_size` defaults to 100 and accepts 1–1000; follow
`next_page_token` until empty. Tokens are bound to the service and snapshot
revision. Invalid or stale tokens return `INVALID_ARGUMENT`; each page evaluates
access again. Service capabilities are the union of its visible layers; check the
individual layer before enabling an operation.

`DescribeLayer` returns field definitions, defaults, coded/range domains,
subtypes and creation templates, relationships to accessible layers, spatial and
time metadata, editing tracking fields, and effective capabilities. Field masks
also apply to defaults, templates, key-field references and relationship keys.
The server omits facts absent from canonical metadata, including unknown time
zones and tracking timestamps. An absent default differs from an explicit null. Structured defaults are encoded
as JSON in the default value's string branch.

Fields of type `Decimal` and `TimestampOffset` carry exact values in the
`decimal_value` and `timestamp_offset_value` string branches. A PostgreSQL layer
reports these types only when it was published with `exactTypes: true` (see
[Connections and layers](../admin-api/connections-and-layers.md#exact-field-types));
otherwise `numeric` columns are `Double` and `timestamptz` columns are `DateTime`.

Managed edit capabilities require a writable storage binding, declared publication
capability and caller authorization. Unsupported operations remain false;
attachment editing additionally requires explicit attachment enablement. Clients must
respect these flags and surface unsupported operations explicitly.

The server maintains the editing tracking fields, as GeoServices `applyEdits`
does. `ApplyEdits` and `ApplyServiceEdits` ignore client values for the creator,
created-at, editor and updated-at fields. An insert stamps all four from the
authenticated caller and the server clock (one shared timestamp across all
layers of a multi-layer `ApplyServiceEdits` call). An update stamps the editor
and updated-at fields and keeps the stored creator values. Timestamps are
stamped into DateTime, Date, TimestampOffset, String, BigInteger and Double
fields; a tracking field of any other type, such as a 32-bit Integer, is left
empty.

`geospatial.v1` edit messages have no signal to clear a feature's geometry to
`null`: an absent or empty `geometry` field on an update leaves the stored
geometry unchanged. To clear a geometry, use an HTTP edit protocol such as
GeoServices `applyEdits` with `"geometry": null`.

## Related records and multi-layer service edits

`QueryRelatedRecords` queries a declared relationship from a bounded set of
distinct `object_ids` and returns grouped related features with bounded
continuation paging (`page_size`, `page_token`, `next_page_token`). Row
security and field masks apply to both the origin and related layers. Page
tokens are authenticated and encrypted via ASP.NET Data Protection, expire
after 15 minutes (with a 60-second clock-skew allowance), and are bound to the
request parameters, metadata snapshot revision, tenant, and stable caller
identity claims (excluding ephemeral JWT lifetime claims such as `exp`/`iat`).
Invalid, expired, or foreign tokens return `INVALID_ARGUMENT`.

`ApplyServiceEdits` applies edits across distinct managed layers of a service
within a single `RepeatableRead` transaction. Every layer is authorized,
validated, and checked for edit limits before the transaction opens. With
`rollback_on_failure: false`, each row runs inside a savepoint so individual
row failures do not abort other rows or layers. With `rollback_on_failure: true`,
any row or edit-hook rejection rolls back all layers and returns per-layer
results with error code `1000`. When `idempotency_key` is supplied, the server
commits a durable 24-hour receipt bound to the caller, service, and SHA-256
request fingerprint; retrying the same key with a different request returns
`INVALID_ARGUMENT`, and replayed responses re-apply current field visibility.

An edit result with error code `1009` means that the server lost the commit
acknowledgement: the row may have been saved. Do not treat it as rejected. Retry
with the same `idempotency_key`, or read the feature before you send the edit
again.

## Offline replica downloads

`DownloadReplicaPage` returns named feature attributes, geometry in the
response spatial reference, and object IDs for deleted features. It uses the
managed PostGIS change journal. It supports managed layers with standard
object IDs and no permanent or row-level filter. Each page rechecks layer
access and applies current field visibility.

Start with a service and layer ID, then pass each `next_page_token` as
`page_token` until a response returns a `checkpoint`. Apply every page to
the local replica before saving that checkpoint. For a later refresh, send
the saved `checkpoint` to start a delta and follow its continuation tokens
the same way. Apply upserts and deletes by object ID. Changes concurrent
with a download can reappear on the next refresh, so these operations should
be idempotent.

The default page size is 100 and the maximum is 500. Data Protection binds
tokens to the layer, its visible fields and output spatial reference, the
tenant, and the caller, so catalog changes elsewhere leave them valid. Page tokens
expire after 24 hours and checkpoints after 90 days. An invalid or expired
page token returns `INVALID_ARGUMENT`. A rejected checkpoint returns
`FAILED_PRECONDITION`; discard it and initialize a new local replica.

## Attachments over gRPC-Web

All attachment RPCs are unary, so browsers can use gRPC-Web without client
streaming. Resolve the service and layer with native metadata, then supply an
`AttachmentParent` with the public layer identifier and either the feature's
object ID or global ID. Every call checks feature visibility and returns
`NOT_FOUND` when the parent row is missing or hidden by row security.
- `ListAttachments` and `GetAttachmentUrl` require read access to the layer.
- `UploadAttachment`, `BeginAttachmentUpload`, `UploadAttachmentChunk`,
  `CommitAttachmentUpload`, and `AbortAttachmentUpload` require update (write)
  access to the layer; read access is not required.
- `DeleteAttachment` requires delete (write) access to the layer; read access
  is not required.
- Upload and delete calls also check the declared edit capability, attachment
  configuration, caller authorization, and ownership policy.

For content up to 1 MiB, call `UploadAttachment` with the bytes, total size,
SHA-256 digest, name, content type and an idempotency key. Larger files use
`BeginAttachmentUpload`, repeated `UploadAttachmentChunk` calls, and
`CommitAttachmentUpload`. Each chunk carries its offset and SHA-256 digest;
use the returned `next_offset_bytes` and `max_chunk_bytes` to resume. Chunks
are at most 1 MiB. Upload sessions and idempotency receipts last 24 hours.
An identical retry returns the accepted result; a conflicting chunk returns
`FAILED_PRECONDITION`. Commit verifies the complete size, digest and configured
content policy before publication. `AbortAttachmentUpload` releases an
unfinished upload. Configured total-size and allowed-content-type limits apply
to both upload paths.

`ListAttachments` returns native descriptors, including keywords, stable global
IDs and SHA-256 digests when available. Legacy attachments can lack these native
identity and digest fields. Page size defaults to 100, with a maximum of 500;
follow `next_page_token` with the same parent and filters. `GetAttachmentUrl`
returns an HTTPS signed download URL valid for five minutes. Download the content
from that URL; descriptors never expose storage paths. `DeleteAttachment` uses an
idempotency key and rechecks edit access before applying or replaying a deletion.

Session calls remain bound to the initiating caller and published layer. They
recheck authorization and feature visibility rather than treating possession of
a session ID as permission. Idempotency keys are required for upload and delete,
with a maximum of 256 UTF-8 bytes. Keep the same key and metadata when retrying.

## Feature query result contract (REST parity)

`QueryFeatures` (`QueryFeaturesResponse`) and `QueryFeaturesStream` (the first
`FeaturePage`) carry the same descriptive metadata that the GeoServices REST
`query` response returns inline, so clients reach result parity without a
separate layer-metadata round trip:

| Field | Meaning |
| --- | --- |
| `spatial_reference` | The spatial reference of the returned geometries. Reflects the requested `out_sr` when supplied, otherwise the layer's spatial reference. |
| `geometry_type` | The layer geometry type (`POINT`, `POLYLINE`/line, `POLYGON`, multi variants, or `NONE` for tables). |
| `object_id_field_name` | The primary object-id field name (defaults to `objectid`). |
| `fields` | Field definitions (name, type, length, nullability) for every non-geometry attribute field. |

Notes:

- For streaming queries the metadata is populated **only on the first
  `FeaturePage`**; subsequent pages set `is_last_page` and feature payloads only.
- `fields` is emitted for full feature payloads. The `return_count_only`,
  `return_ids_only`, and `return_extent_only` shapes return the relevant scalar
  (`count`, `object_ids`, `extent`) and still carry `spatial_reference` /
  `geometry_type`, but omit `fields`.
- `order_by` fields are resolved against the layer schema, so attributes declared
  as numeric, date, or time sort by value rather than as text, matching the REST
  adapters. Fields the schema does not declare keep text ordering.
- `out_statistics` and `group_by` are rejected with `INVALID_ARGUMENT`.
  `geospatial.v1` defines no aggregate result shape, so the server refuses the
  request rather than returning ordinary features. Use the GeoServices FeatureServer
  `query` parameters `outStatistics` and `groupByFieldsForStatistics` for aggregates.
- A `spatial_filter` must carry a geometry. A filter without one, an unknown
  `spatial_relationship` or `distance_unit`, a negative or non-finite `distance` or
  `nearest_count`, and non-finite coordinates return `INVALID_ARGUMENT`.
  `DISTANCE_UNIT_SURVEY_FEET` and `DISTANCE_UNIT_NAUTICAL_MILES` are converted to meters.
- Request geometries (spatial filters and edits) accept per-vertex `coords` or packed
  `ordinates` with `stride`, `has_z` and `has_m`. `delta_coords` needs a
  `CoordinateTransform`, which requests do not carry, so it returns `INVALID_ARGUMENT`.
  Responses use per-vertex `coords` and the `attributes` map.
- Metadata-fallback contract: if a client is pinned to an older `Geospatial.Grpc`
  package whose `geospatial.v1` messages predate one of these fields, that field
  is absent (proto3 implicit default) and the client should fall back to the
  native `DescribeLayer` RPC for the missing descriptor. Current `geospatial.v1`
  carries all four fields.

## Managed global-ID integrity

Declaring `editing.globalIdField` on an unbound managed feature layer creates a
per-layer unique UUID expression index. Explicit connections to the managed
database require the same index before the layer advertises managed writes;
metadata activation does not provision indexes through connection references.
A missing or mismatched index disables writes while branch reads remain available.
Uppercase and braced spellings identify the same UUID. Missing and empty values
do not conflict. The index also serves UUID
lookups and enforces uniqueness for concurrent writes and rows hidden by row
security. Object-ID-mode update and delete results carry the stored global ID
when the caller may see its field.

Migration and metadata activation refuse existing duplicate UUIDs or invalid
UUID values without rewriting features. Repair those values explicitly before
retrying. A failed activation leaves the previous metadata revision current.
The first activation that declares a global-ID field builds its index inside the
activation transaction, so feature writes to the managed table wait until that
build commits. On a large table, declare the field during a quiet period.
Later activations find the existing index and do not lock the table.
Once created, identity indexes remain in place across metadata changes, including
removal of a declaration. This preserves identity while older readers continue
serving during a rolling update.

## Versioning and deprecation policy

Every protobuf package carries a major-version suffix (`geospatial.v1`, future `geospatial.v2`); a service lives under exactly one major version, and versions are hosted side by side.

Within a major version the wire contract is frozen:

- Never remove, renumber, or change the wire type of a shipped field; never change `oneof` membership, implicit defaults, or a method's streaming direction.
- Changes are additive only: new fields with new tag numbers, new enum values, new messages, new RPCs.
- Retiring fields are marked `[deprecated = true]` (surfaced as `[Obsolete]` in .NET) for at least one minor release; fully retired tags and names become `reserved`.
- Status codes for established failure modes are part of the contract.

Breaking changes require a new major version introduced alongside the old one: open an interface ADR, add `proto/geospatial/v2/` in parallel, host both service versions, announce `v1` deprecation when `v2` ships, and keep `v1` functional for at least two minor releases (longer if contracted clients depend on it) before removal.

CI enforcement: protobuf changes in the `Geospatial.Grpc` package must pass a breaking-change linter (`buf breaking`) against the latest release tag, and the server pins a specific package version so consumer breaks fail the build.

The server pins `Geospatial.Grpc` **1.5.0**, which is on
[nuget.org](https://www.nuget.org/packages/Geospatial.Grpc/) and restores
anonymously.

### The freeze is binding

`1.0.0` promotes the `geospatial.v1` schema settled in `0.2.0-alpha.1` to the
permanent v1 compatibility contract in
[`VERSIONING.md`](https://github.com/honua-io/geospatial-grpc/blob/trunk/VERSIONING.md),
with no wire-surface change from that baseline. The Pre-1.0 Exception that
permitted a coordinated structural break inside `geospatial.v1` while the package
major version was `0.x` therefore no longer applies: the freeze described above
is binding, and bindings generated from `1.0.0` stay valid.

Two such breaks were exercised before the freeze. `0.2.0-alpha.1` promoted the duplicated job-lifecycle control-plane messages to `execution_types.proto` and converged `SpecService` onto them, and `0.1.0-alpha.3` unified the severity enums and widened feature-query pagination. The protobuf package stayed `geospatial.v1`, so no client support floor moved, but callers built against `0.1.x` bindings must regenerate. The changes that alter what a client reads:

| Change | Before | After |
| --- | --- | --- |
| Job-lifecycle messages | Per-service `Validate*Response`, `DryRun*Response`, `Submit*JobResponse`, `Get*JobRequest/Response`, `Get*JobResultRequest`, `Cancel*JobRequest/Response` | Shared `ValidateResponse`, `DryRunResponse`, `SubmitJobResponse`, `GetJobRequest`/`GetJobResponse`, `GetJobResultRequest`, `CancelJobRequest`/`CancelJobResponse` |
| Severity | `IssueSeverity` / `ValidationSeverity` / `SpecDiagnosticSeverity` (`ERROR = 1`) | Shared `Severity`, ordered ascending (`INFO = 1 < WARNING = 2 < ERROR = 3`) |
| `ErrorDetail` identity | `string error_code = 1` | `int32 code = 1`; the symbolic name Honua used to send is preserved in `details["error_code"]` |
| Edit errors | `EditError` | `ErrorDetail` |
| Feature-query pagination | `int32 result_offset = 8`, `int32 result_record_count = 9` | `int64 result_offset_long = 20`, `int64 result_record_count_long = 21`; fields 8/9 are `reserved` |
| Scene / style catalog pagination | `result_offset` + `result_record_count`, `exceeded_transfer_limit` | `page_size` + opaque `page_token`, `next_page_token` |
| Spec apply identity | `ApplySpecEvent.apply_token`, `CancelApplyRequest`/`CancelApplyResponse` | `ApplySpecEvent.job_id` (field 10), `CancelJobRequest`/`CancelJobResponse` |
| Spec node fragments | `map<string, string> inputs` / `parameters` | `map<string, ParameterValue>`; Honua accepts the `string_value` branch only |
| Spec cost / diagnostics | `SpecCostEstimate`, `SpecCostActual`, `SpecDiagnostic` | `DryRunResult` (fields 5-7 estimate, 8-10 actual), `ErrorDetail` |

`ListScenes` page tokens are opaque and server-issued; a token this server did not mint is rejected with `INVALID_ARGUMENT`. A zero or negative `page_size` returns the entire scene catalog (the catalog is a small bounded set), so `next_page_token` is empty in that case.

## Conformance

gRPC is a Honua-native surface (not OGC). Contract stability is tracked through the public-interface proof ledger; HTTP standards status lives in the [API standards summary](../compatibility/ogc-conformance.md).

## Guides that use this

- [Run geoprocessing](../../guides/query-analyze/run-geoprocessing.md)
- [React to changes](../../guides/edit/react-to-changes.md)
- [Publish 3D scenes](../../guides/publish/publish-3d-scenes.md)
