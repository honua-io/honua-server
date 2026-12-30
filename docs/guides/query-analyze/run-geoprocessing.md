---
type: guide
title: "Run geoprocessing"
description: "Discover a server-side process, execute it synchronously or submit it as an asynchronous job, and fetch results — over OGC API Processes, with the same catalog reachable through the GeoServices REST-compatible GPServer adapter."
resource: "honua://capability/process.geoprocessing"
resources:
  - "honua://capability/analytics.buffer-aggregate"
  - "honua://capability/analytics.clustering"
  - "honua://capability/analytics.density"
  - "honua://capability/analytics.viewshed"
---
# Run geoprocessing

Discover a server-side process, execute it synchronously or submit it as an asynchronous job, and fetch results — over OGC API Processes, with the same catalog reachable through the GeoServices REST-compatible GPServer adapter.

**Prerequisites:** a running server ([quickstart](../../get-started/quickstart.md)) and an API key — process execution requires an authenticated caller with the process-execute grant ([authentication](../secure/authentication.md)). Analytic built-ins require `Process.Execute`; imports, catalog mutations, and durable sinks additionally require `Process.ExecuteMutatingProcess`; operator-supplied code additionally requires `Process.ExecuteCustomCode`.

Process discovery is open. Omit `Prefer` for bounded synchronous execution when the process advertises `sync-execute`; send `Prefer: respond-async` for durable asynchronous execution. `respond-sync` is not a defined preference and is not acknowledged. The full operation catalog with every parameter is in the [geoprocessing operations reference](../../reference/geoprocessing-operations.md).

## Steps

1. List the available processes. The list contains the canonical `honua-geoprocessing` plan runner plus individually-projected catalog processes such as `geometry.buffer`, `geometry.clip`, `geometry.dissolve`, `analytics.spatial-join`, and `analytics.density-managed`:

   Open `http://localhost:8080/ogc/processes/processes` in a browser.

2. Describe the process you want — the response lists its inputs with schemas:

   Open `http://localhost:8080/ogc/processes/processes/geometry.buffer` in a browser.

   `geometry.buffer` takes `wkb`, `srid`, `distance`, and optional `geodesic` and `unit` inputs. `distance` is in `unit` (default meters). On a geographic SRID or Web Mercator (EPSG:3857) it buffers on the WGS 84 ellipsoid; on other projected SRIDs it buffers in the plane of the input CRS unless `geodesic: true`. Only `unit: degrees` buffers a geographic SRID in degrees; see [geoprocessing operations](../../reference/geoprocessing-operations.md). Despite the legacy parameter name, the OGC route accepts either base64-encoded WKB or a GeoJSON geometry object under its explicit SRID contract. Changing only the SRID label is not a transformation: the coordinates must already be in that CRS.

3. Execute it. The request returns `201 Created` with a job status document and a `Location` header pointing at the job:

   In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `POST /ogc/processes/processes/geometry.buffer/execution` with `Prefer: respond-async` and this body:

   ```json
   {
     "inputs": {
       "wkb": "AQEAAAAAAAAAgIQeQQAAAACQBVBB",
       "srid": 32610,
       "distance": 500
     }
   }
   ```

   The `wkb` value above is `POINT(500000 4200000)` in EPSG:32610 (WGS 84 / UTM zone 10N), whose coordinate unit is meters. This requests a planar 500-meter buffer around that projected point; it does not relabel the coordinates of a geographic input. Choose the analysis CRS according to the region and accuracy needed. Omit `response` or set it to `document` for inline qualified output values. Set `"response": "raw"` to retrieve native output bytes from the results route; multiple selected outputs use `multipart/related`. Both response modes work asynchronously. For a process advertising `sync-execute`, omit `Prefer` to run synchronously with the same response negotiation.

4. Poll the job until `status` reaches `successful` (or `failed`/`dismissed`). Take `JOB` from the `Location` header or the `jobID` field:

   Run `GET /ogc/processes/jobs/{jobId}` in the explorer.

5. Fetch the results document for a successful job:

   Run `GET /ogc/processes/jobs/{jobId}/results` in the explorer.

   Catalog processes return inline qualified values in document mode, or native/multipart content when raw mode was requested; `GET /ogc/processes/jobs` lists durable geoprocessing jobs visible to your caller and tenant.

