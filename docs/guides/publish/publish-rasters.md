---
type: guide
title: "Publish rasters"
description: "You'll have raster data imported into PostGIS and served through ImageServer, WCS, and OGC API Coverages in about 10 minutes."
resource: "honua://capability/raster.cloud-cog-serving"
resources:
  - "honua://capability/raster.temporal-mosaic"
---
# Publish rasters

See the [Honua vocabulary](../../concepts/domain/README.md) for the meanings of Connection, Dataset, Layer, Service, Folder, and Environment.

You'll have raster data imported into PostGIS and served through ImageServer, WCS, and OGC API Coverages in about 10 minutes. Direct cloud COG tile serving currently uses the ImageServer tile fallback only.

**Prerequisites:** A running server ([quickstart](../../get-started/quickstart.md)), admin credentials ([authentication](../secure/authentication.md)), and a target layer id in the catalog.

Honua serves rasters from two sources: rasters imported into the PostGIS raster store, and cloud-hosted COGs registered for the ImageServer tile fallback. The cloud registration does not currently share the full protocol surface of imported rasters.

> Also available in Honua Console — UI guide coming soon.

## Steps

### 1. Check supported raster formats

In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `GET /api/v1/admin/import/raster/formats`.

GeoTIFF/COG (`.tif`, `.tiff`) carry embedded georeferencing; PNG (`.png`) and JPEG (`.jpg`, `.jpeg`) require a world-file sidecar.

### 2. Import a raster into PostGIS

Run `POST /api/v1/admin/import/raster` with these form values:

| Field | Value |
| --- | --- |
| `file` | `dem.tif` |
| `layerId` | `1` |
| `name` | `City DEM 2026` |

Optional form fields: `description`, `srid` (overrides CRS detection), `acquisitionDate` (ISO 8601, used by temporal mosaic selection), `tileZoomLevels` (comma-separated integers from 0 to 24, such as `0,1,2`; ranges such as `0-2` are rejected; defaults to `0,1,2,3,4,5,6,7,8`, subject to a pre-generation cap of 128 tiles per import — zoom levels that exceed the cap are skipped, reported in the response `warnings`, and rendered on demand). For PNG/JPEG, attach the world file as another `file` value and optionally add a `.prj` sidecar. The direct PostGIS import runs synchronously and accepts at most the lower of `Limits:Imports:MaxSyncImportSize` and the fixed 50 MiB serving-process safety ceiling. Larger rasters require the durable staged-import pipeline.

Raster storage needs the `postgis_raster` extension in the server's database. On an install without it, such as the feature-only quickstart, the import returns `503` with that operator action (enable `postgis_raster`, then restart the server), and ImageServer service info, tile and export requests answer not found instead of a server error.

Every raster uploaded to the same layer must match the layer's first raster in SRID and band count; mismatches return `400` with a structured homogeneity message.

Imports into one layer run one at a time. An import that finds the layer busy for 5 seconds returns `409` with a `Retry-After` header; send it again after the running import completes. Imports into different layers do not wait for each other.

PNG and JPEG pictures draw bands 1, 2 and 3 as red, green and blue. A fourth band is drawn as transparency only when the file declares it as alpha: PNG color type RGBA, or a four-sample TIFF whose `ExtraSamples` tag is associated or unassociated alpha. Otherwise it is treated as data, such as near infrared, and the picture is opaque. The declaration is recorded at import, so if a data band was exported as alpha by mistake, correct the file (for example, `gdal_translate -colorinterp_4 undefined`) and import it again. All bands stay available to TIFF export, identify and band selection.

Four-band rasters imported before this declaration was recorded default to `fourth_band_is_alpha = false` because the original file metadata is not kept. After upgrading from an earlier release, re-import existing RGBA rasters to restore transparency in PNG pictures.

Imported rasters are stored with `EXTERNAL` TOAST storage (out-of-line and uncompressed) so tile, terrain, statistics, and export reads fetch only the pixels they need instead of detoasting and decompressing the entire raster on every request. Pre-generated zoom levels resolve as indexed `raster_tiles` lookups rather than full-raster clips; any zoom level skipped by the 128-tile per-import pre-generation cap renders on demand.

### 3. Register a cloud-hosted COG (alternative to import)

Run `POST /api/v1/admin/cloud-rasters` with this body:

```json
{
  "layerId": 101,
  "name": "ortho-2026",
  "provider": "AwsS3",
  "bucket": "my-rasters",
  "objectKey": "ortho/2026.tif"
}
```

