---
type: reference
title: "ADR-0091: One write-concurrency model across protocols"
description: "Architecture decision for one feature version token, one optional expected-version check in the core write path, and per-layer concurrency policy shared by every editing protocol."
---
# ADR-0091: One write-concurrency model across protocols

## Status

Proposed (2026-12-14). Implementation is scheduled after the 2026.1 rc.3 cut.

## Context

Honua accepts feature edits through several protocols: OGC API Features, OData, WFS-T 2.0,
the gRPC feature service and GeoServices REST `applyEdits`. Each adapter funnels into one shared
edit pipeline, but each protocol grew its own answer to concurrent writes:

- OGC API Features enforces `If-Match` and returns `412` on `PUT`, merge-`PATCH` and `DELETE`.
  OData does the same for updates and deletes. Without `If-Match`, both still guard the row
  snapshot a merge-`PATCH` was built from and return `409` when a concurrent write moves it.
- The gRPC feature service carries no caller precondition. Its adapter retries unkeyed,
  update-only batches that hit a stale row so the last writer wins. Keyed and mixed batches are
  written once and report `409` on a stale row.
- GeoServices REST `applyEdits` has no slot for a client version token. Its adapter retries
  guarded update-only batches, so updates are last-writer-wins.
- WFS-T 2.0 advertises `ImplementsLockingWFS=false`. `LockFeature` and `GetFeatureWithLock`
  return `OperationNotSupported`, and a `Transaction` that carries `lockId` or `releaseAction`
  is rejected with `InvalidParameterValue`.
- [Feature locks](../reference/collaboration/feature-locks.md) are short leases that the shared
  edit pipeline enforces on every write path, WFS-T included. With PostgreSQL they are shared
  across server tasks.

The outcome is correct per protocol but inconsistent across them. A client that switches
protocols gets a different conflict contract. The same feature has no single version token
that every surface reports and accepts. The retry that turns a stale row into last-writer-wins
lives in two adapters rather than in the shared pipeline. Honua can run as several server
instances that share state only through PostgreSQL, so any check that spans requests must live
there.

## Decision

1. **Default: last writer wins.** A write with no expected version succeeds against the current
   row on every protocol. This matches today's gRPC and GeoServices REST update behaviour. It
   changes OGC API Features and OData, whose unconditional merge-`PATCH` can return `409` today:
   under this model it re-reads, re-merges and writes instead.
2. **One feature version token.** Every feature has one opaque version token, derived in the
   core write path from the stored row. Every protocol that can expose it reports the same
   value, as an HTTP `ETag` where the protocol is HTTP-based. Protocols do not mint their own
   tokens.
3. **One optional expected-version check in the core write path.** The shared edit pipeline
   accepts an optional expected version per feature. When present, the write commits only if the
   stored token still matches. Otherwise it fails with one shared conflict outcome. Each protocol
   carries the expected version in its own native slot:

   | Protocol | Expected-version slot | Mismatch response |
   | --- | --- | --- |
   | OGC API Features, OData | `If-Match` request header | `412 Precondition Failed` |
   | gRPC feature service | an `expected_version` field on each edit | `FAILED_PRECONDITION` per edit |
   | WFS-T 2.0 | HTTP `If-Match` on `Transaction` | `OperationProcessingFailed` exception report |
   | GeoServices REST `applyEdits` | none | stays last-writer-wins |

   GeoServices REST has no slot for a version token, so it stays last-writer-wins. Honua does
   not invent a non-standard parameter for it.
4. **Per-layer concurrency policy.** Each layer has a setting with two values:
   - `lastWriterWins` (the default): the expected version is honoured when supplied and not required.
   - `requireVersion`: an update or delete without an expected version is refused with the
     shared conflict outcome. Surfaces that cannot carry a version (GeoServices REST) cannot
     update or delete on such a layer. Capabilities and the layer metadata report the
     restriction instead of failing at write time without explanation.
5. **Field-level merge for partial updates.** A partial update (merge-`PATCH`, a GeoServices
   REST or gRPC update that names a subset of attributes) writes only the fields it names.
   Under `lastWriterWins`, concurrent partial updates to different fields both survive.
   Concurrent updates to the same field resolve by last writer. This is the documented policy,
   not an accident of one adapter.
6. **Internal security-check retry stays an implementation detail.** The shared edit pipeline
   binds each write to the row state that row-level security, attribute rules and owner checks
   validated. When a concurrent writer moves that state, an unconditional write re-reads,
   re-validates and retries before it reports a conflict. Today the gRPC and GeoServices REST
   adapters each run this retry for update-only batches. It moves into the shared pipeline so
   every protocol gets it. It is not a client-visible contract. It is never reported as a
   failed client precondition.
7. **Enforced locks are PostgreSQL-backed.** Any lock that the server enforces across requests,
   whether a Honua feature lease or a future WFS `LockFeature` lock, lives in PostgreSQL
   so every server task sees it. An in-process lock store is a single-node fallback only and
   never backs a cross-task guarantee. If WFS locking is implemented, a WFS lock is a lease in
   the same store, its `lockId` is the lease credential, expiry releases it, and
   `releaseAction=ALL|SOME` maps onto releasing all or only the touched features of that lease.
   A lock is not a version: holding a lease, through `lockId` or a Honua lease claim, never
   satisfies `requireVersion`. A write under a lease still supplies an expected version when the
   layer requires one. Until WFS locking is implemented, capabilities keep
   `ImplementsLockingWFS=false`.

### Out of scope before GA

Branch versioning, long transactions, and reconcile/post workflows are out of scope before GA.
This decision covers single-version editing only.

## Consequences

- Clients get one conflict contract across protocols, expressed natively in each protocol.
- A client can read a feature through one protocol and write it through another with the same
  expected version.
- Layers that need strict optimistic concurrency can opt in. GeoServices REST editing of such
  layers is refused in a way capabilities report.
- The gRPC feature contract gains a field. This is acceptable before GA.
- The version-token derivation becomes part of the core write path, and every protocol adapter
  must stop computing its own token.

## Implementation

Follow-up issues track the work after the rc.3 cut:

- #11151: one feature version token in the core write path, reported as `ETag` by every HTTP protocol;
- #11152: the optional expected-version check and the stale-row retry in the shared edit
  pipeline, with the gRPC `expected_version` field and WFS-T `If-Match`;
- #11153: the per-layer `lastWriterWins | requireVersion` setting, with capability reporting;
- #11154: documenting and testing the field-level merge policy for partial updates on every protocol.