To cancel an accepted or running job, use `DELETE /ogc/processes/jobs/{jobId}` when its backend supports dismissal, then poll its status to confirm the outcome. Dismissal cancels active work; it does not delete completed job records. A job that has already succeeded or failed returns `409 Conflict` when dismissal is requested.

Job status, results, cancellation, and listing use the effective submission tenant and the durable submitting actor. An authenticated administrator may access jobs in that same tenant. Actor identity includes the authentication scheme, issuer and stable subject, or the API-key identifier; display names do not establish ownership. Keyed submissions require a durable identity and are scoped to that actor and tenant, so separate submitters can use the same retry key independently. A refreshed token for the same actor and tenant retains the original job. Trusted deferred submissions retain the captured submitter as owner. Older jobs without tenant metadata or a durable owner need resubmission for owner access. Stored workflow and approval snapshots without durable actor metadata must be republished or resubmitted before keyed execution. Named GP workspaces retain their established owner key and tenant scope independently of job lifecycle ownership, so existing workspace outputs and overwrite behavior remain available.

The same catalog is exposed GeoServices REST-style for GeoServices REST clients: `GET /rest/services/{serviceId}/GPServer` publishes deterministic Python-safe task names (`Honua_` followed by the uppercase UTF-8 hex encoding of the canonical process id), together with unambiguous GeoServices REST-conventional aliases such as `Buffer`. Existing canonical REST paths remain compatible aliases: `/GPServer/geometry.buffer` and `/GPServer/Buffer` address the same process. OGC identifiers and the canonical catalog are unchanged. These aliases are a name-level convenience, not a task-specific wire adapter: task info for `Buffer` publishes the canonical `wkb`, `srid`, and numeric `distance` inputs, not GeoServices REST Buffer's feature-record-set, linear-unit, and dissolve-option contract. Clients must use the published task metadata.

The standard `submitJob` / `jobs/{jobId}` / `jobs/{jobId}/results/{paramName}` / `jobs/{jobId}/cancel` operations drive the same job runtime. Successful jobs advertise their named result parameters, and the per-parameter result route reads the stored result-package value and GeoServices REST data type. A fresh instance with an uninitialized catalog (revision 0) seeds a default `geoprocessing` service so the facade works out of the box — e.g. `GET /rest/services/geoprocessing/GPServer` — and every published service also exposes GPServer (so `{serviceId}` can be any service you have published). Deleting the default service is permanent, and servers with an already-initialized catalog do not re-seed it on restart. To turn initial seeding off, set `Geoprocessing:SeedDefaultService=false` (env `HONUA_GEOPROCESSING_SEED_DEFAULT_SERVICE=false`). Deterministic single-geometry tasks (the `geometry.*` family and `conversion.geometry-format`) also accept the synchronous `execute` route (`POST`/`GET /rest/services/{serviceId}/GPServer/geometry.buffer/execute`), which runs the task inline through that same runtime and returns the GeoServices REST execute envelope (`results`, plus `messages` when any messages are emitted; empty `messages` are omitted) on the same request. A synchronous run that fails or is cancelled returns the GeoServices error envelope (`{"error":{"code":500,...}}`, with the job id, terminal status, and failure message in `details`) instead of an empty `results` list, so GeoServices REST clients see the failure. Async-only tasks reject `execute` with a 400 capability message pointing back at `submitJob`.

Both `execute` and `submitJob` accept the `context` parameter of newer GeoServices REST servers as the JSON form of the environment controls: `context.outSR` behaves like `env:outSR` (a WKID or a `{"wkid":...}` object) and reprojects inline GeoJSON geometry outputs when the in-memory transform path supports the SRID pair (identity, Web Mercator aliases `3857`/`900913`/`102100`/`102113`/`3785`, and `4326 <-> Web Mercator`). For other SRID pairs, synchronous `execute` keeps the original geometry and SRID and emits an `esriJobMessageTypeWarning` in `messages`, while asynchronous result retrieval returns `400` rather than serving an unprojected geometry. Processing-CRS overrides (`env:processSR`, `context.processSR`, and SOAP `cartographicCoordinateSystem`) are rejected before execution or job submission because the engine cannot apply them. REST returns the GeoServices error envelope with `error.code=400` over HTTP 200; SOAP returns an HTTP 400 fault. A null or blank processing reference requests no override. An empty `extent` is accepted; any other `context` property returns a 400 naming it rather than being ignored, and a `context` spatial reference that disagrees with the matching `env:*` value is rejected.

