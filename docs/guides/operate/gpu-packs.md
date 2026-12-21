---
type: guide
title: "Operating Managed GPU Geoprocessing Packs"
description: "Day-2 operations runbook for release-pinned NVIDIA GeoAI GPU packs and built-in GPU raster/surface geoprocessing on AWS Batch Managed EC2 GPU compute."
resource: "honua://capability/gp.gpu-packs"
---
# Operating Managed GPU Geoprocessing Packs

This runbook covers day-2 operations for release-pinned NVIDIA GeoAI GPU packs (`RuntimeProfile = "gpu-nvidia"`) and GPU-accelerated built-in raster/surface geoprocessing (`surface.hillshade`, `surface.viewshed`, `raster.zonal-statistics`) on AWS Batch Managed EC2 GPU compute.

## Architecture & Security Invariants

- **Credential-free worker boundary (Option A):** GPU worker containers run as non-root `uid 1001:1001` with `readonlyRootFilesystem = true`, `capabilities.drop = ["ALL"]`, zero `jobRoleArn`, zero mounted volumes or host devices, and `AWS_EC2_METADATA_DISABLED = true`.
- **Single-use capability redemption:** AWS Batch container overrides never carry API keys or pre-signed S3 URLs. Each attempt receives a single-use 64-hex redemption code (`HONUA_JOB_REDEMPTION_CODE`) that atomically transitions `Queued -> Running` on redemption.
- **Serverless-safe model weights delivery:** Post-capability authentication, the weights broker validates that `objectKey` lives strictly under `models/` without traversal segments and returns a 60-second single-object S3 pre-signed GET URL (`302` or JSON). The worker harness refuses automatic redirects on authenticated requests (`_NoRedirect`), strips `X-Api-Key` before fetching from S3, supports HTTP `Range` resume, and verifies the exact `sha256:` digest before staging.
- **Reconciler-driven Spot retries:** AWS Batch provider `RetryAttempts` is pinned to `1`. When EC2 Spot reclaims a node, `ExecutionJobReconciler` drives the retry through `PrepareSubmissionAsync`, revoking attempt 1's capability token and minting a fresh redemption code + incremented `HONUA_JOB_ATTEMPT`. A raster job escalated to GPU gets 3 attempts in total. An attempt whose harness exits `1` or `2` is not retried.

## Warm-Pool vs. Cold-Spot Raster Routing

Auto-escalation of built-in `surface.*` / `raster.*` jobs is governed by `Features:GpuPacks`:

| Setting | Default | Purpose |
|---|---|---|
| `Features:GpuPacks:Enabled` | `false` | Master switch for GPU packs and STAC discovery |
| `Features:GpuPacks:RasterGpuEnabled` | `false` | Enables built-in raster/surface GPU routing |
| `Features:GpuPacks:RasterGpuWarmPoolAvailable` | `false` | Set `true` only when `gpu_batch_warm_min_vcpus > 0` |
| `Features:GpuPacks:RasterGpuComputeHeavyMinPixels` | `10,000,000` (10 MP) | Warm-pool break-even for Tier 1 (`surface.viewshed`) |
| `Features:GpuPacks:RasterGpuDefaultMinPixels` | `100,000,000` (100 MP) | Warm-pool break-even for Tier 2 (`surface.hillshade`, `raster.zonal-statistics`) |
| `Features:GpuPacks:RasterGpuColdSpotComputeHeavyMinPixels` | `300,000,000` (300 MP) | Cold-start Spot break-even for Tier 1 (~7 min Spot boot) |
| `Features:GpuPacks:RasterGpuColdSpotDefaultMinPixels` | `4,000,000,000` (4 GP) | Cold-start Spot break-even for Tier 2 |
| `Features:GpuPacks:RasterGpuExplicitTierMinPixels` | `1,000,000` (1 MP) | Minimum server-verified pixels for non-admin `computeTier="gpu"` |
| `Features:GpuPacks:RasterGpuMaxTimeoutSeconds` | `1800` | Hard GPU timeout ceiling for built-in raster jobs |
| `Features:GpuPacks:FallbackToNativeWhenGpuBusy` | `true` | Falls back cleanly to `native` CPU when GPU slots are saturated |

> **Important:** Leave `RasterGpuWarmPoolAvailable = false` on scale-to-zero Spot queues (`desiredvCpus = 0`). Empirical Tesla T4 benchmarks show ~418 s cold-boot latency on Spot, so routing sub-100 MP single-op rasters to cold Spot degrades latency relative to native CPU.

