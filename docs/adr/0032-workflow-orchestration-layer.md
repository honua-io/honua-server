---
type: reference
title: "ADR-0032: Workflow Orchestration Layer"
description: "Defines the declarative DAG workflow orchestration layer over canonical process and job substrate contracts."
---
# ADR-0032: Workflow Orchestration Layer

## Status

Accepted. The cache-service persistence statements below are superseded by
ADR-0082: workflow definitions, runs
and operations are stored in PostgreSQL. The workflow model and canonical
process/job boundary remain in force.

> **Amendment (2026-12-21):** Verified against `origin/trunk`. Live orchestration code resides
> under `src/Honua.Server/Features/Orchestration/` (`OrchestrationServiceCollectionExtensions`,
> `WorkflowOrchestrationBackgroundService`, `WorkflowSchedulerBackgroundService`,
> `WorkflowEventTriggerBackgroundService`, `PostgresWorkflowDefinitionStore`,
> `PostgresWorkflowRunStore`) and `src/Honua.Server/Features/WorkflowPackages/`. Redis and
> `IConnectionMultiplexer` have been completely removed; PostgreSQL is the sole durable store.
> References to deleted ADR-0021 and ADR-0026 below are historical (ADR-0026 is superseded by
> live [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md)); job substrate references
> align with ADR-0093 (renumbered from deleted `0081-postgres-job-substrate.md`).

## Context

ADR-0029 established the canonical process model (`AnalysisPlan`,
`ExecutionJobRecord`, `AnalysisResultPackage`). ADR-0031 established the
durable job orchestration substrate (queue, claim/heartbeat, retry,
reconciliation) that drives individual plan executions. What remained was a
first-class representation of higher-order workflows: multi-step analysis
chains, scheduled workflows, and DAG-style runs whose state must be durable
and resumable across restarts.

Ticket #724 required a solution that:

1. Reuses canonical process, job, and result semantics rather than inventing a
   second execution language alongside ADR-0029.
2. Keeps orchestration state durable, resumable, and explicit about step
   dependencies, retries, and failure handling.
3. Exercises the same runtime substrate used for single-step process
   execution (ADR-0031) so testing does not require a parallel execution
   path.
