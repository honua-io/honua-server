---
type: guide
title: "Upgrade and roll back"
description: "You'll roll a new Honua version forward safely — preflight first, two-step migrations and a previous image that still works."
---
# Upgrade and roll back

You'll roll a new Honua version forward safely — preflight first, two-step migrations and a previous image that still works.

**Prerequisites:** Admin access (`X-API-Key` header), a current database backup ([Back up and restore](backup-and-restore.md)), and the target image tag.

## Policy

**2026.1-rc.3 is the first release that can be upgraded.** An installation of 2026.1-rc.2 or earlier cannot be: see [Releases that cannot be upgraded](#releases-that-cannot-be-upgraded).

Schema changes ship in two steps. An additive step comes first, and the previous release keeps working on the changed database. The old shape is removed at least one release later. Between two releases later than 2026.1-rc.2 you can therefore return to the previous release's image without restoring the database.

That covers one release back. It does not cover going back more than one release: restore the matching database backup first. Starting an older image never reverses a migration, and a server that cannot use the schema refuses to start with `schema_reader_incompatible`. Upgrade through each release in order, and move on only once the current one is healthy: the server refuses an upgrade that would add a replacement and remove the old shape together. Take a verified backup before every upgrade; it is also your recovery from damaged data. Contributors: see [ADR-0093](../../adr/0093-two-step-schema-migrations.md).

### Releases that cannot be upgraded

A newer server refuses a database last written by 2026.1-rc.2 or earlier. It stops before it changes anything, whether it starts normally or in migrate-only mode, and migrate-only mode exits with code `4`. The error is `schema_upgrade_unsupported`. A database last written by a development build from before migration `287_CreateMigrationFeatureCopies.sql` is refused in the same way. The database is unchanged, so the release that created it still runs on it.

There is no migration tool and no supported way to convert such a database. To move to a current release:

1. Install the current release as a new installation with a new, empty database. Keep the old installation running.
2. Load your data again from its original files or databases ([import files](../publish/import-files.md), [serve existing databases](../publish/serve-existing-databases.md)). For a Layer whose only copy is in the old installation, export it there ([export data](../query-analyze/export-data.md)) and import that file into the new one.
3. Create Services, Layers, styles, users, API keys and Connections again. Exported files hold features only.
4. Check the new installation, then retire the old one.

Restoring a backup from 2026.1-rc.2 or earlier into a newer release does not help: the server refuses that database too. Notes in this guide about 2026.1-rc.1 and 2026.1-rc.2 apply only to installations that stay on those releases.

### Managed key custody

Start the managed-key release in a fresh installation. A database created with
the earlier password-protected key ring requires its original release and recovery
procedure. For a managed installation, keep both wrapping keys, their retained
versions, the PostgreSQL backup and the matching installation package. Grant
the replacement workload identity access to the original keys before starting
the restored image. [Back up and restore](backup-and-restore.md#restore-sequence).

### Database migration deadlocks

An upgrade can contend with writes from an older serving task. On PostgreSQL
`40P01` (deadlock detected), the migration runner retries the upgrade up to three
total attempts and waits 100 milliseconds between attempts. It holds the migration
advisory lock across those attempts. Each failed attempt rolls back that attempt's
schema changes and journal entries, then the next attempt runs the pending scripts
again. An optional backup hook runs once, before the first attempt. Cancellation
stops further attempts. Any other database error, or a third deadlock, fails the run.

### In-flight jobs

Let long imports, exports and rebuilds finish before you start an upgrade, or
start them after it. An upgrade can end a job that needs more than two more hours.

On ECS, a serving task that runs a job asks ECS for task protection, so autoscaling
does not stop it. The task renews the protection every ten minutes for as long as the
job runs. During a rolling update:

1. Once the new deployment has a running task, the old tasks claim no more jobs,
   normally within a minute. Queued jobs wait for the new tasks. If the new
   deployment fails, the old tasks claim jobs again.
2. Running jobs continue on the old tasks. When a task's last job ends, the task gives
   up its protection and ECS stops it. A clear that fails is repeated every minute.
3. Two hours after the replacement was seen, the protection has run out whatever the
   job's maximum duration. ECS then stops the old task. The update waits for old tasks
   until then; CloudFormation fails an update that takes longer than three hours.

A stopping task claims no new jobs, keeps its heartbeat and ownership, and waits for
its running jobs until the host shutdown timeout ends. A job still running then goes
back to the queue. A task of the same image runs it again from the start. A task of
another image fails it with `Worker drain deadline expired.` instead of running it
again, because a deploy must not repeat work on a different release: submit it again
after the upgrade. Partial artifact references are removed. The host waits up to five
more seconds for this cleanup, so reserve them in the task's stop timeout. A forced kill
uses the separate crash-recovery path and is not an exactly-once execution guarantee.
Run jobs that take many hours on a worker independent of the serving task.

The task role needs `ecs:UpdateTaskProtection`, and `ecs:DescribeTasks` and
`ecs:DescribeServices` on its own service to see that it is being replaced. Without
the last two, a task keeps claiming jobs during an update, and its protection ends two
hours after it started its first running job, during autoscaling as well.

On Lambda + Batch, changing the serving alias leaves the original Batch worker
running. A replacement controller uses the persisted provider identity and
execution specification, including the original worker definition. It observes
that job rather than submitting it again. Ambiguous submissions use the existing
deterministic-name discovery path; automatic SDK retries of `SubmitJob` are
disabled because the provider call has no idempotency token. A cancelled provider
request without controller cancellation (for example, a request deadline) also
has an uncertain outcome: submission enters name-based discovery, while observation
and cancellation retain the last durable status for the replacement controller.
It does not prove that the Batch job failed or stopped. Keep the durable job
store and worker definitions available across both directions of a switch.

Migration SQL and its hashes in `eng/schema/migration-hashes/` remain immutable. Historical exact-byte classifier review records live in `eng/schema/reviewed-migration-hashes.v1.json`; they do not exempt new migrations from the two-step rule. Contract-apply approval is a separate safeguard.

### Historical pre-rc.2 import replacement boundary

`145_ProtectImportDependencies.sql` changes the import swap helper to refuse
replacement when other database objects depend on the target. Deploy it with the
matching application so dependency failures receive the stable import error.
The migration only installs the existing helper signature; it does not execute
replacement or change the reader schema. Its exact reviewed bytes are additive.
**This requires a coordinated upgrade, not a rolling mixed-image deployment.**
Earlier images lack that exact-byte review, classify the deferred helper operations
as contract, and refuse startup against the migrated database. The migration records
an explicit `reader-incompatible` declaration for this observed compatibility boundary.
Upgrade all server and worker instances together when crossing this pre-rc.2 boundary.
Application-only rollback across migration 145 to an image older than rc.2 is
unsupported: restore the pre-upgrade database backup and its matching application
image. Recovery to any earlier image likewise needs its matching backup unless that
specific recovery has been qualified. Do not
remove the migration journal entry or reintroduce cascading replacement to bypass
that boundary.

### Optional feature indexes removed in rc.2

`183_RemoveUnusedFeatureIndexes.sql` drops eight `features` indexes that no
generated query uses. It is a reviewed contract migration: a fresh install never
builds those indexes, and an existing database applies the drop only with its
one-shot `HONUA_APPROVE_CONTRACT_MIGRATIONS` nonce. When you upgrade an rc.1
database, stop the rc.1 server, run migrate-only with the rc.2 image (it exits `5`
and names `183_RemoveUnusedFeatureIndexes.sql`), review it, re-run with the nonce,
then start rc.2; see [Deploy with Docker Compose — Upgrade &
Rollback](docker-compose.md#upgrade--rollback). An rc.1 image does not qualify the
migration, so rollback to rc.1 after it applies is by restoring the pre-upgrade
database backup.

### Registry tables with a configured database schema

For a non-default `Database:Schema`, migration
`227_AdoptConfiguredRegistrySchema.sql` moves `services`, `layers`,
`service_layers`, and `layer_fields` from `honua` into the configured schema.
It preserves rows, table identities, foreign keys, and owned sequences. Conflicting
tables in the target schema stop the migration without overwriting either registry.
The default `honua` schema skips this migration. With a custom schema, readiness
requires this migration even when startup migrations are disabled. Optional raster
provisioning uses the registry location when enabled after the move.

Migration `231_AdoptConfiguredFeatureStoreSchema.sql` moves the shared managed
`features` table into the configured schema from `public`, where migration 001
creates it (or `honua` on older hand-built databases). Rows, the table identity,
indexes and the object ID sequence move with it, and managed-layer registry rows
that recorded the old location are updated. A vector-only database with
`Database:Schema=public` already has the table in place. Choose a separate Honua
schema when PostGIS Raster is installed in `public`, where its
`raster_overviews` view conflicts with Honua's raster table. Migration 231 looks
for the Honua managed feature table, using its column types and generated
`objectid` primary key to identify it. The migration stops without changes when
the configured schema already has a `features` table and a shared one also exists
elsewhere, or when no shared table is found. The migration and readiness both
require the managed table's columns and generated primary key. The default
`honua` schema skips migration 231. With a custom schema, readiness requires it,
as it does 227, even when startup migrations are disabled.
Switching an existing install from the default schema to a custom one also runs
migration `242_AdoptConfiguredFeatureStoreMetadataSnapshots.sql`, which rewrites
persisted Metadata v2 snapshot JSON and `metadata_v2_storage_bindings_idx` rows
for managed feature layers that explicitly named `public.features` (or
`honua.features`) to `<schema>.features` while leaving source-backed bindings
unchanged. The default `honua` schema skips migration 242, and custom-schema
readiness requires it alongside migrations 227 and 231.

For an existing database, back up the database and stop all older server and worker
instances before running migrate-only. Review the migration plan and apply its
one-shot contract approval nonce, then start the new instances with identical
`Database:Schema` settings. Older instances still use the previous table locations;
application-only rollback across this move is unsupported. Restore the backup and
matching configuration and image together if rollback is required.

### Compose database image in rc.2

The Compose installs' database moves to Honua's image: PostgreSQL 17 with the same
PostGIS 3.5 and pgRouting 3.7, on a maintained Debian base. That base has a newer C
library, which sorts some text differently. On the first start of an existing
volume, before the server accepts connections, the image does two things in every
database: it rebuilds the indexes on text columns, then records the new collation
version. Spatial and numeric indexes are left alone. Allow time for this on a large
database: the database healthcheck has a 60-minute start period, and the Honua
server waits for it. `python3 quickstart.py` and `docker compose up --wait` stop
waiting after their own timeout (three minutes) and report a failure, but the
rebuild carries on. Do not stop or restart the stack while it runs: a restart
begins the rebuild again. Run `python3 quickstart.py` again once the database log
shows the rebuild has finished; it does not recreate the running database. If the
rebuild fails, the database does not start, and the error is in its log.

Once the rebuild has run, the rc.1 database image would read those indexes with the
older C library. Roll back to rc.1 by restoring the pre-upgrade database backup into
a new volume. Do not start the rc.1 database on the upgraded volume.

### Configuration binding correction

Recent releases correct source-generated binding for options that previously used
`init`-only properties. Explicit values under the following sections now take effect
instead of silently retaining their defaults: `Alerts` (including delivery channels),
`AuditLog:ChainVerification`, `AuditLog:Export:Dispatch`, `Deployment`, `Federation`,
`Limits:Validation`, `Database:MigrationSafety`, `Database:StartupResilience`,
`Database:QueryCache`, `Scenes` access policies, `SecureConfiguration`,
`Spec:CostEstimator`, `TemporaryFiles`, `TileOptions`, and
`Geoprocessing:Workspace`.

Review those values before upgrading, especially environment variables already present
in deployment manifests. Defaults are unchanged when a key is absent. Out-of-range
values under `Limits:Validation` and `Alerts` now fail startup validation instead of
being ignored. Existing `Alerts:Enabled` / `Alerts__Enabled` behavior is unchanged;
this correction applies to the nested evaluation, dispatch, delivery-channel, and
operations settings.

`Guardrails:Overrides` is checked at startup too. A key that is not an operation class,
or a value that is not `DirectExecute`, `RequiresApproval` or `Blocked`, stops startup.
Remove `Guardrails__Overrides__StudioDraftMutation`: that operation class no longer
exists.

### Single-tenant deployments are the default

`MultiTenancy:Enabled` now defaults to `false` for request resolution and Studio
ownership checks. Single-tenant requests use `MultiTenancy:DefaultTenantId`
(`public` by default); provider tenant claims and tenant headers do not select a
separate tenant. Previously stamped Studio content remains accessible within the
deployment rather than being selected by an identity provider's tenant claim.

Deployments intentionally using tenant isolation must explicitly set
`MultiTenancy__Enabled=true` before upgrading to retain claim-based resolution and
Studio isolation. Schema routing now refuses startup unless multi-tenancy is
explicitly enabled. Review existing tenant IDs and workspace mappings before
changing this setting. See [authentication configuration](../secure/authentication.md).

Proposals and operation handles created under the previous default carry the tenant
from the identity provider's claim (for example an Entra `tid`). In single-tenant mode
they no longer match the deployment tenant, so only `MultiTenancy:MultiTenantAdminRoles`
holders (`platform_admin` or `multi_tenant_admin` by default) can read or approve them.
Finish or reject pending proposals before upgrading, or keep `MultiTenancy__Enabled=true`.

### Credential and identity management requires full-administrator authority

API keys that hold only `admin:write` or `admin:manage` now receive `403` on the routes
that create, rotate or revoke API keys, change user roles, deprovision users, and register
or delete OAuth clients. Earlier builds accepted those keys there. Request and response
shapes are unchanged, and the keys keep read access to these resources and admin write
access elsewhere.

Before upgrading, find automation that manages credentials with a scoped key and move it to
one of these:

1. **A full-administrator key.** Mint a dedicated key granted `admin:*`, store it in your
   secret manager, and use it only for credential and identity management. Keep the scoped
   key for everything else.
2. **The bootstrap credential** (`HONUA_ADMIN_PASSWORD`) for one-off or break-glass changes.
3. **An approved operation.** Submit the change as a proposal; after one person approves it in
   Console with an interactive sign-in (the requester may approve unless self-approval is
   turned off), Honua replays it with a credential bound to that exact method and path.

After upgrading, a `403` on these routes with `CredentialManagementDenied` (event id 4119)
in the server log identifies a caller that still needs moving. The route list is in
[Credential and identity management](../../reference/admin-api/users-roles-licensing.md#credential-and-identity-management).

### Preview raster and coverage surfaces

WMTS, OGC API Coverages, and EDR are Preview in 2026.1. Their
capability manifests and evidence catalogs now agree on that lifecycle.
WMTS and Coverages retain their existing default availability;
Preview is a release maturity statement and does not itself disable their routes.
ImageServer was Preview under the 2026-09-03 ruling and is GA (Implemented) in
2026.1 under the 2026-10-24 operator ruling; its default availability is unchanged.
EDR retains its existing explicit opt-in through
`Capabilities:Experimental:serve.ogc-api-edr:Enabled=true` (or the global experimental switch).
Existing authorization and entitlement checks still apply. CITE and functional
parity results describe the tested operations and do not promote these surfaces to GA.

### SensorThings API

The OGC SensorThings API remains experimental and is not registered unless
`Capabilities__Experimental__serve.sensorthings__Enabled=true` is set. SensorThings write routes now
require API-key/admin authentication by default. Deployments that intentionally
accepted unauthenticated STA ingestion must explicitly set
`SensorThings__AllowAnonymousWritesDangerously=true`; use that only behind a
trusted ingress or disposable test boundary.

SensorThings read routes (`GET /sta/v1.1/**`) now require a signed-in caller by
default. Deployments that publish sensing data to anonymous clients must set
`SensorThings__AllowAnonymousReads=true`.

## Steps

1. Preflight against the running instance. The deploy API reports database compatibility, migration state, and coordinated-deploy readiness.

> Use the [API explorer](../../reference/openapi-and-explorer.md) for `GET /api/v1/admin/deploy/preflight?includeDiagnostics=true`; `GET /api/v1/admin/observability/migrations`.

Proceed only when `readyForCoordinatedDeploy` is `true`, no unexpected migrations are pending, and backups are current.

2. Roll out the new image. Migrations run automatically when the new version starts. To run them out of band instead, apply them first with [migrate-only mode](#run-migrations-out-of-band) and serve with `HONUA_SKIP_MIGRATIONS=true` (mandatory on serverless).

```bash
# Kubernetes / Helm
helm upgrade --install honua "$CHART_PATH" \
  --namespace honua \
  --values honua-values.yaml \
  --set-string image.digest="$HONUA_IMAGE_DIGEST"
kubectl rollout status deployment/honua-honua --namespace honua --timeout=600s
```

Single-instance Docker is not zero-downtime: pull the new tag, stop the old container, start the new one with the same env and database, and wait for `/healthz/ready`.

3. Verify the rollout: `/healthz/ready` returns `Ready` on every replica, `GET /api/v1/admin/deploy/preflight` reports no pending migrations, and a known layer queries back with the expected count.

## Run migrations out of band

Run the target image once with `HONUA_MIGRATE_ONLY=true` before the serving replicas start, then serve with `HONUA_SKIP_MIGRATIONS=true`. The serving replicas verify the journal against their binary at startup and never migrate themselves, so a rolling update cannot race migrations. Servers of the previous release may keep running while the migrations apply. Drain and stop anything older first, because startup checks cannot protect processes that are already running. Migrate-only records the compatibility declarations that let the previous image start again after a rollback. The same switch is accepted on the command line as `--HONUA_MIGRATE_ONLY=true`.

If audit-chain verification is enabled, configure `AuditLog__ChainVerification__Key` before starting a rolling update. With a chain key set, correctly linked unnumbered rows written by the previous release during rollout overlap verify cleanly. Without a key, such a row after numbered rows is reported as a break, retention pruning stops, and gap attestation refuses because verification and attestation require a configured key. See [Verify the audit trail](../secure/compliance.md#verify-the-audit-trail).

Give the migration workload the deployment's PostgreSQL connection, both managed
wrapping-key identifiers and a workload identity authorized to use both keys.
For a manual Compose install, set the target image and use the same `dc`
wrapper and service definition as the serving deployment. That carries its
managed key settings and identity mounts into the migration container.
[Compose upgrade instructions](docker-compose.md#upgrade--rollback).

```bash
dc stop honua
dc pull honua
dc run --rm --no-deps -e HONUA_MIGRATE_ONLY=true honua
```

Migrate-only mode works the same way in the native-AOT and JIT images. It:

- resolves `ConnectionStrings__DefaultConnection` exactly as serving startup does, including `aws:secretsmanager:`, `azure:keyvault:` and `env:` references and `HONUA_SETTINGS_DOCUMENT`;
- runs the PostGIS preflight and validates access to both managed wrapping keys before planning migrations in production. See [managed wrapping keys](configuration.md#managed-wrapping-keys).
- applies migrations through the same runner, with every `Database__MigrationSafety__*` gate in force. `Enforce` refuses unannotated contract scripts. With `ContractApplyPolicy=Gate`, reviewed contract scripts on an existing database need their one-shot `HONUA_APPROVE_CONTRACT_MIGRATIONS` nonce. `BackupCommand` runs before them.
- starts no HTTP listener, hosted or background service, worker, scheduler or alert dispatcher. A licence and admin password are unnecessary.
- ignores `HONUA_SKIP_MIGRATIONS`, so it can share the serving replicas' environment;
- refuses to run inside AWS Lambda, where a failed init is retried. Run it as a container task or Job.

Standard output carries one JSON line; logs go to standard error, one JSON object per line outside Development. The summary (`format: honua.migrate-only/v1`) has these fields:

| Field | Meaning |
|---|---|
| `outcome` | `completed`, `refused` (a safety gate or the configuration stopped the run) or `failed`. |
| `code`, `exitCode` | The typed reason and the process exit code, as in the table below. |
| `message` | The reason in words. Connection details are never included. |
| `appliedScripts` | Scripts this run applied, in order. Empty when the journal was already current, and empty on a failed run. When a script fails, the whole batch rolls back; when the check after applying fails, the scripts stay applied. After a failure, `public.schema_versions` is the record of what is applied. |
| `schemaNumber` | The highest migration number the journal now holds. Set only on success. |
| `binarySchemaNumber` | The highest migration number this image ships. |
| `schemaVerified` | `true` once the runner has reconciled the journal with the physical schema. |
| `journalWasEmpty` | `true` for a fresh install. |
| `pendingScripts` | The scripts that were pending before the run, each with its classification: `expand`, `contract-annotated` or `contract-unannotated`. |
| `contractApproval` | On a gated refusal: the `setting` to set and the `nonce` for these exact scripts. |
| `backupHooks` | Each backup-command run: `outcome`, `succeeded`, `exitCode`, `durationMilliseconds`. |

| Exit code | `code` | What to do |
|---:|---|---|
| `0` | `completed` | The journal is current. Start or roll the serving replicas. |
| `2` | `invalid-configuration` | Fix the configuration or launch mode reported in the summary. Check the PostgreSQL connection, managed wrapping-key settings and key access. |
| `3` | `database-unavailable` | The database refused, timed out or ran out of connection slots. Retry once it is reachable. |
| `4` | `database-incompatible` | PostGIS is missing or unsupported: install or upgrade the extension. With `schema_upgrade_unsupported`, the database is too old to upgrade: see [Releases that cannot be upgraded](#releases-that-cannot-be-upgraded). |
| `5` | `contract-approval-required` | Review the scripts in `pendingScripts`, then re-run with `HONUA_APPROVE_CONTRACT_MIGRATIONS=<contractApproval.nonce>`. Unset it afterwards. |
| `6` | `unannotated-contract-migration` | A contract-phase script lacks its compatibility review. Do not override `Enforce` to get past it; use an image whose scripts are reviewed. |
| `7` | `backup-failed` | The backup command failed, so nothing was applied. Fix the backup and re-run. |
| `8` | `schema-newer-than-binary` | The journal holds migrations this image does not know. Use the newer image. |
| `9` | `migration-lock-timeout` | Another migrator held the migration lock. Let it finish, then re-run. |
| `10` | `migration-failed` | A script failed, or the journal and the schema disagree. See the log on standard error. |
| `11` | `cancelled` | The run received SIGTERM or SIGINT. It stops before the next database step, never inside a script. |

A contract-phase upgrade is therefore two runs. The first exits `5` and prints the nonce. After review, the second run with that nonce applies the scripts. Kubernetes and Compose recipes are in [Deploy on Kubernetes](kubernetes.md#run-migrations-as-a-pre-upgrade-job) and [Deploy with Docker Compose](docker-compose.md#upgrade--rollback).

### Upgrading a journal that stops at 091

For an August deployment whose `public.schema_versions` journal ends at migration
091, use the recovery procedure for the release that owns that database. Start
the managed-key release with a fresh installation. [Managed key custody](#managed-key-custody).

Raster provider tables can predate the raster scripts' addition to the canonical
journal. The corresponding schema guard adopts a complete raster baseline that
matches its creation contract. The historical migration review identified
contract-phase scripts among the pending server and raster migrations. [Historical migration review](https://github.com/honua-io/honua-server/issues/6496).

## Coordinated rollouts via the deploy API

For canary/gated rollouts, Honua's control plane drives the deployment through admin endpoints. Planning and observation support admin API keys; approval-required submission and manual promotion require a current interactive human admin session:

| Endpoint | Purpose |
|---|---|
| `GET /api/v1/admin/deploy/preflight` | Readiness, migration state, database compatibility |
| `POST /api/v1/admin/deploy/plan` | Plan a rollout against a configured deploy target |
| `POST /api/v1/admin/deploy/operations` | Create a deploy operation |
| `GET /api/v1/admin/deploy/operations/{operationId}` | Observe operation status and phase |
| `GET /api/v1/admin/deploy/operations/{operationId}/approval-review/{action}` | Review the current operation for `submit` or `promote` |
| `POST /api/v1/admin/deploy/operations/{operationId}/submit` | Start the rollout; human review is required for approval-gated plans |
| `POST /api/v1/admin/deploy/operations/{operationId}/promote` | Force the cutover of a rollout parked awaiting promotion |
| `POST /api/v1/admin/deploy/operations/{operationId}/rollback` | Roll the operation back |
| `POST /api/v1/admin/platform-release/converge` | Actuate the declared platform release across all server deployments in one call |

For approval-required submission or manual promotion, use the same browser session to read
`GET .../operations/{operationId}/approval-review/submit` or `.../approval-review/promote`.
Review the returned operation, then send its `review.capability` in the
`X-Honua-Approval-Capability` header on the matching action POST, with the session's CSRF header.
The review is bound to the current operation, action and human session. If it expires or the
operation changes, obtain a fresh review. Compose submission also requires a different identified
operator from the plan's requester; recreate older Compose plans that lack that identity.

Deploy targets are configured under `ControlPlane__DeployTargets__*` with a backend per platform: `honua-kubernetes-argo-rollouts` (Argo Rollouts canary), `honua-aws-ecs-alb` (ALB weighted target groups), `honua-gitops-aws-lambda` (alias weights), plus GitOps passthrough variants. `AzureContainerApps`, `AzureFunctions` and `SelfHostedRolling` are not target kinds: the server refuses to start while a `ControlPlane__DeployTargets__*__TargetKind` entry names one, so remove such entries before upgrading. The server does not read `ControlPlane__SelfHosted__*` settings; remove them too. When a target sets `telemetry.connection` (a `ControlPlane__TelemetryConnections` entry, Prometheus or CloudWatch), the reconciler gates promotion on error rate and p95 latency and triggers automatic rollback on breach. Keep environment-specific target metadata in your infrastructure-as-code repository; the public [honua-iac](https://github.com/honua-io/honua-iac) modules are the reference.

### Converge the whole platform release in one call

When you declare a versioned platform release under `ControlPlane__PlatformRelease__*` (a `Version`, a `ServingArtifactReference`, and one or more `Workers`), `POST /api/v1/admin/platform-release/converge` actuates the serving plane onto it in a single call — no per-target scripting. It never takes a version to *resolve*: it always converges to the currently declared release, and it validates co-versioning first (a release must bind both planes), returning `400` if the declaration is missing or one-sided. You may send an optional `targetVersion` (for example `{"targetVersion":"2026.1-rc.3"}`) to assert which release you expect; if it does not name the declared release, converge returns `409` `application/problem+json` with `code: platform_release_version_mismatch` and echoes `declaredVersion`, `targetVersion`, `servingArtifactReference` and the preflight `isCoVersioned` summary, and nothing is actuated. The comparison trims whitespace, ignores case, strips a leading `honua-` tag prefix and a leading `v`, and treats a zero patch as absent, so `honua-2026.1-rc.3`, `v2026.1.0-rc.3` and `2026.1-rc.3` all name the same release; any other difference (another pre-release, a non-zero patch, leading zeros) is a mismatch.

Per-target behaviour follows a fixed divergence contract:

- **Last-applied revision** for a target is the `DesiredRevision` of its most recent terminal-**Succeeded** deploy operation. A target with **no** such operation is *unknown* and treated as divergent.
- **`already-converged`** — last-applied already equals the declared serving artifact. Converge never actuates a target that is already at the declared release (a no-op stays a no-op).
- **`operation-created`** — last-applied differs from the declared artifact; converge creates one deploy operation with `DesiredRevision` = the declared serving artifact.
- **`unknown-treated-divergent`** — no terminal-Succeeded operation exists; converge creates a deploy operation. On a **first converge of a pre-existing install** the terminal index is empty, so every unpinned target deploys.
- **`skipped-pinned`** — the target pins an explicit artifact that diverges from the release. Config-derived skew cannot be cleared at runtime, so the target is skipped; change its configuration instead.

Every created deploy is routed through the same guardrail gateway and approval flow as any other deploy (Enterprise editions land the deploys as approval proposals in the console inbox, not a direct execute), and each is keyed by `converge:{version}:{targetId}` so re-invoking converge folds onto the in-flight operations rather than creating duplicates. When the last attempt ended `Failed`, `RolledBack` or `ManualInterventionRequired`, converge creates a new operation. The response lists the per-target outcome (with the created operation or proposal id).

**Workers are not deployed by converge.** The geoprocessing worker images converge on the next GP dispatch via the release projection; the converge response states this explicitly (`workersDeferred: true`).

### Agent-driven upgrade over MCP

An MCP agent follows the same path with a human approval in the middle; it never resolves a version to an image itself:

1. `honua_platform_release_status` — read the declared release (`releaseVersion`), the serving/execution projections and `isCoVersioned`.
2. `GET /api/v1/admin/deploy/preflight` — confirm readiness, pending migrations and database compatibility (its `platformRelease` block is the same projection).
3. `honua_propose_platform_release_convergence` with `{"targetVersion":"2026.1-rc.N"}` — when the version names the declared release, the server seals one deploy proposal per divergent server deployment (the same contract as converge above). When it does not, the tool returns `outcome: "rejected"`, `code: "platform_release_version_mismatch"`, `declaredVersion`, `servingArtifactReference` and `isCoVersioned`, so the agent can explain that the server has not been re-provisioned with that release yet. A tenant-bound key still gets `platform_admin_required` before any version comparison.
4. One person (who may be the requester unless self-approval is turned off) approves each proposal in the Console inbox with an interactive sign-in; the agent polls the returned `honua://proposals/{proposalId}`. Approval submits the deploy to the product executor for that registered target. On ECS the executor registers a task definition pinned to the immutable serving-artifact digest, runs the product migrate-only task first when the deployment names one, updates the service to that task definition, and waits for steady state. The workflow operation id is the durable record. A GitOps hand-off is not a completed rollout, and a schema migration is not implied by the service or function update.

   On Docker Compose, a release that crosses a contract migration stops safely on the first approved convergence: the candidate runs migrate-only, the contract gate refuses before any script is applied, the prior revision keeps serving, and the proposal ends `failed` with `contract-approval-required`, naming the pending contract scripts and their one-shot nonce. To finish through the agent path, review the scripts and propose the convergence again with `"contractApproval":{"scripts":[...],"nonce":"..."}` copied from that refusal. The sealed proposal lists the scripts, and approving it authorizes exactly those migrations once; no second approval step is needed. The executor applies them only when they are exactly the candidate's pending contract scripts and the nonce matches; any other plan, including a migration the proposal does not list, refuses again and needs its own proposal and approval. Contract approval applies to Compose targets only; other targets in the same call report `blocked`. Migrations are forward-only.

5. `honua_propose_rollback` — if the observation window regresses, propose rolling the target back to its prior succeeded revision (again approved by a human). That rollback is a new deploy of the prior digest through the same executor, or a typed refusal when no prior revision exists. On ECS and other non-Compose targets, approval goes through the restore gate and is refused unless `ControlPlane:Restore:Revisions` maps the prior revision's maximum supported schema number — see [Agent rollback and restore-gate configuration](#agent-rollback-and-restore-gate-configuration).

For an ECS target, configure `aws.ecs.stable_service` as a distinct service, whether deploys name an image digest or a task definition revision. After the observation window the executor moves the stable service to the new revision and returns traffic to it. A task definition deploy is refused before any change when all traffic is on the canary service and the stable service has not settled on the same revision: update the stable service to the serving revision, wait until it is steady, then submit the deploy again.

Promotion to full traffic, automatic or manual, is held until the canary service runs only the new revision and every task has a healthy load balancer target. A canary that serves traffic with unhealthy targets is rolled back. While at least one other task is healthy, a task that ECS is replacing has three minutes to become healthy first; a canary with a single task whose service has settled is rolled back at once.

An image candidate that already serves traffic is rolled back when its ECS service does not return to steady state within 15 minutes, for example when Fargate cannot place a replacement task. A task definition deploy has 30 minutes, because it serves traffic during its whole rollout. In both cases, while the service is unsettled and receiving traffic, a canary without any healthy target is rolled back three minutes after ECS started to replace its tasks. A task definition deploy whose canary service has no running tasks, or a desired count of 0, with a separate stable service leaves traffic on stable (resetting any leftover canary weight to zero) until the candidate has healthy targets and deployment alarms permit admission; the same applies when a submission interrupted before the traffic shift is resumed. That wait is bounded by the 30-minute rollout limit; the server does not change the desired count, so scale the canary service up. The first canary ramp step starts its bake time when the candidate first receives traffic.

If you return traffic to the stable service yourself after the candidate has served it, with a canary weight of 0 and any stable weight above 0, the server leaves it there and rolls the deploy back, at the latest when the observation window ends or, with no window open, after the same time limit.

Transient provider errors (including throttling) on task definition submission and observation are deferred under the 30-minute transient retry limit rather than failing immediately or looping without a deadline. Database connection errors and timeouts while a deploy is reconciled are retried under the same limit; when it is reached the deploy ends in `ManualInterventionRequired` with the last error. A database migration that was interrupted is never started again automatically. When a deployment alarm blocks further steps on an exposed candidate and no telemetry gate is configured, the reconciler rolls the candidate back instead of holding traffic indefinitely: at once for a canary ramp step, and after five minutes for a candidate that already has all traffic at the end of its observation window, so one failed alarm read does not undo a healthy deploy; when a telemetry gate is configured, it keeps holding while telemetry remains healthy. On non-checkpointed backends, a failed canary ramp step on an exposed candidate triggers rollback through the same bounded retry path as checkpointed backends.

### Worker rollback and contract compatibility

Both single-job execution workers and shared-queue polling workers enforce the job execution contract window (`1..MaxSupportedContractVersion`, currently `2`) before transitioning a job to `Running` or invoking any executor. While two releases run side by side, a shared-queue worker leaves a job that needs a newer contract version in the queue, without using up an attempt, until a worker of the newer release claims it. After you return to the older release such a job stays `Queued`; upgrade again or cancel it. A single-job worker launched for a job it does not support, and a job with an invalid contract version, fail cleanly with a diagnostic naming the supported and required versions and zero partial mutation.

During shutdown or rollback, an execution worker releases its exclusive partition lease and returns unstarted or unfinalized work to `Queued` so a compatible replacement can resume idempotently. A planned drain that expires stamps the worker's deployment revision; a worker on a different revision fails the attempt once instead of re-executing it on the replacement image. If a failed rollback leaves a stale PostgreSQL session holding the migration advisory lock, the lock timeout error reports the holder's `pid`, `application`, `state`, and age in seconds without exposing SQL text.

For an ECS image convergence target, before shifting traffic or updating the canary service, the executor records the stable revision, candidate service revision, registered revision, and successful migration preparation in the durable operation. Reconciliation then submits activation and watches the rollout. If the host stops during migration preparation, the operation requires manual verification; it does not automatically repeat a migration whose outcome is unknown.

### Governed restart and config

An approved admin-config proposal can restart the registered deployment or change one allowlisted field. The action names are `workload.restart_ecs`, `workload.restart_lambda`, and `workload.set_config`. The `target` is a deploy-target id. For `workload.restart_ecs` and `workload.set_config` (`ecs.desired_count`) only, when no deploy target is registered, the server also accepts its own ECS service (resolved from ECS task metadata) addressed as `self`, by its ECS service name, or by its service ARN; any other undeclared service is refused, and deploy/rollback proposals, the capability manifest, and release-divergence checks remain unchanged. Restart forces a new ECS deployment of that service, or publishes a new Lambda version of the alias's current image. That publish sets only the function description, and only after the unpublished configuration matches the serving version. The alias moves only when the published version is new and the image is unchanged. `workload.set_config` accepts only `ecs.desired_count` (an integer from 0 through 10) and fails if the task definition would change. Any other action or field fails before a provider write. The returned id is the durable `opsaction-…` record. Approval requires one authorized human through the [interactive review flow](../secure/authentication.md#human-operation-approval); the requester may approve.

For `workload.restart_ecs` and `workload.set_config` (`ecs.desired_count`), the task role needs `ecs:DescribeServices` and `ecs:UpdateService` on the target service, plus `ecs:DescribeTaskDefinition` so restarts can verify that container images are pinned by digest. Outside ECS with no deploy target configured, both actions fail with `workload-target-not-registered`.

Version-to-digest resolution lives in the signed release lock published with each Honua release, not in the server. The provisioning executor writes the lock's resolved artifacts into `ControlPlane__PlatformRelease__Version`, `ControlPlane__PlatformRelease__ServingArtifactReference` and `ControlPlane__PlatformRelease__Workers__*`; to move to another release, re-provision with that release's lock and then propose convergence.

### Synthetic health-probe gate

Beyond metric thresholds, a deploy target can declare a synthetic `/healthz/ready` probe so an *unhealthy* canary is a first-class rollback trigger during the bake window — inherited by every backend and change class, independent of the metrics provider. Set these parameters on the deploy target (alongside or instead of the metric queries):

| Parameter | Default | Purpose |
|---|---|---|
| `telemetry.healthz.url` | — | Absolute HTTPS URL of the canary health endpoint (e.g. `https://canary.example.com/healthz/ready`). Enables the gate. |
| `telemetry.healthz.failure_threshold` | `1` | Failing checks (within one scrape) that trigger rollback. |
| `telemetry.healthz.samples` | `3` | Sequential checks issued per scrape. |
| `telemetry.healthz.expected_status` | `200` | HTTP status a healthy check returns. |
| `telemetry.healthz.timeout_seconds` | `5` | Per-check timeout. |

A failing probe drives the **same** automatic-rollback path as an error-rate/latency breach and respects the anti-flap debounce (`telemetry.rollback.consecutive_breaches`). The probe URL is validated (HTTPS-only, no private/loopback destinations). A readiness response that returns the expected `2xx` but whose body is an error envelope or an `Unhealthy` health report counts as a failed check.

To gate purely on health, select the probe-only profile explicitly with `telemetry.policy: health-only` and set `telemetry.healthz.url` and/or a golden query. That profile needs no `telemetry.connection` and rejects metric parameters. A metrics profile never silently falls back to probe-only gating.

The golden-query correctness probe (`telemetry.golden_query.url` plus `expected_sha256` and/or `expected_contains`) also fails when a `2xx` response is really an error: a GeoServices `{"error": …}` envelope, an OGC exception report, an OGC API exception, or an RFC 7807 problem document. Set `telemetry.golden_query.forbidden_contains` to a wrong-result marker (for example a fallback or empty-result sentinel) that must never appear in a correct answer.

### Telemetry gate validity and bounded decisions

The telemetry gate is validated when a rollout is planned, before anything is submitted to the backend. A plan whose gate is invalid reports `readyToSubmit: false` with a `Telemetry gate configuration rejected: …` blocking reason naming every problem, and the operation cannot be submitted. The plan is rejected when:

- a `telemetry.*` key is not recognized (typos are not ignored);
- a numeric value is malformed, non-finite, or outside its range. Values are never replaced by defaults;
- a named preset is not supported, even alongside explicit query overrides;
- telemetry parameters are set without `telemetry.connection` (outside the `health-only` profile), or the connection is not configured under `ControlPlane__TelemetryConnections`;
- error-rate or latency signals have no sample floor (`telemetry.sample_count.query` + `telemetry.sample_count.minimum`);
- `telemetry.error_rate.query` and `telemetry.error_count.query` are both set, or `telemetry.error_count.query` is set on a connection whose provider is not CloudWatch or Azure Monitor;
- `telemetry.max_staleness_seconds` is set on a CloudWatch or Azure Monitor connection. Only Prometheus checks each sample's observation time; the other providers query a fixed 300-second window, so the bound would be ignored;
- the rollout splits traffic (a canary weight or ramp) but its metrics are aggregate. Set `telemetry.prometheus.canary_selector` or `telemetry.prometheus.canary_job`, a canary preset, or explicit candidate-scoped queries, so the stable revision's traffic cannot mask a failing candidate;
- probe settings or golden-query expectations are set without their URL, or `telemetry.healthz.failure_threshold` exceeds `telemetry.healthz.samples`;
- `telemetry.healthz.url` or `telemetry.golden_query.url` is one the probe would refuse at runtime: not HTTPS, carrying credentials, or resolving to a private, loopback, or reserved address. The plan applies the same check as the probe. A host name that cannot be resolved at plan time produces a warning instead, because the probe re-checks it on every cycle;
- `deployment.promotion_gate` is not `telemetry`, `health`, or `manual`.

At runtime, a reading only counts as evidence when it is present, finite, non-negative, from a single series or row, and fresh. Empty results, `NaN`/`±Inf`, negative values, multi-series or multi-row answers, samples below the sample floor, and samples whose timestamp is further from now than the freshness bound all hold the rollout. None of them ever satisfies the gate.

There is one bounded exception, for error counts. AWS publishes ALB `HTTPCode_Target_5XX_Count` / `HTTPCode_ELB_5XX_Count` and Lambda `Errors` datapoints only for periods that had errors, so a healthy candidate has no error series at all. `FILL(…, 0)` does not help, because a `SEARCH` that matches no metric returns no series to fill. For that case, set `telemetry.error_count.query` instead of `telemetry.error_rate.query`. The gate then divides the count by the sample count read for the same 300-second window and compares the ratio against `telemetry.error_rate.threshold`. When the count query completes and matches no series (CloudWatch) or no rows (Azure Monitor) **and** the sample count meets the floor, the count is read as zero. The decision message records that substitution, for example `error-count series absent for a window with 240 samples (floor 20); read as 0 errors`. Everything else still holds:

| Error-count read | Sample-count read | Decision |
|---|---|---|
| A value | Meets the floor | The rate is count ÷ samples, compared against the threshold. |
| No series or rows, query complete | Meets the floor | 0 errors: the error signal passes. |
| No series or rows, query complete | Empty, multi-series, non-finite or below the floor | Hold. Missing traffic evidence is never read as healthy. |
| Partial or failed result (CloudWatch `PartialData`, `InternalError` or a paged answer; an Azure Monitor `PartialError`) | Any | Hold, as missing evidence. |
| Any | Not configured | Rejected at plan time: an error count needs the sample floor. |

The substitution never applies to `telemetry.error_rate.query`, because an empty ratio cannot tell no errors from no traffic, and no preset uses it. The Prometheus presets reach the same result inside PromQL with `or vector(0)`.

| Parameter | Default | Purpose |
|---|---|---|
| `telemetry.max_staleness_seconds` | `300` | Freshness bound for Prometheus samples, in (0, 3600]. CloudWatch and Azure Monitor read only the last 300 seconds and reject this key at plan time. |
| `telemetry.error_count.query` | — (none) | CloudWatch metric-math or Azure Monitor KQL query for the error *count* over the window, used in place of `telemetry.error_rate.query`. Divided by the sample count; an empty result with the sample floor met reads as 0 errors. Needs `telemetry.error_rate.threshold` and the sample floor. |
| `telemetry.warmup_seconds` | preset (`120` for `honua-http`) | Bake time after the candidate first receives traffic, in (0, 21600]. |
| `telemetry.evidence_grace_seconds` | `900` | How long missing or invalid evidence (provider outage, unconfigured connection, stale or ambiguous data, unreachable probe) is tolerated before the rollout is rolled back, in (0, 3600]. Counted from the end of warmup, or from the last time the telemetry gate passed if that is later. |
| `telemetry.exposure_deadline_seconds` | `1800` | How long a submitted rollout may wait for the candidate to receive traffic. Past it, the rollout is rolled back without the candidate ever being activated. In (0, 7200]. |

Warmup and bake windows start when the backend first reports the candidate serving traffic, not when the operation was created. That exposure time is stored on the operation, so a control-plane restart or lease hand-off resumes the same window rather than restarting it. There is no path on which missing data promotes a rollout: before exposure it holds until the exposure deadline, and after exposure it holds until evidence has been missing for the evidence grace, then rolls back.

## Promotion requirements

A rollout does not auto-promote (cut over to the new revision) until its **promotion gate** is satisfied. The gate is chosen with the `deployment.promotion_gate` parameter and defaults by target kind. This is independent of the automatic-rollback signals above — rollback still fires on a telemetry breach or an unhealthy probe regardless of the promotion gate.

| Gate (`deployment.promotion_gate`) | Default for | What must pass to promote | Telemetry backend required? |
|---|---|---|---|
| `telemetry` | all cloud backends (ECS/ALB, Lambda, Argo Rollouts) | The configured metrics gate (`telemetry.connection` + error-rate/latency thresholds) must clear after warmup. | Yes — a reachable Prometheus/CloudWatch connection. |
| `health` | `honua-compose` (installed Compose project) | The backend's own health gate. For Compose, that is the executor's configured probe URLs. | No. |
| `manual` | — (opt-in) | Nothing automatic. The rollout bakes and holds until an operator calls the promote endpoint. | No. |

Notes:

- **Installed Compose project:** the Compose backend defaults to the `health` gate, so a promotion needs **no** external telemetry backend.
- **Using a private/on-prem Prometheus for the telemetry gate:** the outbound URL guard rejects private/loopback endpoints by default (SSRF hardening). To point a telemetry connection at an on-prem Prometheus (for example `http://prometheus.internal:9090` or a `10.x`/`192.168.x` address), set `AllowPrivateNetworks: true` on that `ControlPlane__TelemetryConnections` entry. This is a per-connection opt-in; the default posture (HTTPS-only, no private destinations) is unchanged for every other connection. Only enable it for a trusted endpoint inside your own network.
- **Manual promotion (escape hatch):** `POST /api/v1/admin/deploy/operations/{operationId}/promote` forces the cutover on a rollout parked in `Reconciling` (or `Submitted`). It requires an interactive human admin session and a current review capability, records the verified operator on the audit trail, and returns `409 Conflict` with a reason when the operation cannot be promoted (not yet submitted, already promoted, rolling back, or terminal). Use it when a gate never clears (for example a metrics connection is down) or when you deliberately run the `manual` gate.

## Post-activation observation window

Promotion is not the end of a rollout's protection. Once a candidate cuts over, the operation stays
non-terminal for a bounded **observation window** (`deployment.protection.observation_window_seconds`,
default 10 minutes, capped at 24 hours) instead of finishing immediately — the same rollback signals
that gated promotion (telemetry breach, unhealthy probe, backend-detected controller failure) keep
running through this window, and the previous revision is kept available so a trigger during the
window can recover deterministically without a second approval. `GET .../operations/{operationId}`
reports the window as a `protection` object on the operation:

| `protection.phase` | Meaning |
|---|---|
| `observing` | The candidate is exposed and being watched; nothing has triggered yet. |
| `protected` | Reserved for a future confirmed-healthy sub-state within the window. |
| `recovering` | A rollback trigger fired and deterministic recovery to `protection.previousRevision` is in progress. |
| `expired` | The window elapsed with no trigger; the deploy is fully committed and the previous revision's retained capacity has been retired. |
| `unavailable` | Recovery (or retiring retained capacity) could not be proven; the operation moved to `ManualInterventionRequired` and needs an operator. |

The window never commits on missing evidence. If the telemetry gate is still waiting for evidence when
the window's deadline arrives, `protection.reasonCode` reads `telemetry-evidence-pending` and the
operation stays in `observing`. It commits once the gate passes, and it rolls back once
`telemetry.evidence_grace_seconds` has elapsed without usable evidence, counted from the end of warmup
or from the last time the gate passed.

`protection.policyDigest` is a hash of the promotion/telemetry/rollback parameters in effect when the
candidate was activated, so drifting that configuration mid-window is detectable; `protection.reasonCode`
carries a bounded, operator-safe code for the current phase.

## Rollback

To return to the previous release when readiness fails, or errors or latency regress:

```bash
helm rollback honua --namespace honua
kubectl rollout status deployment/honua-honua --namespace honua --timeout=600s
```

For deploy-API-managed rollouts, `POST .../operations/{operationId}/rollback` drives the platform backend (re-point alias, shift ALB weights back). Single-instance Docker: restart the previous image tag.

### Agent rollback and restore-gate configuration

Agent-proposed rollbacks (`honua_propose_rollback`) pass through `RestoreGuardedDeployOperationExecutor` so a rollback never starts an older image against an incompatible database schema. Required configuration depends on the deployment target:

| Deployment target | Required restore-gate configuration | Behavior at approval |
|---|---|---|
| Docker Compose (`honua-compose` / `LocalCompose`) | None on the server (`ControlPlane:Restore:Revisions` is bypassed) | The local Compose sidecar verifies the project schema journal, prior image, and pre-migration backup directly. |
| AWS ECS (`honua-aws-ecs-alb` / `AwsEcs`) and other non-Compose targets | `ControlPlane:Restore:Revisions` listing the prior revision and its `MaxSchema`; add the RDS cell restore settings below if rolling back across a reader-incompatible migration | Reads the database schema journal and looks up the exact prior revision string (`DesiredRevision`) in `ControlPlane:Restore:Revisions`. Refuses fail-closed when the journal cannot be read (`restore-readback-incomplete`) or when no matching `Revision` entry exists (`restore-backup-schema-ahead`). If all applied migrations are compatible with `MaxSchema`, deploys the prior revision directly; otherwise requires a verified pre-migration RDS snapshot (`backupId`) and the RDS cell restore settings before starting the prior image. |
| AWS Lambda (`honua-gitops-aws-lambda` / `AwsLambda`) | `ControlPlane:Restore:Revisions` for schema-compatible image rollbacks | Verifies schema compatibility against `ControlPlane:Restore:Revisions` as above. If a pre-migration database restore is required, refuses with `restore-retarget-unsupported` because Lambda targets have no product restore executor. |

When restore readiness fails at plan time, the rollback proposal still records the typed refusal code and configuration requirement in `blockingReasons` (and `honua_propose_rollback` returns them in `blockingReasons` and `message`). Approving a proposal whose restore readiness is refused transitions the proposal to `Failed` without starting the prior image and returns HTTP `409 Conflict` (`application/problem+json`) with the typed `code`, `detail`, and `blockingReasons`.

Map each rollback-eligible prior revision in `ControlPlane:Restore:Revisions` using the exact ordinal string recorded as the target's prior `DesiredRevision` (for example, the pinned image digest or artifact reference) and its maximum supported schema migration number (`MaxSchema`):

```bash
ControlPlane__Restore__Revisions__0__Revision=ghcr.io/honua-io/honua-server@sha256:...
ControlPlane__Restore__Revisions__0__MaxSchema=242
```

For an RDS-backed cell (such as ECS) that also uses the product restore executor to roll back across a reader-incompatible migration, configure the rest of the `ControlPlane:Restore` section alongside `ControlPlane:Restore:Revisions`:

- `ControlPlane:Restore:CellPrefix` — bounded cell prefix ending in `-` (at most 38 characters before the trailing hyphen, no path separators); scopes snapshot, secret, and subnet-group ownership.
- `ControlPlane:Restore:ConnectionSecretId` — Secrets Manager secret identifier (scoped to `CellPrefix`) retargeted to the restored RDS instance.
- `ControlPlane:Restore:DbSubnetGroupName` — RDS DB subnet group name scoped to `CellPrefix`.
- `ControlPlane:Restore:RdsSecurityGroupIds` — authorized VPC security group IDs (`sg-...`) attached to the replacement RDS instance.
- `ControlPlane:Restore:AuditPath` — file path where restore audit lines are persisted.
- `ControlPlane:Restore:CustomerProbeUrl` — HTTPS readback URL that must return HTTP 200 with a non-empty body after the prior image starts.
- `ControlPlane:Restore:EnvironmentTag` — environment tag applied to the restored instance (default `cert`; must match `ControlPlane:Restore:AllowedEnvironmentTags`, default `cert`, `demo`, `staging`, `prod`, `production`).
- `ControlPlane:Restore:RdsWaitSeconds` (default `1200`) and `ControlPlane:Restore:ImageWaitSeconds` (default `600`) — wait budgets for RDS availability and prior-image readiness.

The executor refuses a restore when the security groups are absent or the cell prefix cannot
fit a unique replacement instance ID. A restore that fails before it submits anything to the
provider (for example, an audit write or cell-scope check fails), or whose RDS restore request
RDS rejects outright (for example, missing permissions or an unknown subnet group), releases the
cell on the next deploy or restore. A restore that fails after RDS accepted a restore, when the
RDS response was lost, or after a prior-image deploy was submitted to a cloud target retains the
cell ownership record for operator investigation, and deploy create, submit, promote and
rollback are refused with a conflict that names the restore while it remains.

To clear it, first confirm the cell is quiet: no restored RDS instance is still being created
or modified, and the restore's deployment, if it has one, has finished. Then a person with
deploy approval authority approves the `release-cell` action on the failed restore operation
(Admin API operation `releaseRestoreCell`), with the approval review opened from an interactive
Console session. API keys and MCP tokens cannot release a cell. The approval is recorded on the
restore, and the next deploy or restore clears the cell. A restore that has not failed or ended in
manual intervention, or whose deployment is still running, cannot be released.

The executor saves the host that the connection secret names before it points the secret at the
restored database. If the change cannot be confirmed, or the deployment of the prior image fails or
is rolled back, the executor points the secret back at the original database and then marks the
restore `Failed`. Tasks that started while the secret named the restored database keep using it, so
replace them. When the provider does not answer while the executor reads the secret or puts it back,
the executor repeats the step for up to 30 minutes. A change to the restored database that cannot be
confirmed is not repeated: the executor undoes it.

The restore ends in `ManualInterventionRequired`, and the cell stays closed, when the secret cannot
be put back, when it names a database that the restore did not select, or when the deployment of the
prior image itself needs manual intervention. If the prior image was deployed but the final check
fails, the restore is `Failed` and the secret keeps naming the restored database, because the running
image uses it. In every case `currentPhase` on the operation names the step that failed and what is
known about the database in the secret. If the executor finds another database in the secret
when it puts the secret back, `currentPhase` says so without naming that database. When the executor
leaves the secret as it is, `currentPhase` says where the secret was last pointed, so check the
secret itself before you change it.

Restore progress is recorded durably. After a restart, the executor resumes a known
RDS restore or deployment from its checkpoint. If interruption leaves the provider
submission outcome uncertain, the operation fails and requires operator attention;
it does not submit another restore blindly. Inspect the operation and the database
before attempting recovery. Success is recorded only after the restored deployment
and its protection window complete and the restore is verified.

The packaged Compose recovery test starts the candidate with two separate KMS
keys, backs up PostgreSQL, and replaces the database. It checks that a different
ring key causes startup to fail and that the original keys let a new container
using the same image recover its data. Qualifying a cross-version rollback
requires a restore with the specific prior and candidate images under the same
key custody format.

### Manual Compose rollback to rc.1

The published rc.1 image and the private schema-140 test fixture predate managed
key custody. Recover an installation from that period with its own image,
configuration, key material and matching database backup. The archived
procedure covers the historical rc.1 and rc.2 images.
[Historical Compose rollback procedure](https://github.com/honua-io/honua-server/blob/0399f30e76e97a1c2bed4bdf4871603616998183/docs/guides/deploy/upgrade-and-rollback.md#manual-compose-rollback-to-rc1).

### Rollback target eligibility

Before you roll back the image, check that the target image can protect itself
against the schema it will find. Image rollback never reverses migrations.

- **The previous release is eligible without a restore** when both releases are
  later than 2026.1-rc.2.
- **Anything older needs its matching backup first**
  ([Back up and restore](backup-and-restore.md)). That includes 2026.1-rc.2 and
  earlier, and any target more than one release back.
- **A removal does not block the previous release.** A server accepts a
  contract migration it does not ship when it ships the additive migration that
  the contract completes. It refuses every other contract migration, and any
  script marked `-- honua:reader-incompatible`. The Compose executor and the
  approved-rollback restore gate are stricter: they treat every contract
  migration as needing a restore.
- **`honua-2026.1` is not a safe rollback target across any migration.** Its
  server image (honua-server `f897700`, schema 106) predates the schema-reader
  guard. On a newer database it starts and serves without refusing, even
  across contract-phase migrations, so nothing stops an unsafe rollback. The
  only safe path back to 2026.1 is to restore the backup you took before you
  upgraded. Pin rollback targets by digest. The tag named in the 2026.1 release
  notes has since moved to a rebuild (honua-io/honua-release#776).

### Rollback boundaries

These migrations are reader-incompatible. A server that does not ship one refuses to start
against a database it was applied to, with `schema_reader_incompatible` naming the script.
To roll back across one, restore the backup you took before the upgrade
([Back up and restore](backup-and-restore.md)).

| Migration | Servers that refuse | Why |
| --- | --- | --- |
| `142_CreateAiFinancialAccounting.sql` | 2026.1-rc.1 and earlier | Financial-mode writer fences need the matching financial admission contract. |
| `144_RenameGeoServicesRestSourceKind.sql` | 2026.1-rc.1 and every earlier build | Stored migration source kinds become `geoservices-rest`, and older servers read only `arcgis-geoservices-rest`. |
| `260_DropRasterDataPayload.sql` | 2026.1-rc.2 and earlier | Raster pixels move out of the column those servers read. |

These migrations all predate the first upgradable release, so a supported upgrade never crosses one. See
[Releases that cannot be upgraded](#releases-that-cannot-be-upgraded).

After migration 144, servers older than the release that ships it (2026.1-rc.1 and every
earlier build) refuse to start against the database; restore from the pre-upgrade backup to
roll back.

### Rollback completion proof

Moving traffic back is not enough for a rollback to report `RolledBack`. The operation stays `RollbackRequested` (`reason=rollback.awaiting_data_plane` in its current phase) until three things hold on the restored target:

- the serving revision is the operation's prior revision;
- at least one restored endpoint is healthy;
- a functional query against the restored target returns the expected answer.

The functional query is not inferred. Configure it on the deploy operation's parameters, or the rollback cannot be proven:

| Parameter | Used by | Purpose |
|---|---|---|
| `telemetry.golden_query.url` with `telemetry.golden_query.expected_contains` or `expected_sha256` (and optionally `forbidden_contains`) | Cloud backends; also the candidate correctness gate | Public HTTPS query and expectations. They must also hold for the restored prior revision. |
| `rollback.functional_query.expected_contains`, `rollback.functional_query.expected_sha256`, `rollback.functional_query.forbidden_contains` | Cloud backends | Rollback-only expectations for the `telemetry.golden_query.url` query. Each is read only when the matching `telemetry.golden_query.*` expectation is not set. |

An expectation the correct answer cannot meet, such as the same text as both expected and forbidden, makes every rollback fail. The rollback window is `deployment.rollback.observation_timeout_seconds` (default 300, at most 1800). If proof does not arrive in time, the operation does not report a restore. It becomes `Failed` with `rollback.functional_query_failed` when the functional query got a wrong answer, an error envelope or no answer from the restored target. It becomes `ManualInterventionRequired` with `rollback.functional_query_unproven` when no functional query was configured or attempted, with `rollback.readiness_unproven` when no restored endpoint was healthy, or with `rollback.identity_unproven` when restored endpoints are healthy but the restored revision identity could not be proven. A serving revision that is not the prior one is `ManualInterventionRequired` with `rollback.identity_mismatch` at once.

To return to an image that is not [eligible](#rollback-target-eligibility), stop all database writers and restore its matching verified backup before starting it. Validate schema/version alignment and retained data, then readmit traffic — see [Back up and restore](backup-and-restore.md).

### Catalog activations

Each task watches a catalog change for 30 minutes after it is activated and compares serving errors per task before and after it. When errors regress, the server logs an error naming the activation and ends the watch; it does not change the catalog. Setting `ControlPlane:AutomaticCatalogRollback` (`ControlPlane__AutomaticCatalogRollback=true`) lets it restore the previous catalog document as a new revision instead, and then purge the CDN. Even then, a restore that would change access, lifecycle, editing, protocol, storage-binding or connection settings is refused and logged, because serving telemetry is not evidence for an access decision; review and revert such a change yourself.

## Verify

> Open `/healthz/ready` in a browser, then run `GET /api/v1/admin/deploy/preflight` in the authorized [API explorer](../../reference/openapi-and-explorer.md).

Expected: `Ready`, then a preflight payload with `readyForCoordinatedDeploy: true` and no pending migrations.

## Troubleshoot

- **New pods never ready after upgrade** — check logs for migration failure; fix forward or restore the matching database backup before recovering to an older image.
- **Preflight reports pending migrations you didn't expect** — the image tag is newer than intended, or a prior out-of-band migration run was skipped; reconcile via `GET /api/v1/admin/observability/migrations` before proceeding.
- **Deploy operation stuck in `Reconciling`** — the platform hasn't converged (ECS draining, Argo mid-ramp) or telemetry hasn't accumulated minimum samples; check `GET .../operations/{operationId}` for the specific pending gate. If the promotion gate can never clear (a `telemetry`-gated target whose metrics connection is unreachable, or a `manual`-gated rollout), force the cutover with `POST .../operations/{operationId}/promote`. Installed Compose targets (`honua-compose`) promote on the health gate by default and need no telemetry backend — see [Promotion requirements](#promotion-requirements).
- **Rollback returns `ManualInterventionRequired`** — read the reason in the operation's current phase. With no captured previous revision, re-point the alias/weights/slot manually through the cloud console or CLI. With `rollback.functional_query_unproven`, traffic may already be back on the prior revision but nothing proved it answers correctly: verify it yourself, and set the functional query parameters in [Rollback completion proof](#rollback-completion-proof) on later deploys.
- **Rollback stays `RollbackRequested`** — routing converged but the restored target has not passed the [completion proof](#rollback-completion-proof) yet; it settles when the proof passes or the rollback window ends.

## Next steps

- [Back up and restore](backup-and-restore.md)
- [Monitor Honua Server](monitoring.md)
- [Cloud deployments](cloud-deployments.md)

### Investigation incident references

`193_AllowIncidentInvestigationReferences.sql` adds companion tables for incident links and pinned incident versions. It preserves the existing investigation tables, discriminator checks and identifiers. Apply the migration before deploying the incident-writing API. Older images continue reading their original tables; incident references remain stored in the companion tables and become visible again when an incident-capable image is deployed. The shared pin and link sequences prevent identifiers from colliding across the original and companion tables. This migration does not establish a general image rollback guarantee.

The companion tables follow the existing investigation family. When a deployment configures a different schema but the original migration created the investigation tables in `honua`, the new tables stay in `honua` alongside them. The migration does not move existing investigation data.
