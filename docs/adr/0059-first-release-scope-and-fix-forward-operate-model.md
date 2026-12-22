---
type: reference
title: "ADR-0059: First-release scope and fix-forward operate model"
description: "First-release scope, experimental catalog tier, and operate model (amended 2026-12-21: expand/contract + revertible deployments override 2026-11-22; Studio retired)."
---
# ADR-0059: First-release scope and fix-forward operate model

## Status

Accepted (2026-07; amended 2026-11-22 and 2026-12-21)

> **Amendment (2026-12-21):**
> - **Schema & deployment ruling (OVERRIDES 2026-11-22):** The 2026-11-22
>   forward-only / no-rollback amendment below is **superseded** by the
>   2026-12-21 founder ruling: schema changes use **two-step expand/contract**
>   (additive expand only; no drop, rename, or type narrowing in the same step)
>   and deployments **must be revertible**.
> - **Studio retired ([ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md)):**
>   §1's "AI Studio authoring" and "Console Studio" package families are
>   removed from scope; Console focuses on administration, catalog/data
>   management, publishing, jobs, and operations.
> - **Zero-LLM server posture:** References to an "AI operator surface" below
>   mean deterministic server checks and external agents — the server makes
>   **no model calls** and performs **no outbound LLM proxying**.
> - **Maturity tiers & retired items:** Collaborative map sessions (§2) are
>   retired; current maturity states live in `docs/gis/data/feature-catalog.json`
>   rather than the historical stacked update notes below.

## Context

The first platform release (the initial RC release line) needs a
single, fixed statement of **what must work and be certified** versus **what is
present in code but intentionally held back**, plus the **operate model** the
release actually ships with. Two prior artifacts frame this space but do not, on
their own, pin the release line:

- [ADR-0054](0054-evidence-based-feature-catalog.md) defines an evidence-based
  feature catalog with `maturity` tiers (`implemented` / `partial` / `deferred`
  / `planned`) and a drift-gated capability map — but has no tier for "shipped
  in the binary yet deliberately disabled and unadvertised for this release."
- ADR-0058 (capability registry — the `ICapabilityRegistry` /
  `CapabilityDescriptor` single-source-of-truth see ADR-0058) makes the registry-derived **capability manifest**
  the lever that decides what is advertised and reachable **for its route-bearing
  capabilities**, but does not itself enumerate the first-release in/out split
  (and is not the only gate — see §2 for the entitlement/UI mechanism that holds
  the rest of the disabled set off).
- The first-release strategy and cut-line document draws the
  depth cut-line and, critically, asserts a **"non-negotiable operate floor"**
  whose exit criterion is *"propose → preflight → approve → apply → **roll
  back**, without ever touching Git"* and *"failure auto-rolls-back."*

That operate floor cannot be honestly certified for the first release.
**Automatic rollback was never certified as an operate floor.** A rollback
path *is* built (approve → apply → rollback), but it is approval-gated and
disabled by default; there is no certified, health-gated *automatic* revert
that runs unattended as part of a release gate (per pre-release safe-rollout readiness reviews). Asserting an
*auto*-rollback floor we cannot prove contradicts the evidence-based posture of
ADR-0054 ("implemented with no test is structurally impossible").
Cross-environment promotion (the dev→staging→prod fleet path) is likewise built but not part of the
single-environment release and stays gated off.

We need to (a) fix the in-scope/out-of-scope line, (b) give the catalog a tier
that means "in the binary but off," and (c) replace the rollback operate floor
with the operate model we can actually stand behind: **health-gated AI
fix-forward** via the AI operator surface.

## Decision

### 1. First-release in-scope set (must work, must be certified)

The following are **in first-release scope** — they must function and must be
certified (CITE where applicable, integration/conformance-tested, and
advertised in the capability manifest):

- **AI Studio authoring** — the generate → validate → preview → publish package
  pipeline.
- **Geoprocessing / GP** — the server-canonical engine and its protocol surfaces
  (per [ADR-0057](0057-geoprocessing-capability-boundaries.md)).
- **Core server** — OGC (WMS/WFS/WCS/WMTS + OGC API), Esri GeoServices REST
  (incl. GPServer), STAC, OData, and tiles/MVT, CITE-certified.
- **Console Studio** — the `map` / `query` / `analysis` / `dashboard` / `report`
  / `app` package families.
- **SDKs** — `honua-sdk-js`, `honua-sdk-dotnet`, `honua-sdk-python`.
- **Single-environment deploy** — one deployable artifact, one origin, one
  environment.
- **Migration / interop** — live Esri REST migration, FileGDB import, Esri REST
  northbound interop (sufficient, not exhaustive parity).
