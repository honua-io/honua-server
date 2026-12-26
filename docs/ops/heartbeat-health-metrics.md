---
type: reference
title: "Operations heartbeat health metrics"
description: "Stable contract for bounded server health metrics published via PutMetricData in Honua/Operations."
---
# Operations Heartbeat Health Metrics Contract

Honua Server emits its operations heartbeat and bounded subsystem health metrics
directly through `IOpsHeartbeatPublisher` / `AwsOpsHeartbeatPublisher`
(`PutMetricData` in namespace `Honua/Operations`). It does not use log-derived
metrics, metric filters, or a sidecar.

## Common Envelope

- **Namespace:** `Honua/Operations`
- **Dimension:** `StackName` (single dimension; no high-cardinality tags, no secrets, tokens, or PII)
- **Unit:** `Count`
- **Cadence:** background worker polls every 5 seconds. Database leases limit emission to one publish per
  60-second window that speaks for the stack: from a ready replica, or, when none is ready, from one that is not.
  The two have separate leases, so a replica that is not ready never holds up the heartbeat of a ready one
- **Without the database:** replicas cannot take turns, so each replica that is not ready publishes its own
  state at most once every 30 seconds
- **Bounds:** at most 12 metric datums per `PutMetricData` call (9 core health datums plus 3 optional alert-delivery tracker datums); 10-second timeout; `MaxErrorRetry = 0`;
  failed metric queries omit the affected datums and publish failures are logged without interrupting request serving
- **Off switches:** leaving `Observability:Heartbeat:StackName` unset disables heartbeat publishing completely;
  setting `Observability:Heartbeat:HealthMetricsEnabled` to `false` (default `true`, read at startup; restart required)
  omits the health-metric sampler so only the legacy `Heartbeat` datum is emitted

A replica that is not ready while another one speaks for the stack publishes only what the other cannot see, at most
once every 30 seconds: `MigrationFailed` when its own migrations failed, `TaskNotReady` once it has stayed not ready for
3 minutes (along with a warning log naming the host and readiness reason), and the outcomes of its own alert
deliveries. The stack counts as ready for 90 seconds after the last report of a ready replica, so `ReadinessHealthy`
turns `0` about 90 seconds after the last ready replica stops being ready. When the database is unavailable, it
turns `0` as soon as a replica finds itself not ready.

## Metrics

| Metric name | Value | Omission rule | Purpose |
| --- | --- | --- | --- |
| `Heartbeat` | `1` when ready | Omitted when host readiness check returns not ready | Confirms at least one ready replica is alive |
| `ReadinessHealthy` | `1` a replica is ready; `0` no replica is ready, or this replica is not ready and cannot reach the database to look for others | Omitted by a replica that is not ready while another one is; not emitted by a replica that is ready but cannot take its lease | Detects sustained loss of readiness, including a database outage, even while traffic is quiet |
| `MigrationFailed` | `1` failed, `0` otherwise | Omitted when `MigrationState` is not registered | Detects failed startup/runtime database migrations |
| `TaskNotReady` | `1` when a task stays not ready for at least 3 minutes beside a ready task | Omitted before the 3-minute threshold, by ready tasks, and when reporting stack-wide `ReadinessHealthy=0` | Flags degraded capacity or a stuck rollout without triggering the `ReadinessHealthy` alarm |
| `AlertDeliveryDegraded` | `1` degraded, `0` healthy | Omitted when alert dispatcher is disabled or no observation exists yet (unless poll is failing or dispatcher is stopped) | Signals poll failure, stopped dispatcher, or backlog/dead-letter threshold breach |
| `AlertDeliveryFailedCount` | Dead-lettered count (`>= 0`) | Omitted when alert dispatcher is disabled or backlog unavailable | Tracks dead-lettered alert deliveries |
| `FailedJobsCount` | Failed jobs in last 24h (`>= 0`) | Omitted when job store is unavailable, query fails, or 3s sub-timeout expires | Detects background job failures after rollout (bounded by `QueryRecentFailedJobsAsync` 7-day `CreatedFrom` window and 2,000-row scan cap) |
| `QueueBacklogDepth` | Active jobs (`>= 0`) | Omitted when job store is unavailable, query fails, or 3s sub-timeout expires | Tracks queued/provisioning/running job backlog |
| `SelfCheckFailures` | Warning/Critical self-check findings (`>= 0`) | Omitted before the first completed self-check evaluation | Tracks failing periodic self-checks (`Info` release notices excluded) |

## Alarm Compatibility

Companion installer alarms consume these exact metric names, namespace, and
`StackName` dimension. All seven health-metric alarms treat missing data as
`notBreaching` so older server images that publish only `Heartbeat` cannot hold
an alarm in `ALARM`.
