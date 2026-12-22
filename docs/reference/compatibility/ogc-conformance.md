---
type: reference
title: "OGC conformance"
description: "Honua Server currently passes 1162/1162 OGC CITE assertions across 15 suites on trunk."
resource: "honua://capability/serve.ogc-api-features"
---
# OGC conformance

Honua Server passes official OGC CITE test suites (1162/1162 assertions across 15 suites on
`trunk`, including WFS 2.0 `basic` at 167/167) in self-run CI; Honua is not yet listed in the
official OGC compliance database. The canonical per-suite pass rates and evidence-run links
live in [`docs/cite-status.md`](../../cite-status.md) — see that page for the
current numbers; they are not restated here so there is nothing for this page
to fall out of sync with.

## CITE pass rates per suite

See the "Current Per-Protocol Status" table in
[`docs/cite-status.md`](../../cite-status.md#current-per-protocol-status) for
the canonical passed/total counts and pass rate per suite, including the WFS
2.0 explicit transactional slice.

## What conformance means per protocol

- **OGC API Features** — Part 1 Core, Part 2 CRS, and Part 3 Filtering pass against
  the seeded fixture. Any spec-compliant OAPIF client (QGIS, GDAL/OGR, OpenLayers)
  can discover collections, page items, filter with CQL2, and request alternate CRSs.
- **OGC API Tiles** — vector and raster tile delivery against the seeded tile matrix
  sets; 8 Tiles conformance classes (core, tileset, tilesets-list, dataset-tilesets,
  geodata-tilesets, mvt, png, oas30), declared at `/ogc/tiles/conformance` with 5
  OGC API - Common classes (13 in total).
- **OGC API - EDR** — Preview surface in release 2026.1. Its remaining CRS,
  temporal-selection, output-format, and MULTIPOINT coordinate behavior is deferred
  to release 2027.1 and is not a GA conformance claim.
- **OGC API - 3D GeoVolumes** — Experimental and off by default. It follows the
  candidate draft OGC 22-029, which is not an adopted Standard, and no OGC compliance
  suite has been run against it. See
  [the classes it claims](../protocols/3d-tiles-and-scenes.md#geovolumes-conformance).
- **WFS 1.0 / 1.1 / 2.0** — the `basic` profile: capabilities, DescribeFeatureType,
  GetFeature, spatial/temporal filters, paging, and managed stored queries. The
  separate WFS 2.0 Transactional leg covers Transaction. LockFeature is not
  advertised (`ImplementsLockingWFS=false`) and is outside that profile, as are
  feature versioning and spatial joins. WFS 1.0/1.1
  are read-only compatibility surfaces.
- **WMS 1.1.1 / WMS 1.3 / WMTS 1.0 / WCS 2.0** — the official ETS default/core profiles:
  GetCapabilities, GetMap/GetTile/GetCoverage, and GetFeatureInfo behave as legacy
  OGC clients expect.
- **GeoPackage 1.2 / GML 3.2 / KML 2.2** — format-level conformance: exported
  documents validate against the official suites for the classes Honua's exports
  exercise (`applicable` profile; out-of-scope optional class families are explained
  per suite in [`docs/cite-status.md`](../../cite-status.md)).

Some OGC API surfaces have no official CITE executable test suite yet — Styles,
Maps, Coverages, and Records. They are shipped as conformant adapters
proven by targeted integration tests plus accurate `/conformance` declarations,
and are not part of the 1162/1162 count. OGC API Processes 1.0 does have an
official suite (`ets-ogcapi-processes10`): Honua runs it as a release gate
against each candidate image (last green run
[2026-11-21](https://github.com/honua-io/honua-server/actions/runs/44841555247)),
outside the 1162/1162 count. See the
[OGC API surfaces without an official CITE ETS](../../cite-status.md#ogc-api-surfaces-without-an-official-cite-ets)
section of the CITE status page.

## Runtime conformance endpoints

Each OGC API surface declares its implemented conformance classes at runtime:

| Surface | Endpoint |
|---|---|
| OGC API Features | `GET /ogc/features/conformance` |
| OGC API Tiles | `GET /ogc/tiles/conformance` |
| OGC API Maps | `GET /ogc/maps/conformance` |
| OGC API Processes | `GET /ogc/processes/conformance` |
| OGC API Coverages | `GET /ogc/coverages/conformance` |
| OGC API Records | `GET /ogc/records/conformance` |
| OGC API Styles | `GET /ogc/styles/conformance` |
| OGC API - 3D GeoVolumes (experimental, off by default) | `GET /ogc/geovolumes/conformance` |
| STAC API | `GET /stac/conformance` |

Five runtime OpenAPI documents carry the CITE totals in an
`x-honua-cite-compliance` vendor extension on the `info` object: `/openapi.json` and
`/ogc/{tiles,maps,processes,coverages}/openapi.json`. The Records, Styles,
3D GeoVolumes and STAC OpenAPI documents do not carry it. A build gate keeps the suite totals in those five
documents in step with the [CITE status page](../../cite-status.md). The gate does not
check the extension's `lastEvidenceRun` date or evidence run links, so read the date
and run of the current evidence from the CITE status page.

## API versioning in one paragraph

Honua exposes two separately versioned API tiers. The admin/control plane is
path-versioned (`/api/v1/...`) with a documented deprecation lifecycle and
CI-gated OpenAPI contract governance — see
[versioning and support](../versioning-and-support.md). Standards APIs (WFS, WMS,
OGC API Features, and the rest) are versioned by the underlying OGC standard;
Honua does not add its own version axis, and conformance is asserted via the CITE
pass rates above. The `Geospatial.V1` gRPC surface is a stable wire contract —
breaking changes require a new major package (`Geospatial.V2`); see the
[gRPC versioning policy](../protocols/grpc.md).

## Related

- [`docs/cite-status.md`](../../cite-status.md) — authoritative CITE snapshot (source of truth for the numbers above).
- [Supported clients](clients.md) — which clients consume these protocols, with tested versions.
- [Protocols overview](../../concepts/protocols.md) — every protocol Honua speaks.
- [CoverageJSON 1.0 conformance lane](../../internal/contributor/coveragejson-conformance.md) — nightly diagnostic lane validating live EDR responses against CoverageJSON 1.0 (`#3400`).
