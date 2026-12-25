---
type: guide
title: "Monitor Honua Server"
description: "You'll wire up health probes, Prometheus metrics, OpenTelemetry export, and the pinned alert rules so a degraded deployment pages you before users notice."
resource: "honua://capability/ops.observability"
---
# Monitor Honua Server

You'll wire up health probes, Prometheus metrics, OpenTelemetry export, and the pinned alert rules so a degraded deployment pages you before users notice. For the higher-level operate story - the loop, Console and MCP seats, autonomy ladder, rollback taxonomy, and when Grafana is optional depth - start with [Operating Honua](../operate/README.md). Grafana and Prometheus are optional depth for teams that want an external metrics backend.

**Prerequisites:** A running deployment and the admin password (admin endpoints authenticate with the `X-API-Key` header). A metrics backend (managed Prometheus, self-hosted Prometheus, or any OTLP-compatible stack) is needed for long-retention metrics and deep traces/logs, but the built-in operate status, ops-health, findings, and timeline surfaces do not require Grafana or Prometheus.

## Endpoints

| Endpoint | Auth | Purpose |
|---|---|---|
| `GET /healthz/live` | none | Liveness probe; returns `Healthy` |
| `GET /healthz/ready` | none | Readiness probe; returns `Ready` |
| `GET /metrics` | admin | Native Prometheus text exposition |
| `GET /healthz/deep` | anonymous | Uncached PostgreSQL and serving-catalog probe for an external watchdog |
| `GET /healthz/metrics` | admin | Lightweight health/performance snapshot incl. license state |
| `GET /api/v1/metrics/{health,performance,database,cache,memory,streaming}` | admin | JSON metric snapshots |
| `GET /monitoring/health/production` | admin | Combined health from live request/cache/connection telemetry |
| `GET /monitoring/health/comprehensive` | admin | Sanitized ASP.NET health-check report |
| `GET /monitoring/metrics/{connection-pool,cache,resources,upload-queue,database-resilience}` | admin | Focused operational diagnostics. Here, in `/monitoring/health/production` and in ops-health, `errorRate` is `null` while the server served fewer requests in its serving window (default 5 minutes) than `Observability__OpsFindings__ServingLatencyMinSampleCount` (default 20). Health probes and requests during the warm-up (`Observability__OpsFindings__ServingLatencyWarmUpMinutes`, default 10) do not count. An `errorRate` of 0 means that requests were measured and none failed. |
| `GET /monitoring/alerts` | admin | Current alert conditions from production thresholds |
| `GET /api/v1/admin/observability/{errors,telemetry,events,migrations}` | admin | Error history, tracing status, Operate events, migration state |
| `GET /api/v1/operate/status` | ops-reader or admin | **Server-authoritative aggregated status** — one server-computed verdict, per-domain rollups, and an explicitly sourced SLO posture |

## Readiness probe contract

Use `GET /healthz/ready` for deployment gating, monitoring, and post-rollout synthetic
probes. Point every check that can replace or restart an instance at
`GET /healthz/live`, which returns `200 Healthy` without touching dependencies. That
includes container health checks and, on ECS, the load balancer's target group: ECS
replaces a task that fails its target-group check. With `/healthz/ready` there, a
database outage makes ECS replace healthy tasks over and over.

- **Method and access:** `GET` only (`405 Method Not Allowed` with `Allow: GET` for
  `POST`, `PUT`, `DELETE`, and `PATCH`). Anonymous and tenant-independent.
- **Caching:** Output caching is disabled and every response sends
  `Cache-Control: no-store`. Configure any CDN or proxy in front of the origin not
  to cache `/healthz/ready`.
- **Response semantics:**
  - Ready: HTTP `200`, `text/plain; charset=utf-8`, body `Ready`, no
    `X-Honua-Readiness-Reason` header.
  - Not ready: HTTP `503`, `text/plain; charset=utf-8`, body `Not Ready`, and
    `X-Honua-Readiness-Reason` carrying a typed reason code.
- **Non-sensitive guarantee:** Readiness responses never include exception messages,
  SQL, connection strings, secrets, or stack traces. Diagnostic detail stays in
  server logs.
- **Coalescing and timeout budgets:**
  - Dependency probes (`database`, `cache`) are coalesced across concurrent callers
    with a `1 s` result cache TTL and a `15 s` probe timeout so bursts cannot
    exhaust the database connection pool.
  - Inline startup recovery on Lambda uses a `10 s` budget before returning `503`.
  - Local checks (drain state, startup/migration state, alert heartbeats,
    feature-change event storage, and output-store attestation) run live on every
    request.
