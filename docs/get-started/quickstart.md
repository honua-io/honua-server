---
type: guide
title: "Quickstart: install, publish, and query"
description: "Run Honua with Docker Compose, publish a dataset, and query it over the protocols - in about ten minutes, on any machine that runs Docker."
resource: "https://github.com/honua-io/honua-server/pkgs/container/honua-server"
---
# Quickstart: install, publish, and query

> Docker Compose is the local evaluation path; see [2026.1 deployment scope](../guides/deploy/cloud-deployments.md#pick-a-pattern) for the certified production target.

See the [Honua vocabulary](../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

The customer Compose package runs Honua beside PostGIS, plus a stable
management service and a separate Compose executor. The executor only executes
approved proposals after one authorized human reviews the exact plan in a verified
interactive session. The requester may approve their own proposal.
The serving container has no Docker access.

The default serving image includes only the PostGIS data store and retains file-format
import and export support. Keep the install's default image for PostGIS. Additional
stores require the [full JIT image variant](../guides/operate/nightly-images.md#data-store-variants).

## Install the customer package

Use `honua-compose-quickstart.tar.gz` from your release's install assets. The nightly
candidate build emits the same archive as `honua-compose-quickstart-<candidate-sha7>`.
Release promotion must copy that archive and its checksum into the customer install
assets without replacing its image lock with channel tags. Check the archive checksum,
extract it into a dedicated local directory, configure the managed keys below, then run `python3 quickstart.py` there.
Docker Compose, Python 3.11+, and OpenSSL 3 are required; use WSL on Windows.
No compiler or host Docker CLI bind mounts are needed.

The archive contains the `docker/proj-grids` build context, `compose.yaml`, `compose.executor.yaml`, `compose.console.yaml`, `console.nginx.conf`, `quickstart.py`,
`images.json`, a README, and `AGENTS.md`, the operating rules for AI coding agents
working in the install directory (also published as
[Work with AI coding agents](../guides/connect/working-with-ai-agents.md)). `images.json` pins the serving and executor images as
distinct `ghcr.io/honua-io/honua-server@sha256:...` references in `server` and
`executor`. Executor discovery tags are `nightly-compose-executor-<candidate-sha7>`;
the install uses its digest, not that tag. Both images use the existing public
GHCR package, so installing does not depend on changing a new package's visibility.
The executor is built from
that exact serving candidate. On the first installation, configure two managed keys for
the PostgreSQL key ring and saved connection credentials. Follow [Set the managed keys](#set-the-managed-keys).
Initialization writes the selected references into `managed-keys.json` and creates the
database passwords, admin credentials and audit keys under `secrets/`. Back up those files,
`.env` and both PostgreSQL databases. On a replacement host, restore these files and grant
the new workload identity access to the same managed keys. The provider retains the wrapping
keys and their older versions. Restart with `python3 quickstart.py`.

The serving API is at `http://localhost:18080`; the stable management API and MCP
are at `http://localhost:18082`. Its bootstrap credential is the private
`secrets/honua_manager_admin_password` file, distinct from the serving admin
credential in `secrets/honua_admin_password`. Give the MCP client a scoped proposer key.
Review and approve the exact proposal in the manager's Console
(`https://127.0.0.1:18084/console/`, see [Add Console and embedded Studio](#add-console-and-embedded-studio)),
signed in with the manager credential or the manager's identity provider. The requester may approve; API
keys and MCP bearers cannot. See [human operation approval](../guides/secure/authentication.md#human-operation-approval).
The operation handle records execution and final readback;
an awaiting-approval proposal has not changed the serving stack.

The executor runs as uid 1002, separately from the servers' uid 1001. Only it gets
the Docker socket and this install directory; only the manager shares its private
Unix control socket. The executor allowlists this Compose project, its `honua`
service, and immutable release images. Docker socket access itself grants host
control, so use a dedicated local Docker host. This is an application scope boundary,
not a Docker daemon authorization boundary.

This package requires a fresh managed-key installation. An upgrade or rollback
needs releases that use the same managed-key format and a qualified image pair.
For convergence to a later release, set the release image, worker image, and version
in `.env` from that release's lock and pull the serving image before approval.
Rollback across an incompatible migration requires the verified pre-migration
backup; unknown schemas and unsupported configuration changes fail closed. The
executor retains backups under `backups/`; file storage needs its own backup.
See [upgrade and rollback](../guides/deploy/upgrade-and-rollback.md).

For customer settings, add relative override files to `COMPOSE_FILE` in `.env`
and run `python3 quickstart.py` to apply the list to the serving stack and its
executor. Keep `compose.yaml` and `compose.executor.yaml` in that list. The
executor preserves the customer's file order on upgrade and rollback, then
applies `compose.executor.image.yaml` last so the approved image stays pinned.
Files must remain inside the install directory and be readable by its project
group so the executor can read them; unsupported paths fail closed.
`COMPOSE_PATH_SEPARATOR` is forwarded when a custom separator is configured.

### Add Console and embedded Studio

Run `python3 quickstart.py --profile console` in the extracted install directory,
then open `https://localhost:18083/console/`. Set `HONUA_CONSOLE_PORT` in `.env`
before activation to choose another local port.

Console is a static browser application. The package carries the released Console
bundle in `console/`; release packaging adds it with
`package_quickstart.py --console-bundle honua-console-<version>.zip --console-bundle-sha256 <sha256>`,
using the `sha256` from the bundle's release receipt, and refuses a bundle that does
not match it. Initialization refuses Console activation when the package has no
bundle or no immutable `consoleWeb` image in `images.json`.

The command adds the shipped `compose.console.yaml` overlay to the saved
`COMPOSE_FILE`, preserving customer files, the executor, and its serving-image
override, and enables the Console profile for subsequent quickstart runs. The
overlay's `console` service is a small HTTPS web server (`console.nginx.conf`) that
serves the bundle at `/console/` and forwards every other path to the serving API.
The overlay sets `PUBLIC_BASE_URL` and `HONUA_ADMIN_UI_CORS_ORIGINS` to this HTTPS
edge so generated style, source, and tile URLs share the browser's origin and
Studio's browser requests to `/mcp` pass origin validation without colliding with
customer `Cors__AllowedOrigins__*` entries. A later customer Compose file can
override both variables when the installation uses a different public origin.
Browser sign-in sessions, CSRF tokens and the identity-provider callback need one
HTTPS origin, so Console is not offered over plain HTTP. The certificate is
self-signed and created locally in `secrets/console_tls_certificate` (key in
`secrets/console_tls_key`) for `localhost` and `127.0.0.1`; your browser asks you
to trust it once for each of those hosts, or you can add that certificate to your
operating system's trust store. It is valid for 397 days; `python3 quickstart.py` issues a new one when fewer
than 30 days remain and restarts the Console edge to serve it. Trust the new
certificate the same way after a renewal. Visits to `127.0.0.1` are redirected to `localhost`, the host the sign-in
callback uses. The serving API trusts forwarded scheme and host headers only from
the Console edge's fixed address on its own `console-edge` network
(`HONUA_CONSOLE_EDGE_SUBNET`, `HONUA_CONSOLE_EDGE_ADDRESS` and
`HONUA_CONSOLE_EDGE_SERVER_ADDRESS` in `.env`, default `172.31.250.240/29`,
`172.31.250.242` and `172.31.250.243`; if that range is in use, change all three
to two distinct addresses inside the new subnet).

Sign in with one of:

- **Administrator password (default).** Console shows a password field. Use the
  serving administrator password in `secrets/honua_admin_password`. The server
  issues a short-lived HttpOnly session; the password and session are never stored
  in the browser.
- **Your identity provider.** Enable OIDC on the serving API (`Oidc__Enabled` and
  the `Oidc__Generic__*` settings in [authentication](../guides/secure/authentication.md))
  in a customer override file, and register
  `https://localhost:18083/admin/auth/callback` (with your port) as the client's
  redirect URI; the overlay sets `Oidc__AdminAuthCallbackUri` to it. The provider's
  authority must use HTTPS. Then set these in `.env` and run `python3 quickstart.py`
  again:

  ```text
  HONUA_CONSOLE_AUTH_MODE=oidc
  HONUA_CONSOLE_OIDC_AUTHORITY=<the same https authority as Oidc__Generic__Authority>
  HONUA_CONSOLE_OIDC_CLIENT_ID=<the same client id as Oidc__Generic__ClientId>
  ```

  Console then offers the server's identity providers instead of the password
  field.

Proposals held by `compose-manager` (upgrades, rollback and their approvals) are
approved in a second Console at `https://127.0.0.1:18084/console/`. Set
`HONUA_MANAGER_CONSOLE_PORT` in `.env` to choose another port. The overlay's
`console-manager` service is the same edge in front of the manager. Sign in there
with the manager credential in `secrets/honua_manager_admin_password`. An approval
needs an interactive browser session on the manager itself, so the serving Console
cannot approve these proposals, and the two credentials stay separate. The manager
Console uses `127.0.0.1` because browsers keep cookies per host, not per port.
Visits to `localhost` on this port are redirected to `127.0.0.1`, so the two
sessions never replace each other. With OIDC sign-in, also enable OIDC on
`compose-manager` in a customer override file and register
`https://127.0.0.1:18084/admin/auth/callback` (with your port). The manager
trusts forwarded headers only from this edge's fixed address on its own
`manager-edge` network (`HONUA_MANAGER_EDGE_SUBNET`, `HONUA_MANAGER_EDGE_ADDRESS`
and `HONUA_MANAGER_EDGE_SERVER_ADDRESS`, default `172.31.250.248/29`,
`172.31.250.250` and `172.31.250.251`; if that range is in use, change all three
the same way). Initialization refuses a Console or manager Console port that
another Honua listener in `.env` already uses. A second install on the same host
needs its own ports and both edge ranges. MCP clients of the manager that support
URL-mode elicitation open its proposals in this Console.

`console.config.json` holds Console's public settings and is rewritten from `.env`
on each run (a change restarts the Console edge); it never contains a credential. Set `HONUA_CONSOLE_V4=false` to show
the earlier Console presentation. The overlay also enables the server's Studio
end-user authorization; embedded Studio ships inside the bundle.

`https://localhost:18083/console/version.json` names the Console bundle by its
SHA-256 and reports the platform version of the package, the same version the
server reports at `/api/v1/admin/capabilities` before its `+<commit>` build suffix.

### Install operating skills

From the trusted, extracted quickstart directory, install the same canonical
files for either host (or both). These commands copy both skills and their
references without changing their bytes:

<!-- docs-validation:install.skills mode=skip reason="Host skill installation is executed by scripts/docker/test_operating_skills.py" -->
```bash
mkdir -p .claude/skills
cp -R skills/. .claude/skills/
mkdir -p .agents/skills
cp -R skills/. .agents/skills/
```

Claude Code discovers project skills in `.claude/skills`; Codex discovers them in
`.agents/skills`. Run the host from this project directory. Review any existing
`honua-*` directories before copying: these commands replace matching files.
The source stays in `skills/`; repeat the copy after upgrading the package.

See [operating skills](../guides/connect/operating-skills.md) for verification
and the distinction between file delivery and the MCP extension.

## Serving configuration reference

The following recipe documents the serving portion included in the package and
its publish/query checks. For approved operations, install the complete package
above, which also starts the management and executor services by default.

Prefer an agent-led walkthrough? Start with [Get started with AI](with-ai.md),
including its [local prerequisite check](with-ai.md#agent-prerequisite-check).
Any coding agent you run in the install directory should follow
[Work with AI coding agents](../guides/connect/working-with-ai-agents.md).

**You need** Docker with Compose 2.23.1 or later, Python 3.11+ with working venv and pip support for the last
step, OpenSSL 3 for local secrets, and an AWS KMS or Vault Transit workload identity.
The server and both Python clients are public. The 2026.1 release runs
with licensing disabled, so there is no licence or edition-selection step.

The server image is the 2026.1 release channel
`ghcr.io/honua-io/honua-server:2026.1-rc` (`ghcr.io/honua-io/honua-server:2026.1` at GA).
Only release promotion moves that tag. The exact digest for a release is
`server.image` in that release's `customer-install-manifest.json`.
Step 2 sets `HONUA_IMAGE` to the channel tag. The public image and the pinned
clients below can be used without registry credentials.
The published preview has a separate replay tied to its original procedure and image digest.

The clients are pinned:
[honua-admin 0.3.3](https://pypi.org/project/honua-admin/0.3.3/) and
[honua-sdk 0.3.3](https://pypi.org/project/honua-sdk/0.3.3/).

For a certified 2026.1 production deployment, install ECS Fargate with the
[AWS Launch Stack](../guides/deploy/cloud-deployments.md#launch-stack-aws). For a locked-down
single-host install of the same image and pinned clients, with startup and
recovery checks scripted, see [Linux](linux-packages.md) or
[Windows](windows-packages.md).

## 1. Create the project

Use the extracted customer package directory, which includes the
`docker/proj-grids` build context, and put this in it as `compose.yaml`. The first
start builds PostGIS with the regional datum grids and needs access to the image
registry, Debian package repositories and PROJ CDN. Runtime transformations use
the installed grids offline:

<!-- docs-validation:install.compose mode=run -->
```yaml
# Secrets are files under ./secrets, mounted at /run/secrets. None is a Compose variable,
# so `docker compose config` never prints one. This entrypoint loads each file named by a
# HONUA_SECRET_FILE__<setting> variable into <setting>, then starts the server.
x-load-secrets: &load-secrets ["/app/honua-entrypoint"]
services:
  secrets-init:
    image: alpine:3.25@sha256:69447917796609cfd4bc55d0e4989e311549510ca3c5ee4eb768e25dce5f78bc
    user: "0:0"
    entrypoint: ["sh", "-c"]
    # The servers run as gid 1001. Secret files stay yours; only their group changes.
    command: ["for f in /secrets/postgres_password /secrets/honua_*; do [ ! -f \"$$f\" ] || chgrp 1001 \"$$f\" || exit 1; done"]
    volumes:
      - ./secrets:/secrets
    restart: "no"
  honua:
    image: ${HONUA_IMAGE:?Set the server image}
    entrypoint: *load-secrets
    command: ["/app/Honua.Server"]
    ports:
      - "127.0.0.1:${HONUA_HTTP_PORT:?Set an unused port}:8080"
      - "127.0.0.1:${HONUA_GRPC_PORT:-18081}:8081"
    environment:
      ASPNETCORE_ENVIRONMENT: Production
      LayerPublishing__MaterializationTimeoutSeconds: ${LayerPublishing__MaterializationTimeoutSeconds:-300}
      Mcp__WorkflowViews__DefaultView: ${HONUA_MCP_DEFAULT_VIEW:-default}
      Licensing__Mode: Disabled
      AllowedHosts: "localhost;127.0.0.1"
      PUBLIC_BASE_URL: "http://localhost:${HONUA_HTTP_PORT}"
      ConnectionStrings__DefaultConnection: "Host=postgres;Database=honua;Username=honua"
      HONUA_DATABASE_PASSWORD_FILE: /run/secrets/postgres_password
      HONUA_SECRET_FILE__HONUA_ADMIN_PASSWORD: /run/secrets/honua_admin_password
      HONUA_SECRET_FILE__AuditLog__ChainVerification__Key: /run/secrets/honua_audit_chain_key
      Operations__SecretChannel__KeyRingProvider: "${Operations__SecretChannel__KeyRingProvider:?Set AwsKms or VaultTransit}"
      Operations__SecretChannel__AwsKmsKeyArn: "${Operations__SecretChannel__AwsKmsKeyArn:-}"
      Operations__SecretChannel__AwsKmsConnectionKeyArn: "${Operations__SecretChannel__AwsKmsConnectionKeyArn:-}"
      Operations__SecretChannel__VaultAddress: "${Operations__SecretChannel__VaultAddress:-}"
      Operations__SecretChannel__VaultTransitKey: "${Operations__SecretChannel__VaultTransitKey:-}"
      Operations__SecretChannel__VaultTransitConnectionKey: "${Operations__SecretChannel__VaultTransitConnectionKey:-}"
      Operations__SecretChannel__VaultRole: "${Operations__SecretChannel__VaultRole:-}"
      Operations__SecretChannel__VaultTransitMount: "${Operations__SecretChannel__VaultTransitMount:-transit}"
      Operations__SecretChannel__VaultAuthMount: "${Operations__SecretChannel__VaultAuthMount:-jwt}"
      Operations__SecretChannel__VaultJwtFile: "${Operations__SecretChannel__VaultJwtFile:-/run/honua/identity/token}"
      AWS_ROLE_ARN: "${AWS_ROLE_ARN:-}"
      AWS_WEB_IDENTITY_TOKEN_FILE: "${AWS_WEB_IDENTITY_TOKEN_FILE:-}"
      Cors__AllowedOrigins__0: "http://localhost:${HONUA_HTTP_PORT}"
      Database__MigrationSafety__ContractApplyPolicy: Gate
      FileStorage__Provider: Local
      FileStorage__LocalStorage__BasePath: /var/lib/honua/storage
      SceneGeneration__OutputRoot: /var/lib/honua/storage/scenes-generated
    depends_on:
      secrets-init:
        condition: service_completed_successfully
      postgres:
        condition: service_healthy
    restart: unless-stopped
    read_only: true
    cap_drop: [ALL]
    security_opt: ["no-new-privileges:true"]
    tmpfs:
      - /tmp:noexec,nosuid,size=512m
    volumes:
      - storage:/var/lib/honua/storage
      - ${HONUA_IDENTITY_DIRECTORY:-./identity}:/run/honua/identity:ro
    secrets: [postgres_password, honua_admin_password, honua_audit_chain_key]
  postgres:
    image: honua-postgis-proj-grids:17-honua-b9c7992c
    build:
      context: ./docker/proj-grids
      args:
        BASE_IMAGE: ghcr.io/honua-io/honua-server@sha256:b9c7992c3cba4bc3925e2c879e71febab46029b8afb448336874caa5324cc718
    pull_policy: missing
    environment:
      POSTGRES_DB: honua
      POSTGRES_USER: honua
      POSTGRES_PASSWORD_FILE: /run/secrets/postgres_password
    secrets: [postgres_password]
    volumes:
      - postgres:/var/lib/postgresql/data
    configs:
      - source: postgis_init
        target: /docker-entrypoint-initdb.d/10-honua-postgis.sql
    healthcheck:
      test: ["CMD-SHELL", "test \"$$(head -n 1 /var/lib/postgresql/data/postmaster.pid 2>/dev/null)\" = \"1\" && pg_isready -U honua -d honua"]
      interval: 5s
      timeout: 5s
      retries: 30
      # The first start on a volume from an older database image rebuilds text indexes first.
      start_period: 60m
    restart: unless-stopped
volumes:
  postgres:
  storage:
secrets:
  postgres_password:
    file: ./secrets/postgres_password
  honua_admin_password:
    file: ./secrets/honua_admin_password
  honua_audit_chain_key:
    file: ./secrets/honua_audit_chain_key
configs:
  postgis_init:
    content: |
      CREATE EXTENSION IF NOT EXISTS postgis;
      CREATE EXTENSION IF NOT EXISTS postgis_topology;
      CREATE EXTENSION IF NOT EXISTS fuzzystrmatch;
      CREATE EXTENSION IF NOT EXISTS postgis_tiger_geocoder;
```

## 2. Set the secrets

Settings go in a `.env` file beside `compose.yaml`; each of the three serving credentials goes
in its own file under `secrets/`. Generate the secrets rather than inventing them.
Keep them out of `.env`: Compose would treat them as variables, and
`docker compose config` would print them.

<!-- docs-validation:install.secrets mode=run -->
```bash
(
set -eC
umask 027
cat > .env <<EOF
COMPOSE_PROJECT_NAME=honua-quickstart
HONUA_IMAGE=ghcr.io/honua-io/honua-server:2026.1-rc
HONUA_HTTP_PORT=18080
EOF
mkdir -p secrets
openssl rand -hex 32 > secrets/postgres_password
printf 'Aa1!%s' "$(openssl rand -hex 32)" > secrets/honua_admin_password
openssl rand -base64 32 > secrets/honua_audit_chain_key
)
```

<details>
<summary>PowerShell</summary>

<!-- docs-validation:install.windows-secrets mode=skip reason="Native Windows alternative" -->
```powershell
if ((Test-Path .env) -or (Test-Path secrets)) { throw "Use a fresh install directory" }
function New-Secret { -join ((1..64) | ForEach-Object { '{0:x}' -f (Get-Random -Max 16) }) }
function New-AuditKey {
    $bytes = New-Object byte[] 32
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes); [Convert]::ToBase64String($bytes) } finally { $random.Dispose() }
}
@"
COMPOSE_PROJECT_NAME=honua-quickstart
HONUA_IMAGE=ghcr.io/honua-io/honua-server:2026.1-rc
HONUA_HTTP_PORT=18080
"@ | Set-Content .env -Encoding Ascii
New-Item -ItemType Directory -Force secrets | Out-Null
New-Secret | Set-Content secrets/postgres_password -Encoding Ascii -NoNewline
"Aa1!$(New-Secret)" | Set-Content secrets/honua_admin_password -Encoding Ascii -NoNewline
New-AuditKey | Set-Content secrets/honua_audit_chain_key -Encoding Ascii -NoNewline
```

</details>

Both ports bind to loopback only; PostgreSQL is reachable only on the
project's own network. Change `HONUA_HTTP_PORT` if `18080` is taken, and set
`HONUA_GRPC_PORT` if `18081` is.

Keep `secrets/`. Losing it means losing the database and audit-chain verification keys. The serving server and the package's manager use distinct audit keys; preserve both across restarts and upgrades. Before the server starts, the one-shot Compose step sets each secret file's group to 1001, the image's gid, so the server can read it; the files stay yours with mode `0640`.

### Set the managed keys

For AWS KMS, create two symmetric encrypt/decrypt keys and enable automatic rotation.
Grant the serving and management workload roles KMS encrypt/decrypt on those two keys.
Use full key ARNs. On EC2 the SDK can use an instance role. For web identity, mount the
rotating token directory read-only with `HONUA_IDENTITY_DIRECTORY` set to its absolute
host path, and set
`AWS_ROLE_ARN` and `AWS_WEB_IDENTITY_TOKEN_FILE=/run/honua/identity/token`.
Add these non-secret settings to the installation's `.env`, replacing both example ARNs.

```dotenv
Operations__SecretChannel__KeyRingProvider=AwsKms
Operations__SecretChannel__AwsKmsKeyArn=arn:aws:kms:us-west-2:123456789012:key/11111111-1111-4111-8111-111111111111
Operations__SecretChannel__AwsKmsConnectionKeyArn=arn:aws:kms:us-west-2:123456789012:key/22222222-2222-4222-8222-222222222222
```

For Vault Transit, provision two non-derived `aes256-gcm96` keys and a JWT auth role.
Give the role encrypt/decrypt access to those named keys. The host supplies a
regularly renewed workload JWT at `token` in the identity directory. In `.env` set

```dotenv
Operations__SecretChannel__KeyRingProvider=VaultTransit
Operations__SecretChannel__VaultAddress=https://vault.example.com
Operations__SecretChannel__VaultTransitMount=transit
Operations__SecretChannel__VaultTransitKey=honua-ring
Operations__SecretChannel__VaultTransitConnectionKey=honua-connections
Operations__SecretChannel__VaultAuthMount=jwt
Operations__SecretChannel__VaultRole=honua-server
Operations__SecretChannel__VaultJwtFile=/run/honua/identity/token
HONUA_IDENTITY_DIRECTORY=/var/run/honua-workload
```

The packaged initializer saves the absolute directory path in `.env` so restarts and
executor-driven recreations mount the same directory. The host keeps renewing `token` there.

<!-- docs-validation:install.keyring mode=run -->
```bash
docker compose config --quiet
```

Back up the databases and the configured key references. Protect retained key versions
from deletion for the lifetime of the backups. [Restore a deployment](../guides/deploy/backup-and-restore.md).

## 3. Start it

<!-- docs-validation:install.start mode=run -->
```bash
docker compose up -d --wait --wait-timeout 180
```

`--wait` holds for container health checks. The preview image's container probe
checks liveness; also open `http://localhost:18080/healthz/ready` (using your
selected port) and wait for `Ready`. The authenticated publish/query below then
verifies the data path. If startup times out,
`docker compose logs honua postgres` says why.

The admin API is not anonymous: it needs the admin password in `secrets/honua_admin_password`,
which the next step reads for you.

## 4. Publish a table and query it back

Put a table in the bundled PostGIS. Any SQL client works; the compose project
already has one. Create it in the `public` schema. The database role is also
named `honua`, and PostgreSQL searches a schema of that name before `public`.
Once the server has started, that `honua` schema holds its catalog, so an
unqualified `CREATE TABLE` would put `places` there. The publish step below
reads `public.places`.

<!-- docs-validation:install.seed mode=run -->
```bash
docker compose exec -T postgres psql -U honua -d honua <<'SQL'
CREATE TABLE public.places (
  id   serial PRIMARY KEY,
  name text NOT NULL,
  geom geometry(Point, 4326) NOT NULL
);
INSERT INTO public.places (name, geom) VALUES
  ('west', ST_SetSRID(ST_MakePoint(-157.875, 21.3125), 4326)),
  ('east', ST_SetSRID(ST_MakePoint(-155.0625, 19.6875), 4326));
SQL
```

Install the two public clients, ideally in a virtual environment:

<!-- docs-validation:install.clients mode=run -->
```bash
python -m venv .venv && . .venv/bin/activate     # Windows: .venv\Scripts\activate
pip install 'honua-admin==0.3.3' 'honua-sdk==0.3.3'
```

Save this as `publish-quickstart.py`, keeping the package's `quickstart.py` initializer. It registers that database as a connection,
publishes the table as a layer, and queries it back:

<!-- docs-validation:install.publish mode=run -->
```python
import json
from honua_admin import HonuaAdminClient, CreateSecureConnectionRequest, PublishLayerRequest
from honua_sdk import HonuaClient

env = dict(line.strip().split("=", 1) for line in open(".env") if "=" in line)
base = "http://localhost:" + env["HONUA_HTTP_PORT"]
secret = lambda name: open(f"secrets/{name}").read().strip()
key = secret("honua_admin_password")

with HonuaAdminClient(base, api_key=key) as admin:
    connection = admin.create_connection(CreateSecureConnectionRequest(
        name="quickstart",
        host="postgres", port=5432, database_name="honua",
        username="honua", password=secret("postgres_password"),
        ssl_mode="Disable", ssl_required=False))

    layer = admin.publish_layer(connection.connection_id, PublishLayerRequest(
        schema="public", table="places", layer_name="places",
        service_name="quickstart", srid=4326,
        geometry_column="geom", geometry_type="Point",
        primary_key="id", fields_list=["id", "name"]))

with HonuaClient(base, api_key=key) as client:
    service = client.feature_server("quickstart").metadata()
    layer_id = next(entry["id"] for entry in service["layers"] if entry["name"] == "places")
    result = client.query_features("quickstart", layer_id,
                                   out_fields=["id", "name"], return_geometry=True)

print(f"published service quickstart layer {layer.storage_layer_id}")
print(json.dumps(result["features"], indent=2))
```

<!-- docs-validation:install.query mode=run -->
```bash
python publish-quickstart.py
```

The first line is the service name and the layer's storage id, which the admin API
uses. The query reads the layer's FeatureServer id from the service document, because
that id can differ from the storage id. Two features follow, with their geometry, in
EPSG:4326.

`admin.discover_tables(connection.connection_id)` lists what else is in that
database, with the schema, geometry column and SRID `publish_layer` wants — which
is how you publish a table you did not create yourself.

The layer is now served over every protocol the deployment advertises, from that
one publish — OGC API Features at `/ogc/features/collections`, GeoServices REST at
`/rest/services/quickstart/FeatureServer`, plus WMS, WFS, vector tiles and the
rest. The GeoServices service document lists each layer with its `id`; the layer
URL is `/rest/services/quickstart/FeatureServer/{id}`. Read the id from that
document: it is assigned at publish, is not always `0`, and is not always the
storage id the script printed. `admin.list_services()` and `admin.get_capabilities()` report what this
deployment actually exposes, rather than what the list above assumes.

## Approved operations and recovery

The customer package includes [`compose.executor.yaml`](compose.executor.yaml) by
default. The manager has its own database and credentials so its startup cannot
migrate the serving database before approval. Its durable state survives serving
container replacement. Proposals execute only after one authorized human approves
through the verified interactive review flow; the requester may be that human.
The executor accepts no arbitrary shell command, project, or service from a model.

The package initializes the project directory and backup directory for private group
access, sets the host Docker group in `DOCKER_GID`, and initializes the Unix socket
volume for uid 1002. The Docker client and Compose plugin ship in the dedicated
executor image. Neither HTTP server receives the Docker socket or host binaries.

`HONUA_PRIOR_IMAGE` and `HONUA_PRIOR_MAX_SCHEMA` identify the retained immutable prior
image and the highest migration shipped in that exact image. The package derives the
initial schema from the same candidate source. For an older image without a schema
label, supply its exact shipped schema rather than guessing. A reader-incompatible
rollback restores a verified database backup before starting the prior image. It
uses the image ID recorded in the backup. File storage is not part of this restore.
Contract migration nonces still use `HONUA_MIGRATE_ONLY` and are not bypassed.

The first approved convergence records the verified installed revision as the rollback
baseline. After convergence completes, `honua_propose_rollback` can omit `toRevision`
and `backupId`: it selects the prior serving revision and previews a verified matching
backup. Review the selected revision and backup in the proposal's `diff` and `dryRun`
before a separate principal approves it. Execution verifies the same backup again.
After a completed rollback, omit `idempotencyKey` to propose a fresh convergence to
the declared release. Convergence scopes a supplied key to each target; rollback uses
the supplied key directly. Use a new key for each new operation: reusing one returns
the existing proposal instead of starting another.

Poll the proposal through the management API or `honua://proposals/{id}`. Both expose
`Completed` or `Failed` after the canonical execution reaches that state; failures
include `resolutionReason`. The proposal list retains the approval lifecycle; use detail
or the MCP resource for execution status. A failed local Compose operation releases
exclusive ownership once its child deployment, if any, is also verified terminal. Restore the failed dependency and
create a new convergence proposal with a new `idempotencyKey`. Active, missing, or
uncertain execution records keep ownership until their state can be established.

## What to do next

| | |
| --- | --- |
| **[Publish your own data](first-dataset.md)** | Connect an existing PostGIS database instead of the bundled one. |
| **[Put it on a map](first-map.md)** | A MapLibre map reading the layer you just published. |
| **[Pick a protocol](../concepts/protocols.md)** | What each surface is for, and which clients speak it. |
| **[Harden the evaluation install](../guides/deploy/docker-compose.md)** | Local Compose: TLS, backups, resource limits. |

## Stop or remove it

<!-- docs-validation:install.cleanup mode=skip reason="Harness tears down its isolated project on every exit" -->
```bash
docker compose down              # stop, keep all data
docker compose down --volumes    # stop and permanently delete this project's data
```

`down --volumes` removes this project's data, including management state and audit history. Before
storing anything you cannot lose, read
[backup and recovery](../guides/deploy/backup-and-restore.md) — a restart is not
a backup.

## If something goes wrong

- **`port is already allocated`** — change `HONUA_HTTP_PORT` or `HONUA_GRPC_PORT`
  in `.env` and run `docker compose up -d` again.
- **Readiness times out** — `docker compose logs honua postgres`. Do not
  switch to the Development environment or disable preflight to get past a
  startup failure; it is telling you something.
- **Managed key verification fails** — check the two configured key identifiers, provider endpoint and the permissions of the running workload identity. During recovery, grant access to the original keys and their retained versions before retrying startup. [Set the managed keys](#set-the-managed-keys)
- **A pull fails** — distinguish an unpublished tag (`not found`), registry
  authorization failure, unsupported image platform, and network/proxy failure.
  These are intended public artifacts; registry credentials do not fix an
  unpublished tag. The optional .NET client uses a different registry; see
  [registry clients](registry-clients.md) only if you need it.
- **Anything else** — [troubleshooting](../guides/deploy/troubleshooting.md).

## Use Studio in Console without the assistant

For a customer installation, follow [Add Console and embedded Studio](#add-console-and-embedded-studio)
and open Console at `https://localhost:18083/console/` (or your configured port).

For a separate development environment, clone the repository from this install
directory and start its development stack on the serving image you installed:

<!-- docs-validation:studio.console mode=skip reason="Repository development stack; the public install replay uses the customer package" -->
```bash
git clone --depth 1 https://github.com/honua-io/honua-server.git honua-server-dev
(cd honua-server-dev && HONUA_SERVER_IMAGE="$(grep '^HONUA_IMAGE=' ../.env | cut -d= -f2)" \
  python3 scripts/docker/quickstart.py --profile console)
```

The development stack is a separate Compose project with its own database. It
publishes `127.0.0.1` ports `8080`, `8081`, `5432` and `5174`, so those must
be free; the quickstart above keeps `18080` and `18081`. Its admin API key is
generated per install and stored as `HONUA_ADMIN_PASSWORD` in `honua-server-dev/.env`;
every port still binds to loopback only.

Open the development Console at `http://localhost:5174` (or its configured `HONUA_CONSOLE_PORT`)
and use Studio to author maps, save and reopen versions, and request publication.
The repository's `docker-compose.yml` sets `Studio__EmbedJsStudio=true` on Console
and `Studio__EndUserAuthorization__Enabled=true` on Server. Customer sign-in,
resource authorization, draft ownership and separate publication approval still
apply. These settings enable Studio without enabling model calls; no AI overlay,
provider credentials or invocation ledger is needed.

This command uses the repository development Compose file, not the customer
package's `compose.yaml` described above. Configure customer authentication for
Console and Server before using Studio as an end user. Stop it with
`docker compose --profile console down` in `honua-server-dev`.

## Enable the built-in Studio assistant (optional)

The default quickstart keeps model calls disabled. To use the built-in browser
assistant on Bedrock, follow [Studio assistant on Bedrock](../guides/deploy/studio-assistant-bedrock.md)
for the model, region, classification and AWS access settings it reads from
`honua-server-dev/.env`. The overlay also needs a stable `HONUA_AI_DEPLOYMENT_ID`;
the first line below records a new one in that `.env` only when none is set. Then
add the assistant overlay to the same Console profile:

<!-- docs-validation:studio.assistant mode=skip reason="Optional Bedrock assistant requires operator disclosure approval and invocation admission" -->
```bash
grep -q '^HONUA_AI_DEPLOYMENT_ID=' honua-server-dev/.env || \
  echo "HONUA_AI_DEPLOYMENT_ID=honua-quickstart-$(openssl rand -hex 8)" >> honua-server-dev/.env
(cd honua-server-dev && HONUA_SERVER_IMAGE="$(grep '^HONUA_IMAGE=' ../.env | cut -d= -f2)" \
  python3 scripts/docker/quickstart.py --profile console -f docker-compose.yml -f docker/compose/docker-compose.studio-ai.yml)
```

The opt-in `docker/compose/docker-compose.studio-ai.yml` overlay adds the tool-capable provider,
exact disclosure approval and stable PostgreSQL admission identity to Studio.
Starting it makes no model call; prompts need the server's AWS role with access
to the configured Bedrock model. Keep `HONUA_AI_DEPLOYMENT_ID` stable across
restarts and upgrades. Initialize and resume the invocation ledger before
submitting a prompt. Use an updated Console image; older images calling
`/api/v1/agent/workspaces/` require a Console rebuild, since that separate API is
absent from Server trunk.
