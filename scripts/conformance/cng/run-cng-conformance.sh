#!/bin/bash

# Cloud-Native-Geospatial (CNG) conformance runner for Honua Server.
#
# Validates honua's PRODUCED cloud-native artifacts against the pinned
# validators and independent clients, failing on any validator non-zero exit:
#
#   GeoParquet 1.1.0  FeatureServer f=parquet   -> gpq validate
#   FlatGeobuf        FeatureServer f=fgb        -> ogrinfo -json -al -features (read-back)
#   PMTiles v3        PMTilesWriter (generated)  -> pmtiles verify
#   3D Tiles 1.1      Tileset+GLB (generated)    -> 3d-tiles-validator (+ gltf_validator)
#   COG (GeoTIFF)     CogTiffTileEncoder tile    -> rasterio / rio-cogeo / gdalinfo
#
# GeoParquet and FlatGeobuf are fetched live from a store-backed FeatureServer
# ('cng', seeded into PostgreSQL); PMTiles, 3D Tiles and the transcoded COG tile
# are produced by driving honua's own writers and readers through the bundled
# artifact generator.
#
# This default lane exercises COG and Zarr consumer paths; separate publication
# and worker-derived stores need their own evidence.
# The deterministic third-party inputs generated here are therefore *inputs*, not
# evidence. honua-server#4398: the lane used to validate those inputs directly,
# which made the COG and Zarr cells python validating python's own output. The
# artifact generator now reads them back through honua's production
# CogMetadataExtractor / ZarrSubsetReader over counted HTTP range requests, and the
# canonical clients validate what honua emitted. HDF5/netCDF stays an input-only
# diagnostic and COPC remains roadmap-only.

set -uo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m'

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$REPO_ROOT"

CNG_COMPOSE_FILE="docker/cng/compose.yml"
source "$(dirname "${BASH_SOURCE[0]}")/../../ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$CNG_COMPOSE_FILE"
CNG_COMPOSE_ARGS=(-f "$CNG_COMPOSE_FILE")
if [[ "${HONUA_CNG_DERIVED_ZARR:-false}" == "true" ]]; then
    CNG_COMPOSE_ARGS+=(-f docker/cng/derived-zarr.yml)
fi
CNG_SEED_FILE="${HONUA_CNG_SOURCE_ROOT:-$REPO_ROOT}/docker/cng/seed.sql"
RESULTS_DIR="${CNG_RESULTS_DIR:-cng-results}"
ARTIFACTS_DIR="$RESULTS_DIR/artifacts"
SUMMARY_FILE="$RESULTS_DIR/cng-summary.md"
HONUA_CNG_SERVER_PORT="${HONUA_CNG_SERVER_PORT:-8094}"
export HONUA_CNG_SERVER_PORT
BASE_URL="http://localhost:${HONUA_CNG_SERVER_PORT}"
SERVER_HEALTH_TIMEOUT="${SERVER_HEALTH_TIMEOUT:-300}"
SKIP_BUILD="${HONUA_CNG_SKIP_BUILD:-false}"
CLEANUP="${HONUA_CNG_CLEANUP:-true}"
GPQ_VERSION="v0.24.0"
GO_PMTILES_VERSION="v1.30.0"
TILES_VALIDATOR_VERSION="0.6.1"

# Per-format pass/fail accumulators (0 = pass, 1 = fail, 2 = skipped/not run).
GEOPARQUET_STATUS=2
FLATGEOBUF_STATUS=2
PMTILES_STATUS=2
PMTILES_HTTP_STATUS=2
PMTILES_HTTP_DETAIL="not run"
TILES_STATUS=2
CONSUMER_STATUS=2
GEOZARR_STATUS=2
GEOPARQUET_DETAIL="not run"
FLATGEOBUF_DETAIL="not run"
PMTILES_DETAIL="not run"
TILES_DETAIL="not run"
CONSUMER_DETAIL="not run"
GEOZARR_DETAIL="not run"
PMTILES_DETAIL="not run"
TILES_DETAIL="not run"
CONSUMER_DETAIL="not run"

echo -e "${BLUE}Cloud-Native-Geospatial (CNG) Conformance${NC}"
echo "==========================================="

