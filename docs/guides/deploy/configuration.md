---
type: guide
title: "Configure Honua Server"
description: "You'll understand how Honua's configuration model works so you can set any option in any deployment target."
---
# Configure Honua Server

You'll understand how Honua's configuration model works so you can set any option in any deployment target. The full variable table lives in the [environment variable reference](../../reference/configuration/environment-variables.md).

**Prerequisites:** None.

## Environment variables are the configuration surface

Honua is configured entirely through environment variables. `appsettings.json` is for local development only; containers, Kubernetes, and serverless all receive the same flat env-var contract. There is no config file to mount and no config service to run.

## The `Section__Key` convention

Env vars map onto the .NET configuration tree with double underscores as the path separator, and array elements use numeric suffixes:

```bash
ConnectionStrings__DefaultConnection="Host=db;Database=honua;Username=honua;Password=secret"
Limits__Query__MaxRecordCount=5000
Cors__AllowedOrigins__0=https://app.example.com
Cors__AllowedOrigins__1=https://admin.example.com
```

Docs that write a setting as `Section:Key` (the .NET colon form) mean the same thing — replace `:` with `__` in env vars.

## Settings document (environment-size-limited hosts)

Where the environment itself is size-limited (AWS Lambda caps it at 4 KB), set one variable,
`HONUA_SETTINGS_DOCUMENT=aws:secretsmanager:<name-or-arn>`, and keep the remaining settings in that
secret as a JSON object. Nested objects map to `Section:Key`, arrays to `Section:0..n`, and flat
`Section__Key` names are accepted. Configuration sources apply in this order, later winning:

1. `appsettings.json`, `appsettings.Security.json`, `appsettings.{Environment}.json`
2. the settings document
3. environment variables
4. command-line arguments

