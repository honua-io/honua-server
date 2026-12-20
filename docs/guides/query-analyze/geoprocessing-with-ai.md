---
type: guide
title: "Geoprocessing with AI"
description: "Let an MCP agent discover GP functions, validate a plan, execute it, and inspect the actual job results on a local or deployed Honua server."
---
# Geoprocessing with AI

An AI client uses Honua's MCP tools to discover processes and submit plans to the
same GP runtime used by OGC API Processes and GPServer. The client model chooses
the steps; Honua validates inputs, checks access, runs the job, and records results.

Start the [local GP stack](gp-local-dev-quickstart.md), then connect an MCP client
to `http://localhost:8080/mcp` using the [connection guide](../connect/ai-agents-mcp.md).
The sample below uses inline geometry, so it needs no published input layer.

For an agent working directly in a developer checkout, the
[devkit](gp-devkit-authoring.md) provides `list --json`, `describe --json`, and
`doctor --managed-only --json`. Catalog registration does not prove dependencies
are installed. A doctor result verifies only its reported checks; a successful
`run` and inspected output are execution evidence.

Custom Python/.NET tools can use the [Python](https://github.com/honua-io/honua-samples/tree/ce53ae15e2ba2a425bd6e56b093060c4c7ea5e15/templates/gp-python/README.md) and [.NET](https://github.com/honua-io/honua-samples/tree/ce53ae15e2ba2a425bd6e56b093060c4c7ea5e15/templates/gp-dotnet/README.md) templates.
Their receipts and progress events remain local and unsanitized. These local tools
do not add MCP capabilities or authorize a remote deployment. Discover the live
MCP surface before proposing remote inspection, retries, or deployment actions.

## Access and execution prerequisites

- Authenticate tool calls and resource reads with an agent key that carries the
  `agent` grant and only the grants the task needs, not the bootstrap admin password.
  See [agent changes need one human approval](../connect/ai-agents-mcp.md#agent-changes-need-one-human-approval).
- Process execution needs `Process.Execute`. Mutating processes and custom code
  require their additional grants. Approval requirements depend on the operation
  and configured policy; the bounded buffer below is non-destructive.
- MCP execution requires `ai.spec-apply` and the applicable agent-operation
  entitlements. With license enforcement enabled, this is a Pro-or-higher path;
  Community can validate plans. The local stack supplies its Development grant.
- Async jobs need the system database. Native processes also need a matching heavy worker.

## 1. Discover the live tool and process surface

Have the client call `tools/list` and read `honua://catalog/processes` with
`resources/read`. Select a process whose `executionKind` is `Job` and whose
`supportedExecutionModes` includes `Async`. Inspect its parameter names, types,
allowed values, and output kinds before constructing inputs.

Large catalog reads can span several text chunks. Follow `nextCursor` as
`params.cursor`, concatenate the text of the items marked
`"dataTrust": "untrusted_external_data"` in `_meta` (the notices around them
carry the same URI), and parse the complete document only after the last chunk.

The shipped execution tools are `honua_validate_plan`, `honua_dry_run_plan`,
`honua_execute_plan`, `honua_list_jobs`, and `honua_cancel_job`. Use the live
schemas to determine their arguments. The direct analysis verb `buffer_features`
is not shipped; configuring an analysis profile does not implement it.

The default tool view is deliberately small and can omit cancellation. Discover
views with `honua_list_capabilities`, then request `tools/list` with
`params.view: "analyze"` when that view is advertised. Check that cancellation
is available before starting a job that may need it.

If using `honua_plan_analysis`, inspect its `engine` field. `engine: "fixture"`
means a demonstration template, not a plan compiled from the user's request.
In that case the client model must construct a plan from the catalog and validate
it. A successful planning call is not evidence that GP has executed.

## 2. Validate a concrete plan

Pass the following **tool arguments** to `honua_validate_plan`. The maintained plan is in
honua-samples as [buffer-plan.json](https://github.com/honua-io/honua-samples/tree/ce53ae15e2ba2a425bd6e56b093060c4c7ea5e15/samples/gp-local-dev/buffer-plan.json).

```json
{
  "plan": {
    "planId": "gp-local-buffer-500m",
    "steps": [
      {
        "stepId": "buffer-point",
        "kind": "Geoprocess",
        "processId": "geometry.buffer",
        "inputs": {
          "wkb": "AQEAAAAAAAAAAAAAAAAAAAAAAAAA",
          "srid": "32610",
          "distance": "500",
          "geodesic": "false"
        },
        "dependsOn": []
      }
    ],
    "outputs": ["FeatureLayer"]
  }
}
```

This buffers `POINT(0 0)` by 500 metres. MCP's plan input map contains
string-encoded values, including base64 WKB. The OGC geometry input also accepts
a GeoJSON geometry object; do not transfer that object unchanged into the MCP
string-valued map.

Require `isExecutable: true`. Inspect validation errors and use
`honua_dry_run_plan` to inspect the plan before submitting it. Dry-run success
does not replace checking the executed result.

## 3. Execute and follow the job

Pass the same `plan` to `honua_execute_plan`. For retry-safe submission, supply
an `idempotencyKey` unique to this logical request and retain it across retries.

An agent's call does not start the job. It returns `status: "AwaitingApproval"`
with a `proposalId`, and one person approves the plan in Console **Approvals**. Read
`honua://proposals/{proposalId}` until its status is `Succeeded`; its
`executionOperationId` is the `jobId`. `Rejected`, `Expired` or `Failed` means the
plan did not run. Poll `honua_list_jobs` for that
`jobId`, following `nextCursor` when present, until status is `Succeeded`, `Failed`,
or `Cancelled`. Call `honua_get_job_results` with the same `jobId` for the terminal
result package. The returned status/result resources remain available to clients
using `resources/read`. Use a
bounded wait; on timeout inspect the job or propose its cancellation with
`honua_cancel_job` (a person approves that too) rather than submitting duplicates. Progress notifications can
supplement polling when supported by the client session.

On success, inspect the `artifacts` from `honua_get_job_results` (or the result resource)
and retain their actual identifiers and references. An inline GeoJSON artifact comes
back as a `featureSummary`: `featureCount`, a preview of up to 100 field names, `matchedFeatureCount` for a
spatial join (features with `JOIN_COUNT > 0`) and a page of attribute rows (`rowOffset`,
`rowLimit` up to 50, `nextRowOffset`). The preview reports oversized attribute rows
in `omittedRowOffsets` and sets `fieldsTruncated` when the field limit or preview
budget omits a field name. It sets `geometryTypesTruncated` when the preview budget
omits a geometry type. Artifacts that exceed the preview inspection budget remain
available in the results resource. The tool leaves out a data URI longer than 2,048
characters unless you pass `includeUri: true`; the result resource always carries it.
Check the geometry: this
example should have bounds `[-500, -500, 500, 500]` in EPSG:32610 and area within
1% of `π × 500²` square metres. A job ID or a successful tool call alone does not
prove the requested analysis completed correctly.

A useful agent instruction is:

> Discover the available GP tools and process schema. Validate and execute the
> checked-in 500-metre buffer plan. Wait for a terminal job state, inspect the
> result geometry, and report the job ID, artifact reference, CRS, bounds, and
> whether the result matches the requested distance. Report failures explicitly.

## 4. Consume results or continue into a map

| Client surface | Result shape |
| --- | --- |
| MCP job results resource | Canonical result package with `artifacts` |
| Python GP `results(...)` | OGC output document, such as `outputFeatureLayer.value` |
| JavaScript `run.results()` | Result wrapper with the OGC document under `outputs` |

OGC qualified outputs carry `value` and `mediaType`, or a referenced `href`.
They do not acquire MCP artifact `artifactId` or `kind` fields merely because an agent
requested them. Follow the returned reference using the authenticated product
surface, and preserve the job and artifact provenance.

MCP artifacts identify themselves with `artifactId` and carry their reference in
`uri`. An inline `data:` URI contains the artifact itself; decode it according to
its media type and encoding before inspecting the geometry.

This sample's coordinates are metric. Before importing into a map that expects
WGS 84 GeoJSON, reproject to EPSG:4326; do not relabel the CRS. To publish a
completed built-in result as a layer, call `honua_publish_result` with the `jobId`
as `sourceId`. An agent's call returns a `proposalId`; after one person approves it,
the server loads the result it stored into a new table in the producer's CRS and
publishes it. Read `honua://proposals/{proposalId}` until `Succeeded`; its
`resourceIds` carry `serviceId` and `serviceLayerIndex` for `honua_query_features`.
The layer requires sign-in, and a result computed from a layer that not every
signed-in user may read is refused. To import the result without publishing it, use
`honua_ingest_job_artifact` (`kind` `server-job-artifact`, the job and artifact
identities, and `targetSrid`); that is a proposal too. Do not paste the GeoJSON into
the prompt, invent a browser or local-run source, or pass a server path.
`honua_ingest_dataset` is the separate inline CSV/GeoJSON path, capped at 4 MB. See [ADR-0081](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md)
for the map application path.

For a Python-only agent, the [SDK quickstart](gp-local-dev-quickstart.md#2-submit-and-verify-a-buffer)
is an alternative to MCP. Native functions use the same discovery and job
lifecycle after a native worker is available. AWS Batch and Kubernetes are
execution targets selected by deployment configuration, not different agent tools.

## Analysis profile status (post-ADR-0081)

The six `geospatial-mcp` `analysis`-profile direct verbs (`honua_buffer_features`,
`honua_overlay_features`, `honua_summarize_statistics`, `honua_reproject_features`,
`honua_join_features`, `honua_export_dataset`) are **not implemented or advertised**
on `/mcp` or in `docs/gis/data/mcp-tool-roster.v1.json`. Setting `Mcp:Profiles` to
include `analysis` does not register them.

- **Consumers:** The formerly planned Studio binding is retired under
  [ADR-0081](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md).
  The remaining consumer of any future `analysis`-profile verbs is an external
  MCP client on `/mcp`, while application-building agents use compile-gated SDK skills.
- **Live MCP surface today:** Use the shipped `base` workflow tools
  (`honua_plan_analysis`, `honua_validate_plan`, `honua_dry_run_plan`,
  `honua_execute_plan`, `honua_list_jobs`, `honua_cancel_job`,
  `honua_get_job_results`, `honua_publish_result`).

Mapping from the deferred `geospatial-mcp` `analysis`-profile verbs to verified
`BuiltInProcessCatalog` entries on `trunk`:

| Deferred MCP verb | Current status | Verified `BuiltInProcessCatalog` process IDs | Notes |
| --- | --- | --- | --- |
| `buffer_features` | Not shipped | `geometry.buffer`, `analytics.buffer-aggregate`, `analytics.buffer-aggregate-managed` | Available today via plan tools. |
| `overlay_features` | Not shipped | `geometry.intersect`, `geometry.union`, `geometry.difference`, `geometry.clip` | Available today via plan tools. |
| `summarize_statistics` | Not shipped | `statistics.summarize`, `statistics.frequency`, `statistics.calculate` | `analytics.summarize-within` is not a registered catalog ID on `trunk`. |
| `reproject_features` | Not shipped | `conversion.feature-project`, `geometry.project` | Available today via plan tools. |
| `join_features` | Not shipped | `analytics.spatial-join`, `analytics.spatial-join-managed` | Available today via plan tools. |
| `export_dataset` | Not shipped | — | No `export.*` process ID exists in `BuiltInProcessCatalog`; format conversion uses `conversion.geometry-format` and `conversion.raster-format`. |

## Troubleshoot

| Symptom | Action |
| --- | --- |
| Authentication or authorization error | Check identity, process grants, and MCP execution entitlements. |
| `expected base64-encoded WKB` | Use the catalog's base-plan string encoding; GeoJSON objects belong on the OGC geometry input. |
| `engine: "fixture"` | Build a real plan from the catalog; do not treat the template as an intent-specific result. |
| Async substrate unavailable | Check the system database and the matching worker. |
| Job `Failed` or `Cancelled` | Inspect the recorded error; do not present its artifacts as a successful analysis. |
| Missing `buffer_features` | Use the shipped plan tools. |
