# honua-worker-customcode-python (Phase 1)

The **Python custom-code GP runtime**. This image is the sandboxed unit that
runs inside a per-job AWS Batch container: it clones a user's GP tool at a
**pinned git SHA**, runs it under a **scoped Honua SDK client**, and uploads the
tool's output artifacts to the job's S3 output prefix.

It is **separate** from `docker/worker-gdal` — that image is the .NET native ETL
worker and ships no Python/git/pip. This image is the opposite: a Python runtime
on a GDAL-full base with the geospatial stack + `honua-sdk` baked in.

## Image contents

- **Base:** `ghcr.io/osgeo/gdal:ubuntu-full-3.12.4` (pinned) — provides the GDAL
  python bindings (`osgeo.gdal/ogr/osr`) and the full driver set.
- Added: `git`, `python3-pip`, `ca-certificates`, build toolchain.
- Pre-installed (no per-job restore for the common case): `rasterio`,
  `geopandas`, `shapely`, `pyproj`, `fiona`, `boto3`, and **`honua-sdk==0.1.16`**,
  from [`requirements.lock`](requirements.lock): exact versions with the sha256 of
  each package's x86_64 and aarch64 wheels, installed with `--require-hashes
  --no-deps --only-binary=:all:`. The harness is installed with `--no-deps
  --no-build-isolation`, using the locked `hatchling`.

### First-class GDAL interop

A raster/vector GP tool processes data **with GDAL directly, in-process** — the
SDK is data-transport only, not a raster library. This image gives user code the
full GDAL Python interop surface:

- `osgeo.gdal` / `osgeo.ogr` / `osgeo.osr` — the GDAL/OGR/OSR Python C-bindings
  (from the GDAL-full base), for direct dataset/driver/CRS work.
- `rasterio` (+ `fiona`, `geopandas`, `pyproj`, `shapely`) — the higher-level geo
  stack, linking against the **same** base `libgdal`.

The in-build sanity check imports the full binding set and asserts
`gdal.GetDriverCount() > 0` / `ogr.GetDriverCount() > 0`, so the image fails to
build if the raster/vector interop ever regresses. See the raster sample below
and [`docs/guides/raster-gp-pattern.md`](../../docs/guides/raster-gp-pattern.md)
for the SDK-as-transport / GDAL-as-engine pattern.
- The harness package `honua_customcode_harness` is installed; the
  `honua-customcode-harness` console script is the `ENTRYPOINT`.
- Runs as non-root `uid 1001` (matching `worker-gdal`). Scratch tree `/work`.

> Docker build is **CI/local-Docker verified** — it is not built in the agent
> environment (no daemon). The Dockerfile is correct-by-construction: a pinned,
> verified base tag and an in-build import/PATH check
> (`python3 -c "import honua_sdk, rasterio, ... ; import osgeo.gdal"` +
> `command -v honua-customcode-harness`) fails the build early if a wheel does
> not link or the entrypoint is missing.

## Updating the Python packages

[`requirements.in`](requirements.in) lists the top-level packages;
`requirements.lock` is generated from it and must not be edited by hand. To change a
version, edit `requirements.in` (and the `honua-sdk` pin in `harness/pyproject.toml`,
which a test keeps equal to the lock), then resolve inside the pinned base image and
regenerate:

```bash
base=$(sed -n 's/^ARG GDAL_BASE_IMAGE=//p' docker/worker-customcode-python/Dockerfile)
mkdir -p artifacts/pylock
docker run --rm -u 0 --platform linux/amd64 \
  -v "$PWD/docker/worker-customcode-python:/in:ro" -v "$PWD/artifacts/pylock:/out" "$base" bash -c \
  'apt-get update -qq && apt-get install -y -qq --no-install-recommends python3-pip >/dev/null &&
   python3 -m pip install --break-system-packages --dry-run --quiet --report /out/report.json -r /in/requirements.in'