- **Target-group and synthetic-probe settings:** Configure ECS target-group health
  checks for HTTP `200` on `/healthz/live` with a timeout of `5 s`–`10 s` and an
  interval of `15 s`–`30 s` (and `>= 2` consecutive failures to mark unhealthy).
  Use `/healthz/ready` in a load balancer only where a failed check takes the
  instance out of rotation without replacing it. Post-rollout synthetic probes
  should require HTTP `200` with body `Ready` and record
  `X-Honua-Readiness-Reason` on non-`200` responses.

| `X-Honua-Readiness-Reason` | Meaning |
| --- | --- |
| `draining` | Instance is draining realtime streams and should stop receiving traffic. |
| `database-startup-degraded` | Database was unreachable during degraded startup; recovery is retrying. |
| `schema-floor` | Database schema is behind this build while degraded startup waits for migrations. |
| `migrations-failed` | Startup migrations failed. |
| `migrations-in-progress` | Startup migrations are currently running. |
| `migrations-not-completed` | Startup migrations have not completed yet. |
| `database-unavailable` | Database connectivity check failed or timed out. |
| `cache-unavailable` | Configured cache health check failed (fallback mode still returns `Ready`). |
| `feature-change-event-storage-unavailable` | Feature-change event store cannot persist events (in-memory fallback still returns `Ready`). |
| `alert-dispatch-stalled` | Alert dispatcher heartbeat is stale. |
| `alert-evaluation-stalled` | Alert evaluator has no active leader or its leader heartbeat is stale. |
| `gp-output-store-attestation-unavailable` | Referenced geoprocessing output store attestation failed. |

## External watchdog probe

Use `/healthz/deep` as the external watchdog's explicit `DEEP_PATH`. Each GET checks
that migrations completed, performs a fresh PostgreSQL health check, and reads the
serving metadata graph. An empty catalog is valid. A successful probe returns plain
text `Ready` with status 200; an unavailable dependency, incomplete migration, or
exhausted five-second budget returns `Not Ready` with status 503. Exception details
stay in server logs. The probe is anonymous, independent of tenant selection, and
accepts GET only.

The origin disables output caching and sends `Cache-Control: no-store`. Configure
CloudFront to disable caching for this path too, so a previous success cannot hide
an outage. Keep the watchdog's narrow WAF probe exception and its per-stack secret
header on the intended origin; never forward that secret through redirects. Use the
existing shallow readiness route for frequent load-balancer checks. The deeper
probe performs dependency work on every request.

An origin test does not qualify the deployed watchdog. Before activation, the
infrastructure owner must prove the uncached route through CloudFront, failure and
recovery reporting, and the independent notification path on the Launch Stack.

### Qualification faults

Qualification gate stacks prove recovery behind a load balancer that still sees
healthy targets. They set `Qualification__Fault` (configuration key
`Qualification:Fault`); customer installs never carry it, and without it nothing
changes. Any other value stops startup with an error naming the setting.

| Value | `/healthz/live`, `/healthz/ready` | `/healthz/deep` | Other routes |
| --- | --- | --- | --- |
| `ServeErrors` | normal | normal | 500 |
| `Wedged:<token>` | normal | 503 | 503 |

Fault responses carry `X-Honua-Qualification-Fault`. `ServeErrors` models a bad
release that starts but serves errors: only the deployment alarms can see it, and
rolling back removes the setting. `Wedged` is one-shot on ECS Fargate. The token
(8 to 64 letters, digits or hyphens, new for each gate run) is recorded in the
shared database with the first task's ECS deployment ID for the lifetime of that
qualification database. All tasks in that
deployment wedge. Tasks created by the watchdog's rolling restart belong to a new
deployment and serve normally. The gate task role needs `ecs:DescribeTasks` on
tasks in its cluster. If the database or ECS deployment ID is unavailable within
the two-second startup check, the server serves normally.

## Which replica answered (`Honua-Instance`)