Providers: `AwsS3` and `AzureBlob` (a matching range reader must be configured). Manage registrations with `GET /api/v1/admin/cloud-rasters?layerId=101`, `GET|DELETE /api/v1/admin/cloud-rasters/{id}`, and `POST /api/v1/admin/cloud-rasters/{id}/refresh` to re-scan metadata. ImageServer tile requests use PostGIS first and fall back to registered COGs; the fallback serves COGs in any EPSG projection, reprojecting those not stored on the EPSG:3857 WebMercatorQuad (GoogleMapsCompatible) grid ([limits and error codes](../../reference/protocols/cloud-native-formats.md#reprojected-tiles)), serves JPEG tiles for `format=jpg` (shared JPEGTables, GDAL's default, are spliced into each tile; 8-bit chunky grayscale, RGB and YCbCr only), and encodes DEFLATE/LZW/ZSTD/uncompressed chunky unsigned 8/16-bit grayscale or RGB samples as lossless PNG with nodata transparency, and is Pro-gated (`raster.cloud-cog-serving`). `exportImage` and `identify` read only COGs stored on that grid. WCS and OGC API Coverages do not read registered COGs.

Cloud COG `layerId` is the storage layer ID of the published raster, not its service layer index; a service layer index is rejected with `400`. The storage layer must resolve to one publication (its single image layer, or its only publication when it has no image layer); otherwise registration returns `404` and existing registrations stop serving.
COG is a 2026.1 GA target through the documented direct tile workflow.

## Verify

For a registered cloud COG, use the authorized [API explorer](../../reference/openapi-and-explorer.md)
to request `GET /rest/services/{serviceId}/ImageServer/tile/{level}/{row}/{col}?format=png`.
Use the published ImageServer service name and an XYZ tile covered by the source at an available
overview resolution. Check that the response is a decodable `image/png` with the expected pixels;
an HTTP 200 GeoServices error envelope does not prove delivery. Use `format=tiff` for scientific
samples and `format=jpg` for JPEG tiles. Register against a layer without imported
PostGIS tiles when verifying the cloud path, because PostGIS tiles take precedence.

For rasters imported into PostGIS, verify ImageServer export:

> Open `/rest/services/{layerId}/ImageServer/exportImage?bbox=-122.5,37.7,-122.3,37.9&f=json` in a browser.

Other protocol surfaces over the imported PostGIS raster backend:

> Open `/ogc/coverages/collections`, `/rest/services/{layerId}/ImageServer/WCS?service=WCS&request=GetCapabilities` in a browser. The WCS route needs the `Wcs` protocol enabled on the service.

```json
{"collections": [{"id": "…", …}], …}
```

## HDF5 / NetCDF

Cloud-optimized HDF5 (`.h5`, `.hdf5`) and NetCDF-4 (`.nc`, `.nc4`) sources can be registered against a layer; a refresh then scans their metadata on a GDAL worker, and answers `503` when the installation has none. Protocol serving of their pixels is not yet exposed:

Run `POST /api/v1/admin/multidim-coverages` with this body:

```json
{
  "layerId": 1,
  "name": "ghrsst-l4-daily",
  "format": "NetCdf4",
  "provider": "AwsS3",
  "bucket": "noaa-sst",
  "objectKey": "ghrsst/2026/05/18.nc4",
  "variables": ["analysed_sst", "analysis_error"]
}
```

- `provider` must be `AwsS3` or `AzureBlob`; local paths are rejected. `variables` empty means "all CF data variables".
- Manage with `GET /api/v1/admin/multidim-coverages?layerId=1`, `GET|DELETE .../multidim-coverages/{id}`.
- `POST .../multidim-coverages/{id}/refresh` enqueues a GDAL metadata scan job and returns `202` with a `statusUrl` to poll; it needs the job store and a worker able to claim the job, and returns `503` when the job store is not configured. Refresh and scan status are Pro (`raster.multidim-coverage`).
- Keep objects in a hot storage class (`STANDARD`); archive tiers time out on range reads.

## Troubleshoot

- **`'layerId' is required and must be a valid integer.`** — the multipart request is missing the `layerId` form field; rasters attach to an existing catalog layer.
- **`… imports require a world file` (400) for PNG/JPEG** — those formats need a `.pgw`, `.jgw`, `.tfw` or `.wld` world file. `srid` and a `.prj` set the CRS but do not replace the world file; add the sidecar and retry. Other import failures return `Import failed.` without internal detail.
- **Homogeneity error on upload** — the new raster's SRID or band count differs from the layer's first raster; use a separate layer or reproject/restack the source.
- **COG tiles not served from cloud** — check the registration with `GET /api/v1/admin/cloud-rasters/{id}`, confirm a range reader is configured for the provider, and verify that the object has an ETag and a supported sample layout. DEFLATE/LZW/ZSTD/uncompressed chunky unsigned 8/16-bit grayscale or RGB tiles serve as lossless PNG with nodata transparency; use `format=tiff` or `format=cog` for lossless unsigned, signed or floating-point samples with nodata and tile georeferencing; palettes and separate planes are unsupported; the default `format=png` does not transcode JPEG tiles that are served as they are stored.
- **Zoomed-out COG tiles fail with `raster_budget_exceeded`** — the file has no overview for that zoom. Build overviews, for example with `gdal_translate -of COG`, and refresh the registration. A successful metadata refresh does not certify that a source is tile-servable. Rotated, sheared and invalid ModelTransformation grids are rejected during metadata extraction.
- **Floating-point or JPEG source rejected** — TIFF floating-point predictor 3 is unsupported; prepare floating-point sources without that predictor (predictor 1). Complex or undefined TIFF SampleFormat values and malformed JPEGTables are rejected during metadata extraction; JPEG tiles other than 8-bit chunky grayscale, RGB or YCbCr are not served. Use imported rasters for these source layouts.

More help: [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Publish terrain and elevation](publish-terrain-and-elevation.md) — serve a DEM as Terrain-RGB tiles and elevation queries.
- [Publish tiles](publish-tiles.md) — tile cache operations.
- [Publish layers](publish-layers.md) — vector layer publishing.