if command -v docker-compose &> /dev/null; then
    COMPOSE_CMD="docker-compose"
else
    COMPOSE_CMD="docker compose"
fi

mkdir -p "$RESULTS_DIR" "$ARTIFACTS_DIR"

GITHUB_PACKAGES_TOKEN="${HONUA_DOCKER_GITHUB_TOKEN:-${GITHUB_TOKEN:-${GH_TOKEN:-}}}"
GITHUB_PACKAGES_ACTOR="${GITHUB_ACTOR:-${GH_USERNAME:-${USER:-honua}}}"
if [[ -z "$GITHUB_PACKAGES_TOKEN" ]]; then
    echo -e "${RED}GitHub Packages authentication is required to restore Geospatial.Grpc.${NC}" >&2
    echo "Set HONUA_DOCKER_GITHUB_TOKEN, GITHUB_TOKEN, or GH_TOKEN before running this harness." >&2
    exit 1
fi

cleanup() {
    if [[ "$CLEANUP" == "true" ]]; then
        echo -e "\n${YELLOW}Cleaning up CNG containers...${NC}"
        $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" down --remove-orphans --volumes 2>/dev/null || true
    fi
}
trap cleanup EXIT

wait_for_health() {
    local svc="$1" timeout="$2" start now elapsed
    start=$(date +%s)
    while true; do
        if $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" ps "$svc" | grep -q "healthy"; then
            return 0
        fi
        now=$(date +%s); elapsed=$((now - start))
        if [[ $elapsed -gt $timeout ]]; then
            echo -e "${RED}Timeout waiting for ${svc} to become healthy${NC}"
            $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" logs "$svc" || true
            return 1
        fi
        echo "Waiting for ${svc}... (${elapsed}s)"
        sleep 5
    done
}

# --- Tool installation ----------------------------------------------------

install_tools() {
    echo -e "${YELLOW}Installing CNG validators...${NC}"
    local pinned_bin="$RESULTS_DIR/pinned-tools"
    mkdir -p "$pinned_bin" || return 1
    pinned_bin="$(cd "$pinned_bin" && pwd)" || return 1
    echo "Installing isolated gpq ${GPQ_VERSION} and go-pmtiles ${GO_PMTILES_VERSION}..."
    GOBIN="$pinned_bin" go install "github.com/planetlabs/gpq/cmd/gpq@${GPQ_VERSION}" || return 1
    GOBIN="$pinned_bin" go install "github.com/protomaps/go-pmtiles@${GO_PMTILES_VERSION}" || return 1
    mv "$pinned_bin/go-pmtiles" "$pinned_bin/pmtiles" || return 1
    export PATH="$pinned_bin:$PATH"

    if ! command -v ogrinfo &> /dev/null; then
        echo "Installing GDAL (ogrinfo)..."
        sudo apt-get update -qq && sudo apt-get install -y gdal-bin >/dev/null
    fi

    if ! command -v 3d-tiles-validator &> /dev/null; then
        echo "Installing 3d-tiles-validator (chains gltf-validator)..."
        npm install -g "3d-tiles-validator@${TILES_VALIDATOR_VERSION}" >/dev/null 2>&1 || \
            npm install "3d-tiles-validator@${TILES_VALIDATOR_VERSION}" >/dev/null 2>&1
    fi
}

preflight_python_fixture_dependencies() {
    if python3 - <<'PY'
import h5netcdf
import dask
import numcodecs
import numpy
import rasterio
import rio_cogeo
import xarray
import zarr
PY
    then
        return 0
    fi

    cat >&2 <<'EOF'
The canonical CNG fixture generator is missing pinned Python dependencies.
Install them before running this standalone harness:
  python3 -m pip install dask==2026.7.1 h5netcdf==1.8.1 numcodecs==0.16.5 numpy==2.5.2 rasterio==1.5.1 rio-cogeo==7.0.2 xarray==2026.7.0 zarr==3.3.0
EOF
    return 1
}

# --- Bring up the store-backed honua stack --------------------------------

