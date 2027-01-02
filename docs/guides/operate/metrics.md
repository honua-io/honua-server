---
type: reference
title: "Operate metric and evidence inventory"
description: "Which signals the Operate loop reads, what makes a source actionable, and which Prometheus series back each concern."
resource: "honua://capability/ops.observability"
---
# Operate metric and evidence inventory

This inventory lists the signals the 2026.1 Operate loop reads and what makes each
source actionable. Instruments that need traffic appear only after the
corresponding event occurs. Use it with the [Operate scenario](scenario.md).

## Required evidence fields

| Field | Meaning | Actionability rule |
|---|---|---|
| `generatedAt` | Response/evaluation time | Never use as observation freshness. |
| `sourceId` | Closed source identity | Must match every finding `requiredSourceIds` entry. |
| `backendKind`, `backendId` | Implementation actually queried | Blank ids and `unverified` are non-actionable. |
| `observedAt` | Time represented by the data (for event and deploy-operation queries, the store read time; item timestamps are in `coverage.returnedFrom`/`returnedTo`) | Required, valid UTC; the server applies its documented one-minute future-clock tolerance. |
| `lastSuccessfulAt` | Last confirmed successful collection | Required and no older than the server validity policy. |
| `completeness` | `complete`, `partial`, `unavailable`, or `notConfigured` | Only `complete` is actionable. |
| `reasonCodes` | Closed failure/coverage vocabulary | Diagnose from these; do not parse prose. |
| `coverage` | Requested/returned window, paging, replicas, components | No truncation, missing component, or replica gap. |
| `maximumAgeSeconds`, `validUntil` | Server-owned freshness limit | Clients do not invent a freshness threshold. |

See [Ops evidence posture](evidence-posture.md) for the complete vocabularies.

### Deployment-source provenance

Read the source's provenance as well as its field values. The current findings
producer has these distinct sources:

| Source suffix under `honua_ops_findings` | Producer and qualification limit |
|---|---|
| `control_plane` | `configProjection`, `control-plane-options`: describes configuration evaluated now; it does not observe the serving revision at a provider. |
| `deploy_preflight` | `inProcess`, `deploy-preflight-probe`: describes the in-process preflight; it is not a provider rollback receipt. |
| `workflow_operations` | `durableStore`, `workflow-operation-store`: derived from the store reads the deployment rules make in that evaluation, not from store registration. Those reads are the active deploy operations and, when a platform release is declared, the last succeeded deploy of each unpinned target. `complete` means every read returned, and `observedAt`/`lastSuccessfulAt` are when the store first answered. If a read fails after an earlier one returned, the source is `partial`: `coverage.expectedComponentIds` lists every intended read and `coverage.includedComponentIds` the ones that returned. If no read returns, the source is `unavailable`, and both clocks keep the last successful collection on that replica (absent if there was none). A later failed evaluation never refreshes them. |

For the deployment source, require the independently observed provider revision
and collection/coverage evidence described in the [scenario](scenario.md).
A `complete` store source proves the workflow store answered. It does not observe
the serving revision at the provider.

For alert backlog evidence, `backlogObservedAt` is the successful collection
time used by the source envelope. Legacy `lastPollAt` is only a dispatcher
attempt heartbeat and may advance during a storage outage; a new response or poll
attempt cannot refresh the observation, only a successful collection can.

## 2026.1 scenario signals

| Concern | REST/MCP evidence | Prometheus series to verify on the candidate |
|---|---|---|
| Request diagnostics and latency | ops-health `health` and replica-local `servingLatency`; not platform availability | `honua_http_request_total`, `honua_http_request_duration_ms_bucket`, `honua_http_request_duration_ms_count`, `honua_http_request_duration_ms_sum`, `honua_http_active_requests` |
| Alert dispatch backlog | `alertDispatch`; `honua_alert_events` | `honua_alerts_dispatch_backlog_count`, `honua_alerts_dispatch_dead_lettered_count` |
| Alert evaluator leadership | alert health source | `honua_alerts_evaluation_no_leader` |
| Alert delivery outcomes | alert events and timeline | `honua_alerts_events_emitted_total`, `honua_alerts_dispatches_enqueued_total`, `honua_alerts_deliveries_succeeded_total`, `honua_alerts_deliveries_failed_total`, `honua_alerts_deliveries_dead_lettered_total`, `honua_alerts_deliveries_rate_capped_total`, `honua_alerts_deliveries_suppressed_total`, `honua_alerts_deliveries_circuit_deferred_total`, `honua_alerts_delivery_latency_bucket`, `honua_alerts_delivery_latency_count`, `honua_alerts_delivery_latency_sum` |
| Database/cache posture | ops-health `database` | `honua_cache_hit_ratio` (absent until the instance has served enough cache lookups for a ratio to be meaningful) plus database connection/acquisition metrics when the pool records them |
| GP queue | ops-health `geoprocessing` and findings | durable queue buckets; no Prometheus series is required to authorize the scenario |
| Deploy/release readiness | ops-health `deploy`, platform-release/deploy-operation reads | evidence envelope and typed operation receipt, not a free-form metric |

