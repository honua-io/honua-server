---
type: concept
title: "Editions and licensing"
description: "Honua's source is available under the Fair Core License (FCL-1.0-ALv2) — free to use, deploy, and modify, converting to Apache-2.0 two years after each release."
---
# Editions and licensing

Honua's source is available under the [Fair Core License, Version 1.0, ALv2 Future License](https://github.com/honua-io/honua-server/blob/trunk/LICENSE) — free to use, deploy, and modify.

## Source license

Honua Server is licensed under the Fair Core License, Version 1.0, ALv2 Future License (FCL-1.0-ALv2), a [Fair Source](https://fair.io/) license. It permits use, modification and redistribution for any purpose other than a Competing Use (making the software available to others in a commercial product or service that substitutes for it), forbids circumventing or removing the license-key functionality, and grants each version an additional Apache License 2.0 license two years after it is made available. Internal use, including air-gapped self-hosting, non-commercial education and research, and professional services delivered to a licensee are expressly permitted. Previously published versions remain under the Elastic License 2.0. Honua Collect, the client SDKs, and the open protocol standards are licensed under Apache-2.0. The repository `NOTICE` file states what counts as license-key functionality. The source license and the edition entitlements below are separate: the license governs use of the source code, entitlements govern which server capabilities are active.

## 2026.1: licensing disabled

The first release uses the supported `Licensing__Mode=Disabled` setting, including in
Production. No license file, signing key or license minting is required. All catalog
entitlements are active, including GeoServices editing, output caching, geocoding and
OIDC. License sources are not loaded or validated; expiry notifications and
license-driven operation cancellation are off. Uploads are rejected while this mode
is active.

```bash
Licensing__Mode=Disabled
```

Set the same mode on standalone GDAL workers; their job coordination requires the shared system PostgreSQL database, while licensing remains off. Restart each host after
changing the mode. This explicit choice belongs in the
deployment configuration: the server default remains `Licensing__Mode=Enabled`
with Community when no edition or license source is configured. Honua's 2026.1
deployment surfaces select Disabled through their own configuration.

The admin license endpoints (`GET /api/v1/admin/license` and `/status`) report
`mode: disabled`, `edition: Unlicensed-2026.1`, `validationState: Disabled`, no expiry
and no expiry warning. The Console license status view displays the returned edition
and validation state.

Disabling licensing grants entitlements only. Authentication, authorization and
tenant isolation still apply; features still require their runtime configuration
and dependencies. Preview and Experimental opt-ins and the release manifest's
`experimental:` exclusions remain in effect. Alerting and offline sync remain
Preview. Realtime feature streams and map collaboration sessions are
Experimental. Feature streams need PostgreSQL: every node, including the one
that made a change, delivers committed changes from the PostgreSQL event log.
Delivery across several nodes, and multi-replica map collaboration, use the
cross-node PostgreSQL provider, selected by `Realtime:Provider=postgres` or by
`auto` with `Deployment:Mode=MultiNode`. All four cloud-native formats and the
whole GA process catalog retain their release scope. `Licensing__DevGrantEdition` remains a development-only
override and is accepted only when the environment is `Development` or `Test`; any other environment
name, including Production and Staging, refuses startup, including when Mode is Disabled.

Disabled mode also sets the default guardrail posture, because the guardrail ladder
treats the host as Enterprise-equivalent. Administrative configuration changes,
deploy and rollback, metadata release, seed and service publish operations route
through approval by default. Studio draft composition is the exception. An
authorized owner creates, updates, validates, previews, saves, reopens and deletes
drafts directly, as on a Community host. Studio publication and rollback still wait
for approval, and so does every agent publication proposal.
`Guardrails__Overrides__<OperationClass>` still takes precedence and applies to the
whole class. `Guardrails__Overrides__StudioDraftMutation=RequiresApproval` puts
composition behind approval too. `DirectExecute` on that class removes the approval
step from Studio publication and rollback; agent publication proposals keep theirs.
Unrecognized override operation classes or tier values fail startup validation, and
unparseable runtime overrides log a warning and fail closed to `RequiresApproval`.

Honua does not meter usage or capacity. A signed license that carries capacity terms
is accepted and those terms are ignored. The edition and signed-license behavior below applies
when `Licensing__Mode=Enabled`; it is not a license requirement for the 2026.1
Disabled deployment posture.

## Editions with licensing enabled

With licensing enabled, the server operates in one of three editions:

| Edition | How it activates | Scope |
|---|---|---|
| Community | Default — no license file configured | Baseline platform: documented Community protocol surfaces, publishing, one-shot file import, portal token issuance; I3S remains Enterprise |
| Pro | Signed license file with Pro entitlements | Adds features such as GeoServices FeatureServer editing, spatial analytics and data enrichment, real-time streams, output caching, geocoding, single-provider OIDC SSO with a choice of role claims, core branch versioning (Preview) |
| Enterprise | Signed license file with Enterprise entitlements | Adds features such as multi-provider OIDC governance, custom claim mappings and tenant mapping, batch geocoding, organisational approval/policy controls, specialised scene ingest and I3S (Experimental), service imports, the plugin SDK |

Community requires no license and is unaffected by license expiry. Pro and Enterprise use the strict failure-mode contract: a missing, invalid or expired license refuses startup with a non-zero exit; no Community fallback is permitted. Declare `Licensing__Edition=Pro` or `Enterprise` so a missing source is identified as a paid deployment. Explicit `Community` ignores license sources; with no declared edition and no source the default remains Community.

## Commercial boundaries for 2026.1

Edition entitlement and release maturity are separate axes: paying for a capability does not make it GA, and a Preview capability is not free. These edition assignments apply with licensing enabled; Disabled mode grants them all without changing maturity:

| Capability | Edition | 2026.1 boundary |
|---|---|---|
| Core branch versioning | Pro | Preview; existing experimental runtime opt-in still applies |
| Realtime feature streams | Pro | Experimental; delivered from the PostgreSQL event log. Several nodes need `Realtime:Provider=postgres`, or `auto` with `Deployment:Mode=MultiNode` |
| Map collaboration sessions | Community | Experimental; multi-replica sessions need the same PostgreSQL event log and cross-node provider, and otherwise refuse edits and turn off presence |
| Organisational approval and policy controls | Enterprise | Paid governance around the core versioning/operation workflow |
| Existing 3D Tiles serving, scene discovery, elevation, and generation from feature layers | Community | 3D remains Experimental; this does not expand the supported release surface |
| Specialised CityGML/BIM and point-cloud ingest; I3S | Enterprise | Remain Experimental; no tier expansion without a specific commercial decision |
| Essential secure operation and recoverability | Baseline in every edition | Authorization, isolation, audit integrity, backup/restore and recovery procedures are product obligations; advanced automation, governance and support are the paid layers |

## License files

A license is a small UTF-8 JSON envelope signed with ML-DSA-65:

```json
{
  "version": 2,
  "signatureAlgorithm": "ML-DSA-65",
  "keyId": "honua-2026-q2",
  "payload": "<base64url payload bytes>",
  "signature": "<base64url ML-DSA-65 signature over the payload bytes>"
}
```

The decoded payload uses schema `honua.license/v2` and declares `licenseId`, `licensedTo`, `edition`, `issuedAt`, an optional `expiresAt`, and an `entitlements` array of feature keys. Validation is fully offline — the server verifies the signature against locally configured trusted public keys; no license server or phone-home is involved.

Feature activation is entitlement-based: Community-tier features are active on Community and on valid paid deployments, and a paid feature is active only when its key (for example `editing.featureserver-edits` or `identity.oidc`) appears in the signed `entitlements` array. GeoServices FeatureServer writes are Pro-gated; open-protocol edits through OGC API Features, WFS-T, OData, and gRPC remain Community while using the shared edit pipeline. Basic single-provider OIDC is a Pro entitlement and includes choosing which claims carry roles (`RoleClaimType`, `AdditionalRoleClaimTypes`); multi-provider OIDC configuration, custom claim mappings and tenant mapping remain Enterprise entitlements. Data enrichment is Pro because it runs on spatial join (`analytics.spatial-join`). The `edition` label is operator-facing and does not by itself activate every feature in that edition. Inspect the full feature inventory at `GET /api/v1/admin/license/entitlements`.

## Configuration

Run the following from a Native AOT published server directory, replacing the license path and
public-key placeholder with your deployment's values. `env` passes the hyphenated
key ID to the server process without treating it as a Bash variable name.

```bash
env \
  Licensing__Mode=Enabled \
  Licensing__Edition=Pro \
  Licensing__LicensePath=/etc/honua/license.honua-license.json \
  'Licensing__TrustedKeys__honua-2026-q2=base64url:<1952-byte-raw-ml-dsa-65-public-key>' \
  Licensing__AllowAdminUpload=false \
  Licensing__ExpiryWarningDays=30 \
  ./Honua.Server
```

- `Licensing__Mode` — `Enabled` (server default) or `Disabled`, case-insensitive. Unknown values refuse startup. Changing the mode requires restart.
- `Licensing__Edition` — `Community`, `Pro`, or `Enterprise`, ignored in Disabled mode. With licensing enabled, set it on every paid server and worker. If omitted, a configured source selects paid-license validation and a valid signed license determines the tier.
- `Licensing__LicensePath` — path to the signed license file and the location prefix for the persisted `.uploaded` override. With no paid edition declared and no file, inline content, or secret reference configured, the server runs Community mode.
- `Licensing__LicenseContent` — inline signed JSON envelope.
- `Licensing__LicenseContentSecretRef` — secret-store reference to the signed envelope.
- `Licensing__TrustedKeys__<keyId>` — trusted raw ML-DSA-65 public key per key id (`base64url:<key>`, unprefixed Base64URL, or `base64:<key>`). The envelope's `keyId` must match a configured entry.
- `Licensing__TrustedKeysSecretRef` — separate secret-store reference using the same resolver as the envelope. Store a JSON object such as `{"honua-2026-q2":"base64url:<1952-byte-raw-public-key>"}`. The object must contain 1–16 keys, fit within 64 KiB, and use IDs up to 128 characters. IDs must be unique across the secret and inline trust settings, ignoring case. Give the runtime identity read access to both references. An unavailable or invalid configured trust map fails paid startup.
- `Licensing__AllowAdminUpload` — enables future runtime uploads through the admin API; disabling it does not undo a previously uploaded license.
- `Licensing__ExpiryWarningDays` — admin warning threshold, clamped to at least 30 days. It cannot disable the required 30/14/7/1-day warning schedule.

Startup reads `<LicensePath>.uploaded` first when present, then a resolved secret reference, inline content, and finally the ordinary `LicensePath` file. Admin upload takes effect immediately and survives restart. Persist and back up the containing directory, including both files. The authoritative file or secret is re-read every minute and on restart. Environment/configuration changes require a restart; replacing the ordinary file alone does not replace an existing uploaded override. Follow the renewal procedure below.

## How gating responds

When a request needs an entitlement that is not active:

- **HTTP protocols** return `402 Payment Required` with a problem response naming the missing entitlement and required edition.
- **gRPC** returns `FAILED_PRECONDITION` with the same upgrade message.

Denials are also logged as structured events (licensing event ids `10000`–`10009`, retrievable via `GET /api/v1/admin/observability/errors`).

## License status and upload via the admin API

In the authorized [API explorer](../reference/openapi-and-explorer.md), run `GET /api/v1/admin/license/status` to inspect the current edition, validation state, expiry, and entitlements. To replace the license when `Licensing__AllowAdminUpload=true`, run `POST /api/v1/admin/license/upload` and attach `license.honua-license.json` as the binary request body.

Upload runs the same validator as startup load and atomically commits the signed envelope at `<LicensePath>.uploaded`, then updates `LicensePath` as a compatibility mirror. A mirror-only failure is reported in the successful upload result; startup still uses the committed override. Upload returns `400` when `AllowAdminUpload` is `false`. The status response reports a `validationState` of `Valid`, `NoLicenseConfigured`, `MissingFile`, `Malformed`, `UnknownKey`, `InvalidSignature`, or `Expired` — an invalid paid license blocks operations and retains the paid tier rather than reverting to Community.

## Renew or replace a license

After any successful admin upload, renew through the upload endpoint so the persisted override is replaced as well. Upload the new signed envelope, then verify the expected `licenseId`, expiry, edition, and entitlements with `GET /api/v1/admin/license/status` and `GET /api/v1/admin/license/entitlements`. Further uploads may be disabled afterward without reverting the license.

To switch back to a file or configuration-managed source:

1. Stop the server and back up both license files and the licensing configuration.
2. Remove `<LicensePath>.uploaded`. Replace the ordinary `LicensePath` file, or update the intended inline/secret source. Remove or update any higher-precedence configured source so it cannot continue to select an older license.
3. Restart and verify the expected license identity, expiry, edition, and entitlements through the admin endpoints.

Replacing `LicensePath` and restarting while leaving `.uploaded` present continues to load the override. An invalid, unreadable, or expired override refuses paid startup and blocks paid runtime operations; it does not restore an older configured license. Coordinate renewal across replicas with separate filesystems. Uploads made by older server versions must be re-uploaded once after upgrade to establish the persisted override.

## Expiry and recovery

At expiry, Pro and Enterprise stop all data operations, including reads and exports
of existing data. In-flight jobs receive cancellation and are recorded as failed
with the exact reason `license expired`. Cancelled jobs do not present partial
outputs as complete: artifact references/download links are removed or an explicit
failed/incomplete import marker is persisted. Renewal does not resume those jobs;
inspect the failure and submit a new job after renewing.

Expiry warnings are surfaced in admin status and logs at **30, 14, 7 and 1 days**.
The admin banner remains visible between thresholds. Each log threshold is emitted
once per license expiry per process, including crossed thresholds at startup.
Renew before expiry, or complete the documented [backup/export procedure](../guides/deploy/backup-and-restore.md)
before expiry. Exporting through the expired paid instance is not a recovery path.

Renewal takes effect on restart and during the running instance's **one-minute
re-validation interval**. Admin upload also applies immediately. The authenticated
license status/upload recovery routes and health probes remain available while
paid data operations are blocked. Configure the same edition and authoritative
license source on each API replica and native worker.

For the exact startup errors and remedies, see
[operator troubleshooting](../guides/deploy/troubleshooting.md#license-failure-mode).

## Obtaining a Pro or Enterprise license

Pro and Enterprise license files are issued by Honua. Contact your Honua representative
or support to request, renew, or re-scope a license; you will receive a signed
`.honua-license.json` envelope to install with [Configuration](#configuration) or the
admin upload endpoint above.

## Migrating existing licenses

The runtime accepts only the signed JSON envelope above; there is no legacy license parser. To move existing deployments onto it:

1. Deploy a server release that includes runtime licensing and configure `Licensing__TrustedKeys__<keyId>` on every instance.
2. Obtain re-issued license files in the signed envelope format for every deployment.
3. Load each file through the upload endpoint with `Licensing__AllowAdminUpload=true`, or provision the configured source using [Renew or replace a license](#renew-or-replace-a-license). Remove any existing upload override before switching to file/configuration management; replacing the ordinary file alone is insufficient.
4. Verify `GET /api/v1/admin/license/status` shows `validationState=Valid`, the expected `edition` and `licenseId`, and the expected active entitlements.
5. Set `Licensing__AllowAdminUpload` back to `false` unless uploads are part of your operating model, and remove superseded license files from configuration management.

Validate on a non-production environment first. If a release regresses validation of known-good files, roll back to the previous release (confirm it still trusts the signing key in use) — see [Upgrade and rollback](../guides/deploy/upgrade-and-rollback.md).