Every response carries a `Honua-Instance` header naming the server instance that produced it, so behind an ALB, a Kubernetes Service, or a Lambda alias you can tell replicas apart and prove that a second instance sees what the first one published. The id is resolved once at startup (and logged with event id `4059`), stays fixed for the life of the process, and comes from the first of these sources that is present: the operator-set `Server__InstanceId` (`Server:InstanceId`), the Lambda execution environment (`AWS_LAMBDA_LOG_STREAM_NAME`), the ECS task id (the task ARN suffix, parsed from `ECS_CONTAINER_METADATA_URI_V4` without calling the metadata endpoint), `HOSTNAME` (the pod name on Kubernetes), the machine name, and finally a random per-process id. Values are limited to letters, digits and `-_.:/[]$`, at most 128 characters; nothing secret is read. Admins also see the id, its `source`, and `startedAt` in the `instance` block of `GET /api/v1/admin/version` and in the `instanceId` detail of the `admin.server.status` operation. Set `Server__InstanceId` yourself when several processes share a hostname. A CDN or other shared cache in front of Honua can replay a stored response with the header of the instance that first produced it, so read the header from uncached requests.

## Aggregated operational status

Instead of stitching the endpoints above and inventing your own "is the system healthy" verdict, call the one aggregated surface:

> Call `GET /api/v1/operate/status`; Console/Operate routes are not exposed by the OpenAPI explorer. Honua Console's **Operate → Health** view shows the related operational snapshot from `GET /api/v1/admin/observability/ops-health` (and its history from `/api/v1/admin/observability/ops-health/history`).

It returns a server-computed `status` (`healthy` / `degraded` / `unhealthy`) with the machine-readable `reasons` that drove it, per-domain rollups (`deploys`, `jobs`, `alerts`, `migrations`, `findings`, `telemetryBackends`) each carrying a `source` hint you can drill down to, and a `schemaVersion` + `generatedAt` so a consumer can version its parsing. The verdict rules are fixed and documented server-side: the health-check roll-up being `Unhealthy` ⇒ `unhealthy`; the roll-up being `Degraded`, a `Critical` finding, a deploy parked in manual intervention, dead-lettered alerts, or an impaired dispatcher ⇒ `degraded`; otherwise `healthy`.

Honua Console's Operate views read the same server-owned APIs described here.

### Platform SLO versus the node-local retained tail

You may configure an intended availability target and horizon:

```bash
Slo__Availability__Target=0.995          # operator intent; not itself a platform observation
Slo__Availability__RollingWindowSeconds=300
```

`slo.configured` remains `false` until a distributed, all-request, in-band-aware query source exists.
The server does not compute platform availability, burn rate, or error budget from its in-process
reservoir. Instead, `slo.nodeLocalRetainedTail` names that reservoir honestly as `replica-local`, marks
`isPlatformSli: false`, and exposes its configured capacity, retained population, samples overwritten
since reset, actual oldest/newest retained ages, a success ratio that counts only server errors (5xx, in-band ones included), and reset behavior. A
rolling replacement resets that diagnostic on one replica; it never changes the platform verdict.

### Read-only ops credential

Provision an ops-reader credential so a status dashboard or copilot can read the ops posture without holding a key that could `POST /rollback`. Mint an admin API key scoped to the `ops:read` grant (distinct from `admin:read`, which can also read the broader admin surfaces):

