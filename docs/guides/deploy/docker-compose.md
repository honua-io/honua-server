---
type: runbook
title: "Deploy with Docker Compose"
description: "Harden a single-node Compose evaluation install with a TLS edge, restored backups, and a rollback path. Not a certified rc.2 production target."
---
# Deploy with Docker Compose

> Compose is for local evaluation, not certified rc.2 production; see [deployment scope](cloud-deployments.md#pick-a-pattern).

Before choosing an image, review [default and full serving images](choose-serving-image.md).
That guide distinguishes the planned rc.2 store variants from older published
images and explains when the deployment health probe must change with the image.

This is the **single-node local evaluation** path: one host you administer, running Compose. It
covers what the quickstart leaves out — terminating TLS in front of it, taking
backups you have actually restored from, and upgrading without losing the
database.

**Deploying to a cloud account instead?** That path is
[honua-iac](https://github.com/honua-io/honua-iac) — public Terraform modules for
ECS/Fargate, Lambda and EKS. See
[Cloud deployments](cloud-deployments.md) to pick a pattern, then
[the operator deployment guide](https://github.com/honua-io/honua-iac/blob/trunk/docs/operator-deployment.md) to stand it up.
Nothing below applies to those; they do not use Compose.

**Start from the [quickstart](../../get-started/quickstart.md).** It gives you
the `compose.yaml`, the `.env` and a published layer in about ten minutes, on any
machine that runs Docker; everything here assumes that project directory and adds
to it. For a locked-down single-host install with startup and recovery checks scripted,
see [Linux](../../get-started/linux-packages.md) or
[Windows](../../get-started/windows-packages.md).

Commands are `bash`, with a collapsed PowerShell equivalent wherever the two
differ. `dc` is shorthand throughout:

```bash
Install="$PWD"                      # the quickstart project directory
dc() { docker compose --env-file .env "$@"; }
```

<details>
<summary>PowerShell</summary>

```powershell
$Install = (Get-Location).Path
function dc {
    & docker compose --env-file .env @args
    if ($LASTEXITCODE -ne 0) { throw "Docker Compose exited with code $LASTEXITCODE" }
}
```

</details>

The quickstart's `.env` lists the project's files in `COMPOSE_FILE`: `compose.yaml`, the
executor, Console when enabled, and the approved-image override `compose.executor.image.yaml`.
Do not add `-f` to `dc`: an explicit file makes Compose ignore `COMPOSE_FILE`, so
`dc up -d` would recreate `honua` without the approved image, and `dc ps` and
`dc logs` would miss the executor and Console.

Compose 2.23.1 or later is required. Nothing here needs a repository checkout, a
compiler, or a registry credential.

The default serving image includes only the PostGIS data store and retains file-format
import and export support. Keep the install's default image for PostGIS. Additional
stores require the [full JIT image variant](../operate/nightly-images.md#data-store-variants).

## Hardened evaluation install from the shipped Compose file

The release also ships a hardened Compose file (named `production`; not certified for rc.2),
[`docker/compose/docker-compose.production.yml`](../../../docker/compose/docker-compose.production.yml), and its
environment template, [`.env.production.example`](../../../.env.production.example).
Use them instead of the quickstart project when you want the hardened
single-host shape from the start: Production environment, Gate migration policy,
a trusted proxy and hostname, and PostgreSQL and file storage on volumes.
Run these blocks on the Linux Docker host from the root of the release source
archive. Keep `docker/compose/docker-compose.production.yml` in that subdirectory,
with `.env.production` at the archive root. `scripts/docker/smoke-production.py`
runs the same blocks against a published image on fresh volumes using a
provisioned workload identity.

Set `HONUA_IMAGE` to the release's immutable server image (`server.image` in its
`customer-install-manifest.json`). Set `HONUA_MANAGED_KEY_ENV` to an absolute
path to a file with the applicable [managed wrapping key settings](configuration.md#managed-wrapping-keys).
This file supplies both wrapping key references and the workload identity
settings. For AWS web identity, include `AWS_REGION`, `AWS_ROLE_ARN` and
`AWS_WEB_IDENTITY_TOKEN_FILE=/run/honua/identity/token`. For Vault, set
`Operations__SecretChannel__VaultJwtFile=/run/honua/identity/token`.
Set `HONUA_IDENTITY_DIRECTORY` in that file to the absolute path of the host
directory containing that token. Keep the issuer-managed token readable by the
server user (UID 1001) and mount it read-only. Edit `HONUA_HOST` and
`HONUA_CORS_ORIGIN` in `.env.production` to your public hostname and browser origin.

<!-- docs-validation:production.env mode=run -->
```bash
umask 077
cp .env.production.example .env.production
sed -i.orig \
  -e "s|^HONUA_IMAGE=.*|HONUA_IMAGE=${HONUA_IMAGE:?Set HONUA_IMAGE to the release server image digest}|" \
  -e "s|^POSTGRES_PASSWORD=.*|POSTGRES_PASSWORD=$(openssl rand -hex 32)|" \
  -e "s|^HONUA_ADMIN_PASSWORD=.*|HONUA_ADMIN_PASSWORD=Aa1-$(openssl rand -hex 32)|" \
  -e '/^Operations__SecretChannel__/d' \
  .env.production
rm -f .env.production.orig
printf '\n' >> .env.production
cat "${HONUA_MANAGED_KEY_ENV:?Set the path to your managed key configuration file}" >> .env.production
```

Keep a private backup of `.env.production` and record the two provider keys
and their retention policy. Restore workloads obtain fresh identity credentials
with access to the original keys and their retained versions.

Start the stack. The first `create` makes the Compose network so the block can
read its gateway: that is the source address Honua sees for a reverse proxy (such
as Caddy) on the host reaching the loopback ports. If your proxy runs in a
container or on another host, put its own address in `HONUA_PROXY_IP` instead.

<!-- docs-validation:production.start mode=run -->
```bash
dc() { docker compose --project-directory . -f docker/compose/docker-compose.production.yml --env-file .env.production "$@"; }
HONUA_PROXY_IP=127.0.0.1 dc create
HONUA_NETWORK_NAME="$(sed -n 's/^HONUA_NETWORK_NAME=//p' .env.production)"
HONUA_PROXY_IP="$(docker network inspect "$HONUA_NETWORK_NAME" --format '{{(index .IPAM.Config 0).Gateway}}')"
sed -i.orig "s|^HONUA_PROXY_IP=.*|HONUA_PROXY_IP=${HONUA_PROXY_IP:?No Compose network gateway}|" .env.production
rm -f .env.production.orig
dc up -d --wait --wait-timeout 180
```

Open `http://127.0.0.1:8080/healthz/ready` on the host; expect `Ready`. Then
put your TLS-terminating proxy in front of `127.0.0.1:8080` (HTTP/1 REST and
gRPC-Web) and `127.0.0.1:8081` (native gRPC) as described under
[Public TLS edge](#public-tls-edge). The rest of this page uses the quickstart
project's `dc`; for this install, define `dc` as in the block above.

## Public TLS edge

The installed server publishes loopback ports `127.0.0.1:18080` for HTTP/1 REST
and gRPC-Web, and `127.0.0.1:18081` for native HTTP/2 gRPC (or your selected ports).
For a public deployment, put an existing TLS-terminating reverse proxy on the
same host in front of those loopback ports, arrange DNS and certificates for your
hostname, and permit access to the proxy through the host firewall. Do not expose
PostgreSQL or the unauthenticated health probe on a separate public port.
Configure the Docker daemon to start on boot so the stack comes back after a host restart.

The Development container profile enables database startup recovery by default.
Docker's restart policy does not repeat Compose's dependency health ordering, so
Honua can start while PostgreSQL is still recovering. During a transient outage,
liveness remains available, readiness returns 503, and mutation requests are
refused until the canonical migration or schema verification succeeds. Permanent
database incompatibility or migration failures still require operator action.
An explicit `HONUA_DB_DEGRADED_START` or
`Database__StartupResilience__DegradedStartEnabled` setting takes precedence;
Production container defaults retain fail-fast behavior unless opted in. A
fail-fast start still waits for a database that refuses connections or is still
starting up: it retries with backoff, logging each attempt, for up to
`Database__StartupResilience__DatabaseStartingWait` (default 60 seconds), then
twice more within about 1.5 seconds, before it stops. Authentication failures and a missing PostGIS extension stop it at once. If
background migrations are disabled, recovery verifies the externally prepared
schema rather than assuming it is current. Docker health based on liveness is
not evidence that Honua is ready: check `/healthz/ready` and its typed reason.

After the proxy is configured, set its hostname, browser origin and actual source
address as seen by Honua. The original loopback route remains
available for local diagnostics and recovery. This example accepts one forwarded
hop; a multi-proxy deployment needs its own explicit trust configuration.

Set three values: the hostname the proxy serves, the browser origin allowed to
call the API, and the proxy's own source address as Honua sees it. Never use a
wildcard or a whole network.

```bash
PUBLIC_HOST=honua.example.com           # DNS name, no scheme or path
BROWSER_ORIGIN=https://app.example.com  # including https://
PROXY_ADDRESS=10.0.0.7                  # exact source IP as Honua sees it

cat > edge.yaml <<EOF
services:
  honua:
    environment:
      AllowedHosts: "${PUBLIC_HOST};localhost;127.0.0.1"
      PUBLIC_BASE_URL: "https://${PUBLIC_HOST}"
      Cors__AllowedOrigins__0: "${BROWSER_ORIGIN}"
      ForwardedHeaders__Enabled: "true"
      ForwardedHeaders__ForwardLimit: "1"
      ForwardedHeaders__KnownProxies__0: "${PROXY_ADDRESS}"
EOF

# add the overlay to the project's file list once; every later dc and quickstart.py run reads it
grep -q '^COMPOSE_FILE=.*edge\.yaml' .env || sed -i.orig 's|^COMPOSE_FILE=.*|&:edge.yaml|' .env
rm -f .env.orig

dc config --quiet
dc up -d --wait --wait-timeout 180
```

Then read a published layer back through the public hostname, not through
loopback — point `HONUA_BASE_URL` at `https://${PUBLIC_HOST}` and re-run the
query from the [quickstart](../../get-started/quickstart.md#4-publish-a-table-and-query-it-back).
A readback over loopback proves nothing about the edge.


Retain `edge.yaml` with the installation; it stays in `COMPOSE_FILE`, so the
executor keeps it on upgrade and rollback. If you set `COMPOSE_PATH_SEPARATOR`,
use that separator instead of `:`. Recheck the proxy source address after replacing the proxy or Docker network.
Never disable certificate validation to make public readback pass. DNS, TLS and
host reboot behavior must also be checked on the actual deployment host.

### Native gRPC at the TLS edge

Enable HTTP/2 on the public TLS listener and route native gRPC requests to the
h2c upstream `127.0.0.1:18081`, preserving the service/method path, authorization
metadata and gRPC trailers. Keep HTTP/1 REST and gRPC-Web on `127.0.0.1:18080`.
A proxy that downgrades the native gRPC upstream to HTTP/1 cannot serve it.

Configure your proxy's native gRPC route by content type (`application/grpc`,
including its `+proto` form), excluding `application/grpc-web` traffic. For NGINX,
use a dedicated native gRPC TLS virtual host with `http2 on` and a `location /`
containing `grpc_pass grpc://127.0.0.1:18081`; add that hostname to `AllowedHosts`,
provide its DNS/certificate, and preserve `Host`, `X-Forwarded-Proto` and the
trusted proxy's `X-Forwarded-For`. The [NGINX gRPC module](https://nginx.org/en/docs/http/ngx_http_grpc_module.html)
documents HTTP/2 forwarding and trailer handling.

Validate the proxy configuration and perform an authenticated native gRPC SDK
query through its public hostname before admitting traffic. The HTTP readback
above verifies the REST route only; TLS/gRPC qualification must use the actual
proxy and deployment host.

## Durable administration requires the system database

PostGIS owns the catalog, layer metadata and feature data and is required. Its
system database (`ConnectionStrings__DefaultConnection`) also holds the governed
control plane and durable jobs: operation proposals and approvals, operation
records, geoprocessing jobs and their queue, imports, and tile and export jobs.

Workflow definitions, runs, schedule claims and trigger
cursors live in the system database, so publishing a workflow package to a
Schedule target needs the PostGIS data source (`DataSource__Provider=postgis`,
the default) with `ConnectionStrings__DefaultConnection`. Without it, the
publication is refused with a typed `dependency-unavailable` receipt naming
`workflow-definition-store`, and no publication record is written. Publish to
another target, or configure the system database.

A host whose primary data source is DuckDB or MySQL has no system database and,
in any environment other than Development or Test, refuses to start, because the service and layer catalog is stored
only in the PostgreSQL/PostGIS system database.

A Development or Test host started without a system database still serves every
protocol, and the admin REST API and Console still connect sources, publish layers, configure
services, style and render. It refuses the following with a typed
`dependency-unavailable` receipt naming `system-database`:

- governed operation proposals and approvals (`/api/v1/admin/proposals`,
  `honua_propose_*`), including any operation whose policy decision is
  "require approval";
- typed operations invoked through MCP (the `honua_admin_*` tools), whose
  durable operation record is in the system database in Production;
- durable geoprocessing jobs and workflows (`jobs.runner`);
- Studio drafts.

Two operations still execute directly on such a host: publishing a service
(`service.publish`) and applying a style preset to a published layer
(`style.apply-preset`). When `Operations:Policy` allows the caller (an `admin`
or `scoped-admin-key` role, such as an `admin:write` API key, and not an agent:
an agent's publish files a proposal, which needs the system database),
`honua_publish_service`, `honua_apply_style_preset` and
`POST /api/v1/operations/{service.publish|style.apply-preset}/submit` make the
change and return the usual handle: `operationId`, `operationInstanceId`,
`correlationId`, `auditId`, `status`, `policyOutcome` and
`authorizationOutcome`. The audit log records the acceptance and the
completion. The operation instance record itself is kept only in memory, so the
handle carries `durable: false` (and the evidence reference
`operation-instance:non-durable`) and cannot be polled afterwards.
`honua_render_map` and the OGC styles endpoints are reads and do not use the
operation runtime. A caller the policy denies gets a `Denied` handle. A publish
or style preset whose policy decision is "require approval" still refuses with
the typed `system-database` receipt, because it needs a governed proposal. Geoprocessing
plans that need approval, Studio compositions and publication requests, proposals and approvals, and the
`honua_admin_*` tools keep the typed refusal.

On a Development or Test host without a system database, Studio drafts still compose against a
volatile operation store (create, validate, preview-plan and save a content version
succeed), but a publish-request that needs separate-principal approval is refused with
the same typed receipt: HTTP 503 `capability-unavailable` with `missingDependency: "system-database"`
and `capability: "operations.proposals"`, and the draft is left unchanged.

The governed tools are still advertised on such a host, so an agent sees the
same catalog everywhere. The capability manifest (`GET /api/v1/capabilities/manifest`)
tells it in advance which ones will refuse: `operations.proposals` and
`jobs.runner` report `available: false` with `reasonCode: "dependency-unavailable"`.

## Backup and recovery

A restart or container recreation preserves volumes but is not a backup. Before
an upgrade, stop Honua so it cannot write while database and file-storage snapshots
are taken. This small-install procedure pauses service for the backup. Deployments using
governed proposals or workflows must also follow
the coordinated [backup and restore policy](backup-and-restore.md) before using
this recipe with live customer data.

Write the binary files inside the containers and copy them out, rather than
redirecting binary streams through the shell. Because the chiseled `honua`
serving image ships no shell or `tar`, the one-off storage archive container
uses the pinned Debian slim utility image (`debian:13-slim`) as root with
file-ownership capabilities so the storage owner is preserved; the running
server keeps its unprivileged, dropped-capabilities configuration. Keep
`$Backup` — the restore needs it.

The backup keeps the installation directory with the data as `install.tar.gz`.
It includes `.env`, Compose files and overrides, `edge.yaml`, the image lock,
Console files, the PROJ grid build context, and the generated database and admin
credentials under `secrets/`. Keep any workload identity file outside the
installation directory and exclude it from backups. Retain access to both
managed wrapping keys, including historical versions used by the backup. Record
the corresponding deployment configuration revision. The executor's own
`backups/` and earlier `backup-*` directories are excluded. Keep the off-host
copy private. The local approved operations manager keeps its approvals and audit
trail in its own volume (`compose-manager-postgres`), which this recipe does not
copy. Retain that volume or follow the coordinated [backup and restore policy](backup-and-restore.md).

Take the backup:

```bash
Backup="$Install/backup-$(date +%Y%m%d-%H%M%S)"
mkdir -m 700 "$Backup"
docker run --rm --user 0 --cap-add DAC_OVERRIDE -v "$Install:/install:ro" -v "$Backup:/backup" \
  debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 \
  tar -czf /backup/install.tar.gz --exclude=./backups --exclude='./backup-*' -C /install .
dc stop honua
dc exec -T postgres pg_dump -U honua -d honua -Fc -f /tmp/honua-backup.dump
dc cp postgres:/tmp/honua-backup.dump "$Backup/database.dump"
StorageVol="$(docker inspect "$(dc ps -aq honua)" --format '{{range .Mounts}}{{if eq .Destination "/var/lib/honua/storage"}}{{.Name}}{{end}}{{end}}')"
docker run --rm --user 0 --cap-add DAC_OVERRIDE --cap-add CHOWN --cap-add FOWNER \
  -v "${StorageVol:?Missing storage volume}:/var/lib/honua/storage:ro" \
  -v "$Backup:/backup" \
  debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 \
  tar -czf /backup/storage.tar.gz -C /var/lib/honua/storage .
sha256sum "$Backup/database.dump" "$Backup/storage.tar.gz"
dc start honua
dc up -d --wait --wait-timeout 180
```

Then read a known layer back with the quickstart's `honua query` on a managed-key installation.

<details>
<summary>PowerShell</summary>

```powershell
$Backup = Join-Path $Install ('backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $Backup | Out-Null
docker run --rm --user 0 --cap-add DAC_OVERRIDE -v "${Install}:/install:ro" -v "${Backup}:/backup" `
    debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 `
    tar -czf /backup/install.tar.gz --exclude=./backups --exclude='./backup-*' -C /install .
dc stop honua
try {
    dc exec -T postgres pg_dump -U honua -d honua -Fc -f /tmp/honua-backup.dump
    dc cp postgres:/tmp/honua-backup.dump (Join-Path $Backup 'database.dump')
    $StorageVol = docker inspect (dc ps -aq honua) --format '{{range .Mounts}}{{if eq .Destination "/var/lib/honua/storage"}}{{.Name}}{{end}}{{end}}'
    if (-not $StorageVol) { throw 'Missing storage volume' }
    docker run --rm --user 0 --cap-add DAC_OVERRIDE --cap-add CHOWN --cap-add FOWNER `
        -v "${StorageVol}:/var/lib/honua/storage:ro" `
        -v "${Backup}:/backup" `
        debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 `
        tar -czf /backup/storage.tar.gz -C /var/lib/honua/storage .
    Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $Backup 'database.dump'), (Join-Path $Backup 'storage.tar.gz') | Format-Table
} finally { dc start honua }
dc up -d --wait --wait-timeout 180
```

</details>

If any backup command fails, retain its error and run `dc start honua` to
resume service after investigation; do not use a partial backup. Store a verified
copy of the private backup off-host using your organization's backup system.

**Restore is destructive to this installation's database and file storage.** Use it only when you
intend to replace the database with the saved backup. Stop incoming requests and
Honua first. These commands restore into the same project using the original
credentials. They drop and recreate only the `honua` database in this project
to restore partitioned tables without inherited-constraint conflicts; they do not
delete volumes or touch other projects. For a fresh
host, restore the installation directory first: extract `install.tar.gz` at the
same absolute path (`.env` records it in `HONUA_COMPOSE_PROJECT_DIRECTORY`) with
`mkdir -m 770 "$Install" && tar -xzf "$Backup/install.tar.gz" -C "$Install"`, update
`DOCKER_GID` and `HONUA_PROJECT_GID` in `.env` if the new host's Docker socket group
or the directory's group differs, install the
recorded clients, then start only PostgreSQL before continuing. File storage
is cleared inside this project's mounted `/var/lib/honua/storage` directory before
extraction, including hidden files and nested paths. Keep Honua stopped if any
restore command fails; do not resume with a partial database or storage restore.



Restore it, using the backup directory from above:

```bash
set -euo pipefail
test -f "$Backup/database.dump"
test -f "$Backup/storage.tar.gz"
dc stop honua
dc cp "$Backup/database.dump" postgres:/tmp/honua-restore.dump
dc exec -T postgres dropdb -U honua --force --if-exists honua
dc exec -T postgres pg_restore -U honua -d postgres --create --exit-on-error /tmp/honua-restore.dump
dc exec -T postgres psql -X -U honua -d honua -v ON_ERROR_STOP=1 -c "DELETE FROM honua.operation_secrets; DELETE FROM honua.security_tokens WHERE kind <> 'PortalPrincipalRevocation';" || exit 1
remaining="$(dc exec -T postgres psql -XAt -U honua -d honua -v ON_ERROR_STOP=1 -c "SELECT (SELECT count(*) FROM honua.operation_secrets) + (SELECT count(*) FROM honua.security_tokens WHERE kind <> 'PortalPrincipalRevocation')")" || exit 1
test "$remaining" = 0 || exit 1
StorageVol="$(docker inspect "$(dc ps -aq honua)" --format '{{range .Mounts}}{{if eq .Destination "/var/lib/honua/storage"}}{{.Name}}{{end}}{{end}}')"
docker run --rm --user 0 --cap-add DAC_OVERRIDE --cap-add CHOWN --cap-add FOWNER \
  -v "${StorageVol:?Missing storage volume}:/var/lib/honua/storage" \
  -v "$Backup:/backup:ro" \
  debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 \
  sh -c 'tar -tzf /backup/storage.tar.gz >/dev/null && find /var/lib/honua/storage -mindepth 1 -maxdepth 1 -exec rm -rf -- {} + && tar -xzf /backup/storage.tar.gz -C /var/lib/honua/storage'
```

<details>
<summary>PowerShell</summary>

```powershell
$ErrorActionPreference = 'Stop'
$Backup = 'C:\path\to\the\verified\backup'
if (-not (Test-Path -LiteralPath (Join-Path $Backup 'database.dump'))) { throw 'Database backup not found' }
if (-not (Test-Path -LiteralPath (Join-Path $Backup 'storage.tar.gz'))) { throw 'Storage backup not found' }
dc stop honua
dc cp (Join-Path $Backup 'database.dump') postgres:/tmp/honua-restore.dump
dc exec -T postgres dropdb -U honua --force --if-exists honua
dc exec -T postgres pg_restore -U honua -d postgres --create --exit-on-error /tmp/honua-restore.dump
dc exec -T postgres psql -X -U honua -d honua -v ON_ERROR_STOP=1 -c "DELETE FROM honua.operation_secrets; DELETE FROM honua.security_tokens WHERE kind <> 'PortalPrincipalRevocation';"
$remaining = dc exec -T postgres psql -XAt -U honua -d honua -v ON_ERROR_STOP=1 -c "SELECT (SELECT count(*) FROM honua.operation_secrets) + (SELECT count(*) FROM honua.security_tokens WHERE kind <> 'PortalPrincipalRevocation')"
if ("$remaining".Trim() -ne '0') { throw 'Restored credentials remain' }
$StorageVol = docker inspect (dc ps -aq honua) --format '{{range .Mounts}}{{if eq .Destination "/var/lib/honua/storage"}}{{.Name}}{{end}}{{end}}'
if (-not $StorageVol) { throw 'Missing storage volume' }
docker run --rm --user 0 --cap-add DAC_OVERRIDE --cap-add CHOWN --cap-add FOWNER `
    -v "${StorageVol}:/var/lib/honua/storage" `
    -v "${Backup}:/backup:ro" `
    debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0 `
    sh -c 'tar -tzf /backup/storage.tar.gz >/dev/null && find /var/lib/honua/storage -mindepth 1 -maxdepth 1 -exec rm -rf -- {} + && tar -xzf /backup/storage.tar.gz -C /var/lib/honua/storage'
if ($LASTEXITCODE -ne 0) { throw 'Storage restore failed' }
```

</details>

Leave services and external deliveries stopped while reconciling principal and API-key revocations, queued jobs and deliveries against the independent recovery inventory. These commands use the packaged `honua` schema. Use your configured schema for a custom deployment. After reconciling and authorizing restart, run `dc up -d --wait --wait-timeout 180` and verify a known layer and its stored values before admitting traffic. [Restore and verify](backup-and-restore.md#restore-sequence)

## Upgrade & Rollback

Start the managed-key release in a fresh installation. For a cross-version recovery,
use an image pair qualified with the same managed-key format and retain the original
wrapping keys. [Managed key custody](upgrade-and-rollback.md#managed-key-custody).

When the Compose executor from the [quickstart](../../get-started/quickstart.md#approved-operations-and-recovery) is enabled, convergence and rollback of the registered project are product-managed. The server asks a sidecar over a local socket. A rollback across a reader-incompatible or contract migration restores a verified database backup and invalidates credentials. The executor keeps a durable `restore-pending` file in its backup directory. Verify the restored schema and credentials, reconcile revocations and queued work, then clear the file and resume the rollback. The file-storage archive in the backup recipe above stays an operator step. The executor does not run arbitrary Compose commands, and contract-migration nonces stay on the migrate-only path.

Use the signed release lock's next server digest and compatible clients together.
Retain the previous `.env`, installed-package list and backup. A single-node
Compose upgrade has downtime. Review migration preflight through the published
admin client or the [API explorer](../../reference/openapi-and-explorer.md), then
follow [upgrade and rollback](upgrade-and-rollback.md). Keep the Gate migration
policy; a contract migration needs its specific approval nonce. Never skip
migrations or erase volumes to bypass a failure.

Schema migrations are forward-only and must be idempotent and verified on an
installed stack. An upgrade does not promise compatibility with an older image.
Keep the target image and migrated database together and fix failures forward.
An image switch never reverses migrations. Recover to a prior image only after
restoring its matching verified backup, unless that exact image has been
qualified against the installed schema. Stop all database writers before a
restore, then verify readiness and retained data before admitting traffic.
The schema-reader guard and contract-apply approval remain safeguards, not a
rollback guarantee. See
[Rollback target eligibility](upgrade-and-rollback.md#rollback-target-eligibility).

On a quickstart project, `HONUA_IMAGE` in `.env` does not choose the running
image: `compose.executor.image.yaml` pins it, last in `COMPOSE_FILE`, and the
executor rewrites that file when an approved upgrade or rollback runs. Upgrade a
quickstart project through the executor
([approved operations and recovery](../../get-started/quickstart.md#approved-operations-and-recovery)),
not by editing `.env`. The manual run below is for an install whose Compose file
reads the image from `.env`: the hardened production file above, or a
[Linux](../../get-started/linux-packages.md) or
[Windows](../../get-started/windows-packages.md) package install, with `dc`
defined as that install's guide does.

To see the migrations apply, or refuse, before the new server starts, run them
out of band with the new image after updating the image tag in `.env`. Stop
the old server first: this is the single-node downtime window.

```bash
dc stop honua
dc pull honua
dc run --rm --no-deps -e HONUA_MIGRATE_ONLY=true honua
dc up -d --wait --wait-timeout 180
```

The run starts no listener and prints one JSON summary line. Exit `0` means the
journal is current. Exit `5` means a reviewed contract migration is pending:
read `contractApproval.nonce` from the summary, review the scripts it names,
and re-run with `-e HONUA_APPROVE_CONTRACT_MIGRATIONS=<nonce>`. Every other
exit code and field is listed in
[Run migrations out of band](upgrade-and-rollback.md#run-migrations-out-of-band).
If the run fails or refuses, inspect its summary and migration journal before
choosing recovery. Do not assume the database is unchanged: a failure after the migration
transaction commits can still leave the schema upgraded. Fix forward with the target image, or stop
all writers and restore the matching pre-upgrade backup before starting the
previous image. After a successful run, the new server finds the journal current
and applies nothing. Use `HONUA_SKIP_MIGRATIONS=true` only after a successful
out-of-band run; it does not bypass schema-reader startup checks.

## Diagnostics and scoped teardown

```bash
dc ps
dc logs --no-color --tail 150 honua postgres
docker image inspect "$(docker inspect "$(dc ps -q honua)" --format '{{.Image}}')" --format '{{json .RepoDigests}}'
pip freeze
```

For support, retain the image digest, installed-package list, HTTP status,
timestamp, and relevant error/correlation ID. Inspect logs before sharing them;
do not send `.env`, full Compose rendering, credentials, or customer records.

- **Port already allocated:** change the conflicting `HONUA_HTTP_PORT` or
  `HONUA_GRPC_PORT` in `.env`, run
  `dc up -d`.
- **Startup exits or readiness times out:** inspect `dc logs`. Keep the image
  digest and the error. Do not switch to the Development environment or disable
  preflight to get past a startup failure; it is telling you something.
- **Registry access fails:** these pins require no package-read credential.
  Check network/proxy policy and retry. The optional NuGet client uses a different
  registry; see [registry clients](../../get-started/registry-clients.md) only if you need .NET.

Stop this installation while retaining all data:

```bash
dc down
```

Only when you intend to permanently discard **this installation's** data, run
the following from its saved directory. It removes this project's containers,
network, and its three project-scoped volumes; it does not prune other projects.

```bash
dc down --volumes
unset HONUA_ADMIN_PASSWORD POSTGRES_PASSWORD
```

The private installation folder remains for deliberate retention or deletion.

### Local approved operations

The [customer quickstart package](../../get-started/quickstart.md#install-the-customer-package)
includes the stable manager and dedicated executor image by default.
Only the executor has Docker access. It targets the configured local project and
executes only proposals approved by one authorized human through the
[interactive review flow](../secure/authentication.md#human-operation-approval).
The requester may approve. Preserve the image lock,
private locally generated credentials, management volumes, and verified backups.
