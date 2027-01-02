---
type: reference
title: "Editing parity conformance"
description: "Supported editing behaviour, partial capabilities and executable conformance coverage."
---

# Editing parity conformance

This reference records each editing capability, the expected Esri behavior, the
Honua behavior, and the
supported / partial / unsupported status. The supported rows are exercised by an executable
conformance matrix so a regression fails CI.

- **Executable matrix:** `tests/dotnet/Honua.Core.Tests/Features/Edit/EditingParityConformanceMatrixTests.cs`

## Capability matrix

| Capability | Expected Esri behavior | Honua behavior | Status |
|---|---|---|---|
| Owner-based edit policy — owner match | Owner may update/delete own row | Allowed when owner field equals principal name | Supported |
| Owner-based edit policy — owner mismatch | Non-owner edit rejected | Per-edit Esri-shaped error (not 500) | Supported |
| Owner-based edit policy — admin override | Admin bypasses ownership | Admin/override role bypasses check | Supported |
| Owner-based edit policy — anonymous | Anonymous edit rejected under policy | Rejected while policy active; insert stamps owner | Supported |
| Contingent values — valid combination | Allowed combination persists | Accepted | Supported |
| Contingent values — invalid combination | Rejected before persistence | Per-edit error naming the field group | Supported |
| Contingent values — any/wildcard | `any` field accepts any value | Wildcard accepted | Supported |
| Contingent values — null / coded / range | Type-specific match | Null/code/range honored over per-field domains | Supported |
| Contingent values — partial update | Full effective row validated | Existing + changed values merged before validation | Supported |
| Contingent values — OGC API Features and gRPC edits | Same rules on every edit surface | POST, PUT, PATCH (merged row) and batch items, and gRPC `ApplyEdits` (stored row merged into partial updates), are validated before the write | Supported |
| Plugin edit hooks — OGC API Features and gRPC edits | Validators and edit hooks cannot be bypassed by protocol | Before-hooks run before the write and can reject rows; after-hooks see committed rows only and cannot fail the edit | Supported |
| Attribute rules — immediate vs batch | Immediate inline; batch deferred | Immediate rules run on each edit; batch rules are stored but not applied, and a GeoServices import names them in a warning | Partial (no batch run yet) |
| Attribute rules — triggeringEvents | Fire only on configured events | insert/update/delete gating | Supported |
| Attribute rules — exclusion | Matching edit excluded/aborted | Exclusion (inverse-of-constraint) aborts with error | Supported |
| Attribute rules — safe Arcade | Calculation/constraint Arcade | Documented safe subset + allow-list functions; unsupported routed out of scope | Partial (safe subset only; full Arcade is a non-goal) |
| VersionManagementServer — reconcile conflictDetection byObject | byObject conflict set | Object-level conflict detection; `byAttribute` is also implemented and is the default | Supported |
| VersionManagementServer — reconcile withPost | Post after clean reconcile | Supported inline via `withPost=true` as well as separate reconcile + post operations | Supported |
| VersionManagementServer — inspect/resolveConflicts shapes | Esri conflict descriptors + resolution echo | Per-object/per-field descriptors served; `conflictDetection=byAttribute` is implemented | Partial (resolution echo pending #2135) |
| Replica sync — directional sync | Bidirectional/up/down sync | Branch-versioned sync via VersionManagementServer | See branch-versioning evidence |
| applyEdits per-feature conflict codes (#2251) | Per-edit `error.code` lets clients classify failures | Stable `GeoServicesEditErrorCodes` taxonomy on the HTTP-200 envelope | Supported |

## applyEdits per-feature conflict classification (#2251)

`applyEdits` returns HTTP 200 with a per-feature `error.{code,description}` for each failed
edit. The `code` is a **stable, machine-readable classification** (`GeoServicesEditErrorCodes`)
so clients can branch deterministically rather
than guessing from the description. Codes are derived from the edit pipeline's typed outcome,
never by parsing the message.

| Code | Class | Trigger |
|---:|---|---|
| `1000` | Generic | Unclassified / fallback failure |
| `1003` | Rolled back | Sibling operation failed under `rollbackOnFailure=true` |
| `1007` | Not permitted | Owner-based edit-policy denial |
| `1011` | Object is missing | `update` or `delete` target row absent (or RLS-hidden) |
| `3001` | Invalid object id | Missing/non-numeric object id or unresolvable object-id field |
| `3002` | Update conflict (update-update) | Optimistic-concurrency / version mismatch (writer precondition failure) |
| `3003` | Locked | Feature locked by another editor/session (returned on collaborative feature-lease conflicts; see [feature locks](../collaboration/feature-locks.md)) |
| `3004` | Validation failed | Invalid attributes/geometry, attribute-rule or contingent-value violation |
| `3005` | Commit outcome unknown | Commit acknowledgement lost; caller must treat the row as possibly written |

- **Conformance test:** `tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/FeatureServer/FeatureServerApplyEditsConflictCodeTests.cs`
  exercises the classification per conflict class.

## Non-Postgres / unsupported caveats

- Branch-versioned editing (VersionManagementServer reconcile/post and named-version writes) is
  **Postgres-only** and Enterprise-gated. DuckDB, SQL Server, and MySQL/MariaDB providers are
  read/query-only and do not participate in versioned editing or reconcile.
- Attribute-rule evaluation enforces a **deliberately small, safe Arcade subset** (literals,
  field refs, arithmetic, comparisons, boolean combination, and an allow-list of pure functions
  — `Upper`, `Lower`, `Trim`, `Text`, `Concatenate`, `Round`, `Floor`, `Ceil`, `Abs`,
  `IsEmpty` — plus `+` string concatenation). Expressions outside the subset are routed out of
  scope (skipped with a logged warning), never failing the edit. Full Arcade parity is a non-goal.
  Number literals, integers and exact decimal values use base-10 arithmetic (except `+` when
  either operand is a decimal field stored as text, which currently concatenates strings); double
  fields use binary arithmetic, except in a calculation that writes a decimal field. A result with
  more digits than the decimal field's precision or scale allows, such as `10 / 3`, rejects the
  row unless the rule rounds it with `Round`.
- Attribute rules, contingent values and plugin edit hooks run on GeoServices `applyEdits`, OGC API Features and
  gRPC `ApplyEdits`. WFS-T transactions and OData writes do not run them yet.
- On OGC API Features and gRPC, calculations precede owner/editor stamps, contingent checks and
  hooks. Only calculated fields are added to a partial write; stored values read by a rule stay
  inside validation. Delete constraints read the stored row and bind the write to that snapshot.
  When attribute rules are configured, updating and deleting the same target in a batch rejects
  both rows, preventing a delete from being validated against the state before the update.
- On OGC API Features and gRPC, a hook sees the row an update produces and, on delete, the stored
  row where the request read it (every OGC delete, and gRPC deletes). When a rule or contingent-value
  failure removes rows from a gRPC call without `rollback_on_failure`, hooks number the remaining
  rows of each kind from zero, and gRPC after-hooks receive the submitted values of a partial
  update, not the merged row.
- OGC updates that preserve omitted fields and gRPC partial updates are checked against the
  complete stored snapshot, including masked attributes used only inside validation. OGC PUT
  preserves omitted protected fields while removing omitted editable fields. The writer checks
  the snapshot state token under its row lock, so a concurrent change fails the update rather
  than combining stale validations. Repeated OGC API Features or gRPC update targets in one batch are rejected
  before hooks or writes.
- An OGC API Features edit fails as a whole when one row is rejected. A gRPC `ApplyEdits` call
  with `rollback_on_failure` fails with `INVALID_ARGUMENT`; without it, only the rejected rows
  report a failure and the other rows are written. An idempotent replay returns the stored
  result and does not run the hooks again.
- Owner-based edit policy compares the row's owner field against the authenticated principal
  name; it is independent of (and composes with) AccessPolicy/RBAC write authorization, which is
  still enforced first in the shared edit pipeline.
- New owner stamps use a stable subject: `NameIdentifier`, then `sub`, then `api_key_id`, and
  only then the display name when none of those claims exist. Rows already stamped with a
  display name or key name will not match until an administrator reassigns them. Stored owner
  values are not rewritten.
- Non-admin edits that change the owner are rejected. Full replacements must retain the same
  owner; they still remove other omitted editable attributes. Administrators may reassign owners.

## Status summary

- **Supported:** owner policies (#2132), contingent values (#2133), attribute-rule depth (#2134),
  attribute rules, contingent values and plugin edit hooks on OGC API Features and gRPC edits
  (#7855), and VersionManagementServer `conflictDetection=byAttribute` and `withPost` auto-post.
  The shared edit core also prepares attribute rules, omits and stamps server-maintained
  tracking fields, and validates normalized attributes across protocol adapters. Shared receipt
  storage and replay coordination preserve each protocol's existing idempotency contract;
  OGC API Features does not gain an idempotency-key contract.
- **Partial / deferred to #2135:** VersionManagementServer `resolveConflicts` accepted-resolution echo.