bring_up_stack() {
    if [[ "$SKIP_BUILD" != "true" ]]; then
        echo -e "${YELLOW}Building Honua Server image...${NC}"
        # Environment-backed BuildKit secrets need no external-file entitlement.
        # Scope this handoff to the build; never use Docker build arguments.
        HONUA_CNG_BUILD_ACTOR="$GITHUB_PACKAGES_ACTOR" \
        HONUA_CNG_BUILD_TOKEN="$GITHUB_PACKAGES_TOKEN" \
            $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" build honua-server || return 1
    fi

    echo -e "${YELLOW}Starting PostgreSQL + ephemeral S3 fixture...${NC}"
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" down --remove-orphans --volumes 2>/dev/null || true
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" up -d postgres localstack || return 1
    wait_for_health postgres 120 || return 1
    wait_for_health localstack 120 || return 1
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" exec -T localstack awslocal s3api create-bucket --bucket honua-cng-fixtures || return 1

    # Start honua once to run migrations, then seed the CNG service additively.
    echo -e "${YELLOW}Starting Honua Server (migrations)...${NC}"
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" up -d honua-server || return 1
    wait_for_health honua-server "$SERVER_HEALTH_TIMEOUT" || return 1

    echo -e "${YELLOW}Stopping Honua Server to seed CNG data...${NC}"
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" stop honua-server || return 1

    echo -e "${YELLOW}Seeding CNG conformance service...${NC}"
    local pg
    pg=$($COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" ps -q postgres) || return 1
    docker cp "$CNG_SEED_FILE" "$pg":/tmp/cng-seed.sql || return 1
    docker exec -i "$pg" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cng -f /tmp/cng-seed.sql >/dev/null || return 1

    echo -e "${YELLOW}Restarting Honua Server...${NC}"
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" up -d honua-server || return 1
    wait_for_health honua-server "$SERVER_HEALTH_TIMEOUT" || return 1

    echo -e "${GREEN}Honua Server healthy at ${BASE_URL}${NC}"
}

# --- Validators -----------------------------------------------------------

seed_pmtiles_serving() {
    # Provision the exact writer output as a published object. This proves the
    # supported serving route/provider path, not the admin publication workflow.
    local container digest
    container=$($COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" ps -q localstack) || return 1
    digest=$(sha256sum "$ARTIFACTS_DIR/honua.pmtiles" | cut -d' ' -f1) || return 1
    docker cp "$ARTIFACTS_DIR/honua.pmtiles" "$container":/tmp/cng-honua.pmtiles || return 1
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" exec -T localstack awslocal s3api put-object \
        --bucket honua-cng-fixtures --key pmtiles/cng/honua.pmtiles --body /tmp/cng-honua.pmtiles \
        --content-type application/vnd.pmtiles --metadata "operation=publish,cng-sha256=$digest,layerId=1000,serviceId=svc-cng-feature,publicationId=pub-cng-feature-1000,resourceId=res-cng-1000,storageBindingId=storage-cng-1000" >/dev/null || return 1
    $COMPOSE_CMD "${CNG_COMPOSE_ARGS[@]}" exec -T localstack awslocal s3api head-object \
        --bucket honua-cng-fixtures --key pmtiles/cng/honua.pmtiles \
        > "$RESULTS_DIR/pmtiles-s3-object.json" || return 1
    python3 scripts/conformance/cng/pmtiles_http.py --artifact "$ARTIFACTS_DIR/honua.pmtiles" \
        --object-metadata "$RESULTS_DIR/pmtiles-s3-object.json" --base-url "$BASE_URL"
}

validate_geoparquet() {
    echo -e "\n${BLUE}[GeoParquet] FeatureServer f=parquet -> gpq validate${NC}"
    local out="$ARTIFACTS_DIR/cng.parquet"
    local url="${BASE_URL}/rest/services/cng/FeatureServer/1000/query?where=1=1&outFields=*&f=parquet"
    local code
    code=$(curl -sS -o "$out" -w "%{http_code}" "$url")
    if [[ "$code" != "200" ]]; then
        GEOPARQUET_STATUS=1
        GEOPARQUET_DETAIL="FeatureServer returned HTTP ${code} for f=parquet (expected 200)"
        echo -e "${RED}${GEOPARQUET_DETAIL}${NC}"
        head -c 500 "$out"; echo
        return
    fi
    echo "Fetched $(wc -c < "$out") bytes"
    if gpq validate "$out" 2>&1 | tee "$RESULTS_DIR/gpq-validate.log"; then
        GEOPARQUET_STATUS=0
        GEOPARQUET_DETAIL="gpq validate passed (FeatureServer f=parquet)"
        echo -e "${GREEN}GeoParquet valid${NC}"
    else
        GEOPARQUET_STATUS=1
        GEOPARQUET_DETAIL="gpq validate reported non-conformant GeoParquet"
        echo -e "${RED}${GEOPARQUET_DETAIL}${NC}"
    fi
}

validate_flatgeobuf() {
    echo -e "\n${BLUE}[FlatGeobuf] FeatureServer f=fgb -> ogrinfo read-back${NC}"
    local out="$ARTIFACTS_DIR/cng.fgb"
    local url="${BASE_URL}/rest/services/cng/FeatureServer/1000/query?where=1=1&outFields=*&f=fgb"
    local code
    code=$(curl -sS -o "$out" -w "%{http_code}" "$url")
    if [[ "$code" != "200" ]]; then
        FLATGEOBUF_STATUS=1
        FLATGEOBUF_DETAIL="FeatureServer returned HTTP ${code} for f=fgb (expected 200)"
        echo -e "${RED}${FLATGEOBUF_DETAIL}${NC}"
        head -c 500 "$out"; echo
        return
    fi
    echo "Fetched $(wc -c < "$out") bytes"
    # Read every feature and reconcile the decoded count with the layer header.
    if python3 scripts/conformance/cng/flatgeobuf_readback.py "$out" \
        > "$RESULTS_DIR/ogrinfo-fgb.log" 2>&1; then
        FLATGEOBUF_STATUS=0
        FLATGEOBUF_DETAIL="ogrinfo read-back succeeded (FeatureServer f=fgb)"
        echo -e "${GREEN}FlatGeobuf valid${NC}"
    else
        FLATGEOBUF_STATUS=1
        FLATGEOBUF_DETAIL="ogrinfo failed to read back the FlatGeobuf payload"
        echo -e "${RED}${FLATGEOBUF_DETAIL}${NC}"
    fi
}

validate_pmtiles() {
    echo -e "\n${BLUE}[PMTiles] PMTilesWriter -> pmtiles verify${NC}"
    local pmt="$ARTIFACTS_DIR/honua.pmtiles"
    if [[ ! -f "$pmt" ]]; then
        PMTILES_STATUS=1
        PMTILES_DETAIL="artifact generator did not emit honua.pmtiles"
        echo -e "${RED}${PMTILES_DETAIL}${NC}"
        return
    fi
    if pmtiles verify "$pmt" 2>&1 | tee "$RESULTS_DIR/pmtiles-verify.log"; then
        PMTILES_STATUS=0
        PMTILES_DETAIL="pmtiles verify passed (honua PMTilesWriter)"
        echo -e "${GREEN}PMTiles valid${NC}"
    else
        PMTILES_STATUS=1
        PMTILES_DETAIL="pmtiles verify reported a malformed archive"
        echo -e "${RED}${PMTILES_DETAIL}${NC}"
    fi
}

validate_3dtiles() {
    echo -e "\n${BLUE}[3D Tiles] Tileset+GLB -> 3d-tiles-validator${NC}"
    local tileset="$ARTIFACTS_DIR/3dtiles/tileset.json"
    if [[ ! -f "$tileset" ]]; then
        TILES_STATUS=1
        TILES_DETAIL="artifact generator did not emit 3dtiles/tileset.json"
        echo -e "${RED}${TILES_DETAIL}${NC}"
        return
    fi
    # 3d-tiles-validator validates the tileset.json AND chains gltf-validator over
    # each referenced GLB content. Write a structured JSON report and treat any
    # entry with ERROR severity (or a non-zero numErrors) as a failure — the CLI
    # exit code alone is not a documented pass/fail contract.
    local report="$RESULTS_DIR/3d-tiles-validator.json"
    npx --yes "3d-tiles-validator@${TILES_VALIDATOR_VERSION}" --tilesetFile "$tileset" --reportFile "$report" \
        2>&1 | tee "$RESULTS_DIR/3d-tiles-validator.log"

    if [[ ! -f "$report" ]]; then
        TILES_STATUS=1
        TILES_DETAIL="3d-tiles-validator did not produce a report (toolchain failure)"
        echo -e "${RED}${TILES_DETAIL}${NC}"
        return
    fi

    local num_errors
    num_errors=$(jq -r '[.. | objects | select(.severity? == "ERROR")] | length' "$report" 2>/dev/null)
    num_errors="${num_errors:-1}"
    if [[ "$num_errors" == "0" ]]; then
        TILES_STATUS=0
        TILES_DETAIL="3d-tiles-validator passed (honua tileset + GLB, 0 errors)"
        echo -e "${GREEN}3D Tiles valid${NC}"
    else
        TILES_STATUS=1
        TILES_DETAIL="3d-tiles-validator reported ${num_errors} error(s)"
        echo -e "${RED}${TILES_DETAIL}${NC}"
    fi
}

validate_honua_consumer_artifacts() {
    echo -e "\n${BLUE}[Consumer] honua COG transcode + Zarr subset -> canonical oracles${NC}"
    # honua-server#4398: without these artifacts the COG and Zarr certification cells
    # have nothing honua-produced to validate and silently revert to grading
    # rio_cogeo's and xarray's own output. Gate the lane on their existence here so a
    # generator failure is a lane failure, not a quietly weaker fragment.
    local tif="$ARTIFACTS_DIR/honua.cog.tif"
    local evidence="$ARTIFACTS_DIR/honua-consumer-evidence.json"
    if [[ "$ARTIFACT_GEN_STATUS" -ne 0 ]]; then
        CONSUMER_STATUS=1
        CONSUMER_DETAIL="artifact generator exited ${ARTIFACT_GEN_STATUS}"
        echo -e "${RED}${CONSUMER_DETAIL}${NC}"
        return
    fi
    if [[ ! -s "$tif" || ! -s "$evidence" ]]; then
        CONSUMER_STATUS=1
        CONSUMER_DETAIL="artifact generator did not emit honua.cog.tif and honua-consumer-evidence.json"
        echo -e "${RED}${CONSUMER_DETAIL}${NC}"
        return
    fi
    local ranged full
    ranged=$(jq -r '.cog.observed_transfer.range_requests // 0' "$evidence")
    full=$(jq -r '.cog.observed_transfer.full_object_downloads // 1' "$evidence")
    if [[ "$ranged" -lt 1 || "$full" -ne 0 ]]; then
        CONSUMER_STATUS=1
        CONSUMER_DETAIL="honua read the source COG with ${ranged} range request(s) and ${full} whole-object download(s)"
        echo -e "${RED}${CONSUMER_DETAIL}${NC}"
        return
    fi
    CONSUMER_STATUS=0
    # Structural only. The value oracles for these artifacts (exact pixels, decoded
    # Zarr samples, coordinate axes, chunk pruning) live in
    # validate-canonical-artifacts.py, which exits non-zero when a hard-gated cell
    # does not pass; the workflow gates on that exit code too.
    CONSUMER_DETAIL="honua transcoded honua.cog.tif and decoded a Zarr subset over ${ranged} range request(s), 0 whole-object downloads; value oracles graded by validate-canonical-artifacts.py"
    echo -e "${GREEN}${CONSUMER_DETAIL}${NC}"
}

validate_geozarr_conventions() {
    echo -e "\n${BLUE}[GeoZarr] diagnostic conventions cell (GEOZARR-01..GEOZARR-06; claims_conformance=false)${NC}"
    local evidence="$ARTIFACTS_DIR/geozarr-consumer-evidence.json"
    local report="$RESULTS_DIR/geozarr-conventions-report.json"
    if [[ "$ARTIFACT_GEN_STATUS" -ne 0 ]]; then
        GEOZARR_STATUS=1
        GEOZARR_DETAIL="artifact generator exited ${ARTIFACT_GEN_STATUS}"
        echo -e "${RED}${GEOZARR_DETAIL}${NC}"
        return
    fi
    if [[ ! -s "$evidence" ]]; then
        GEOZARR_STATUS=1
        GEOZARR_DETAIL="geozarr-consumer-evidence.json missing or empty"
        echo -e "${RED}${GEOZARR_DETAIL}${NC}"
        return
    fi
    if python3 scripts/conformance/cng/geozarr_conventions.py evaluate \
        --evidence "$evidence" --output "$report" 2>&1 | tee "$RESULTS_DIR/geozarr-conventions.log"; then
        GEOZARR_STATUS=0
        GEOZARR_DETAIL="geozarr-conventions-v1 passed (GEOZARR-01..06; diagnostic, claims_conformance=false, outside frozen 24-row denominator)"
        echo -e "${GREEN}${GEOZARR_DETAIL}${NC}"
    else
        GEOZARR_STATUS=1
        GEOZARR_DETAIL="geozarr-conventions-v1 failed (see $RESULTS_DIR/geozarr-conventions.log)"
        echo -e "${RED}${GEOZARR_DETAIL}${NC}"
    fi
}

# --- Orchestration --------------------------------------------------------

install_tools || exit 1
preflight_python_fixture_dependencies || exit 1

# Inputs first: the artifact generator consumes the canonical COG and Zarr through
# honua's own readers, so they must exist before it runs.
echo -e "${YELLOW}Generating canonical COG, HDF5/netCDF, and Zarr inputs...${NC}"
if ! python3 scripts/conformance/cng/generate-canonical-fixtures.py --output "$ARTIFACTS_DIR" \
    2>&1 | tee "$RESULTS_DIR/canonical-fixture-gen.log"; then
    echo -e "${RED}Canonical input fixture generation failed${NC}"
    exit 1
fi

echo -e "${YELLOW}Generating GeoZarr diagnostic multiscale and negative fixtures...${NC}"
if ! python3 scripts/conformance/cng/geozarr_conventions.py generate --output "$ARTIFACTS_DIR" \
    2>&1 | tee "$RESULTS_DIR/geozarr-fixture-gen.log"; then
    echo -e "${RED}GeoZarr fixture generation failed${NC}"
    exit 1
fi

echo -e "${YELLOW}Generating honua-produced PMTiles, 3D Tiles and COG-transcode artifacts...${NC}"
# `pipefail` is already set at the top of this script, so this captures the
# generator's own exit status rather than tee's.
dotnet run --project scripts/conformance/cng/artifact-gen/Honua.Cng.ArtifactGen.csproj \
    -p:HonuaCngSourceRoot="${HONUA_CNG_SOURCE_ROOT:-$REPO_ROOT}" \
    -c Release -- "$ARTIFACTS_DIR" "$ARTIFACTS_DIR" 2>&1 | tee "$RESULTS_DIR/artifact-gen.log"
ARTIFACT_GEN_STATUS=$?

if ! bring_up_stack; then
    echo -e "${RED}Failed to bring up the CNG stack; live-format validation cannot run${NC}"
else
    validate_geoparquet
    validate_flatgeobuf
    if seed_pmtiles_serving; then
        PMTILES_HTTP_STATUS=0
        PMTILES_HTTP_DETAIL="exact archive provisioned through LocalStack S3 and resolved by Honua HEAD; canonical client range/whole-object budgets graded separately"
    else
        PMTILES_HTTP_STATUS=1
        PMTILES_HTTP_DETAIL="supported S3-backed route setup or exact archive identity check failed"
    fi
fi

# An optional real worker conversion never replaces the shared input store.
if [[ "${HONUA_CNG_DERIVED_ZARR:-false}" == "true" ]]; then
    python3 scripts/conformance/cng/rehearse-derived-zarr.py --artifacts "$ARTIFACTS_DIR" --base-url "$BASE_URL" \
        2>&1 | tee "$RESULTS_DIR/derived-zarr-setup.log"
    # The canonical nominated cell retains any setup failure as nonpass.
fi

validate_pmtiles
validate_3dtiles
validate_honua_consumer_artifacts
validate_geozarr_conventions

# --- Summary --------------------------------------------------------------

status_label() {
    case "$1" in
        0) echo "PASS" ;;
        1) echo "FAIL" ;;
        *) echo "NOT RUN" ;;
    esac
}