Layer-scoped task parameters published as `GPFeatureRecordSetLayer`, including the
`input` and `clip` parameters of `Clip`, accept a GeoServices REST FeatureSet JSON object in
the form parameter. Supply `features` with `attributes` and GeoServices REST `geometry`
objects, plus the collection's `spatialReference`. Every feature and attribute row
is retained. Z ordinates are supported; measured FeatureSets are rejected explicitly
because the canonical GeoJSON collection format cannot preserve M ordinates.
Single-geometry tasks still require one geometry and do not flatten multiple
features into a single geometry.

GP result `value` follows the GeoServices REST data-type contract.
Inline vector outputs return a FeatureSet object with `fields`, `features`,
`geometryType`, `spatialReference`, and dimensional flags. Table outputs return
records with attributes. Stored feature, raster, and file outputs return an object
such as `{"url":"https://example.test/result"}`. Both synchronous `execute` and
asynchronous result retrieval use these shapes.
Empty results retain the input-derived fields and geometry type. Canonical GeoJSON inputs use
WGS 84 when no explicit working reference is supplied; equivalent GeoServices REST Web Mercator WKIDs are
normalized before comparison. Merge rejects incompatible geometry types before creating a job.
An unavailable artifact remains an explicit fallback label rather than a fictitious download URL.

### SOAP remote toolbox execution

Python geoprocessing clients discover the same catalog through `POST /services/{serviceId}/GPServer`.
The SOAP adapter supports `SubmitJob`, `Execute`, `GetJobStatus`, `GetJobMessages`,
`GetJobResult`, `GetJobToolName`, and `CancelJob` through the same authorized job
handlers as REST. Job ownership, tenant and service/task binding checks apply.
Failed synchronous execution produces a SOAP fault; cancellation succeeds only
when the canonical runtime confirms it. The mixed catalog continues to advertise
asynchronous execution, while SOAP `Execute` accepts sync-eligible tasks.

SOAP execution supports scalar `GPString`, `GPLong`, `GPDouble`, `GPBoolean`, and
`GPDate` values, plus the complex values the catalog advertises:

- `GPFeatureRecordSetLayer` and `GPRecordSet` inputs are GeoServices REST RecordSets. They are
  read into the same GeoServices REST JSON FeatureSet a REST client submits, so the FeatureSet
  rules above apply unchanged. Feature and table outputs are returned as RecordSets
  holding the REST result's fields, attributes, geometry and spatial reference.
- `GPMultiValue` inputs with scalar members become the REST JSON array.
- `GPRasterDataLayer` and `GPDataFile` outputs are returned as GDSData with the
  authenticated REST output URL.

Values that cannot be represented faithfully return faults rather than being
dropped: curve segments, point IDs, vertical coordinate systems, spatial references
without a WKID, truncated RecordSets, unsupported field types, and outputs with no
retrievable URL. Result options accept URL transport, no densification, and boolean
ReturnData/UpdateValues controls; unsupported options return faults. Supported SOAP
spatial-reference environment controls map to the same REST environment validation.
Python geoprocessing clients send six application environment defaults with every submission (Z/M
"Same As Input", random seed 0/ACM599, autoCommit 1000, CONVERT_UNITS cell-size
projection, and NONE nodata). These are GeoServices REST documented defaults and select the
same behaviour as a REST request without `env:` parameters, so they are accepted
for every task. Changed controls remain subject to canonical validation.

### Workspace output retention and limits

For managed jobs using `env:workspace`, PostgreSQL retains workspace output
references across process restart. Workspace labels resolve within the calling
owner's deployment context. A retry of the same job and output slot can recover
its own output; replacing another job's output requires `env:overwriteOutput=true`.
The native GDAL worker currently rejects these workspace controls.

The `Geoprocessing:Workspace` settings bound each owner's active, unexpired
workspaces and their artifact records:

| Setting | Default | Meaning |
| --- | ---: | --- |
| `MaxWorkspaceCount` | 100 | Active workspaces; logically expired rows stop counting before cleanup runs. |
| `MaxArtifactCount` | 1,000 | Artifact records across active, unexpired workspaces, including promoted records. |
| `MaxStorageBytes` | 10 GiB | Recorded artifact bytes across those workspaces. Managed workspace publication counts the UTF-8 reference, including inline data. |