Values inside the document may be `aws:secretsmanager:` references and resolve like environment
values. Startup refuses an unreadable, non-JSON, non-object, or larger-than-64 KB document, and
logs only the key count and the document reference. Only `aws:secretsmanager:` documents are
supported in this release. See [Keep settings out of the 4 KB Lambda environment](cloud-deployments.md#keep-settings-out-of-the-4-kb-lambda-environment)
for an example document and the IAM grant.

## Startup validation

Options are validated at startup (`ValidateOnStart`), so a malformed value fails the process immediately instead of surfacing later:

- Out-of-range `Limits__*` values, malformed control-plane URLs, and invalid TTLs abort startup with a descriptive error.
- A host with a system PostgreSQL database outside `Development` and `Test` requires a configured [managed wrapping provider](#managed-wrapping-keys) and verified access to its two keys.
- `HONUA_DEV_AUTH=true` in a Production environment refuses to start.
- A missing database connection string refuses startup with the PostGIS primary; it does not skip migrations. The full list of settings startup requires is in [Production startup requirements](../../reference/configuration/environment-variables.md#production-startup-requirements).
- A Production host with a durable operation runtime refuses to start unless `Operations__Policy__Enabled=true` and `Operations__Policy__DefaultDecision` is not `Allow`. The shipped Production policy denies by default and appends two built-in rules that let administrators (`admin`, including `admin:write` keys) and other administrative API keys (`scoped-admin-key`, for example `admin:approve`) execute typed operations; startup logs the effective policy. See [Operation policy](../../reference/configuration/environment-variables.md#operation-policy) for the built-ins, the `Operations__Policy__BuiltInProductionRules=false` opt-out, and how to add your own rules.

Confirm effective values at runtime with `GET /api/v1/admin/config` (admin auth).

### Synchronous raster admission budgets

All synchronous raster serving surfaces (OGC API Coverages, WCS 2.0, ImageServer `exportImage`/`tile`,
standalone COG tiles, and Zarr datacube tiles) share one admission policy bound from `Limits__Raster__*`:

| Variable | Default | Purpose |
|---|---|---|
| `Limits__Raster__MaxOutputCells` | `16777216` | Maximum output pixel count per synchronous request |
| `Limits__Raster__MaxSources` | `64` | Maximum contributing source rasters per request |
| `Limits__Raster__MaxBands` | `256` | Maximum requested bands |
| `Limits__Raster__MaxDecodedBytes` | `134217728` | Maximum decoded raster bytes (128 MiB) |
| `Limits__Raster__MaxDbReadBytes` | `268435456` | Maximum estimated PostGIS raster read bytes (256 MiB) |
| `Limits__Raster__MaxObjectRangeBytes` | `134217728` | Maximum cloud object range bytes per request (128 MiB) |
| `Limits__Raster__MaxRanges` | `256` | Maximum cloud object range requests per request |
| `Limits__Raster__MaxDurationMs` | `30000` | Target synchronous budget window in milliseconds |
| `Limits__Raster__MaxConcurrentGlobal` | `32` | Instance-wide concurrent synchronous raster requests |
| `Limits__Raster__MaxConcurrentPerTenant` | `16` | Per-tenant concurrent synchronous raster requests, shared between callers; anonymous requests use at most half |
| `Limits__Raster__ConcurrencyRetryAfterSeconds` | `2` | `Retry-After` hint returned with HTTP 429 concurrency denials |
| `Limits__Raster__PromotionEnabled` | `true` | Include durable geoprocessing promotion metadata on HTTP 413 responses where a durable process exists |

Static budget breaches reject before large allocations, SQL scans, or cloud range reads with HTTP `413`
(RFC 7807 `application/problem+json` on OGC Coverages, COG, and Zarr; OWS `ExceptionReport` on WCS 2.0;
GeoServices JSON error code `413` on ImageServer). Concurrency saturation returns HTTP `429` with
`Retry-After`. Inspect effective runtime values at `GET /api/v1/admin/limits/raster` (platform admin auth).

## Managed wrapping keys

A deployment with a system PostgreSQL database uses one managed key to wrap its
Data Protection key ring and a separate managed key to encrypt saved connection
credentials. Configure the same pair on all serving instances and on Honua
execution workers that share that database. Startup verifies access to both keys
and the ability to read protected state. Use the ephemeral option only for
disposable `Development` or `Test` runs. Ephemeral keys are lost on restart.

### AWS KMS

Provision two retained symmetric `ENCRYPT_DECRYPT` keys in the workload region.
Configure their full immutable key ARNs and give the workload an AWS SDK identity
such as an ECS task role, a Lambda execution role, or an EKS workload role.

```bash
Operations__SecretChannel__KeyRingProvider=AwsKms
Operations__SecretChannel__AwsKmsKeyArn=arn:aws:kms:us-west-2:123456789012:key/11111111-1111-4111-8111-111111111111
Operations__SecretChannel__AwsKmsConnectionKeyArn=arn:aws:kms:us-west-2:123456789012:key/22222222-2222-4222-8222-222222222222
```

Scope `kms:Encrypt` and `kms:Decrypt` in the IAM and key policies to the
corresponding ARN and `kms:EncryptionContext:HonuaPurpose`. The values are
`Honua.Server.DataProtectionKeyRing.v1` for the ring and
`Honua.Server.SavedConnection.v1` for saved connections. Each connection request
also carries its `ConnectionId` in the encryption context. Keep key
administration and rotation permissions on an operator role.

### Vault Transit

Provision two non-derived `aes256-gcm96` keys. Map the workload JWT to a Vault
JWT auth role bound to the workload identity and audience. Give the resulting
token only `update` on the four Transit encrypt/decrypt paths for the two keys
(for example, `transit/encrypt/honua-ring` and
`transit/decrypt/honua-ring`). Mount the projected JWT read-only and configure
trust for the Vault HTTPS endpoint in the workload's CA store.

```bash
Operations__SecretChannel__KeyRingProvider=VaultTransit
Operations__SecretChannel__VaultAddress=https://vault.example.com
Operations__SecretChannel__VaultTransitMount=transit
Operations__SecretChannel__VaultTransitKey=honua-ring
Operations__SecretChannel__VaultTransitConnectionKey=honua-connections
Operations__SecretChannel__VaultAuthMount=jwt
Operations__SecretChannel__VaultRole=honua-runtime
Operations__SecretChannel__VaultJwtFile=/run/honua/identity/token
```

Enable provider-managed rotation in place and retain historical key versions
for as long as any backup or surviving database row requires them. Initialize
a fresh database with these key identifiers. To restore a backup from this
release, configure the replacement host with the identifiers that protected
the backup. Follow [Back up and restore Honua](backup-and-restore.md).

## Secret references

Secrets don't have to be inlined. Two mechanisms exist:

1. **Connection-string references** — `ConnectionStrings__DefaultConnection` accepts provider-prefixed references such as `aws:secretsmanager:...` or `env:...`, resolved at startup before migrations run.
   `env:NAME` and the URI form `env://NAME` both read the process environment variable `NAME`; a missing or empty variable is a resolution failure, and the value is never logged. Use the `env` provider for harness/dev hosts and CI-injected secrets, and a managed store (`aws:secretsmanager:`, `azure:keyvault:`) in production.
2. **Metadata secret references** — connection metadata stores a structured reference instead of a value: `{"provider": "env", "ref": "MY_DB_PASSWORD"}` (optional `version`), with providers like `env`, `azure-key-vault`, or `connection-registry`.

For AWS references, valid explicit environment credentials take precedence. A
configured ECS or Pod Identity provider must succeed; missing tokens, rejected
endpoints, malformed responses and incomplete environment credentials refuse
resolution instead of borrowing the EC2 node role. EC2 credentials are used only
when none of these environment-selected providers is configured. The built-in secret resolver refuses
unsupported IRSA credentials; AWS SDK clients have a separate credential chain.
Keep tokens and secret values outside prompts and use an operator-allowed
reference. See [Pod Identity and IRSA](kubernetes.md#pod-identity-and-irsa).

### References supplied in a request

Imports, workflow source steps and registered connections can name a server-side secret instead of carrying the value (`accessTokenSecretReference`, `passwordSecretReference`, `honuaApiKeySecretReference`, workflow `tokenSecretReference`/`passwordSecretReference`, and a connection's `secretReference`). These references are governed by an operator allowlist and are **refused by default**: with no entry configured, no request-supplied reference is resolved. References in the server's own configuration (the mechanisms above, the admin password, licensing and storage credentials) are not affected.

| Variable | Meaning |
|---|---|
| `Security__RequestSecretReferences__AllowedEnvironmentVariables__0..n` | Environment variable names a request may name as `env:NAME`. Exact, case-sensitive match. |
| `Security__RequestSecretReferences__AllowedEnvironmentVariablePrefixes__0..n` | Name prefixes a request may name as `env:NAME`, for example `HONUA_IMPORT_`. A prefix never matches a name containing `__`, so variables that bind server configuration can only be permitted by an exact entry. |
| `Security__RequestSecretReferences__AllowedSecretReferencePrefixes__0..n` | Whole-reference prefixes for the other providers, including the provider segment, for example `aws:secretsmanager:honua/imports/` or `azure:keyvault:honua-imports:`. |
| `Security__RequestSecretReferences__DestinationBindings__N__ReferencePrefix` | Whole-reference prefix that binding `N` covers, such as `env:HONUA_IMPORT_PARTNER_` or `aws:secretsmanager:honua/imports/partner/`. |
| `Security__RequestSecretReferences__DestinationBindings__N__Destinations__0..n` | Origins (`https://host` or `https://host:port`, no path) that a secret covered by the binding may be sent to. |

A secret sent to a remote service (an import's or workflow step's token, password or API key) needs both an allowlist entry and a destination binding for the origin of the service URL in the request: same scheme, host and port. Without one the reference is refused. A GeoServices sign-in that names a separate `tokenUrl` needs bindings for both the service and the token URL. A connection's `secretReference` needs no binding, because its value is a connection string that names its own host.

For example, to let imports and workflow steps send one password to one GeoServer:

```bash
Security__RequestSecretReferences__AllowedEnvironmentVariables__0=HONUA_IMPORT_PARTNER_PASSWORD
Security__RequestSecretReferences__DestinationBindings__0__ReferencePrefix=env:HONUA_IMPORT_PARTNER_PASSWORD
Security__RequestSecretReferences__DestinationBindings__0__Destinations__0=https://geoserver.partner.example.com
```

A request-supplied reference must be the whole value, in the form `provider:identifier`. Placeholders such as `{env:NAME}` inside a longer string, surrounding whitespace, and literal connection strings are not references and are rejected. A refused or unresolvable reference is reported with one generic message; the server log records the provider and the reason.

Give imports and connections their own variables or secret path rather than allowlisting the server's credentials (`HONUA_ADMIN_PASSWORD`, `ConnectionStrings__DefaultConnection`, cloud access keys).

**Upgrading:** deployments that already use request-supplied references must add matching entries before upgrading, and a destination binding for each secret sent to a remote service. Until they do, affected imports and workflow steps fail, new connections that use `secretReference` are rejected, and existing registered connections that resolve their credentials through `secretReference` stop resolving. Connections stored with an encrypted password are unaffected.

## License renewal and source precedence

A successful admin upload persists `<LicensePath>.uploaded`, which startup reads before a resolved `Licensing__LicenseContentSecretRef`, `Licensing__LicenseContent`, or the ordinary `Licensing__LicensePath` file. Updating an environment variable or replacing that ordinary file does not override an existing upload at the same path. Renew by uploading the replacement, or stop the server and remove the override before switching to a configured source. Persist and back up the containing directory. The [license renewal procedure](../../concepts/editions-and-licensing.md#renew-or-replace-a-license) explains source alignment and verification after restart.

## `.env` files: Compose vs Kubernetes

- **Docker / Compose**: `.env` files are first-class — `docker compose --project-directory . -f docker/compose/docker-compose.production.yml --env-file .env.production up -d --wait` selects the production stack. An env file only supplies interpolation values; it does not override literal values in a Compose service. The root `docker-compose.yml` is the local Development quickstart. The repo ships [`.env.example`](../../../.env.example) (annotated catalog) and [`.env.production.example`](../../../.env.production.example) (production-tuned baseline) as starting points.
- **Kubernetes**: there is no `.env` file at runtime. Put secrets in a `Secret`, non-secrets in a `ConfigMap`, and mount both with `envFrom`; the keys are the same `Section__Key` names.

## Next steps

- [Environment variable reference](../../reference/configuration/environment-variables.md)
- [Deploy with Docker Compose](docker-compose.md)
- [Deploy on Kubernetes](kubernetes.md)


## AI model invocation limits

Configure a stable deployment identity and initialize a durable admission policy before enabling
model calls. Follow [AI invocation admission](../../reference/configuration/ai-execution-admission.md)
for PostgreSQL admission authority, operator controls, secure defaults and migration.
