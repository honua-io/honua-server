---
type: reference
title: "Imports and jobs"
description: "Reference for importing vector and raster data (file upload, URL, GeoServer/GeoServices migration, raster registration) and for the job and operations endpoints used to track long-running work."
resource: "honua://capability/import.file"
---
# Imports and jobs

Reference for importing vector and raster data (file upload, URL, GeoServer/GeoServices migration, raster registration) and for the job and operations endpoints used to track long-running work.

All endpoints require admin authentication — see [Authentication](../../guides/secure/authentication.md).

## File and URL import

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/import/formats` | List supported import file formats |
| POST | `/api/v1/admin/import/preview` | Preview uploaded file content before import |
| POST | `/api/v1/admin/import/preview-url` | Preview data from a supported public object URL |
| POST | `/api/v1/admin/import/upload` | Upload and import data |
| POST | `/api/v1/admin/import/upload-url` | Import data from a supported public object URL |
| POST | `/api/v1/admin/import/upload-object` | Import an allow-listed `s3://` object with the host identity |
| GET | `/api/v1/admin/import/limits` | Get import size and concurrency limits |

In the authorized [API explorer](../openapi-and-explorer.md), run `POST /api/v1/admin/import/upload` and attach `parcels.geojson` to the `file` form field.

GSR File Geodatabases must be uploaded as a `.gdb.zip` archive that preserves the `.gdb` directory structure. FlatGeobuf and GeoParquet files upload directly. FlatGeobuf without a header CRS requires `sourceSrid`. GeoParquet with omitted `crs` defaults to OGC:CRS84; explicit `crs: null` instead requires `sourceSrid`. GeoParquet validates complete PROJJSON definitions, imports spherical edges with a warning, and refuses other non-planar edges, geometry nested inside a struct and multiple geometry columns before writes. See [Import files](../../guides/publish/import-files.md) for format-specific behavior.

For URL imports, send one `Idempotency-Key` header (1–200 characters). The key is scoped to the authenticated principal and tenant. Repeating the same effective request returns its accepted response and original job without another download or import; the `/api/v1/admin/imports` compatibility route uses the same identity. Reusing the key with a changed request returns HTTP 409. A retry while the first request is still being accepted or executed also returns HTTP 409 with a retry-later message; retry the same key and request after the first response completes. Omitted fields and their explicit defaults are equivalent. Changing a signed source URL changes the request.

Authorization, including OAuth scope restrictions, is checked again before replay. A failed durable audit check refuses the retry instead of returning stored success. Successful responses carry `X-Honua-Operation-Instance-Id`, `X-Honua-Audit-Id`, and `X-Correlation-ID` for the original operation. Requests without an idempotency key retain the ordinary import behavior.

## Uploads and import jobs

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/import/uploads` | List active uploads |
| GET | `/api/v1/admin/import/uploads/{uploadId}/progress` | Get upload progress |
| POST | `/api/v1/admin/import/uploads/{uploadId}/cancel` | Cancel an upload. Any server instance accepts the request; when another instance is receiving the upload, it stops within a few seconds, and an upload that finishes first is reported as completed. Returns `404` for an unknown or finished upload. |
| GET | `/api/v1/admin/import/jobs` | List active import jobs |
| GET | `/api/v1/admin/import/jobs/{jobId}` | Get import job status |
| POST | `/api/v1/admin/import/jobs/{jobId}/cancel` | Cancel an import job |

Run `GET /api/v1/admin/import/jobs/{jobId}`, substituting the id returned by the upload.

Besides the progress fields (`status`, `featuresProcessed`, `currentPhase`, `errorMessage`, and so on), the job document reports where the import runs:

| Field | Value |
|---|---|
| `runner` | `batch`: a batch-compute execution worker (AWS Batch on `aws-serverless`) runs the import. `in-process`: a long-lived server process runs it, either the job worker of any replica (durable job store available) or the server that accepted the upload (no durable job store). Absent on jobs recorded before 2026.1. |
| `instanceId` | The `Honua-Instance` identity of the process running the import; for `batch`, the AWS Batch job id when the worker runs on AWS Batch. Until a worker picks up a queued job, the instance that accepted the upload. |

With a durable runner the job is stored in the system PostgreSQL database, so it survives a restart of the server that accepted the upload. If the worker stops before it records an outcome (crash, timeout, cancellation, or a rejected batch submission), the status reflects the durable job's terminal state instead of staying `processing`. A host that cannot run background imports answers `503 Background import service not available` on the upload; the `import.background` capability states the runner (`batch`, `in-process` or `unavailable`) and, when unavailable, the cause in `reasonCode`.

## Resumable upload sessions

An upload session sends one large file in parts and publishes it as an immutable staged artifact. It needs the Local or AwsS3 file storage provider and the PostgreSQL system database; without them the routes are not available. With Local storage, replicas that accept parts for the same session must share the storage volume. Only a platform administrator can use these routes, agents are refused, and a session is visible only to the caller who created it.

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/upload-sessions` | Create a session, or return the one this `Idempotency-Key` created |
| GET | `/api/v1/admin/upload-sessions/{sessionId}` | Get the state and the parts already stored |
| PUT | `/api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}` | Upload one part |
| POST | `/api/v1/admin/upload-sessions/{sessionId}/complete` | Verify the file and publish the staged artifact |
| DELETE | `/api/v1/admin/upload-sessions/{sessionId}` | Abort an unfinished upload |