## Alert snooze limits

Native alert snooze uses the existing suppression lifecycle. Critical alerts
cannot be snoozed; acknowledgement and resolution remain available. A snooze
deadline must be in the future and no more than seven days after the action.
These limits also apply to internal lifecycle-store callers.

PostgreSQL validates suppression in the same transaction as the lifecycle change
and its audit intent. A rejected snooze preserves the previous lifecycle and
creates no success audit intent. Replaying an already committed action keeps its
original intent and deadline.

## Platform SLO and local diagnostics

The `schemaVersion=1.2` contract for `GET /api/v1/operate/status`
separates `slo.nodeLocalRetainedTail` from a
platform SLI. Until a distributed, all-request, in-band-aware source exists,
`slo.configured=false` and `slo.availability=null`, even when an intended
availability target is configured. No platform burn rate or error budget is
derived from the tail.

The diagnostic reports `scope=replica-local`, `isPlatformSli=false`, retained
population/capacity, overwritten samples and oldest/newest retained ages. Its
success ratio counts only server errors (5xx) as failures, including those that
GeoServices, WMS and gRPC report inside an HTTP 200 answer. Unequal
replica traffic, overflow and replica replacement change that population;
averaging these ratios does not produce platform availability. It cannot
replace the selected update policy's candidate-scoped telemetry or functional
checks.

## Protected-update evidence

Keep these fields with the [scenario transcript](scenario.md); observation
envelopes and operation records have different jobs and clocks.

| Evidence | What to retain and assert |
|---|---|
| Identity and authority | Release/manifest digest, server image/revision, target/backend, finding, proposal, canonical operation, separate proposer/approver and audit/correlation IDs. Never substitute a client-generated success message for the typed actuator receipt. |
| Source clocks and coverage | Each required source's observation/last-success time, completeness, backend identity, validity, requested/returned window, components and replicas. Response generation and scrape time do not refresh a failed collection. |
| Protection policy | `protection.policyDigest`, `previousRevision`, `candidateRevision`, `phase`, `reasonCode`, `firstExposureAt`, `observationDeadline` and `recoveryDeadline` where reported. Preserve the bound policy and declared sample cadence with the receipt. |
| Completion | Expected/observed revision and configuration, readiness samples across the full observation window, functional result values, authorization denials and committed-data preservation. An activation timestamp is not a successful completion timestamp. |
| Recovery | Recovery trigger, previous-revision identity, provider observation, functional verification results and measured detection/recovery duration. A timeout, failed verification or absent proof must remain visible as needing attention. |

Missing evidence forbids new changes. An already-approved operation's bound
policy may require deterministic recovery after missing telemetry exceeds its
grace period; retain that trigger and the original approval instead of creating
a new change. Unknown recovery health never establishes successful restoration.

## Outside this scenario

The required sources are exactly the selected finding's `requiredSourceIds`.
Do not enable Preview alerting only to complete an unrelated health envelope.
If a selected rule requires a source that is not configured, stop; do not drop
that source from the denominator. Prometheus series inform diagnosis. The
server-authored envelope and the typed operation receipt decide whether a
change is allowed.

A composite observation is no fresher than its oldest component. Keep the
requested and returned windows, component coverage and replica coverage when
the source reports them. A missing metric is not numeric zero, and a new
`generatedAt` or scrape time does not refresh a failed collection.

Pool saturation, slow-query remediation, tile-cache seeding, warehouse depth,
raster and 3D performance, broad autonomous tuning and hosted-model metrics
are later performance-depth work. They are not signals this scenario requires,
and they do not gate the bounded deployment and readiness loop.