4. Exposes structured metadata that downstream rate/cost controls (#732),
   deployment lifecycle (#739), and cloud executor adapters (#727) can consume
   without reopening the orchestration contract.

Encoding multi-step analysis as ad hoc job glue would have re-created
per-caller retry semantics, duplicated dependency tracking, and hidden the
cross-step artifact flow from observability.

## Decision

Honua defines a declarative workflow orchestration layer as a new vertical
slice under `Honua.Core/Core/Features/Orchestration` (domain + abstractions) and
`Honua.Server/Features/Orchestration` (stores, engine, background services).

### Domain Types

Workflow state is fully described by transport-neutral records in
`Honua.Core.Features.Orchestration.Domain`:

| Type | Role |
|------|------|
| `WorkflowDefinition` | Declarative DAG specification (steps, trigger, metadata) |
| `WorkflowStepDefinition` | One step: plan, `DependsOn`, `FailureDependsOn`, `InputBindings`, `RetryPolicy`, `FailurePolicy`, optional `TimeoutSeconds`, `Condition`, `ForEach` |
| `StepInputBinding` | Artifact-to-input wiring (`SourceStepId`, `SourceArtifactSelector`, `TargetInputKey`) |
| `StepRetryPolicy` | Exponential backoff (`MaxAttempts`, `InitialDelaySeconds`, `BackoffMultiplier`, `MaxDelaySeconds`) |
| `WorkflowTrigger` | `Manual` or `Cron` (5-field expression + IANA time zone + `Enabled`) |
| `WorkflowRun` | Durable run instance (status, `StepStates`, `Audit`, `TriggerKind`, `Metadata`) |
| `WorkflowStepState` | Per-step runtime state (`JobId`, `AttemptCount`, `ResolvedInputs`, `OutputArtifacts`) |
| `WorkflowProgress` | `IOperationProgress` + `ICancellableOperationProgress` projection surfaced as `OperationType.Orchestration`; best-effort — failures after the authoritative run write are logged (8122) but do not propagate |

State machines:

- **Run**: `Pending → Running → {Succeeded | Failed | Cancelled}` with a direct
  `Pending → Cancelled` short-circuit before any step starts.
- **Step**: `Pending → Queued → Running → Succeeded`, plus `Failed → Pending`
  for retry, `Failed/Skipped` cascades across dependents, and `Cancelled`
  from a run-level cancel.

### Reuse, Not Reinvention

The orchestration engine delegates every step submission to
`IWorkflowJobExecutor`. The only production implementation,
`GeoprocessingWorkflowJobExecutor`, adapts `IGeoprocessingJobService` so
orchestration never reaches directly into the geoprocessing slice. This
adapter reuses canonical `AnalysisPlan`/`ExecutionJobRecord`/
`AnalysisResultPackage` semantics — orchestration does not define a parallel
job model.

`IWorkflowRunStore` extends `IOperationStore` so reconciliation uses the
canonical lease pattern already established for deploy workflows. The engine
acquires a 30-second lease per run and renews every 10 seconds while
reconciling; the lease is released in a `finally` block even on failure.

### Submission Idempotency

Each job submission is keyed by `{runId}:{stepId}:{attemptCount}`. Combined
with the durable substrate's idempotency semantics (ADR-0031), this makes
retries and crash recovery free of duplicate submissions. Every submission
also stamps protocol metadata:

```
orchestration.runId     = {runId}
orchestration.workflowId = {workflowId}
orchestration.stepId    = {stepId}
orchestration.attempt   = {attemptCount}
```

Downstream consumers (rate/cost, audit, cloud executors) correlate step
executions to their parent run through this metadata without needing an
orchestration-specific transport.

### Artifact Binding

`StepInputBinding.SourceArtifactSelector` supports:

- `artifact:{index}` — positional reference into
  `AnalysisResultPackage.Artifacts`.
- `artifact:{label}` — case-insensitive match against `ArtifactRef.Label`.

Resolved references are string-substituted into a copy of the downstream
plan's `Inputs` dictionary before submission. The canonical plan step's
opaque-string-dict contract remains unchanged.

### Failure and Cancellation

- `WorkflowStepFailurePolicy.Fail` (default) — after retries are exhausted,
  the step is `Failed`, the run is `Failed`, and non-terminal dependents are
  `Cancelled`.
- `WorkflowStepFailurePolicy.Skip` — the step becomes `Skipped`; dependents
  that **bind** artifacts from this step cascade `Skipped`; dependents that
  only declare structural `DependsOn` proceed.
- Run cancellation: `Pending` steps become `Cancelled`; `Queued`/`Running`
  steps are cancelled through `IWorkflowJobExecutor.CancelJobAsync`. If
  `CancelJobAsync` succeeds, the step transitions to `Cancelled`. If it
  fails, the step remains non-terminal and the reconcile loop retries on
  a subsequent tick. Already-terminal child jobs are swallowed; transient
  failures are recorded as run warnings. The run stays in the active
  reconcile set until every step reaches a terminal state.

### Package execution settings

Package nodes and orchestration steps share typed retry, failure, timeout,
condition and static fan-out settings. Compilation and persistence retain all
settings, and package hashes include them. Packages without execution settings
keep their existing hashes. Editor metadata does not configure execution.

A Failure edge becomes an explicit dependency in `FailureDependsOn`. A handler
runs only after every failure source is `Failed`. A terminal source with any
other status skips the handler, including a source whose failure policy is `Skip`. Retries finish before failure routing.
Failure edges carry control flow, not artifact bindings. Handling a failure does
not clear the source failure or change the run's failure status. Ordinary
dependencies keep their success, skip and cancellation behavior.

Timeouts include queued time and apply per attempt. The reconciler requests
cancellation at the first tick observing an active child past its deadline.
The step remains active until the child's terminal state is observed, including
after a restart. Cancellation failures are retried; a new attempt cannot start
while the timed-out child remains active. Once cancellation completes, the
normal retry and failure policies apply. A child that succeeds while cancellation
is in flight retains its success and artifacts without retrying. Acknowledged
cancellation is not requested again while waiting for a terminal child state.

Existing scheduled publications retain their stored definitions. Disable the
old publication and create a replacement Schedule publication with a new ID to
adopt the corrected Failure-edge routing. In-flight runs keep their legacy routing;
delete the old publication only after those runs finish. Graphs that mix Failure
with Data or Control edges between the same pair of nodes must be edited before
creating the replacement.

Direct Job and ProcessEndpoint targets cannot honor these orchestration
settings, so publication rejects them with a Schedule-target diagnostic.
Validation also rejects invalid policy values, missing condition dependencies,
nested iteration, aggregate iteration artifact bindings and cycles through
failure edges.

### Scheduler

`WorkflowSchedulerBackgroundService` evaluates `Cron`-triggered definitions
once per 30-second tick. Compiled expressions are cached per workflow and
recompiled when the cron expression or time zone changes. `CronExpression`
handles DST transitions: wall-clock times that fall in a spring-forward gap
are skipped (the occurrence fires on the next valid day), and ambiguous
fall-back times fire at the first/daylight occurrence. A durable per-
workflow cursor (`GetScheduleCursorAsync` / `AdvanceScheduleCursorAsync`)
protects against re-firing occurrences after restart. A per-fire-time claim
(`TryClaimScheduleFireAsync`) deduplicates fires across replicas. After a
run is created, a pending-cursor marker (`SetPendingScheduleCursorAsync`)
is persisted so a crash between run creation and cursor advancement
cannot replay the occurrence after the per-firing claim expires. The marker
has no TTL and is cleared when `AdvanceScheduleCursorAsync` succeeds.

### Persistence *(Historical — superseded by PostgreSQL per ADR-0082)*

At initial authoring, Redis was the coordination layer (ADR-0021, deleted). On `origin/trunk`,
`OrchestrationServiceCollectionExtensions` registers `PostgresWorkflowDefinitionStore` and
`PostgresWorkflowRunStore` with no `IConnectionMultiplexer` / Redis dependency. The original
key table is retained below for historical context:

| Store | Key pattern | TTL |
|-------|-------------|-----|
| `RedisWorkflowDefinitionStore` | `orchestration:def:{workflowId}` | none |
| `RedisWorkflowRunStore` | `orchestration:run:{runId}` | 7 days |
| Run leases | `orchestration:run:lease:{runId}` | 30 s |
| Schedule claims | `orchestration:schedule:claim:{workflowId}:{minuteStamp}` | 24 h |
| Schedule cursors | `orchestration:schedule:cursor:{workflowId}` | none |
| Schedule pending cursors | `orchestration:schedule:pending-cursor:{workflowId}` | none (cleared on cursor advance) |

*(Historical)* Originally, stores registered only when `IConnectionMultiplexer` was present;
PostgreSQL-backed stores now replace that gating.

### AOT and Trimming

- All serialization flows through source-generated `OrchestrationJsonContext`.
- All logging flows through `[LoggerMessage]` source generation
  (`OrchestrationLog`, EventId band `8100-8199`).
- No `System.Reflection`, no `dynamic`, no `Activator.CreateInstance`.
- Domain types use `required`/`init` properties exclusively.
- Cron parsing is an in-repo allocation-light 5-field implementation
  (`CronExpression`) — no new NuGet dependency.

### Telemetry

Activities: `honua.orchestration.reconcile_run`,
`honua.orchestration.execute_step`, `honua.orchestration.resolve_bindings`,
`honua.orchestration.scheduler_tick`.

Metrics: `honua.orchestration.runs_created_total`,
`honua.orchestration.runs_completed_total`,
`honua.orchestration.steps_completed_total`,
`honua.orchestration.steps_retried_total`,
`honua.orchestration.run_duration_ms`,
`honua.orchestration.step_duration_ms`.

## Consequences

- Multi-step analysis, scheduled workflows, and DAG-style runs now have a
  single, durable representation that reuses every canonical substrate
  contract. Ad hoc job glue is no longer needed for chained execution.
- Downstream tickets (#732, #739, #727) consume orchestration metadata
  through stamped protocol metadata and the `Orchestration` operation type
  surface — no orchestration-internal types leak into their contracts.
- Workflow runs surface through the existing admin operations endpoints as
  `OperationType.Orchestration`. Cancellation on the admin endpoint routes
  to `WorkflowOrchestrationEngine.CancelRunAsync` rather than writing
  progress directly, which would be overwritten on the next reconcile tick.
- *(Superseded by ADR-0082)* Redis was originally a hard dependency for workflow execution.
  PostgreSQL-backed stores (`PostgresWorkflowDefinitionStore`, `PostgresWorkflowRunStore`)
  now fulfill `IWorkflowDefinitionStore` and `IWorkflowRunStore` without changing the engine.
- Independent DAG branches are reconciled serially per tick. Parallel
  execution is possible but adds complexity to lease management and progress
  tracking; it is deferred to a follow-up.
- The `OperationType` enum grows by one value (`Orchestration`), and
  `OperationsProgressJsonContext` grows a `WorkflowProgress` case. No other
  canonical types are modified.

## References

- ADR-0021: Redis Usage and HybridCache Deferral *(deleted — Redis removed per ADR-0082)*
- ADR-0025: Multi-Provider Operation Architecture
- ADR-0026: AI-First Operator Contract *(superseded by live [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md))*
- ADR-0082: PostgreSQL holds all shared state; Redis is removed
- ADR-0093: PostgreSQL is the durable job substrate *(renumbered from deleted `0081-postgres-job-substrate.md`)*
- ADR-0029: Geoprocess Canonical Model Mappings
- ADR-0031: Durable Job Orchestration Substrate
- Ticket #360: Geoprocess framework comparative research and target model
- Ticket #681: Durable worker and job orchestration substrate
- Ticket #721: Canonical geoprocessing domain and job service
- Ticket #724: Geoprocessing orchestration layer (this ADR)
