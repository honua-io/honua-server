---
type: reference
title: "Environment variables"
description: "Honua is configured entirely through environment variables (or the equivalent appsettings.json keys)."
---
# Environment variables

Honua is configured entirely through environment variables (or the equivalent `appsettings.json` keys). Nested configuration sections use the double-underscore convention: `Cache__Enabled` binds to `Cache:Enabled`. Defaults below are the compiled/shipped defaults; `.env.example`, `.env.docker.example`, and `.env.production.example` in the repository root are ready-to-copy templates. Runtime configuration metadata is also served at `GET /api/v1/admin/config`.

## Production startup requirements

Outside Development and Test the server checks these settings before it serves anything, and refuses to start when one is missing or invalid. The error names the setting.

| Setting | Requirement |
| --- | --- |
| `ConnectionStrings__DefaultConnection` | Required with the PostgreSQL/PostGIS primary (the default). Without it startup is refused (`ConnectionStrings__DefaultConnection is required`); migrations are not skipped. |
| [Managed wrapping keys](../../guides/deploy/configuration.md#managed-wrapping-keys) | Required whenever a system PostgreSQL database is configured: a managed wrapping provider with verified access to its two keys. |
| `HONUA_ADMIN_PASSWORD` | Required unless OIDC sign-in is configured (`Oidc__Enabled=true` with a fully configured provider). When set, it must be at least 16 characters with uppercase, lowercase, a digit and a special character. An `aws:secretsmanager:` reference is resolved and the resolved value is checked. |
| Example secrets | Any secret set to a value shipped in this repository's examples (admin password, connection-string passwords, OIDC signing key) is refused as a placeholder. |
| `HONUA_DEV_AUTH` | Must be unset. |

## Settings document

| Variable | Default | Purpose |
| --- | --- | --- |
| `HONUA_SETTINGS_DOCUMENT` (`Settings__Document`) | — (none) | `aws:secretsmanager:<name-or-arn>` of a secret whose value is a JSON object of configuration keys (nested objects map to `Section:Key`, arrays to `Section:0..n`, flat `Section__Key` names accepted). Loaded once at startup above `appsettings*.json` and below environment variables and the command line. Values may themselves be `aws:secretsmanager:` references. An unreadable, non-JSON, non-object or larger-than-64 KB document refuses startup; only the key count and the reference are logged. Use it to stay under the 4 KB AWS Lambda environment limit; see [Keep settings out of the 4 KB Lambda environment](../../guides/deploy/cloud-deployments.md#keep-settings-out-of-the-4-kb-lambda-environment). |

## Ops autonomy

| Variable | Default | Purpose |
| --- | --- | --- |
| `Observability__OpsFindings__Autonomy__Profile` | `Unattended` | Automatically applies allow-listed deterministic tier-1 fixes when the durable policy store and action checks permit them. `ProposeOnly` requires human approval. Persisted rule policies override the profile. Tier 2 remains empty. |
| `Observability__OpsFindings__Autonomy__KillSwitchEnabled` | `false` | Stops automatic remediation. The persisted kill switch also applies across instances. |
| `Observability__OpsFindings__Autonomy__DefaultMaxAutoActionsPerWindow` | `1` | Maximum reservations per rule and per action within the window; PostgreSQL enforces the shared action budget across instances. |
| `Observability__OpsFindings__Autonomy__DefaultWindowSeconds` | `3600` | Reservation budget window in seconds. |
| `Observability__OpsFindings__Autonomy__DefaultMaxBlastRadius` | `10` | Maximum affected items allowed for an automatic fix. Larger changes require approval. |

The unattended allow-list is currently empty because no shipped actuator has proven automatic compensation. Dead-letter redrive requires human approval; unattended remediation still needs release-gate proof. A finding must also recommend a catalogued tier-1 action; unknown actions and unsafe effects fail closed.

## Database and providers

| Variable | Default | Purpose |
| --- | --- | --- |
| `ConnectionStrings__DefaultConnection` | — (**required** with the PostgreSQL/PostGIS primary) | Primary PostgreSQL/PostGIS connection string and system database. A host with a DuckDB or MySQL primary has no system database, whether or not this is set, and refuses to start outside Development and Test because the service and layer catalog is stored there. |
| `DataSource__Provider` | `postgres` | Primary provider: `postgres` (read/write), `duckdb`, or `mysql` (read-only). |
| `DuckDB__DatabasePath` | — | Path to the DuckDB database file (when `DataSource__Provider=duckdb`). |
| `DuckDB__ReadOnly` | `true` | Open the DuckDB file read-only. |
| `DuckDB__SpatialExtensionPath` | — | Optional path to a local DuckDB spatial extension binary. |
| `SqlServer__Enabled` | `true` | Register the read-only SQL Server provider alongside the primary backend. |
| `SqlServer__ConnectionString` | — | Default SQL Server connection string (leave unset when using per-layer secure connections). |
| `SqlServer__CommandTimeoutSeconds` | `60` | SQL Server read command timeout. |
| `Oracle__Enabled` | `true` | Register the read-only Oracle provider; set `false` for Native AOT builds. |
| `Oracle__ConnectionString` | — | Default Oracle connection string (leave unset when using per-layer secure connections). |
| `Oracle__CommandTimeoutSeconds` | `60` | Oracle read command timeout. |
| `MySql__ConnectionString` | — | MySQL/MariaDB connection string (when `DataSource__Provider=mysql`). |
| `MySql__EngineFlavor` | `Mysql` | `Mysql` or `MariaDb` — controls WKB axis-order handling. |
| `GeoServicesRest__Enabled` | `true` | Register the federated GeoServices REST read-through provider. The retired `ArcGisRest__*` names stop startup with a rename message. |

Provider capabilities and versions: [data sources](data-sources/README.md).

## Security and authentication

| Variable | Default | Purpose |
| --- | --- | --- |
| `HONUA_ADMIN_PASSWORD` | — (**required in production**) | Password for the admin API (`/api/v1/admin/*`). Outside Development and Test, configured passwords must contain at least 16 characters, including uppercase, lowercase, a digit and a special character. This applies to inline values and Secrets Manager values at startup and after rotation. Environment names are matched case-insensitively. |
| `Operations__SecretChannel__KeyRingProvider` | — | `AwsKms` or `VaultTransit` for [managed key custody](../../guides/deploy/configuration.md#managed-wrapping-keys). Required with a system PostgreSQL database outside Development and Test. |
| `Operations__SecretChannel__AwsKmsKeyArn` | — | Immutable symmetric KMS key ARN for the Data Protection key ring. |
| `Operations__SecretChannel__AwsKmsConnectionKeyArn` | — | Different immutable symmetric KMS key ARN for saved connection credentials. |
| `Operations__SecretChannel__VaultAddress` | — | HTTPS origin of the Vault service. |
| `Operations__SecretChannel__VaultTransitMount` | `transit` | Transit secrets engine mount. |
| `Operations__SecretChannel__VaultTransitKey` | — | Transit wrapping key for the Data Protection key ring. |
| `Operations__SecretChannel__VaultTransitConnectionKey` | — | Different Transit wrapping key for saved connection credentials. |
| `Operations__SecretChannel__VaultAuthMount` | `jwt` | Vault JWT auth mount. |
| `Operations__SecretChannel__VaultRole` | — | Vault role bound to the workload identity. |
| `Operations__SecretChannel__VaultJwtFile` | — | Projected workload JWT file readable by the server. |
| `Security__RequestSecretReferences__AllowedEnvironmentVariables__0..n` | empty | Environment variable names that a request-supplied `env:NAME` secret reference may name (exact match). With every `RequestSecretReferences` list empty, all request-supplied secret references are refused. See [Secret references](../../guides/deploy/configuration.md#references-supplied-in-a-request). |
| `Security__RequestSecretReferences__AllowedEnvironmentVariablePrefixes__0..n` | empty | Environment variable name prefixes that a request-supplied `env:NAME` reference may name. Never matches names containing `__`. |
| `Security__RequestSecretReferences__AllowedSecretReferencePrefixes__0..n` | empty | Whole-reference prefixes (provider segment included, e.g. `aws:secretsmanager:honua/imports/`) that a request-supplied reference may name for non-environment providers. |
| `Security__RequestSecretReferences__DestinationBindings__N__ReferencePrefix` | empty | Whole-reference prefix that binding `N` covers. A request-supplied secret is sent to a remote service only when a binding covers it and lists the service's origin. |
| `Security__RequestSecretReferences__DestinationBindings__N__Destinations__0..n` | empty | Origins (`https://host[:port]`, no path) that binding `N` permits. |
| `Authentication__ClientCertificates__Mode` | `Disabled` | Client-certificate auth mode: `Disabled`, `Optional`, `RequiredForNative`, `RequiredForAdmin`, `RequiredForEnvironment`. **Experimental** — has no effect unless `Capabilities__Experimental__security.mtls__Enabled=true` (or the global experimental switch); see [TLS and mTLS](../../guides/secure/tls-and-mtls.md). |
| `Authentication__ClientCertificates__EnvironmentId` | — | Environment id matched by `RequiredForEnvironment` and trust profiles. |
| `Authentication__ClientCertificates__ProtectedAdminPathPrefixes__N` | — | Admin path prefixes protected by client-certificate auth. |
| `Authentication__ClientCertificates__ProtectedGrpcServices__N` | — | gRPC service names protected by client-certificate auth. |
| `Authentication__ClientCertificates__TrustProfilesRevision` | `1` | Positive, monotonically increasing revision for the complete configured trust-profile set. Increment when changing or removing configured profiles or mappings. PostgreSQL ignores equal or older revisions during overlapping deployments. |
| `Authentication__ClientCertificates__TrustProfiles__N__*` | — | Trust-profile definitions (issuer subjects, SAN types, principal mappings, roles). |
| `Authentication__ClientCertificates__ForwardedCertificate__Enabled` | `false` | Accept proxy-forwarded client certificates. |
| `Authentication__ClientCertificates__ForwardedCertificate__TrustedProxyNetworks__N` | — | CIDR ranges allowed to forward certificates. |
| `Authentication__PortalToken__AllowQueryStringCredentials` | `false` | Accept a password or portal token in the `generateToken` query string (GET, or POST without a form body). Off by default because URLs are recorded by proxies and access logs; turn on only for a legacy client that cannot POST a form body. |
| `Authentication__PortalToken__OAuth2__AllowedRedirectUris__N` | — (empty rejects all) | Redirect-URI allow-list for the GeoServices REST Portal OAuth2 bridge. |
| `Authentication__PortalToken__OAuth2__RequirePkce` | `true` | Require PKCE on every authorization-code flow. |
| `Authentication__PortalToken__OAuth2__RotateRefreshTokens` | `true` | Rotate refresh tokens on each use. |
| `SecurityHeaders__EnableHsts` | `true` (`false` in Development/Test) | Emit HSTS headers. |
| `SecurityHeaders__HstsMaxAge` | `63072000` | HSTS max-age in seconds (2 years; minimum `86400` when HSTS is enabled). |
| `SecurityHeaders__HstsIncludeSubdomains` | `true` | Add `includeSubDomains` to the HSTS header, so browsers also require HTTPS on every subdomain of the host. |
| `SecurityHeaders__HstsPreload` | `false` | Add `preload` to this host's HSTS header. The token alone changes nothing: once the registrable (apex) domain is submitted to the preload list and browsers ship it, they hard-code HTTPS for that domain and its subdomains and is slow to undo; set `false` unless you own the apex domain and intend to submit it. |
| `Honua__SceneAccessSigning__SigningKey` | — | HMAC-SHA256 key for protected 3D Tiles scene access envelopes; required when any scene has an `AccessPolicy`. |
| `Honua__SceneAccessSigning__TokenTtlMinutes` | `15` | Scene access token lifetime. |
| `Honua__SceneAccessSigning__RefreshAfterFractionOfTtl` | `0.5` | Fraction of the TTL after which clients should refresh. |
| `HONUA_DEV_AUTH` | `false` | Development auth bypass; only active when `ASPNETCORE_ENVIRONMENT=Test` and `HONUA_DEV_AUTH_ALLOW_BYPASS=true` is also set. Production refuses to start when set. |
| `HONUA_DEV_AUTH_ALLOW_BYPASS` | — | Must be `true` for the bypass to activate. Both this and `HONUA_DEV_AUTH` are required, and both are ignored outside `Test`. |
| `HONUA_ENABLE_OBSERVABILITY_TEST_SEED` | `false` | Dev/Test-only admin fixture seed endpoint; fails startup in production. |
| `Compliance__Soc2ReadinessClaimed` / `Compliance__FedRampReadinessClaimed` | unset | Operator readiness claims for the compliance posture report. |
| `Compliance__DataResidency__Enforced` | `false` | Flips the data-residency policy view and dry-run verdict (does not block egress by itself). |
| `Compliance__Encryption__FipsModeAttested` | `false` | Operator attestation of FIPS 140-2 host mode. |
| `Compliance__Encryption__HybridTlsAttested` | `false` | Operator attestation that edge/ingress TLS has been qualified for hybrid post-quantum key exchange (`X25519MLKEM768`). |
| `Compliance__DependencyOverrides__*` | unset | Attestations for sidecar-provided capabilities (audit log, SSO, RBAC, transport encryption, data residency). |

Configured trust reconciliation preserves restrictions already stored by an administrator. Issuer subjects, issuer thumbprints and custom anchors retain only common values; incompatible chain restrictions fail closed rather than falling back to broader chain trust. Mapping validity uses the later start and earlier end. A disable on either side wins for profiles and mappings; an enabled revocation on either side remains active. If a configured revocation changes its target, both active targets are retained with stable distinct IDs. Expanding trust or removing an active revocation requires an explicit administrator change to the stored profile after reconciliation.

`Oidc__AdminAuthCallbackUri` optionally pins the backend-assisted admin OIDC broker
callback to an exact HTTPS `/admin/auth/callback` URI on a separate Console origin.
It has no default override: when unset, the broker uses `Public:BaseUrl` as before.
It does not change public API links or middleware callbacks. See the authentication
guide for validation, routing and logout limitations.

`Oidc__AllowPrivateNetworkAuthorities` (default `false`) permits OIDC backchannel
discovery, JWKS, and token requests in Production to reach private-network addresses
only for configured authority origins; off-origin endpoints stay public-only and
link-local metadata addresses remain blocked.

`Oidc__McpAuthorizationProviders__0`, `__1` and so on (default empty) name the
identity providers whose sign-in `/mcp` offers to agents: `azuread`, `google`, `okta`,
`auth0`, or `oidc` for the generic provider. Name only a provider that is configured in
these `Oidc__*` settings and issues `honua.mcp.*` scopes. A provider added in Console cannot
be named: `/mcp` does not accept its tokens. While the list names no configured provider,
`/mcp` offers no sign-in, agents connect with an API key, and the server logs one
information message at startup. A change takes effect after a restart.

OIDC provider configuration (`Oidc__*` — Azure AD, Google, Okta, Auth0, generic) and API-key management are covered in the [authentication guide](../../guides/secure/authentication.md).

### Operation policy

Typed operations (the `/api/v1/operations/{id}/submit` surface and the MCP operation tools) pass through one policy decision point configured under `Operations:Policy`. Rules are evaluated first-match-wins; when none matches, the default decision applies.

| Variable | Default | Purpose |
| --- | --- | --- |
| `Operations__Policy__Enabled` | `false` (`true` in `appsettings.Production.json`) | Enforce the policy. Disabled is a pass-through allow. Production refuses to start unless it is `true`. |
| `Operations__Policy__DefaultDecision` | `Allow` (`Deny` in `appsettings.Production.json`) | `Allow`, `Deny`, `RequireApproval`, or `DryRunFirst` when no rule matches. Production refuses to start with `Allow`. |
| `Operations__Policy__DefaultReason` | — (`No policy rule matched this caller; Production denies by default.` in Production) | Reason returned with a default decision. |
| `Operations__Policy__DefaultApprovalLane` | — | Approval lane for a `RequireApproval` default. |
| `Operations__Policy__Rules__N__OperationId` / `__Tier` / `__Role` / `__Decision` / `__Reason` / `__ApprovalLane` | none | Operator rules. `OperationId` `*` matches any operation; an unset `Tier` or `Role` matches any caller. `Role` is matched against the caller's role claims. |
| `Operations__Policy__BuiltInProductionRules` | `true` | In Production, append the two built-in administrator rules after the operator rules. Set `false` for a policy where only operator rules can allow an operation. Ignored outside Production. |

**Production semantics.** With the shipped `appsettings.Production.json`, the effective policy is: your operator rules, then two built-in rules declared in code, then the fail-closed `Deny` default.

1. `OperationId=*`, `Role=admin`, `Decision=Allow`, reason `built-in: full administrators execute directly`. Matches the bootstrap password admin and API keys with `admin`, `*`, `admin:*`, `admin:write`, or `admin:manage` grants.
2. `OperationId=*`, `Role=scoped-admin-key`, `Decision=Allow`, reason `built-in: administrative keys execute directly`. Matches API keys with narrower administrative grants such as `admin:read` or `admin:approve`. The policy decision does not widen authority: the operation surface still checks the key's grants against each operation's side effect, so an `admin:read` key cannot run a mutating operation.

Every other caller, for example a `write:*` layer write key (`layer-write-key`), an ordinary scoped key (`scoped-api-key`), or an anonymous caller, is denied with the default reason. Approved-operation credentials (`approved-operation`) need no rule: they are minted only to replay an already-approved proposal, and that replay does not consult the policy again. A decision produced by a built-in rule carries its `built-in:` reason, and startup logs the effective policy, for example `Operation policy: 0 operator rules + 2 built-in rules, default Deny (builtInRules: True)`.

Because operator rules come first, you can still restrict administrators. For example, to require approval before any administrator publishes a service:

```bash
Operations__Policy__Rules__0__OperationId=service.publish
Operations__Policy__Rules__0__Role=admin
Operations__Policy__Rules__0__Decision=RequireApproval
Operations__Policy__Rules__0__ApprovalLane=publish-review
```

To run a pure fail-closed policy instead, set `Operations__Policy__BuiltInProductionRules=false` and allow each caller with your own rules. The startup check that `Enabled` is `true` and `DefaultDecision` is not `Allow` applies either way.

### Approval

A proposal needs one yes from a person signed in to Console with a live browser session (password or OIDC) and the approval permission. That person may be the one who requested the change, including through an agent acting for them. Agents, API keys, bearer tokens and other non-interactive callers can never approve, their own proposals included. Each approval records who approved and whether they also requested the change.

| Variable | Default | Purpose |
| --- | --- | --- |
| `Operations__Approval__AllowSelfApproval` | `true` | Set `false` to require two people: the requester's own approval is then refused with a message asking for another approver. An empty value counts as unset; any other value than `true` or `false` refuses self-approval. |

## Licensing

| Variable | Default | Purpose |
| --- | --- | --- |
| `Licensing__Mode` | `Enabled` | `Enabled` or `Disabled`; any other value refuses startup. `Disabled` requires no license and grants the catalog entitlements, while authorization, runtime dependencies and Preview/Experimental boundaries still apply; it is the 2026.1 deployment posture ([2026.1: licensing disabled](../../concepts/editions-and-licensing.md#20261-licensing-disabled)). The other settings in this table apply in `Enabled` mode. |
| `Licensing__LicensePath` | unset | Ordinary signed license file and path prefix for the persisted `.uploaded` override. In `Enabled` mode, Community applies when no source is configured. |
| `Licensing__LicenseContent` | unset | Inline signed envelope, used after any uploaded override and resolved secret. |
| `Licensing__LicenseContentSecretRef` | unset | Secret-store reference to a signed envelope, used after any uploaded override. |
| `Licensing__TrustedKeys__{keyId}` | — | Trusted raw ML-DSA-65 public key (base64url) per license key id. |
| `Licensing__TrustedKeysSecretRef` | unset | Separate secret-store reference to a JSON object mapping license key IDs to raw ML-DSA-65 public keys. IDs must be unique across the secret and inline entries. |
| `Licensing__AllowAdminUpload` | `false` | Allow future admin uploads; turning it off does not undo a persisted upload. |
| `Licensing__ExpiryWarningDays` | `30` | Days before expiry at which warnings are emitted. |

After a successful upload, `<LicensePath>.uploaded` takes precedence at startup. Replacing only `LicensePath` and restarting keeps that override. Renew through the admin upload endpoint, or stop the server, remove the override, and align the configured sources before restart. See [Renew or replace a license](../../concepts/editions-and-licensing.md#renew-or-replace-a-license). Persist and back up the containing license directory.

## Caching

| Variable | Default | Purpose |
| --- | --- | --- |
| `Cache__Enabled` | `true` | Master switch for metadata/response caching. |
| `Cache__DefaultTtlSeconds` | `300` (shipped config) | Default TTL for cached metadata. |
| `Cache__ServiceTtlSeconds` | `300` (shipped config) | TTL for cached service metadata. |
| `Cache__LayerTtlSeconds` | `300` (shipped config) | TTL for cached layer metadata. |
| `Cache__QueryTtlSeconds` | `30` | TTL for cached query responses. |
| `Cache__NegativeTtlSeconds` | `30` (shipped config) | TTL for negative (missing layer/service) entries. |
| `Cache__JitterPercentage` | `0.2` | TTL jitter to avoid cache stampedes. |
| `Cache__MaxEntries` | `10000` | Max entries in each node's in-memory cache. |
| `Cache__ResponseCachingEnabled` | `false` | Cache exact public, non-spatial protocol responses (FeatureServer query, OGC API Features items, OData) separately from metadata. Off by default. Admission requires an empty principal. Cookies, a connection client certificate, and the forwarded client-certificate header count as credentials. The key includes the license fingerprint. Request or response `Cache-Control: no-cache` or `no-store` skips storage when those headers are already written. Ad hoc spatial reads and any non-default `gdbVersion` stay uncached. |
| `Cache__ResponseCachingAllowInMemoryFallback` | `false` | Allow exact response caching. The cache is per node, so with several tasks another node can serve a response up to its lifetime after an edit. Off by default. Set this only on a single server instance. |
| `Cache__ResponseCacheMaxEntryBytes` | `1048576` | Skip storing a query response whose payload is larger than this many bytes. |
| `Cache__ResponseCacheMaxBytes` | `67108864` | Skip storing a query response that would push this process over this total payload budget. |
| `Cache__KeyPrefix` | `honua:` | Prefix for cache keys. |

## MCP sessions

These settings bind from the `Mcp` section. See [Harden the MCP endpoint](../../guides/connect/ai-agents-mcp.md#harden-the-mcp-endpoint-production) for the full list.

| Variable | Default | Purpose |
| --- | --- | --- |
| `Mcp__SessionIdleTimeout` | `00:30:00` | Sliding idle TTL for an MCP session. With a system database, this is also the life of the shared session record. |
| `Mcp__StatelessSessionFallback` | `true` in Development, `false` elsewhere | Development convenience. Serves a well-formed but unknown `Mcp-Session-Id` without a session instead of returning `404`. |
| `Mcp__SessionMode` | `Auto` | Session mode on a host without a system database: `Auto` (stateless on a multi-instance host such as Lambda, in-memory otherwise), `InMemory`, or `Stateless`. |
| `Mcp__SessionSigningKey` | — | Secret, shared by every instance, that keys stateless session ids and MRTR `requestState` values. When unset, `ConnectionStrings__DefaultConnection` is used. |
| `Mcp__ApprovalConsoleUrl` | — | Absolute `https` URL of the Console that approves agent changes (`http` only on loopback). When set, a modern MCP request that declares URL-mode elicitation is sent to `<url>/inbox?proposalId=<id>` for approval. When unset, agents report the proposal and people approve in Console as before. The quickstart with Console sets `https://localhost:${HONUA_CONSOLE_PORT}/console/` on the serving API and `https://127.0.0.1:${HONUA_MANAGER_CONSOLE_PORT}/console/` on `compose-manager`. |
| `Mcp__StatelessSessionLifetime` | `08:00:00` | Absolute lifetime of a stateless session id, counted from `initialize`. |

With a system database, MCP session records are shared through the `mcp_sessions` table. A session negotiated on any instance is then honoured by every instance. Without one, a single instance keeps sessions in memory, and a multi-instance host (AWS Lambda, `Deployment__Mode=MultiNode`) issues signed stateless session ids that any instance can validate. The `initialize` result reports the mode in `_meta["honua.io/session-mode"]`.

## MCP agent usage

These install-level settings bind from `Mcp:AgentUsage`. They shape the agent
usage counts that `GET /api/v1/operate/status` reports under `agentUsage`.

| Variable | Default | Purpose |
| --- | --- | --- |
| `Mcp__AgentUsage__CaptureAgentIntent` | `false` | Keep short, sanitized intent hints per layer and tool, taken from the tool call's own `intent` argument. No request or response payload is kept. |
| `Mcp__AgentUsage__DefaultWindowMinutes` | `60` | Window the operate status counts cover. |
| `Mcp__AgentUsage__MaxRetentionMinutes` | `1440` | How long per-minute counts are kept in memory. |
| `Mcp__AgentUsage__MaxTrackedBuckets` | `512` | Most layer and tool pairs tracked at once; new pairs past the cap are counted as dropped. |
| `Mcp__AgentUsage__MaxIntentLength` | `240` | Longest intent hint kept, in characters. |
| `Mcp__AgentUsage__MaxIntentSamplesPerBucket` | `5` | Most intent hints kept per layer and tool. |

## File storage

| Variable | Default | Purpose |
| --- | --- | --- |
| `FileStorage__Provider` | `Local` | File storage backend: `Local` or S3-compatible (`AwsS3`). |
| `FileStorage__LocalStorage__BasePath` | `honua-storage-<user>` in the temporary directory (`TMPDIR`, or `/tmp`) | Root directory for local file storage. Each account on a machine has its own default. The repo Compose path overrides this to `/var/lib/honua/storage` and mounts a persistent named volume; production deployments using Local must likewise choose a durable mount. |
| `FileStorage__MaxFileSizeBytes` | `1073741824` | Maximum stored file size (1 GiB shipped default). |
| `FileStorage__AwsS3__BucketName` | — | S3 bucket name. |
| `FileStorage__AwsS3__Region` | `us-east-1` | S3 region. |
| `FileStorage__AwsS3__ServiceUrl` | — | Custom S3 endpoint (e.g. MinIO). |
| `FileStorage__AwsS3__ForcePathStyle` | `true` | Path-style addressing for S3-compatible stores. |
| `FileStorage__AwsS3__KeyPrefix` | — | Key prefix for objects this server names itself. |
| `FileStorage__AwsS3__AccessKeyId` / `FileStorage__AwsS3__SecretAccessKey` | — | S3 credentials (prefer instance roles where possible). Without them, the GDAL worker uses its ECS task role: each GDAL process that opens a registered S3 object gets the role's short-lived session credentials, and other GDAL processes get none. |
| `HONUA_STORAGE_PROVIDER`, `HONUA_S3_BUCKET`, `HONUA_S3_REGION`, `HONUA_S3_SERVICE_URL`, `HONUA_S3_FORCE_PATH_STYLE`, `HONUA_S3_ACCESS_KEY_ID`, `HONUA_S3_SECRET_ACCESS_KEY` | — | Docker Compose convenience aliases for the `FileStorage__AwsS3__*` keys. |
| `TemporaryFiles__StorageDirectory` | `honua-temp-<user>` in the temporary directory (`TMPDIR`, or `/tmp`) | Directory for exported images and print results handed out as download links. Each account on a machine has its own default. The server must own the directory. |
| `TemporaryFiles__MaxFileCount` / `TemporaryFiles__MaxTotalStorageBytes` | `5000` / `524288000` | Limits for exported images and print results handed out as download links. Callers share both limits; a caller whose share is full gets `503` with `Retry-After`. |
| `GeoServices__ExportTiles__AnonymousArtifactsPerHour` | `30` | Archives that anonymous synchronous MapServer and ImageServer `exportTiles` calls may store per server task per hour. Further anonymous calls get `429` with `Retry-After`; signed-in callers are not counted. `0` refuses anonymous synchronous exports. |

## Imports and limits

| Variable | Default | Purpose |
| --- | --- | --- |
| `Connections__ObjectStorage__QuickCreateTemplateUrl` | — | HTTPS CloudFormation template that creates the `honua-connection-*` role (the Launch Stack's `connection-role.yaml`). The object storage setup endpoint returns a quick-create link only when this, `TrustedPrincipalArn` and `InstallationId` are all set. |
| `Connections__ObjectStorage__TrustedPrincipalArn` | — | The AWS identity the server runs as (on a Launch Stack install, the server task role): the only principal a `honua-connection-*` role trusts. Returned by the setup endpoint and passed to the template as `InstallationRoleArn`. |
| `Connections__ObjectStorage__InstallationId` | — | The installation's GUID, which a `honua-connection-*` role must carry as its `honua-installation` tag. Returned by the setup endpoint and passed to the template as `InstallationId`. |
| `Connections__ObjectStorage__MaxOpenSetupsPerPrincipal` | `5` | Open (unused, unexpired) object storage setups one caller may hold. A new setup past this limit replaces the caller's oldest one. The installation-wide limit is 100. |
| `Connections__ObjectStorage__BuiltIn__Enabled` | `false` | Shows listed folders of the installation's own bucket as read-only built-in connections. |
| `Connections__ObjectStorage__BuiltIn__DataPrefixes__N` | — | One folder under `FileStorage__AwsS3__KeyPrefix` per entry. Folders the server writes are refused. No entry means no data connection. |
| `Connections__ObjectStorage__BuiltIn__PublicFiles` | `false` | Also shows the public PMTiles prefix as a built-in connection. |
| `Connections__ObjectStorage__BuiltIn__ExpectedBucketOwner` | — | 12-digit account that must own the bucket; built-ins stay off without it. |
| `Import__ObjectStore__Region` | SDK default | Optional region for the emulator S3 and STS clients. |
| `Import__ObjectStore__ServiceUrl` | — | Endpoint override for a development emulator. Refused when the environment is Production. |
| `Import__ObjectStore__ForcePathStyle` | `false` (on when `ServiceUrl` is set) | Path-style addressing for the customer-bucket client. |
| `Import__Limits__MaxObjectStoreImportBytes` | 50 GiB | Largest `s3://` object the import will accept. Published as `maxObjectStoreImportBytes` on `GET /api/v1/admin/import/limits`. An object above this size is refused before any byte is read. |
| `Import__Limits__MaxPreviewSizeBytes` | `10485760` (10 MiB) | Largest file a URL preview downloads. An uploaded file is previewed up to `Limits__Imports__MaxImportSize`; the preview returns at most `Import__Limits__MaxPreviewFeatures` features. |
| `Import__Limits__MaxPreviewFeatures` | `100` | Max features returned by a preview. Published as `limits.preview.maxPreviewFeatures` in the capability manifest. |
| `Import__Limits__MaxPreviewCountScan` | `100000` | Max features a preview reads to count a streaming file whose header carries no total. |
| `Import__Limits__BatchSize` | `1000` | Insert batch size for import writes. |
| `Import__Limits__MaxFeaturesPerFile` | `0` (no limit) | Most features one GeoJSON file, or one create-only import, may hold. A file with more is refused before any feature is stored. |
| `Import__Limits__BackgroundJobThresholdBytes` | `10485760` (10 MiB) | Largest vector upload or URL import that runs within the request. Larger files return `202 Accepted` and run as a background job. |
| `Limits__Imports__MaxSyncImportSize` | `52428800` (50 MiB) | Max file size for direct PostGIS raster uploads, which use the lower of this value and the fixed 50 MiB serving-process ceiling. |
| `Limits__Imports__MaxImportSize` | `524288000` (500 MiB) | Max file size for any upload or URL import; larger files are refused with `413`. |
| `LayerPublishing__MaterializationTimeoutSeconds` | `300` | PostgreSQL budget, in seconds (1–3600), for the canonical snapshot copy made when a layer is published or its snapshot is refreshed, such as automatic publication after a large import. It is a wall-clock and command budget for that copy only; ordinary query timeouts are unchanged and caller cancellation still applies. Expiry rolls the publication back, keeps the imported table, and reports the import as needing review. Out-of-range values fail at startup. |
| `LayerPublishing__AsyncMaterializationTimeoutCeilingSeconds` | `14400` | Ceiling, in seconds (at least `LayerPublishing__MaterializationTimeoutSeconds`, at most 43200), for a background publication job's snapshot budget. A job's budget grows with its source row count at 200 µs per row, never below `LayerPublishing__MaterializationTimeoutSeconds` and never above this ceiling. Synchronous publishes and snapshot refreshes keep the fixed budget. Out-of-range values fail at startup. |
| `LayerPublishing__AsyncPublishRowThreshold` | `10000` | Nonnegative integer row threshold for a pollable publication job. Only sources strictly above the threshold queue: equality stays synchronous; zero queues every nonempty source. This changes operation observation, not its success criteria. Invalid values fail at startup. |
| `LayerPublishing__MaterializationBatchSize` | `5000` | Positive integer row count per keyset snapshot statement within the publication transaction. Larger batches can increase memory use and lock pressure. Invalid values fail at startup. |
| `LayerPublishing__ValidationSampleRows` | `100000` | Positive integer. Publish validation checks geometry validity, geometry types, SRIDs and row counts on at most this many source rows, so a large table never needs a full scan to publish. A larger source reports a `sampled-scan` warning. |
| `LayerPublishing__ValidationTimeoutSeconds` | `20` | Seconds (1–3600) each publish validation scan and key uniqueness check may run. A geometry scan that runs out of time is a `geometry-scan` warning; a key uniqueness check that runs out of time refuses the key, because it is unproven. |
| `Migration__AllowedServiceHostSuffixes__N` | — (unset) | Optional remote GIS migration/import source allowlist. Each entry matches the exact host or its subdomains. Unset permits any otherwise-safe public host; an explicitly empty array rejects all hosts. |
| `Limits__MaxUploadSizeBytes` | `104857600` (100 MiB) | General upload ceiling. |
| `Limits__GeoParquet__MaxRowsPerBatch` | `1024` | Maximum rows per Arrow batch. A query response starts one Parquet row group per batch. |
| `Limits__GeoParquet__MaxEstimatedBatchBytes` | `8388608` (8 MiB) | Byte admission estimate per batch; an individual row must fit. |
| `Limits__GeoParquet__MaxEstimatedInputBytes` | `134217728` (128 MiB) | Byte admission estimate for a materialized GeoParquet query result. |
| `Limits__GeoParquet__MaxScratchBytes` | `536870912` (512 MiB) | Combined disk ceiling for streaming Hilbert feature/index scratch files and encoded output (including simultaneous spools during schema upgrades). Streaming Hilbert exports spill to disk; `MaxEstimatedInputBytes` bounds their in-memory batch estimate rather than cumulative input. Scratch files are private and deleted on close. |
| `Limits__GeoParquet__MaxResponseBytes` | `67108864` (64 MiB) | Encoded HTTP GeoParquet payload ceiling, including footer. Query responses ignore `MaxArtifactBytes`. |
| `Limits__GeoParquet__RowsPerRowGroup` | unset | Stored-artifact row-group length. Unset uses 16384. Values outside 1–150000 fail startup. HTTP GeoParquet responses ignore this and keep one row group per batch. |
| `Limits__GeoParquet__MaxArtifactBytes` | unset | Byte cap for a stored GeoParquet artifact. Unset: an Export capture uses `MaxResponseBytes` and a background layer export uses `MaxScratchBytes`. It does not raise the HTTP response cap. A background export that hits a limit fails with the setting name and its value. |
| `Limits__Query__MaxRecordCount` | `10000` | Max features per query response. |
| `Limits__Query__DefaultRecordCount` | `1000` | Default page size when the client does not specify one. |
| `Limits__Query__MaxOffset` | `1000000` | Max pagination offset. |
| `Limits__Query__QueryTimeout` | `00:00:30` | Per-query timeout. |
| `Limits__Query__MaxBboxAreaSqKm` | `0` (off) | Max ground area (km²) of a FeatureServer or MapServer query geometry's envelope. Off by default, because zoomed-out maps of global layers send whole-world envelopes and record limits, paging and the query timeout already bound query cost. Set it to refuse very large spatial sweeps; `100000000` admits every state and national extent and refuses hemisphere and whole-world envelopes. |
| `Limits__Query__MaxMapLayersPerRequest` | `50` | Max layer tokens in one WMS GetMap/GetFeatureInfo `LAYERS` or `QUERY_LAYERS` list; larger lists are rejected with `InvalidParameterValue`. MapServer `dynamicLayers` entries and WFS 2.0 GetFeature queries (query × type name) use the same limit, raised to the service's own published layer count when that is larger; over-long requests get HTTP 400. |
| `Limits__Replica__MaxChangesPerLayer` | `50000` | Max adds, updates, or deletes per layer in one offline replica response. Larger backlogs are delivered in consecutive generation windows (`exceededTransferLimit: true`), never rejected. |
| `Limits__Geometry__MaxVerticesPerGeometry` | `50000` | Max vertices accepted per geometry. Also the most vertices a Geometry Service request may add to one geometry (`densify`, shape-preserving measurement). |
| `Limits__Geometry__MaxGeometrySize` | `5242880` (5 MiB) | Max geometry payload size. |
| `Limits__Geometry__MaxCoordinatePrecision` | `8` | Max coordinate decimal precision. |
| `Limits__Geometry__MaxOverlayCandidatePairs` | `2000000` | Max segment pairs that could cross in one Geometry Service overlay, union, cut, trim, generalization, repair, relation or offset; a quarter of it for callers that are not signed in. Checked before each geometry or pair is computed; a request over it returns a 400 error. |
| `Limits__Edits__MaxFeaturesPerEdit` | `500` | Max features per edit operation. |
| `Limits__Edits__MaxEditsPerTransaction` | `2500` | Max edits per transaction. |
| `Limits__Edits__MaxPayloadSize` | `26214400` (25 MiB) | Max edit payload size. |
| `Limits__Attachments__MaxAttachmentSize` | `5242880` (5 MiB) | Max single attachment size. |
| `Limits__Attachments__MaxAttachmentsPerFeature` | `5` | Max attachments per feature. |
| `Limits__Attachments__AllowedMimeTypes` | `image/*,application/pdf,text/plain,text/csv,application/json` | Allowed attachment MIME types. |
| `Limits__Tiles__MaxFeaturesPerTile` | see `.env.example` | Max features rendered into one vector tile. A denser tile keeps an even sample of its features (ordered by a hash of the object id), so it is thinned across its whole area rather than by import order. An OGC API PNG tile draws every feature and reads them in pages of this size. |
| `Limits__Tiles__TileTimeout` | see `.env.example` | Per-tile generation timeout. |
| `Limits__Tiles__MaxTileZoom` / `Limits__Tiles__MinTileZoom` | `22` / `0` | Served zoom range. |
| `TileOptions__SimplifyZoom` | see `.env.example` | Zoom at or below which each geometry is simplified, by at most one tile grid cell, before encoding. |
| `TileOptions__CacheMaxAge` | see `.env.example` | `Cache-Control: max-age` for tile responses (seconds). |
| `TileOptions__TileExtent` / `TileOptions__TileBuffer` | `4096` / `256` | MVT tile extent and buffer. |
| `TileMatrixSets__Catalog__<n>` | empty | Built-in catalogue tile matrix set ids to advertise, or `*` for all. See [Tile matrix sets](tile-matrix-sets.md). |
| `TileMatrixSets__CustomJsonFiles__<n>` | empty | Paths to OGC TMS 2.0 JSON tile matrix set files. See [Tile matrix sets](tile-matrix-sets.md). |
| `Raster__DynamicTiling__MaxSourceTilesPerOutputTile` | `16` | Most stored COG tiles one reprojected tile may read (1 to 64). A request over it means the file lacks an overview for that zoom. |
| `Raster__DynamicTiling__MaxCompressedBytesPerOutputTile` | `33554432` (32 MiB) | Most bytes one reprojected tile may read from object storage (1 MiB to 1 GiB). |
| `Raster__DynamicTiling__MaxDecodedBytesPerOutputTile` | `67108864` (64 MiB) | Most memory the decoded samples of one reprojected tile may use (1 MiB to 1 GiB). |
| `GeoServices__ImageServer__TileMatrixSets__Enabled__<n>` | empty | Registered grid ids that ImageServer WMTS serves next to `WebMercatorQuad`; the settings above do not reach it. See [ImageServer WMTS](tile-matrix-sets.md#imageserver-wmts). |
| `Limits__Analytics__MaxInputFeatures` | `100000` | Max input features for spatial analytics queries. |
| `Limits__Analytics__MaxInputBytes` | `536870912` | Max cumulative serialized geometry and attribute bytes a layer-sourced geoprocessing job streams from one layer before computing; exceeding it fails the job with a resource-limit message. |
| `Limits__Elevation__MaxSampleCount` | `500` | Max samples per elevation profile request. |

The effective import limits are also served at `GET /api/v1/admin/import/limits`.

## Observability

| Variable | Default | Purpose |
| --- | --- | --- |
| `Observability__Prometheus__Path` | `/metrics` | Native Prometheus scrape endpoint path. Metrics are always collected and the endpoint is always mapped; it requires the `Admin` policy. Health probes (`/healthz/live`, `/healthz/ready`) are always registered. |
| `Tracing__Enabled` | `true` | OpenTelemetry distributed tracing. Spans are exported once `Tracing__OtlpEndpoint` or, failing that, `OTEL_EXPORTER_OTLP_ENDPOINT` is set; set `false` to turn tracing off. |
| `Tracing__SamplingRatio` | `0.1` | Fraction of root traces sampled, from `0.0` to `1.0`, when adaptive sampling is not configured; the shipped `appsettings.json` sets `0.1`. `0` turns sampling off and `1` samples everything; a value in between samples root traces and lets child spans follow their parent. |
| `Observability__OpsFindings__ServingLatencyWarmUpMinutes` | `10` | Requests that finish within this many minutes of process start do not count toward serving latency (0 to 120). Health probes, event streams, WebSocket upgrades and streaming gRPC calls never count. |
| `Observability__OpsFindings__ServingLatencyBreachWindowCount` | `3` | A serving-latency or error-rate finding opens only when the breach holds over this many consecutive windows of `Observability__OpsFindings__ServingLatencyLookbackMinutes` (default `5`, the rolling serving window each one-minute bucket records): every bucket in that span breaches, the buckets reach back at least one window less than that, and no window goes unsampled (1 to 60). Each bucket also needs `Observability__OpsFindings__ServingLatencyMinSampleCount` requests (default `20`). |
| `Observability__OpsFindings__CacheHitRatioMinLookups` | `200` | The cache hit ratio is not judged, and never makes production health Degraded, until the cache has seen this many lookups (at least 1). |
| `Observability__LayerUsage__Enabled` | `false` | Keep a sampled record of which layers are requested, by which caller, with status, bytes, duration and bounding box. Read it at `GET /api/v1/admin/usage/layers` (totals by layer) and `GET /api/v1/admin/usage/layers/export` (JSON Lines). With a PostgreSQL catalog the record is stored in the database, so it survives a restart and covers every server. Requests never wait for the write: samples are buffered in memory and written about every 5 seconds, sooner when many are waiting, and at a graceful stop. A crash loses the samples since the last write. While the database is unreachable up to 10,500 samples wait for it and later ones are dropped; after 5 minutes of failed writes the oldest 500 are given up too, and again after each further 5 minutes. The final write at a stop takes about 5 seconds at most. The log reports lost samples: the first loss, each time the total doubles, and what is left at a stop. A request that names more than 20 layers is recorded with the first 20. Recorded requests: WMS, WFS, WCS and WMTS requests whose query string names the layer, OGC API collection requests, and FeatureServer and MapServer requests that name a layer. Not recorded: OData, gRPC, ImageServer, WMTS paths without a query string, WFS request bodies, and MapServer tiles or images that name no layer. |
| `Observability__LayerUsage__SampleRate` | `0.01` | Fraction of requests recorded, from `0` to `1`. Use `1` to record every request of the types above. At a lower rate a rarely used layer can have no record at all. |
| `Observability__LayerUsage__RetentionDays` | `30` | Records older than this are not reported and are deleted (1 to 3650). |
| `Observability__LayerUsage__MaxStoredRows` | `1000000` | The most records kept, whatever their age (at least 1); the oldest are deleted first, by a sweep every 10 minutes. The totals of a full million records take seconds, or longer than the 30-second query limit when requests name millions of different layers; ask for a later `since` then. The totals name the oldest record they cover (`oldestSampleAt`), and use before it is unknown. A layer missing from the totals is not proven unused: check the sample rate and the request types that are recorded before you retire it. |
| `Observability__LayerUsage__ExportToAuditSinks` | `false` | Also send each stored record to the destinations enabled under `AuditLog__Export`, as a `DataExport` event with the action `layer.usage.sample`. Each destination has its own queue of 20 batches of up to 500 records. A batch that is retried after a partial failure can deliver a record more than once, each time with the same `CorrelationId`. Records that a destination refuses, is too slow for, or does not take within 5 seconds of a shutdown are not sent again; they stay readable through the export route. |
| `AuditLog__Export__Enabled` | `false` | Forward persisted audit events to the enabled destinations under `AuditLog__Export` (`Splunk`, `Sentinel`, `S3`, `Syslog`). Delivery is best-effort and asynchronous: events are queued after the PostgreSQL audit write succeeds and never block or fail the audited request. Each destination has its own bounded in-memory queue of 1,024 events; when full, newer events are dropped for that destination, logged, and surfaced as `Degraded` on the `audit-export` health check. Retries follow `AuditLog__Export__Dispatch`, so a transient or partial failure can deliver an event more than once (with the same `CorrelationId`); exhausted or residency-rejected batches go to the in-memory dead-letter store and mark `audit-export` `Degraded`. Graceful shutdown drains for up to 5 seconds; queued events remaining after that or lost in a crash are not re-sent (the PostgreSQL audit log remains the system of record). |
| `Alerts__Ops__ConsoleBaseUrl` | — (none) | The address people open the Console at, such as `https://maps.example.org/console/`. Operations notices (SMTP email and the email subscriptions of an AWS SNS topic) link to the finding or approval under it and name the install by its host. Outside Development and Test it must be an absolute `https` URL. When unset, notices name the Console page to open instead of printing a link. |

## CORS

| Variable | Default | Purpose |
| --- | --- | --- |
| `Cors__AllowedOrigins__N` | — (none) | Allowed origin, one index per origin. |
| `Cors__AllowCredentials` | `false` | Allow credentialed cross-origin requests. |

Each `Cors__AllowedOrigins__N` entry is either an exact origin or a subdomain wildcard. The local Development policy reads `Cors__DevelopmentOrigins__N` first and accepts only exact origins there. Every entry must be one of these forms:

- **Exact origin**, such as `https://app.example.com` or `https://app.example.com:8443`: an absolute URL, matched case-insensitively against the browser's `Origin` header, so scheme, host and port must all agree.
- **Subdomain wildcard**: `*.example.com`, `https://*.example.com` or `http://*.example.com`. It matches any host that ends in `.example.com` on any port, but not `example.com` itself; with a scheme it also requires that scheme.
- **Only exact origins when `Cors__AllowCredentials=true`**: a wildcard entry then refuses startup.
- **Refused entries**: a bare `*`, a wildcard with a port (`https://*.example.com:8443`), a wildcard with a path, a `*` anywhere other than the leading `*.`, and an exact origin with a path or trailing slash. The server refuses to start and names each entry; the same rules apply to `HONUA_ADMIN_UI_CORS_ORIGINS` and to origins changed at runtime.

## Feature flags

| Variable | Default | Purpose |
| --- | --- | --- |
| `HONUA_SERVE_API_DOCS` (`ServeApiDocs`) | `true` in Development, else `false` | Serve the interactive API explorer at `/docs` ([details](../openapi-and-explorer.md)). |
| `HONUA_SKIP_MIGRATIONS` | `false` | Skip database migrations on startup; the server verifies the migration journal against its binary instead. Apply the migrations out of band first with `HONUA_MIGRATE_ONLY=true`. |
| `HONUA_MIGRATE_ONLY` | `false` | Apply database migrations, print one JSON summary line to standard output and exit without serving. Runs the PostGIS preflight and migration-safety checks. Outside Development and Test, the migrator requires the deployment's [managed wrapping keys](../../guides/deploy/configuration.md#managed-wrapping-keys) and verifies access before planning migrations. A licence and admin password are unnecessary. Also accepted as `--HONUA_MIGRATE_ONLY=true`. Ignores `HONUA_SKIP_MIGRATIONS` and refuses to run inside AWS Lambda. See [exit codes and summary fields](../../guides/deploy/upgrade-and-rollback.md#run-migrations-out-of-band). |
| `Database__PreferSerialBoundedSpatialReads` | unset (automatic) | Serial planning for eligible source-backed point bbox reads with limits of 1–1,000, offsets up to 1,000 and default ordering. Set `false` to opt out; `true` explicitly enables the same bounded policy. Counts have an independent policy below. Aggregates, streaming, tiles, pages over 1,000 features, offsets beyond 1,000 and caller-owned transactions retain ordinary planning. See the [PostGIS profile](data-sources/postgis.md#bounded-source-backed-spatial-reads). |
| `Database__ForceCustomPlanForPointViewports` | `false` | Force a transaction-local custom plan for eligible unfiltered first-page point bbox reads with a limit of 100. Requires bounded serial reads. See the [PostGIS profile](data-sources/postgis.md#bounded-source-backed-spatial-reads). |
| `Database__DisableJitForSourceSpatialCounts` | `false` | Opt-in transaction-local JIT suppression for exact counts on source-backed point layers with simple intersects/envelope bboxes. Preserves predicates and parallel-worker settings; excludes ambient and borrowed transactions. See the [PostGIS count profile](data-sources/postgis.md#source-backed-spatial-counts). |
| `Database__PreferSerialSourceSpatialCounts` | unset (automatic) | Serial planning for exact counts associated with eligible bounded source-backed point bbox reads. Standalone and unbounded counts retain database planning. Set `false` to opt out or `true` to include eligible standalone spatial counts. Independent of count JIT suppression and the read option; excludes distinct, non-default versions and caller-owned transactions. See the [PostGIS profile](data-sources/postgis.md#source-backed-spatial-counts). |
| `Database__ReuseTableTotals` | `true` | Return the exact total of an unfiltered table from the database session that last counted it while the database snapshot is unchanged. Set `false` to scan the table for every total. See [whole-table totals](data-sources/postgis.md#whole-table-totals). |
| `Database__MigrationSafety__ContractApplyPolicy` | `Gate` | `Gate` requires explicit approval before pending reviewed contract-phase (schema-narrowing) migrations apply on an existing database. Journal-scoped: fresh installs always provision fully. See [Deploy with Docker Compose — Upgrade & Rollback](../../guides/deploy/docker-compose.md#upgrade--rollback). |
| `HONUA_APPROVE_CONTRACT_MIGRATIONS` | unset | One-shot operator approval nonce printed by the migration safety error. Unset it after the upgrade. |
| `Database__AdoptSeededSchemaOnFirstMigration` | `false` | For test and certification fixtures that create migration-owned tables before the server's first boot. When `true` and the migration journal (`public.schema_versions`) is empty, the pending migrations adopt complete seed-created tables instead of failing with `SchemaExistsWithoutJournal`. Before anything runs, each present table is checked against its creation migration: every column and its type, nullability, default/generated expression and owned sequence, required constraints, partitioning and table properties, and definitions of existing indexes. Missing tables and standalone indexes and later schema alterations are left to the pending migrations; the full schema floor is verified afterwards. Has no effect once any migration is journaled. Leave it unset in production so a database that has lost its journal fails closed. |
| `Database__MigrationSafety__BackupCommand` | — (none) | Optional shell command run immediately before contract-phase migrations apply on an existing database (e.g. `pg_dump ...`); non-zero exit aborts the migration run. Configuration-source only — never settable via the admin API or database. |
| `FeatureChangeEvents__Webhook__Enabled` | `false` | Enable outbound webhook delivery of feature-change events. |
| `FeatureChangeEvents__Webhook__Url` / `FeatureChangeEvents__Webhook__Secret` | — | Webhook target URL and HMAC signing secret. |
| `FeatureChangeEvents__Webhook__MaxAttempts` | `5` | Delivery attempts per event (exponential backoff). |

Outbound clients using DNS-validated direct connections, including feature-change webhooks, URL imports, migration sources and external-service discovery, ignore system HTTP proxy settings. Permit direct egress to their configured destinations.

### Rate limits and throttles

Request-rate limiting belongs at your edge proxy, load balancer, or WAF. The server has two independently configured groups:

| Variable | Default | Purpose |
| --- | --- | --- |
| `RateLimiting__General__Enabled` | `false` | General per-caller request limits. Off by default so ordinary map, query, tile and upload traffic is never refused by the server; opt in only to supplement edge limits. |
| `RateLimiting__General__GlobalRequestsPerMinute` | `6000` | All requests from one caller (authenticated user or API key, otherwise source address). Range `1`–`100000`. |
| `RateLimiting__General__QueryRequestsPerMinute` | `3000` | Feature queries, map, image and tile-package exports, image statistics, and spatial analytics (`/items`, `query`, `queryRelatedRecords`, `queryAttachments`, `generateRenderer`, `queryTopFeatures`, `queryDateBins`, `queryBins`, `queryH3`, `queryClusters`, `spatialJoin`, `queryBufferAggregate`, `queryDensity`, `find`, `identify`, `export`, `exportImage`, `exportTiles`, `generateKml`, `image.kmz`, `getSamples`, `calculateVolume`, `computeStatisticsHistograms`, `computeClassStatistics`, `computeHistograms`, WFS, WMS, WCS, OData). Range `1`–`100000`. |
| `RateLimiting__General__MetadataRequestsPerMinute` | `1200` | Service, layer and capabilities documents. Range `1`–`100000`. |
| `RateLimiting__General__UploadRequestsPerMinute` | `60` | Uploads, imports and attachment adds. Range `1`–`10000`. |
| `RateLimiting__Throttles__Enabled` | `true` | Authentication and abuse throttles. They stay on when general limiting is off. |
| `RateLimiting__Throttles__PasswordSignInPerMinute` | `30` | Built-in administrator password sign-in (session and bearer), per source address. Failed passwords are also limited by `Authentication__FailedAttempts__*`. |
| `RateLimiting__Throttles__SingleSignOnPerMinute` | `300` | Single sign-on start (authorize URL), code exchange and the browser sign-in callback, per source address. |
| `RateLimiting__Throttles__BearerIssuancePerMinute` | `60` | Console operator bearer issuance, per signed-in user. |
| `RateLimiting__Throttles__InvalidCredentialPerMinute` | `1000` | Requests carrying an invalid MCP bearer, portal token or job capability, per source address. |
| `RateLimiting__Throttles__PortalTokenPerMinute` | `300` | GSR portal `generateToken`, per source address. |
| `RateLimiting__Throttles__AiChatPerMinute` | `30` | Retired Studio AI chat throttle (accepted by configuration binding, currently applied by no endpoint). |

Why the general defaults are this high: a desktop GIS paging through a layer asks for one page after another as fast as the server answers, and a web map with ten layers sends a query or tile request per layer on every pan and zoom. Several people behind one office address share an anonymous budget. Limits sized for an API (around 100 queries a minute) refuse that traffic; the defaults above leave room for it while still bounding a single runaway client.

The sign-in throttles are sized for an office behind one address: password sign-in carries no account name (it is the one built-in administrator), so the limit is per address, counted together for every session or identity at that address, and set well above what colleagues signing in at the start of the day need, while the failed-credential lockout bounds password guessing. Source addresses come from forwarded headers only when `ForwardedHeaders__Enabled=true` and the proxy is listed in `ForwardedHeaders__KnownProxies__*` or `ForwardedHeaders__KnownNetworks__*`; otherwise the connection address is used.

A refused request gets `429` with `Retry-After` and an error body that names the limit and the setting that controls it. MCP answers with HTTP 200 and a JSON-RPC error carrying the same text, `retryable` and `retryAfterSeconds`; gRPC answers with status 8 (`RESOURCE_EXHAUSTED`), the text in `grpc-message`, and the retry delay in response metadata. With PostgreSQL configured, policies persist across restarts and counters enforce one shared budget across replicas using database time for fixed windows, returning HTTP 503 with `Retry-After` when the shared policy or counter store is unavailable. Deployments without PostgreSQL use process-local policies and counters (a limit of N admits up to N requests per window on each replica). The removed keys `RateLimiting__Enabled`, `RateLimiting__GlobalRequestsPerMinute`, `RateLimiting__QueryRequestsPerMinute`, `RateLimiting__MetadataRequestsPerMinute`, `RateLimiting__UploadRequestsPerMinute` and `RateLimiting__StatusCode` are ignored: their values are not applied, and the server logs one startup configuration warning per key naming its replacement (`RateLimiting__General__*` or `RateLimiting__Throttles__*`; refusals always use `429`). Invalid values in the two new groups still stop startup.

### Scene limits

These limits are fixed. A scene over one of them is still served as 3D Tiles.

- **Scene tilesets served as I3S:** at most 2,000,000 JSON names, values and brackets in the tilesets of one scene. The I3S layer description names the limit. If the server uses its own geometry provider, the tileset file can also hold at most 32 MiB, and the node page error names the limit.
- **Scene height range:** the server reads it from tileset files of at most 128 MiB, in which one name or value can hold at most 1 MiB. Over a limit, the I3S layer document uses the heights stored with the scene, if any, and the server names the limit in its debug log.

### Fixed request limits

These request limits are fixed. Unless a limit says otherwise, a request over it returns a 400 error that names the limit.

- **Sort terms:** at most 100 in one request, on every protocol: `orderByFields` in GeoServices, `sortby` in OGC API Features and STAC, `sortBy` in WFS, `$orderby` in OData and SensorThings, and `order_by` in gRPC.
- **Geometry Service `generalize`:** at most 50,000,000 distance checks. If a request is refused, send fewer vertices or raise `maxDeviation`.
- **Geometry Service `distance`:** a planar distance makes at most 200,000,000 comparisons of vertices and segments. Two lines of 50,000 vertices that run side by side fit.
- **ImageServer `measure`:** a geodesic area is measured in at most 500,000 steps of up to 10 km, with at least one for each edge. The number of rings times the vertices of the first ring may be at most 100,000,000.
- **Form submission lists:** at most 100 `attachments`, 5,000 `values` and 10,000 row IDs and sections in `repeatRowIds`.

These limits follow the named settings:

- **Entries in a gRPC request message:** one per 16 bytes of the largest message the caller may send: 1,048,576 at the default `Grpc__MaxReceiveMessageSize` of 16 MB, and 65,536 at the default 1 MB without a credential. Each list element, attribute, coordinate and undefined field is one entry; packed number lists do not count. The call ends with `INVALID_ARGUMENT` and a text that names the limit.
- **gRPC health check request:** at most 4,096 bytes (fixed), also after decompression. The call ends with `RESOURCE_EXHAUSTED`.
- **gRPC message size after decompression:** `Grpc__MaxReceiveMessageSize` (16 MB) with a credential, and `Limits__Query__MaxReadOnlyPayloadSize` (1 MB) without one. The call ends with `RESOURCE_EXHAUSTED`.
- **Edits without a credential:** the request body is at most `Limits__Query__MaxReadOnlyPayloadSize` (1 MB) on FeatureServer `applyEdits`, `addFeatures`, `updateFeatures` and `deleteFeatures`, GPServer `submitJob`, and every gRPC edit and plan call. HTTP routes answer with status 413, GeoServices routes with an error body that has code 413, and gRPC with `RESOURCE_EXHAUSTED`, or with HTTP status 413 if the request declares its length.

### ImageServer training areas

Merging the areas of one class in `computeClassStatistics` may add at most 100,000 vertices where segments cross, and all classes of a request at most 400,000. One class may count `Limits__Geometry__MaxOverlayCandidatePairs` pairs of segments that could cross, and all classes four times that; both are a quarter for callers that are not signed in. All areas together may have at most 100,000 vertices. The areas of a request may cross or touch themselves in at most 5,000 places in total; places where two areas meet do not count. A class of one area is not merged and does not count. A request over a limit returns a 400 error.

For each class, the number of areas is multiplied by the sum of its areas and 15 for each hole that merging them can leave. All classes of a request together may come to at most 450,000,000. These holes are counted:

- the holes of the areas
- one for each two vertices that merging adds
- one for each segment by which the different segments of the areas outnumber their different corners, because areas with matching corners can close a gap between them; flat areas, which enclose nothing, do not lower this count

If a request with many areas, such as those of an image segmentation, is refused, send fewer areas per class or fewer classes per request.

### Import limits

These limits apply to every file import. A refused file ends the import with an error that names the limit. A rejected row is listed in the import report, and the other rows are imported. A limit without a setting is fixed.

| Applies to | Limit | Over the limit | Setting |
| --- | --- | --- | --- |
| CSV header, or attributes of one feature | 10,000 columns | File refused | |
| Vertices in the geometry of one row | 100,000; a GeoJSON, CSV, WKT, KML, GML or GPX geometry is counted while it is read | Row rejected; a FlatGeobuf or GeoServices JSON file is refused | `Import__Limits__MaxVertices` |
| Rings in the geometry of one row | 1,000 | Row rejected; a FlatGeobuf or GeoServices JSON file is refused | `Import__Limits__MaxRings` |
| Text of one KML or GML coordinate list | 16,777,216 characters | Row rejected | |
| Attributes of one KML, GML or GPX feature | 64 MiB, at two bytes per character | File refused | `Import__Limits__MaxSingleFeatureBytes` |
| Invalid geometry of one row that needs repair | 10,000 places where its boundary crosses itself, and 20,000,000 segment comparisons to find them | Row rejected | |
| Assigning the holes of one polygon to its outer rings | 10,000,000 comparisons | Row rejected | |
| Key field of an import | 10,000,000 different values | File refused | |
| Archive (zipped shapefile, geodatabase or KMZ) | 10,000 entries | File refused | `Import__Limits__MaxArchiveEntries` |
| Folders in a geodatabase archive | 1,000 folders, 16 levels deep | File refused | |
| `.prj` and `.cpg` file of a shapefile | 64 KiB each | File refused | |
| Table definitions of a GeoPackage | 16 MiB | File refused | |
| One row group of a GeoParquet file | 100 MiB in memory | File refused | `Import__Limits__MaxMemoryBytes` |
| Decoded text, binary, list and struct values of a GeoParquet file | 1 GiB, or 200 times the file size when that is more | File refused | `Import__Limits__MaxArchiveExtractedBytes`, `Import__Limits__MaxArchiveCompressionRatio` |
| Tile package | 100,000 archive entries and 10,000,000 tiles in the imported zoom levels | File refused | |

A GeoParquet file can be uncompressed or use Snappy, GZIP, Brotli, Zstandard or LZ4_RAW compression. LZO compression is refused, and so is the older LZ4 compression when a column is delta-encoded; the error names the compression.

### XML limits

These limits are fixed.

- **XML requests:** in the XML of an OGC, SOAP or style request, a sign-in response or a GPX file, a name or a namespace may have at most 1,024 characters, and one element at most 1,024 attributes. XML read from another server has the same limits. Some protocols answer with their general error for XML that is not valid.
- **SAML signatures:** a `PrefixList` may name at most 256 different prefixes. A sign-in response or sign-out request over it is refused.

## Admission and pooling

Database connection pool and query admission:

| Variable | Default | Purpose |
| --- | --- | --- |
| `Limits__Connections__MaxConcurrentQueries` | `200` | Ceiling on concurrently executing database queries. |
| `Limits__Connections__MaxConnectionPoolSize` | `200` | Npgsql pool maximum. |
| `Limits__Connections__MinConnectionPoolSize` | `20` | Npgsql pool minimum. |
| `Deployment__MaxTasks` | unset | Most server tasks that run at once against one database (the autoscaling maximum). With a value above 1, or `Deployment__Mode=MultiNode` and no count, each pool is sized from the database limit and admin changes to settings held in one task's memory are refused. |
| `Database__InstanceClass` | unset | Database instance class, for example `db.t4g.small`. Pool sizing reads the database's connection limit from it. |
| `Database__MaxConnections` | unset | The database's `max_connections`. Wins over `Database__InstanceClass`. Automatic sizing reserves capacity for up to `2 × Deployment__MaxTasks` during rolling deployments (one listener and two pools per task within an 80% budget); it refuses a budget too small for one connection per pool. |
| `Limits__Connections__ConnectionIdleLifetimeSeconds` | `600` | Idle connection lifetime. |
| `Limits__Connections__CredentialUnwrapReuseSeconds` | `5` | Seconds a source-bound read may reuse the pool of a just-unwrapped stored credential without calling the key service (0 to 60). `0` unwraps for every read. See [PostGIS](data-sources/postgis.md). |
| `Limits__Connections__CommandTimeoutSeconds` | `30` | Database command timeout. |
| `Limits__Connections__RequestTimeout` | `00:01:00` | End-to-end request timeout. Live streams and declared streamed downloads are exempt. Once a response with a known length starts, such as a rendered map or coverage, the transfer is no longer timed. |
| `Limits__Connections__ConnectionAcquisitionTimeoutSeconds` | `5` | Maximum wait for a query admission slot before Honua returns HTTP 503. Npgsql connection checkout follows admission. |
| `Limits__Connections__StatementTimeout` / `LockTimeout` | `00:00:30` | PostgreSQL statement and lock timeouts. |
| `Limits__Connections__IdleInTransactionTimeout` | `00:01:00` | PostgreSQL idle-in-transaction timeout. |
| `Limits__Connections__AdaptiveConcurrencyEnabled` | `false` | Adaptive query admission under the concurrency ceiling. |
| `Limits__Connections__AnonymousPressureAdmissionEnabled` | `true` | Refuse anonymous expensive reads with a retryable 503 while the query gate is under pressure. Set `false` to queue them instead, for example behind an edge that already admits traffic. |
| `Limits__Connections__AdaptiveConcurrencyMinQueries` | `1` | Adaptive lower bound. |
| `Limits__Connections__AdaptiveConcurrencyInitialQueries` | `0` (= max) | Adaptive starting limit. |
| `Limits__Connections__AdaptiveConcurrencyMaxQueries` | `0` (= `MaxConcurrentQueries`) | Adaptive upper bound. |
| `Limits__Connections__AdaptiveConcurrencyTargetDurationMs` | `100` | Target time holding an admission slot, including connection checkout and excluding time queued for the slot. |
| `Limits__Connections__AdaptiveConcurrencyUpdateIntervalMs` | `1000` | Min interval between adaptive adjustments. |
| `Limits__Connections__Multiplexing` | `false` | Npgsql multiplexing (`false`, `true`, or `auto`). Incompatible with AWS RDS Proxy and transaction-mode poolers — see [PostGIS connection poolers and proxies](data-sources/postgis.md#connection-poolers-and-proxies-rds-proxy-pgbouncer). |
| `Database__SessionSettings__Mode` | `connection` | `connection` sets the PostgreSQL session timeouts and default `search_path` on every connection; `role-defaults` issues no session `SET` (lets RDS Proxy multiplex) and relies on `ALTER ROLE` defaults, verified with a startup warning — see [PostGIS role defaults](data-sources/postgis.md#role-defaults-instead-of-per-connection-set). |

The three PostgreSQL session timeouts are written as `hh:mm:ss` and must be between `00:00:01` and `01:00:00`; any other value, including `0`, a bare number (read as days) or `30s`, refuses startup.

Session settings (`StatementTimeout`, `LockTimeout`, `IdleInTransactionTimeout`, default `search_path`) are applied with `SET` statements after each physical connection opens, so Honua works behind AWS RDS Proxy and PgBouncer (session mode); see the [PostGIS pooler notes](data-sources/postgis.md#connection-poolers-and-proxies-rds-proxy-pgbouncer).

Each replica shares the following limits across rendering and raster decoding operations, including WMS GetMap.

| Variable | Default | Purpose |
| --- | --- | --- |
| `Limits__HeavyWork__Enabled` | `true` | Apply memory and concurrency checks. |
| `Limits__HeavyWork__MaxConcurrentOperations` | `0` | Active operation limit, 1–256. Zero selects the smaller of two slots per CPU and one per 512 MiB of available memory, bounded to 2–16 slots. |
| `Limits__HeavyWork__MaxQueuedOperations` | `0` | Maximum waiting requests across all operations, 1–256. Zero allows four waiters per active slot. Callers share the queue the same way as the slots. Tiles and map exports with a zero heavy-work timeout also count while waiting for a renderer. |
| `Limits__HeavyWork__AcquireTimeoutMs` | `2000` for requests, `0` for background work | Maximum wait for an active slot, 0–30,000 ms. An explicit value applies to all operations. Set `0` to reject immediately at capacity. |
| `Limits__HeavyWork__MemoryHighWaterMarkRatio` | `0.85` | Reject at or above this fraction of the memory limit, both before queueing and on leaving the queue. |
| `Limits__HeavyWork__RetryAfterSeconds` | `2` | Suggested retry delay when the queue is full or the wait expires. |
| `Limits__HeavyWork__MemoryPressureRetryAfterSeconds` | `5` | Suggested retry delay under memory pressure. |

Callers share these slots, the 256 MiB of image memory behind them, print capacity, and the temporary-file limits below. Anonymous requests together use at most half of each and never the last slot. Within that, a caller can hold only as much as it leaves free for others: a signed-in account, or a client address for anonymous requests (a /64 for IPv6). Set `ForwardedHeaders` correctly behind a proxy, or every anonymous request counts as one caller.

On a 1 GiB container (the smallest supported deployment size), auto-sizing sets two active heavy-work slots (`512 MiB` per slot, minimum `2`) and eight queue positions (`4` waiters per slot). Because a caller may hold only half of a pool while leaving room for others, any single caller — anonymous or signed-in — gets at most **one active slot** and **four queue positions**. Anonymous callers share that single active slot and four waiters collectively, and never take the last slot; the second slot stays reserved for signed-in callers and server work. Excess requests wait up to `2000 ms` by default and are then shed with HTTP `503` and `Retry-After: 2` (logged as `active=1/2`). Two distinct signed-in callers together can use both active slots (`2/2`) and all eight queue positions. Adjust `Limits__HeavyWork__MaxConcurrentOperations` or `Limits__HeavyWork__AcquireTimeoutMs` only after sizing memory headroom for the workload.

When the timeout is unset, a request waits up to two seconds for its turn, which absorbs bursts from map viewers. A full queue or memory pressure triggers an immediate retry response.

With eight active slots, 32 more requests can wait by default. Setting `Limits__HeavyWork__MaxQueuedOperations=64` lets up to 64 requests wait without increasing active work or extending the timeout. A larger queue holds more request state in memory and can increase latency. The separate render limit still applies after admission.

With a zero heavy-work timeout, a tile or map export request fails immediately if heavy work is at capacity. If only the renderer is busy, the request can use one queue position while waiting for the renderer, without holding an active heavy-work slot. When a renderer becomes available, Honua checks memory and heavy-work capacity again without waiting. With a positive heavy-work timeout, the request acquires a heavy-work slot before it waits for a renderer.

Setting `Limits__HeavyWork__AcquireTimeoutMs=1000` allows requests across all operations to share the queue and wait up to one second for admission. For WMS, check the returned image and content type. A service exception can arrive with HTTP 200 and a `Retry-After` header.

Geoprocessing job admission and executor guardrails:

| Variable | Default | Purpose |
| --- | --- | --- |
| `ExecutionAdmission__Enabled` | `true` | Master switch for geoprocessing admission control (0 disables a dimension). |
| `ExecutionAdmission__MaxConcurrentJobsPerPartition` | `10` | Max active jobs per partition and kind. |
| `ExecutionAdmission__MaxConcurrentJobsGlobal` | `50` | Max active jobs across all partitions. |
| `ExecutionAdmission__MaxSubmissionsPerWindow` | `20` | Max submissions per principal per rate window. |
| `ExecutionAdmission__RateWindowSeconds` | `60` | Sliding rate-window length. |
| `ExecutionAdmission__MaxCostWeightPerPartition` | `20.0` | Max aggregate cost weight active in a partition. |
| `ExecutionAdmission__DefaultRetryAfterSeconds` | `10` | `Retry-After` hint for throttled submissions. |
| `Geoprocessing__Executors__MaxArtifactBytes` | `52428800` (50 MiB) | Max single artifact payload a built-in executor publishes. |
| `Geoprocessing__Executors__OutputRootDirectory` | OS temp dir | Root for file-sink outputs; traversal outside is rejected. |
| `Geoprocessing__Executors__ResultRetention` | `7.00:00:00` | How long a finished job's results stay available, measured from completion. Also the TTL of the durable result package. After it elapses, results requests return not-found while the job status record may still be readable. |
| `Geoprocessing__OutputStaging__Enabled` | `false` | Stage outputs above 1 MiB as referenced objects. Without staging, managed feature outputs stay inline up to `MaxInlineArtifactBytes` and larger ones fail. |
| `Geoprocessing__OutputStaging__Provider` | `local` | `local` (shared persistent volume, see [output persistence](../../guides/gp-output-store-attestation.md)) or `object-storage` (the `FileStorage` bucket; required when instances do not share a disk). |
| `Geoprocessing__OutputStaging__KeyPrefix` | `gp/outputs` | Key prefix of staged outputs. With `object-storage` it must start with the file storage key prefix when one is set. |
| `Geoprocessing__OutputStaging__StoreReference` | `gp-outputs` | Opaque store identity recorded on output descriptors; identical on every instance. |
| `Geoprocessing__OutputStaging__OrphanRetention` | `7.00:00:00` | How long an output whose job record is gone is kept before the sweep deletes it. |
| `Geoprocessing__ImageryInference__Provider` | *(unset — lane dormant)* | Cloud inference backend for `imagery.classify`. Supported: `http` (generic REST speaking Honua's own JSON inference contract — not the OpenAI chat-completions format; implement it directly or put a thin gateway in front of your model server). `sagemaker`/`vertex`/`azureml` are recognized but fail clearly until SDK adapters land. |
| `Geoprocessing__ImageryInference__Endpoint` | *(unset)* | Absolute http(s) invocation URL of the inference endpoint. Never echoed to callers. |
| `Geoprocessing__ImageryInference__ApiKey` | *(unset)* | Backend API key: a secret reference (resolved through the secret store), a literal, or unset to fall back to `HONUA_IMAGERY_INFERENCE_API_KEY`. Never logged. |
| `Geoprocessing__ImageryInference__ApiKeyHeader` | *(unset — `Authorization: Bearer`)* | Optional custom header name to carry the API key (for example `x-api-key`). |
| `Geoprocessing__ImageryInference__DefaultModel` | *(unset)* | Fallback model reference when a job omits the `model` input. |
| `Geoprocessing__ImageryInference__TimeoutSeconds` | `300` | Per-request delegation timeout (clamped to 1–3600). |

## Vector tile output budget

`Limits__Tiles__MaxTileSize` defaults to `512000` bytes and accepts positive byte counts.
It limits encoded MVT bytes before HTTP content compression; it does not set tile
pixel dimensions. Managed and source-backed PostGIS reads check the byte length
before allocating the response array. A tile that would exceed the budget is
re-encoded first without optional attributes (the stable `objectid` remains), then
with progressively stronger topology-preserving simplification. These seven bounded
attempts never add a feature cap, snap away small geometries, or filter by pixel size.
If simplification collapses or moves a feature outside the tile, its original tile
geometry is retained; a geometry excluded on the first pass stays excluded. The configured `MaxFeaturesPerTile` policy still applies;
byte-budget retries do not reduce that policy. A configured cap selects features in
ascending identity order on every pass (H3 tiles use cell order). Normal MVT clipping and quantization
still determine which input geometries are renderable. H3 tiles preserve their complete
configured cell selection and refuse an oversized tile after one encoding attempt.
The response is never larger than the budget. A tile that already fits retains its
geometry and attributes. On a retry, only `objectid` is guaranteed as an attribute;
clients should use it to fetch detail, and styles requiring other properties need
a higher zoom or a tile that fits without retries.
When a GeoServices tile holds several layers that together pass the budget, the larger
layers are rendered again within a share of it, in the same steps, so that every layer
stays in the tile. OGC API Tiles and GeoServices MVT routes return HTTP 413 when a layer
cannot fit after the final retry; the OGC API Tiles body is `application/problem+json`
(`status: 413`, `title: Payload Too Large`). A tile that was empty on the first pass still returns
204. Request a higher zoom level for a tile that cannot fit. An operator-defined
gridset uses its own resolution for simplification; the Web Mercator zoom table is
only a floor for the built-in pyramid.
Tile output-cache keys include the byte budget, so entries created before enforcement
or under a larger cap cannot bypass the limit.

Previously this option had no effect and its model default was 512 with pixel
units. Explicitly configured values now mean bytes; review any existing value
that was chosen as a pixel dimension. Dense layers may require a higher zoom level when their complete tile cannot fit.
The database may encode more than one candidate before returning a fitting tile or refusal.

## Studio AI proxy request budget (superseded)

The built-in Studio AI proxy was superseded in [ADR-0081](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md); Honua Server no longer hosts an in-server LLM chat proxy.

`StudioAiProxy__MaxPromptCharacters` defaults to `128000` and accepts values
from `1` to `500000`. It caps the UTF-16 characters in one
`POST /api/v1/studio/ai/chat` request before any provider is called. The count
includes message content, the system prompt, and assistant tool-call IDs, names
and arguments. It also includes every tool definition's name, description,
input schema, annotations and output schema. A model-driven session re-sends
its tool definitions on every round, so they count against the limit each time.
An oversized request gets HTTP 400 with an `application/problem+json` body
whose `detail` names the limit: `Request content exceeds the configured limit
of 128000 characters.`

The default is sized for the shipped setup-view Studio map lifecycle: create,
update, validate, get, save, reopen, then propose. The eight Studio tool
definitions add about 16,300 characters to every round, and the transcript
grows with each tool result. The propose round counts about 32,600 characters
(about 37,000 request bytes on the 2026.1 candidate), so the previous default of
`32000` refused it. `128000` leaves more than three times
that for longer sessions and repair rounds. At roughly four characters per token it is about
32,000 input tokens, within the context window of the supported adapter kinds'
tool-capable models. Lower it to bound provider cost. A model-driven lifecycle
then stops at the first round over the limit, so replay your longest session
first.

`StudioAiProxy__MaxRequestBytes` (`1048576`) separately caps the HTTP body
size, and oversized bodies get HTTP 413.

### GeoParquet query memory budgets

GeoServices `f=parquet` and OData `$format=parquet` share the configured
`Limits:GeoParquet` budgets. A response that cannot fit is rejected with the shared
protocol-specific 413 error contract. Reduce the requested page or selected fields,
or omit geometry. The existing query authorization, ordering and paging are applied
before encoding; an HTTP GeoParquet response keeps that order. Stored Export
GeoParquet orders rows by the Hilbert index of each geometry's bbox centre, compresses with
Zstandard, and sizes row groups separately from the response batch.

### Public Export storage (`FileStorage:PublicData`)

Public CDN delivery for eligible Exports is configured under `FileStorage:PublicData`
(disabled by default):

- `FileStorage__PublicData__Enabled` (`false`): enables copying eligible Export Versions to the public bucket.
- `FileStorage__PublicData__BucketName`: distinct public bucket name used for `/data/*` assets and `data/catalog.json`.
- `FileStorage__PublicData__Region`: object-storage region of the public bucket.
- `FileStorage__PublicData__BaseUrl`: HTTPS origin (scheme and host only, no path, query, or fragment) used to build public `collection.json` and root catalog URLs.

Each query-response Arrow batch is admitted by both row count and an estimated byte total,
then written as its own Parquet row group and disposed. The estimate counts six bytes per
input WKB byte or string character, two per binary-attribute byte, and fixed row,
attribute and output-column bookkeeping. The input budget is checked before native
encoding or geometry decoding. A second pass accounts for the discovered schema's
column buffers. Geometry-type discovery retains only the type names across batches;
it decodes geometries again during bounded encoding so metadata includes the last
batch's dimensionality without retaining every encoded geometry.

These are admission and encoding bounds, **not streaming query execution or a process
RSS ceiling**. The provider has already materialized the query result. The returned
`byte[]` coexists with the bounded output buffer during `ToArray()`, so these two
buffers can consume up to twice `MaxResponseBytes`; buffer growth can temporarily
retain an old allocation awaiting collection. Managed geometry objects, Arrow/native
codec allocations, runtime overhead and concurrent requests add to that memory.
The estimates intentionally reject wide or geometry-heavy pages independently of
row count, but do not claim an exact bound on those allocations. Size container
memory and request concurrency using measurements of the deployed workload.

The formatter regression `FormatAsGeoParquet_WideGeometryPage_RecordsMemoryAndBoundsRowGroups`
records a 10,000-row, 512-character/32-vertex workload's managed allocation totals,
process peak working set and payload bytes in the existing .NET test output. Process
peak includes the test host and any preceding tests, so it is an observation rather
than an isolated per-request RSS claim. The existing mandatory GeoParquet consumer
lane independently reads full 10,000-row responses with PyArrow and GeoPandas and
checks footer row-group bounds, IDs, values, nulls, CRS and bbox covering. Required
consumer executions retain the existing no-skip receipt policy. Import byte guards
and accepted multi-row-group imports are unchanged.

## AI disclosure approvals

Enabled remote AI transfers require exact operator approval rules. See [AI model disclosure approvals](ai-disclosure-policy.md) for configuration, secure defaults, migration and classification limits.

## AI invocation admission

Model calls require `AiExecutionAdmission__DeploymentId` (empty by default).
PostgreSQL is the sole admission authority. Remove the retired
`AiExecutionAdmission__Backend` selector; legacy `auto` and `postgres` values remain
accepted, while any other value prevents startup. Preserve the deployment
identity and ledger; switching from the retired cache backend requires an
explicit migration plan for outstanding invocations and charged history.
See [AI invocation admission](ai-execution-admission.md) for policy fields,
typed initialize/update/stop/resume controls and migration. Missing authority denies model calls.

## Related pages

- [Data sources](data-sources/README.md) — provider capability matrix and per-provider configuration.
- [PostGIS configuration](data-sources/postgis.md) — connection strings, extensions, managed-Postgres notes.
- [OpenAPI and the API explorer](../openapi-and-explorer.md) — `/docs` and the runtime spec endpoints.