1. Create the session with the file's name, media type, size and SHA-256 digest. The response states `partSizeBytes` and `partCount`.
2. Upload parts `1` to `partCount` in any order. Every part has `partSizeBytes` bytes except the last, and each needs a `Content-Digest` header with its SHA-256 digest.
3. After an interruption, get the session and send only the parts missing from `acknowledgedParts`.
4. Complete the session. Repeating the request returns the same reference.

The result carries an opaque `reference` such as `honua-staged:v1:…`, which names no provider, location or credential. Pass it to a [scene import or ingest route](../protocols/3d-tiles-and-scenes.md#scene-files-from-an-upload-session) in place of a file. Errors are problem documents with a stable `code`, such as `upload.part_conflict`, `upload.digest_mismatch` or `upload.expired`. If the completed file has the wrong digest (`upload.digest_mismatch`) or is not allowed (`upload.content_rejected`), the server closes the session and discards its parts; start again with a new key. If an uploaded part is no longer stored (`upload.content_lost`), abort the session first, then start again with a new key. If the server's upload storage is full (`upload.insufficient_storage`, HTTP 507), retrying does not help until an operator frees space.

The server refuses a new session, before it accepts any part, when too many sessions are open (`upload.session_limit`, HTTP 429 with `Retry-After`) or when the declared file size does not fit in the space allowed for staged uploads (`upload.staged_bytes_limit`, HTTP 507). Both limits count the uploads of every caller on every server that shares the database. An upload counts towards the space at its declared size from creation until its files are removed: a completed artifact until its retention and leases end, and an aborted or expired session until the next cleanup, which runs every 30 seconds. Repeating the request of an existing session is never refused by a limit.

Only its owner can abort an unfinished session, and a completed artifact cannot be discarded before its retention ends. When other uploads use up a limit and you cannot wait for them, raise `StagedUploads__MaxOpenSessions` or `StagedUploads__MaxStagedBytes` and restart every server.

| Setting | Default | Meaning |
|---|---|---|
| `StagedUploads__MaxFileBytes` | 50 GiB | Largest file. A file also cannot need more than 10,000 parts. To raise it above `StagedUploads__MaxStagedBytes`, raise both; the server does not start otherwise. |
| `StagedUploads__MaxOpenSessions` | 100 | Most unfinished, unexpired sessions at one time |
| `StagedUploads__MaxStagedBytes` | 250 GiB | Most declared bytes of uploads whose files are still stored. It cannot be lower than `StagedUploads__MaxFileBytes`. |
| `StagedUploads__PartBytes` | 8 MiB | Part size for new sessions, capped by `Limits__Edits__MaxPayloadSize` |
| `StagedUploads__SessionLifetime` | 24 hours | Time to finish an upload |
| `StagedUploads__ArtifactRetention` | 7 days | Time a completed artifact is kept when no job holds it |
| `StagedUploads__TombstoneRetention` | 7 days | Time an aborted or expired session stays readable |
| `StagedUploads__MaxLeaseDuration` | 1 hour | Longest lease a job can take at once; it renews for longer work |

With Local storage, completion needs free disk space for a second copy of the file until the parts are removed; it checks for that space before joining and fails with `upload.insufficient_storage` when it is missing. Once an hour the server also removes session folders that no session names and that have not changed for `StagedUploads__TombstoneRetention`.

The space limit counts declared file sizes. It does not count that second copy, or extra copies of a part while two requests send the same part at once.

The server exports these metrics for uploads:

| Metric | Meaning |
|---|---|
| `honua_staged_upload_accepted_bytes_total` | Part bytes stored for the first time |
| `honua_staged_upload_retried_bytes_total` | Part bytes sent again after they were stored, or received and then discarded |
| `honua_staged_upload_limit_rejections_total` | Sessions refused, by `limit` (`open_sessions`, `staged_bytes`) |
| `honua_staged_upload_completion_duration_ms` | Time to join, verify and publish a file, by `outcome` (`published`, `rejected`, `failed`) |
| `honua_staged_upload_cleanups_total` | Cleanups of stored files, by `kind` and `outcome` (`removed`, `failed`) |
| `honua_staged_upload_oldest_orphan_age_seconds` | Age of the oldest files still waiting to be removed; absent when the last cleanup run failed. After you change `TombstoneRetention`, files closed under the old value show a wrong age until they are removed |

The byte and completion metrics show trends, not exact totals: a part whose database confirmation is interrupted is not counted as accepted, and two servers that complete the same upload at once can both record a completion.

### Upload sessions in S3

With `FileStorage__Provider=AwsS3`, every replica stages uploads in the configured bucket under `<KeyPrefix>/staged-uploads/<session>/`. The bucket and prefix come only from server configuration. Each part attempt is stored as its own object, and completion writes the joined file as a new object, so nothing staged is ever overwritten. A completed artifact is read only at the ETag recorded when it was written; if the object changes or disappears outside Honua, reads fail with `upload.content_lost` rather than return other bytes. On AWS the server authenticates with the workload's identity only: it refuses to start upload sessions when `FileStorage__AwsS3__AccessKeyId` or `FileStorage__AwsS3__SecretAccessKey` is set, unless `FileStorage__AwsS3__ServiceUrl` names an S3-compatible endpoint. It never gives clients or jobs a bucket name, object key, multipart upload ID, presigned URL or credential.

Completion reads the parts once, checks the SHA-256 digest as it goes, and sends the file as a multipart upload in 16 MiB parts (larger for files over 5 GiB). It needs no local disk and holds one part in memory per completion. `StagedUploads__MaxFileBytes` cannot exceed what one multipart upload holds (10,000 parts of 128 MiB); with a larger value, upload sessions fail with a configuration error until it is lowered.

The server's role needs `s3:PutObject`, `s3:GetObject`, `s3:DeleteObject` and `s3:AbortMultipartUpload` on `<KeyPrefix>/staged-uploads/*`, and `s3:ListBucket` and `s3:ListBucketMultipartUploads` on the bucket. Cleanup starts from the session records and runs again when a session is purged. As a backstop for cleanup a crash interrupts, add a bucket lifecycle rule on the prefix that aborts incomplete multipart uploads after one day and expires objects older than `StagedUploads__SessionLifetime` plus `StagedUploads__ArtifactRetention` plus `StagedUploads__TombstoneRetention`. On a versioned bucket, also expire noncurrent versions under the prefix.

## Migration scan

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/import/scan` | Scan a GeoServer or GSR GeoServices source and return a deterministic migration inventory artifact (`?export=json` returns it as a JSON attachment) |

`sourceKind` accepts `geoserver`, `geoserver-rest`, `geoservices`, `geoservices-rest`, and `ogc-api-features`; the legacy value `arcgis-geoservices-rest` is still accepted. Run a scan before any migration import job; use `scanCompleteness.status` and `overallCompatibility.level` as the planning gate.

A scan of an `ogc-api-features` source inspects at most 100 collections. Set `maxCollections`, up to 1,000, and a longer `timeoutSeconds` for a larger source. The report says how many collections it left out.

Run `POST /api/v1/admin/import/scan` with `{"sourceKind":"geoservices","sourceUrl":"https://example.com/arcgis/rest/services/Parcels/FeatureServer"}`.

## GeoServer migration import

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/import/geoserver/discover` | Discover GeoServer REST configuration and compatibility |
| POST | `/api/v1/admin/import/geoserver/start` | Queue a dry-run validation (`dryRun=true`) or bounded apply job |
| GET | `/api/v1/admin/import/geoserver/jobs` | List GeoServer import jobs |
| GET | `/api/v1/admin/import/geoserver/jobs/{jobId}` | Get GeoServer import job status |
| POST | `/api/v1/admin/import/geoserver/jobs/{jobId}/cancel` | Cancel a GeoServer import job |

Queued jobs persist request state before a worker runs, so credentials must use secret references (for example `"passwordSecretReference": "env:GEOSERVER_PASSWORD"`); plaintext passwords are rejected. Secret references are refused unless the operator has permitted them under `Security__RequestSecretReferences__*` ([References supplied in a request](../../guides/deploy/configuration.md#references-supplied-in-a-request)) and bound them to the source's origin; nothing is permitted by default.

## GeoServices (GSR) migration import

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/import/geoservices/discover` | Discover layers from a GSR service URL |
| POST | `/api/v1/admin/import/geoservices/start` | Start a GSR layer import job |
| GET | `/api/v1/admin/import/geoservices/jobs` | List GeoServices import jobs |
| GET | `/api/v1/admin/import/geoservices/jobs/{jobId}` | Get GeoServices import job status |
| POST | `/api/v1/admin/import/geoservices/jobs/{jobId}/cancel` | Cancel a GeoServices import job |

Authenticated sources send credentials in the request `credentials` object, never in the URL. Supported modes are `token`, `oauth`, `basic`, and `arcgis-token`. Queued jobs accept allowlisted secret references (`accessTokenSecretReference`/`passwordSecretReference`) or inline secrets when the operation secret store is available (the server stores inline secrets encrypted for the job's lifetime and strips them before enqueueing). The operator allowlist applies to secret references.

Run `POST /api/v1/admin/import/geoservices/discover` with `{"serviceUrl":"https://example.com/arcgis/rest/services/Parcels/FeatureServer"}`.

Auto-publishing preserves a single source folder by default. A root source stays at root.
The optional `folderId` field selects an existing destination folder; explicit `null` selects
root. Omit it to preserve the source folder. Invalid, reserved or nested source folders require
an explicit root or folder mapping. Folder access is managed through each service's policy.

For a new service, the source leaf becomes its public name. Honua allocates a different logical
service name only when the leaf collides with an existing identity; the public folder path stays
unchanged. `serviceName` explicitly selects a logical service. For a new explicitly named service,
`publicName` defaults to that name. An existing service keeps its public name and folder unless
the request supplies the same values; changing membership requires the service move operation.

A scan with `artifactSet: "all"` records `identity.importPlan` on the service and resource
identities, alongside `targetFolderPath` and `targetPublicName`. Supply that object as `plan`
when starting the import, keeping the returned identity values unchanged. The accepted response
also returns its `plan`. Admission revalidates
the chosen identities and refuses a changed or occupied target instead of allocating another
name. Queued execution and retries retain the admitted target. The same per-layer inputs apply
to batch migration requests; layers from the same source share one target plan.

An omitted `namespace` creates an unscoped publication. A supplied namespace uses the resolved
request tenant, which is retained for queued execution. Namespace text does not select a tenant.
Folders must belong to that same scope. The import plan contains mapping choices, not tenant
credentials.

Folder creation and service membership share the publisher's metadata mutation and compensation.
A failed publication can leave imported rows committed, while its new live service and unused
live folder are removed. Permanent path reservations remain; a retired attempted path requires
a new mapping. Unrelated concurrent catalog changes survive compensation.

## Raster import and cloud raster registration

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/import/raster` | Import a small raster file (<= 50 MiB GeoTIFF, PNG/JPEG world-file) synchronously into PostGIS |
| POST | `/api/v1/admin/import/raster/staged` | Start a durable staged raster import job from a completed resumable upload (`stagedReference`) or registered cloud raster source |
| GET | `/api/v1/admin/import/raster/jobs/{jobId}` | Get durable staged raster import job status and published catalog identity |
| POST | `/api/v1/admin/import/raster/jobs/{jobId}/cancel` | Cancel an in-flight durable staged raster import job and release its upload lease |
| GET | `/api/v1/admin/import/raster/formats` | List supported raster formats and extensions |
| POST | `/api/v1/admin/cloud-rasters` | Register a cloud-optimized GeoTIFF (COG) by URL; `layerId` is the storage layer ID |
| GET | `/api/v1/admin/cloud-rasters?layerId={layerId}` | List registered cloud rasters for a storage layer (`layerId` required) |
| GET | `/api/v1/admin/cloud-rasters/{id}` | Get a registered cloud raster |
| DELETE | `/api/v1/admin/cloud-rasters/{id}` | Remove a cloud raster registration |
| POST | `/api/v1/admin/cloud-rasters/{id}/refresh` | Refresh cached cloud raster metadata |
| POST | `/api/v1/admin/zarr-stores` | Register a Zarr store |
| GET | `/api/v1/admin/zarr-stores?layerId={layerId}` | List Zarr stores for a layer (`layerId` required) |
| GET | `/api/v1/admin/zarr-stores/{id}` | Get a Zarr store |
| DELETE | `/api/v1/admin/zarr-stores/{id}` | Remove a Zarr store |
| POST | `/api/v1/admin/zarr-stores/{id}/refresh` | Refresh Zarr store metadata |
| POST | `/api/v1/admin/multidim-coverages` | Register a cloud-optimized HDF5/NetCDF4 multidimensional coverage |
| GET | `/api/v1/admin/multidim-coverages?layerId={layerId}` | List multidimensional coverages for a layer (`layerId` required) |
| GET | `/api/v1/admin/multidim-coverages/{id}` | Get a multidimensional coverage |
| DELETE | `/api/v1/admin/multidim-coverages/{id}` | Remove a multidimensional coverage |
| POST | `/api/v1/admin/multidim-coverages/{id}/refresh` | Refresh multidimensional coverage metadata |

`POST /api/v1/admin/import/raster` answers `503` when the database has no `postgis_raster` extension (raster storage isn't installed); the message names the operator action. It answers `409` with a `Retry-After` header when another raster import into the same layer is still running after 5 seconds.

Raster import is multipart form-data with optional sidecars (`.pgw`/`.jgw`/`.tfw`/`.wld`, `.prj`). Subsequent uploads to a layer must match the layer's SRID and band count; mismatches return `400`.

Run `POST /api/v1/admin/import/raster` with form values `file=ortho.tif`, `layerId=1`, and `name=ortho-2026`.

## Tile operation jobs

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/admin/tile-operations/jobs` | Start a tile operation job |
| GET | `/api/v1/admin/tile-operations/jobs` | List tile operation jobs |
| GET | `/api/v1/admin/tile-operations/jobs/{jobId}` | Get tile operation job status |
| POST | `/api/v1/admin/tile-operations/jobs/{jobId}/cancel` | Cancel a tile operation job |
| POST | `/api/v1/admin/tile-operations/jobs/{jobId}/retry` | Retry a tile operation job |

Supported `operation` values: `seed`, `warm`, `invalidate`, `purge`, `archive`, `publish`. Exports have their own API, `/api/v1/admin/exports` ([guide](../../guides/publish/publish-tiles.md#export-a-layer-as-files)). The `publish` operation produces a durable PMTiles artifact described by `publishedArtifact` on the job-status response. See [Publish tiles](../../guides/publish/publish-tiles.md).

Run `POST /api/v1/admin/tile-operations/jobs` with `{"operation":"seed","layerId":42,"minZoom":0,"maxZoom":12}`.

## Operations and durable jobs

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/operations/{operationId}` | Get operation progress and status |
| POST | `/api/v1/admin/operations/{operationId}/cancel` | Cancel an operation |
| GET | `/api/v1/admin/operations/active` | List active operations |
| GET | `/api/v1/admin/operations/type/{operationType}` | List operations by type |
| GET | `/api/v1/admin/jobs` | List durable execution jobs (cursor pagination, queue/status/resource filters) |
| GET | `/api/v1/admin/jobs/{jobId}` | Get durable job detail. A raster job also carries [`rasterExecution`](../raster-execution-telemetry.md#job-summary): its estimate, measurements and failure class |
| GET | `/api/v1/admin/jobs/{jobId}/logs` | Page structured execution logs |
| GET | `/api/v1/admin/jobs/{jobId}/artifacts` | Page artifact references with availability state |
| GET | `/api/v1/admin/jobs/{jobId}/actions` | List available job control actions |
| POST | `/api/v1/admin/jobs/{jobId}/cancel` | Cancel a queued, provisioning, or running job |
| POST | `/api/v1/admin/jobs/{jobId}/retry` | Retry a failed or cancelled job when policy allows |

Supported `operationType` values: `Upload`, `Import`, `Ingest`, `ExternalImport`, `TileCache`, `PMTilesArchive`, `PMTilesPublish`, `Export`, `RasterImport`, `Print`, `Geoprocessing`, `Publishing`, `Orchestration`. Cancelling an operation already in a terminal state returns `409`; cancelling an already-cancelled operation returns `200` idempotently.

Run `GET /api/v1/admin/operations/{operationId}` with the operation id returned by the long-running request.

## Related guides

- [Import files](../../guides/publish/import-files.md)
- [Import from object storage](../../guides/publish/import-from-object-storage.md)
- [Import from GSR services](../../guides/publish/import-from-geoservices-rest.md)
- [Migrate from GeoServer](../../guides/migrate/from-geoserver.md) and [from the reference GSR server](../../guides/migrate/from-geoservices-rest.md)
- [Publish rasters](../../guides/publish/publish-rasters.md)
- [Publish tiles](../../guides/publish/publish-tiles.md)
- [Monitor Honua Server](../../guides/deploy/monitoring.md)
