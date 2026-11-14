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

1. Size database admission. Honua gates concurrent queries and pools connections per replica; keep the total under the database's `max_connections` with headroom (`max_connections >= pool_size × replicas + headroom`).

   When you set `Deployment__MaxTasks` and `Database__InstanceClass` (or `Database__MaxConnections`), Honua does this for you: each task's pool maximum becomes 80% of the database limit divided by two pools per task and by the task count, the idle floor drops to 2, and concurrent queries are capped at the pool size. Values you set under `Limits__Connections__` still win. Two tasks on `db.t4g.small` get 36 connections per pool.

```bash
Limits__Connections__MaxConnectionPoolSize=100
Limits__Connections__MaxConcurrentQueries=200
Limits__Connections__RequestTimeout=00:02:00
ConnectionStrings__DefaultConnection="Host=db;Database=honua;Username=honua;Password=secret;Minimum Pool Size=10;Maximum Pool Size=100;Connection Idle Lifetime=300"
```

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

4. Scale horizontally. Honua is stateless — add replicas behind the load balancer; no session affinity is needed. Lower the per-replica pool size as you add replicas to respect the sizing rule in step 1.

```bash
kubectl -n honua scale deployment/honua-server --replicas=4
```

## Caching layers

| Layer | Surface | Notes |
|---|---|---|
| Edge / CDN | Tiles, public read endpoints | Recommended in production; honor `TileOptions__CacheMaxAge` |
| In-memory | Service/layer metadata, output cache, per replica | Automatic; entries retain their configured TTL; bounded by `Cache__MaxEntries` |
| Npgsql prepared statements | Query plans | Internal; inspect via `GET /api/v1/admin/performance/database/query-cache/statistics` |

Each replica's in-memory cache drops entries at their TTL and evicts entries once it holds `Cache__MaxEntries`. An invalidation clears the cache of the replica that made the change; other replicas serve their copy until it expires.

## What multi-node needs

- **Required**: one system database (`ConnectionStrings__DefaultConnection`) shared by every replica. Durable job orchestration (geoprocessing, ETL, tile-cache jobs), queued imports, and workflow runs keep their queue, execution logs, and run state there; those endpoints return `503` without it.
- **Strongly recommended with Redis**: shared temporary-file quotas when `FileStorage` is S3/Azure Blob.
- **Catalog consistency**: each replica caches the metadata catalog in-process for `Cache__MetadataGraphTtlSeconds` (default 10). With Redis configured, a catalog write (publishing a service or layer, changing an access policy) is broadcast on the `<Cache__KeyPrefix>metadata:v2:graph:invalidations` pub/sub channel (`honua:metadata:v2:graph:invalidations` by default) so every replica drops its copy immediately. On AWS Lambda without Redis, each request instead checks the active catalog revision with a one-row database read and reloads the catalog when another instance published, so a new service is visible on the next request. Elsewhere without Redis, other replicas can serve the previous catalog until the TTL expires; set `Cache__MetadataGraphRevalidateOnRead=true` to turn the per-request check on (or `false` to turn it off on Lambda).
- **Not needed**: Redis for caching. Each replica caches metadata and output in its own memory, and the CDN is the shared cache.

A read-replica database connection is not currently supported; all queries use `ConnectionStrings__DefaultConnection`.

## Redis capacity and latency

This applies only to deployments that still configure `ConnectionStrings__Redis`. Durable jobs, queued imports, and workflow state stay in the system database, so Redis holds coordination data only. Size it from observed peak memory, including persistence overhead and failover headroom, and alert before the configured maximum is reached.

When memory is high, confirm `used_memory`, `maxmemory`, `maxmemory_policy`, fragmentation, and the largest key groups with your managed Redis metrics or `redis-cli INFO memory` and `redis-cli --bigkeys` from an approved operations host. Add memory or tune TTLs before the limit is reached. Do not run broad key deletion or `FLUSH*` commands.

For high latency, compare server latency with network round-trip time, CPU, memory pressure, command rate, connection count, and large or blocking commands. Keep Honua and Redis in the same low-latency network, remove noisy or blocking clients, and scale the Redis tier when CPU or bandwidth is saturated. Plain reads do not use Redis.

## Outbound HTTP resilience

Calls to external services (GeoServices REST/GeoServer imports, geocoders, key vaults, webhooks) get automatic retries with exponential backoff and per-service circuit breakers. Three profiles exist — `FastApi`, `Standard`, `SlowService` — plus per-service overrides, all tunable under `HttpResilience__`:

```bash
HttpResilience__SlowService__TimeoutSeconds=300
HttpResilience__ServiceOverrides__geoserver-rest__TimeoutSeconds=240
```

Key knobs per profile/override: `MaxRetryAttempts`, `BaseDelayMs`, `BackoffExponent`, `JitterPercentage`, `CircuitBreakerFailures`, `CircuitBreakDurationSeconds`, `TimeoutSeconds`. Defaults live in `src/Honua.Server/appsettings.HttpResilience.json`. Raise timeouts and retry counts for slow import sources; lower the breaker threshold for flaky webhooks so failures fail fast.

## Verify

> Inspect the connection-pool panel in Honua Console's Operate view; the underlying monitoring route is not exposed by the OpenAPI explorer.

Expected: JSON with pool utilization well below 100% and zero (or near-zero) timeouts under normal load.

## Troubleshoot

- **Timeouts and "connection pool exhausted" logs** — raise `MaxConnectionPoolSize`/`MaxConcurrentQueries` in small steps, or add replicas with a lower per-replica pool; confirm database `max_connections` headroom.
- **Slow spatial queries** — check for sequential scans (`EXPLAIN ANALYZE`), rebuild GiST indexes, and run `ANALYZE` after bulk imports.
- **Latency spikes after deploys despite healthy app metrics** — cold caches; watch `GET /api/v1/metrics/cache` hit rates recover, and consider warming critical tiles via the CDN.
- **Circuit-breaker-open errors on imports** — the external source is failing repeatedly; raise `CircuitBreakDurationSeconds` patience or fix the upstream, rather than disabling retries.

## Next steps

- [Monitor Honua Server](monitoring.md)
- [Deploy on Kubernetes](kubernetes.md)
- [Troubleshoot Honua Server](troubleshooting.md)
