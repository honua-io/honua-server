---
type: guide
title: "Routing geoprocessing jobs to AWS Batch"
description: "By default Honua runs geoprocessing (GP) jobs on the local / Kubernetes Job baseline workload (geoprocessing-local)."
---
# Routing geoprocessing jobs to AWS Batch

By default Honua runs geoprocessing (GP) jobs on the **local / Kubernetes Job**
baseline workload (`geoprocessing-local`). To enable **AWS Batch** as a GP
execution workload — using the Fargate job-definition pool provisioned by the
[honua-iac](https://github.com/honua-io/honua-iac) serverless substrate — you supply the
substrate ARNs to the `geoprocessing-aws-batch` execution workload that already
ships (gated off) in `appsettings.json`.

This is config-only: no code or redeploy of the GP execution logic is needed.

## How routing works

When referenced output staging is enabled, every Batch worker and serving host
must share the [attested persistent output store](../gp-output-store-attestation.md),
including its configuration digest and backup inventory. Worker ephemeral storage
is not a supported output store. The `object-storage` provider serves jobs the
server itself runs; the standalone GDAL worker cannot write to it yet.

1. A GP job is submitted (GPServer REST, OGC API Processes, or gRPC).
2. `GeoprocessingJobService` resolves the GP execution workload from
   `ControlPlane:ExecutionWorkloads` and the required runtime profile. On ECS
   and other long-lived hosts, managed jobs prefer the local baseline when it
   is present. Native jobs prefer a compatible remote workload. Serverless
   managed jobs require a compatible remote workload; the local baseline is
   not eligible there. Activating Batch alone does not move every GP job to it.
3. The workload's `Parameters` are merged onto the job's
   `ExecutionJobSpec.Parameters`, and the job is handed to the
   `honua-aws-batch` backend (`AwsBatchComputeBackend`).
4. The backend selects the job-definition **tier** from the job's ephemeral
   storage need (`batch.ephemeral_gib` → `s`/`m`/`l`/`xl`) and submits to the
   queue.

## The worker container

The job definition runs the same Honua image as the server. The backend passes the job to the
container as environment overrides: `HONUA_OPERATION_ID`, `HONUA_JOB_KIND`,
`HONUA_WORKLOAD_NAME`, `HONUA_EXECUTION_ATTEMPT`, `HONUA_CONTRACT_VERSION` and any `env.*`
workload parameters. A workload parameter can never set one of the `HONUA_*` launch variables.

Because `HONUA_OPERATION_ID` is set, the container starts as a **single-job execution worker**:

- It claims only the attempt it was launched for in the shared job store, which is in the system PostgreSQL database. A stale container,
  or one AWS Batch retried on its own, never runs a newer attempt.
- It runs the GP executor and writes the result, or the typed failure, back to the job record. The
  serving host sees the terminal record.
- A retryable failure, or an interruption such as a Spot reclaim, hands the attempt back. The
  server's reconciler then submits a new Batch job.
- It exits `0` whenever the job record no longer depends on this Batch job: the job finished, was
  handed back, or moved to another attempt. It exits nonzero only when it could not run or report
  the job. A Batch retry strategy therefore never competes with the server's own retry.

The worker composes no job dispatch, control-plane reconcilers, scheduled background services,
proposal gateway or HTTP surface. It never submits jobs to AWS Batch, so the job role does not need
`batch:SubmitJob`. It does need what the server uses to run and report the job: the database
connection (`ConnectionStrings__DefaultConnection`, the same system database the server uses) and
network access to that database. Without the database connection it refuses to start, because
nobody could see the result.

### Large layer publishes

Layer publishing also uses this shared execution worker. Above
`LayerPublishing:AsyncPublishRowThreshold`, the accepting host prefers a configured
remote `LayerPublish` workload, then a managed `Geoprocessing` workload. The
workload must have a registered backend, a managed runtime profile, and the
existing durable job substrate. Native and custom-code workloads are not
eligible. Publishing reads a database table, so it does not require the shared
file-storage prerequisite used by file imports.

The API returns an accepted job and its relative status URL. A disconnected
request does not cancel accepted dispatch or the worker's publication budget.
The worker resolves the secure connection after restoring the accepting tenant
and operational schema; connection strings are not persisted in job parameters.
Poll documents are scoped to that tenant. The durable execution record retains
the selected workload, backend, provider operation ID, and execution attempt for
operator evidence.

Deploy a worker image that includes the `LayerPublish` executor and remote
publish support before enabling this route. Both the API and the Batch job
definition must use that implementation and share the database and
connection-encryption key material. Advancing only the API image is insufficient.
Use immutable images and a versioned job definition when qualifying the rollout.

A Lambda host without a compatible remote durable runner returns the existing
typed 503 (`durable-runner-required`) for large publishes. A long-lived host
retains the local durable runner or its in-process fallback. Tables at or below the threshold retain synchronous publication.

## The activation gate

The committed `geoprocessing-aws-batch` workload has **empty** ARN parameters,
so it is dropped at startup by the registry's activation gate and GP keeps
running locally. The workload becomes active only once you provide:

- `batch.job_queue_arn` — the GP job-queue ARN, **and**
- at least one job-definition ARN — either the single `batch.job_definition_arn`
  or one or more of the per-tier `batch.job_definition_arn.{s,m,l,xl}` keys.

If those are absent, GP routing cleanly falls back to local with no change to
existing deploys or tests.

## Substrate outputs → config

The honua-iac serverless module exports these outputs:

| honua-iac output | Honua workload parameter |
|---|---|
| `gp_job_queue_arn` | `batch.job_queue_arn` |
| `gp_job_definition_arns["s"]` | `batch.job_definition_arn.s` |
| `gp_job_definition_arns["m"]` | `batch.job_definition_arn.m` |
| `gp_job_definition_arns["l"]` | `batch.job_definition_arn.l` |
| `gp_job_definition_arns["xl"]` | `batch.job_definition_arn.xl` |
| deployment region | `batch.region` |

The four tiers differ only by ephemeral (scratch) storage:
`s` = 20 GiB, `m` = 50 GiB, `l` = 100 GiB, `xl` = 200 GiB. vCPU / memory /
timeout / retry stay per-submit overrides and are unaffected by tier selection.

> **Tier selection.** The runtime tier selector that maps `batch.ephemeral_gib`
> to the right `batch.job_definition_arn.{tier}` ships with the server. When no
> per-tier keys are configured the backend honors the **single**
> `batch.job_definition_arn` key for back-compat. The parameter-key contract
> (`batch.job_queue_arn`, `batch.region`, `batch.job_definition_arn`,
> `batch.job_definition_arn.{s,m,l,xl}`) is identical on both sides.

### Stack tag

Every job the server submits carries the tag `honua:stack` with the install's stack name, taken from
`ControlPlane__AwsBatch__StackName` or, when that is unset, `Observability__Heartbeat__StackName`.
Use it to scope the server role: allow `batch:SubmitJob` only with
`aws:RequestTag/honua:stack` equal to the stack name, and `batch:CancelJob` and `batch:TerminateJob`
only on jobs whose `aws:ResourceTag/honua:stack` matches. Give `batch:TagResource` a separate
statement scoped to job ARNs: require the same request tag, restrict `aws:TagKeys` to
`honua:stack`, and also require `StringEqualsIfExists` on `aws:ResourceTag/honua:stack`
with the stack name. This permits tagging a new job before its ownership tag exists and
preserves an existing stack's ownership tag. Do not grant `batch:UntagResource`. A request-tag
condition alone does not protect existing ownership tags. See the
[AWS Batch authorization reference](https://docs.aws.amazon.com/service-authorization/latest/reference/list_batch.html). Without a stack name the server submits
untagged jobs and logs a warning from `AwsBatchComputeBackend` ("…is submitted without the honua:stack tag…"); a role scoped this way then refuses the submit.

## Per-job resource sizing

Per-job sizing is **runtime and instant** — no terraform, no agent in the job
path. Each GP job carries a resource profile that is mapped onto the
`batch.*` submit parameters the backend reads:

| Profile dimension | Spec param the backend reads | Effect |
|---|---|---|
| vCPU | `batch.vcpus` | `SubmitJob` resource override |
| Memory (MiB) | `batch.memory_mib` | `SubmitJob` resource override |
| GPU count | `batch.gpu_count` | `SubmitJob` resource override |
| Attempt timeout (s) | `batch.timeout_seconds` | `SubmitJob` timeout override |
| Retry attempts | `batch.retry_attempts` | `SubmitJob` retry override; for custom-code and GPU jobs, the total attempts Honua makes (at most 3) |
| Ephemeral (GiB) | `batch.ephemeral_gib` | selects the job-definition **tier** |
| CPU architecture | `batch.arch` | reserved for the iac arch/image tier set |

The effective profile is the **heaviest catalog-derived default** across the
plan's steps (raster/surface → largest tier, native GDAL → mid tier, ordinary
managed → smallest tier), then overridden field-by-field by any explicit
per-job request values supplied under the `gp.resource.*` keys (for example
`gp.resource.vcpus`, `gp.resource.memory_mib`, `gp.resource.ephemeral_gib`,
`gp.resource.arch`). Precedence is: explicit request &gt; per-job derived
profile &gt; workload baseline. The local/Kubernetes baseline does **not**
carry these keys (they are meaningless off AWS Batch), preserving the GP Devkit
local-runner spec parity.

The `gp.resource.*` sizing keys are the only sizing input a job submission
accepts. Every other parameter the workload definition or a compute backend
owns — `batch.*`, `env.*`, `process.*`, `k8s.*`, `azure.*` — comes from the
registered workload definition (or is stamped by the server) and is
authoritative: a job submission whose protocol metadata names a key in one of
those namespaces is refused with a validation error, and a submission-supplied
key can never replace a value the workload definition declares.

## Health-gating a GP substrate deploy

When the durable GP substrate (compute-env / queue / IAM / ECR / job-def tier
set) is deployed via GitOps, gate it with the **`gp-batch`** deploy telemetry
policy preset. GP per-job metrics are burstier than steady HTTP traffic, so the
preset bakes longer (5 min) and the anti-flap gate defaults to requiring
several consecutive breaching scrapes (rather than one) before an automatic
rollback fires — set `telemetry.policy=gp-batch` on the deploy operation. An
explicit `telemetry.rollback.consecutive_breaches` still overrides the default.

### appsettings override

JSON override files merge `ExecutionWorkloads` by array index with the image
defaults. Keep the local baseline at index `0` and configure AWS Batch at index
`1`, as in this example. A single Batch entry at index `0` replaces the local
baseline and leaves the default Batch entry at index `1`.

```json
{
  "ControlPlane": {
    "ExecutionWorkloads": [
      {
        "WorkloadId": "geoprocessing-local",
        "Kind": "Geoprocessing",
        "TargetKind": "KubernetesJob",
        "Backend": "local",
        "WorkloadName": "Geoprocessing (local baseline)"
      },
      {
        "WorkloadId": "geoprocessing-aws-batch",
        "Kind": "Geoprocessing",
        "TargetKind": "AwsBatch",
        "Backend": "honua-aws-batch",
        "WorkloadName": "Geoprocessing (AWS Batch)",
        "Parameters": {
          "batch.job_queue_arn": "arn:aws:batch:us-east-1:123456789012:job-queue/honua-gp",
          "batch.region": "us-east-1",
          "batch.job_definition_arn.s": "arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-s:1",
          "batch.job_definition_arn.m": "arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-m:1",
          "batch.job_definition_arn.l": "arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-l:1",
          "batch.job_definition_arn.xl": "arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-xl:1"
        }
      }
    ]
  }
}
```

> Do **not** commit account-specific ARNs into the shared `appsettings.json`.
> Use an environment-specific override file, a mounted secret/config, or
> environment variables.

### Environment-variable override

The `ExecutionWorkloads` array index of `geoprocessing-aws-batch` depends on
your effective config (in base `appsettings.json` it is index `1`). For Bash,
use `ParameterEntries`: dotted parameter keys are values, rather than invalid
shell assignment names. Replace the example ARNs with your deployment outputs,
then run these exports in the shell that launches the server. Child processes
inherit the exported variables.

```bash
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__0__Key="batch.job_queue_arn"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__0__Value="arn:aws:batch:us-east-1:123456789012:job-queue/honua-gp"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__1__Key="batch.region"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__1__Value="us-east-1"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__2__Key="batch.job_definition_arn.s"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__2__Value="arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-s:1"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__3__Key="batch.job_definition_arn.m"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__3__Value="arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-m:1"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__4__Key="batch.job_definition_arn.l"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__4__Value="arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-l:1"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__5__Key="batch.job_definition_arn.xl"
export ControlPlane__ExecutionWorkloads__1__ParameterEntries__5__Value="arn:aws:batch:us-east-1:123456789012:job-definition/honua-gp-xl:1"
```

For container or managed deployments, set these same names and values in the
deployment's environment configuration; exports in an unrelated shell do not
change a running service. Dotted keys can also be supplied directly by an
environment provider that supports them, but cannot be assigned directly in Bash.

Environment variables merge into the array by index: an entry you set inherits
every field you leave out (including `TargetKind` and `Parameters`) from the
default at the same index. When you reorder or replace entries, set
`WorkloadId`, `Backend` and `TargetKind` on each one. The server refuses to start
when an entry pairs a built-in backend with another target kind (for example
`Backend=local` with `TargetKind=AwsBatch`) and names the entry to fix.

## Verifying it routed

Submit a GP job eligible for the configured remote runtime profile and confirm
the job's spec. Managed jobs on ECS keep using the local baseline when it is
present:

- `Spec.Backend == "honua-aws-batch"`
- `Spec.TargetKind == AwsBatch`
- `Spec.Parameters` contains `batch.job_queue_arn` and the tier ARNs

A misconfigured workload (e.g. queue ARN present but no job-definition ARN)
stays gated off. Long-lived hosts can fall back to the local baseline; a
serverless managed submission without a compatible remote workload is refused.
Check startup logs and the resolved `Spec.Backend` to confirm which path was taken.