cat > "$SUMMARY_FILE" << EOF
# Cloud-Native-Geospatial (CNG) Conformance Results

**Execution Date**: $(date)
**Honua Server Version**: $(git describe --tags --always 2>/dev/null || echo "unknown")
**gpq Validator Pin**: ${GPQ_VERSION} (\`github.com/planetlabs/gpq/cmd/gpq\`)
**go-pmtiles Validator Pin**: ${GO_PMTILES_VERSION}
**3D Tiles Validator Pin**: ${TILES_VALIDATOR_VERSION}

## Per-format results

| Format | Source | Validator | Result | Detail |
|---|---|---|---|---|
| GeoParquet 1.1.0 | FeatureServer \`f=parquet\` | \`gpq validate\` | $(status_label $GEOPARQUET_STATUS) | $GEOPARQUET_DETAIL |
| PMTiles serving setup | Honua S3-backed route (LocalStack) | object identity + HEAD | $(status_label $PMTILES_HTTP_STATUS) | $PMTILES_HTTP_DETAIL |
| FlatGeobuf | FeatureServer \`f=fgb\` | \`ogrinfo -json -al -features\` | $(status_label $FLATGEOBUF_STATUS) | $FLATGEOBUF_DETAIL |
| PMTiles v3 | \`PMTilesWriter\` | \`pmtiles verify\` | $(status_label $PMTILES_STATUS) | $PMTILES_DETAIL |
| 3D Tiles 1.1 | \`TilesetDocumentWriter\` + \`GeometryTileBuilder\` | \`3d-tiles-validator\` + \`gltf_validator\` | $(status_label $TILES_STATUS) | $TILES_DETAIL |
| COG / Zarr consumer | \`CogTiffTileEncoder\` + \`ZarrSubsetReader\` | range-read accounting (value oracles in validate-canonical-artifacts.py) | $(status_label $CONSUMER_STATUS) | $CONSUMER_DETAIL |
| GeoZarr diagnostic | \`GeoZarrMetadataParser\` + \`GeoZarrMultiscaleResolver\` + \`GeoZarrDiscoveryProjection\` | \`geozarr_conventions.py evaluate\` (\`GEOZARR-01\`–\`06\`, \`claims_conformance=false\`) | $(status_label $GEOZARR_STATUS) | $GEOZARR_DETAIL |

## Consumer-format validation

COG and Zarr are consumer surfaces: Honua reads them, it does not publish them.
The canonical COG and Zarr files this lane generates are therefore third-party
*inputs*. Honua reads them back through \`CogMetadataExtractor\` and
\`ZarrSubsetReader\` over HTTP range requests, and the canonical clients grade
what Honua emitted — \`honua.cog.tif\` and the decoded Zarr subset recorded in
\`honua-consumer-evidence.json\` (honua-server#4398).

- **COG** — exportImage emits plain GeoTIFF; \`format=cog\` is rejected. The
  certification cells validate the transcoded tile, not the input fixture.
- **Zarr / GeoZarr** — read/transcode only; the certified cell is the decoded
  subset, checked against the fixture's declared formula and xarray's own slice.
- **HDF5 / netCDF** — input-only diagnostic; no Honua-produced artifact, so its
  cells cannot pass.
- **COPC** — read/transcode only.
EOF

echo -e "\n${BLUE}Summary written to ${SUMMARY_FILE}${NC}"
cat "$SUMMARY_FILE"

# Fail the lane if any hard-gated format did not pass. A "not run" outcome is
# also a failure: supported formats cannot be certified by skipped validators.
OVERALL=0
for s in $GEOPARQUET_STATUS $FLATGEOBUF_STATUS $PMTILES_STATUS $PMTILES_HTTP_STATUS $TILES_STATUS $CONSUMER_STATUS $GEOZARR_STATUS; do
    if [[ "$s" != "0" ]]; then
        OVERALL=1
    fi
done

if [[ $OVERALL -eq 0 ]]; then
    echo -e "\n${GREEN}All CNG conformance validators passed.${NC}"
else
    echo -e "\n${RED}One or more CNG conformance validators failed or did not run.${NC}"
fi

exit $OVERALL
