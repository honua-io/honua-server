---
type: guide
title: "Authenticate clients"
description: "Set up the three ways callers prove who they are: API keys for automation and the admin API, OIDC for browser and console sign-in, and GeoServices REST-compatible portal tokens for GeoServices REST clients."
resource: "honua://capability/identity.oidc"
resources:
  - "honua://capability/identity.oidc-multi-provider"
---
# Authenticate clients

Set up the three ways callers prove who they are: API keys for automation and the admin API, OIDC for browser and console sign-in, and GeoServices REST-compatible portal tokens for GeoServices REST clients.

**Prerequisites:** A running Honua server and the ability to set its environment variables. For what authenticated callers are then *allowed* to do, see [Control access](access-control.md); for client-certificate (mTLS) authentication, see [TLS and mTLS](tls-and-mtls.md).

## Client response caching

Authenticated HTTP responses use `Cache-Control: no-store`. HTTP 401/403 responses
and equivalent protocol-formatted errors use the same policy, including GeoServices REST
498/499 errors carried as HTTP 200. This prevents compliant HTTP caches from
reusing an earlier response after credentials change. Public anonymous responses
retain their normal endpoint cache policy.

An endpoint may retain `private` and a freshness lifetime alongside `no-store`;
`no-store` takes precedence and prohibits storing the response. `Vary` and ETags
alone cannot protect revocation: a revoked credential still has the same bytes,
and a private cache could otherwise reuse the asset without contacting Honua.

Signed scene-access envelopes also prohibit response storage, including
conditional `304` responses, even though their endpoint-local validation does
not attach a user principal. Public scene requests retain their normal caching.

Portal `generateToken` and OAuth endpoints also return `Cache-Control: no-store`
and `Pragma: no-cache`, including token exchange errors. Their credentials can be
validated inside the endpoint without attaching an authenticated user to the
request, so these routes explicitly prohibit response storage.

An upgrade cannot invalidate responses that a client already cached or data it
downloaded for offline use. Clear a pre-upgrade HTTP cache before verifying the
new behavior, then test login, revocation and anonymous access without clearing
the cache between credential changes.

## Native session identity

Send the current credential to `GET /api/v1/auth/session` to resolve the
authenticated actor. Field clients can send their existing portal token as
`Authorization: Bearer <token>`. The response sets `Cache-Control: no-store` and
returns `actorId`, the same durable identifier used by Work Tasks for
assignment. Anonymous requests return 401. Authenticated credentials without
a durable actor return 403.

Verified individual OIDC sessions can also receive `personalActorId`. This
identifier binds personal delivery to the verified issuer, subject, and
effective tenant. Shared credentials and sessions without verified individual
provenance omit it, including portal tokens issued before that provenance was
recorded. Treat both identifiers as opaque, and use the current credential's
`personalActorId` for personal delivery.

## Steps

### 1. Set the admin API key

```bash
HONUA_ADMIN_PASSWORD=$ADMIN_PASSWORD
```

This is the root credential for `/api/v1/admin/*` (and the JSON metrics/monitoring endpoints). Clients send it in the `X-API-Key` header, or as `Authorization: ApiKey <key>` when they can set only the `Authorization` header (a Prometheus Operator ServiceMonitor, for example); failures return `WWW-Authenticate: ApiKey`. Resolve it from a secret manager and rotate it regularly.

Outside Development and Test the server refuses to start without it, unless `Oidc__Enabled=true` and an OIDC provider is fully configured; administrators then sign in through the identity provider. If you keep the password as a break-glass credential next to OIDC, set `Authentication__AdminPassword__LoopbackOnly=true`. The password is then accepted only on a direct loopback connection, from a shell on the host or in the container, on every path that takes it, including `generateToken`. A request that carries a forwarding header (`X-Forwarded-For`, `Forwarded`, `X-Real-IP` and similar) is refused even when its address reads as loopback, so a proxy on the same host must set `X-Forwarded-For`. The setting cannot be used on AWS Lambda. A refusal answers like a wrong password, counts as a failed attempt and is logged at Warning with event id `4123`. Managed API keys are not affected. Tokens and sessions minted from the password on the host stay valid from anywhere until they expire, so sign out or let them expire after break-glass use.

### 2. Create scoped API keys for automation

Don't share the admin password with CI jobs — mint named keys instead:

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `POST /api/v1/admin/api-keys` with this body:

```json
{
  "name": "ci-publisher",
  "permissions": ["admin:write"],
  "expiresAt": null
}
```

The response's `data.key` is shown once — store it immediately. Manage the lifecycle with `POST /api/v1/admin/api-keys/{id}/rotate` (returns a new secret), `POST .../{id}/revoke`, `PATCH .../{id}/restrictions` (replaces referrer and IP lists without changing the secret), and `GET .../{id}/effective-permissions`.

