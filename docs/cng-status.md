# Cloud-Native-Geospatial (CNG) Conformance — Status

Last reviewed: 2026-11-21 (current receipt, routes and historical blockers)
Owner: Honua Server platform

This page records how honua's **produced** cloud-native-geospatial artifacts are
validated with pinned validators and independent clients, and which capabilities
remain unverified or outside the lane. See the [standards and support matrix](reference/protocols/cloud-native-standards.md)
for specification versions, implementation boundaries and follow-up work. The functional lane lives at
[`.github/workflows/cng-conformance.yml`](../.github/workflows/cng-conformance.yml),
the runner at [`scripts/conformance/cng/run-cng-conformance.sh`](../scripts/conformance/cng/run-cng-conformance.sh),
the store-backed seed/compose under [`docker/cng/`](../docker/cng/), and the
artifact generator under
[`scripts/conformance/cng/artifact-gen/`](../scripts/conformance/cng/artifact-gen/).

## Additional bounded engineering receipts

The [2026-10-28 PMTiles client replay](https://github.com/honua-io/honua-server/blob/213e7ef3bf243fddf30c06a4cdb4cac737b9bfc8/docs/internal/evidence/cng-pmtiles-client-2026-10-28/README.md)
and [multidimensional worker replay](https://github.com/honua-io/honua-server/blob/213e7ef3bf243fddf30c06a4cdb4cac737b9bfc8/docs/internal/evidence/cng-multidim-diagnostic-2026-10-28/README.md)
retain exact producer/serving sources, diagnostic image identities, canonical-client readbacks and
small artifact bundles. These engineering receipts do not change the frozen campaign denominator
or establish current-trunk, published-production, real-cloud or complete standards qualification.

## Current evidence status

Source review baseline: `99c422646c4cd246a73e9b65efd00e9e36724587`.
Implementation, a passing local regression, and release qualification are separate
claims. This page does **not** assert blanket cloud-native format compliance.

The most recent receipt inspected in this review is `cng-conformance` run
[44778578696](https://github.com/honua-io/honua-server/actions/runs/44778578696)
(2026-11-20, candidate source `de512e8123`, image
`sha256:1eb5a482778bc8aeb349f4a32732580534e3b5b0067bbcc0060e9159bf07ed6b`), dispatched
by the honua-release nightly certification. Both jobs passed. Its `cell_receipt` reports **24 governed cells, 22 executed, 13
passing, no failures and 11 explicit gaps**. The 13 passing cells are GeoParquet
(PyArrow, GeoPandas, GDAL), FlatGeobuf (Pyogrio, GeoPandas, GDAL, flatgeobuf-js), PMTiles
(pmtiles archive read, browser viewer), COG (Rasterio, rio-cogeo, GDAL) and the Zarr
subset transcode (xarray). The two cells that did not execute are
`3d-tiles/browser-render/CesiumJS` and `pmtiles/producer-validate/Tippecanoe`. The
other nine gaps are HDF5/NetCDF and shared-input Zarr cells whose fixtures pass
their canonical clients but are not bound to a Honua registration. A green job is
not a claim that every cell passed, so read `cell_receipt` before you cite a cell.

The earlier scheduled run
[39586437522](https://github.com/honua-io/honua-server/actions/runs/39586437522)
(2026-10-21, source `e46c9546`) failed during stack setup, and
[40447212415](https://github.com/honua-io/honua-server/actions/runs/40447212415)
was a validator self-test run with the functional lane skipped. Neither is format
conformance evidence.

The setup failure involved Buildx Bake reading build-secret files outside its
allowed filesystem context. The runner now supplies BuildKit environment secrets
and stops on failed build, startup or seed commands. GDAL FlatGeobuf validation
now reads every feature and reconciles the decoded count, replacing summary-only
inspection. A corruption regression is configured to require the lane's pinned GDAL.
Run 44778578696 above is the first full lane execution after these repairs (22 of 24
cells ran); it is a dispatched run, not a cut-candidate qualification. No candidate
pins, row denominator, validator versions or release gates are changed by the audit.

## Certification receipts

A nightly certification dispatch may pass a governed requirements context
(`honua.protocol-producer-context/v1`) with its dispatch id. The validator admits
it before any cell runs: the context must name this exact candidate and producer
source, and every row must match the lane's own assignment for its cell, so only
`maturity` and `required_tier` come from the governed input. An unknown, altered
or duplicated row stops the run. Each executed cell the context names then carries
a `honua.certification-evidence-receipt/v2` receipt binding that context, the
candidate, the cut time and the dispatched run, and its `evidence_digest` is the
receipt's own digest. A run without a context keeps `evidence_receipt` null, and
certification consumers reject such rows.

## Gated formats

The lane fails CI if any validator exits non-zero against honua's real output.

| Format | honua surface | How it is produced for the lane | Canonical validator | Gate |
|---|---|---|---|---|
| **GeoParquet 1.1.0** | FeatureServer / MapServer `f=parquet` | Fetched live from the store-backed `cng` FeatureServer (`f=parquet`); emits a GeoParquet 1.1 `covering.bbox` column for spatial pruning | [`gpq validate`](https://github.com/planetlabs/gpq) | hard |
| **FlatGeobuf** | FeatureServer `f=fgb` | Fetched live from the `cng` FeatureServer (`f=fgb`) | GDAL `ogrinfo -json -al -features` with buffer verification and decoded-count checks | hard |
| **PMTiles v3** | `GET /api/v1/tiles/pmtiles/{artifactId}` | Generated by driving honua's `PMTilesWriter` | [`pmtiles verify`](https://github.com/protomaps/go-pmtiles) | hard |
| **3D Tiles 1.1** | `/scenes/.../tileset.json` (+ GLB content) | Generated by driving honua's `TilesetDocumentWriter` + `GeometryTileBuilder` | [`3d-tiles-validator`](https://github.com/CesiumGS/3d-tiles-validator), which chains the Khronos [`gltf-validator`](https://github.com/KhronosGroup/glTF-Validator) | hard |
| **COG tile transcode** | ImageServer `/tile/{level}/{row}/{col}` and classic OGC raster tiles (`CogTileResolver`) | `artifact-gen` drives `CogMetadataExtractor` + `TileDecompressor` + `CogTiffTileEncoder` over the canonical Web Mercator COG using HTTP range reads | `rasterio` window read against the fixture's declared sample formula, `rio-cogeo cog_validate(strict=True)`, `gdalinfo` | hard |
| **Zarr subset decode** | OGC Coverages / Zarr tile read (`ZarrSubsetReader`) | `artifact-gen` drives `ZarrMetadataExtractor` + `ZarrSubsetReader` over the canonical store using HTTP range reads | `numpy` against the declared formula, `xarray`'s own slice of the same store, and the CF coordinate axes | hard |

### Store-backed exports

GeoParquet and GeoArrow use managed formatters over the shared query result;
they do not require a PostGIS-native encoder. FlatGeobuf export requires the
PostGIS capability, including storage-mapped readers. The former marker-interface
blocker is historical ([#1938](https://github.com/honua-io/honua-server/issues/1938)).

The lane seeds an additive, store-backed `cng` FeatureServer
(`docker/cng/seed.sql`, layer 1000 over the `features` table). Non-200 exports,
malformed output and failed independent reads fail the lane. GDAL's former
summary-only check did not decode payloads; other existing Pyogrio, GeoPandas and
JavaScript clients already performed full reads.

## Carve-outs (intentionally NOT gated)

These boundaries describe the default lane, not an absence of every related
Server implementation:

- **Published COG artifacts** — `CogArtifactService` exports `RasterFormat.COG`,
  publishes it to file storage, and serves an authorized range-readable artifact.
  The default lane validates a reader-driven tile transcode, not that publication
  workflow. Endpoint tests using fake TIFF bytes prove transport/policy behavior,
  not COG file layout. Real published output still needs independent validation.
- **Zarr / GeoZarr** — the default lane validates a decoded subset from Honua's
  supported Zarr reader and executes the diagnostic `geozarr-conventions-v1` cell
  (`GEOZARR-01`–`GEOZARR-06`, `scripts/conformance/cng/geozarr_conventions.py` +
  `GeoZarrConsumerArtifacts`) against pinned v3 multiscale and fail-closed
  negative fixtures. Optional worker-derived stores have the separate engineering
  rehearsal below. GeoZarr remains draft/technical-paper work
  (`claims_conformance=false`, outside the frozen 24-row CNG denominator).
- **COPC** — worker-assisted ingestion/transcoding exists; native COPC spatial
  range access and COPC production are not qualified by this lane.
- **HDF5 / netCDF** — the default `canonical.nc` is written by xarray and remains
  input-only evidence. The optional worker converts a registered source to Zarr;
  this is not a native HDF5/NetCDF partial-read qualification.

### What the canonical-artifact validator can and cannot claim (honua-server#4398)

`scripts/conformance/cng/validate-canonical-artifacts.py` reads a wider artifact
set than the native producer checks above, and **not all of it has Honua code in the
producing loop**. This distinction is what decides whether a cell can be cited as
evidence for a Honua cloud-native claim, so it is now recorded in the fragment
itself rather than only in this page:

| Artifact | Producer | `honua_in_loop` |
|---|---|---|
| `cng.parquet` | live server, `f=parquet` | `true` |
| `cng.fgb` | live server, `f=fgb` | `true` |
| `honua.pmtiles`, `3dtiles/` | `artifact-gen` driving Honua's writers | `true` |
| `honua.cog.tif` | `artifact-gen` driving `CogMetadataExtractor` + `CogTiffTileEncoder` | `true` |
| Zarr subset in `honua-consumer-evidence.json` | `artifact-gen` driving `ZarrSubsetReader` | `true` |
| `geozarr-consumer-evidence.json` (`geozarr-conventions-v1` diagnostic cell) | `artifact-gen` driving `GeoZarrMetadataParser` + `GeoZarrMultiscaleResolver` + `GeoZarrDiscoveryProjection` | `true`, diagnostic (`claims_conformance=false`) |
| `canonical.webmercator.cog.tif` | `rio_cogeo.cog_translate` | **input, not evidence** |
| `canonical.zarr` (shared-input store cells) | `xarray.to_zarr` | **`false`** |
| `honua-derived.zarr` (opt-in `zarr/array-read` and `fsspec/store-read` only) | source-matched worker conversion with verified registration/output receipt | `true`, engineering only |
| `canonical.nc` | `xarray.to_netcdf` | **`false`** |

The `false` rows are Python validating Python's own output. The validator refuses
them a `pass` **structurally** (`ARTIFACT_PRODUCERS` /
`ARTIFACT_PRODUCER_OVERRIDES` -> `_apply_producer_attribution`), so no future
change to a validator body can turn them green and no consumer of
`protocol-certification-fragment.json` can mistake them for Honua evidence.
Attribution is recorded per **cell** (`surface/operation/client`), not per surface,
because the Zarr surface is mixed: shared-input cells stay third-party, the
`subset-transcode` cell exercises Honua's reader, and only the specifically bound
executions below can attribute worker-derived output to Honua.

### Optional worker-derived Zarr engineering rehearsal

`cng-conformance.yml` accepts `derived_zarr_rehearsal=true` only with an exact
published server image input. Supported registration/refresh/status endpoints
bind an unchanged NetCDF input to an isolated, source-matched worker job and its
server-materialized Zarr registration. The receipt retains the runner-local
worker identity, source/job/registration binding and hashes of the actual output.

The `zarr / array-read / zarr` client reads the derived array. The separate
`zarr / store-read / fsspec` client uses pinned `HTTPFileSystem.cat_file` to read
12 explicit objects: consolidated metadata, eight chunks intersecting the existing
`[1:3, 2:6, 4:12]` slice, and the three coordinate objects. Every response body must
match the archived worker output. All 128 values in those chunks are compared with
the fixed formula and original input, and all coordinate values are compared with
the original axes. This is explicit object-store reading, not store listing,
full-array computation or CRS qualification.

Each client receives fresh measured HTTP counters and must meet the unchanged
metadata and transfer budgets. Missing output binding, incomplete execution,
incorrect bytes/values or exceeded budgets cannot earn a pass. Other Zarr/HDF
shared-input clients receive no derived-output credit, and the 24-row denominator
is unchanged. Run-specific observations, rather than these instructions, establish
whether an execution passed.

Both derived rows retain nested `derived_output_binding.qualification=false`.
The frozen `cng-candidate.yml` wrapper leaves this opt-in disabled. A runner-local
worker and emulator replay is not published-worker, real-cloud or frozen-candidate
qualification; no generic downstream enforcement of the nested flag is claimed.

**How COG and Zarr became Honua cells.** The direction is inverted rather than the
cells removed. `rio_cogeo` and `xarray` still write the fixtures, but they are now
*inputs*: `artifact-gen` serves them from a range-capable HTTP origin and drives
Honua's production readers over them.

- `canonical.webmercator.cog.tif` (EPSG:3857, 512x512, 256px blocks,
  `value(row, col) = row * 512 + col`, nodata at `(3, 7)`) is read by
  `CogMetadataExtractor`, its base-level north-west tile decoded by
  `TileDecompressor` and re-encoded by `CogTiffTileEncoder` into `honua.cog.tif`.
  The COG cells validate that file. The oracle is recomputed from the formula, not
  snapshotted: a transcode that dropped the predictor, cut the wrong tile or lost
  the nodata tag fails on exact pixels, not on a checksum.
- The canonical Zarr store is read by `ZarrMetadataExtractor` +
  `ZarrSubsetReader` for `temperature[1:3, 2:6, 4:12]` — a request that starts and
  stops off a chunk boundary on every axis, so a reader that widened it to whole
  chunks returns the wrong shape. The decoded samples are checked against the
  fixture's declared formula **and** against xarray's own slice of the same store.
  Honua also reads the CF coordinate arrays for the dimensions the block is indexed
  by, and those are checked against the fixture's declared `linspace` definitions:
  a reader that transposed or reversed the spatial axes returns correct-looking
  samples against wrong coordinates. The store is written with the `zlib` codec
  because Honua's AOT-safe subset reader implements the uncompressed and zlib/gzip
  codecs; a fixture it could not decode would silently return the cells to
  third-party evidence.

  The cell claims **no `crs-axis` facet**. The fixture declares no CRS, so Honua
  legitimately reports SRID 0 and leaves the spatial dimension names unresolved;
  a CRS conformance declaration would not be earned by anything this cell measures.

**Range efficiency is measured, not asserted.** The HTTP origin in
`scripts/conformance/cng/artifact-gen/CountingRangeHttp.cs` records, per object
key, how many requests Honua issued, how many carried a byte range, how many
pulled a whole object, and how many bytes crossed the wire; a range that spans the
entire object counts as a whole-object download, not as a partial read.
`honua-consumer-evidence.json` carries those counters into `observed_transfer`,
where `_evaluate_budget` holds them to the profile. The COG budget is
`min_range_requests >= 1` and `max_full_object_downloads == 0`, so an
implementation that downloaded the object and sliced it locally — producing a
byte-identical tile — fails the cell. The Zarr budget adds chunk pruning: the
subset must touch 8 of the array's 32 chunk objects.

**An unmet oracle ends the run.** The COG cells and the Zarr subset-transcode cell
are `HARD_GATED_CELLS`: `validate-canonical-artifacts.py` exits non-zero when any of
them is not `pass`, whatever the reason — a failed client, a rejected value oracle,
an exceeded range budget, or a cell that never executed. This matters because a
rejected artifact becomes a `skip`, not a `fail`: exiting only on `fail` would have
let a wrong transcode be recorded as an explicit gap while the lane stayed green,
which is the same shape as the finding the issue was filed for. The shell runner's
consumer row remains a structural pre-check (artifacts exist, the COG read used
ranges and pulled no whole object); the value oracles are graded by the validator,
whose exit code the workflow also gates on.

**Offline evidence is bound to the source it was generated from.** The artifact
generator builds from the checkout. On a `workflow_dispatch` carrying a
digest-addressed candidate image, the checkout and the candidate can be different
Honua code, so `--generator-source-sha` is recorded as each offline cell's
`producer_source_sha`, and any offline cell whose producer SHA differs from the
candidate `source_sha` is refused a pass with that mismatch as its reason. On the
scheduled lane the two are the same commit and nothing changes.

**Cells that did not run are reported.** A validator that threw before reaching a
client used to leave the identity simply absent from the fragment, which is
indistinguishable from a pass to anything counting passes.
`_append_unexecuted_cells` now emits an explicit non-passing row for every
governed identity that produced no observation, and the fragment carries a
`cell_receipt` block (`governed_cells`, `executed`, `passed`, `not_run`).

### Budget profiles are now evaluated

`FORMAT_BUDGET_PROFILES` declares the per-format oracles (`expected_metadata`) and
the range-efficiency budgets (`min_range_requests`, `max_full_object_downloads`,
`max_requests`, `max_transferred_bytes`). Until honua-server#4398 **nothing read a
profile to compare anything** — the only consumer was a self-test asserting the
profiles existed — and every governed row was rewritten `pass` -> `skip` with one
generic gap string.

`_evaluate_budget` is now that consumer:

- validators record what they actually read back (`observed_metadata`), and it is
  compared key-by-key against the declared `expected_metadata`;
- rows whose facets include `range-efficiency` additionally require a measured
  `observed_transfer` (requests, bytes, range requests, full-object downloads);
- a row that meets every declared budget **passes** and carries a real
  `evidence_digest`; a row that does not carries the precise unmet budget as its
  `skip_reason`, not the blanket `BUDGET_EVIDENCE_GAP`.

The observation must be read from the format Honua actually emits
(honua-server#4479). The GeoParquet cell originally read `crs` and `bbox` straight
off the geometry column metadata, neither of which `GeoParquetFeatureWriter` writes
for a 4326 layer: it omits `crs` because the GeoParquet default *is* OGC:CRS84, and
it declares a `covering` descriptor addressing a physical `bbox` struct column
instead of a metadata `bbox`. Read literally, the governed GeoParquet row observed
`None` / `[]`, missed its declared oracle every run and was rewritten to `skip` with
its evidence digest stripped. The validator now resolves the omitted default CRS and
aggregates the bounds out of the declared covering column.

### Candidate qualification at the cut

The manifest-pinned image is the candidate (operator ruling B, 2026-09-12).
The cut qualification caller is
[`.github/workflows/cng-candidate.yml`](../.github/workflows/cng-candidate.yml).
Dispatch it with `release_ref` set to the full `honua-release` commit that freezes
`platform-manifest.yaml`. It resolves the server digest, source SHA and cut time
from that one manifest, rejects conflicting candidate/producer revisions, and
calls `cng-conformance.yml`. The caller also supports `workflow_call` for release
orchestration. Its identity artifact retains the manifest bytes and resolved
inputs; the conformance artifact retains every executed and non-passing cell.

The qualification follows the separate harness/candidate checkouts introduced
by the capacity receipt producer (#4708). The live server is pulled by registry
digest, and its OCI revision must equal the manifest source SHA. The current
harness builds its offline COG, Zarr and PMTiles helpers against production
projects from a separate checkout of that exact candidate SHA. The fragment
records that actual checkout as `producer_source_sha` and the harness revision
as the fixture revision. A newer harness therefore cannot silently certify its
own production code as the older candidate.

Weekly local-image runs remain diagnostics: their Docker image IDs are not
registry-digest qualification. A green job is also not a claim that every
canonical-client assignment passed: consult `cell_receipt`, each observation's
`result` and `operation_scope.complete`. Skipped cells remain non-passing.
The cut must retain the candidate run URL and receipt and rerun qualification
when the server pin changes.

### Pinned-candidate execution (2026-09-12 Honolulu / 2026-09-13 UTC)

[Run 34728065714](https://github.com/honua-io/honua-server/actions/runs/34728065714)
qualified the identity in `honua-release@f6c54b4396bdadb76676be7b839de71fb9a3de84`:

- Source and offline producer: `7ba422672e0c751843b17beb36e954a019cc19fb`.
- Image: `ghcr.io/honua-io/honua-server@sha256:dd50cd81c057e37e73a6144572abdfc90d48de314d7625c54c4ef3b6eb65b0fd`.
- Cut: `2026-09-11T19:47:41Z`.
- Artifact: `cng-conformance-results-42`; fragment SHA-256:
  `d284c21019edddd1879e4e3892789701d8cdfb2dda29c888121c8f5e835921e2`.

The receipt reports **24 governed cells, 22 executed, five passing, three failing
and 16 explicit gaps** (including two cells that did not execute). All three COG
cells and the Zarr subset-transcode cell pass, with evidence digest
`sha256:8e65c33d0319cede07f2fa28f7f50c5093a22bb713199d70bc4f32860db0dd28`:

- COG: all 65,536 decoded pixels match the independently computed `row * 512 + col`
  oracle, including nodata at `(3,7)`. EPSG:3857, dimensions, bounds and nodata
  match. Honua made eight range requests, transferred 89,600 bytes, and downloaded
  zero whole objects.
- Zarr: `[2,4,8]` subset, zero formula/xarray/axis mismatches, eight of 32 chunk
  objects read. The separate FlatGeobuf/Pyogrio cell also passes.

**That qualification run was red (historical).** The candidate's live
`f=parquet` response was an error envelope: `GeoParquetFeatureWriter.BuildGeoParquetMetadata`
called reflection-based JSON serialization, which is disabled in the AOT image,
and all three GeoParquet client cells failed. The native PMTiles structure
validator passed, but its governed range/client cells remained explicit gaps. The
receipt proved the COG/Zarr consumer executions and the lane's rejection of the
bad candidate; it did not certify all four GA formats. The writer now builds the
`geo` metadata without reflection, and the three GeoParquet cells pass in the
receipt under [Current evidence status](#current-evidence-status).

The validator's own tests (`test_validate_canonical_artifacts.py`) were in no
`testpaths` and in no workflow. They now run as the `validator-selftest` job in
`cng-conformance.yml`, on every change to `scripts/conformance/cng/**`, and the
heavyweight lane job `needs:` them. That cheap job and the heavyweight lane sit in
**separate concurrency groups** (honua-server#4479): both are reachable on
`refs/heads/trunk`, and with one shared group and `cancel-in-progress` a push
touching the lane paths cancelled an in-flight scheduled run whose result the
replacement push run — which skips the `cng` job entirely — could not reproduce.

## Local validation evidence (2026-09-07, honua-server#4398)

Honua's consumer path, run on a native Windows host against the canonical
fixtures with the pinned clients:

- `CogMetadataExtractor` + `CogTiffTileEncoder` transcoded the base-level
  north-west tile of `canonical.webmercator.cog.tif` in **8 HTTP requests, 8 of
  them ranged, 0 whole-object downloads, 82,420 of 360,368 bytes**.
- `rasterio` read `honua.cog.tif` back as EPSG:3857, 256x256, 1 band, nodata
  -9999.0, bounds `[-20037508.342789244, 0.0, 0.0, 20037508.342789244]`, and its
  pixels matched the independently computed `row * 512 + col` array **exactly**
  (0 mismatches of 65,536).
- `rio_cogeo.cog_validate(..., strict=True)` returned `(True, [], [])` on the
  transcoded tile.
- `ZarrSubsetReader` returned `temperature[1:3, 2:6, 4:12]` as shape `[2, 4, 8]`
  `<f4`, touching **8 of 32 chunk objects**, and every sample matched both the
  declared formula and xarray's slice. Its decoded `y` and `x` coordinate arrays
  (`<f8`, 8 and 16 samples) matched `linspace(22.0, 18.0, 8)` and
  `linspace(-160.0, -156.0, 16)`.
- Negative control: replacing `honua.cog.tif` with a rio-cogeo-valid GeoTIFF cut
  from the wrong tile of the same source dropped the lane to **exit 1** with
  `hard-gated cells did not pass: cog/dataset-read/GDAL,
  cog/structure-validate/rio-cogeo, cog/window-read/Rasterio`.
- `python3 -m unittest discover -s scripts/conformance/cng -p 'test_*.py'` —
  **31 passed**.

## Local validation evidence (2026-06-20)

Running honua's writers through their canonical validators on the produced
artifacts:

- GeoParquet (`GeoParquetFeatureWriter`): `gpq validate` — **Passed 20 checks**.
  Live: after the parquet-guard fix, `f=parquet` from the source-backed `cng`
  FeatureServer returns 200 and validates.
- PMTiles v3 (`PMTilesWriter`): `pmtiles verify` — **exit 0**.
- 3D Tiles GLB (`GeometryTileBuilder`): Khronos `gltf_validator` —
  **Errors: 0, Warnings: 0**.
- FlatGeobuf (`f=fgb`): at the time this was blocked on honua-server#1938
  (storage-mapped reader did not emit FlatGeobuf). That issue closed on 2026-06-23;
  FlatGeobuf is now a gated format above.
