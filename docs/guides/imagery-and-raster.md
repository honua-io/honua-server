---
type: guide
title: "Imagery and raster: shipped state"
description: "What ships for imagery, raster and multidimensional coverage in 2026.1: the serving paths that work, the registrations that only record metadata, and what needs a worker."
resource: "honua://capability/serve.geoservices-imageserver"
---
# Imagery and raster: shipped state

This page is the 2026.1 status map for imagery, raster, and multidimensional
coverage. It distinguishes working serving paths from registrations and
optional worker paths. The detailed workflow is in
[Publish rasters](publish/publish-rasters.md).

## What works now

| Surface | Shipped behavior | Edition and deployment limits |
|---|---|---|
| PostGIS raster import | GeoTIFF/COG import; PNG/JPEG with world-file georeferencing; ImageServer, WCS, and OGC API Coverages reads | Direct import is synchronous and bounded by the lower of `Limits:Imports:MaxSyncImportSize` and 50 MiB. No staged raster import path exists yet; larger uploads are refused (`413`). |
| Cloud COG registration | S3 and Azure Blob registrations can serve range-readable COG tiles over the ImageServer tile route | Direct cloud COG serving is Pro (`raster.cloud-cog-serving`) and requires the matching range reader. JPEG tiles serve as `jpg`, with shared JPEGTables assembled into each tile; DEFLATE, LZW, ZSTD and uncompressed tiles serve as lossless PNG or single-tile GeoTIFF. Supported layouts are listed in [Cloud-native formats](../reference/protocols/cloud-native-formats.md). Unsupported codecs fail explicitly. |
| Raster protocols | ImageServer export/identify/tiles and selected analysis operations; WCS 2.0.1; OGC API Coverages; raster discovery through catalog/STAC paths | Each protocol exposes only its documented subset. WCS is not a complete implementation of every WCS extension. |
| Zarr v2 and bounded v3 layouts | Register cloud stores, read metadata and supported little-endian numeric/boolean chunks, and serve bounded subsets/tiles. V2 accepts uncompressed, zlib, or gzip chunks; v3 accepts a bytes codec followed by optional gzip. See [Zarr metadata, chunk integrity, and compatibility](../reference/protocols/cloud-native-formats.md#zarr-metadata-chunk-integrity-and-compatibility) for layout limits. | With PostgreSQL configured, registrations persist in `zarr_store_catalog` (`PostgresZarrStore`) across restarts and replicas; hosts without PostgreSQL fall back to process-local `InMemoryZarrStore`. Blosc, Zstd, sharding, CRC32C, and big-endian chunks are rejected. |
| NetCDF4/HDF5/GRIB | Register a multidimensional source; `POST /api/v1/admin/multidim-coverages/{id}/refresh` enqueues a GDAL metadata scan job and returns `202` with a `statusUrl` to poll. When a worker claims and completes the job, the scan extracts metadata and registers a derived Zarr store. | Refresh and scan status are Pro (`raster.multidim-coverage`). Registration alone does not make pixels readable. Both paths return `503` when the job store/queue is not configured; without a worker able to claim the job the scan stays `queued`, and worker failures surface as a `failed` status with an error on the status URL rather than as a synchronous error. Broader worker coverage is 2027.1 work. |

Raster sources are represented as typed catalog/storage references. Request
payloads do not need to embed an entire raster as base64. The exact source and
reader prerequisites still apply: a typed reference is not proof that a
reader for every format is installed.

## Exercise the live read paths

After importing a raster as layer `1`, open these real read routes in a browser
or select them in the [API explorer](../reference/openapi-and-explorer.md):

- `GET /rest/services/1/ImageServer/exportImage?bbox=-122.5,37.7,-122.3,37.9&f=json`
- `GET /ogc/coverages/collections`
- `GET /rest/services/1/ImageServer/WCS?service=WCS&request=GetCapabilities`
  (needs the `Wcs` protocol enabled on the service)

PostGIS-backed ImageServer exports also return raw pixel blocks of the stored
samples: `format=bsq`, `format=bip`, or `format=lerc`, and `esriImageBSQ`
through SOAP `ExportImage` (both `esriImageReturnURL` and
`esriImageReturnMimeData`). None of them quantizes samples for display:

- `bsq` holds little-endian, band-sequential samples. `bip` holds the same
  samples interleaved by pixel. Both are followed by a packed mask with the
  first pixel in the highest bit. A mask bit is valid when any band at that
  pixel has data; each band's stored NoData sample remains intact.
- `lerc` holds one lossless LERC2 blob per band, concatenated in band order.
  Each blob carries that band's own validity mask, so NoData is per band. The
  samples decode bit for bit.

Band selection, ordering, clipping, mosaicking, reprojection, and the requested
grid use the shared raster export pipeline. URL downloads retain the exporting
principal's access restriction.

Raw pixel blocks support byte, 16/32-bit integer, and 32/64-bit float rasters
with one common sample type across bands. Compression must be omitted or `None`;
`lerc` also accepts `LERC`. A `pixelType` naming the service's own pixel type
(for example `U8` on a byte service) is accepted and changes nothing. Any other
`pixelType` conversion, NoData overrides, and raw exports of multidimensional
slices are explicitly unsupported.
See the GeoServices REST export image format specification.

Admin import/registration calls require the configured admin authentication;
use the authorized [API explorer](../reference/openapi-and-explorer.md) for
`POST /api/v1/admin/import/raster`, `POST /api/v1/admin/cloud-rasters`,
`POST /api/v1/admin/zarr-stores`, and
`POST /api/v1/admin/multidim-coverages`.

## Not a 2026.1 claim

The following remain 2027.1 work:

- broader file ingestion and compression/codec coverage;
- expanded sample, depth, and multidimensional rendering combinations;
- dedicated worker topology beyond the configured GDAL job path;
- certification for additional raster clients.

Unsupported format, reprojection, interpolation, compression, and missing
worker combinations must remain explicit errors; Honua does not silently
collapse dimensions or fall back to a different provider.

## Related

- [Publish rasters](publish/publish-rasters.md)
- [Cloud-native formats](../reference/protocols/cloud-native-formats.md)
- [Terrain and elevation](publish/publish-terrain-and-elevation.md)
- [ImageServer admin operation mapping](../reference/compatibility/imageserver-admin-mapping.md)
- [GeoZarr conventions profile (proposed)](../reference/protocols/geozarr-conventions-profile.md)
