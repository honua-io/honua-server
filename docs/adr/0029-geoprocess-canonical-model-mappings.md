---
type: reference
title: "ADR-0029: Geoprocess Canonical Model Mappings"
description: "Maps transport-neutral canonical geoprocessing types and lifecycle states onto GPServer and OGC API Processes adapters."
---
# ADR-0029: Geoprocess Canonical Model Mappings

## Status

Accepted

Amended in 2026-08 by honua-server#3268 to permit the bounded OGC raw-response
subset described below. Document mode remains the default and the canonical
multi-step plan surface remains asynchronous.

> **Amendment (2026-12-21):** Verified against `origin/trunk` (`src/Honua.Protocols/GeoServices/GPServer/`, `src/Honua.Protocols/OgcApi/Processes/`, `src/Honua.Geoprocessing/Core/Features/Geoprocessing/BuiltInProcessCatalog.cs`). Updates vs the original text below:
> - ADR-0026 was superseded by [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md); `map/app outputs` references are retired.
> - ADR-0073 (`dedicated-photogrammetry-worker`) is obsolete and is not restored.
> - ECS Fargate is the sole certified deployment target (the AWS Batch placement note below describes backend configuration, not a certified standalone deployment).
> - `BuiltInProcessCatalog.cs` now defines 98 `ProcessDefinition` entries (vs the historical 34-process snapshot below).