## Post-Apply IMDS & Isolation Canary

Run the automated IMDS canary after every Terraform apply or launch-template update to verify host isolation before admitting customer workloads:

```bash
./scripts/verify-gpu-imds-canary.sh \
  --job-queue "<gpu-queue-arn>" \
  --job-definition "<gpu-job-def-arn>"
```

Confirm the canary exits `0` showing:
- `nvidia-smi` succeeds inside `uid 1001:1001`.
- Connections to `169.254.169.254`, `[fd00:ec2::254]`, `169.254.170.2`, `127.0.0.1:51678`, and RDS port `5432` fail closed.
- Persistent `iptables`/`ip6tables` rules survive reboot.

## Weights SHA-256 Rotation

1. Upload the new checkpoint under the bucket's `models/` prefix (for example `models/clay/clay-v1.6.ckpt`) with SSE-S3 or SSE-KMS encryption enabled.
2. Compute the canonical SHA-256 digest (`sha256:<64-lowercase-hex>`).
3. Publish a new `honua.gp-process-release-lock/v2` lock pinning the new `weights.artifactId`, `weights.objectKey`, and `weights.sha256` alongside the immutable `@sha256:` ECR worker image digest.
4. Activate the new release binding using the Honua CLI (`honua gp release activate`) against the staging cell, verify a test job via MCP (`honua_start_process`) or SDK, then promote to production.
5. Retain the prior weights object in S3 until all in-flight jobs pinned to the previous release lock reach a terminal state.

## Spot Capacity Drought Fallback

If AWS Batch reports `CAPACITY:INSUFFICIENT_INSTANCE_CAPACITY` in a region:

1. Verify `gpu_batch_instance_types` includes the diversified pool (`g6.xlarge`, `g5.xlarge`, `g4dn.xlarge`, `g6.2xlarge`, `g5.2xlarge`) with `SPOT_PRICE_CAPACITY_OPTIMIZED`.
2. For built-in raster/surface workloads, verify `Features:GpuPacks:FallbackToNativeWhenGpuBusy = true` and temporarily set `Features:GpuPacks:RasterGpuEnabled = false` so auto-routed jobs execute immediately on native CPU without waiting on Spot allocation.
3. Monitor `honua.gp.gpu.fallback_to_cpu_total` and `honua.gp.gpu.routing_decisions` in OpenTelemetry / CloudWatch.

## Release Rollback

1. Ensure `gp_batch_retain_prior_definitions = true` (default) so prior `name:revision` job definitions remain registered.
2. Reactivate the previous verified `honua.gp-process-release-lock/v2` digest with the Honua CLI (`honua gp release rollback`).
3. Confirm new submissions pin the prior `releaseLockDigest` and `runtimeImageDigest` in job provenance (`honua://jobs/{jobId}/results`).

## Runaway-Spend Kill-Switch & Two-Step Drain

If AWS Budgets alerts fire (`ACTUAL` 80% / 100% or `FORECASTED` 100%) or an abnormal GPU job spike occurs:

1. **Step 1 — Halt new GPU admissions immediately (no Terraform destroy yet):**
   - Set `Features:GpuPacks:Enabled = false` and `Features:GpuPacks:RasterGpuEnabled = false` in runtime configuration to refuse all new GPU pack and GPU raster admissions immediately.
   - Cancel queued/runnable runaway jobs via the Honua CLI (`honua gp jobs cancel <jobId>`) or MCP (`honua_cancel_job`).
2. **Step 2 — Drain active Spot instances before infrastructure teardown:**
   - Wait until the AWS Batch GPU queue shows zero `RUNNABLE`/`STARTING`/`RUNNING` jobs and the compute environment scales back to `desiredvCpus = 0`.
   - Only after draining to zero, toggle `gp_gpu_enabled = false` in Terraform if decommissioning the GPU compute environment.

## Telemetry & Metering

- **OpenTelemetry metrics:**
  - `honua.gp.gpu.compute_seconds` — terminal GPU job wall-clock duration tagged by `process_id`, `gpu_count`, `status`.
  - `honua.gp.gpu.routing_decisions` — raster/surface routing decisions tagged by `process_id`, `selected_runtime`, `routing_reason`.
  - `honua.gp.gpu.fallback_to_cpu_total` — GPU-to-CPU fallback count tagged by `process_id`, `routing_reason`.
- **Tenant usage metering:** `ITenantUsageMeter.RecordGpuCompute(...)` records per-tenant GPU job count and GPU-seconds on every non-replay terminal GPU job transition.