Artifact writes serialize per owner and check projected usage before publication.
An overwrite subtracts the replaced record when checking the limit. A quota
rejection leaves the previous output intact and fails the job without automatic
retry. Raising these limits does not change the separate executor output limit.

The provider owns reference records. It neither measures nor deletes external
files, layers, or cloud objects by following a reference, so recorded bytes are
not a physical storage quota for those assets. Durable job acceptance and the
PostgreSQL write use separate stores; a failed database commit requires retry
recovery and is not a distributed transaction.

### Bounded layer execution

Layer-sourced buffer, dissolve, simplify, project, spatial-join and enrichment jobs
apply the configured input limits while reading. Both join layers are bounded.
`Limits:Analytics:MaxInputFeatures`, `Limits:Analytics:MaxInputBytes`,
`Limits:Geometry:MaxGeometrySize` and `Limits:Geometry:MaxVerticesPerGeometry`
remain authoritative. Non-ASCII text is charged in UTF-8 bytes, and nested
attribute values count toward the input budget.

The shared `Geoprocessing:Executors` configuration also limits computation:

| Setting | Default | Enforced behavior |
| --- | ---: | --- |
| `MaxLayerVertices` | 500,000 | Cumulative vertices per input layer and buffered intermediate set; stops the read/buffer loop on overflow. |
| `MaxTopologyWork` | 100,000,000 | Before managed topology, estimates work as `n x ceil(log2 n)` for the vertices involved: each buffer input, the total for dissolve/simplify and buffered unions, or both layers together for joins/enrichment. Cascaded union, simplification and indexed joins sort or index their vertices, so this matches their cost; the default admits a few million vertices. Overlap that defeats the spatial index is bounded by `MaxLayerVertices`, which caps the input of any single topology call; `MaxLayerExecutionSeconds` is checked between topology calls, not inside one. |
| `MaxLayerExecutionSeconds` | 300 | Cancels layer reading, computation between topology calls, and serialization; a smaller job deadline still applies. |
| `MaxArtifactBytes` | 52,428,800 | Stops UTF-8 serialization as the byte ceiling is reached, including attribute expansion; publishes no partial artifact. |

An individual managed topology call cannot be interrupted. Its admitted work is
bounded before entry; cancellation is observed as soon as it returns. These
settings do not promise a hard wall-clock interrupt inside NetTopologySuite.
Qualify the selected topology and limits under the worker's actual CPU and memory
constraints before raising them. A failed resource budget returns its setting
name and guidance to narrow the selection or simplify the input before resubmission.
The job is failed, never silently truncated or reported as a partial success.

Input, resource-limit and `MaxLayerExecutionSeconds` failures are terminal on the
first attempt. The job's retry policy does not re-run them, because a retry repeats
the same admission or spends another full deadline on the same input. Transient
source-read failures keep the normal retry policy. Dismissing a running layer job
cancels it at the next check between managed calls.

## Verify

Run `GET /ogc/processes/jobs/{jobId}` again in the explorer.

Expected (trimmed):

```json
{ "processID": "geometry.buffer", "jobID": "0123456789abcdef",
  "status": "successful", "progress": 100 }
```

## Troubleshoot

- **401 on execution** — discovery is anonymous but `POST .../execution` is not; send your `X-API-Key` (or bearer token).
- **403** — the identity authenticates but lacks `Process.Execute` or the additional `Process.ExecuteMutatingProcess` / `Process.ExecuteCustomCode` grant required by the selected execution tier.
- **404 for a process id you saw in the full catalog** — the OGC route projects catalog processes classified as executable jobs. Protocol-only, workflow-only, and unavailable entries are described in the [reference](../../reference/geoprocessing-operations.md).
- **400 `Invalid response mode`**: the canonical `honua-geoprocessing` plan process requires document mode because it has no declared value outputs. Catalog processes support raw results with synchronous or asynchronous execution.
- **413 when fetching results**: the selected results exceed the configured `Geoprocessing:Executors:MaxArtifactBytes` response limit.
- **Job stuck in `accepted`** — check PostgreSQL connectivity for the durable job store and whether job workers are running; see [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Run geoprocessing locally and prototype your own GP process](gp-local-dev-quickstart.md)
- [Author a geoprocessing process](gp-devkit-authoring.md) — write your own process with the GP Devkit
- [Automate workflows](automate-workflows.md)
- [Geoprocessing operations reference](../../reference/geoprocessing-operations.md)
- [Connect AI agents over MCP](../connect/ai-agents-mcp.md)
