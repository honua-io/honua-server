---
type: guide
title: "Import from GeoServices REST services"
description: "You'll have a layer from a public GeoServices REST service copied into PostGIS and published in about 10 minutes."
resource: "honua://capability/import.geoservices"
---
# Import from GeoServices REST services

See the [Honua vocabulary](../../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

You'll have a layer from a public GeoServices REST service copied into PostGIS and published in about 10 minutes.

**Prerequisites:** A running server ([quickstart](../../get-started/quickstart.md)) and admin credentials ([authentication](../secure/authentication.md)). Queued imports require the durable job store, which lives in the server's system PostgreSQL database.

The GeoServices import API discovers layers on a live GeoServices REST service, pages features into a PostGIS table, and auto-publishes the result as a Honua layer. This guide covers a simple one-service import; for full migrations (inventory scans, styles, batches) see [Migrate from GeoServices REST](../migrate/from-geoservices-rest.md).

Source relationship declarations are retained during discovery, including their
related table IDs, key fields, roles, cardinality and composite ownership flag.
A single-layer import does not apply those cross-resource bindings. If the source
declares relationships, its row transfer can succeed while the job reports
`NeedsReview` with `fidelity.relationship.omitted` differences. Import the related
resources and use a reviewed relationship manifest with the published target IDs;
verify related-record queries before treating the dependency migration as complete.
Composite ownership requires a separate behavior review. A name match or a complete
row count is not proof that a relationship was recreated.

> Prefer an SDK? The same endpoints are wrapped by `honua-sdk-js` and `honua-sdk-dotnet`. Also available in Honua Console — UI guide coming soon.

## Steps

### 1. Discover the service

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `POST /api/v1/admin/import/geoservices/discover` with this body:

```json
{
  "serviceUrl": "https://services.example.com/rest/services/Parcels/FeatureServer",
  "timeoutSeconds": 30
}
```

Use an HTTPS service root URL ending in `FeatureServer` or `MapServer` (layer URLs are rejected). The response lists each layer's `id`, `name`, `geometryType`, and `featureCount`.

### 2. Start the import job

Run `POST /api/v1/admin/import/geoservices/start` with this body:

```json
{
  "serviceUrl": "https://services.example.com/rest/services/Parcels/FeatureServer",
  "layerId": 0,
  "tableName": "parcels",
  "targetSrid": 4326,
  "overwriteExisting": true,
  "autoPublish": true
}
```

Returns `202 Accepted` with a `jobId`. Optional fields: `whereClause` and `outputFields` to filter what is copied, `targetSchema` (a configured operational schema; see [Import files](import-files.md)), `batchSize`, `serviceName` (target Honua service for auto-publishing; `autoPublish` defaults to `true`).

Auto-publishing preserves a single source folder by default; a root source stays at root.
Omit `folderId` to retain that folder, send `null` for root, or supply an existing destination
folder ID. `publicName`, `namespace`, and a reviewed `plan` also control the publication target;
see [GeoServices import target rules](../../reference/admin-api/imports-and-jobs.md#geoservices-gsr-migration-import).

### 3. Poll the job

Run `GET /api/v1/admin/import/geoservices/jobs/{jobId}`, substituting the id returned in step 2.

Progress reports the current phase and feature counts. Cancel with `POST .../jobs/{jobId}/cancel`; list active jobs with `GET .../jobs`.

### Replace, cancel and retry

- With `overwriteExisting: true`, an existing table stays readable while the job runs and is replaced only when the transfer finishes. If any record fails to load, or the job is cancelled or interrupted, the existing table is left unchanged.
- A job that publishes into one service is refused, and the existing table is left unchanged, when a layer in another service already publishes the table. Import into that service, or choose a new table name.
- Without `overwriteExisting`, the job fails when the table already exists.
- Only one job can import into a table at a time. A second job for the same table fails without changing it; retry once the first finishes.
- If the source gains or loses records while the job runs, the job reports `needs-review` with a `fidelity.source.changed-during-transfer` difference. Re-run it once the source is quiet. See [fidelity verdicts](../migrate/from-geoservices-rest.md#replacements-retries-and-live-sources) for the full semantics.

## Verify

Once the job status is `Completed`, the auto-published layer is live:

Open `http://localhost:8080/ogc/features/collections` in a browser and confirm the imported collection is present:

```json
{"collections": [{"id": "…", "title": "parcels", …}], …}
```

## Authenticated sources

For secured GeoServices REST services, send a `credentials` object instead of embedding credentials in the URL. Queued imports accept either allowlisted secret references (`accessTokenSecretReference`/`passwordSecretReference`) or inline credentials (`accessToken`/`password`), which the server writes to the encrypted operation secret store bound to the job and strips before enqueueing so plaintext secrets are never stored in job records:

For a token stored in an environment-backed secret, run `POST /api/v1/admin/import/geoservices/start` with this body:

```json
{
  "serviceUrl": "https://example.com/rest/services/Private/FeatureServer",
  "layerId": 0,
  "tableName": "private_parcels",
  "credentials": {
    "mode": "token",
    "accessTokenSecretReference": "env:GEOSERVICES_REST_TOKEN"
  }
}
```

Supported modes are `token`, `oauth`, `basic` (`username` + `password`/`passwordSecretReference`), and `arcgis-token` (`username` + `password`/`passwordSecretReference`, with optional `tokenUrl` and `referer`).

## Troubleshoot

- **`ServiceUrl is required` or URL validation errors (400)** — use the HTTPS service root ending in `FeatureServer`/`MapServer`; embedded credentials and private/loopback addresses are rejected.
- **`Failed to connect to source service` (502)** — the source is unreachable or timing out; raise `timeoutSeconds` on discovery or `requestTimeoutSeconds` on the import.
- **Source authentication required/expired (401) or denied (403)** — supply or refresh source credentials; discovery preserves these statuses and does not misreport them as a connectivity failure.
- **`Durable import storage is unavailable. Configure the system database and job worker.` (503)** — queued GeoServices imports are stored as durable jobs in the system PostgreSQL database, and this server has no job store or queue; check that its system database is configured.
- **Plaintext credential rejected on start** — inline credentials on queued jobs require an active operation secret store; configure managed key-ring storage or supply allowlisted `accessTokenSecretReference`/`passwordSecretReference` values.
- **Secret reference refused (400) or not resolved** — a reference must be a whole `provider:identifier` value permitted under `Security__RequestSecretReferences__*` ([References supplied in a request](../deploy/configuration.md#references-supplied-in-a-request)), with a destination binding for the service's origin. Nothing is permitted by default.
- **Import completed but the layer is missing** — confirm `autoPublish` was not set to `false`; otherwise publish the imported table manually ([Publish layers](publish-layers.md)).

More help: [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Migrate from GeoServices REST](../migrate/from-geoservices-rest.md) — full migration workflow with inventory scanning.
- [GeoServices REST inventory discovery](../migrate/from-geoservices-rest.md) — pre-import compatibility scans.
- [Publish tiles](publish-tiles.md) — serve the imported layer as vector tiles.
