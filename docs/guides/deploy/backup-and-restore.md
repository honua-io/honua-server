---
type: guide
title: "Back up and restore"
description: "Inventory the deployment's durable state, take a PostGIS backup, and plan a restore that accounts for referenced file/object bytes as well."
resource: "honua://capability/dr.backup-automation"
---
# Back up and restore

Inventory the deployment's durable state, take a PostGIS backup, and plan a
restore that accounts for referenced file/object bytes as well.

> **2026.1 boundary:** Full-platform recovery is **not a qualified procedure in
> 2026.1**. The PostgreSQL and file-storage commands on this page are component
> procedures, not proof of complete platform recovery, and a same-container
> restart test does not establish recovery after primary storage is destroyed.

On an AWS Launch Stack install the stack takes the backups; follow [Launch Stack (AWS)](#launch-stack-aws) for what it covers and how to restore. The commands below are for self-managed installs.

**Prerequisites:** `pg_dump`/`pg_restore` matching your server's PostgreSQL major version, and credentials for the Honua database.

**Edition boundary:** Essential backup, restore and recoverability are baseline product obligations in every edition. Enterprise adds advanced scheduling, failover automation, governance and reporting; it does not make basic recovery paid-only. See [commercial boundaries](../../concepts/editions-and-licensing.md#commercial-boundaries-for-20261).

## Where state lives

| Store | Contents | Backup need |
|---|---|---|
| PostGIS database | Features, layers, service metadata, connections, roles, database-backed audit data, migration journal, enabled transactional outbox rows, background jobs with their queue, logs and geoprocessing result packages, version reconcile/post job status, workflow definitions/runs/watermarks, proposals and operation state | Dump/PITR plus the matching restore point for every other enabled store; PostgreSQL is not the only durable substrate |
| File storage (`FileStorage__Provider`) and other configured output stores | Uploaded files, attachments and job/workflow output bytes referenced by database records; local volumes or object storage | Preserve the actual referenced bytes and object versions, including outputs outside the default file-storage volume; replication alone is not a historical recovery point |
| Deployment configuration and recovery keys | Store locations, namespaces, image/config versions and access to encryption/signing keys and secrets needed to read restored state | Retain the exact configuration revision and every key below, with each historical version used by live data or retained backups. Record provider key identifiers and the recovery procedure in the manifest. Store credentials separately. |

Restore these keys with the database; without them the restored records cannot be read:

| Setting | Protects |
|---|---|
| `Operations__SecretChannel__KeyRingProvider` | Selects `AwsKms` or `VaultTransit` for the two wrapping keys below |
| `Operations__SecretChannel__AwsKmsKeyArn` or `Operations__SecretChannel__VaultTransitKey` | The operation key ring stored in the database: sign-in providers, rate-limit and agent-authority policies, sessions, job secrets and recorded approvals |
| `Operations__SecretChannel__AwsKmsConnectionKeyArn` or `Operations__SecretChannel__VaultTransitConnectionKey` | Saved connection credentials |
| `AuditLog__ChainVerification__Key` | Signing and verification of the restored audit-log hash chain (required on startup once keyed rows exist) |
| `AuditLog__ChainVerification__PreviousKey` | Retired audit-chain keys, so rows signed before a key rotation continue to verify: one key, or several separated by commas with the most recently retired first; an empty entry between commas stops the server from starting |

To rotate the audit-chain key, set the new key as `AuditLog__ChainVerification__Key` and put the old one at the front of `AuditLog__ChainVerification__PreviousKey`. Keep every retired key there for as long as rows signed with it remain in the audit log or in a retained backup. Finish the rollout within one hour: verification accepts rows signed with a retired key for one hour after the first row signed with a newer key, and reports any that follow. The same limit applies to a published chain head that a retired key signed. Never make a retired key the current key again: verification then reports rows signed with the key it replaced, unless they were written within one hour of the first row signed with the reinstated key. Generate a new key instead.

A restored database can end before the audit chain head published to object storage, and audit verification then fails. After you confirm the restore point, move `audit-chain/head.json` aside and keep it with the restore record. The next check publishes a new head.

Startup refuses when it cannot read the restored key ring or a saved connection, and names the check that failed. A server without managed wrapping keys (the repo Compose stack in Development) uses process-local keys that are new on every start and are never stored. Records it protected cannot be recovered by any key, so startup refuses a database that holds them. Configure managed wrapping keys before saving any state that must survive a restart or restore.

Application replicas are replaceable only when their durable bytes live on the
declared persistent stores. Inventory container-local uploads/outputs before
replacement; the older Compose migration below covers a known exception.

## Consistent recovery set

For Local Docker, inventory named volumes and any external buckets. For AWS
ECS-small or another managed placement, inventory the database, object stores
and infrastructure/secret configuration actually used. A managed database
backup does not cover its bucket neighbors. Enabled Preview features still count when they store durable state.

1. Record the release lock and server/worker image digests, PostgreSQL
   version, database/schema identities, output locations, retention/TTL policies, and all enabled durable features. Identify
   the recovery owner and backup mechanism for each store.
2. Fence new submissions and writes, pause scheduled producers, and drain
   accepted jobs and outbox deliveries where possible. Record unresolved queued,
   running and pending work by stable ID. Stop every server replica, GP worker,
   workflow scheduler, outbox dispatcher and external writer before snapshots;
   blocking HTTP traffic alone does not stop background mutations.
3. While writers remain stopped, capture PostgreSQL and file/object recovery
   points as described below.
4. Bind the recovery set to one backup ID with per-store capture times, artifact
   checksums or provider snapshot/object-version IDs, completion status, and the
   queued/running/outbox/output inventory. Record retention policies and restore
   delay, and treat expired records as unavailable rather than extending
   retention by editing rows. If writers could not be quiesced or
   store points cannot be reconciled, record that inconsistency; do not label the
   set a complete platform backup.
5. Verify independent backup access, then rehearse restoration into isolated
   replacement stores with production writers fenced out. Keep the original
   recovery set immutable. A backup listing or successful snapshot command is
   insufficient; record the destructive-restore and application-value assertions
   with the backup evidence.

This is the required consistency plan, not a certified restore recipe for
every provider. If the selected provider has no supported recoverable backup,
or any enabled durable store is omitted, that topology's full-platform
recovery remains **not qualified in 2026.1**.

## Steps

These component commands assume the writers above are stopped and the backup
ID already identifies the matching output recovery points.

1. Dump the database. A compressed custom-format dump restores selectively and in parallel.

```bash
PGPASSWORD=replace-with-db-password pg_dump \
  -h db.example.com -U honua -d honua \
  --format=custom --file=honua-$(date +%Y%m%d).dump
```

2. For point-in-time recovery, configure WAL archiving or the managed provider's PITR and verify its retention and restorable window. Application-level dumps then become your portable/offsite layer. Select a database recovery point consistent with the other stores; independent latest snapshots need not agree.

```bash
psql -h db.example.com -U honua -d honua -c "SHOW archive_mode;"
```

3. If you use local file storage, snapshot the volume alongside the database dump so attachments and uploads stay consistent with metadata.

```bash
STORAGE_VOLUME="${HONUA_STORAGE_VOLUME_NAME:-${COMPOSE_PROJECT_NAME:-honua}_honua_storage}"
ARCHIVE="honua-files-$(date +%Y%m%d).tar.gz"

# Fail rather than letting `docker run -v` silently create a new empty volume.
docker volume inspect "$STORAGE_VOLUME" >/dev/null
SOURCE_FILE_COUNT=$(docker run --rm -v "$STORAGE_VOLUME":/data:ro alpine \
  sh -c 'find /data -type f | wc -l')
docker run --rm -v "$STORAGE_VOLUME":/data:ro -v "$PWD":/backup alpine \
  tar czf "/backup/$ARCHIVE" -C /data .

# Prove the archive is readable and contains the same number of files.
tar tzf "$ARCHIVE"
ARCHIVE_FILE_COUNT=$(tar tzf "$ARCHIVE" | grep -vc '/$' || true)
test "$SOURCE_FILE_COUNT" -eq "$ARCHIVE_FILE_COUNT"
```

The repo Compose file mounts this named volume at `/var/lib/honua/storage` and
sets its engine-level name from `HONUA_STORAGE_VOLUME_NAME`, defaulting to
`<project>_honua_storage` (from `COMPOSE_PROJECT_NAME`) so separate Compose
projects on one host do not share a volume. A zero file count is
valid only when the deployment intentionally has no uploads or attachments; record
that fact with the backup evidence rather than assuming an empty archive is correct.

## Restore sequence

1. Fence traffic and stop all writers listed in the consistent recovery set, including GP workers, schedulers and outbox dispatchers. Select a complete recovery set and preserve evidence of the failed state. Use isolated replacement stores; the following commands overwrite target data and must never point at a still-serving store.
2. Restore the dump into a clean database:

```bash
PGPASSWORD=replace-with-db-password pg_restore \
  -h db.example.com -U honua -d honua --clean --if-exists honua-20260609.dump
```

3. Restore the file-storage volume or bucket from the matching snapshot. For the
   repo Compose path, keep Honua stopped and restore into the existing declared volume:

```bash
STORAGE_VOLUME="${HONUA_STORAGE_VOLUME_NAME:-${COMPOSE_PROJECT_NAME:-honua}_honua_storage}"
ARCHIVE=honua-files-20260609.tar.gz
docker volume inspect "$STORAGE_VOLUME" >/dev/null
docker run --rm -v "$STORAGE_VOLUME":/data -v "$PWD":/backup:ro alpine \
  sh -c 'find /data -mindepth 1 -delete && tar xzf "/backup/$1" -C /data && chown -R 1001:1001 /data' \
  restore "$ARCHIVE"
```

4. Restore output bytes held outside the file-storage snapshot too. Keep workers fenced if job records, queue membership or output references disagree; use the loss expectations below to reconcile instead of guessing values or blindly resubmitting work.
5. Invalidate database-backed operation credentials, sessions, pending sign-ins, OAuth grants, job tokens and temporary download handles before starting Honua. Preserve principal revocation markers and the replay ledger. Set `HONUA_RESTORE_SCHEMA` to the recorded schema if it differs from `honua`. The deletion commits atomically. Read the count through a new connection.

```bash
set -e
: "${HONUA_RESTORE_DSN:?Set the isolated restored database DSN}"
psql "$HONUA_RESTORE_DSN" -X -v ON_ERROR_STOP=1 -v schema="${HONUA_RESTORE_SCHEMA:-honua}" <<'SQL'
BEGIN;
DELETE FROM :"schema".operation_secrets;
DELETE FROM :"schema".security_tokens WHERE kind <> 'PortalPrincipalRevocation';
COMMIT;
SQL
remaining="$(psql "$HONUA_RESTORE_DSN" -XAt -v ON_ERROR_STOP=1 -v schema="${HONUA_RESTORE_SCHEMA:-honua}" <<'SQL'
SELECT (SELECT count(*) FROM :"schema".operation_secrets)
     + (SELECT count(*) FROM :"schema".security_tokens WHERE kind <> 'PortalPrincipalRevocation');
SQL
)"
test "$remaining" = 0
```

   Record the UTC time when the last replica capable of issuing gRPC attachment URLs stopped. Keep the anonymous attachment download route and access to the restored attachment objects fenced until at least five minutes have elapsed on synchronized clocks. Local links remain valid against the restored Data Protection keys until their embedded expiry. Cloud attachment URLs can reach object storage directly. Where other features issue longer-lived object URLs, keep those objects fenced until their own maximum expiry or revoke access at the storage provider.

   Reapply principal and API-key revocations since the snapshot from an independent audit record. Reconcile queued/running jobs, pending deliveries and already-produced effects against their external records. If a decision or revocation cannot be reconstructed, keep the affected identity or execution path disabled. Require a fresh sign-in or authorization before issuing replacement credentials. For a Compose executor restore, the executor writes the backup ID into `restore-pending` in its configured backup directory before replacing the database. An operator clears that file only after verifying the zero count, schema, revocations and work state, then resumes the approved image operation. The executor also records the time it fenced attachment issuance in the modification time of `attachment-issuance-stopped` in the same directory. Leave that file in place. The executor checks it across restarts and permits image operations only after the attachment URL lifetime has elapsed.

6. Apply the recorded application and worker configuration revision and grant the recovery identity access to both original wrapping keys and their retained versions. Point the configuration at the replacement stores. Start the matching Honua version only in the isolated recovery environment with external side effects fenced: startup can resume background work. Migrations run automatically at startup and roll the restored schema forward to match the running version; set `HONUA_SKIP_MIGRATIONS=true` only if you intend to run them out-of-band, and check state via `GET /api/v1/admin/observability/migrations`. Startup also compares the journaled core-schema floor with its required physical tables and storage policy. For a non-default `Database:Schema`, the numbered adoption migration moves complete legacy guarded families forward and rejects partial or duplicate source/target state. This move is contract-gated on an existing database: keep restored traffic fenced, drain older nodes, review `GET /api/v1/admin/deploy/preflight`, and supply the reported one-shot `HONUA_APPROVE_CONTRACT_MIGRATIONS` nonce before apply. A partial restore or hand-created core object fails readiness/startup; Honua never repairs that mismatch from an ordinary store read or write. Reconcile the restore through the numbered migrations before readmitting traffic.
7. If a CDN is in front of the server, invalidate it in full before readmitting traffic. Purge-backed and generation-addressed tiles are kept at the edge for up to a day (`SharedCache__PurgeBacked__Tile__SharedMaxAgeSeconds` and `SharedCache__GenerationTile__SharedMaxAgeSeconds`, default 86400), a restored database hands out tile generations again that the edge stored after the backup point, and the edge still holds responses from after the backup point; restarting the same release does not purge it. Run the `admin.cache.invalidate` operation with scope `all` (MCP tool `honua_admin_cache_invalidate`, signed in with an administrator's Console API key). The server submits the purge to the CDN; keep traffic fenced until the invalidation shows as completed in the CDN ([Cache behind a CDN](cdn-caching.md)).
8. Complete the value and work-state verification below, record all losses and replay decisions, then separately authorize production cutover and re-enable submissions, workers and external delivery. Readiness alone does not authorize replay of uncertain work.

## Verify

```bash
psql -h db.example.com -U honua -d honua -c "SELECT PostGIS_Version();"
```

> Open `http://localhost:8080/healthz/ready` in a browser.

Expected: a PostGIS version row, then `Ready`. These establish component
availability only. Query a known restored layer and assert independently
recorded feature IDs, counts, attribute values, geometry/ordinates and SRID;
compare attachment/output bytes with the saved checksums. For enabled raster
outputs, verify pixel values, nodata and metadata as well. Compare queued,
running and terminal job IDs, logs, workflow state, result references and
outbox status against the recovery-set inventory, including expired/missing
records. Verify restored output references resolve to the intended bytes.

### Isolated key rotation and recovery rehearsal

Use only synthetic data and disposable infrastructure for this rehearsal. The
production restore sequence above revokes every restored operation credential.

1. Record the deployment revision, immutable wrapping key identifiers and the
   identity performing backup. Register a saved connection, use it to query a
   fixture layer, and exercise a protected operation credential whose expiry
   outlasts the rehearsal. Back up PostgreSQL and all referenced bytes.
2. Rotate the wrapping key material in place under the original provider key
   identifiers. Keep the versions needed by the pre-rotation backup. Take a
   second backup after confirming that new writes use the rotated provider.
3. On a clean host, independently restore each backup into an empty replacement
   database and apply its exact recorded configuration revision. Start Honua with
   a separate recovery workload identity scoped to the two wrapping keys. Verify
   the saved connection by querying its fixture layer and exercise the synthetic
   credential before it expires. Capture the provider audit events for wrapping
   key identifiers, versions where reported, and the recovery identity. Exclude
   credentials and protected payloads from the evidence.
4. Repeat startup against the isolated restore with a workload identity denied
   decrypt access to either wrapping key. Confirm the service cannot become
   ready in both denial cases. Destroy the disposable copies and credentials
   after recording the result.

### Recovering from permanently lost wrapping keys

Normal key rotation happens in place inside AWS KMS or Vault Transit under the
same immutable key ARN or Transit key name while retaining historical key
versions for surviving rows and backups.

If the operation key-ring wrapping key is permanently destroyed and no backup
can be decrypted, startup refuses to run so unreadable secrets and policies are
not silently orphaned. To start over with a replacement managed key ring without
dropping spatial data, stop all serving replicas and workers, configure the
replacement managed wrapping key, and run a one-off container task with explicit
confirmation:

```bash
docker run --rm \
  -e ConnectionStrings__DefaultConnection="$HONUA_DSN" \
  -e Operations__SecretChannel__KeyRingProvider=AwsKms \
  -e Operations__SecretChannel__AwsKmsKeyArn="$REPLACEMENT_RING_KEY_ARN" \
  -e Operations__SecretChannel__AwsKmsConnectionKeyArn="$CONNECTION_KEY_ARN" \
  -e AuditLog__ChainVerification__Key="$AUDIT_CHAIN_KEY" \
  -e HONUA_RESET_KEY_RING=true \
  -e HONUA_RESET_KEY_RING_CONFIRM=RESET-OPERATION-KEY-RING \
  -e HONUA_RESET_KEY_RING_ACTOR="ops-lead" \
  -e HONUA_RESET_KEY_RING_REASON="Replacement key ring after KMS key loss" \
  ghcr.io/honua-io/honua-server:latest
```

The command verifies the replacement wrapping key before modifying the database,
refuses to run without `HONUA_RESET_KEY_RING_CONFIRM=RESET-OPERATION-KEY-RING`,
atomically clears the operation key ring and every table it protects
(`data_protection_keys`, `operation_secrets`, `configuration_documents`,
`configuration_document_revisions`, `security_tokens`, `execution_jobs`,
`workflow_definitions`, `workflow_runs`, and `operation_proposals`), records a
hash-chained `key_ring.reset` audit event in `honua.audit_log`, and prints a
JSON summary with per-table discarded counts and the exact `reentryChecklist`:

- Re-configure OIDC / external sign-in providers and rate-limit or agent-authority policies.
- Add the lost revocations to the client-certificate trust profiles, disable again the mappings that an administrator had disabled, and enable the profiles. They come back from configuration as disabled. If administrators can sign in only with a client certificate, set `Authentication__ClientCertificates__Mode=Optional` and use an administrator API key until the profiles are enabled.
- Re-apply principal and API-key revocations from independent audit records.
- Require users to sign in again (sessions, pending sign-ins, OAuth grants, and temporary download handles are cleared).
- Re-issue one-time operation credentials and reconcile/re-submit queued jobs, workflows, and pending proposals.
- Saved connection credentials use their separate managed wrapping key and are not modified by an operation key-ring reset.

### Expectations after destructive state loss

| Work at the recovery boundary | Operator expectation and required disposition |
|---|---|
| Queued jobs | Only records and queue entries retained at the recovery point and still within retention can be recovered. Submissions after that point, or lost/expired records, may be absent. PostgreSQL cannot reconstruct them; reconcile against the submission inventory before deliberate resubmission. |
| In-flight jobs/workflows | A recovered running record may have an obsolete worker lease/heartbeat and may be retried or failed by reconciliation. Effects completed after the snapshot can already exist elsewhere. Do not assume exactly-once replay or automatic recovery of missing records; inspect committed effects and use the operation's supported idempotency/retry contract, or record manual intervention. |
| Terminal jobs and output references | Restored metadata does not restore output bytes, and restored bytes do not recreate lost result packages. Missing/expired references, partial outputs and unreferenced output objects require reconciliation against the manifest; do not report such jobs as verified successful or publish partial output as complete. |
| Transactional outbox work | PostgreSQL restores rows/statuses at its selected point. A delivery completed after that point can be pending again; work committed after the point may be lost. External consumers are not rolled back with the database. Reconcile destination acknowledgements and stable event IDs before enabling dispatch; expect possible duplicate delivery and apply consumer deduplication. Do not mark rows delivered merely to clear a backlog. |
| Proposals and operation evidence | They return with the restored database, including their policy/approval/audit context. A missing or expired proposal/operation is not approval to execute; obtain a newly reviewed action where needed after reconciling prior effects. |

The transient-restart contract below applies only while the original durable
records survive. It does not promise no lost jobs, exactly-once side effects,
or reconstruction after destruction of the primary state.

### Upgrading an older Compose quickstart

Earlier Compose quickstarts stored local files under the container's
`/tmp/honua-storage` and did not mount that directory. Before replacing the old
container, quiesce writes at the edge or through a maintenance window, then copy
any surviving files from the still-running container before stopping it:

```bash
OLD_HONUA_CONTAINER=$(docker compose ps -q honua)
test -n "$OLD_HONUA_CONTAINER"
mkdir -p honua-storage-migration
docker cp "$OLD_HONUA_CONTAINER:/tmp/honua-storage/." honua-storage-migration/
docker compose stop honua
```

After updating the Compose file, create the new named volume and copy the files
into it before starting Honua:

```bash
STORAGE_VOLUME="${HONUA_STORAGE_VOLUME_NAME:-${COMPOSE_PROJECT_NAME:-honua}_honua_storage}"
docker volume create "$STORAGE_VOLUME" >/dev/null
docker run --rm -v "$STORAGE_VOLUME":/data -v "$PWD/honua-storage-migration":/source:ro alpine \
  sh -c 'cp -a /source/. /data/ && chown -R 1001:1001 /data'
docker compose up -d
```

If the old container has already been deleted, its tmpfs contents cannot be
recovered; restore the matching file-storage backup instead.

## Troubleshoot

- **`pg_restore` errors on missing extension** — create `postgis` in the target database first: `CREATE EXTENSION IF NOT EXISTS postgis;`.
- **Server starts but layers are empty** — the dump predates the data, or you restored into the wrong database; check `ConnectionStrings__DefaultConnection` matches the restored host.
- **Startup migration failure after restore** — the restored schema is newer than the deployed image (you restored a dump taken under a later release); deploy the matching or newer application version.
- **Attachments 404 after restore** — file-storage snapshot not restored or `FileStorage__*` settings point at a different bucket/volume.
- **Startup refused: `Managed-key startup validation could not verify ...`** — the configured workload identity cannot access the wrapping key, the wrapping key identifier does not match the key that protected the restored database, or a persisted key-ring row is missing for existing protected records. Confirm `Operations__SecretChannel__*` matches the original immutable KMS key ARNs or Vault Transit key names and that the workload identity has encrypt/decrypt permission. If the operation key-ring wrapping key is permanently lost, follow [Recovering from permanently lost wrapping keys](#recovering-from-permanently-lost-wrapping-keys).
- **`Configuration document <kind>/<key> at revision <n> cannot be decrypted`** — the server encrypts each saved setting for its kind, key and revision. Either the operation key-ring key is not available, or the row was not written by the server for that revision. Make the key available again and restart the server, or restore the full dump. If only this setting is lost, replace it with an administrator API key. `GET /monitoring/health/comprehensive` reports `saved-settings` as degraded, with the kind and key of each lost setting, until you do.
  - Server settings (`runtime-server-settings`): save them again. Until then the public catalog is closed, and the record limit goes back to the configured maximum, which can be higher than the one you saved. Send every field you use: a field you leave out goes back to its default, and the public catalog stays closed.
  - Browser origins (`runtime-cors`): save them again. Until then every browser origin is refused.
  - Agent limits (`agent-authority-ceiling`): save the limit of each agent again until the check clears; the key is a hash, so it does not name the agent. Until then no agent operation that checks a limit works.
  - Identity providers (`oidc-provider`): create the provider again, then delete the one the message names (`DELETE /api/v1/admin/oidc/providers/<key>`). A license for one provider refuses the second, so delete first there. Do both steps together, while no users are on the server. Until then nobody can sign in through that provider; it still counts as configured.
  - Rate-limit policies (`rate-limit-policy`): delete the one the message names (`DELETE /api/v1/admin/rate-limits/<key>`), then create it again. Until then that policy does not apply, and the requests it covered are held to the next matching policy or the global limit, which can be higher. The other policies keep applying.
  - Any other kind: delete its row, `DELETE FROM honua.configuration_documents WHERE kind = '<kind>' AND key = '<key>';`, then save the setting again. If administrators must sign in with a client certificate and `client-certificate-trust` is unreadable, the whole admin API refuses them, so use this SQL. A lost trust profile loses its saved revocations, and a principal mapping that an administrator had disabled comes back enabled. The server creates a profile again from configuration only after its `client-certificate-trust-configured` row is also gone or `Authentication__ClientCertificates__TrustProfilesRevision` has gone up. The new profile stays disabled, the log says that it was created again, and `saved-settings` stays degraded, until an administrator adds the lost revocations, disables those mappings again and saves the profile as enabled. Send `"enabled": false` with each save until then: a save that leaves the field out enables the profile. The server creates the profile, and starts to report it, when it first checks a client certificate or an administrator lists the profiles. If you do not want the profile any more, remove it from the configuration and raise `Authentication__ClientCertificates__TrustProfilesRevision`. If administrators can sign in only with a client certificate, set `Authentication__ClientCertificates__Mode=Optional`, restart, confirm the profile with an administrator API key, and restore the setting.
- **The server does not start and names `the persisted key ring`** — with a managed key ring, startup checks every encrypted row before it serves requests. Either a record needs a key that is not in the ring, or a row in a table other than the saved settings, such as tokens, operation secrets or jobs, is damaged. Restore the full dump, with its keys. If the key is lost for good, follow [Recovering from permanently lost wrapping keys](#recovering-from-permanently-lost-wrapping-keys).
- **The log says `The Current copy of saved setting <kind>/<key> is damaged`, or `The History copy`** — the server starts without the damaged copy. Repair a current setting as the entry for `cannot be decrypted` describes. An older revision cannot be restored by an undo, and the message returns at each start until you delete the row. To find damaged rows in both tables:

    ```sql
    SELECT 'current' AS copy, kind, key FROM honua.configuration_documents
    WHERE length(payload) < 20 OR substring(payload from 1 for 4) <> '\x09f0c9f0'
    UNION ALL
    SELECT 'history', kind, key FROM honua.configuration_document_revisions
    WHERE length(payload) < 20 OR substring(payload from 1 for 4) <> '\x09f0c9f0';
    ```

    To clear them, stop the server, take a dump, delete those rows in this order, start the server, and save each `current` setting again. Deleting a setting through the API leaves the damaged copy in its history.

    A deleted setting counts as never saved, so keep users and public traffic away until you have saved the lost ones. Without server settings the public catalog is open. Without its limit, an agent can read, and its changes wait for approval. Without saved browser origins, the ones in the configuration apply. Client-certificate trust profiles from the configuration are created again as disabled; add their lost revocations, disable again the mappings that were disabled, and enable them as described above.

    ```sql
    DELETE FROM honua.configuration_documents
    WHERE length(payload) < 20 OR substring(payload from 1 for 4) <> '\x09f0c9f0';
    DELETE FROM honua.configuration_document_revisions
    WHERE length(payload) < 20 OR substring(payload from 1 for 4) <> '\x09f0c9f0';
    ```
- **Settings unreadable after a data-only restore** — restore the full dump, as above. A `pg_restore --data-only` into an existing schema fires the triggers that number revisions, so the restored settings no longer match their encryption. If you must restore data only, add `--disable-triggers`, which needs a superuser.
- **Startup refused: `this database holds protected records ... written under earlier process-local keys`** — protected state was written without a managed wrapping key (for example in `Development` mode), so the process-local keys no longer exist. Start from an empty database (or run [Recovering from permanently lost wrapping keys](#recovering-from-permanently-lost-wrapping-keys) for operation-ring rows) and configure `Operations__SecretChannel__KeyRingProvider` before saving durable protected state.

## Launch Stack (AWS)

An AWS Launch Stack install backs itself up. You restore with your own AWS credentials, using
the names in your stack's outputs.

**What the stack backs up**

- RDS automated backups, retained for seven days, with point-in-time recovery. Check the
  instance's **Latest restorable time** rather than assuming zero data loss. The RDS backup
  window is 08:00-09:00 UTC and the maintenance window `sun:09:30-sun:10:30` UTC.
- An AWS Backup plan that takes daily recovery points, scheduled for 08:30 UTC, of the database
  and the versioned files bucket. They are kept for `BackupRetentionDays` days (default 35);
  `BackupRetentionDays=0` turns the plan off, except with `Protection=Strict`, which keeps it at 35.
  Reproducible job outputs are excluded. Bucket configuration, secrets, Console assets and the
  stack itself are not backed up.
- A backup job may start up to four hours after its scheduled time. Plan for up to about 31
  hours between usable daily recovery points, plus any failed jobs; this is a planning bound, not
  a service level. Alarm on failed or expired AWS Backup jobs, and test a restore before you
  store production data.
- With `Protection=Contain` or `Strict`, the backup vault refuses deletion of recovery points.
  `EnableVaultLock=true` adds a compliance-mode lock that, after its grace period, nobody can
  undo; enable it only after your retention requirements are approved.

**Keep with the backups**

- Record the `DatabaseInstanceIdentifier`, `FilesBucketName`, `JobOutputsBucketName`,
  `BackupVaultName`, `WrappingKmsKeyArns` and `RestoreSecretArns` outputs, and the database engine
  version.
- For an installation that uses managed wrapping keys, retain both immutable
  KMS key ARNs (the `WrappingKmsKeyArns` output: Data Protection key ARN first,
  then saved-connection key ARN, comma-separated), their historical versions and
  the recorded deployment revision. Keep every key enabled and give the recovery
  workload identity access to those same keys. The shipped Marketplace template
  and release evidence determine which versions support this path.
- For an older Launch Stack release, retain the operation key-ring secret
  (`OperationKeyRingSecretArn` or `OperationKeyRingCertificateArn`) and the
  connection-encryption secret for recovery using that release.
- A restore from before a database master password rotation keeps the old password.

**Restore the database**

1. Use a separately authorized role: the stack's backup role has no restore permission.
2. Never overwrite the live database. To restore into a new stack in the same account and Region,
   supply all three restore parameters at stack creation:
   - `RestoreSnapshotIdentifier`: the earlier stack's final snapshot, or a manual or AWS Backup
     snapshot of its database, by name or ARN. Never change or clear `RestoreSnapshotIdentifier` on
     later stack updates (CloudFormation would replace the database).
   - `RestoreSecretArns`: the earlier stack's `RestoreSecretArns` output (its database owner
     credentials secret ARN, a comma, then its audit-chain key secret ARN).
   - `WrappingKmsKeyArns`: the earlier stack's `WrappingKmsKeyArns` output (Data Protection KMS key
     ARN, a comma, then saved-connection KMS key ARN).
3. For an independent RDS point-in-time recovery outside stack creation, choose **Restore to point
   in time** in RDS, select a time within the restorable window, and create a **new** encrypted,
   private instance with the intended subnet and security groups; then adopt it through a reviewed
   CloudFormation import or template change while preserving `WrappingKmsKeyArns` and granting the
   replacement workload and restore identities the required key access.
4. Perform the credential invalidation and independent readback in step 5 above. Reconcile revocations and pending work, verify PostGIS, the migration journal and representative data, then authorize the traffic switch.
5. Invalidate the stack's CloudFront distribution in full before the traffic switch: it still
   serves tiles from after the restore point for up to a day. Run the `admin.cache.invalidate`
   operation with scope `all` (MCP tool `honua_admin_cache_invalidate`), or create a `/*`
   invalidation on the distribution. Wait until CloudFront shows the invalidation as completed.

**Restore files**

Restore the chosen S3 recovery point into a new private, versioned bucket, or restore selected
objects. Verify object counts, versions, metadata and representative downloads, then copy the
verified data into the stack's files bucket. Bucket settings are not restored: reapply
encryption, public access blocking and policies.

Test database and file recovery together in an isolated environment, and record how long the
recovery took. Restores and their temporary resources are billed.

### Recover from UPDATE_ROLLBACK_FAILED

If a Launch Stack update enters `UPDATE_ROLLBACK_FAILED`, inspect the stack events in
CloudFormation before acting:

1. **If `Service` never started updating:** fix the underlying failed resource (for example a
   quota, permission, or parameter issue) without changing database state, then run:

   ```bash
   aws cloudformation continue-update-rollback --stack-name <stack-name>
   ```

2. **If `Service` or database migrations started updating:** the old image cannot be trusted on the
   migrated database, and continuing the rollback starts it there. Restore the pre-upgrade snapshot
   first. The restore loses every write made after the snapshot, so a person decides. CloudFormation
   accepts no template change in this state, so the restored database must take over the original
   instance identifier.

   Do these steps in order. Do not run `continue-update-rollback` before step 7, and never skip
   `Service` in it: a skipped resource no longer matches the template. Rehearse the procedure on a
   test stack: it needs a live stack, and no automated test covers it.

   1. **Choose the snapshot.** List the available pre-upgrade snapshots. `DB_ID` is the
      `DatabaseInstanceIdentifier` output:

      ```bash
      aws rds describe-db-snapshots --region "$REGION" --db-instance-identifier "$DB_ID" \
        --snapshot-type manual --output table \
        --query "sort_by(DBSnapshots[?contains(DBSnapshotIdentifier, '-pre-upgrade-') && Status=='available'], &SnapshotCreateTime)[].[DBSnapshotIdentifier,SnapshotCreateTime]"
      ```

      Take the one created after the failed update started. If the update was retried without a
      restore in between, take the one from the first attempt in which `Service` started updating:
      a later one may hold the migrated schema. Note its `honua:previous-image` tag.
   2. **Stop every writer.** Record the service's desired count. Block traffic and job submission,
      suspend service autoscaling, set the desired count to zero and wait until no ECS task runs.
      Disable the Batch queues and stop active jobs. Record the time the last task stopped.
   3. **Rename the current instance** and keep it until recovery is accepted. Wait until RDS shows it
      as `available` under the new name:

      ```bash
      aws rds modify-db-instance --region "$REGION" --db-instance-identifier "$DB_ID" \
        --new-db-instance-identifier "$DB_ID-failed-upgrade" --apply-immediately
      ```

   4. **Restore the snapshot under the original identifier** with
      `aws rds restore-db-instance-from-db-snapshot --db-instance-identifier "$DB_ID"`. The endpoint and
      the connection secret then stay the same. Copy these settings from the renamed instance: subnet
      group, security groups, parameter group, instance class, Multi-AZ, storage type, no public access,
      tag copying, minor version upgrades, log exports and deletion protection. When the instance is
      `available`, use `modify-db-instance` to set the storage limit, backup retention, backup window
      and maintenance window, which a restore does not carry over.
   5. **Invalidate restored credentials** and read back the zero count, as in step 5 of the
      [restore sequence](#restore-sequence). Reconcile revocations and pending work, and respect the
      waiting time for attachment URLs given there.
   6. **Start the previous task revision** with traffic still blocked; load balancer health checks must
      still reach the tasks. List the revisions the stack created and the start of the failed update:

      ```bash
      aws cloudformation describe-stack-events --region "$REGION" --stack-name "$STACK" --output json \
        --query "StackEvents[?PhysicalResourceId==StackId && ResourceStatus=='UPDATE_IN_PROGRESS'] | [0].Timestamp"
      aws cloudformation describe-stack-events --region "$REGION" --stack-name "$STACK" --output table \
        --query "StackEvents[?LogicalResourceId=='ServerTask' && (ResourceStatus=='CREATE_COMPLETE' || ResourceStatus=='UPDATE_COMPLETE')].[Timestamp,PhysicalResourceId]"
      ```

      Set `TASK_DEFINITION` to the newest revision completed before that start. Stack events expire; if none
      is old enough, look through `aws ecs list-task-definitions --sort DESC` instead. The revision's image must equal the
      snapshot's `honua:previous-image` tag; if not, stop and check the snapshot and the revision again.
      Set `TASK_COUNT` to the recorded desired count, or to the `EffectiveTaskMinimum` output if that is
      higher. `CLUSTER` and `SERVICE` are the physical IDs of the stack resources with those names.

      ```bash
      aws ecs update-service --region "$REGION" --cluster "$CLUSTER" --service "$SERVICE" \
        --task-definition "$TASK_DEFINITION" --desired-count "$TASK_COUNT" --force-new-deployment &&
        aws ecs wait services-stable --region "$REGION" --cluster "$CLUSTER" --services "$SERVICE"
      ```

   7. **Continue the rollback** once the service is stable:

      ```bash
      aws cloudformation continue-update-rollback --region "$REGION" --stack-name "$STACK" &&
        aws cloudformation wait stack-rollback-complete --region "$REGION" --stack-name "$STACK"
      ```

      If it fails again, read the new stack events, fix the cause and repeat this step.
   8. **Reopen.** Check `/healthz/ready`, sign in, and query a layer through a connection saved before the
      snapshot. Invalidate the CloudFront distribution in full (`/*`) and wait until it completes. Then
      reopen traffic, resume autoscaling, enable the Batch queues and resume job submission.

## Disaster recovery ownership (IaC / managed database, by design)

Honua Server is a replaceable application tier when all durable state is on
the declared PostgreSQL and file/object stores. Recreating replicas does
not reconstruct lost backing-store data. **Disaster recovery
(backup automation, failover, and RTO/RPO reporting) is owned by the deployment's
infrastructure/managed-database layer, not implemented inside this server**:

| Capability key | What actually gates it today |
|---|---|
| `dr.backup-automation` | No server-side background job or route. On the AWS Launch Stack the stack creates the RDS automated backups and the AWS Backup plan ([Launch Stack (AWS)](#launch-stack-aws)); a self-managed Terraform install parameterizes them in `honua-iac`. |
| `dr.failover` | No server-side evaluator or orchestrator. Failover (promoting a standby, cutover) is owned by the managed-database layer and documented as a drill procedure in `honua-iac`. |
| `dr.cache-backup` | No cache-state backup/restore feature exists in this server. Its caches live in process memory and are rebuilt after a restart. |
| `dr.rto-rpo-reporting` | No server-computed RTO/RPO posture. Recovery-point/recovery-time evidence comes from the infrastructure layer's backup/restore and failover drills, captured against `honua-iac`'s `dr-evidence-template.json` schema. |

A **bring-your-own-database** deployment retains responsibility for recovery of
every enabled store, including file/object storage. Its managed
database covers only the database portion; infrastructure ownership does not
waive the full-platform consistency and qualification requirements in any edition.

These four keys are catalogued as Enterprise capabilities, but carry no HTTP route: they
record where the responsibility sits rather than a server feature.

### Recovery objectives (RTO/RPO) as vocabulary

- **Recovery Time Objective (RTO)** — the maximum tolerable time to restore service after a
  disaster.
- **Recovery Point Objective (RPO)** — the maximum tolerable data loss, measured as the age
  of the most recent restorable point.

The server ships a shared default of 1 hour RTO / 5 minute RPO for whoever computes these
numbers — today that is the infrastructure layer's backup drills, not a Honua Server endpoint.
Those defaults are not published recovery guarantees for any deployment.

## Durable-job loss contract

The PostgreSQL system database holds durable jobs/workflows (queue, execution logs, run state).
The contract for what happens to an in-flight job when the database becomes unavailable
mid-execution **and its durable state survives**:

- `JobExecutionService`'s heartbeat pump writes are wrapped so a failed write is logged and
  retried on the next heartbeat interval — it never crashes the worker.
- The worker's outer claim loop (and the separate `JobReconciliationService` sweep) both catch
  broadly around every store call for the same reason: one failed database operation must not
  take down the worker process.
- Database connections come from a pool that opens a new connection on the next use, so a
  transient database restart is followed by automatic reconnection rather than a permanent failure.
- If a job's heartbeat goes stale (the owning worker never recovers in time), the reconciliation
  sweep detects the expired heartbeat and — depending on the job's retry policy — either
  requeues it to `Queued` (`ClaimedBy`/`LastHeartbeatAt` cleared, immediately re-claimable by any
  worker) or fails it terminally. Either outcome is loud (a status transition + log line) and
  re-submittable; there is no silent loss and no permanent wedge in `Running` with nobody able
  to observe or recover it.

## Next steps

- [Upgrade and roll back](upgrade-and-rollback.md)
- [Monitor Honua Server](monitoring.md)
- [Configure Honua Server](configuration.md)
