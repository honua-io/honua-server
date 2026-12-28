---
type: reference
title: "GeoZarr conventions profile"
description: "GeoZarr (OGC 26-050) facet mapping and diagnostic conformance cell definition for Honua Server issue #7082."
---
# GeoZarr conventions profile

Defines the scoped facet mapping and executable diagnostic CNG conformance cell for
[#7082](https://github.com/honua-io/honua-server/issues/7082), targeting the
[GeoZarr conventions](https://geozarr.org/) and
[OGC technical paper 26-050](https://docs.ogc.org/techpaper/26-050/26-050.html).

> **No compliance claim.** Honua implements the scoped GeoZarr v3 metadata
> parsing (`proj:*`, `spatial:*`, `multiscales`, `tile_matrix_set`),
> resolution-level overview selection, STAC/OGC discovery projection,
> fail-closed negative controls, and the executable `geozarr-conventions-v1`
> cell (`GEOZARR-01`–`GEOZARR-06`). Because GeoZarr conventions remain
> draft/technical-paper work and generic Zarr v3 sharding/extension
> negotiation remain out of scope, this profile stays `status: "diagnostic"`
> with `claimsConformance: false` and does not alter the frozen 24-row CNG
> evidence denominator.

## Machine-readable profile

- Manifest: `docs/gis/data/geozarr-conventions-profile.v1.json`
- Capability key: `raster.multidim-coverage`
- Profile validator: `scripts/conformance/geozarr/validate_geozarr_profile.py`
- Executable CNG cell: `scripts/conformance/cng/geozarr_conventions.py` +
  `scripts/conformance/cng/artifact-gen/GeoZarrConsumerArtifacts.cs`

## Current facet status

| Facet | Current status | Check |
|---|---|---|
| `zarr-core-format` | `partial` | `GEOZARR-01` |
| `spatial-crs-attributes` | `implemented` | `GEOZARR-02` |
| `multiscales-metadata` | `implemented` | `GEOZARR-03` |
| `tile-matrix-set` | `implemented` | `GEOZARR-04` |
| `discovery-advertising` | `implemented` | `GEOZARR-05` |
| `negative-rejection` | `implemented` | `GEOZARR-06` |

## Validation

```bash
python3 scripts/conformance/geozarr/validate_geozarr_profile.py
python3 -m unittest scripts/conformance/geozarr/test_validate_geozarr_profile.py -v
python3 -m unittest scripts/conformance/cng/test_geozarr_conventions.py -v
```

## Related issues

- `#3270` (durable Zarr registrations)
- `#6909` (dynamic tiling)
- `#3407` and `#3383`
