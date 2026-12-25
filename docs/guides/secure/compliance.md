---
type: guide
title: "Check compliance posture"
description: "Pull a live SOC 2 / FedRAMP readiness snapshot, export auditor-facing reports, and dry-run your data-residency policy from the admin compliance endpoints."
---
# Check compliance posture

Pull a live SOC 2 / FedRAMP readiness snapshot, export auditor-facing reports, and dry-run your data-residency policy from the admin compliance endpoints.

**Prerequisites:** An admin API key ([Authenticate clients](authentication.md)). Examples use `$HONUA_ADMIN_PASSWORD` and `http://localhost:8080`.

> **Readiness ≠ authorization.** The server reports technical control posture as evidence; it does not claim SOC 2 Type II, FedRAMP, or any other authorization — those require a qualified auditor or agency. Defaults are informational-only, so a fresh deployment shows evidence gaps rather than asserting readiness. Controls whose dependencies (audit logging, SSO, RBAC) are not operational are reported `PartiallyImplemented`, never `Implemented`.

## Steps

### 1. Read the compliance dashboard

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `GET /api/v1/admin/compliance/dashboard`.

The snapshot rolls per-control evidence up from server configuration, audit-log availability, and encryption posture; the summary shows per-status counts and the readiness percent across applicable controls.

### 2. Declare what the server cannot auto-detect

Audit-log and SSO presence are auto-detected; capabilities outside the process are operator attestations under `Compliance__DependencyOverrides__*`:

```bash
Compliance__Soc2ReadinessClaimed=true
Compliance__DependencyOverrides__TransportEncryptionAttested=true
Compliance__DependencyOverrides__RbacConfigured=true
```

Set an attestation only once it is true in your deployment (e.g. TLS terminates at your load balancer); the gate conservatively reports unsatisfied until you do.

### 3. Export the evidence report

Run `GET /api/v1/admin/compliance/report?format=csv` and save the explorer response as `honua-compliance.csv`.

`format=pdf` (default) renders a self-contained auditor-facing PDF; `csv` is the evidence matrix. Exports are audit-logged as `compliance.report.export`.

### 4. Dry-run the residency policy

Run `POST /api/v1/admin/compliance/residency/evaluate` with `{"region":"us-east-1"}`.

The policy lives under `Compliance__DataResidency__*` (`Enforced`, `PrimaryRegion`, `AllowedRegions__0..n`); the primary region is implicitly allowed. **This is a policy check, not enforcement**: no production egress path currently consults the residency provider, so `Enforced=true` flips the policy view and this dry-run verdict only. Once you wire your own egress guards to the policy, attest it with `Compliance__DependencyOverrides__DataResidencyAttested=true`.

### 5. Record a key-rotation event (posture only)

Run `POST /api/v1/admin/compliance/encryption/rotate-key`.

This advances an auditor-facing key-version counter and writes an `encryption.key.rotate` audit event. To rotate the keys that wrap the Data Protection ring and saved connections, use your [managed wrapping provider](../deploy/configuration.md#managed-wrapping-keys) to rotate key material in place. The compliance counter resets on restart and the audit log keeps its durable history.

## Verify

Run `GET /api/v1/admin/compliance/dashboard` again.

```json
{ "implemented": 9, "partiallyImplemented": 4, "notImplemented": 0, "readinessPercent": 69 }
```

Residency evaluations and report exports also appear in the audit feed at `GET /api/v1/admin/observability/audit`.

## Widen the audit trail

By default the audit trail records administrative changes, sign-ins, denials, feature deletes and multi-feature edits. If your control baseline also needs every feature edit or every authenticated read, turn them on:

```bash
AuditLog__Policy__RecordSingleFeatureWrites=true   # single-feature creates and updates
AuditLog__Policy__RecordSuccessfulReads=true       # successful reads by signed-in callers
```

Reads add one audit row per authenticated request, tile requests included, so size audit storage and export for that volume. Anonymous reads are not recorded.

## Verify the audit trail

Audit rows form a numbered chain. Set `AuditLog__ChainVerification__Key` to sign it, then check it at `GET /api/v1/admin/observability/audit/verify`; the server also checks it every `AuditLog__ChainVerification__Interval`. Retention pruning records the row the chain resumes at, so a pruned log still verifies. When a signed chain does not verify, pruning removes nothing and logs a warning.

Configure `AuditLog__ChainVerification__Key` **before** running a rolling update across releases. During a rolling update with a chain key configured, correctly linked unnumbered rows written by the previous release verify cleanly. Without a chain key, an unnumbered row written after numbered rows is treated as a permanent verification break: retention pruning stops and gap attestation refuses because no chain key is configured.

After each check that passes, a server with a chain key and S3 or Azure Blob file storage publishes the signed chain head to `audit-chain/head.json` in that storage, and the next check compares the log with it. `anchorStatus` in the response says what happened:

| `anchorStatus` | Meaning |
|---|---|
| `Checked` | The log was compared with the published head. |
| `NotPublished` | No head is stored yet. Expect this only before the first check. |
| `NotConfigured` | No external anchor: the check covers only the rows in the database, so it cannot tell when the newest rows or the whole log are gone. The server warns about this at startup. |
| `Unavailable` | Storage could not be read, so only the rows were checked. |
| `Rejected` | The stored head is not signed with the current or previous chain key. The check fails. |

```bash
AuditLog__ChainVerification__AnchorEnabled=true        # default
AuditLog__ChainVerification__AnchorFolder=audit-chain  # default
AuditLog__ChainVerification__Interval=06:00:00         # default
```

The `audit-chain-integrity` health check becomes `Degraded` when no published head has been confirmed about 15 minutes after the first check was due, or when, after a head was confirmed, two attempts in a row to read or update it fail. Until the first head is confirmed, a check that could not finish is repeated after 1 minute, then after 2, 4 and so on up to the interval. Check that the server can read and write the anchor folder. A log that was changed is reported as `Unhealthy` instead.

The published head covers the rows up to the last check that passed. Rows written since then are covered only after the next check passes and publishes a new head, so a shorter interval narrows that window. The server never replaces the head with one from earlier in the chain and never deletes objects in the anchor folder, but it writes `head.json` with its own storage credentials and publishes a new one when the file is missing, so the head is only as durable as that storage: keep the anchor folder on storage with versioning or object lock, and compare it with a copy kept in an account the server cannot write. Local file storage is not used as an anchor.

## Limitations (current release)

- The control catalog is curated to controls with automated server evidence; process controls (training, change management) belong in your system security plan.
- Residency enforcement and some audit-trail features are operator-supplied or MVP-deferred — the dashboard reflects that honestly via dependency gaps rather than claiming them.
- `400` on report export means a bad `format`; `406` means the renderer was trimmed from the build (default builds ship both PDF and CSV).

## Troubleshoot

| Symptom | Fix |
|---|---|
| Controls stuck at `PartiallyImplemented` | A dependency (audit log, SSO, RBAC) is missing or unattested; the evidence rows name the gap. |
| Everything reports `NotApplicable` | `Compliance__Soc2ReadinessClaimed` / `FedRampReadinessClaimed` are still `false`. |
| Key version reset to 1 | Expected after restart — the version timeline is in-memory; reconcile against `encryption.key.rotate` audit events. |
| Residency says allowed but data left the region | The dry-run endpoint evaluates policy only; enforcement is your egress guards' job until wired and attested. |

More general failures: [Troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Post-quantum cryptography and CNSA 2.0 readiness](post-quantum-cryptography.md)
- [Production security checklist](production-checklist.md)
- [Control access to services and layers](access-control.md)
