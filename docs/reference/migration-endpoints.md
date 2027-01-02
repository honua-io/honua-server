---
type: reference
title: "Migration endpoints: toolbox translation, OGC coverage import, and tile cache export"
description: "Source-verified contract for the admin migration routes covering toolbox translation validation, GeoTIFF/COG coverage imports, and WMTS tile-cache exports."
---
# Migration endpoints: toolbox translation, OGC coverage import, and tile cache export

These admin endpoints sit under the server's admin import surface (`MapAdminImportAndTileEndpoints` in `src/Honua.Server/Startup/ServerSurfacePlaneEndpoints.cs`). For general file imports, migration scans, and batch/run endpoints, see [Imports and jobs](admin-api/imports-and-jobs.md).

## Route overview

| Method | Path | Auth policy | Summary |
| --- | --- | --- | --- |
| `POST` | `/api/v1/admin/import/toolbox/translation/validate` | Admin (`RequireAdminAuthorization`) | Validate an SDK-translated toolbox manifest against the canonical process catalog |
| `POST` | `/api/v1/admin/import/ogc/coverages/import` | Admin + Platform admin (`RequireAdminAuthorization`, `RequirePlatformAdminAuthorization`) | Plan or apply a GeoTIFF/COG coverage import from a migration inventory |
| `POST` | `/api/v1/admin/import/ogc-tiles/export` | Admin + Platform admin (`RequireAdminAuthorization`, `RequirePlatformAdminAuthorization`) | Export XYZ/TMS tile caches from a WMTS migration plan into Honua's tile catalog |

All three routes use API version `1.0` (`/api/v{version:apiVersion}/...`) and camelCase JSON serialization (`DefaultIgnoreCondition = WhenWritingNull`).

## SSRF and host allowlist controls

Both `ogc/coverages/import` and `ogc-tiles/export` validate operator-supplied source URLs through `OgcServiceUrlValidation` using the `Migration` configuration section (`MigrationUrlValidationOptions`):

- `Migration:AllowedServiceHostSuffixes` (fallback: `Migration:AllowedHostSuffixes`) restricts allowed source host suffixes when configured.
- Loopback, private, and reserved addresses are blocked at connect time by the pinned-DNS handler unless running in the `Test` host environment with `HONUA_TEST_ALLOW_UNSAFE_GEOSERVER_URLS=true`.

---

## Toolbox translation validation

`POST /api/v1/admin/import/toolbox/translation/validate`

Validates a proposed toolbox translation manifest against the server's `IProcessCatalog` and, when registered, `IProcessConditionalInputProbe`. The server does not parse toolbox source files or emulate desktop scripting modules.

- **Auth:** `RequireAdminAuthorization` (does not require `RequirePlatformAdminAuthorization`).
- **Content type:** JSON (`application/json` or `+json` suffix). Omitting `Content-Type` is allowed; other media types return `415 Unsupported Media Type`.
- **Limits:** `tools` must contain `1` to `200` entries. Duplicate `toolName` values (case-insensitive) return `400 Bad Request`. Oversized bodies return `413` via the shared exception mapper.
- **Telemetry:** Emits OpenTelemetry activity `honua.import.toolbox_translation.validate` (`operation=toolbox-translation-validate`) with tags `honua.import.toolbox.source_format`, `tool_count`, `translated_count`, `partially_translated_count`, `unsupported_count`, and on rejection `honua.import.toolbox.rejection_reason`.

### Request (`ToolboxTranslationManifest`)

| Field | Type | Required | Constraints / notes |
| --- | --- | --- | --- |
| `artifactKind` | string | No (defaults to `"honua.migration.toolbox-translation"`) | If present, must equal `"honua.migration.toolbox-translation"` (explicit `null` or wrong type is rejected with `400`). |
| `artifactVersion` | string | No (defaults to `"1.0"`) | If present, must be `"1.0"`. |
| `toolboxName` | string | Yes | Non-whitespace. Trimmed in the report. |
| `sourceFormat` | string | Yes | One of `pyt`, `tbx`, `atbx` (case-insensitive; normalized to lowercase in report). |
| `sourceLabel` | string | No | Optional label for the source toolbox. |
| `tools` | array | Yes | `1..200` `ToolboxToolDescriptor` objects. |