For raster processes, ADR-0071 (`0071-raster-execution-boundary.md`) is the
controlling engine and placement decision. As of ADR-0071's 2026-08-11
single-engine amendment (honua-server#3085, #3167), ordinary non-ML
`raster.*` and `surface.*` GP executes on the isolated GDAL worker. Managed
imagery inference retains the specialized-runtime exception defined by
ADR-0057 (`0057-geoprocessing-capability-boundaries.md`). (The former ADR-0073
photogrammetry-worker exception is obsolete and not restored.) The PostGIS
primitives introduced by this ADR are retired from GP routing and remain
non-routable analysis implementation details, not serving/storage registration
capabilities or an alternative GP execution path. Local vs. AWS Batch placement
for ordinary raster analysis is static operator configuration, not a per-job
database-budget decision.

## Context

Honua needs to support both GeoServices GPServer and OGC API Processes as
compatibility adapters projected from a single canonical process model (originally
framed in ADR-0026, superseded by [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md)).

The existing canonical model — `AnalysisPlan`, `ExecutionJobRecord`,
`AnalysisResultPackage`, `Workspace`, `Artifact`, and supporting types — was
designed as a transport-neutral internal model. However, no formal decision
record establishes:

1. Which canonical nouns map to which protocol concepts
2. Which lifecycle states the canonical model exposes vs. hides from adapters
3. Which external behaviors Honua deliberately excludes
4. What invariants downstream adapter tickets must preserve

Without this decision record, adapter authors risk inventing ad-hoc internal
semantics or pulling protocol-specific concepts into the canonical layer.

The comparative analysis backing this ADR is in
[Geoprocess Framework Analysis](../guides/query-analyze/run-geoprocessing.md).

## Decision

### Canonical Nouns Are Transport-Neutral

The following canonical nouns are the internal domain model. Protocol adapters
map to and from these nouns. Adapters must not introduce new domain types into
`Honua.Core`.

| Canonical Noun | Domain Type | Adapter Responsibility |
| --- | --- | --- |
| Process definition | `ProcessDefinition` registered in `IProcessCatalog` (seeded built-in catalog from honua-server#735) | Adapters project into protocol-specific discovery responses (GPServer task list, OGC process list) |
| Analysis plan | `AnalysisPlan` | Adapters construct plans from protocol-specific execution requests |
| Plan step | `AnalysisPlanStep` | Adapters translate protocol-specific parameters into opaque step inputs |
| Execution job | `ExecutionJobRecord` | Adapters project job status into protocol-specific status values |
| Workspace | `Workspace` | Not directly exposed through compatibility adapters |
| Artifact | `Artifact` / `ArtifactRef` | Adapters project artifacts as protocol-specific result types |
| Result package | `AnalysisResultPackage` | Adapters reshape the package into protocol-specific result responses |
| Provenance | `ProvenanceRecord` | Not exposed through compatibility adapters (Honua-specific) |
| Progress | `GeoprocessingProgress` | Adapters project progress into protocol-specific status messages |

### Lifecycle State Mapping Is Defined

The canonical model has two lifecycle enums. Adapters map from these; they do
not extend them.

**`ExecutionJobStatus`** (job-level, exposed to all adapters):

| Canonical | GPServer | OGC API Processes |
| --- | --- | --- |
| `Queued` | `esriJobSubmitted` | `accepted` |
| `Provisioning` | `esriJobWaiting` | `accepted` |
| `Running` | `esriJobExecuting` | `running` |
| `Succeeded` | `esriJobSucceeded` | `successful` |
| `Failed` | `esriJobFailed` | `failed` |
| `Cancelled` | `esriJobCancelled` | `dismissed` |

**`GeoprocessingWorkflowStatus`** (workflow-level, internal today):

The extended states (`Draft`, `AwaitingClarification`, `Validated`,
`AwaitingApproval`, `AwaitingExecution`) are Honua-specific. They are internal
to the operator workflow and tracked through progress/admin surfaces (e.g.,
`IUniversalProgressStore`, admin operations endpoints). They are not currently
exposed through the gRPC `ProcessService` or MCP — future exposure through a
dedicated progress/status RPC or operator MCP workflow surface is follow-on
contract work. These states predate the execution phase and have no equivalent
in GPServer or OGC API Processes.

### Result Access Patterns Differ By Protocol

The canonical `AnalysisResultPackage` is the single source of truth for results.
Adapters reshape it:

- **GPServer**: decompose `Artifacts` into per-parameter result endpoints
  (`/results/{paramName}`), matching the GPServer per-output model. The route key
  must be a stable output identifier, not `ArtifactRef.Label` (which is
  human-readable). Adapters should bind artifacts to process definition
  output parameter names via `ArtifactRef.Metadata` or a follow-on field
- **OGC API Processes**: catalog outputs advertise value transmission.
  Document mode returns selected artifacts as inline qualified values from
  `/jobs/{jobId}/results`. Raw mode returns one selected output in its native
  media type or multiple outputs as `multipart/related`, for synchronous and
  asynchronous execution alike. The adapter persists response negotiation
  with the durable job and materializes canonical data, staged binary and
  feature-stream artifacts through shared readers with bounded response sizes.
  The canonical `honua-geoprocessing` plan process has no declared value outputs;
  it requires document mode and retains its artifact document. Failed jobs
  return `500`, dismissed jobs return `410`, and oversized value results return
  `413`.

### Parameter Translation Is An Adapter Concern

The canonical model uses `AnalysisPlanStep.Inputs` as opaque
`IReadOnlyDictionary<string, string>`. Protocol adapters own the translation
between:

- GeoServices GP types (`GPString`, `GPFeatureRecordSetLayer`, etc.) and step inputs
- JSON Schema inputs/outputs and step inputs

The canonical model does not store, validate, or depend on protocol-specific
parameter types.

### Excluded Behaviors Are Deliberate

The following behaviors from external frameworks are deliberately not adopted
into the canonical model:

1. **GPServer job deletion states** (`esriJobDeleting`, `esriJobDeleted`): Honua
   uses workspace lifecycle and retention policies for resource cleanup. Job
   records are durable audit artifacts.

2. **Per-task fixed execution type**: Honua determines execution mode
   per-request. The GPServer adapter synthesizes the GPServer convention.

3. **WPS XML encoding**: not supported. OGC API Processes (JSON) is the target
   OGC surface.

4. **Third-party PPIO and process groups**: engine-internal concerns with no
   relevance to Honua's architecture.

5. **OGC response mode negotiation** (`document` vs `raw`): this remains an
   adapter concern rather than a canonical model type. Document mode is the
   default; catalog processes support raw native or multipart value results
   for synchronous and asynchronous execution. Reference-only `204` responses
   with `Link` headers remain outside the catalog value-transmission contract.

6. **OGC output transmission negotiation** (`value` vs `reference`): deferred.
   When successful results are populated, V1 returns them by value.

7. **OGC callback notification**: deferred. V1 uses polling.

8. **OGC Processes Part 2** (Deploy, Replace, Undeploy): out of scope for v1.

### Downstream Ticket Constraints

**honua-server#721** (canonical contract): must preserve these nouns and lifecycle
states. Must not introduce protocol-specific concepts. Must implement
`ProcessService.ExecutePlan` and ensure `AnalysisResultPackage` is populated by
the execution engine.

**honua-server#723** (GPServer adapter): protocol adapter only. Must translate
between GeoServices GPServer REST conventions and the canonical model. Must not add
domain types to `Honua.Core`.

**honua-server#529** (OGC API Processes adapter): protocol adapter only. Must
translate between OGC API Processes Part 1 Core conventions and the canonical
model. Must not add domain types to `Honua.Core`.

## Consequences

### Positive

- Adapter authors have a clear mapping reference and do not need to make
  canonical model decisions.
- The canonical model remains transport-neutral and does not accumulate
  protocol-specific types.
- Both GPServer and OGC API Processes can be projected from the same internal
  semantics without conflict.
- Honua-specific capabilities (multi-step plans, provenance, map/app outputs,
  approval gates) are preserved without leaking into compatibility adapters.

### Negative

- Adapters must maintain non-trivial translation logic, especially for parameter
  types and result access patterns.
- The opaque `IReadOnlyDictionary<string, string>` parameter model may need
  richer typing as the process catalog grows. This is acceptable for v1 but may
  require a follow-up ADR.

### Follow-On Work

- honua-server#721: implement the canonical process contract per these constraints
- honua-server#723: implement the GPServer adapter per the mapping tables
- honua-server#529: OGC API Processes adapter — **implemented** (see [coverage](../reference/protocols/ogc-apis.md))
- geospatial-grpc#6: align the public gRPC contract with the canonical
  `process_service.proto`
- Formalize `ProcessDefinition` as a first-class domain type — **implemented** in
  honua-server#735 and extended in honua-server#736 and honua-server#737.
  `ProcessDefinition`, `ProcessParameterSpec`, and `ProcessParameterValueType`
  live in `Honua.Core.Features.Geoprocessing.Domain`, and `IProcessCatalog` now
  seeds 34 built-in processes across seven categories (10 `geometry.*`,
  4 `analytics.*`, 6 `surface.*`, 5 `raster.*`, 4 `conversion.*`,
  2 `generalization.*`, 3 `data-management.*`) that plan validation checks
  `AnalysisPlanStep.ProcessId` against. (Point-in-time snapshot as of
  #735-#737; the catalog has grown substantially since — treat
  `tests/dotnet/Honua.Server.Tests/Features/Geoprocessing/ProcessCatalogTests.cs`
  and [the geoprocessing operations reference](../reference/geoprocessing-operations.md)
  as the current authoritative count and per-family breakdown, not this ADR.)
  This ticket added the PostGIS-backed analysis primitives
  `ISurfaceAnalysisService` and
  `IRasterStore.ComputeZonalStatisticsAsync`. ADR-0071's later single-engine
  amendment retires them from GP routing: their slope, aspect, hillshade,
  zonal-statistics, and derived-raster behavior is analysis, not bounded
  serving. They must remain non-routable unless a future ADR explicitly
  supersedes the single-engine decision. Every `raster.*`/`surface.*` GP
  invocation instead runs on the isolated native GDAL worker, locally or
  through a batch backend selected by static operator configuration. The
  handler/executor wiring that
  dispatches catalog entries to the GDAL worker remains follow-on work and is
  not part of this ticket, so the catalog addition still does not introduce a
  new execution surface. Destructive
  `data-management.*` ids (`delete-features`, `calculate-field`) are classified
  server-side by `ProcessDestructiveClassifier` so submission and execution
  route the plan through `OperatorApprovalGate` with `IsDestructive = true`
  without adding a destruction flag to the canonical `ProcessDefinition`.
  Per-process projection into the GPServer and OGC API Processes adapter
  surfaces remains follow-on work
- Consider richer parameter typing when the opaque dictionary proves insufficient
