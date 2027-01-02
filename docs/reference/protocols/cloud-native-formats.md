---
type: reference
title: "Cloud-native formats"
description: "Honua's support for the cloud-native geospatial format family: what each format is used for, the endpoints involved, and an honest status per format."
resource: "honua://capability/raster.cloud-cog-serving"
resources:
  - "honua://capability/raster.multidim-coverage"
  - "honua://capability/raster.cloud-storage-config"
---
# Cloud-native formats

Honua's support for the cloud-native geospatial format family: what each format is used for, the endpoints involved, and an honest status per format. Formats fall into three roles — **registered sources** (data stays in object storage, Honua serves it), **produced artifacts** (Honua generates them), and **wire formats** (query output negotiation).

## Status summary

| Format | Role | Register / produce | Serve / consume | Status |
|---|---|---|---|---|
| COG / GeoTIFF | Registered source + import | `POST /api/v1/admin/cloud-rasters` (S3/Azure, in place) or file import `POST /api/v1/admin/import/raster` | Public standalone tiles (`GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{png\|jpg\|webp}`) and ImageServer tile fallback, in any registered tile matrix set; imported GeoTIFFs use the normal raster pipeline | COG tile serving live, direct from the WebMercatorQuad grid and reprojected from any other EPSG projection |
| PMTiles | Produced artifact | Tile-operations jobs (`archive`, `publish`) — see [Publish tiles](../../guides/publish/publish-tiles.md) | `GET`/`HEAD /api/v1/tiles/pmtiles/{artifactId}` (HTTP range requests) | Serving live |
| GeoParquet | Import + wire format | File import (`.parquet`, `.geoparquet`; GeoParquet 1.0, 1.1, and 2.0 including native Parquet `GEOMETRY`) | Layer export and Exports write GeoParquet 2.0 (native `GEOMETRY`, geospatial statistics; `format=geoparquet-1.1` for older readers); FeatureServer `f=parquet` stays GeoParquet 1.1.0 (shared response formatter) | Live |
| GeoArrow | Wire format | — | FeatureServer `f=arrow` (Arrow IPC stream, shared response formatter) | Live |
| FlatGeobuf | Import + wire format | File import (`.fgb`) | FeatureServer `f=fgb` (native store output, not the shared formatter) | Live |
| Zarr | Registered source | `POST /api/v1/admin/zarr-stores` (CRUD + `/refresh`) | OGC API Coverages subsets in storage-CRS coordinates; axes without coordinates take grid indices (`ZarrCoverageService`) | Registration + serving live |
| Cloud-optimized HDF5 / NetCDF4 | Registered source | `POST /api/v1/admin/multidim-coverages` (CRUD; URL-registered, not file-imported); `/refresh` enqueues an async GDAL worker job (202 + jobId/statusUrl) | Metadata extracted + enriched, then auto-converted to Zarr and registered for OGC API Coverages serving | Registration + conversion live; pixel read via the derived Zarr (reader is build-optional) |
| GRIB (`.grib`/`.grb`/`.grb2`/`.grib2`) | Registered source | `POST /api/v1/admin/multidim-coverages` (same path as HDF5/NetCDF) | Same GDAL→Zarr conversion and OGC API Coverages serving | Registration + conversion live |

The [standards and evidence matrix](cloud-native-standards.md) records exact
format targets and qualification limits. A supported format does not imply every
encoding, cloud deployment or publication workflow has passed conformance.

## COG and cloud rasters

Register a raster that already lives in object storage — no copy, no conversion. Cloud tile serving
uses the ImageServer tile fallback:

In the authorized [API explorer](../openapi-and-explorer.md), run `POST /api/v1/admin/cloud-rasters` with `{"layerId":1,"name":"Imagery 2026","provider":"AwsS3","bucket":"my-rasters","objectKey":"imagery/2026.tif"}`.

