---
type: reference
title: "Raster execution telemetry"
description: "Metrics, traces and the per-job summary of raster work: where each series comes from, its labels, the failure classes, and what telemetry never contains."
resource: "honua://capability/process.geoprocessing"
---
# Raster execution telemetry

Every raster job a native worker runs produces one summary. The worker stores it on the job,
records metrics from it, and describes it in a trace span.

## Where it goes

| Output | Source | How to read it |
| --- | --- | --- |
| Job summary | Worker and server control plane, stored with the job | `rasterExecution` in `GET /api/v1/admin/jobs/{jobId}`, under the same access rules as the rest of the job |
| `raster_execution_queue_age`, `raster_batch_*` | Server | The server's `/metrics` |
| Every other `raster_*` series | Long-running worker | Pushed over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set on the worker |
| `raster.execution.run` span | Any worker | Pushed over OTLP; linked to the trace of the request that submitted the job. Its parent, `honua.controlplane.execution.run`, covers every job kind |

A worker that runs one assigned job and exits exports traces only. Its counters would each
appear once and never increase, so no rate could be computed from them.

[Monitor Honua](../guides/deploy/monitoring.md) shows the settings.

## Metrics

| Series | Kind | Labels | Meaning |
| --- | --- | --- | --- |
| `raster_execution_queue_age` | gauge | `placement`, `backend_family` | Seconds the oldest waiting job has been ready to run; `0` when none waits |
| `raster_execution_phase_duration` | histogram | `placement`, `phase`, `outcome` | Seconds per phase: `queue`, `start`, `run`, `publish`, `register` |
| `raster_execution_admission_rejections_total` | counter | `placement`, `admission`, `outcome` | Attempts the worker refused to run |
| `raster_execution_failures_total` | counter | `placement`, `failure_class` | Failed attempts by what ended them |
| `raster_execution_estimated_cells_total`, `raster_execution_actual_cells_total` | counter | `placement`, `backend_family` | Input cells expected, and in the rasters opened |
| `raster_execution_estimated_bytes_total`, `raster_execution_actual_bytes_total` | counter | `placement`, `backend_family` | The same for decoded input bytes |
| `raster_artifact_io_bytes_total`, `raster_artifact_io_requests_total` | counter | `placement`, `io_operation`, `outcome` | Artifact-store traffic |
| `raster_artifact_io_duration` | histogram | `placement`, `io_operation`, `outcome` | Seconds one attempt spent on artifact-store operations |
| `raster_artifact_cache_operations_total` | counter | `placement`, `cache_result`, `outcome` | Artifact reads by cache result. The worker has no artifact cache, so every read is `bypass` |
| `raster_artifact_size_bytes` | histogram | `placement`, `backend_family`, `outcome` | Output bytes per attempt |
| `raster_worker_peak_rss`, `raster_worker_peak_scratch` | histogram | `placement`, `backend_family`, `outcome` | Peak resident memory of the largest native tool process, and peak scratch use, per attempt |
| `raster_worker_scratch_available_ratio` | gauge | none | Free share of the scratch volume, from 0 to 1 |
| `raster_batch_requested_vcpus`, `raster_batch_requested_memory`, `raster_batch_requested_gpus` | histogram | `placement`, `backend_family`, `pricing_model`, `batch_status`, `outcome` | Requested AWS Batch vCPUs, memory bytes, and GPUs per submitted attempt |
| `raster_batch_attempts_total` | counter | `placement`, `backend_family`, `pricing_model`, `batch_status`, `outcome` | AWS Batch raster execution attempts submitted |
| `raster_batch_status_transitions_total` | counter | `placement`, `backend_family`, `pricing_model`, `batch_status`, `outcome` | AWS Batch raster job status transitions observed by the reconciler |
| `raster_batch_estimated_cost_total` | counter | `placement`, `backend_family`, `pricing_model`, `batch_status`, `outcome` | Approximate attributable AWS Batch raster compute cost (allocation estimate, not invoice billing) |

`placement` is `local` or `batch`. The native worker also runs vector and point-cloud jobs, and
these series count them too.

## Job summary

`estimate` holds what the request implied: sources, bands, input and output cells, decoded
bytes, zones and expected scratch. When the request declares no grid, the opened input
supplies the value and `usesMeasuredInput` is `true`.

`sourceCount` counts the declared sources, or the inputs the worker opened when none are declared.
It is `0` when the worker saw neither.

`actual` holds what was measured: cells and bytes, artifact-store requests, failures and
seconds, peak memory and scratch, and the seconds of each phase.

`batch` holds AWS Batch requested resources (`requestedVcpus`, `requestedMemoryBytes`,
`requestedGpuCount`, `requestedScratchBytes`), observed attempts and status, observed run
seconds, and an explicitly approximate allocation cost (`estimatedCost`, `currencyCode`,
`pricingModel`, `pricingVersion`, `pricedAt`) computed from `ControlPlane:AwsBatch:Pricing`
rates. `estimatedCost` is an operator budget estimate and is not cloud invoice reconciliation.

A missing value was not observed. It never stands for zero. These are not observed today:

- Reads that the native tools make from remote storage themselves.
- Peak memory of a tool that runs in its own container.
- Queue time of a retried attempt.
- The output grid of a job that works zone by zone.

Memory and scratch are sampled while a tool runs, so a short spike can be missed.

## Failure classes

| `failureClass` | Ended by |
| --- | --- |
| `scratch-capacity` | The scratch volume was full |
| `memory-capacity` | A tool ran out of memory or was killed |
| `time-limit` | A tool, or the whole job, ran past its time limit |
| `artifact-storage` | The artifact store refused or failed an operation, or a tool could not read a remote raster |
| `algorithm` | A native tool reported an error |
| `input` | The request or its data was invalid |
| `other` | Anything else |

`reasonCode` gives a fixed short code next to the class. A job that was cancelled, or that its
worker stopped for a shutdown, has the outcome `cancelled` and no failure class. A job that the
worker does not support, or whose stored input fails its check, has the outcome `refused`, a
reason code and no failure class. While an AWS Batch job is non-terminal and no worker summary
has been written yet, the server maintains a provisional summary with a `batch-*` reason code,
no failure class, and outcome `in-progress` (or `unknown` if the provider status cannot be
classified); if the job reaches a terminal state without a worker summary, the server updates
that provisional summary to `succeeded`, `failed`, or `cancelled`.

## Labels and privacy

- Every label name and value comes from a fixed list in the product.
- Labels, the raster span and the summary never carry job ids, object keys, bucket or store names, URLs,
  user or tenant names, dataset or layer names, process parameters, or error text.
- Error text is read only to choose a reason code. It is then dropped from telemetry.
- The worker exports no logs, because its logs can contain tool arguments and object keys.
- A trace link carries the trace context of the submitting request (trace id, span id and trace
  state) and nothing else about it.