python3 docker/worker-customcode-python/lock-requirements.py artifacts/pylock/report.json \
  > docker/worker-customcode-python/requirements.lock
```

The resolution runs in the base image so packages its system Python already provides
(`attrs`, `idna`, `numpy`) stay with the base image, as they would in a build.
`requirements.in` keeps `numpy<2`: the base image's GDAL bindings (`osgeo.gdal_array`,
used by `ReadAsArray`) are compiled against its Debian numpy 1.x, pip cannot replace a
Debian-installed numpy, and numpy 2 next to it breaks those bindings. That is why
`rasterio` and `geopandas` resolve to their newest numpy-1-compatible releases, and the
in-build check reads an array through `osgeo.gdal_array`. The generator
records every installable x86_64 and aarch64 CPython 3.12 wheel for each chosen
version, and prints a warning for any package without a wheel for one of the two
architectures. `fiona` 1.10.1 has no aarch64 wheel, so an ARM64 build of this image
stops at the lock install instead of compiling it from an unverified source download.

## The contract (job inputs)

The Batch container receives the auth spine as **env vars** (standard Batch
secret injection, so they are strippable):

- `HONUA_BASE_URL`
- `HONUA_JOB_REDEMPTION_CODE` — a single-use code the harness exchanges once, before
  fetching source, for the scoped job-bound token
  (`POST /api/geoprocessing/jobs/{jobId}/attempts/{attempt}/capability`); the server
  never puts the token itself in the AWS Batch job
- `HONUA_JOB_TOKEN` — the scoped token directly, for local runs only

The `customcode.*` parameters are resolved in this order (see
`harness/honua_customcode_harness/jobspec.py`):

1. **A mounted job-spec file** if `CUSTOMCODE_JOB_SPEC` points at a readable JSON
   file (preferred for large `params_json`/`deps`). The auth spine is *never*
   read from this file — only from env.
2. Otherwise **discrete `CUSTOMCODE_*` env vars** (cleanest for small jobs;
   used by local/dev runs).

| Spec key | Env var | Notes |
|---|---|---|
| `runtime` | `CUSTOMCODE_RUNTIME` | e.g. `python` |
| `repo_url` | `CUSTOMCODE_REPO_URL` | https/ssh git URL |
| `git_ref` | `CUSTOMCODE_GIT_REF` | **40-hex SHA**, validated |
| `entrypoint` | `CUSTOMCODE_ENTRYPOINT` | `module:func` |
| `deps_manifest` | `CUSTOMCODE_DEPS_MANIFEST` | requirements file, repo-relative |
| `params_json` | `CUSTOMCODE_PARAMS_JSON` | inline JSON or `@/path` |
| `output_prefix` | `CUSTOMCODE_OUTPUT_PREFIX` | `s3://bucket/prefix` |
| `declared_scope` | `CUSTOMCODE_DECLARED_SCOPE` | scope requested at admission and enforced by the callback server |
| `output_max_bytes` | `CUSTOMCODE_OUTPUT_MAX_BYTES` | default 1 GiB |

## Harness flow

1. **Load + validate inputs.** `git_ref` must be a 40-hex SHA; `output_prefix`
   must be `s3://…`; `entrypoint` must be `module:func`.
2. **Clone pinned source.** `git init` + `fetch --depth 1 <sha>` +
   `checkout --detach <sha>`, then **assert `git rev-parse HEAD == <sha>`** —
   fail hard on mismatch.
3. **Restore extra deps** (`pip install -r <deps_manifest>`) into a virtual
   environment at `/work/python-deps` — it sees the baked-in SDK + geo stack, so
   this only pulls user extras, and the system interpreter is never modified. The
   extras become importable after step 4 removes credentials, ahead of the baked
   packages. Modules the harness has already loaded (such as `httpx`) keep their
   baked version.
