---
type: reference
title: "CITE status"
description: "The authoritative snapshot of Honua's OGC CITE conformance runs."
---
# CITE Status — Authoritative Snapshot

Last reviewed: 2026-12-21
Owner: Honua Server platform

This page is the single fixed-path answer to "what is the current OGC CITE
pass rate for each protocol on `trunk`?" It exists so that number has one address.

Every row is backed by a run of the CITE Evidence Report workflow. It runs on a
nightly schedule, on `v*.*.*` release tags, for release candidates (on
`ubuntu-24.04-arm`), and on manual dispatch, and it fails if any suite
regresses. Each run uploads a `cite.json` receipt naming the server image
digest, the tested container architecture (`arm64` required for release
candidates), the source commit, every suite's counts, and documented thin-slice
scope limitations (such as WCS 2.0 `core`-only scope). Whether this page is
stale is reported in the receipt and as a warning, apart from the verdict; the
nightly refresh pull request brings it up to date.

## Current Per-Protocol Status

Every row is backed by
[CITE Evidence Report run 50797601887](https://github.com/honua-io/honua-server/actions/runs/50797601887)
and its `cite-conformance-evidence-52` bundle, built from `trunk` source commit
`26dc945154b91b6850d6f89c3b2efd4cf34d08ca` and started 2026-12-21. It reports
1162 passed, 0 failed, 0 skipped, and 0 CantTell across 15 suites
(`allPassed=true`). OGC API Features includes the complete Part 2 CRS class.
Every suite step and the bundle build passed.

These self-run OGC CITE test suite results cover the source commit above (Honua
passes the official OGC CITE test suites in CI and is not yet listed in the
official OGC compliance database); reviewing this page does not
rerun the suites against later trunk commits. The August 28 WFS 2.0 `basic`
result of 166/167 predates [the atomic multi-layer transaction repair in
#3817](https://github.com/honua-io/honua-server/pull/3817), trunk commit
`dd7d14506c27faea5ce22c338d76353c7eaa34f4`. That repair is an ancestor of
`207c709f`, whose November 20 bundle recorded 167/167 for the same profile; the
December 9 bundle records 167/167 as well.

| Suite | Profile | Passed / Total | Pass Rate | Last Evidence Run |
|---|---|---:|---:|---|
| OGC API Features 1.0 | `default` | 137 / 137 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| OGC API Tiles 1.0 | `default` | 16 / 16 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| GeoPackage 1.2 | `applicable` | 31 / 31 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| GML 3.2 | `applicable` | 17 / 17 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| KML 2.2 | `applicable` | 42 / 42 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WFS 1.0 | `basic` | 162 / 162 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WFS 1.1 | `basic` | 39 / 39 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WFS 2.0 | `basic` | 167 / 167 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WFS 2.0 Transactional | `transactional` | 25 / 25 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WCS 2.0 | `core` | 82 / 82 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WPS 2.0 | `basic-async` | 21 / 21 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WMS 1.1.1 | `default` | 127 / 127 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WMS 1.3 | `default` | 216 / 216 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| WMTS 1.0 | `default` | 60 / 60 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |
| SensorThings API 1.0 | `default` | 20 / 20 | 100% | [2026-12-21](https://github.com/honua-io/honua-server/actions/runs/50797601887) |

The WFS 2.0 transactional leg (`cite-wfs20-transactional-results`) measures
TransactionalWFS independently from the `basic` leg; LockFeature is not
advertised by this server and is not part of the profile. WMS 1.1.1 is likewise a first-class evidence leg (`cite-wms11-results`);
the runner exercises version negotiation, 1.1.1 axis order,
`WMT_MS_Capabilities`, `application/vnd.ogc.se_xml` exceptions, `X`/`Y`
GetFeatureInfo, and `application/vnd.ogc.gml` GML FeatureInfo.

## Profile Scope, In One Line Each

- **OGC API Features `default`** — Part 1 Core on the seeded fixture, plus the
  advertised Part 2 CRS class. The ETS does not cover Part 4 or the CQL2
  classes; their evidence is the building-block line below.
- **OGC API building blocks** — the exact-candidate
  `ogc-api-building-block-conformance.yml` lane runs the complete vendored CQL2,
  MVT/TMS 2.0, Maps, and Schemathesis validator set. Its artifact is evidence
  for Features Part 3 and CQL2 behavior. The runtime declares queryables,
  filter, features-filter, basic-cql2, cql2-text, cql2-json and the
  basic-spatial-functions, basic-spatial-functions-plus and spatial-functions
  classes so desktop clients can discover server-side filtering. Literal-fixture integration regressions
  and pinned GDAL/QGIS client probes supplement that lane; these are not an
  official complete-class CQL2 certification and are not folded into the ETS
  totals above.
- **OGC API Tiles `default`** — vector + raster tiles against the seeded tile
  matrix sets.
- **GeoPackage 1.2 `applicable`** — core and feature classes for Honua's
  feature-only GeoPackage export; tile/extension/RTree/WebP classes are out of
  scope because the export does not include those families.
- **GML 3.2 `applicable`** — schema, feature-component, XML Schema validation,
  generic Schematron, property-value, and surface-geometry classes for the
  polygon GML document.
- **KML 2.2 `applicable`** — Level 1 classes for the generated KML document.
- **WFS 1.0 / 1.1 / 2.0 `basic`** — read, capabilities, temporal filters,
  spatial filters, response paging, and managed stored queries for the
  advertised profile. Locking, feature versioning, and spatial joins are not
  advertised by the `basic` profile and not in scope.
- **WFS 2.0 `transactional`** — the dedicated TransactionalWFS
  conformance-class leg. Locking is not advertised by this server.
- **WCS 2.0 `core`** — official ETS core profile only, with preflight on
  `GetCapabilities`, `DescribeCoverage`, and `GetCoverage`. Thin-slice
  exclusions (XML POST/SOAP bindings, GML coverage output, WCPS/processing,
  scaling, interpolation, range subsetting, CRS extension beyond native CRS, and
  EO-WCS) are not exercised and are recorded in `cite.json`.
- **WPS 2.0 `basic-async`** — official ETS Basic and Asynchronous conformance
  classes against the canonical process/job runtime.
- **WMS 1.1.1 / 1.3 `default`** — the official ETS default profiles.
- **WMTS 1.0 `default`** — the official ETS default profile.
- **SensorThings API 1.0 `default`** — the official `ets-sta10` default profile
  against the SensorThings endpoint under `/sta`.

## OGC API surfaces without an official CITE ETS

Some OGC API standards do not (yet) have an official CITE Executable Test Suite,
so they are not part of the 1162/1162 suite count above. They are still shipped as
conformant protocol adapters and proven with targeted integration tests plus an
accurate `/conformance` declaration:

- **OGC API – Styles (Part 1)** — `/ogc/styles`. Phase 1 adapter over Honua's
  per-layer style storage (ADR-0048, issue #1388). Declares `core`,
  `mapbox-styles`, `sld-10`, `sld-11`, `style-validation`, and
  `manage-styles` (Phase 2 promoted POST-create / DELETE to full CRUD; the
  Phase 1 disclosure that POST/DELETE returned `501` no longer applies).
  MapLibre is served from canonical storage; SLD 1.0/1.1 are derived on demand.
  **Conformance status: there is no official OGC API – Styles CITE/ETS
  executable test suite yet**, so this surface is not part of the 1162/1162 count
  above and there is no external pass-rate to report. Honua's status is proven
  by internal integration tests that exercise every claimed conformance class —
  `GetConformance_ListsThePhase1ConformanceClasses` asserts all six classes are
  declared, and sibling tests cover the read path (MapLibre + derived SLD
  1.0/1.1), `/metadata`, `style-validation` (`Prefer: handling=strict`), and the
  `manage-styles` PUT/POST/DELETE lifecycle — in
  `tests/dotnet/Honua.Server.Tests/Features/Styling/OgcStylesEndpointTests.cs`.
  When the official OGC Styles ETS becomes available it will be wired in like the
  other suites and reflected here (issue #1417 item 3). The canonical `styleId`
  surface serves named styles independently of a Layer. The public Layer style
  route `/api/styles/{layerId}.json` uses the exact graph Layer ID; global
  admin `…/layers/{storageLayerId}/style` addresses the storage handle. Public
  storage-handle aliases are removed in rc.2.
  See [`docs/guides/style/style-maps.md`](guides/style/style-maps.md).

### WPS 2.0.2 evidence

WPS 2.0 Basic and Async conformance is included in the authoritative aggregate
above: 21/21 selected assertions passed, with 22/22 raw assertions passing when
the unselected Sync class is included. The ETS source is pinned to
`e2acc691440fad98d32e873a6b7237c9d759b8df`.

### SensorThings API 1.0 ETS (`ets-sta10`) vs `/sta/v1.1` Profile Disposition

The upstream `ets-sta10` suite targets OGC SensorThings API 1.0 while Honua
advertises `/sta/v1.1`. Honua records `ets-sta10` results strictly as a
**SensorThings 1.0 compatibility subset** (`certifiesTargetVersion: false` in
`scripts/conformance/cite/sta10-baseline.json`) and never relabels 1.0 ETS
passes as full SensorThings 1.1 certification:

- **What `ets-sta10` proves against `/sta/v1.1`:** Level 1 Sensing Core
  resource paths, service root discovery, collection and single-entity reads,
  and property navigation across `Things`, `Locations`, `HistoricalLocations`,
  `Datastreams`, `Sensors`, `ObservedProperties`, `Observations`, and
  `FeaturesOfInterest`; Level 2 Create/Update/Delete including deep insert and
  invalid payload rejection; and Level 3 Filtering Extension query options
  (`$count`, `$expand`, `$orderby`, `$select`, `$skip`, `$top`) — 20/20
  required assertions pass, with 2 documented upstream `ets-sta10` 1.5 defects
  covered natively by Honua integration tests.
- **What `ets-sta10` does not prove for `/sta/v1.1`:** SensorThings 1.1
  additions (`properties` objects on `Location`, `Sensor`, `ObservedProperty`,
  and `FeatureOfInterest`), `MultiDatastream`, explicit 1.1 conformance-class
  URI assertions, and MQTT push transport (out of scope unless advertised).
  Until an official SensorThings 1.1 ETS is published, 1.1-specific behavior,
  pagination (`@iot.nextLink`), and temporal observation filtering are covered
  by `Honua.Server.Tests.Features.Protocols.SensorThings.*` and the pinned
  external `FROST-Client 0.46` lane (`docker/client-compat/frost/`).

### Diagnostic Nightly ETS Lanes (Non-Release-Gating)

Developmental or newly wired conformance suites run on nightly schedules
outside PR CI and are tracked separately from the 15-suite aggregate above
until live stabilization promotes them:

- **OGC API – Maps 1.0 (`ets-ogcapi-maps10`, diagnostic nightly):** pinned to
  `opengeospatial/ets-ogcapi-maps10` commit
  `83d256077c8dc620c0945d84f44306cd6b7783a2` in
  `.github/workflows/maps10-cite-nightly.yml` (`diagnostic-only: true`).
  OGC API – Coverages 1.0 remains preview/deferred.
- **OGC API – EDR 1.0 (`ets-ogcapi-edr10`, diagnostic nightly):** pinned in
  `.github/workflows/edr10-cite-nightly.yml` (`diagnostic-only: true`).
- **GeoTIFF 1.1 (`ets-geotiff11`) and CoverageJSON 1.0 (diagnostic nightly):**
  run in `.github/workflows/geotiff11-cite-nightly.yml` and
  `.github/workflows/coveragejson-conformance-nightly.yml`; unwired runs without
  a live candidate `base_url` emit explicit `not-run` evidence and fail closed
  rather than reporting green.