Each `ToolboxToolDescriptor` entry:

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `toolName` | string | Yes | Non-whitespace, unique within the manifest (case-insensitive). |
| `displayName` | string | No | Optional display label. |
| `targetProcessId` | string | No | Canonical Honua process ID. If omitted/empty, tool is classified `unsupported` with `no-native-executor`. |
| `parameterMappings` | array | No | Each entry requires non-empty `sourceName` and `targetParameter`, plus optional `sourceDataType`. Explicit `null` collection normalizes to empty; `null` elements are rejected with `400`. |
| `unsupportedConstructs` | string[] | No | Non-empty entries are surfaced as `unsupported-construct` issues and never silently dropped. Explicit `null` normalizes to empty. |

### Response (`ToolboxTranslationReport`)

| Field | Type | Notes |
| --- | --- | --- |
| `artifactKind` | string | `"honua.migration.toolbox-translation-report"` |
| `artifactVersion` | string | `"1.0"` |
| `toolboxName` | string | Trimmed toolbox name |
| `sourceFormat` | string | Lowercase source format (`pyt`, `tbx`, or `atbx`) |
| `summary` | object | `{ toolCount, translatedCount, partiallyTranslatedCount, unsupportedCount }` |
| `tools` | array | Per-tool `{ toolName, classification, processId, parameterBindings, issues }` |

Each `parameterBindings` entry contains `{ sourceName, targetParameter, valueType, required }`. Each `issues` entry contains `{ code, message, parameterName? }`.

### Classifications and issue codes

- `translated`: No issues reported; all required and conditional admissibility requirements are satisfied.
- `partially-translated`: Executable against the target process, but one or more non-fatal issues were reported (for example, `unsupported-construct`, `unknown-target-parameter`, `duplicate-target-parameter`, a `conditional-branch-requirement` that does not exhaust every admissible branch, or `unverifiable-conditional-branches`).
- `unsupported`: Not executable as a native Honua job (`no-native-executor`, `unknown-process`, `missing-required-parameter`, `unsatisfied-conditional-inputs`, `process-not-job-executable`, or `conditional-branch-requirement` exhausting every admissible branch).

When `IProcessConditionalInputProbe` is unavailable, any unmapped parameter without a default value is flagged as `unverifiable-conditional-branches`.

---

## OGC coverage import

`POST /api/v1/admin/import/ogc/coverages/import`

Plans or executes GeoTIFF / Cloud Optimized GeoTIFF (COG) imports from a migration inventory artifact into Honua's raster store.

- **Auth:** `RequireAdminAuthorization` and `RequirePlatformAdminAuthorization`.
- **Safety gate:** `dryRun` defaults to `true`, `applyMode` defaults to `false`. Requests with `dryRun: false` and `applyMode: false` return `400 Bad Request`.
- **Download limit:** `MaxCoverageDownloadBytes` is `8 GiB` (`8 * 1024 * 1024 * 1024` bytes) per `GetCoverage` response (checked on both `Content-Length` and streamed bytes).

### Request (`OgcCoverageImportApiRequest`)

| Field | Type | Required | Default / notes |
| --- | --- | --- | --- |
| `serviceType` | string | Yes | Accepts `WCS` / `Web Coverage Service` (normalized to `WCS`), or `OGC API Coverages` / `OGC API - Coverages` / `Coverages` / `ogc-api-coverages` (normalized to `OGC API Coverages`). |
| `serviceUrl` | string | Yes | Validated via `OgcServiceUrlValidation`. |
| `version` | string | No | Optional source service version. |
| `inventory` | `MigrationSourceInventoryArtifact` | Yes | Slice-1 migration inventory; only resources with `kind == "coverage"` are considered. |
| `coverageSelection` | string[] | No | Optional subset of coverage IDs to import; defaults to `[]`. |
| `targets` | object | No | Map of coverage key to `{ layerId?, name?, description? }` (`OgcCoverageImportTarget`). |
| `dryRun` | bool | No | Defaults to `true`. |
| `applyMode` | bool | No | Defaults to `false`. Must be `true` when `dryRun` is `false`. |
| `targetServiceName` | string | No | Optional target service name override. |
| `username` | string | No | Optional source credential (never echoed in the manifest). |
| `password` | string | No | Optional source credential (never echoed in the manifest). |
| `timeoutSeconds` | int | No | Defaults to `120`. |

