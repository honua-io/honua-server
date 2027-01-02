---
type: reference
title: "Users, roles, and licensing"
description: "Reference for the identity and entitlement endpoints: scoped API keys, roles and permissions, users, OIDC providers, and the offline license file."
resource: "honua://capability/admin.control-plane"
---
# Users, roles, and licensing

Reference for the identity and entitlement endpoints: scoped API keys, roles and permissions, users, OIDC providers, and the offline license file.

All endpoints require admin authentication — see [Authentication](../../guides/secure/authentication.md).

## API keys

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/api-keys` | List API keys |
| POST | `/api/v1/admin/api-keys` | Create a scoped API key |
| POST | `/api/v1/admin/api-keys/{id}/rotate` | Rotate an API key (returns the new secret once) |
| POST | `/api/v1/admin/api-keys/{id}/revoke` | Revoke an API key |
| PATCH | `/api/v1/admin/api-keys/{id}/restrictions` | Replace referrer and IP restrictions without changing the secret |
| GET | `/api/v1/admin/api-keys/{id}/effective-permissions` | Get the key's effective permissions |

In the authorized [API explorer](../openapi-and-explorer.md), run `POST /api/v1/admin/api-keys` with `{"name":"ci-publisher","permissions":["admin:write"]}`. The body takes `name`, `permissions`, an optional `kind` (`standard` or `agent`; an agent key always carries the `agent` grant, and a key created by an agent or from an agent's proposal is always an agent key), an optional `expiresAt`, and optional request restrictions `allowedReferrers` (origin patterns such as `https://app.example.com` or `https://*.example.com`) and `allowedIpRanges` (CIDR ranges or addresses); `permissions` needs at least one grant from the [grant grammar](#grant-grammar). Restrictions are recommended for keys used from browsers or in the `token` query parameter; see [Restrict keys used from browsers or in URLs](../../guides/secure/authentication.md#restrict-keys-used-from-browsers-or-in-urls).

### Grant grammar

Grants are case-insensitive and trimmed. A key may combine grants; its authority is the union. Creating a key requires at least one grant from this table; an unknown grant, or a `read:`, `write:` or `execute:` grant naming a service that does not exist, answers `400` naming the grant. OAuth scopes (`PUT /api/v1/admin/oauth-scopes`) take the same grants except `execute:`, and a client token carries the grants of the scopes it was issued with.

