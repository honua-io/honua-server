#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CONFIG_PATH="${SCRIPT_DIR}/config.json"
EVALUATOR="${SCRIPT_DIR}/evaluate_geotiff11.py"
OUTPUT_DIR="${OUTPUT_DIR:-geotiff11-cite-results}"
ETS_JAR=""
BASE_URL="${HONUA_BASE_URL:-}"
SERVICE_ID="${HONUA_GEOTIFF_SERVICE_ID:-cite}"
COVERAGE_ID="${HONUA_GEOTIFF_COVERAGE_ID:-canonical}"
COLLECTION_ID="${HONUA_GEOTIFF_COLLECTION_ID:-${COVERAGE_ID}}"
LAYER_ID="${HONUA_GEOTIFF_LAYER_ID:-0}"
COG_LAYER_ID="${HONUA_GEOTIFF_COG_LAYER_ID:-${LAYER_ID}}"
COG_ARTIFACT_ID="${HONUA_GEOTIFF_COG_ARTIFACT_ID:-}"
SERVER_IMAGE="${SERVER_IMAGE:-}"
SOURCE_SHA="${SOURCE_SHA:-}"
CANDIDATE_CUT_AT="${CANDIDATE_CUT_AT:-}"
OBSERVED_ETS_SHA="${OBSERVED_ETS_SHA:-}"
ALLOW_UNWIRED="false"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --output-dir) OUTPUT_DIR="$2"; shift 2 ;;
        --ets-jar) ETS_JAR="$2"; shift 2 ;;
        --base-url) BASE_URL="$2"; shift 2 ;;
        --observed-ets-sha) OBSERVED_ETS_SHA="$2"; shift 2 ;;
        --config) CONFIG_PATH="$2"; shift 2 ;;
        --allow-unwired) ALLOW_UNWIRED="true"; shift ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done

mkdir -p "${OUTPUT_DIR}"
python3 "${EVALUATOR}" --config "${CONFIG_PATH}" --check-config

CANDIDATE_ARGS=()
if [[ -n "${SERVER_IMAGE}" || -n "${SOURCE_SHA}" || -n "${CANDIDATE_CUT_AT}" ]]; then
    CANDIDATE_ARGS=(
        --server-image "${SERVER_IMAGE}"
        --source-sha "${SOURCE_SHA}"
        --candidate-cut-at "${CANDIDATE_CUT_AT}"
    )
fi

if [[ -z "${BASE_URL}" || -z "${ETS_JAR}" ]]; then
    echo "NOT RUN: missing --base-url or --ets-jar; emitting not-run evidence and failing closed." >&2
    if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
        printf '### GeoTIFF 1.1 ETS: NOT RUN\n\nNo live candidate `base_url` or ETS JAR was supplied; refusing to report green.\n' >> "${GITHUB_STEP_SUMMARY}"
    fi
    ETS_SHA_ARGS=()
    if [[ -n "${OBSERVED_ETS_SHA}" ]]; then
        ETS_SHA_ARGS=(--observed-ets-sha "${OBSERVED_ETS_SHA}")
    fi
    UNWIRED_ARGS=()
    if [[ "${ALLOW_UNWIRED}" == "true" ]]; then
        UNWIRED_ARGS=(--allow-unwired)
    fi
    python3 "${EVALUATOR}" \
        --config "${CONFIG_PATH}" \
        "${CANDIDATE_ARGS[@]}" \
        "${ETS_SHA_ARGS[@]}" \
        "${UNWIRED_ARGS[@]}" \
        --output "${OUTPUT_DIR}/evidence.json"
    exit $?
fi

if [[ ! -f "${ETS_JAR}" ]]; then
    echo "ETS console JAR not found: ${ETS_JAR}" >&2
    exit 2
fi

if [[ -z "${OBSERVED_ETS_SHA}" ]]; then
    echo "Missing --observed-ets-sha (or OBSERVED_ETS_SHA) when scoring executed ETS results." >&2
    exit 2
fi

mapfile -t OPS < <(python3 - "${CONFIG_PATH}" <<'PY'
import json, sys
cfg = json.load(open(sys.argv[1], encoding="utf-8"))
for op in cfg["operations"]:
    if op["applicability"] == "applicable":
        print(op["id"] + "\t" + op["requestTemplate"])
PY
)

for entry in "${OPS[@]}"; do
    op_id="${entry%%$'\t'*}"
    template="${entry#*$'\t'}"
    op_dir="${OUTPUT_DIR}/${op_id}"
    rm -rf "${op_dir}"

    target_id="${LAYER_ID}"
    if [[ "${op_id}" == "cloud-raster.get-tile.tiff" ]]; then
        target_id="${COG_LAYER_ID}"
    fi
    url="${template//\{baseUrl\}/${BASE_URL}}"
    url="${url//\{serviceId\}/${SERVICE_ID}}"
    url="${url//\{coverageId\}/${COVERAGE_ID}}"
    url="${url//\{collectionId\}/${COLLECTION_ID}}"
    url="${url//\{id\}/${target_id}}"
    url="${url//\{bbox\}/-180,-90,180,90}"
    if [[ "${op_id}" == "cloud-raster.cog-artifact-proxy" ]]; then
        if [[ -z "${COG_ARTIFACT_ID}" ]]; then
            echo "Skipping ${op_id}: HONUA_GEOTIFF_COG_ARTIFACT_ID not set (recorded as missing_raw_result)."
            continue
        fi
        url="${url//\{artifactId\}/${COG_ARTIFACT_ID}}"
    fi

    mkdir -p "${op_dir}"
    curl --fail --silent --show-error --location --max-time 60 -o "${op_dir}/response.tif" "${url}"
    sha256sum "${op_dir}/response.tif" > "${op_dir}/response.tif.sha256"
    python3 "${EVALUATOR}" --config "${CONFIG_PATH}" --emit-props "${op_dir}/test-run-props.xml" --iut "${op_dir}/response.tif"
    java -jar "${ETS_JAR}" -o "${op_dir}/ets-raw" "${op_dir}/test-run-props.xml"
    latest_xml="$(find "${op_dir}/ets-raw" -name 'testng-results.xml' -print | sort | tail -n 1)"
    if [[ -n "${latest_xml}" && -f "${latest_xml}" ]]; then
        cp "${latest_xml}" "${op_dir}/testng-results.xml"
    fi
done

python3 "${EVALUATOR}" \
    --config "${CONFIG_PATH}" \
    --results-dir "${OUTPUT_DIR}" \
    "${CANDIDATE_ARGS[@]}" \
    --observed-ets-sha "${OBSERVED_ETS_SHA}" \
    --output "${OUTPUT_DIR}/evidence.json"