- **Data formats** — GeoParquet, GeoArrow, GeoBuf, and FileGDB read/serve
  support are **supported (in-scope)** for the first release. They were never
  gated (ungated = served), so they are neither registry-flag nor
  entitlement/UI gated — they simply ship. Not experimental.
- **AI operator surface with fix-forward** — the operate model below.

### 2. Experimental/Preview + disabled set (built server-side, gated off)

The following are **built server-side and gated OFF for the first release**.
They carry their reviewed non-GA lifecycle in the feature catalog and capability
manifest, and their surfaces/endpoints are **disabled by default** — reachable
only as a **customer opt-in** (via the registry capability
flag for the route-bearing capabilities, or via edition/entitlement + Console-UI
for the rest — see the two-mechanism note below).
Present, wired, and tested in the binary, they still must not appear as available
in the manifest, `/mcp`, Studio, or Console in a default deployment. This
is a "built, gated off, customer-opt-in" posture — **not** "deferred / not
built." Each links its tracking issue:

- **Mobile** (honua-mobile) — mobile / offline SDK + field-collection foundation.
- **Forms + field collection** — `form.package` authoring and field data
  collection (server form-package endpoints + `IFieldCollectionSyncStore` /
  the `sync.offline` capability).
- **Temporal / data-versioning** — honua-io/honua-server#1166.
- **Versioned editing** — honua-io/honua-server#371.
- **Disconnected-sync conflict review** — honua-io/honua-server#1167.
- **Realtime / geofence alerting** — honua-io/honua-server#1169.
- **SIEM / investigations** — honua-io/honua-server#1168.
- **Native MAUI host + mTLS** — honua-io/honua-server#1171 (caveat: client
  certificate trust is currently in-memory).
- **Exhaustive GP/ETL node breadth + custom script/model tools** —
  honua-io/honua-server#1185 (96 built-in nodes present).
- **Cross-environment deploy / promotion** (dev→staging→prod fleet).
- **Rollback** — the approve → apply → **rollback** operate loop
  (honua-io/honua-server#133). Built, but approval-gated and flag-off; the
  shipped safety model is fix-forward (see §4). It is **not** an unattended
  auto-rollback.
- **SSO / OIDC / SAML / SCIM** — honua-io/honua-server#348 (built; issue closed).
- **Collaborative map sessions** — honua-io/honua-server#971 (session transport
  built).

These are certified-off, not absent: the code is present, wired, and tested, but
it is not certified GA for this release and is not reachable by a default
deployment. It lights up when the customer opts in.

> **Operator amendment (2026-09-04).** **Customer alerting**
> (`alerts.geofence`) ships as **Preview** in 2026.1. This supersedes #2427's GA
> claim: section 7.3 conditional GA is not pursued for this release. The
> geofence/dwell/attribute-threshold implementation, multi-channel delivery,
> second consumer, and qualification tests remain intact. Its admin routes
> (`/api/v1/admin/alerts/*`) carry `maturity: preview`; the manifest reports
> `lifecycle: preview` and `optInRequired: true`; and the routes and workers stay
> off by default behind the canonical capability opt-in and `Alerts:Enabled`.
>
> Realtime feature-streaming remains a separate opt-in Preview capability.

