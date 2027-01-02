---
type: runbook
title: "Troubleshoot Honua Server"
description: "You'll diagnose the most common operational failures by symptom and apply the verified fix."
---
# Troubleshoot Honua Server

You'll diagnose the most common operational failures by symptom and apply the verified fix.

**Prerequisites:** Access to server logs and the admin password (admin endpoints authenticate with the `X-API-Key` header).

## Quick triage

> Open `http://localhost:8080/healthz/live`, `http://localhost:8080/healthz/ready` in a browser.

Expected: `Healthy` and `Ready`. If either fails, start with the startup or database tables below. Admin-only diagnostics: `GET /monitoring/health/production`, `GET /monitoring/health/comprehensive`, `GET /api/v1/admin/observability/errors`.

A single-node deployment whose feature-change events run in node-local in-memory mode still reports `Ready` (a startup warning notes this). Every readiness probe requires a successful write/read/delete round-trip against the in-process cache.

## Startup

| Symptom | Diagnosis | Fix |
|---|---|---|
| Exits at once on x64 with no Honua log line, or `honua-cpu-preflight` reports missing CPU features | The CPU or the VM's CPU model lacks x86-64-v2, which .NET 11 releases (2026.1 and later) require | See [CPU baseline (x86-64-v2)](#cpu-baseline-x86-64-v2) |
| Startup refuses managed key custody | Verify the [provider settings](configuration.md#managed-wrapping-keys), distinct key IDs, key access under the workload identity, and retention of the historical keys needed to read the database. |
| Refuses to start, log mentions dev auth | `HONUA_DEV_AUTH=true` in a Production environment | Remove `HONUA_DEV_AUTH`; the bypass only works in `ASPNETCORE_ENVIRONMENT=Test` |
| Exits with an options-validation error naming a `Limits` or `ControlPlane` setting | Out-of-range or malformed env value (validated at startup) | Correct the named variable; compare against [.env.example](../../../.env.example) |
| Container restart loop, log shows migration failure | Database migration failed at startup | Fix DB connectivity/permissions; check `GET /api/v1/admin/observability/migrations` once up. `HONUA_SKIP_MIGRATIONS=true` defers (does not fix) the migration |
| Exits with "ConnectionStrings__DefaultConnection is required" | `ConnectionStrings__DefaultConnection` missing outside Development and Test | Set it to the PostgreSQL connection string. Every setting startup requires is in [Production startup requirements](../../reference/configuration/environment-variables.md#production-startup-requirements) |
| Exits with "Jobs:RequireDurableStore is enabled, but the durable job store is unavailable" | You required durable jobs and `ConnectionStrings__DefaultConnection` is not set | Set it to the PostgreSQL system database, or clear `Jobs__RequireDurableStore` |

## CPU baseline (x86-64-v2)

Honua Server releases built on .NET 11 (2026.1 and later) need an **x86-64-v2** CPU on x64:
CMPXCHG16B, LAHF/SAHF, POPCNT, SSE3, SSSE3, SSE4.1 and SSE4.2. The runtime refuses to start
without them, before Honua writes a log line. Earlier evaluation builds on .NET 10 run on any x64 CPU.
Arm64 hosts are not affected.

Every server CPU since about 2009 qualifies. Virtual machines are the usual problem: a generic
CPU model (QEMU/KVM `qemu64` or `kvm64`, older Proxmox defaults) hides these features from the
guest even on modern hardware.

Check before you install or upgrade, where the server will run. The script ships in the source
release as `scripts/operations/check-cpu-baseline.sh` and uses only `sh`, `sed`, `head` and
`uname`. A container sees its host's CPU, so you can also run it in any small image that has a
shell (`busybox`, or one from your own registry). The Honua images are chiseled and have no shell:

```bash
sh scripts/operations/check-cpu-baseline.sh                       # on the host
docker run --rm -i busybox sh -s < scripts/operations/check-cpu-baseline.sh
kubectl run honua-cpu-check --rm -i --restart=Never --image=busybox \
  --command -- sh -s < scripts/operations/check-cpu-baseline.sh   # on one cluster node
```

No output means the baseline is met. Otherwise it names the missing features. By default it
only warns; `HONUA_CPU_PREFLIGHT=enforce` makes it exit 3 (for scripted installs), and
`HONUA_CPU_PREFLIGHT=off` skips it. In a container, pass it with `-e` (Docker) or `--env`
(`kubectl run`). `kubectl run` checks the one node the scheduler picks: repeat it per node
pool, pinning each run with `--overrides='{"spec":{"nodeSelector":{...}}}'`.

To fix a VM, present the host CPU or an x86-64-v2 model to the guest, then restart the VM:

| Hypervisor | Setting |
|---|---|
| libvirt / KVM | `<cpu mode='host-passthrough'/>`, or a named model such as `Nehalem` or newer |
| Proxmox VE | CPU type `host` or `x86-64-v2-AES` |
| QEMU | `-cpu host`, or `-cpu Nehalem` or newer (not `qemu64` / `kvm64`) |

Host passthrough can limit live migration between hosts with different CPUs; a named model
keeps migration working. Physical hardware without x86-64-v2 cannot run 2026.1 or later; move
the server to a newer host or an arm64 host.

## License failure mode

Declare `Licensing__Edition=Pro` or `Enterprise` on paid servers and native
workers. A missing, invalid or expired license stops startup before serving
requests, exits non-zero, and never falls back to Community. Community requires
no license; `Licensing__Edition=Community` ignores license sources.

Outside the Development environment the server writes a startup refusal as one JSON line. The text is the
`@mt` value and `EventKind` is `startup.refusal`. An error the server did not expect has
`EventKind` `server.unhandled_error`, the exception in `@x`, and also exits with code 1; the server writes no
crash dump for it.

These are the exact license errors:

```text
Honua Pro startup refused: license missing. Install a valid Pro license in the configured licensing source and restart. Community fallback is disabled.
Honua Pro startup refused: license invalid. Install a valid Pro license in the configured licensing source and restart. Community fallback is disabled.
Honua Pro startup refused: license expired. Install a valid Pro license in the configured licensing source and restart. Community fallback is disabled.
Honua Enterprise startup refused: license missing. Install a valid Enterprise license in the configured licensing source and restart. Community fallback is disabled.
Honua Enterprise startup refused: license invalid. Install a valid Enterprise license in the configured licensing source and restart. Community fallback is disabled.
Honua Enterprise startup refused: license expired. Install a valid Enterprise license in the configured licensing source and restart. Community fallback is disabled.
```

| State | Operator remedy |
|---|---|
| Missing | Supply the purchased tier's signed license at the configured path or secret source; check mount availability and read permissions, then restart. |
| Invalid | Replace the malformed, untrusted, incorrectly signed or wrong-tier license with a valid license; verify trusted public-key configuration, then restart. Do not paste license contents or keys into logs or tickets. |
| Expired at startup | Renew the authoritative license and restart. |
| Expired while running | Reads, exports and other data operations stop. In-flight jobs are cancelled and recorded as failed with reason `license expired`; partial artifacts/downloads are removed from completion results or marked incomplete. Renew, inspect failed jobs, and submit new jobs as needed. |
| Renewed | Restart, or wait for the running instance's one-minute re-validation interval. An accepted admin upload applies immediately. Cancelled jobs remain failed. |

Admin expiry warnings and logs use the **30, 14, 7 and 1 day** schedule. Complete
renewal, or the [backup/export procedure](backup-and-restore.md), **before expiry**.
Existing-data reads and exports through a paid instance stop at expiry too.
New data requests receive HTTP `402` (native gRPC: `FAILED_PRECONDITION`). An
in-flight response that has entered transmission may instead be aborted; clients
must treat the interrupted read/export as failed, never as a complete output.
The authenticated license status/upload recovery routes and health probes remain
reachable during runtime expiry.

The selected source is `<LicensePath>.uploaded` when present, then a resolved
secret reference, inline content, and the ordinary license file. An upload is a
durable override: replacing only the ordinary file does not renew that override.
Use the supported SDK's license upload operation for an enabled admin upload, or
follow [the source-switch procedure](../../concepts/editions-and-licensing.md#renew-or-replace-a-license)
while stopped. Verify status through the SDK's `getLicenseStatus` operation after
renewal. Apply the same source update to every replica and worker. Environment
variable changes require restart; file and secret contents are re-read every minute. The native GDAL worker uses the same file, inline, AWS Secrets Manager and Azure Key Vault resolvers as the API host.

## Database connections

| Symptom | Diagnosis | Fix |
|---|---|---|
| "Connection refused" with `Host=localhost` in Docker | Container resolves localhost to itself | Use the compose service name, e.g. `Host=postgres` |
| Auth failures in Postgres logs | Wrong user/password/database | Verify each part of `ConnectionStrings__DefaultConnection` |
| Function `st_intersects` does not exist | PostGIS extension missing | `CREATE EXTENSION IF NOT EXISTS postgis;` |
| Log line "The database accepted the connection but did not answer in time" | One slow query, a lock another session holds, or a database that hangs | Find the request by the line's correlation ID. If other requests succeed, check that layer's indexes and locks; if all fail, check the database |
| Log line "No database connection became free in this server's pool", or "connection pool exhausted" | Pool saturation | Raise `Limits__Connections__MaxConnectionPoolSize`/`MaxConcurrentQueries` in steps, or add replicas with smaller pools; see [Scale and tune performance](scaling-and-performance.md) |
| "too many clients already" from Postgres | `pool_size × replicas` exceeds `max_connections` | Lower per-replica pool size or raise database `max_connections` |

Connectivity check: `psql -h db.example.com -U honua -d honua -c "SELECT 1;"` and pool state via `GET /monitoring/metrics/connection-pool` (admin).

## Authentication: 401 and 403

| Symptom | Diagnosis | Fix |
|---|---|---|
| 401 on every admin call in a custom compose stack | `HONUA_ADMIN_PASSWORD` was not passed into the container | Add it via your compose environment or secret source, then restart |
| 401 with the password set | Request missing the header, or set after start | Send `X-API-Key: <admin password>`; restart the container after env changes |
| 401 on anonymous reads (tiles, features) that "should be public" | Anonymous access is denied until a service access policy allows it | `PUT /api/v1/admin/services/{serviceId}/access-policy` with `{"allowAnonymous": true}` |
| OIDC 401 | Provider not configured or issuer mismatch | Set `Oidc:Enabled=true`, configure a provider (`Oidc:Generic`, `Oidc:AzureAd`, `Oidc:Google`), check the authority URL against the discovery document, and sync system time |
| OIDC 403 | Token lacks an admin role | Map the role claim with `Oidc:ClaimsMapping:RoleClaimType` and set `Oidc:AdminRoles` |
| Browser calls blocked (CORS error in console) | Dev permissive CORS is force-disabled inside containers/Kubernetes unless origins are configured explicitly | Set `Cors__AllowedOrigins__0` to the page's exact origin (scheme + host + port); the repo-root dev compose wires `HONUA_DEV_CORS_ORIGIN` to that setting |

## Rate limiting

Rate limiting belongs at the edge (WAF, API gateway, ingress, or load balancer). Honua's general request limits (`RateLimiting__General__Enabled=true`) are off by default and supplement rather than replace edge enforcement; the sign-in, token, invalid-credential, and CSP violation report throttles (`RateLimiting__Throttles__*`) are on by default. A `429` body names the limit that was hit and its setting; see [rate limits and throttles](../../reference/configuration/environment-variables.md#rate-limits-and-throttles). Honua emits `honua_rate_limit_rejected_total` for application rate-limit rejections. The `HonuaRateLimitViolationsHigh` example alert is currently **inert** because Honua does not emit `honua_rate_limit_violations_total`; if a deployment supplies that metric, investigate it at the component that emits it.

The application limiter counts requests in a fixed window for both the shared subject
limit and any endpoint-specific limit. When a PostgreSQL system database is configured
(standard deployments), policies persist in PostgreSQL (`PostgresRateLimitPolicyStore`)
and request counters enforce one shared budget across replicas
(`PostgresRateLimitCounterStore`). If the shared policy or counter store is unavailable,
the limiter returns HTTP 503 with `Retry-After`; check PostgreSQL connectivity and
migration status before retrying. Only deployments without a database fall back to
process-local policy and counter storage on the handling node (up to 10,000 active
subject/endpoint counters per process, where a limit of N admits up to N×T requests per
window across T nodes). Excess requests receive `429` and `Retry-After`. In deployments
without a database, keep edge enforcement for a fleet-wide ceiling (edge limits also
protect the server before excess traffic arrives in all deployments).

When violations spike:

1. Break the metric down by route, tenant, API key, source, and edge rule where those labels or logs are available. Confirm that the increase is actual throttling (`429` responses), not retries or a dashboard query change.
2. Check for one abusive caller, a client retry loop, credential sharing, or a broad rule affecting healthy traffic. Correlate the spike with request rate, error rate, and latency before changing a limit.
3. Block or isolate abusive sources and fix clients that ignore `429` and `Retry-After`. Rotate a compromised API key rather than raising a global ceiling.
4. If legitimate sustained traffic is affected, add capacity first, then adjust the narrowest edge policy. Keep separate edge limits for expensive query, tile, import, and admin routes. Honua's admin API cannot change route-specific application limits; those are fixed endpoint metadata.
5. Verify the change with a bounded request test and watch `429`, latency, saturation, and error rates through at least one complete limit window. Record the temporary change and its rollback value.

Do not disable rate limiting during an attack or raise every caller's limit to accommodate one workload. Subject policies (API key, tenant, or plan) can be inspected and changed through the admin rate-limit API. They apply only while the general limiter is on; while it is off, the API reports each policy with `enforced: false` and says so in its `message`. For edge-policy changes, update the edge configuration; see the [production checklist](../secure/production-checklist.md#transport-and-edge).

## Imports

| Symptom | Diagnosis | Fix |
|---|---|---|
| Upload rejected as too large | File exceeds the configured import limit | Check `GET /api/v1/admin/import/limits`; split the file or raise the limit |
| Unsupported format error | Format not in the importer matrix | Check `GET /api/v1/admin/import/formats` and convert |
| Import job fails on geometry | Invalid geometry or unsupported CRS in the source | Validate/fix geometries before import (`ST_MakeValid`), declare the correct source CRS |
| Import accepted but job never progresses | No job runner is executing on any node | Check `jobs.runner` in `GET /api/v1/capabilities/manifest` and the server log for job execution errors |
| `503` on OGC Processes / GPServer job routes | Durable job store not configured | Configure the system database (`ConnectionStrings__DefaultConnection`) |
| Capability manifest reports `jobs.runner` or `operations.proposals` with `dependency-unavailable` | The system database is not configured or not reachable | Check `ConnectionStrings__DefaultConnection`, the network path, TLS and credentials, then restart |

## Durable job store

Jobs, the job queue, execution logs, proposals and workflow operations are
stored in the system database.

### `Jobs:RequireDurableStore`

`Jobs:RequireDurableStore` (environment variable `Jobs__RequireDurableStore`)
defaults to `false`. Set it to `true` if the server must refuse to start without
the durable job store:

```bash
Jobs__RequireDurableStore=true
```

The job store is in the system database, so a server with
`ConnectionStrings__DefaultConnection` set satisfies it. Without one the server
exits with a single typed startup error that names the setting to add.

`limits.job.durableJobRuntimeAvailable` in `GET /api/v1/capabilities/manifest`
reports whether the job store and job queue are available.

Recent jobs: `GET /api/v1/admin/import/jobs`; durable job detail and logs: `GET /api/v1/admin/jobs/{jobId}/logs`. For stuck workflow runs, see [Automate workflows](../query-analyze/automate-workflows.md).

## Geoprocessing development and remote jobs

Start with the job's status, current phase, attempt, heartbeat, and reported
failure. In Console, open the GP job's step timeline to inspect the sanitized
native command and artifacts. Step durations inferred from neighboring log
timestamps are labeled `timingSource: inferred`; they are not measured spans.
A missing command or event is missing evidence, not proof a step never ran.

For local built-in functions, run the devkit's `doctor --managed-only --json`,
then execute the failing function with the same parameters and input CRS.
Use `--real-worker` for native worker fidelity. The doctor image probe alone
does not execute GDAL or qualify a Kubernetes/AWS target.

For custom code, use the
[Python](https://github.com/honua-io/honua-samples/tree/ce53ae15e2ba2a425bd6e56b093060c4c7ea5e15/templates/gp-python/README.md) and [.NET](https://github.com/honua-io/honua-samples/tree/ce53ae15e2ba2a425bd6e56b093060c4c7ea5e15/templates/gp-dotnet/README.md) templates.
Inspect `receipt.json` for the failed phase and `eventsTruncated`, and inspect
`events.jsonl` and the retained work directory. Missing input is a setup error;
an exception in the tool is an execution failure. Local files are unsanitized
and must not be treated as exported support bundles.

Re-running custom code can repeat external effects. Inspect committed results
before retrying; cancellation and deployment rollback do not undo data writes.
Automatic remote-to-local reproduction and per-process Git rollback are separate
capabilities and are not provided by these local commands.

## Raster worker alerts

| Alert | Diagnosis | Fix |
|---|---|---|
| `HonuaRasterQueueStale` | No worker takes the job: a local job has waited 5 minutes, or a Batch job 15, and still waits 5 minutes later. A local job that no worker serves is failed after about 17 minutes. `local`: no raster worker runs, or all are busy. `batch`: the compute environment is full, disabled or cannot start the requested size | Start or add workers; for Batch, read the job's status reason and check the compute environment's limits |
| `HonuaRasterScratchLow` | The worker's scratch volume is more than 90% full | Enlarge the volume behind `GdalWorker__ScratchRoot`, or run fewer jobs per volume |
| `HonuaRasterScratchExhausted` | A job needed more scratch than was left | Compare `estimate.expectedScratchBytes` with `actual.peakScratchBytes` in the job's `rasterExecution`, then enlarge the volume or reduce the input |
| `HonuaRasterArtifactBytesAbnormal` | Outputs are over 1 GiB and ten times larger than usual, often a wrong cell size or extent. A worker's first output after a start is not compared | Open the newest raster jobs and compare `actual.outputCells` with what the request needed |
| `HonuaRasterBatchBudgetWarning` | Rolling 24-hour estimated AWS Batch raster spend for a pricing model exceeded $50 | Inspect recent Batch jobs' `rasterExecution.batch` requested resources and run time, or shift eligible queues to `spot` |
| `HonuaRasterBatchBudgetExceeded` | Rolling 24-hour estimated AWS Batch raster spend exceeded the $200 daily budget | Pause or throttle high-cost Batch workloads, inspect retry loops in `raster_batch_attempts_total`, and verify `ControlPlane:AwsBatch:Pricing` rates |

The scratch and output-size alerts cover long-running workers only. AWS Batch queue-age, resource,
attempt, status, and budget alerts are emitted by the server control plane; read each job's
`rasterExecution.batch` for per-job details.

A failed raster job's `failureClass` says what ended it. A job that the worker refused has the outcome
`refused` and only a `reasonCode`. See
[Raster execution telemetry](../../reference/raster-execution-telemetry.md#failure-classes).

## Tiles and rendering

| Symptom | Diagnosis | Fix |
|---|---|---|
| Queries/tiles return nothing where data exists | SRID mismatch between request and stored geometry | `SELECT ST_SRID(geometry) ... GROUP BY 1;` then match the request CRS (`inSR`/`outSR`, `bbox-crs`) |
| Tiles slow or timing out | Missing spatial index or oversized tiles | `CREATE INDEX CONCURRENTLY ... USING gist(geometry);`; lower `Limits__Tiles__MaxFeaturesPerTile`, raise `TileOptions__SimplifyZoom` |
| Some features render, others don't | Invalid geometries | Find with `ST_IsValid`, repair with `ST_MakeValid` |
| Large-area requests rejected | Bbox area guard (off by default) | An operator set `Limits__Query__MaxBboxAreaSqKm`; tile the request, raise the limit, or set it to `0` to turn the check off |
| Stale tiles after edits | Edge/CDN caching | Tiles honor `TileOptions__CacheMaxAge`; purge the CDN or lower the TTL |

## Memory and performance

| Symptom | Diagnosis | Fix |
|---|---|---|
| Memory climbs with large exports/queries | Oversized result sets buffered per request | Tighten `Limits__Query__MaxRecordCount`/`MaxOffset`; prefer paged/streaming clients |
| OOM kills in containers | Limit below working set | Inspect `GET /api/v1/metrics/memory` and `GET /monitoring/metrics/resources`; raise the container memory limit or tighten query/tile limits |
| High latency, healthy DB | Cold cache after a restart or scale-out | Check `GET /api/v1/metrics/cache` hit rates; each replica warms its own in-process cache |
| Slow queries after bulk load | Stale planner statistics | `ANALYZE` the affected tables |
| Throughput drops as replicas are added | Database admission ceiling | Re-run pool sizing: `max_connections >= pool_size × replicas + headroom` |

## Emergency procedures

Use these steps when `HonuaServiceDown` fires or normal triage cannot restore readiness. Preserve logs and the failing instance when possible; a restart can erase the best evidence.

1. Confirm scope from outside the cluster or host. Check `/healthz/live` and `/healthz/ready` on each instance, the load balancer target state, recent deploys, and the database health. If only one replica is unhealthy, remove that replica from service while healthy replicas continue serving.
2. Stop new traffic and let in-flight requests drain, then perform a graceful restart with the deployment platform (`docker compose restart honua`, `kubectl -n honua rollout restart deployment/honua-honua` for the supported Helm installation, or the equivalent release-specific or managed-service action). Watch rollout status and both health probes before restoring traffic.
3. If an instance does not terminate within the platform's grace period, capture its logs and diagnostics, then force-delete only that stuck container or pod. Do not force-restart every replica at once; keep a healthy replica serving whenever possible.
4. If database sessions from dead instances exhaust the pool, identify them in `pg_stat_activity` by application name, client address, state, and age. After replacing `<failed-client-address>` with the address verified in that inspection, terminate only idle sessions belonging to that failed instance:

   ```sql
   SELECT pg_terminate_backend(pid)
   FROM pg_stat_activity
   WHERE datname = current_database()
     AND application_name LIKE '%honua%'
     AND client_addr = '<failed-client-address>'::inet
     AND state = 'idle'
     AND backend_type = 'client backend'
     AND pid <> pg_backend_pid();
   ```

   Re-run the identification query and review every matched row before execution. Do not use a broad application-name match alone, and never terminate active sessions, all sessions, or migration activity indiscriminately.
5. Honua has no application-wide maintenance/read-only switch. To prevent writes, use an authenticated edge maintenance rule that rejects mutation methods and admin mutation routes while preserving health and approved read endpoints. Database-level read-only settings are a last-resort DBA action because migrations, jobs, and control-plane writes will also fail.
6. Escalate when no healthy replica can start, data integrity may be affected, credentials may be compromised, or recovery would require a database failover or restore. Give the incident owner the alert start time, affected routes and tenants, last known good deploy, health responses, relevant logs/traces, and every mitigation already attempted.

After recovery, restore traffic gradually, confirm readiness on every replica, verify queued jobs and imports, and revert any temporary edge, capacity, or database changes.

## Next steps

- [Monitor Honua Server](monitoring.md)
- [Scale and tune performance](scaling-and-performance.md)
- [Production checklist](../secure/production-checklist.md)