4. **Build the scoped client, then scrub inherited credentials.** Construct a scoped `HonuaClient` from the published Python SDK. Requests carry the job-bound bearer token and `X-Honua-Job-Id`; the server validates the current running attempt and its declared data scope. Remove credential environment variables before loading tool code. This reduces accidental exposure; same-process code can inspect client state and the token is not a sandbox secret. Cloud isolation comes from the validated non-root Fargate definition with no task IAM role, credential environment, or secret mounts. The provider execution role is not exposed to the task.
5. **Import + run.** Load the `module:func` entrypoint from the source root,
   build a `GpContext`, call `func(context)`.
6. **Upload + report.** Upload registered artifacts and the mandatory bounded harness journal through the HTTPS job artifact broker using the current attempt capability. The worker receives no S3 credentials. The server binds immutable receipts to the job, provider, attempt, size and SHA-256. Limits remain 32 artifacts and 256 MiB cumulatively across attempts, with 64 MiB per ordinary artifact and 1 MiB for the journal; one slot and 1 MiB are reserved for a pending journal. A retry is refused if its journal cannot fit. Failed journal delivery turns an otherwise successful run into a harness error. Exit codes are `0` success, `1` tool failure, `2` harness/setup error and `3` cancelled. The legacy `output_prefix` field remains required for contract compatibility; production storage routing is server controlled.

## The `execute(context)` contract

A tool ships a module exposing `def execute(context) -> GpResult`:

```python
from honua_customcode_harness import GpContext, GpResult

def execute(context: GpContext) -> GpResult:
    distance = context.params["distance"]          # parsed params_json
    context.log.info("starting")                   # job logs
    context.progress.report(50.0, "buffering")     # coarse progress
    context.cancellation.raise_if_cancelled()      # cooperative cancel
    out = context.workdir / "out.geojson"          # writable scratch
    out.write_text("...")
    context.output.add_artifact("out.geojson", out)  # staged for the job artifact broker
    # context.client -> scoped HonuaClient; same-process code can inspect its state
    # context.inputs -> resolved input artifacts (name -> local path)
    return GpResult.succeeded("done")              # or GpResult.failed("why")
```

`context` exposes: `.params`, `.inputs`, `.client` (scoped `HonuaClient`),
`.output.add_artifact(name, path)`, `.progress.report(pct, phase)`,
`.log.info/warn(...)`, `.cancellation`, `.workdir`.

Two samples live under [`harness/samples/`](harness/samples/):

- [`buffer_tool.py`](harness/samples/buffer_tool.py) (entrypoint
  `buffer_tool:execute`): buffers a WKT geometry and writes GeoJSON (vector).
- [`raster_ndvi_tool.py`](harness/samples/raster_ndvi_tool.py) (entrypoint
  `raster_ndvi_tool:execute`): the **raster** sample — synthesizes a 2-band
  GeoTIFF with `osgeo.gdal`, reads it with `rasterio`, computes NDVI band math,
  and writes an LZW-compressed Float32 GeoTIFF. This proves the in-image
  raster-processing path (GDAL is the engine, the SDK is transport).

## Tests (offline)

`harness/tests/` unit-tests the git-ref validation (rejects non-SHA), the
IMDS/token strip (vars gone after client build, observed by the tool), context
construction + artifact sink + size cap, `GpResult` shape, entrypoint loading,
and the full flow with a fake SDK/git/pip/uploader. Run:

```bash
cd docker/worker-customcode-python/harness
with-build-lock python3 -m pytest
```

Before the first typed SDK operation, the harness authenticates the job capability at `/healthz/live` within a single 30-second retry window. Connect/read/write/pool timeouts are each capped to the remaining window; HTTPX enforces per-phase inactivity timeouts, so this is not a strict total wall-clock deadline against a slowly trickling response. This waits for the provider-to-server Running transition using ordinary HTTP status codes, including when the eventual operation uses GeoServices error envelopes. Only the read-only readiness probe is retried. The factory disables SDK automatic retries, and a failed readiness window is never restarted by the transport.