With a full-admin credential, `POST /api/v1/admin/api-keys` with `{"name":"ops-dashboard","permissions":["ops:read"]}` — see [Authenticate clients](../secure/authentication.md#2-create-scoped-api-keys-for-automation) for the call.

The returned key authorizes the read-only ops surfaces — `GET /api/v1/operate/status`, `GET /api/v1/admin/observability/{ops-health,findings}`, and `GET /api/v1/admin/observability/alerts` (mapped only when the experimental `Capabilities:Experimental:alerts.geofence:Enabled=true` is set; otherwise every `/api/v1/admin/observability/alerts*` route returns `404` for every credential, and `GET /api/v1/operate/status` reports `domains.alerts.enabled: false`, whatever `Alerts:Ops:Enabled` says) — but is rejected with a `403` on every mutating ops operation (deploy rollback/promote/submit, `findings/{id}/propose`, alert `acknowledge`/`suppress`/`resolve`) and on non-ops admin surfaces such as key management. Full-admin keys and client-certificate admins are unaffected.

## Steps

1. Point the scrape at the right path and give it an admin credential. Metrics are always exported; the endpoint is mapped at `Observability__Prometheus__Path` and requires the `Admin` policy. Tracing is on by default (`Tracing__Enabled`) and exports once `OTEL_EXPORTER_OTLP_ENDPOINT` is set. The exporter uses gRPC; for a collector that accepts only HTTP, set `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`. The collector status that the server reports is checked over the same protocol.

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317
Observability__Prometheus__Path=/metrics
```

2. Point your scraper or collector at the server. `/metrics` requires admin authorization, so the scraper must send the key in the `X-API-Key` header or as `Authorization: ApiKey <key>`. Use the second form for scrapers that can set only the `Authorization` header, such as a Prometheus Operator ServiceMonitor. Use a read-only `admin:read` key (minted as in step 5), not the bootstrap admin password, because an in-cluster scrape sends it over plain HTTP. Keep the key in a Secret:

```yaml
endpoints:
  - port: http
    path: /metrics
    authorization:
      type: ApiKey
      credentials:
        name: honua-metrics-scrape
        key: api-key
```

A plain Prometheus `scrape_config` takes the same `authorization` block (`type: ApiKey` plus `credentials_file`). On `/metrics` and the Admin API, `Authorization: Bearer` does not carry an API key. For OTLP export instead of scraping, set the standard `OTEL_*` variables (for example `OTEL_EXPORTER_OTLP_ENDPOINT`) and metrics, traces and logs flow to your collector.

A raster worker (`honua-worker-gdal`) serves no HTTP endpoint, so there is nothing to scrape. Set the same `OTEL_EXPORTER_OTLP_ENDPOINT` on the worker and it pushes its metrics and traces to your collector. Without a collector, Prometheus can receive the metrics itself: start it with `--web.enable-otlp-receiver`, as the bundled compose file does, and give the worker these settings. Prometheus stores no traces, so tracing is off here:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://prometheus:9090/api/v1/otlp
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
Tracing__Enabled=false
```

[Raster execution telemetry](../../reference/raster-execution-telemetry.md) lists the series, their labels and what they never contain.

> Verify the configured Prometheus target is **UP** and inspect the scraped `honua_*` series; `/metrics` is a scraper endpoint, not an OpenAPI-explorer operation.

3. Load the pinned alert rules. The canonical PromQL ruleset is [`honua-core.yaml`](../../../docker/monitoring/alerting/rules/honua-core.yaml); collector overlays for managed backends are at [`aws/collector-overlay.yaml`](../../../docker/monitoring/alerting/aws/collector-overlay.yaml) and [`azure/collector-overlay.yaml`](../../../docker/monitoring/alerting/azure/collector-overlay.yaml). On Amazon Managed Prometheus:

```bash
aws amp put-rule-groups-namespace \
  --workspace-id "$AMP_WORKSPACE_ID" \
  --name honua-core \
  --data fileb://docker/monitoring/alerting/rules/honua-core.yaml
```

On Azure Monitor managed Prometheus, define rule-group resources (ARM/Bicep/Terraform) using the same expressions and route notifications through Action Groups.

4. (Self-hosted option) Deploy `kube-prometheus-stack` and import the bundled assets: the Grafana dashboard at [`docker/monitoring/grafana/dashboards/honua-overview.json`](../../../docker/monitoring/grafana/dashboards/honua-overview.json) and alert rules at [`docker/monitoring/prometheus/alerts.yml`](../../../docker/monitoring/prometheus/alerts.yml). A broader standalone ruleset is in [`examples/prometheus-alerts.yml`](examples/prometheus-alerts.yml), and [`examples/production-monitoring.json`](examples/production-monitoring.json) is a baseline app configuration for monitoring, resilience, and rate-limit thresholds.

```bash
helm install monitoring prometheus-community/kube-prometheus-stack --namespace monitoring --create-namespace
```

The standalone error-rate alerts aggregate protocol, operation, and status dimensions within each Prometheus `job`/`instance` before dividing error envelopes by serving requests. This keeps the two different instrument label sets compatible and prevents healthy instances from masking an instance outage. Validate the complete standalone ruleset and its firing thresholds from the repository root:

```bash
cd docs/guides/deploy/examples
promtool test rules prometheus-alerts.test.yml
```

For availability budgets, the [SLO metric contract](https://github.com/honua-io/honua-server/blob/trunk/eng/telemetry/slo-metric-contract.v1.json) counts in-band errors plus out-of-band logical 5xx errors. Logical error codes are independent of HTTP transport status: a GeoServices logical 500 returned over HTTP 200 must count once. Union the two selectors before aggregation so either error class remains visible when the other is absent.

5. (Optional one-command Docker depth) For local or single-node deployments that also need Grafana and Prometheus, bring up the curated bundle - provisioned datasource plus the Serving, GP/Jobs, and Ops/Alerts dashboards - against a running server.

First mint the scrape credential. `/metrics` is served under the `Admin` policy and a scrape is a `GET`, so the narrowest credential that can read it is an API key with the read-only `admin:read` grant - not the admin password. With a full-admin credential, `POST /api/v1/admin/api-keys` with `{"name":"prometheus-scrape","permissions":["admin:read"]}` (see [Authenticate clients](../secure/authentication.md#2-create-scoped-api-keys-for-automation)), then write the returned `data.key` into a file that only you can read:

```bash
umask 077
printf '%s' "$HONUA_SCRAPE_KEY" > ./honua-scrape-key
```

Then start the bundle. Both variables are required; the bundle refuses to start without them, and published ports bind to loopback unless you set `HONUA_BIND_ADDRESS`:

```bash
export HONUA_MONITORING_GRAFANA_PASSWORD='<a password you choose>'
export HONUA_METRICS_SCRAPE_KEY_FILE="$PWD/honua-scrape-key"
docker compose -f docker/monitoring/compose.yml up -d
# Grafana http://127.0.0.1:3000 (user admin), Prometheus http://127.0.0.1:9090
```

Prometheus sends the mounted key in the `X-API-Key` header; the key file is mounted read-only and never stored in the scrape config. Edit [`docker/monitoring/prometheus/prometheus.yml`](../../../docker/monitoring/prometheus/prometheus.yml) to change the scrape target, and see [`docker/monitoring/README.md`](../../../docker/monitoring/README.md) for details.

## Verify

> Open `http://localhost:8080/healthz/live` in a browser and expect `Healthy`; then open Honua Console's **Operate → Health** view and confirm the production-health rollup is healthy.

Expected: `Healthy` followed by a JSON health snapshot with status fields.

## What to watch

- **Request health**: error rate and p95 latency from `/metrics` — these same signals gate automatic deploy rollback (see [Upgrade and roll back](upgrade-and-rollback.md)).
- **Connection pool**: `GET /monitoring/metrics/connection-pool` for utilization, failures, and timeouts; tune with [Scale and tune performance](scaling-and-performance.md).
- **Jobs and workflows**: durable job history at `GET /api/v1/admin/jobs`, per-job logs at `/api/v1/admin/jobs/{jobId}/logs`, the estimate and actual resource use of a raster job under `rasterExecution` in `GET /api/v1/admin/jobs/{jobId}`, and the Operate event timeline at `GET /api/v1/admin/observability/events?kind=job`. Workflow runs are covered in [Automate workflows](../query-analyze/automate-workflows.md).
- **License state**: surfaced under `license` in `/healthz/metrics` and `/monitoring/health/production`.

## Troubleshoot

- **`/metrics` returns 401 or 403** — the endpoint requires the `Admin` policy. A `401` means the scrape sent no credential: add the `X-API-Key` header (or an OIDC bearer token). A `403` means the credential is not an admin one. Scrape it with an admin credential, or keep it on an interface Prometheus can reach and your users cannot.
- **`/metrics` returns 404** — the path was moved with `Observability__Prometheus__Path`, or no meter provider is registered (the server logs that it skipped mapping the endpoint).
- **No traces in your backend** — set `OTEL_EXPORTER_OTLP_ENDPOINT`, and check `Tracing__Enabled` has not been turned off; confirm status via `GET /api/v1/admin/observability/telemetry`.
- **No `raster_*` series** — `raster_execution_queue_age` comes from the server's `/metrics`; every other raster series comes from a worker. Set `OTEL_EXPORTER_OTLP_ENDPOINT` on the worker, not only on the server.
- **`/healthz/ready` flaps** — usually database connectivity; check `GET /monitoring/health/comprehensive` for the failing dependency. Readiness checks include migrations, PostgreSQL connectivity, the per-replica cache, and feature-change storage. Inspect server logs for the named failing check; a healthy cache alone does not prove durable shared-state availability.

## Next steps

- [Operating Honua](../operate/README.md)
- [Scale and tune performance](scaling-and-performance.md)
- [Troubleshoot Honua Server](troubleshooting.md)
- [Upgrade and roll back](upgrade-and-rollback.md)