| Grant | Authority |
|---|---|
| `admin`, `*`, `admin:*` | Full admin: every admin endpoint, plus data access governed by access policies. |
| `admin:write`, `admin:manage` | Admin write (implies admin read), except credential and identity management; see [Credential and identity management](#credential-and-identity-management). Reads and writes layer data as a full administrator does. |
| `admin:read` | Admin read only (safe HTTP methods). Grants **no** service or layer data access on its own. |
| `admin:approve` | Admin read. Approving or rejecting a proposal additionally requires a verified interactive human session (and, to approve, a private review capability); an API key can do neither. Grants no data access on its own. |
| `ops:read`, `ops:reader`, `ops:*` | Read-only operational surfaces (operate status, ops health, findings, alerts). No data access. |
| `ops:propose` | Propose a fix for a finding; a person approves it before anything changes. No data access. |
| `agent` | Marks the key as an agent key, so its changes need a person's approval. Combine it with the grants the agent needs. |
| `execute:{service}/{process-id}` | Run the named geoprocessing process through the named service. |
| `write:{service}` | Write any layer of the named service. No read or admin authority. |
| `write:{service}/{layer}` | Write the single named layer. |
| `read:{service}`, `read:{service}/*` | Read (query, metadata, export, render) any layer of the named service. |
| `read:{service}/{layer}` | Read the single named layer. |
| `read:*` | Read any layer of any service. |

A key without a full administrator grant (for example `admin:read` or `admin:approve`) is scope-governed: service and layer reads are allowed only when one of its `read:` grants matches the target, and denied otherwise. Wildcards exist only for `read:`; `write:*` and `write:{service}/*` are rejected, as are grants with an empty service or layer (`read:`, `read:{service}/`, `read:*/{layer}`). A wildcard read is evaluated through the same path as a named `read:` grant, so access policies, field masks, row-level filters and tenant visibility apply to it unchanged. `GET /api/v1/admin/api-keys/{id}/effective-permissions` reports the grants exactly as stored, including wildcards.

Admin responses that carry feature data follow the same rule. Here a full administrator is a caller with `admin`, `*`, `admin:*`, `admin:write` or `admin:manage`, the bootstrap credential, or an administrator session without narrower permission claims. Direct file links in tile, export, print and import job status, feature states in a replica conflict, rejected import rows, field collection changes and the feature snapshot in a live alert are part of a full administrator's view; an `admin:read` or `admin:approve` key gets the status without them, or `403` where the response is nothing but feature data. Import reports and import job messages quote source values for a full administrator; other admin keys get the counts, error code, row numbers, categories and field names, with a fixed sentence for each category. The stored result of an operation, and the rows of a proposed import, are for a full administrator and for the caller who submitted or proposed them; other keys get the ids, status and error code of the operation, and the size and SHA-256 digest of the proposed rows. The id of a publication's public link that needs no token is for a full administrator; other keys see the link's label, expiry and state. [Event replay](../../guides/edit/react-to-changes.md#7-replay-missed-events-recovery) applies the key's `read:` grants instead.

### Credential and identity management

These routes change who can authenticate and with what authority. They require
full-administrator credential authority:

| Method | Path |
|---|---|
| POST | `/api/v1/admin/api-keys` |
| POST | `/api/v1/admin/api-keys/{id}/rotate` |
| POST | `/api/v1/admin/api-keys/{id}/revoke` |
| PATCH | `/api/v1/admin/api-keys/{id}/restrictions` |
| PUT | `/api/v1/admin/users/{id}/roles` |
| DELETE | `/api/v1/admin/users/{id}` |
| POST | `/api/v1/admin/oauth-clients` |
| DELETE | `/api/v1/admin/oauth-clients/{id}` |
| PUT | `/api/v1/admin/oauth-scopes` |
| DELETE | `/api/v1/admin/oauth-scopes/{scope}` |
| POST | `/api/v1/admin/roles` |
| PUT | `/api/v1/admin/roles/{id}` |
| DELETE | `/api/v1/admin/roles/{id}` |
| PUT | `/api/v1/admin/roles/{id}/permissions` |

Role names the server assigns to principals itself (`admin`, `viewer`, `agent`, `orchestrator`,
`approved-operation`, `scoped-admin-key`, `scoped-api-key`, `layer-write-key`) cannot be used for a
new role, here or in Console access, and the permissions of built-in roles cannot be changed.

Full-administrator credential authority is one of:

- an API key granted `admin`, `*` or `admin:*`;
- the bootstrap credential (`HONUA_ADMIN_PASSWORD`);
- a client certificate or a human administrator session in the `admin` role with no
  narrower permission claims;
- an approved operation: after an authorized approver accepts a proposal for one of these
  routes (separate-principal approval applies when `Operations:Approval:AllowSelfApproval`
  is `false`), Honua replays it with a short-lived credential bound to that exact method and
  path.

Keys holding only `admin:write`, `admin:manage`, `admin:read` or `admin:approve` receive
`403` on these routes and nothing changes. They keep read access to the same resources
(`GET /api/v1/admin/api-keys`, `GET /api/v1/admin/users`, the OAuth client reads and the
effective-permissions routes) and their admin write access elsewhere. Request and response
shapes are the same for every caller. Each refusal is logged as
`CredentialManagementDenied` (event id 4119).

## Roles and permissions

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/roles` | List roles |
| POST | `/api/v1/admin/roles` | Create a role |
| GET | `/api/v1/admin/roles/{id}` | Get a role |
| PUT | `/api/v1/admin/roles/{id}` | Update a role |
| DELETE | `/api/v1/admin/roles/{id}` | Delete a role |
| GET | `/api/v1/admin/roles/{id}/permissions` | Get role permissions |
| PUT | `/api/v1/admin/roles/{id}/permissions` | Set role permissions |

Run `GET /api/v1/admin/roles/{roleId}/permissions`, substituting `editor` or another role id.

## Users

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/users` | List users |
| GET | `/api/v1/admin/users/{id}` | Get a user |
| PUT | `/api/v1/admin/users/{id}/roles` | Update a user's roles |
| DELETE | `/api/v1/admin/users/{id}` | Deprovision a user |
| GET | `/api/v1/admin/users/{id}/effective-permissions` | Get a user's effective permissions |

## OIDC providers

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/oidc/providers` | List OIDC providers |
| POST | `/api/v1/admin/oidc/providers` | Create an OIDC provider |
| GET | `/api/v1/admin/oidc/providers/{id}` | Get an OIDC provider |
| PUT | `/api/v1/admin/oidc/providers/{id}` | Update an OIDC provider |
| DELETE | `/api/v1/admin/oidc/providers/{id}` | Delete an OIDC provider |
| POST | `/api/v1/admin/oidc/providers/{id}/test` | Test an OIDC provider connection |
| GET | `/api/v1/admin/oidc/providers/{id}/revisions` | List the provider's recorded changes, newest first |
| POST | `/api/v1/admin/oidc/providers/{id}/undo` | Undo the provider's newest change |

Run `GET /api/v1/admin/oidc/providers`.

### Settings history and undo

OIDC providers and rate-limit policies (`/api/v1/admin/rate-limits/{id}/revisions` and `/api/v1/admin/rate-limits/{id}/undo`) keep their newest 32 changes when settings are stored in PostgreSQL. Each revision has a `revisionId`, its `change` (`baseline`, `created`, `updated` or `deleted`), the configuration `generation` it produced and when it happened. Stored values are never returned. History keeps earlier values encrypted in the database, including replaced client secrets, until 32 newer changes to the same item displace them. The history of a deleted item, its secrets included, stays in the database.

To undo, send `{"expectedRevisionId": <newest revisionId>}`. The previous state is restored as a new revision with `restoredFrom` naming the undone one, so generations only increase. A later change by anyone returns `409`; read the history again. Undoing an undo re-applies the change. Settings written before history began start with a `baseline` revision, which has nothing to undo. Undo restores a deleted rate-limit policy, but not a deleted OIDC provider: create that provider again so the provider entitlement is checked. A server that keeps settings in process memory returns `409`.

## License

Runtime licensing validates an offline ML-DSA-65-signed JSON envelope. Without an uploaded override, configured sources retain their precedence: a resolved `Licensing:LicenseContentSecretRef`, then `Licensing:LicenseContent`, then `Licensing:LicensePath`. With no declared paid edition and no source the server runs in Community mode. Declare `Licensing:Edition=Pro` or `Enterprise` for paid deployments: missing, malformed, unknown-key, invalid-signature and expired licenses refuse startup with a non-zero exit, without Community fallback. Runtime expiry stops reads and exports as well as other data operations; in-flight jobs fail with reason `license expired`. License files are bounded to 64 KiB.

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/license` | Get active license status |
| POST | `/api/v1/admin/license` | Upload raw signed license bytes (requires `Licensing:AllowAdminUpload=true`; disabled by default) |
| GET | `/api/v1/admin/license/entitlements` | Get the active/inactive entitlement inventory as a flat list |
| GET | `/api/v1/admin/license/status` | License status (same contract as `GET /api/v1/admin/license`) |
| GET | `/api/v1/admin/license/features` | Feature entitlement view with catalog category and minimum-edition metadata |
| POST | `/api/v1/admin/license/upload` | Upload alias using the same validator; returns a compact upload result |

Validation states are `NoLicenseConfigured`, `Valid`, `MissingFile`, `Malformed`, `UnknownKey`, `InvalidSignature`, `Expired`, and `Disabled` (`Disabled` occurs when `Licensing:Mode=Disabled`, where `isValid=true` with all entitlements active and license uploads are refused). Rejected uploads return `400` and do not replace the current license. Paid-feature gates return `402 Payment Required`.

Run `POST /api/v1/admin/license/upload` and attach `company.honua-license.json` as the binary request body, then verify it with `GET /api/v1/admin/license/status`.

### Upload persistence and restart

A successful upload requires a writable `Licensing:LicensePath` directory and persists the signed envelope atomically at `<LicensePath>.uploaded`. This upload override takes precedence over secret, inline, and ordinary file sources at both bootstrap and runtime startup, including after `Licensing:AllowAdminUpload` is turned off. The configured `LicensePath` is also updated as a compatibility mirror. If only the mirror update fails, the response still reports success and identifies the mirror failure; the committed override remains authoritative. Uploads within one server process are serialized so the active snapshot and persisted license agree.

Mount the containing directory on persistent storage and back up both files with the licensing configuration and trusted keys. An invalid, unreadable or expired override refuses paid startup and blocks paid runtime operations; it does not reactivate an older inline or secret license. To deliberately return to configured-source precedence, stop the server, remove the `.uploaded` override, verify the desired source (including the `LicensePath` mirror if no inline/secret source exists), then restart. Coordinate changes across replicas; this mechanism does not distribute uploads to separate filesystems.

Existing ordinary license files retain their previous precedence until a successful upload creates an override. Uploads made by older versions have no persisted provenance; re-upload the desired signed license after upgrading to establish the override. A rollback to an older server requires removing or updating stale inline/secret configuration to match the uploaded license, because older versions do not read `.uploaded`.

The authoritative file or secret is re-validated every minute and on restart; admin
upload applies immediately. Cancelled jobs remain failed after renewal. Admin
warnings and logs use the 30/14/7/1-day schedule: renew, or complete backup/export,
before expiry. See [the exact startup errors and remedies](../../guides/deploy/troubleshooting.md#license-failure-mode).

### Trusted-key rotation

License signing keys rotate additively: a new key takes over signing while the old key stays valid for verification until every file it signed has expired. The runtime resolves the verification key from the license envelope `keyId` against `Licensing:TrustedKeys:<keyId>` (values are `base64url:`- or `base64:`-prefixed raw ML-DSA-65 public keys) or the JSON map referenced by `Licensing:TrustedKeysSecretRef`. Keep each key ID in one source.

1. Add the new public key to each server’s inline trust configuration or referenced trust map, then restart each instance to validate the new configuration.
2. Switch issuance to the new key on the signing side; newly issued files carry the new `keyId`.
3. Re-issue in-flight license files signed by the old key.
4. After the last old-key file expires (plus a margin), remove the old key from its configured source and restart. A file signed by a removed key reports `validationState=UnknownKey` and a paid server refuses startup for that file.

Verify each step with `GET /api/v1/admin/license/status` (expect `isValid=true`, `validationState="Valid"`) and, on a staging instance with `Licensing:AllowAdminUpload=true`, by uploading test files via `POST /api/v1/admin/license/upload`. If status reports `UnknownKey` or `InvalidSignature` after rollout, halt the rotation and keep the old key trusted until the cause is found.

## Related guides

- [Access control](../../guides/secure/access-control.md)
- [Authentication](../../guides/secure/authentication.md)
- [Editions and licensing](../../concepts/editions-and-licensing.md)
