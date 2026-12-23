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
- **Cadence:** background worker polls every 5 seconds; a database lease (`ops-heartbeat:<stackName>`)
  limits emission to at most one publish per 60-second window across all replicas
- **Bounds:** at most 11 metric datums per `PutMetricData` call (8 core health datums plus 3 optional alert-delivery tracker datums); 10-second timeout; `MaxErrorRetry = 0`;
  failed metric queries omit the affected datums and publish failures are logged without interrupting request serving
- **Off switches:** leaving `Observability:Heartbeat:StackName` unset disables heartbeat publishing completely;
  setting `Observability:Heartbeat:HealthMetricsEnabled` to `false` (default `true`, read at startup; restart required)
  omits the health-metric sampler so only the legacy `Heartbeat` datum is emitted

## Metrics

| Metric name | Value | Omission rule | Purpose |
| --- | --- | --- | --- |
| `Heartbeat` | `1` when ready | Omitted when host readiness check returns not ready | Confirms at least one ready replica is alive |
| `ReadinessHealthy` | `1` ready, `0` not ready | Always emitted | Detects sustained loss of readiness even while traffic is quiet |
| `MigrationFailed` | `1` failed, `0` otherwise | Omitted when `MigrationState` is not registered | Detects failed startup/runtime database migrations |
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