### Response (`OgcCoverageImportResult`)

Returns `200 OK` while at least one coverage succeeded, was planned, was skipped, or was routed to `manual-review`:

| Field | Type | Notes |
| --- | --- | --- |
| `manifest` | `MigrationManifestArtifact` | Generated migration manifest |
| `records` | array | Per-coverage `{ sourceCoverageId, targetCoverageName, outputFormat, classification, action, declaredCrs, declaredBands, byteCount, rasterId?, targetLayerId?, warnings, errorMessage?, failureKind? }` |
| `applyMode` | bool | Effective request flag |
| `dryRun` | bool | Effective request flag |
| `styleDiagnostics` | `MigrationCoverageStyleDiagnostic[]` | Diagnostics for source coverage styles |

- `classification`: `automated` (COG or GeoTIFF), `manual-review`, or `unsupported` (NetCDF, HDF, Zarr, or other unsupported scientific formats).
- `action`: `planned`, `imported`, `skipped`, `manual-review`, or `failed`.
- `failureKind`: `source_unavailable`, `source_timeout`, or `data`.

### Error responses

- `400 Bad Request`: Missing/invalid body, missing `serviceType`/`serviceUrl`/`inventory`, non-dry-run without `applyMode=true`, failed URL validation, or `ArgumentException`.
- When **every** requested coverage record has `action == "failed"`, `CoverageImportFailureProblem` returns Problem Details instead of `200`:
  - `422 Unprocessable Entity` (`import.coverage_failed`) if any failure is a data failure.
  - `504 Gateway Timeout` (`import.coverage_source_timeout`) if every failure timed out.
  - `502 Bad Gateway` (`import.coverage_source_unavailable`) if every failure was a source-service error.
- `502 Bad Gateway` / `504 Gateway Timeout` are also returned directly if `HttpRequestException` or a non-caller-canceled timeout escapes `ImportAsync`.

---

## OGC tile cache export

`POST /api/v1/admin/import/ogc-tiles/export`

Scans a WMTS endpoint, translates its migration plan, and exports eligible XYZ/TMS tile caches into Honua's tile catalog. Re-runs do not overwrite tiles already present in the sink.

- **Auth:** `RequireAdminAuthorization` and `RequirePlatformAdminAuthorization`.
- **Safety gate:** Both `dryRun` and `applyMode` default to **`false`** on this endpoint (unlike coverage import). Calling without either `dryRun: true` or `applyMode: true` returns `400 Bad Request`.
- **Tile matrix set automation eligibility:** A tile matrix set is eligible for automated export when it advertises a recognized well-known scale set (`WebMercatorQuad`, `GoogleMapsCompatible`, `WorldCRS84Quad`, `GoogleCRS84Quad`) without conflicting matrix dimensions, or when every scanned `TileMatrix` matches a standard WebMercator/CRS84/WGS84 world grid (power-of-two dimensions, square tiles, standard scale denominator, and world top-left origin). Regional or non-standard grids are classified as `manual-review`.
- **Content-type detection:** Each fetched tile's media type is detected from its validated image signature and stored as that detected content type, which can differ from the requested `tileFormat`.
- **Safety limits (`OgcTileCacheExportSafetyLimits`):**
  - `DefaultMinZoom = 0`, `DefaultMaxZoom = 2`.
  - `MaxAutomatedZoomLevel = 6` (zooms above `6` are reclassified as manual review with `OGC_WMTS_TILE_CACHE_ZOOM_THRESHOLD_EXCEEDED`).
  - `MaxAutomatedTileCount = 1024`.
  - `MaxTileBytes = 4 MiB` (`4 * 1024 * 1024` bytes) per fetched tile response.
  - Defaults when omitted: `tileFormat = "image/png"`, `styleIdentifier` uses the layer's advertised default WMTS style (falling back to `"default"`), `requestTimeoutSeconds = 30`.

