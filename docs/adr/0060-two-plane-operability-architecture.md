---
type: reference
title: "ADR-0060: Two-plane operability architecture"
description: "Substrate-neutral serving and execution planes over a unified catalog (amended 2026-12-21: PostgreSQL-only, ECS Fargate certified, expand/contract + revertible deployments)."
---
# ADR-0060: Two-plane operability architecture — substrate-neutral executors over a unified catalog

Status: Proposed (amended 2026-12-21)
Date: 2026-07-04

> **Amendment (2026-12-21):**
> - **PostgreSQL only (no Redis):** Auth, sessions, tokens, and control-plane
>   state are PostgreSQL-backed; Redis has been removed from the platform.
> - **Certified deployment:** ECS Fargate through the CloudFormation install is the only certified deployment
>   target. Lambda, Argo Rollouts, Kubernetes Jobs, and Azure Batch are not
>   certified deployment targets (though legacy backend files remain registered
>   in `src/Honua.Server/Startup/BatchAndDeployBackendsRegistration.cs`).
> - **Expand/contract + revertible deployments:** Per the 2026-12-21 founder
>   ruling (overriding ADR-0059's 2026-11-22 forward-only amendment), schema
>   changes use two-step expand/contract and deployments must be revertible.
>   `PostgresDatabaseMigrationRunner.cs` retains its compatibility-review
>   marker check and contract-apply gate.
> - **Zero-LLM server posture:** References below to an "AI operator" or
>   "copilot" refer to external operator tooling/agents consuming public
>   evidence APIs; the server makes **no model calls**.
> - **Operator tooling availability:** the `honua-devops` repository, described
>   below as private, is now source-available under FCL-1.0-ALv2.
> - **ADR-0073 obsolete:** `photogrammetry-worker` has no implementation on
>   trunk.
> - **Observability & staging:** `docker/monitoring/` remains on trunk. The
>   cited local-disk staging files (`SceneTilesetStaging.cs`,
>   `StreamingFileUploadService.cs`, `FileSystemMigrationRunCheckpointStore.cs`)
>   still exist on trunk.

Raster specialization: ADR-0071 controls
raster engine and placement within the execution/GP plane. As of ADR-0071's
2026-08-11 single-engine amendment (honua-server#3085, #3167), ordinary raster
analysis GP runs on the isolated GDAL worker; local vs. a configured batch
backend follows a rule fixed by operator configuration. A configured decoded-
size threshold performs only a bounded per-job comparison against that rule;
it is not a dynamic capability, cost, or health planner. ADR-0073 separately
governs orthomosaic production in the dedicated `photogrammetry-worker`, and
PostGIS never executes raster GP. Large raster inputs and outputs cross the
plane by typed artifact reference.

## Context

Operating a GIS server — deploy, upgrade, scale, run geoprocessing, tune, troubleshoot, roll back — is the platform's sharpest wedge against incumbent GIS servers. An incumbent makes the *human* the control loop: you monitor, diagnose, fix, scale, and upgrade a Byzantine, stateful, click-configured stack by hand. Honua's opportunity is to close that loop so the operator **supervises** instead of operates.

The control plane already abstracts substrates via two backend interfaces (`src/Honua.Core/Core/Features/ControlPlane/Abstractions/OperationInterfaces.cs`):

- **`IDeployBackend`** (serving plane) — implemented by `AwsEcsAlbDeployBackend`, `AwsEcsGitOpsDeployBackend`, `AwsLambdaGitOpsDeployBackend`.
- **`IBatchComputeBackend`** (geoprocessing / execution plane) — implemented by `AwsBatchComputeBackend`, `AzureBatchComputeBackend`, with `IExecutionJobDefinitionRegistry` + `SubmitJobAsync` + `ExecutionJobReconciler`.

GitOps reconcile lives in the server; rollback partly in iac; the AI operator (`honua-devops`) exists but is positioned as private services/implementation-partner tooling. Statelessness is ~70% there (auth/sessions/tokens Redis-backed, jobs reconciled, data in DB/object-store), with local-disk staging leaks (`SceneTilesPublishExecutor`/`SceneTilesetStaging`, `StreamingFileUploadService`, `FileSystemMigrationRunCheckpointStore`). `IDatabaseMigrationRunner` has a `PlanMigrationsAsync` step but no backward-compatibility enforcement. Observability emits OTel/Prometheus but the visualization/UX is half-baked.

## Decision

Adopt a **two-plane, substrate-neutral operability architecture**: Honua owns the operational *semantics*; the substrate is a pluggable executor; both planes project from one git-versioned desired-state catalog.

### Core principle
**The server is a stateless, disposable projection of a git-versioned catalog over externalized data.** Therefore every ops action is the *same* thing: a reviewed **diff to declared state**, applied through **one pipeline** (plan → health-gated apply → auto-rollback), on any substrate. Deploy = upgrade = scale = run-GP = tune = roll back. The operator and the AI copilot learn one model, not five subsystems.

### Two planes, one pattern
- **Serving plane (`IDeployBackend`)** — stateless request/response; rolling replace with health-gating; proxy-fronted.
- **Execution/GP plane (`IBatchComputeBackend`)** — stateless batch jobs (inputs from store → outputs to store); submit / track / retry / cancel / collect; scheduler-fronted.

For ordinary raster analysis jobs, the execution plane is the isolated GDAL
worker, run either as a local process pool or on a remote backend. ADR-0071
makes the routing rule static operator configuration; when operators configure
a decoded-size threshold, a bounded router applies that rule per job without
becoming a dynamic capability, cost, or health planner. ADR-0073's dedicated
photogrammetry runtime is a separate qualified capability boundary.
`IBatchComputeBackend` is the substrate-neutral dispatch seam for the remote
placement; there is no governed PostGIS execution path to bypass or duplicate,
since PostGIS never executes raster GP.

### Blue/green is NOT the primitive
Because compute is stateless, the primitive is **(statelessness) + (a Honua-owned cutover semantic: rolling replace + health-gate + keep-old-until-healthy) + (a thin executor)** — *not* AWS/K8s-native blue/green. Coupling ops to a cloud's deployment strategy breaks on-prem/air-gapped and is unnecessary given stateless compute.

Executor set (semantics owned by Honua, mechanics by the executor):
- Serving: ECS/ALB, Lambda, Argo Rollouts and the installed Compose project. The server does not embed a reverse proxy.
- GP: **local process-pool** and **K8s Jobs** (neutral), plus existing AWS Batch, Azure Batch.

### Four workstreams
1. **Substrate-neutral executors** — local/K8s-Jobs `IBatchComputeBackend` (GP), as peers to the cloud executors. Breaks cloud-lock for the execution plane.
2. **One catalog spanning both planes** — desired-state including serving config **and** GP compute-env / queue / **worker-image version**; both backends project from it. Upgrade = a single diff bumping serving *and* worker images together.
3. **Expand/contract discipline + gate — in two places**: (a) DB schema (extend `IDatabaseMigrationRunner` to reject/flag non-backward-compatible migrations), and (b) the **serving↔worker job contract** (a vX server must not submit a job a vY worker can't run during a rolling version step).
4. **Observability spine** — rich, GIS-aware, correlated telemetry across both planes (serving p95 / cache / pool; GP queue-depth / duration / cost / spot) feeding: an OOTB curated **Grafana-LGTM** stack (the "Splunk out of the box"), a **GIS-aware console health view** (the differentiated at-a-glance), and the **copilot** (diagnosis → proposed catalog diff). Same data serves all three.

### The AI operator gets a customer seat
The `honua-devops` ops-brain (diagnose / tune / upgrade) proposes catalog diffs through the *same* pipeline; a productized subset surfaces in the console (#193) so the customer's admin **supervises**. The deep delegated/we-run-it operator stays private for the services play.

## Consequences

- **Portability**: identical ops semantics on VM / on-prem / air-gapped / K8s / serverless — the topology-neutral promise made real.
- **Uniformity**: one reviewed-diff-through-one-pipeline model for all ops; the moat is the model + encoded GIS-ops expertise, not any cloud's primitive. An incumbent (stateful pet, in-place patch) cannot retrofit it.
- **Prerequisites**: close local-disk statelessness leaks (stage-to-scratch, externalize outputs); adopt expand/contract authoring discipline; verify against real cloud (see below).
- **Migration wedge compounds**: "import your existing GIS services, then never touch a server again."

## Alternatives considered
- **AWS/K8s-native blue/green as the primitive** — rejected: couples ops to a substrate, breaks on-prem/air-gapped, unnecessary given stateless compute.
- **External-only AI operator (current honua-devops posture)** — insufficient for the product wedge; the customer's admin never feels it. Keep for services; productize a seat.
- **Build a Splunk-equivalent** — rejected: ship curated Grafana-LGTM; differentiate in GIS-aware interpretation + remediation, not a log-search engine.

## Verification
Real cloud e2e is the proving ground (lots of moving parts): **#2164** (real-AWS certification tier — Batch/ECS/Lambda + rollback; OIDC, ephemeral, budgeted) and **#2166** (cloud-integration & deploy-safety — emulated + real-cloud, GP + ECS/Lambda/K8s). Extend to the two-plane matrix:
`{serving, GP} × {local, ECS/Batch, K8s, Azure} × {deploy, rolling-upgrade, expand/contract-migration, rollback, scale, cancel}`.

Tracked by epic **#2457** (Operate-it-for-me — the self-driving GIS platform).
