---
type: runbook
title: "Scale and tune performance"
description: "You'll size the database admission limits, size the per-replica cache, scale Honua horizontally, and tune outbound HTTP resilience."
resource: "honua://capability/caching.output-cache"
---
# Scale and tune performance

You'll size the database admission limits, size the per-replica cache, scale Honua horizontally, and tune outbound HTTP resilience.

**Prerequisites:** A running deployment and access to its environment variables. Confirm effective values at runtime with `GET /api/v1/admin/config` (admin auth).

## Steps

1. Size database admission. Each Honua replica has one query gate shared across the primary and [registered source pools](../../reference/configuration/data-sources/postgis.md). For each PostgreSQL instance, add up the pool maxima that can reach it across all replicas. Reserve room under `max_connections` for listeners, workers, other clients and administration.

   When you set `Deployment__MaxTasks` and `Database__InstanceClass` (or `Database__MaxConnections`), Honua plans for twice the task ceiling, because a rolling deployment briefly runs old and new tasks together. Within 80% of the database limit it reserves one dedicated realtime listener connection for each of those tasks, then divides the remaining budget between two pools per task. The idle floor drops to at most 2, and concurrent queries are capped at the pool size. Automatic sizing refuses startup if that budget cannot support at least one connection per pool; reduce the task ceiling or provide database capacity. Values you set under `Limits__Connections__` still win. Two tasks on `db.t4g.small` get 17 connections per pool. This budget covers those two pools and the listener only: named or rotating data sources, workers, optional geocoding and other database clients require additional capacity planning.

   Honua checks at startup that `MaxConcurrentQueries` is at most `MaxConnectionPoolSize`. For example, if each pool can use 90 connections, you can limit the replica to 80 concurrent queries and leave room for work outside the gate.

   ```bash
   Limits__Connections__MaxConnectionPoolSize=90
   Limits__Connections__MaxConcurrentQueries=80
   Limits__Connections__RequestTimeout=00:02:00
   ```

   Test one change at a time with the same mix of light traffic, bursts and recovery.

   - If Npgsql reports waits for a connection and PostgreSQL has spare capacity, test a larger pool within budget while holding the query limit fixed.
   - If requests queue at the gate while driver waits stay low, compare fixed query limits. When the best limit varies with demand, try `Limits__Connections__AdaptiveConcurrencyEnabled=true` with the same pool size. Set `Limits__Connections__AdaptiveConcurrencyInitialQueries` below the ceiling to allow growth. The controller adjusts the number of admitted queries and leaves the [pool limits](../../reference/configuration/environment-variables.md#admission-and-pooling) unchanged.
   - Compare successful requests per second within your latency target, p95 latency, timeouts and HTTP 503s. Include recovery after bursts. A shorter queue alone does not establish higher throughput.

2. Bound query and tile work. These limits apply across all protocols and are the first lever when large requests saturate the database.

```bash
Limits__Query__MaxRecordCount=5000
Limits__Query__DefaultRecordCount=1000
Limits__Query__QueryTimeout=00:01:00
Limits__Tiles__MaxFeaturesPerTile=50000
Limits__Tiles__TileTimeout=00:00:30
TileOptions__CacheMaxAge=3600
```

3. Size the per-replica cache. Each replica caches metadata and output in its own memory; the CDN is the shared cache.

```bash
Cache__Enabled=true
Cache__DefaultTtlSeconds=300
Cache__MaxEntries=50000
```

4. Scale horizontally. Honua is stateless — add replicas behind the load balancer; no session affinity is needed. Lower the per-replica pool size as you add replicas to respect the sizing rule in step 1. Scaling beyond 1 replica requires the [multi-node topology](kubernetes.md#multi-node-topology) contract, not a single-node PVC install.

```bash
kubectl -n honua scale deployment/honua-honua --replicas=4
```

## Caching layers

| Layer | Surface | Notes |
|---|---|---|
| Edge / CDN | Tiles, public read endpoints | Recommended in production; honor `TileOptions__CacheMaxAge` |
| In-memory | Service/layer metadata, output cache, per replica | Automatic; entries retain their configured TTL; bounded by `Cache__MaxEntries` |
| Npgsql prepared statements | Query plans | Internal; inspect via `GET /api/v1/admin/performance/database/query-cache/statistics` |

Each replica's in-memory cache drops entries at their TTL and evicts entries once it holds `Cache__MaxEntries`. Catalog revision checks refresh metadata across replicas, and output-cache keys include the catalog revision. Other cached values retain their configured TTL.

## Shared state across replicas

- **Durable execution**: PostgreSQL holds shared job queues, execution logs, workflow state, and coordination records. Every participating replica and compatible worker needs access to the shared system database.
- **Output artifacts**: use retained storage accessible to the workers and clients that need the output; a worker's temporary file is insufficient.
- **Catalog consistency**: every configuration change, including a layer or service change, advances one configuration generation in PostgreSQL in the same transaction. Each replica reads it once per `ConfigurationGeneration__PollInterval` (default `00:00:01`, range 50 ms to 60 s) and keys its cached metadata by it, so a change reaches every replica within one interval. Administrative and mutation requests, and anonymous Console share-link, public-item and embed-token resolution, read the current generation before they run, so every such request that starts after a revocation commits is refused on every replica. A replica that cannot read the generation for `ConfigurationGeneration__StaleAfter` (default `00:00:30`) reads it again on every request and answers 503 while the database is unreachable.
- **Caching**: each replica caches metadata and output in memory; the CDN provides the shared edge cache.

Honua uses `ConnectionStrings__DefaultConnection` for the system database. Registered sources use their own connections. Honua does not route queries to a read replica automatically.

## Durable-state capacity and latency

Include job state, execution logs, queued imports, workflow state, and coordination traffic in PostgreSQL capacity planning. Monitor database storage, CPU, active connections, lock waits, and query latency alongside queue depth and worker progress. Keep connection-pool headroom as described in step 1.

When a backlog grows:

1. Identify whether producers, worker failures, polling, database contention, or output storage are limiting progress. Inspect server and worker logs and existing job status before retrying requests.
2. Check database storage and connection headroom, slow queries, and lock waits. Review log and output retention without deleting active job or coordination records.
3. Correct the identified bottleneck through the deployment's managed configuration and infrastructure process. Include shared system state and output artifacts in backup and recovery procedures.
4. Verify that existing jobs resume or reach a terminal outcome and that retained outputs remain retrievable. Confirm recovery with queue depth, worker progress, and database latency.

## Container garbage collection (GC)

Honua Server runs on .NET 11 with **Server GC** and **Dynamic Adaptation To Application Sizes (DATAS)** enabled by default, and the published container images set no `DOTNET_GC*` environment overrides.

Paired Arm64 container benchmarks across the Launch Stack `Small` and `Medium` task shapes (8 complete pairs, 1–100 concurrent virtual users) compared the runtime defaults against disabling DATAS (`DOTNET_GCDynamicAdaptationMode=0`) and capping the managed heap at 60% (`DOTNET_GCHeapHardLimitPercent=3C`, encoded in hexadecimal as required by .NET):

- Runtime defaults achieved the best balance of latency, throughput, and memory with zero errors, OOMs, or restarts (at 100 VU: Small median p95 327 ms / 377 RPS / ~522 MiB RSS; Medium median p95 237 ms / 571 RPS / ~606 MiB RSS).
- Disabling DATAS (`DOTNET_GCDynamicAdaptationMode=0`) increased Medium RSS by ~43% (~870 MiB vs ~606 MiB) with no latency or throughput gain.
- Setting `DOTNET_GCHeapHardLimitPercent=3C` (60%) produced deltas within pair-to-pair noise and did not outperform the runtime defaults.

Collector threads are not pinned to CPUs: the published runtime configuration sets `System.GC.NoAffinitize`. By default Server GC pins one collector thread per heap to the first CPUs available to the process, which under a CPU quota (`docker --cpus`, ECS CPU units) are the host's CPUs 0..n-1. Every Server GC process on the host that keeps pinning on picks the same cores, and a collection can wait there while all request threads are suspended. On a shared 64-core host with a 4-CPU quota and 50 clients this showed as every in-flight request stalling together for 1–3 seconds; with pinning off there were none, at the same throughput. The benchmarks above were run before this setting, with pinning on.

Where the server owns its cores (a dedicated host, `--cpuset-cpus`, or the Kubernetes static CPU manager), `DOTNET_GCNoAffinitize=0` restores pinning. `DOTNET_GCHeapAffinitizeMask` and `DOTNET_GCHeapAffinitizeRanges` have no effect unless pinning is restored that way.

Leave `DOTNET_GCDynamicAdaptationMode` and `DOTNET_GCHeapHardLimitPercent` unset for standard deployments. When a specialized workload requires explicit overrides, set them on the container environment (for example in the ECS task definition). Note that .NET parses `DOTNET_GCHeapHardLimitPercent` in hexadecimal (`3C` = 60%, `4B` = 75%):

```bash
# Optional overrides; leave unset to use the measured defaults
# DOTNET_GCDynamicAdaptationMode=1
# DOTNET_GCHeapHardLimitPercent=4B  # hexadecimal: 0x4B = 75%
```

## Outbound HTTP resilience

Calls to external services (GeoServices REST/GeoServer imports, geocoders, key vaults, webhooks) use Polly retry and circuit-breaker policies defined in `HttpResiliencePolicies` (`src/Honua.Core/Core/Features/Infrastructure/Resilience/HttpResiliencePolicies.cs`), parameterized by `ResiliencePolicyOptions`:

- **`HttpDefaults`**: `MaxRetryAttempts = 3`, `BaseDelay = 500 ms`, `BackoffExponent = 2.0`, `JitterPercentage = 0.2`, `CircuitBreakerFailures = 5`, `CircuitBreakDuration = 30 s`.
- **`FastApiDefaults`**: `MaxRetryAttempts = 2`, `BaseDelay = 200 ms`, `BackoffExponent = 1.5`, `JitterPercentage = 0.15`, `CircuitBreakerFailures = 3`, `CircuitBreakDuration = 15 s`.
- **`SlowServiceDefaults`**: `MaxRetryAttempts = 5`, `BaseDelay = 1 s`, `BackoffExponent = 2.0`, `JitterPercentage = 0.25`, `CircuitBreakerFailures = 8`, `CircuitBreakDuration = 2 min`.

Policies are cached per `serviceType` for circuit-breaker isolation and retry transient failures (`HttpRequestException`, timeout-caused `TaskCanceledException`, `SocketException`, and HTTP `408`, `429`, `500`, `502`, `503`, `504`). GeoServices REST imports register `SlowServiceDefaults` with zero HTTP handler retries so the handler provides only the circuit breaker, while `GeoServicesRestClient` owns retry count, per-attempt timeout, and `Retry-After` handling from the import request. See `ResiliencePolicyOptions` (`src/Honua.Core/Core/Features/Infrastructure/Resilience/ResiliencePolicyOptions.cs`) for field defaults and delay calculation (`GetDelay`).

## 3D scene capacity and scaling

When experimental 3D scene capabilities are enabled, size scene publish budgets and object-storage delivery alongside the database pool and cache limits above:

- **Shared ledger vs per-replica ceilings:** Every replica shares the PostgreSQL scene job ledger (`MaxDeploymentJobs`, `MaxDeploymentInFlightBytes`, `MaxStoredBytes`) while enforcing per-replica CPU/memory concurrency (`MaxRunningJobs`, `MaxAdmittedJobs`, `MaxAdmittedBytes`).
- **Object-origin streaming:** Configure S3-compatible or Azure Blob storage for multi-replica deployments so 3D Tiles and COPC byte-range reads stream directly from object storage without hydrating the full scene tree on each replica. Size local `SceneGeneration__OutputRoot` scratch for active publish jobs (`>= 2.5 × MaxAdmittedBytes + MaxRunningJobs × MaxOutputBytes`) plus any locally hydrated I3S/OpenUSD/gRPC scenes.
- **Monitoring and qualification:** Provision [`docker/monitoring/grafana/dashboards/honua-scene-operations.json`](../../../docker/monitoring/grafana/dashboards/honua-scene-operations.json) and aggregate `honua_scene_stored_bytes` / `honua_scene_stored_scenes` with `max(...) by (state)` across replicas.

See [3D Tiles and scenes capacity guidance](../../reference/protocols/3d-tiles-and-scenes.md#capacity-guidance), [scene limits and usage](../../reference/protocols/3d-tiles-and-scenes.md#scene-limits-and-usage), and [release SLO scenarios and evidence](../../reference/protocols/3d-tiles-and-scenes.md#release-slo-scenarios-and-evidence) for complete single-node and multi-replica baselines, metrics, and SLO verification commands.

## Verify

> Inspect the connection-pool panel in Honua Console's Operate view; the underlying monitoring route is not exposed by the OpenAPI explorer.

Under normal load, check that the queue drains and timeouts stay near zero. During an adaptive trial, follow the current query limit and adjustment count alongside queue wait and lease duration.

## Troubleshoot

- **Timeouts and "connection pool exhausted" logs** — check gate waits and driver waits separately as in step 1. If PostgreSQL is saturated, investigate slow queries and lock waits before admitting more work.
- **Slow spatial queries** — check for sequential scans (`EXPLAIN ANALYZE`), rebuild GiST indexes, and run `ANALYZE` after bulk imports.
- **Latency spikes after deploys despite healthy app metrics** — cold caches; watch `GET /api/v1/metrics/cache` hit rates recover, and consider warming critical tiles via the CDN.
- **Circuit-breaker-open errors on imports** — the external source is failing repeatedly; inspect upstream health and latency rather than disabling retries.

## Next steps

- [Monitor Honua Server](monitoring.md)
- [Deploy on Kubernetes](kubernetes.md)
- [Troubleshoot Honua Server](troubleshooting.md)