Creating, rotating, revoking and replacing restrictions on keys, changing user roles, deprovisioning users and
registering or deleting OAuth clients require full-administrator credential authority:
a key granted `admin`, `*` or `admin:*`, the bootstrap credential, an administrator
session, or an approved operation. An `admin:write` key such as `ci-publisher` above
gets `403` on those routes. Keep credential management out of CI keys; the route list
is in [Credential and identity management](../../reference/admin-api/users-roles-licensing.md#credential-and-identity-management).

#### Restrict keys used from browsers or in URLs

A key that ships in a web page, a desktop project file, or the `token` query
parameter will eventually be seen by someone else: URLs land in browser history,
proxy and CDN logs, and `Referer` headers. Give such keys the narrowest grants
that work and add request restrictions when you create them:

```json
{
  "name": "public-map-viewer",
  "permissions": ["read:basemaps"],
  "allowedReferrers": ["https://maps.example.com", "https://*.example.org"],
  "allowedIpRanges": ["203.0.113.0/24", "2001:db8::/32"]
}
```

- `allowedReferrers` lists origins (`scheme://host[:port]`, no path). A request is
  accepted only when its `Origin` header — or, if there is none, its `Referer`
  reduced to an origin — matches an entry. `https://*.example.org` matches any
  subdomain of `example.org` but not `example.org` itself; list both if you need
  both. Scheme and port must match. With a referrer list set, a request carrying
  neither header is refused.
- `allowedIpRanges` lists CIDR ranges or single addresses (IPv4 and IPv6). The
  client address is the one Honua resolves after trusted-proxy handling, so behind a
  load balancer set `ForwardedHeaders__Enabled=true` and list the proxy in
  `ForwardedHeaders__KnownProxies__0`; otherwise every request appears to come from
  the proxy. A CIDR with bits
  set past its prefix, such as `203.0.113.7/24`, is rejected.
- Both lists are optional; a key with neither is unrestricted, as every key created
  before this feature is. When both are set, a request must satisfy both. Entries are
  normalized (lowercase, default ports dropped) and returned on the key's metadata.
- Replace the lists later with `PATCH /api/v1/admin/api-keys/{id}/restrictions`.
  The body is the whole new set: an empty or omitted list clears that restriction.
  The secret does not change. The server log names the key id and whether the
  referrer list and the IP list are set, not the patterns or the key.
- Restrictions apply on every transport the key is accepted on: `X-API-Key`,
  `Authorization: ApiKey`, `Authorization`/`X-Esri-Authorization: Bearer`, the form `token` field and the
  `token` query parameter. The bootstrap `HONUA_ADMIN_PASSWORD` key is never
  restricted.
- A restricted key cannot be exchanged for a portal token (`generateToken` or the
  OAuth2 `client_credentials` fallback), because the token would not carry the key's
  restrictions.
- Refusals answer like an invalid key, on every route: an anonymously readable route
  refuses the request too instead of serving it anonymously. A key sent
  in `X-API-Key` or `Authorization: ApiKey` answers `401` (on GeoServices routes, error
  `499` token required in an HTTP 200 body). A key sent as a token (the `token` field or
  parameter, or a `Bearer` header) gets GeoServices error `498` invalid token on GeoServices routes. Refusals are logged at Warning with event id `4118`, naming the key
  id and the failed restriction but never the key.

Referrer restrictions stop other websites from using a key inside a browser; they do
not stop a non-browser client, which can send any `Origin` or `Referer`. Treat them
as abuse prevention, pair them with IP restrictions where the callers' networks are
known, and keep keys used this way read-only. Use the `PATCH` operation above to
update restrictions while keeping the same key.

Credential expiry denies authentication while preserving the managed key's
metadata, so administrators can still inspect its expired or revoked status.
Managed keys are stored in the system PostgreSQL database; their metadata is not
automatically deleted on expiry. Internal approval replay credentials remain
short-lived and are removed by the expired-row cleanup after credential expiry.

A key needs at least one permission, and every permission must be one listed in the
[grant grammar](../../reference/admin-api/users-roles-licensing.md#grant-grammar).
A request with an empty list, an unknown grant such as `admin:wirte`, or a
`read:`, `write:` or `execute:` grant naming a service that does not exist answers
`400` and names the grant. Grant only the operations the job needs, and prefer a
narrower service or layer grant when available.

Data access for a key without a full-admin grant comes only from `read:` grants:
`read:{service}/{layer}` reads one layer, `read:{service}` or `read:{service}/*`
reads every layer of a service, and `read:*` reads every service. `admin:read` and
`admin:approve` on their own grant no service or layer reads. Wildcards are
accepted only for `read:`; `write:` grants must name their service. Access
policies, field masks and row-level filters apply to wildcard reads exactly as to
a named `read:` grant. The full grammar is in
[Users, roles and licensing](../../reference/admin-api/users-roles-licensing.md#grant-grammar).

For a focused proposal-reading automation client, mint a named key with:

```json
{
  "name": "proposal-reader",
  "permissions": ["admin:read", "admin:approve"],
  "expiresAt": null
}
```

`admin:approve` remains read-level on the general admin surface. Approving or
rejecting a proposal requires a verified interactive human session in Console;
an API key gets 403 on both routes and the refusal is audited as
`human_session_required`. This grant does not permit other mutations. In particular, some read-like workflows use POST and are unavailable
to this key: `connections/test`, `external-services/discover`, and
`import/geoservices/start`. It also grants no service or layer data reads; add
`read:{service}` or `read:*` grants if the client must read data. This scope
ceiling is enforced in both
authentication modes: enabling OIDC (`Oidc:Enabled=true`) rebuilds the admin
policies for composite sign-in but preserves scoped API-key permission
enforcement. Console users who sign in with an operator bearer
token are authorized by operator RBAC instead of this API-key recipe.

Approval and execution remain separate authorities. Console uses its private
verified human session for both decisions, and a review capability for approval. After approval, Honua
mints a short-lived, single-use credential bound to the exact approved Admin API
method, path, and sealed tenant, uses it for the replay, and revokes it immediately.
The tenant binding is restored from the persisted credential during authentication
and survives OIDC claim sanitization, including repeated transformation. An
issuer-supplied copy of the internal tenant claim is removed; a caller-supplied
tenant header cannot change the binding. Credentials without an explicit
tenant binding are rejected. An explicit empty binding preserves an invocation
accepted without a configured default tenant. The
approver's session, capability and identity headers are never forwarded as execution authority;
`admin:operation:*` grants are server-reserved and cannot be requested through
the API-key creation endpoint. Internal replay credentials are excluded from
public key listings and permission inspection, and cannot be rotated into a
new plaintext credential.

Proposal lists, proposal reads and decisions, and operation-handle reads are
restricted to the tenant recorded when the operation was accepted. A record
owned by another tenant is omitted from lists and returns `404` on direct
access. MCP proposal resources use the same ownership boundary.
In single-tenant mode, the configured default tenant retains access to legacy
records without a tenant owner. Multi-tenant callers and credentials bound to
a tenant for replay or background execution cannot use this compatibility path.
Proposal evidence must still match the resolved tenant. A platform operator can
inspect legacy records and re-propose pending work in its intended tenant.
Idempotency keys are scoped to the accepted tenant.

### Browser administrator sessions

Serve the static Console and the API over the same HTTPS origin. Browser sign-in
uses the configured administrator password without saving an API key or password
in browser storage:

The browser obtains a CSRF token before signing in and retains it in memory.
Successful sign-in sets an opaque HttpOnly, Secure, SameSite=Strict cookie lasting
30 minutes. Outside the Development and Test environments the session cookies are
always marked Secure, including behind a TLS-terminating proxy whose forwarded
headers are not trusted, so SAML sign-in there also needs HTTPS at the browser. A fresh CSRF token is required after sign-in because tokens are bound
to the current identity. Cookie-authenticated writes, bearer issuance, and logout
require that token in the `X-Honua-CSRF` header. Logout removes the server-side
session as well as the browser cookie.

An explicit API key or bearer is validated independently when a browser session
cookie is also present. Successful explicit authentication does not require the
session's CSRF token for API operations, including gRPC-Web calls. Session sign-in,
bearer issuance, logout, and provider authorization still enforce browser CSRF
protection when they use the session. Invalid explicit credentials do not fall
back to the browser session.

Password sign-in requires HTTPS and accepts the configured administrator password,
not managed API keys. It works without enabling OIDC. Existing OIDC sign-in uses
server-held state and an authorization code with PKCE; provider credentials and
provider tokens stay on the server. Fetch a fresh CSRF token after OIDC sign-in too.

For a separately hosted Console, configure exact `Cors:AllowedOrigins` entries
and enable `Authentication:OperatorBearer` with a signing key. The Console submits
the administrator password to `/api/v1/admin/auth/password-token` over HTTPS with
credentials omitted. The request must have an explicitly allowed Origin. The
response contains an operator bearer and its expiry without setting cookies.
Keep the bearer in memory and send it in the Authorization header; its lifetime
is bounded by the configured operator bearer maximum and 30 minutes. Sign in again
after expiry. Rotating the administrator password ends every browser session opened with
the old password, and every bearer minted from that session or password, on its next
request, the same way it ends portal tokens minted from it. While the administrator
password's secret store cannot be read, those sessions and bearers are refused too; the
sessions resume once it can be read. Credentialed CORS never expands wildcard origins. Cookies remain
same-origin; CORS does not authorize cross-origin cookie writes.

The operator bearer carries the administrator session's claims and reaches the
same data routes as the session cookie, including MCP (send `Mcp-Session-Id`
back on follow-up calls). Without a tenant claim it resolves the configured
`MultiTenancy:DefaultTenantId`, as the cookie does; with no default tenant it is
limited to tenant-independent administration routes. A Console signed in with
the session cookie can exchange it for a bearer with `POST /api/v1/admin/auth/bearer`
(same origin, with the CSRF header). That bearer is bound to the session: it
expires with it and stops working once the session signs out. A bearer from
`password-token` has no session, so signing out does not end it; it stays valid
until it expires or the administrator password is rotated. The tenant is
resolved on each request, so changing `MultiTenancy:DefaultTenantId` also moves
bearers that are still valid. Keep
`Authentication:OperatorBearer:MaxLifetimeMinutes` short and rotate the signing
key to revoke every outstanding bearer.

`GET /api/v1/studio/session` returns the caller's Studio principal id, the
configured `Studio:Session:EnvironmentId` (default `default`) and the API path
base (`Studio:Session:SourcePathBase`, else the request path base). Studio
records that principal id as the owner of new drafts. The session cookie and the
operator bearer are different credentials and resolve to different principal
ids, because the bearer is qualified by the operator bearer issuer. A re-issued
bearer keeps the same id. Use one hosting mode per deployment so an
administrator's drafts keep one owner.

Separate-origin OIDC requires a public SPA client registered with the provider.
Use authorization code with PKCE and an API-audience access token accepted by the
server's configured JWT validation. Configure the provider's SPA redirect and
origin allowlists; never give the browser a client secret. The backend-assisted
OIDC endpoints continue to use same-origin session cookies.

#### Failed sign-in and API-key attempts

The server counts failed sign-in and API-key attempts per client address and
briefly refuses a source after repeated failures. An attempt counts when the
presented value matches no managed key and is then compared with the configured
administrator password and does not match it. This applies to browser session
and password-token sign-in, `X-API-Key`, Basic compatibility, and bearer and
`token` credentials. It still applies while the key store is unavailable. Nothing
counts when no administrator password is configured or it cannot be resolved.
Unknown or expired portal tokens and OIDC access tokens are not compared and do
not count. For `generateToken`, a value that matches no managed key counts when
it is sent under any username other than `admin`, or when it does not match the
administrator password. Managed-key lookups do not reserve password-check slots. A success does not clear earlier failures; they expire with the window.
OAuth client-credential secrets are not counted.

While a source is refused, no credential from it is checked. Password sign-in
returns `429` with `Retry-After`, and an `X-API-Key` request that the API-key
challenge answers gets the same. Other challenges keep their usual response, a
route that allows anonymous access serves the request anonymously, and
`generateToken` reports its usual failure.

The client address is the connection address after trusted forwarded-header
processing. Behind a proxy, enable `ForwardedHeaders` or every client shares the
proxy's address; the server warns at startup while `ForwardedHeaders` is off.
List addresses that front many clients in `ExemptNetworks`. A request without a
client address is not counted.

With a system database, every server instance counts into one window per source
in PostgreSQL, so a source is refused after `Threshold` failures in total across
all instances, and a refusal survives a restart. A failed attempt queues one row
update. PostgreSQL starts and expires shared windows using its own clock.
The worker skips failures that have spent a full counting window in the queue.
Successful and uncounted requests write nothing. Each instance reads active
refusals on its `SharedPollInterval` tick. Set `BlockDuration` longer than the
poll interval so healthy instances have time to see each refusal.
Instances fall back to local counting if the database is unavailable, the shared
write queue is full, or every shared slot is in use. The
`honua_authentication_shared_failures_dropped_total` metric counts failures
that could not enter the queue. A server without a system database counts
per instance.

| Setting (`Authentication:FailedAttempts`) | Default | Meaning |
|---|---:|---|
| `Enabled` | `true` | Count failures and refuse sources. |
| `Threshold` | `10` | Failures within `Window` that refuse a source. |
| `Window` | `00:15:00` | Counting window, started by the first failure. |
| `BlockDuration` | `00:15:00` | How long a source stays refused. |
| `MaxTrackedSources` | `10000` | Maximum tracked addresses. PostgreSQL can reuse expired slots. If the limit is lowered, existing active refusals remain in force until they expire. |
| `SharedPollInterval` | `00:00:05` | How often an instance reads refusals made by other instances, from 1 ms to one minute. |
| `ExemptNetworks` | none | Ranges that are never counted or refused, written as a network address and prefix length: `10.0.0.0/8`, or `/32` and `/128` for one address. |

The `honua_authentication_failed_attempts_total` counter aggregates completed
failed credential checks across tracked sources on each instance. It has no
source-address or credential labels. Use its rate to detect failures spread across
many sources; admission remains per source so one caller cannot exhaust a global
authentication budget.

`Window` and `BlockDuration` are at most one day. In Development and Test, an
administrator password of exactly 64 lowercase hex characters is treated as a
portal token on bearer and `token` transports and is not accepted there; use
`X-API-Key` or a password of another shape.

### 3. Enable OIDC for browser and admin sign-in

```bash
Oidc__Enabled=true
Oidc__Generic__Enabled=true
Oidc__Generic__Authority=https://idp.example.com/realms/honua
Oidc__Generic__ClientId=honua-admin
Oidc__Generic__ClientSecret=$OIDC_CLIENT_SECRET
```

Single-tenant deployments use `MultiTenancy:Enabled=false` by default. Valid
bearer tokens do not need a tenant claim: requests use `MultiTenancy:DefaultTenantId`
(default `public`). Identity-provider tenant claims such as Entra's `tid` and
`X-Honua-Tenant` headers do not select another tenant in this mode. Keep the
configured default aligned with the deployment's data. Portal authorization uses
this resolved tenant rather than the provider's directory claim. Existing Studio
issuer/subject owner keys created with tenancy explicitly disabled retain their
empty tenant suffix when requests resolve to the deployment default; the issuer
and subject must still match exactly. Existing jobs without a tenant remain
accessible to their original owner (including the original issuer), and existing
Portal groups and group shares remain available in disabled-tenancy mode.
Unsharing revokes matching grants under both the default and legacy tenant keys.
This upgrade compatibility does not apply when tenancy is enabled.
Frozen execution credentials retain their
recorded tenant binding. Explicitly enabling
`MultiTenancy:Enabled` opts into claim/header resolution; bearer calls to
tenant-bound routes then require a valid tenant claim or an authorized override.

With multi-tenancy enabled, global credential, identity-provider, certificate,
license, tenant-lifecycle and metadata-release administration also requires
platform authority. Tenant-bound administrators need a role listed in
`MultiTenancy:MultiTenantAdminRoles` (defaults: `multi_tenant_admin` and
`platform_admin`). The same authority rule applies to deployment and coordinated
release operations. An administrator credential without a tenant binding retains
platform access; single-tenant deployments retain their existing administration
behavior. A tenant header does not grant platform authority. A refusal returns
`403` with code `platform_admin_required`.

To grant admin access through Cognito groups, configure the additional role claim
and the group names that confer admin access (role claim selection requires Pro):

```bash
Oidc__ClaimsMapping__AdditionalRoleClaimTypes__0=cognito:groups
Oidc__AdminRoles__0=deployment-admins
Oidc__AdminRoles__1=deployment-admins
```

These mappings apply to bearer tokens and browser sign-in. `AdminRoles` belongs
directly under `Oidc`, rather than under `ClaimsMapping`.

For a separately hosted Console, or a static Console sharing a public origin with the API,
pin the backend-assisted admin broker's callback:

```bash
Oidc__AdminAuthCallbackUri=https://console.example.com/admin/auth/callback
```

Keep `Public__BaseUrl` at the public API origin. The optional callback must be an
absolute HTTPS URI with the exact `/admin/auth/callback` path and no user information,
query or fragment. Register that same URI on the OIDC app client and route it to
the API origin. With CloudFront, route `/admin/auth/callback` to the API origin on
the same distribution as `/console/`; no edge redirect is needed. The broker uses
this deployment setting for both
creation of the authorization URL and authorization-code exchange; request bodies
cannot choose a redirect. Without the setting, the existing `Public:BaseUrl` plus
`/admin/auth/callback` behavior is retained, including an existing public path prefix.
This setting does not alter API links, ASP.NET OIDC middleware callback paths, or
the emitted post-logout URL. The `/admin` post-logout landing does use it: it sends the
browser to the sign-in page on the callback's origin. State, pending-session cookies and
PKCE remain required.

When your identity provider is reachable only on a private network in Production (such as
Keycloak or AD FS on a LAN, or an Entra ID private endpoint inside a VPC), OIDC backchannel
discovery, JWKS, and token requests are refused by default. Opt in explicitly:

```bash
Oidc__AllowPrivateNetworkAuthorities=true
```

This opt-in applies only to the configured OIDC authority origins; off-origin endpoints stay
public-only, HTTPS remains required, and link-local addresses (including cloud instance
metadata endpoints) remain blocked.

The authorization URL request accepts an optional `returnTo` field. The exact
allowed paths are `/console/` (the default), `/console/operate/connections`, and
`/console/operate/settings`.
The server stores this path with the authorization state and PKCE verifier. The
root callback exchanges the code, sets the authenticated session cookie, and
redirects to the stored path. Callback query parameters cannot select the return
path. The pending login cookie uses `SameSite=Lax` for the provider redirect; the
authenticated session cookie uses `SameSite=Strict`. On landing, Console refreshes
its session identity and CSRF token before sending authenticated mutations.

When the identity provider returns an error instead of a code (for example
`error=invalid_scope` or `access_denied`), the callback answers `400` with a
short "Sign-in failed" page. The page names the provider's error code and links
back to `/console/auth/signin`. It never shows the provider's free-text
`error_description`; the server logs it with the provider key and error code as
a warning. An error carrying the attempt's own `state` ends that attempt, so
**Try again** starts a fresh one. An error with any other `state` leaves the
pending attempt alone. A callback that arrives after the 15-minute attempt
expired, or in a different browser, shows the same page without a provider code.

For Amazon Cognito, configure the user-pool issuer as `Authority` and the hosted
login domain separately for logout:

```bash
Oidc__Generic__Authority=https://cognito-idp.us-west-2.amazonaws.com/us-west-2_EXAMPLE
Oidc__Generic__ClientId=your-app-client-id
Oidc__Generic__AcceptClientIdAsAudience=true
Oidc__Generic__LogoutEndpoint=https://your-domain.auth.us-west-2.amazoncognito.com/logout
Oidc__Generic__UseCognitoLogout=true
Public__BaseUrl=https://api.example.com/honua
```

`AcceptClientIdAsAudience` is opt-in. It accepts an access token without `aud`
only when `iss` matches this Generic provider, `token_use` is `access`, and
`client_id` matches its configured client. A present `aud` must still validate;
issuer, signature and expiry checks remain required. Broker ID tokens still
require an audience. See the [Cognito access-token format](https://docs.aws.amazon.com/cognito/latest/developerguide/amazon-cognito-user-pools-using-the-access-token.html).

The broker logout URL uses `client_id` and `logout_uri` in Cognito mode, including
when discovery omits `end_session_endpoint`. Register the public `/admin` URL
(in this example, `https://api.example.com/honua/admin`) as an allowed sign-out
URL on the Cognito app client. After sign-out the provider returns the browser to
that URL, and `GET /admin` redirects it to the Console sign-in page,
`/console/auth/signin`. With `Oidc__AdminAuthCallbackUri` set, the redirect goes to
the sign-in page on that callback's origin. `LogoutEndpoint` must be an absolute HTTPS URL
without user information, query or fragment. Without Cognito mode, logout retains
standard `post_logout_redirect_uri` and optional `id_token_hint` parameters.
See [Cognito logout](https://docs.aws.amazon.com/cognito/latest/developerguide/logout-endpoint.html).

The OIDC middleware's own paths take no part in browser sign-in. A request to
`/signout-oidc` (provider front-channel logout) gets an empty `200`, since there is
no middleware session to end. A request to `/signin-oidc*` without a valid
authorization response gets `400` and a logged warning, for example from a stale
bookmark or a replayed callback.

The browser must navigate the generated logout URL to clear the Cognito session.
Clearing Console's local/operator sessions and upstream cookie jar alone does
not clear an edge proxy session or revoke Cognito tokens.

Explicit `Oidc:AdminRoles` and `Oidc:Generic:Scopes` arrays replace their options
constructor defaults. Configuration providers still merge indexed keys: when overriding
an appsettings array through environment variables, override every existing index
(for the two default admin roles, both `Oidc__AdminRoles__0` and
`Oidc__AdminRoles__1`). If the arrays are omitted, their defaults remain. This controls
configured claim normalization; existing shared authorization policies also accept
legacy admin aliases and approved-operation/API-key roles. Replacing these options
does not establish an approver-only policy for all authentication schemes.

Provider blocks exist for `Generic`, `AzureAd`, `Google`, `Okta`, and `Auth0`; OIDC providers can also be managed at runtime via `/api/v1/admin/oidc/providers`. When OIDC is enabled, `Authorization: Bearer` tokens are evaluated before API keys. Map your IdP's admin group to a role in `Oidc__AdminRoles` (default `admin`, `administrator`) — without it, signed-in users hold no admin rights.

Agents that connect to `/mcp` are offered this sign-in only when you name the provider in
`Oidc__McpAuthorizationProviders__0` (for example `oidc` for the generic provider). Name a
provider from the `Oidc__*` settings once it issues `honua.mcp.*` scopes; until then agents
connect with an API key, and the server says so once in its log at startup. A provider added at
runtime cannot be named, because `/mcp` does not accept its tokens. See
[AI agents and MCP](../connect/ai-agents-mcp.md#oauth-21-bearer-tokens-and-scope-mapping).

Production deployments require issuer, audience, lifetime and signing-key validation
to remain enabled; startup fails otherwise. These safeguards also apply when OIDC
is disabled, so an unsafe configuration cannot be activated later. Prefer provider
metadata and JWKS discovery.

An explicitly configured static JWT issuer may set
`Oidc__TokenValidation__SymmetricSigningKey` to an `env:NAME` or
`aws:secretsmanager:<secret-id>` reference. The server resolves it before binding
bearer validation options and refuses startup if the reference cannot resolve or
returns an empty value. The resolved key must contain at least 32 UTF-8 bytes.
Issuer, audience, signature and lifetime validation remain enabled. This key is
a process-lifetime snapshot; restart the deployment when rotating it. Keep the
key value in the secret store, outside Terraform configuration and release
evidence. Deployments without a static key continue using provider metadata and
JWKS discovery.

#### Bearer replay retention

When `Oidc:TokenValidation:EnableTokenReplayProtection` is enabled, replay registrations expire at the token's expiry plus `ClockSkew`. Reuse and legacy MCP session binding preserve that original expiration. A token admitted on ordinary HTTP stays reusable there; a legacy MCP token continues its bound session; a modern MCP token is reusable on the modern `/mcp` transport with the same validated token. Cross-surface reuse is refused.

`Oidc:TokenValidation:TokenReplayCacheDuration` is the maximum accepted remaining validity, including clock skew. The default is 24 hours; zero selects that same bounded default. A token without an expiry or whose remaining validity plus skew exceeds the maximum is refused with 401. For example, a one-hour access token with five minutes of skew needs a maximum of at least 65 minutes. Deployments retaining an explicit earlier ten-minute setting must adjust it to cover their access-token lifetime plus skew. The maximum supported configuration is 24 hours.

Existing cached registrations keep their original expiration. Renew access tokens after upgrading all replay-tracking nodes to obtain the full retention window for new admissions.

The system PostgreSQL database shares replay registrations across nodes. Without a system database data source, registrations use per-node memory; independent replicas need the same system database for cross-node isolation. If the selected replay store is unavailable or faults, the token is refused with 401 by default (`Oidc:TokenValidation:ReplayProtectionFailClosed=true`). Setting it to `false` admits the token without a replay registration during the outage, trading single-use for availability. A PostgreSQL failure does not switch replay tracking to per-node memory.

The GSR-compatible `generateToken` OIDC bridge, including the OAuth sign-in callback, records the presented provider token in the same store as an ordinary HTTP API admission. Exchanging the same token again, or presenting it as an HTTP bearer, is accepted. A token already admitted on MCP or another surface is refused, an exchanged token cannot then open an MCP session, and a store outage follows the fail-closed setting. A provider token whose validity exceeds `TokenReplayCacheDuration` is still exchanged and is recorded for that maximum.

#### Human operation approval

A pending operation proposal requires one authorized person using a live
interactive browser session (password or OIDC) in Console. The requester may approve their own proposal.
Sign in to the server that owns the proposal, open its current review, and use
**Approve**. Existing operation permissions, tenant restrictions and the original
requester's current authority remain required. API keys, generic or operator
bearers, service credentials and model transports cannot approve, even when they
have an approval grant or name the same user.

Console keeps its upstream server session and the short-lived review capability
in its private server-side session partition. The browser receives the review
and decision controls. A review binds the exact proposal version, plan, actor,
tenant and server; the capability expires within five minutes and no later than
the session or applicable proposal evidence. Changing environment, changing the
plan, logging out or losing authority requires a new review. A lost decision
response requires reading the durable proposal status before deciding again.

Configure the server's canonical `Public:BaseUrl`, password sign-in or an OIDC
provider, and shared protected keys and session storage for replicas. Approval
evidence records `console-interactive-password` or `console-interactive-oidc`
from the stored session's origin. Approval refuses
when live shared-session authority cannot be verified. Copying bearer claims
such as an authentication-method or session claim does not create an interactive
session. Keep capability values, upstream cookies and one-time operation secrets
out of browser storage, model context, logs and transcripts.

For rollout, drain older proposal writers and workers before enabling the new
approval boundary. Deploy Server first, then the matching Console. Earlier
Console versions and bearer-only approval clients refuse safely until upgraded.
The declared `operation-initiation` and `operation-human-approval` schemas are
versioned independently. Pending legacy proposals without the new initiation
binding need fresh proposals; retain the old records as history. Already claimed
legacy executions keep their recorded recovery authority, and resolved history
is not rewritten to claim a new approval channel. Do not roll old writers or
workers back into the active approval deployment.

This flow does not establish MRTR or installed-client interoperability. A client
accepting an elicitation or opening a URL grants no approval by itself.

### 4. Issue GeoServices REST-compatible tokens

GeoServices REST clients, including desktop GIS applications and native client SDKs, authenticate against the portal token endpoint, which is always available. Send the credentials as a POST form body. A password or portal token in the `generateToken` query string (a GET, or a POST without a form body) is refused with a `400` unless `Authentication__PortalToken__AllowQueryStringCredentials=true`; turn that on only for a legacy client that cannot POST a form, because URLs are recorded by proxies and access logs. The OAuth2 `token` endpoint reads its parameters from the form body only.

Applications can call the same endpoint with `username`, `password`, `client: "referer"`, `referer: "https://app.example.com"`, and `expiration: 60`. Desktop GIS clients and other GeoServices REST clients can discover the endpoint when they prompt for credentials.

The local admin credential bridge accepts the bootstrap admin password and managed
API keys that already confer full administration. Service/layer keys, narrow admin
or operations grants, and approved-operation replay credentials cannot be exchanged
through this admin bridge: issuance returns the GeoServices REST `400` "Unable to generate
token" error. Continue using those keys through their supported API-key transport;
configured OIDC identities use the separate identity-provider bridge. A refused
exchange is not a successful scoped Portal-token workflow.

When upgrading the bridge, address previously issued tokens as well. The fix
prevents new privilege elevation but does not change existing cached token records;
they remain valid until revoked or expired. Revoke tokens that may have been issued
from constrained keys and require affected clients to authenticate again. Upgrade
all token-issuance nodes before resuming those exchanges.

The response is `{ "token": "...", "expires": ..., "ssl": true }`. Tokens are opaque, cached server-side, and bound either to the supplied referer (`client=referer`, the default) or to the request's client IP (`client=ip` or `client=requestip`, the GIS client SDK default for IP-bound tokens) — a mismatched binding fails validation. Use them on `/rest/services/...` via `?token=`, `Authorization: Bearer`, `X-Esri-Authorization: Bearer`, or a form-encoded POST `token` field. An API key is accepted on the same transports, on the GeoServices surfaces and on every other surface that honours the `token` query parameter (OGC services included), so a client that sends a key as its `token` works without custom headers. The key keeps its own scope, exactly as in `X-API-Key`, and is recorded as an API-key credential; the Admin API still requires `X-API-Key`. A key with administrative authority is refused in the `token` query parameter (send it in a header), and a key's referrer and IP restrictions apply on this transport too, so restrict any key you hand to clients that can only use `?token=` (see [Restrict keys used from browsers or in URLs](#restrict-keys-used-from-browsers-or-in-urls)). Per RFC 6750 §2.3, every response to a request authenticated by a `token` query parameter carries `Cache-Control: private` (credentialed responses are additionally `no-store`), so shared caches and CDNs do not store responses keyed by a URL that contains the credential. Issuance is HTTPS-only by default; expiry is clamped to `Authentication__PortalToken__MaxExpirationMinutes` (default 14400) **and to the expiry of the credential the token was issued from**, so a key that expires in five minutes never yields a ten-day token. The issued token is also tied to that credential for its whole life: revoking or rotating the API key it came from, or rotating the admin password, stops it on the next request without needing the token value. Every token restore re-reads the credential authority (including cloud-backed admin-password secrets, without using cached secret values), including when a token moves between server instances. An unavailable credential store refuses restoration. The legacy `Authentication__PortalToken__SourceRevalidationSeconds` setting no longer affects validation. Tokens issued before an upgrade to this behaviour carry no credential reference and are refused — affected clients simply call `generateToken` again. An opt-in OAuth2 bridge (`/sharing/rest/oauth2/*`) brokers named-user sign-in to your OIDC provider. It needs `Oidc__Enabled=true`, a valid provider (`Oidc__Generic__Enabled`, `Oidc__Generic__Authority`, `Oidc__Generic__ClientId`, and that provider's client secret), and every client redirect registered in `Authentication__PortalToken__OAuth2__AllowedRedirectUris`. The callback validates the IdP token with the OIDC verifier whenever that bridge is configured. `Authentication__PortalCredentialVerifier__UseOidc` is not required for the bridge; it still selects OIDC for `generateToken` password checks. After the redirect URI has been accepted, a later authorization failure is returned to it as `error` and `state`, not as a JSON body on the callback. When `client_id` names a client registered under `/api/v1/admin/oauth-clients`, the bridge validates against that registration: `redirect_uri` must exactly match one of the client's registered redirect URIs (without requiring the deployment allow-list to repeat it), its grant types (when listed) must include `authorization_code` (a refresh also accepts `refresh_token`), and a deleted or expired client is refused at authorize, code exchange and refresh. Other `client_id` values, such as the app ids desktop and mobile clients send, fall back to the deployment `Authentication__PortalToken__OAuth2__AllowedRedirectUris` allow-list alone.

Named-user OAuth authorization-code tokens for registered native redirects (loopback
HTTP URLs or custom app schemes) work with `Authorization: Bearer` without a
`Referer` header. PKCE and the exact registered redirect still protect code
redemption. Refreshes preserve this bearer mode, including refresh-token rotation.
Browser redirects retain their original referer binding across refreshes. Existing
refresh tokens created before this behavior retain their legacy binding; native
clients should sign in again after upgrading. A `generateToken` token issued with
`client=referer` is refused when a later request carries a different `Referer`, and
accepted when that request omits the header. A browser OAuth token bound to a
redirect origin still requires the matching `Referer`. `client=ip` still requires
the issuing address.

For non-interactive service-to-service clients, first-class OAuth2 clients registered under `/api/v1/admin/oauth-clients` with the `client_credentials` grant can exchange their `client_id` and `client_secret` at `POST /sharing/rest/oauth2/token` immediately. An opt-in legacy fallback (`Authentication__PortalToken__OAuth2__EnableClientCredentials=true`, off by default) also allows exchanging an Admin API key or federated client credentials at `POST /sharing/rest/oauth2/token` with `grant_type=client_credentials`. The returned `access_token` is the same opaque, IP-bound portal token and has no refresh token (the client re-requests with its secret). With the flag off, non-registry `client_credentials` exchanges are rejected with `unsupported_grant_type`.

The API-key exchange follows the same rule as the admin credential bridge above. A portal token holds roles only, so only a key that confers full administration can be represented; its token carries the `admin` role. Every other key is refused with `unauthorized_client`. That covers service/layer keys, narrow admin or operations grants, approved-operation replay credentials, and keys with any other permission label. A permission label never becomes a token role. Use constrained keys through `X-API-Key`, or register a first-class OAuth2 client (below) for scoped per-application tokens. The upgrade note above applies to tokens previously issued through this grant as well.

For a true per-application client identity (rather than reusing a human API key), register a first-class OAuth2 client. Define your scopes once — `PUT /api/v1/admin/oauth-scopes` with `{ "scope": "parcels:read", "permissions": ["read:parcels"] }` — then register the client with `POST /api/v1/admin/oauth-clients` (`name`, `clientType` `confidential`|`public`, `allowedGrantTypes`, `allowedScopes`). The response's `data.clientSecret` is shown once; the stored secret is SHA-256-hashed (never plaintext). Authenticate with the returned `client_id`/`client_secret` at `/sharing/rest/oauth2/token`; the requested `scope` is narrowed to the client's allowed scopes, mapped to permissions via the catalogue, and echoed in the response. A scope's permissions use the same [grant grammar](../../reference/admin-api/users-roles-licensing.md#grant-grammar) as API keys, except `execute:`, which only an API key can hold; an unknown grant, or one naming a service that does not exist, answers `400`. The token carries exactly those grants: a client with `write:parcels` can edit the `parcels` service and nothing else, and a token granted no scope reads and writes no service. `allowedScopes` applies to `client_credentials` only. A signed-in user's token carries that user's own access, so a client registered with scopes cannot sign users in: registering it with `authorization_code` or `refresh_token` answers `400`, and the sign-in endpoints answer `unauthorized_client`. For user sign-in, register a separate client with `redirectUris` and no scopes. The same applies to a client registered before this rule: delete it and register it again without scopes. Manage clients with `GET /api/v1/admin/oauth-clients`, `GET`/`DELETE .../{id}`. The token endpoint matches a first-class client first and falls back to the API-key path, so both styles coexist.

### 5. Choose per client

| Client | Use |
|---|---|
| CI, scripts, server-to-server | Scoped API key in `X-API-Key` |
| Browser console / admin UI users | OIDC bearer sign-in |
| Desktop GIS clients, native client SDKs, legacy GeoServices REST applications | `generateToken` portal tokens |
| Native operator clients in locked-down environments | Client certificates — [TLS and mTLS](tls-and-mtls.md) |

A legacy Basic compatibility mode (`HONUA_ENABLE_BASIC_AUTH_COMPAT=true`, with `HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH=true` enforced in production) maps the Basic password to the admin API key; use it only during migrations. While it is on, every `401` that offers the `ApiKey` challenge also offers `WWW-Authenticate: Basic`, except on a plain-HTTP request when HTTPS is required for Basic.

### SensorThings reads (Preview)

`GET /sta/v1.1` and every entity read under it require a signed-in caller. Sensing
entities carry no access policy of their own, so the rule is the one observation
streams use: an authenticated caller inside its resolved tenant. Anonymous requests
receive `401`, and scoped API keys receive `403` because no grant names sensing
data. A deployment that publishes its sensing data openly sets
`SensorThings__AllowAnonymousReads=true`; that setting does not open writes or the
observation stream.

### SensorThings observation streams (Preview)

`GET /sta/v1.1/ObservationsStream` requires authentication before either an SSE
handshake or a WebSocket upgrade. Use the configured authentication scheme (for
example, `X-API-Key` for an API client). Anonymous requests receive `401`; enabling
anonymous SensorThings writes does not enable anonymous streaming.

A subscription receives observations only for its resolved tenant and database
schema. Omitting `datastreamId` selects all datastreams within that boundary.
Tenant overrides follow the shared tenant middleware's administrator rules; a
datastream ID is never a cross-tenant identifier.

Concurrent subscriptions are admitted against three nested caps under
`SensorThings:Streaming`, so no single credential or tenant can hold every slot on
a node:

| Setting | Default | Refusal |
|---|---:|---|
| `MaxSessionsPerPrincipal` | 8 | `429` with `Retry-After` |
| `MaxSessionsPerTenant` | 64 | `429` with `Retry-After` |
| `MaxConcurrentSessions` (per node) | 256 | `503` with `Retry-After` |

A per-tenant cap at or above the node cap, or a per-principal cap above the
per-tenant cap, fails startup validation. `RetryAfterSeconds` (default 30) sets the
hint returned with a refusal. A refused request never opens a stream: the problem
response is returned before the SSE headers or the WebSocket upgrade.

Observation streams use the shared PostgreSQL event log. Each subscription
filters committed batches by its exact tenant and schema scope. SSE exposes an
`observations:<sequence>` event ID; WebSocket batches expose a `cursor`. Reconnect
to any updated node with that cursor and the same scope to replay retained
batches. A subscription without a cursor starts live. A `reset` frame means the
client must refresh observations through OData before subscribing again.

When upgrading, update every observation-stream node before enabling the new
endpoints. All serving nodes must support delivery and replay of PostgreSQL
event-log batches.

## Verify

Run `GET /api/v1/admin/version` in the authorized explorer.

```json
{ "success": true, "data": { "version": "..." } }
```

A wrong or missing key returns `401` with a `WWW-Authenticate: ApiKey` challenge.

## Troubleshoot

| Symptom | Fix |
|---|---|
| `401` on admin endpoints | `HONUA_ADMIN_PASSWORD` unset or mismatched; confirm the `X-API-Key` header is present and the process restarted after the change. |
| `429` with `Retry-After` on sign-in, or a correct key still refused | Repeated failed attempts from that address; wait for `Retry-After` and fix the credential the client sends. |
| `generateToken` refuses to issue | Issuance is HTTPS-only by default — front the server with TLS (see [TLS and mTLS](tls-and-mtls.md)). |
| Token works from one host but not another | Portal tokens are bound to `client=referer` or `client=ip`; re-issue with the binding the caller actually presents. |
| `admin:write` or `admin:manage` key gets `403` creating, rotating or revoking API keys, changing user roles, deprovisioning users or managing OAuth clients | Expected: these routes need full-administrator authority. Use a key granted `admin`, `*` or `admin:*`, the bootstrap credential, an administrator session, or submit the change as a proposal for approval. See [Credential and identity management](../../reference/admin-api/users-roles-licensing.md#credential-and-identity-management). |
| "Sign-in failed" page with `invalid_scope` | The provider client does not allow every scope Honua requests (`Oidc__Generic__Scopes`, default `openid profile email`). Allow the missing scope on the client, or remove it from the setting. |
| "Sign-in failed" page with `access_denied`, or another provider code | The provider refused the user or the client. The server log warning names the provider and holds the provider's description. |
| "Sign-in failed" page without a provider code | The attempt expired or the callback opened in a different browser. Choose **Try again**. |
| OIDC user signed in but gets `403` on admin routes | The IdP token lacks a role matching `Oidc__AdminRoles`; fix the claims mapping in your IdP. |

More general failures: [Troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Control access to services and layers](access-control.md)
- [Production security checklist](production-checklist.md)
- [TLS and mTLS](tls-and-mtls.md)