The tile routes use the registered object after the PostGIS tile path.
`exportImage` and `identify` read only COGs stored on the EPSG:3857 WebMercatorQuad grid. WCS 2.0.1 and
OGC API Coverages do not read registered COGs. A COG stored on the EPSG:3857 WebMercatorQuad grid
serves its tiles as they are stored.
A COG in any other EPSG projection, or off that grid, is reprojected for each tile with bilinear
resampling; see [Reprojected tiles](#reprojected-tiles).

JPEG tiles serve with `format=jpg`: when the COG stores shared
JPEGTables (TIFF tag 347, GDAL's default `JPEGTABLESMODE=1`), the tables are spliced into each tile so every
response is a complete JPEG stream. 8-bit chunky grayscale, RGB and YCbCr (GDAL's default for three-band
JPEG COGs) tiles are supported; other JPEG layouts are not served. DEFLATE, LZW, ZSTD and uncompressed
chunky unsigned 8-bit grayscale or RGB samples serve as lossless PNG (`format=png`, the default) with nodata transparency. 16-bit samples are display-stretched: each `png`, `jpg` or `webp` tile maps its own valid sample range to 8 bits, with nodata transparent in PNG. For scientific data, `format=tiff` or `format=cog` preserves unsigned, signed and floating-point samples in a single-tile GeoTIFF with nodata and EPSG:3857 georeferencing. Palettes and separate planes are unsupported. The default
`format=png` does not transcode JPEG tiles that are served as they are stored; tiles that have to be reprojected are available as PNG. When an object store reader is configured, registration reads the COG
header and refuses a source no tile could serve (no EPSG code, untiled, unsupported codec, sample type,
band or JPEG layout, unreadable header) with `422` and the support-matrix code below. A tile the source does not cover returns `404`; a successful metadata refresh does not guarantee tile delivery. Workflow detail: [Publish rasters](../../guides/publish/publish-rasters.md).

TIFF floating-point predictor 3 is unsupported: prepare floating-point sources with predictor 1.
Complex or undefined TIFF SampleFormat values and malformed JPEGTables are rejected
during metadata extraction, before any tile payload can be returned as an image.

### Standalone COG tile route and support matrix

Registered COGs are also directly servable via the public standalone tile route:
`GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{png|jpg|webp}` (publication-authorized,
bounded by the unified raster admission policy, and backed by persisted IFD block-offset and ETag
metadata in `cloud_raster_catalog` so restarts serve without rescanning remote headers). An ETag
change in cloud storage invalidates the cached IFD and refreshes metadata automatically.

| Source codec | Predictor | Pixel layout | Source grid | Output formats | Unsupported behavior |
|---|---|---|---|---|---|
| `NONE`, `DEFLATE`, `LZW`, `ZSTD` | `1` or `2` | Chunky `uint8` / `uint16` 1-band (MinIsBlack/MinIsWhite) or 3-band RGB | Aligned `EPSG:3857`, requested in `WebMercatorQuad` or `GoogleMapsCompatible` | `png`, `jpg`, `webp`, `tiff`/`cog` | `501 Not Implemented` here, `415` on layer tile routes; GDAL promotion hint when a native worker is registered |
| `JPEG` (standalone or shared `JPEGTables`) | `1` | Chunky 8-bit 1-band grayscale or 3-band RGB / YCbCr | Aligned `EPSG:3857`, requested in `WebMercatorQuad` or `GoogleMapsCompatible` | `jpg` (zero-transcode pass-through) | `501 Not Implemented` here, `415` on layer tile routes; GDAL promotion hint when a native worker is registered |
| Any codec above | `1` or `2` | Chunky 1-band grayscale or 3-band RGB; 8-, 16- and 32-bit integers, 32- and 64-bit floats | Any EPSG code, or `EPSG:3857` off the grid, in any [registered tile matrix set](../configuration/tile-matrix-sets.md) | `png`, `jpg`, `webp` for unsigned 8- and 16-bit samples; `tiff`/`cog` for every sample type | `415` with `unsupported_codec` or `unsupported_sample_type` |
| Untiled TIFF, predictor `3`, planar `2`, palette, no EPSG code or geotransform, overviews compressed differently from the image, an internal mask that is not one bit per pixel or not tiled like its image, 64-bit integers | — | — | — | Not served | `422` at registration (`COG_UNSUPPORTED_CRS`, `COG_UNSUPPORTED_SAMPLE_TYPE`, …); GDAL promotion hint only when a native worker is registered |

### Reprojected tiles

A reprojected tile reads the coarsest overview that is still as detailed as the tile, so build overviews
for the zooms you want to serve, for example with `gdal_translate -of COG`. Nodata pixels stay transparent
and never blend into their neighbours, and neither do pixels hidden by the file's internal mask. The mask
is not applied to tiles that are served as they are stored, except when they are drawn with render parameters. Longitudes run from -180 to 180: rewrap a file that covers
0 to 360 before you register it. Files outside `EPSG:3857` and `EPSG:4326` use the PostGIS
projection definitions.

A tile that cannot be produced answers with a stable code, in the error format of the protocol that asked:

| Status | Code | Meaning |
|---|---|---|
| `400` | `raster_budget_exceeded` | The tile needs more source data than one tile may read. Build overviews or request a higher zoom. |
| `400` | `crs_transform_unavailable` | PostGIS cannot transform between the source projection and the tile matrix set. |
| `400` | `unsupported_tile_size` | The tile matrix set declares tiles other than 256 x 256 or 512 x 512 pixels. |
| `415` | `unsupported_codec` | The source tiles use a compression Honua does not decode. |
| `415` | `unsupported_sample_type` | The samples cannot be encoded in the requested format. Request `tiff` for signed or floating-point data. |

When several files of a layer touch the same tile, the first file with imagery there supplies the whole
tile. Merge adjacent scenes into one file to avoid gaps along their shared edge. WMS maps draw every file up to 64 tile
reads; beyond that, a layer whose files all need reprojection is drawn from its layer tiles. A file whose samples cannot
be drawn is left out of a map as long as another file has imagery there.
A tile matrix set with 512-pixel tiles can need more source tiles than the default limit of 16; raise the limit for it.

The per-tile limits are `Raster__DynamicTiling__*` in
[Environment variables](../configuration/environment-variables.md).

### Render parameters

The standalone COG tile route draws `png`, `jpg` and `webp` tiles with the query parameters below, whether the tile
is stored on the grid or reprojected. Registration still refuses a file that needs reprojection and has two bands or more than three. Without any of them a tile is served as described above. Two requests
that mean the same rendering get the same `ETag`, whichever spelling they use. Drawn tiles are sent with `Cache-Control: no-store`.

| Parameter | Meaning |
|---|---|
| `bands`, or repeated `bidx` | 1-based source bands to draw: one is grey, three are red, green and blue, and a fourth is the opacity. |
| `expression` | Band math over `b1`, `b2`, …, for example `(b4-b3)/(b4+b3)`. Separate up to four output bands with `;`. |
| `expressionJson` | The same as a JSON array, for example `["/",["-",["band",4],["band",3]],["+",["band",4],["band",3]]]`. |
| `rescale` | `min,max` of the values to spread over the display range. Repeat it to give each output band its own range. Values between two of the 256 display levels take the lower one. |
| `colormapName` or `colormap_name` | A colormap id for a single output band. |
| `colormap` | Your own colours for a single output band: `{"1":[255,0,0],"2":[0,0,255,128]}` or intervals `[[[0,10],[255,0,0,255]]]`. |
| `nodata` | The value to treat as missing, in place of the one the file declares. |
| `resampling` | `nearest` (default) or `bilinear`. Blended samples of whole-number files are rounded to whole numbers. |
| `returnMask` or `return_mask` | `false` draws missing pixels opaque black. The default leaves them transparent. |

`GET /api/v1/raster/colormaps` lists the colormap ids, and `GET /api/v1/raster/colormaps/{colormapId}` returns the 256
colours of one. Every sampled colormap also has a reversed form ending in `_r`. Both routes are public, because they return
the same reference data to everyone. Sources and licences of the colours are in
[THIRD-PARTY-NOTICES.md](https://github.com/honua-io/honua-server/blob/trunk/THIRD-PARTY-NOTICES.md).

A colormap given in `colormap` is matched to the sample values, or to the rescaled values when `rescale` is present.
Values it does not list are transparent. An interval includes its lower bound and excludes its upper bound.
An expression that divides by zero, or names a band that is missing at a pixel, leaves the pixel transparent.
In a file whose zero means white, `rescale`, `colormap`, `colormapName` and `expression` work on the stored numbers. JPEG tiles have no opacity, so transparent pixels are black.
Web Mercator tiles that have to be blended, reprojected or masked are 512 pixels wide when the file's own tiles are, and 256 otherwise.

A request that cannot be drawn answers `400` with one of these codes. An expression that cannot be read also has
`position` (the character offset in `expression`) or `jsonPointer` (the entry in `expressionJson`; empty for the whole expression).

| Code | Meaning |
|---|---|
| `invalid_parameter` | A value cannot be read, a band does not exist, or a colormap id is unknown. |
| `conflicting_parameter` | Two parameters ask for different things. The message names both. |
| `expression_invalid` | The expression is malformed, names no band, or exceeds a limit: 512 characters, 128 nodes, 16 levels, 16 bands or 4 output bands. |
| `band_count_unsupported` | The rendering gives a number of output bands an image cannot hold, or a colormap has more than one band to colour. |
| `rescale_required` | The samples are not 8-bit, come from an expression, or are not grey or RGB colours (a palette, CMYK or uncompressed YCbCr), so `rescale` has to say which values to show. |
| `unsupported_parameter` | The parameter, or the requested output format, is not supported for rendering. |

Imported rasters can be deleted (`DELETE /api/v1/admin/import/raster/{rasterId}`) and have their descriptive metadata updated (`PATCH /api/v1/admin/import/raster/{rasterId}` — `name`/`description`/`acquisitionDate`); cloud-registered COGs use `DELETE /api/v1/admin/cloud-rasters/{id}`. These admin operations are the canonical equivalents of GeoServices REST ImageServer's `deleteRasters`/`updateRaster` — see the [ImageServer admin-op mapping](../compatibility/imageserver-admin-mapping.md).

Cloud COG `layerId` is the storage layer ID of the published raster, not its service layer index; a service layer index is rejected with `400`.
The storage layer must resolve to one publication (its single image layer, or its only publication when it has no image layer); otherwise registration returns `404` and existing registrations stop serving.
COG is a 2026.1 GA target through the documented direct tile workflow.
Separately, the COG artifact publication service requests `RasterFormat.COG` from
the raster store, publishes the result to file storage, and exposes authorized
GET/HEAD range access. Published-file layout and deployed delivery need their own
independent evidence; the tile-transcode conformance cell does not cover them.
COG export requires a writable native GDAL COG driver on the actual database connection;
an unavailable driver fails explicitly, without substituting GeoTIFF bytes. Empty canvases
use the same COG creation options as populated exports, including internal overviews.
Real PostGIS publication regressions cover a 1024×1024 all-nodata raster, stored-byte
GET/HEAD/range fidelity and unavailable-driver failure. Independent strict rio-cogeo
validation and Rasterio window reads qualify those fixture bytes; deployed HTTPS,
CORS and cloud transfer behavior require separate deployment evidence.

Optional per-raster **sensor metadata** (sensor name, camera model, interior/exterior orientation, RPC, DEM source) can be modeled in the `raster_sensor_metadata` companion table. When present it powers ImageServer DEM-backed height mensuration, orientation-ranked `find`, and RPC image-coordinate-system `project` warps; plain rasters with no sensor metadata serve normally and those features degrade gracefully.

## PMTiles

Tile-operations jobs can `archive` a layer's tiles into a single PMTiles file and `publish` it; the artifact is served with HTTP range support at `/api/v1/tiles/pmtiles/{artifactId}`, which makes it suitable for CDN fronting or serverless map hosting. Workflow detail and URL strategies: [Publish tiles](../../guides/publish/publish-tiles.md#pmtiles).

## Analytics wire formats

FeatureServer `f=parquet`, `f=arrow`, and `f=fgb` are query formats on the shared
FeatureServer output path. `f=parquet` (GeoParquet 1.1.0) and `f=arrow` (Arrow IPC
stream) are encoded by the shared response formatters from the canonical feature
stream, so they are not limited to one database provider. `f=fgb` is not encoded
by that formatter. FeatureServer serves it only when the resolved reader implements
native FlatGeobuf output. That implementation is the PostgreSQL/PostGIS feature
stores. Other providers, including Amazon Redshift, Snowflake, and Databricks, do
not, and `f=fgb` is rejected for those layers.

Verified coverage:

- GeoParquet and GeoArrow formatter tests encode payloads with no database provider.
- On the PostgreSQL/PostGIS integration host, FeatureServer query tests cover
  successful `f=parquet` and `f=fgb`, and the `f=arrow` rejection for `returnM=true`.
  MapServer query tests on that host cover successful `f=parquet` and `f=arrow`.
- Amazon Redshift, Snowflake, and Databricks have no `f=parquet`, `f=arrow`, or
  `f=fgb` tests. Their nightly lane, when credentials are configured, checks live
  query only.

Native provider exports (for example MVT) remain provider-specific. See [Export data](../../guides/query-analyze/export-data.md)
and the [data formats matrix](../data-formats.md).

## Zarr and multidimensional coverages (HDF5/NetCDF/GRIB)

NetCDF4, HDF5, and GRIB sources are registered via `POST /api/v1/admin/multidim-coverages` (URL-registered, not file-imported). Calling `/api/v1/admin/multidim-coverages/{id}/refresh` enqueues an async GDAL worker job (returns `202` with a `jobId`/`statusUrl`) that runs `gdalmdiminfo` + `gdalinfo` to extract and enrich structure and metadata — variables, dimensions, chunk layout, compression, CF attributes, nodata, spatial extent, cell resolution, and CF-decoded temporal/vertical bounds (best-effort, tolerant of missing fields) — and `gdalmdimtranslate -of Zarr` to convert the source to a derived Zarr written beside it in cloud storage. The derived Zarr is then registered as a sibling coverage and served through the existing Zarr coverage path (`ZarrCoverageService`) over **OGC API Coverages** (`GetCoverage`, including `datetime` temporal subsetting and coordinate-valued `subset=<axis>(...)` on declared additional vertical/elevation/named axes). The reader remains optional per build (`MultidimensionalCoverage` reader); when the feature is disabled, `/refresh` returns `501`. The end-to-end pixel read path runs against cloud object storage and the GDAL worker (`ubuntu-full` image for the NetCDF/HDF5/GRIB drivers). Per-slice multidimensional point sampling on GeoServices ImageServer `identify` and `getSamples` is supported through the bounded canonical point-slice reader. ImageServer `exportImage` also reads a coordinate-selected 2D window through the canonical Zarr subset planner and managed PNG renderer for the native-CRS grayscale PNG combination (`RSP_NearestNeighbor`); unsupported format, reprojection, interpolation, and raster-function combinations are rejected explicitly. Classic WCS `GetCoverage` uses the same bounded native-CRS PNG slice reader for single coordinate selections on registered additional axes. Layers without a readable Zarr store remain metadata-only and return an explicit `OperationNotSupported` response rather than sampling the dimension-collapsed raster.

Conversion can copy the source to worker scratch storage during metadata fallback;
it is not a guarantee of source-native bounded HDF5/NetCDF access. The optional
rehearsal in [CNG status](../../cng-status.md) is engineering evidence only.

With PostgreSQL configured, Zarr registrations (including derived Zarr stores) persist in
`zarr_store_catalog` and survive restarts; they are never written to the COG-only
`cloud_raster_catalog`. The multidimensional catalog holds only the HDF5/NetCDF/GRIB source
object and the Zarr catalog holds only the derived Zarr root, so
`/api/v1/admin/multidim-coverages` and `/api/v1/admin/zarr-stores` never list the same root.
`POST /api/v1/admin/zarr-stores/{id}/refresh` records the provider version of the root metadata
(`zarr.json` for v3, `.zmetadata` for consolidated v2, or a combined digest of `.zgroup`, root
`.zattrs`, and each discovered array's `.zarray` and `.zattrs` for unconsolidated v2); when it
changes, the cached metadata is dropped before the rescan so a rewritten root is never served
from the previous scan. Vertical axes that the refreshed files omit are retained while the array
dimensions still match, including on a retry after a failed scan. Source georeferencing and time
are retained the same way, but only for a derived Zarr whose metadata was enriched from its
HDF5/NetCDF/GRIB source; any other store always follows its own files. A time axis that the files
declare or hold as a coordinate array is never replaced by an earlier time extent, even when readers
cannot index it (irregular, descending, non-Gregorian, or not decoded, as in a v3 store). Derived stores scanned before this rule was added are recognized after the
next `/api/v1/admin/multidim-coverages/{id}/refresh`.

### Public multidimensional scan document and derived serving links

Read-authorized (non-admin) clients can retrieve the versioned multidimensional scan document
(`honua.multidim-scan/v1`) for a layer via `GET /api/v1/datacubes/{layerId}/scan` (optional
`?coverageId={id}`). The route enforces layer/tenant query authorization (`LayerIndexPublicationAuthorizer`)
before touching the catalog and intentionally omits all storage locations (`provider`, `bucket`,
`objectKey`, `rootPath`, signed URLs, or credentials).

The document exposes:

- **Groups and variables:** nested group hierarchy (`groups`) with paths, dimensions, and child groups,
  plus data variables (`variables`) with group path, full name, data type, dimensions/axis roles,
  chunk layout, compression, units, CF names, and fill value.
- **Conventions:** declared `Conventions` / CF version, CRS authority/code/name/grid-mapping/WKT summary,
  temporal units/calendar, and vertical units/positive direction.
- **Typed omissions:** explicit `omissions` entries (`code`, `category`, `target`, `reason`) whenever
  CRS, extent, Y-axis orientation, conventions, chunk layout, calendar compatibility, auxiliary non-scalar
  variables, or derived Zarr serving links are unavailable.
- **Derived Zarr version and serving links:** `derivedLinks` identifies the derived Zarr store by its
  recorded `zarrStoreId` (rather than matching descriptions) alongside a deterministic content-based
  `zarrVersion` that stays stable across refreshes when content is unchanged and advances cleanly when
  content changes, plus explicit URLs/templates for Zarr tiles, Zarr window planning, OGC API Coverages,
  WCS, and ImageServer.
- **Stable problem codes:** unsupported conventions (`HONUA-COV-MULTIDIM-UNSUPPORTED-CONVENTION`),
  unsupported structures (`HONUA-COV-MULTIDIM-UNSUPPORTED-STRUCTURE`), unsupported data types
  (`HONUA-COV-MULTIDIM-UNSUPPORTED-DATATYPE`), unrecognized formats (`HONUA-COV-MULTIDIM-UNRECOGNIZED-FORMAT`),
  timeouts (`HONUA-COV-MULTIDIM-SCAN-TIMEOUT`), and derived Zarr matrix rejections (`zarr.*.unsupported`
  reason codes) surface as machine-readable RFC 7807 `ProblemDetails` `code` values without leaking
  internal paths or raw exceptions.

The Zarr reader (`ZarrMetadataExtractor`/`ZarrSubsetReader`) reads both **Zarr v2** (`.zgroup`/`.zarray`/`.zattrs`) and **Zarr v3** (`zarr.json`, `node_type` group/array). For v3 it normalizes the `data_type` name (e.g. `float32` → numpy `<f4`), reads the `c/`-prefixed default chunk-key encoding (or the `v2` dotted encoding), and gates the codec pipeline — uncompressed and `gzip`-coded little-endian chunks are supported; `blosc`, `zstd`, sharding, `crc32c`, and big-endian are rejected cleanly.

CF packing is applied on read: an array with `scale_factor` and/or `add_offset` is served as `float64` physical values (`stored * scale_factor + add_offset`) by every read path, its stored fill value becomes NaN, and its schema, pixel type and statistics describe the physical values. A factor that is not a finite number, or a zero `scale_factor`, rejects the store.

For a store without Honua root attributes, the scan reads the axes from the CF coordinate variables. A time axis is usable only when its steps are even and ascending and its `calendar` is `standard`, `gregorian` or `proleptic_gregorian`. The scan gives any other time axis, such as one with a step per month, no time extent, and requests for a time on it are refused. Derived Zarr stores apply the same rule when copying source temporal metadata. ImageServer `multidimensionalInfo` and `slices` advertise the stored time instants captured during the scan without synthesizing evenly spaced values; refresh a coverage scanned before stored instants were recorded to populate its time slices. Refresh a store that was registered before to apply this rule. Point reads accept longitudes from -180 to 180 and from 0 to 360, whichever range the store uses.

### Zarr metadata, chunk integrity, and compatibility

The [executable Zarr support contract](zarr-support.md) publishes supported dtype,
endianness, order, chunk-key and codec combinations as versioned JSON.

The supported reader validates mandatory metadata at each discovered node against the [Zarr v2 specification](https://zarr-specs.readthedocs.io/en/latest/v2/v2.0.html) and [v3 core specification](https://zarr-specs.readthedocs.io/en/latest/v3/core/index.html). V2 array extension fields remain ignorable; v2 groups reject extra fields. V3 unknown required extensions are rejected, while explicitly ignorable extensions still need valid extension metadata. Built-in v3 data types use string identifiers. Supported v3.1 shorthands include `bytes` for one-byte numeric/boolean samples and `default`/`v2` chunk-key encodings; multi-byte samples require an explicit little-endian bytes configuration. The supported v3 pipeline remains one bytes codec followed by at most one gzip codec. Other codecs, general v3 hierarchy discovery, consolidated-only v3 discovery, scalar arrays, and empty coverage dimensions remain explicitly unsupported.

Missing chunks preserve boolean, signed/unsigned integer, and floating-point fills in the binary subset buffer, including exact 64-bit integers and hexadecimal floating-point bits. Numeric floating fills follow IEEE round-half-to-even. Existing empty objects are not treated as missing chunks. Uncompressed chunks must match their full declared chunk shape, including edge padding. Zlib and gzip reads validate complete streams and checksums; gzip also validates optional header CRCs, member sizes, and concatenated members. Truncation, excess decoded samples, and trailing junk fail explicitly. Previously accepted malformed metadata or inconsistent chunks must be corrected before they can be served.

Resource limits remain 4,096 requested chunks, 256 MiB of output and per decoded chunk, 257 MiB per compressed chunk, and eight concurrent chunk reads. Gzip decoding additionally permits at most 4,096 members per chunk, with cancellation checked during bounded decoding/checksum/fill work. These are serving resource limits. Binary subsets retain source dtype precision; point sampling and rendering still use doubles, and numeric schema metadata omits fill sentinels that cannot be represented exactly as finite doubles.

Registered Zarr coverages can also be rendered as PNG map tiles via `GET /api/v1/datacubes/{layerId}/tiles/{tileMatrixSetId}/{z}/{x}/{y}` (optional `variable`, `datetime`, and `elevation` grid-index query parameters). This is a read-only serving surface that does not advertise an OGC tiles conformance class. The tile bbox is mapped to a half-open grid-index window of at most 4 MiB of decoded samples. Tiles with `resampling=bilinear` also read one extra cell on each side, so that neighbouring tiles meet without a visible edge. The extra cells do not count toward the 4 MiB. They are left out, and the tile is rendered from its own cells only, when the whole read would exceed 8 MiB, 4,096 chunks, or the synchronous raster budgets under `Limits:Raster` (by default 256 chunks and 128 MiB of chunk data). The time and vertical axes are resolved through the shared CF axis indexers, the bounded slice is read through the Zarr subset pipeline, and the dtype buffer is colour-mapped and encoded by the managed AOT-safe PNG encoder. Temporal parsing uses the neutral Core-level `Iso8601TemporalIntervalParser` so the datacube tile path takes no dependency on any OGC protocol family. The tile gridset CRS must match the coverage storage CRS today; cross-CRS reprojection of the tile window is a follow-up.

## Related

- [Data formats matrix](../data-formats.md) — full import/export format support
- [STAC](stac.md) — catalog discovery for these assets
- [OGC APIs](ogc-apis.md) — coverage routes for imported rasters
- [Zarr tile plan and explain contract v1](../../internal/ci/zarr-tile-plan-explain.md) — the plan routes that name the store, chunks and bytes a tile or window request reads
