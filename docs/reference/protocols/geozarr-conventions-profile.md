---
type: reference
title: "GeoZarr conventions profile (proposed)"
description: "Proposed GeoZarr (OGC 26-050) facet mapping and conformance cell definition for Honua Server issue #7082."
---
# GeoZarr conventions profile (proposed)

Defines the scoped facet mapping and proposed CNG conformance cell for
[#7082](https://github.com/honua-io/honua-server/issues/7082), targeting the
[GeoZarr conventions](https://geozarr.org/) and
[OGC technical paper 26-050](https://docs.ogc.org/techpaper/26-050/26-050.html).

> **No compliance claim.** Honua does not currently implement GeoZarr
> conventions. This profile is `status: "proposed"` with
> `claimsConformance: false` and does not alter the frozen CNG evidence
> denominator. Status pages (`docs/cng-status.md` and
> `docs/reference/protocols/cloud-native-standards.md`) are updated only after
> a live conformance cell executes and passes against a pinned candidate.

## Machine-readable profile

- Manifest: `docs/gis/data/geozarr-conventions-profile.v1.json`
- Capability key: `raster.multidim-coverage`
- Validator: `scripts/conformance/geozarr/validate_geozarr_profile.py`

## Current gap summary

| Facet | Current status | Proposed check |
|---|---|---|
| `zarr-core-format` | `partial` | `GEOZARR-01` |
| `spatial-crs-attributes` | `not-implemented` | `GEOZARR-02` |
| `multiscales-metadata` | `not-implemented` | `GEOZARR-03` |
| `tile-matrix-set` | `not-implemented` | `GEOZARR-04` |
| `discovery-advertising` | `not-implemented` | `GEOZARR-05` |
| `negative-rejection` | `not-implemented` | `GEOZARR-06` |

## Validation

```bash
python3 scripts/conformance/geozarr/validate_geozarr_profile.py
python3 -m unittest scripts/conformance/geozarr/test_validate_geozarr_profile.py -v
```

## Related issues

- `#3270` (durable Zarr registrations)
- `#6909` (dynamic tiling)
- `#3407` and `#3383`
