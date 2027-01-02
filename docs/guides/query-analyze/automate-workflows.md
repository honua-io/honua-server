---
type: guide
title: "Automate workflows"
description: "Chain geoprocessing steps into a declarative DAG, publish it on a cron schedule, and watch runs — the orchestration engine handles step wiring, retries, and crash recovery."
resource: "honua://capability/jobs.durable-runtime"
---
# Automate workflows

Chain geoprocessing steps into a declarative DAG, publish it on a cron schedule, and watch runs — the orchestration engine handles step wiring, retries, and crash recovery.

**Prerequisites:** a running server ([quickstart](../../get-started/quickstart.md)) with a system database configured — the orchestration stores and scheduler only register when `ConnectionStrings__DefaultConnection` is set — and an admin API key ([authentication](../secure/authentication.md)).

A workflow package is a graph of nodes (each node is a catalog process, node type `process:{processId}`) connected by data edges that pipe one step's output artifact into the next step's input. Packages are drafted, versioned immutably, validated, dry-run, and then published to a schedule. Also available in Honua Console — UI guide coming soon.

## Steps

1. Browse the node registry to see what you can chain — every entry mirrors a geoprocessing catalog process:

   Open Honua Console's Workflow Builder and inspect the node palette. It reads `/api/v1/console/workflow-node-registry`; Console routes are not exposed by the OpenAPI explorer.

2. Create a package with a two-step graph: buffer a geometry, then simplify the buffered result. The data edge's `targetPort` names the downstream input (`wkb`) that the upstream artifact fills; node `parameters` are strings:

   Run `POST /api/v1/console/workflow-packages` with this body:

   ```json
   {
     "name": "buffer-then-simplify",
     "graph": {
       "schemaVersion": "workflow-package.v1",
       "nodes": [
         {
           "nodeId": "buffer",
           "nodeTypeId": "process:geometry.buffer",
           "parameters": {
             "wkb": "AQEAAAAAAAAAgIQeQQAAAACQBVBB",
             "srid": "32610",
             "distance": "500"
           }
         },
         {
           "nodeId": "simplify",
           "nodeTypeId": "process:geometry.simplify",
           "parameters": { "srid": "32610", "tolerance": "10" }
         }
       ],
       "edges": [
         {
           "sourceNodeId": "buffer",
           "targetNodeId": "simplify",
           "kind": "Data",
           "targetPort": "wkb"
         }
       ]
     }
   }
   ```

   The input is `POINT(500000 4200000)` already expressed in EPSG:32610 (WGS 84 / UTM zone 10N). Buffer distance 500 and simplification tolerance 10 therefore use projected meters. Both steps retain the same CRS. For geographic input, transform the coordinates into an appropriate analysis CRS first for the `geometry.simplify` step (whose tolerance is in CRS units); changing only the SRID does not transform them. On a geographic SRID or Web Mercator (EPSG:3857), `geometry.buffer` buffers on the WGS 84 ellipsoid directly; on other projected SRIDs it buffers in the plane of the input CRS unless `geodesic: true` is set (which transforms to WGS 84 for the buffer and returns the result in the input CRS).

   Note the package id (`PKG` below) from the response.

3. Snapshot the draft as an immutable version, then validate and dry-run it before publishing:

   Run `POST /api/v1/console/workflow-packages/{packageId}/versions`, followed by the `/versions/1/validate` and `/versions/1/dry-run` operations.

4. Publish version 1 to a schedule. Data-wired graphs must publish to the `Schedule` target so the orchestration engine can chain step outputs; the cron expression is 5-field, with an optional IANA time zone (default UTC):

   Run `POST /api/v1/console/workflow-packages/{packageId}/versions/1/publish` with this body:

   ```json
   {
     "target": "Schedule",
     "schedule": {
       "cronExpression": "0 6 * * *",
       "timeZone": "UTC"
     }
   }
   ```

   The scheduler evaluates cron triggers every 30 seconds and claims each fire-time so exactly one replica creates a run per occurrence. If that replica is killed while it starts the run, another one starts it within about five minutes. Failed steps retry per the engine's per-step retry policy with exponential backoff, and runs survive a control-plane restart.

   Honua captures the publishing author's security context, then re-resolves current roles before
   every cron or event firing when the configured identity source manages that author (including
   SCIM/admin-managed users). Deactivating the author or removing a required role refuses the
   firing. If the configured identity provider cannot answer membership queries, the durable role
   snapshot remains authoritative and Honua logs a warning; republish the workflow after any role
   revocation in that mode so later firings use the updated identity.

5. Trigger a run on demand and watch it. The run id doubles as an operation id on the admin progress API:

   Run `POST /api/v1/console/workflow-publications/{publicationId}/runs` with `{}`, or with an `idempotencyKey` so that a retry returns the first run, while it is kept, instead of starting another. Then use the returned `workflowRunId` in `GET /api/v1/admin/operations/{runId}`.

   `GET /api/v1/console/workflow-publications` lists publications; `GET /api/v1/admin/operations/active` lists in-flight runs; `POST /api/v1/admin/operations/{runId}/cancel` cancels a run (cascading to its child jobs).

## Verify

Run `GET /api/v1/admin/operations/{runId}` again in the explorer.

Expected (trimmed): a bare PascalCase `WorkflowProgress` object whose run ends in `RunStatus: 2` (`Succeeded`), `Status: 2` (`Completed`), and `StepsCompleted` equal to `TotalSteps`.

```json
{
  "OperationId": "wf-…",
  "WorkflowId": "…",
  "RunStatus": 2,
  "StepsCompleted": 2,
  "TotalSteps": 2,
  "PercentComplete": 100,
  "CurrentPhase": "Succeeded",
  "Status": 2
}
```

## Troubleshoot

- **503 on orchestration operations** — no system database: the orchestration engine and scheduler are not hosted without one. Configure `ConnectionStrings__DefaultConnection` and restart.
- **400 on publish: `cannot resolve cross-node data bindings`** — graphs with data edges must use `"target": "Schedule"`, not `Job` or `ProcessEndpoint`.
- **Validation errors name `steps[simplify].inputs.wkb`** — a required input is neither a literal parameter nor fed by a data edge; add the edge `targetPort` or the parameter.
- **Schedule never fires** — publishing a schedule rejects invalid cron expressions (`INVALID_SCHEDULE_CRON`) or unknown time zones (`INVALID_SCHEDULE_TIMEZONE`) with HTTP 400; previously stored invalid definitions are skipped and logged at warning (event 8116). Cron is 5-field (`min hour dom mon dow`).
- **Run stuck with warnings about job observation** — transient database reads are retried each reconcile tick; persistent warnings point at database health. See [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Run geoprocessing](run-geoprocessing.md)
- [Monitor Honua Server](../deploy/monitoring.md)
- [Geoprocessing operations reference](../../reference/geoprocessing-operations.md)