### Request (`OgcTileCacheExportApiRequest`)

| Field | Type | Required | Default / notes |
| --- | --- | --- | --- |
| `serviceUrl` | string | Yes | Validated via `OgcServiceUrlValidation`; scanned as `WMTS`. |
| `version` | string | No | Optional WMTS version. |
| `layerIdentifiers` | string[] | No | Optional filter of WMTS layer identifiers. |
| `tileMatrixSetIdentifiers` | string[] | No | Optional filter of tile matrix set identifiers. |
| `tileFormat` | string | No | Defaults to `"image/png"`. |
| `styleIdentifier` | string | No | Defaults to the layer's advertised default WMTS style, or `"default"` when none is advertised. |
| `minZoom` | int | No | Defaults to `0`. Must be `>= 0` and `<= maxZoom`. |
| `maxZoom` | int | No | Defaults to `2`. Must be `>= 0` and `>= minZoom`. |
| `window` | object | No | Optional tile index window `{ minColumn, maxColumn, minRow, maxRow }`. |
| `dryRun` | bool | No | Defaults to `false`. |
| `applyMode` | bool | No | Defaults to `false`. Required to be `true` if `dryRun` is not `true`. |
| `requestTimeoutSeconds` | int | No | Defaults to `30`. Must be `> 0`. |

### Response (`OgcTileCacheExportResult`)

Returns `200 OK` when `success` is `true`, and **`502 Bad Gateway`** with the same JSON body shape when `success` is `false`:

| Field | Type | Notes |
| --- | --- | --- |
| `success` | bool | Overall export outcome |
| `wasDryRun` | bool | Whether the run was dry-run |
| `sourceServiceUrl` | string | Sanitized source URL |
| `tileSetsPlanned` | int | Number of tile sets planned |
| `tileSetsExported` | int | Number of tile sets exported |
| `tileSetsSkipped` | int | Number of tile sets skipped |
| `tilesPersisted` | int | Total newly written tiles |
| `tilesAlreadyPresent` | int | Total tiles skipped because already present |
| `tilesFailed` | int | Total failed tile fetches |
| `tileSets` | array | Per-tile-set `{ layerIdentifier, tileMatrixSetIdentifier, targetTileCacheId?, minZoom, maxZoom, tilesPersisted, tilesAlreadyPresent, tilesFailed, classification, code, warnings }` |
| `warnings` | string[] | Run-level warnings |
| `errorMessage` | string | Present on failure |
| `manifest` | `MigrationManifestArtifact` | Generated migration manifest |
| `duration` | string | Elapsed duration (`TimeSpan`) |

Tile-set compatibility codes emitted in `tileSets[].code` include `OGC_WMTS_TILE_CACHE_EXPORTED`, `OGC_WMTS_TILE_CACHE_ZOOM_THRESHOLD_EXCEEDED`, `OGC_WMTS_TILE_CACHE_SKIPPED_MANUAL_REVIEW`, and `OGC_WMTS_TILE_CACHE_FETCH_FAILED`.

### Error responses

- `400 Bad Request`: Invalid/missing body, missing `serviceUrl`, neither `dryRun` nor `applyMode` set, invalid zoom range, non-positive `requestTimeoutSeconds`, failed URL validation, or `ArgumentException`.
- `499 Client Closed Request`: Returned if the caller cancels the request (`cancellationToken.IsCancellationRequested`).
- `502 Bad Gateway`: Returned with the `OgcTileCacheExportResult` JSON payload when `result.Success` is `false` (including non-dry-run exports where tiles were attempted, threw, or were refused by host policy and no tiles were persisted or already present).