> **Update (#2429).** **Temporal analytics** (`temporal.filtering`,
> `temporal.extent-discovery`, `temporal.histogram`, `temporal.time-series-tiles`,
> `temporal.animation-api`)
> has been promoted out of this experimental + disabled set to **GA
> (`Implemented`)**. Time filtering, extent discovery, date-bin histograms,
> time-series tiles, and the animation-API contract now ship on the default
> surface: the `/api/v1/temporal/*` routes carry `maturity: implemented` and the
> capabilities are advertised in the manifest. The **Community/Pro edition split
> is unchanged** (filtering + extent discovery are Community; histogram,
> time-series tiles, and animation are Pro), enforced by the existing entitlement
> gates — GA does not bypass licensing. Providers that cannot translate a temporal
> predicate now fail loud (`NotSupportedException`) rather than silently returning
> unfiltered rows (hardened in #2429). The "Temporal / data-versioning" bullet
> above and the temporal entry in the two-mechanism roster below are superseded by
> this note.

> **Update (#2431).** **mTLS client-certificate validation** (`security.mtls`) has
> been promoted out of this experimental + disabled set to **GA (`Implemented`)** —
> after hardening chain
> validation and CRL/OCSP revocation (fail-closed on indeterminate revocation
> status; a distinct revoked-vs-untrusted-chain outcome). Its admin routes
> (`/api/v1/admin/security/client-certificates/*`) therefore carry
> `maturity: implemented` in the feature catalog and are advertised in the
> capability manifest, gated by the Enterprise entitlement
> `identity.mtls-client-certificate`. It remains OFF by default operationally —
> enforcement self-gates on `Authentication:ClientCertificates:Mode` (default
> `Disabled`) — but that is a runtime enablement switch, not experimental gating.
> The mTLS entry in the two-mechanism roster below is superseded by this note.

> **Update (#2958).** The #2431 GA promotion above is superseded: **mTLS
> client-certificate validation** (`security.mtls`) is DEMOTED back to **experimental**
> (release-safety follow-up) — the always-on client-certificate scheme/RBAC layer could
> 403 a fully valid bearer-token admin request (#2945). It is `maturity: experimental`
> again, gated behind `Capabilities:Experimental:security.mtls:Enabled`.

> **Update (#2430).** **Disconnected-sync / replicas** (`sync.offline`) has been promoted
> out of this experimental + disabled set to **GA (`Implemented`)**. The admin replica and
> conflict-review routes (`/api/v1/admin/services/{id}/replicas` + the conflict
> list/detail/resolution surfaces) drop their `WithCapabilityGate("sync.offline")`,
> therefore carry `maturity: implemented` in the feature catalog, and the capability is
> advertised in the manifest. It remains **Pro-edition** gated
> (`fieldops.offline-sync` entitlement) — GA does not bypass licensing. GA-hardening made
> conflict resolution a real edit rather than bookkeeping: a resolution commits the
> resolved feature state through the shared edit pipeline
> (`IReplicaConflictResolutionApplier`) instead of only recording an action; conflict
> records persist whether the client edit was applied (`client_edit_applied`) so a
> keep-server resolution restores the captured pre-conflict server state under
> last-write-wins; a new `conflictHandling=manualReview` `synchronizeReplica` extension
> withholds conflicting edits for operator review; and delete-vs-delete field-collection
> conflicts are now produced instead of being silently treated as idempotent. **Only
> `sync.offline` is promoted.** The "Disconnected-sync conflict review" bullet above and
> the **disconnected-sync / replicas** entry in the two-mechanism roster below are
> superseded by this note, as is the `sync.offline` clause of the "Forms + field
> collection" bullet — but the rest of that bullet stands: `form.package` authoring and
> field data collection (server form-package endpoints + `IFieldCollectionSyncStore`)
> stay in the entitlement/UI-gated set, and the **Mobile** bullet (honua-mobile SDK,
> field data collection client) is unchanged.

> **Amendment (2026-09-03).** The operator ruling supersedes
> this earlier GA note for release 2026.1: offline sync is Preview. Registry, catalog,
> parity, and lifecycle artifacts must report Preview; non-security parity is deferred
> to release/2026.2.

**Two mechanisms hold this set OFF — not one uniform registry flag.** The
route-bearing opt-in capabilities — **temporal** analytics/versioning
(`/api/v1/temporal/*`), **disconnected-sync / replicas**, **realtime
feature-streams**, **geofence alerting** (`/api/v1/admin/alerts/*`), and **mTLS
client-certificate validation** — are gated by the **registry capability flag**:
flipping them off in the registry drops them from the manifest, `/mcp`, Studio,
and Console at once (the single-lever behavior ADR-0058 gives the registry, over
exactly the descriptors whose routes are in the catalog's non-GA lifecycle tiers).
The remainder — **SSO/OIDC/SAML/SCIM**, **forms + field data collection**,
**mobile / offline**, **branch / versioned editing**, **SIEM / investigations**,
**cross-environment promotion**, the **rollback** operate loop, and
**collaborative map sessions** — are held OFF by **edition/entitlement checks and
Console-UI availability**, not by the registry manifest flag. Folding more of the
entitlement/UI-gated set behind the registry flag is post-first-release registry
work (see ADR-0058, "Two mechanisms hold the experimental + disabled set OFF").

**Genuinely not built (`planned`).** The only items in this space that are *not*
built are the federal smart-card auth paths — **CAC / PIV**
(honua-io/honua-server#1275 / #1273) — which are `planned`. **FIPS**
(honua-io/honua-server#1275) is **attestation-only, with no enforcement**, so it
is `planned` / caveated, not `experimental`.

### 3. Feature-catalog `experimental` tier

Extend the ADR-0054 maturity model with a fifth tier:

| tier | meaning |
|---|---|
| `implemented` | registered surface + green proving test(s) — certified, advertised |
| `partial` | shipped but incomplete; links open issue + remaining AC |
| `deferred` | intentionally not built; links the tracking issue |
| `planned` | enumerated, not yet built |
| **`experimental`** | **present in code but intentionally disabled and unadvertised for this release; gated OFF in the capability manifest** |

`experimental` differs from `deferred`: `deferred` means *not built*, whereas
`experimental` means *built (or partly built) but held back*. An
`experimental` capability MUST be gated off in the registry-derived capability
manifest, so it does not surface in the manifest, `/mcp`, Studio availability,
or Console — exactly the single-lever behavior ADR-0058 gives the registry.

This ADR **specifies** the tier and its manifest semantics; it does **not**
implement the catalog/registry change. Realization is owned by the capability
registry work — **honua-io/honua-server#2335 (Track B3)** — which gates the
deferred/experimental endpoints off the manifest. The `FeatureCatalogGenerator`
/ drift-guard changes (ADR-0054 slices) land there, not here.

### 4. Operate model: health-gated fix-forward, not auto-rollback

The first release's **shipped safety model is health-gated AI fix-forward**
(roll-forward convergence) via the AI operator surface: when a change degrades
health, the AI operator proposes and applies a *forward* corrective change that
converges the system back to a healthy state, rather than reverting to a prior
state. A rollback path **is built**, but it ships **approval-gated and disabled
by default**; it is not the shipped operate floor and is **not** an unattended
*auto*-rollback.

This **replaces** the cut-line's
"propose → preflight → approve → apply → **rollback**" operate floor and its
"failure auto-rolls-back" exit criterion.

**Rationale — automatic rollback was never certified.** No health-gated,
unattended *auto*-rollback path is tested or run in CI or exercised by any
release gate (per the release-readiness / safe-rollout audits); the built
rollback loop is approval-gated and off by default. Shipping an auto-rollback
floor we cannot prove would violate the evidence-based posture of ADR-0054.
Fix-forward is the safety model we can actually certify for a single
environment, and it is already the convergence model the merge-train / operator
surface uses elsewhere ("roll-forward-first convergence"). The built rollback
loop and cross-environment promotion therefore sit in the experimental +
disabled set (§2 — built + gated off) and can light up post-release when they
are tested and gated in.

**Amendment (2026-11-22 — superseded 2026-12-21): forward-only migrations.** _(Historical text: superseded by the 2026-12-21 founder ruling above requiring two-step expand/contract schema changes and revertible deployments.)_ This supersedes the October image-rollback floor. There is no rolling-rollback or N-1 reader compatibility contract before or after rc.2. Migrations must be idempotent and tested on an installed stack. Health-gated fix-forward remains the operate model. Recovery to an older revision requires its matching database backup unless that specific recovery has been qualified. The per-PR prior-reader gate and release rollback boundary are removed; runtime startup and contract-apply safeguards remain.

## Consequences

- **Positive.** The release has one fixed, evidence-honest in/out line. The
  capability manifest advertises only what is certified; experimental surfaces
  cannot leak into `/mcp`, Studio, or Console. The operate story stops
  asserting an uncertified rollback floor and states the safety model we can
  prove (fix-forward). ADR-0054's catalog gains the missing tier for
  "shipped-but-off."
- **Cost / risk.** Fix-forward assumes the AI operator surface can converge a
  degraded single environment; there is no automatic revert safety net, so the
  operator surface's health-gating and forward-correction quality become
  load-bearing for the release. Governance auth (SSO/OIDC, SAML/CAC/PIV/FIPS)
  being experimental means the first release does not advertise enterprise SSO —
  scope this in GTM.
- **Follow-through.** honua-io/honua-server#2335 (Track B3) must add the §2 set
  to its disabled list at `maturity: experimental`; the cut-line doc must stop
  asserting *unattended automatic* rollback as the non-negotiable floor.
  _(Amended 2026-12-21: per the founder ruling above, deployments must still be
  revertible and schema changes must use two-step expand/contract; only
  unattended automatic rollback remains uncertified.)_

## References

- [ADR-0054](0054-evidence-based-feature-catalog.md) — evidence-based feature
  catalog and maturity tiers (this ADR adds the `experimental` tier).
- [ADR-0058](0058-unified-capability-registry-single-source-of-truth.md) — capability registry (`ICapabilityRegistry` /
  `CapabilityDescriptor`), the manifest lever.
- [ADR-0057](0057-geoprocessing-capability-boundaries.md) — geoprocessing
  capability boundaries (in-scope GP).
- honua-io/honua-server#2335 — Track B3, registry-derived manifest + deferred /
  experimental capability disable.
