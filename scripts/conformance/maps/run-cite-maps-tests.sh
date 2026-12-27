#!/usr/bin/env bash
set -euo pipefail

CITE_COMPOSE_FILE="docker/cite/ogc-api-maps/compose.yml"
CITE_CONFIG_FILE="docker/cite/ogc-api-maps/config/test-run-props.xml"
CITE_SEED_FILE="docker/cite/ogc-api-maps/seed.sql"
ETS_PIN_FILE="scripts/conformance/maps/ets_pin.json"
CITE_RESULTS_DIR="${HONUA_CITE_MAPS_RESULTS_DIR:-cite-maps-results}"
CITE_TIMEOUT="${HONUA_CITE_MAPS_TIMEOUT:-2400}"
HEALTHCHECK_TIMEOUT="${HONUA_CITE_MAPS_HEALTHCHECK_TIMEOUT:-300}"
HONUA_CITE_MAPS_SERVER_PORT="${HONUA_CITE_MAPS_SERVER_PORT:-8103}"
CLEANUP=true
VERBOSE=false
SKIP_BUILD="${HONUA_CITE_SKIP_BUILD:-false}"

read_pin() {
    python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))[sys.argv[2]])' "$ETS_PIN_FILE" "$1"
}

ETS_COMMIT="$(read_pin sourceCommit)"
ETS_IMAGE="$(read_pin dockerImage)"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --profile)
            [[ "$2" == "diagnostic" ]] || { echo "Unsupported Maps CITE profile: $2" >&2; exit 2; }
            shift 2
            ;;
        --no-cleanup) CLEANUP=false; shift ;;
        --verbose) VERBOSE=true; shift ;;
        --skip-build) SKIP_BUILD=true; shift ;;
        --help|-h) echo "Usage: $0 [--profile diagnostic] [--no-cleanup] [--verbose] [--skip-build]"; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done

COMPOSE_CMD=(docker compose)
docker compose version >/dev/null 2>&1 || COMPOSE_CMD=(docker-compose)

cleanup() {
    local rc=$?
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" logs --no-color honua-server > "$CITE_RESULTS_DIR/honua-server.log" 2>&1 || true
    if [[ "$CLEANUP" == "true" ]]; then
        "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" --profile test down --remove-orphans --volumes >/dev/null 2>&1 || true
    fi
    return "$rc"
}

wait_for_server() {
    local deadline=$((SECONDS + HEALTHCHECK_TIMEOUT))
    until curl -fsS "http://127.0.0.1:${HONUA_CITE_MAPS_SERVER_PORT}/healthz/ready" >/dev/null 2>&1; do
        (( SECONDS < deadline )) || { echo "Timed out waiting for Honua server readiness" >&2; exit 2; }
        sleep 5
    done
}

seed_collections() {
    wait_for_server
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" stop honua-server
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" exec -T postgres \
        psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite_maps < "$CITE_SEED_FILE" >/dev/null
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" up -d honua-server
}

preflight_maps_endpoints() {
    local base="http://127.0.0.1:${HONUA_CITE_MAPS_SERVER_PORT}"
    wait_for_server
    curl -sSfm 20 -H 'Accept: application/json' "${base}/ogc/maps" > "$CITE_RESULTS_DIR/landing-page.json"
    curl -sSfm 20 -H 'Accept: application/json' "${base}/ogc/maps/conformance" > "$CITE_RESULTS_DIR/conformance.json"
    curl -sSfm 20 -H 'Accept: application/json' "${base}/ogc/maps/collections" > "$CITE_RESULTS_DIR/collections.json"
    python3 -c 'import json,sys; cols=json.load(open(sys.argv[1])).get("collections",[]); sys.exit(0 if cols else 1)' \
        "$CITE_RESULTS_DIR/collections.json" || {
        echo "No Maps-visible collections seeded at /ogc/maps/collections; refusing empty ETS run" >&2
        exit 2
    }
}

source "$(dirname "${BASH_SOURCE[0]}")/../../ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$CITE_COMPOSE_FILE"
trap cleanup EXIT

TESTED_SHA="${HONUA_CITE_TESTED_GIT_SHA:-$(git rev-parse HEAD)}"
if [[ "$SKIP_BUILD" == "true" ]]; then
    docker image inspect honua-server:latest >/dev/null
else
    scripts/docker/build-with-github-packages.sh --build-arg "HONUA_GIT_SHA=$TESTED_SHA" -t honua-server:latest .
fi

mkdir -p "$CITE_RESULTS_DIR/raw"
cp "$CITE_CONFIG_FILE" "$CITE_RESULTS_DIR/test-run-props.xml"
export HONUA_CITE_MAPS_RESULTS_PATH="$(cd "$CITE_RESULTS_DIR" && pwd)"
export HONUA_CITE_HOST_UID="$(id -u)"
export HONUA_CITE_HOST_GID="$(id -g)"
export HONUA_CITE_MAPS_SERVER_PORT

"${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" --profile test down --remove-orphans --volumes >/dev/null 2>&1 || true
"${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" up -d postgres honua-server
seed_collections
preflight_maps_endpoints

docker build --build-arg "ETS_COMMIT=${ETS_COMMIT}" -f docker/cite/ogc-api-maps/Dockerfile.ets -t "${ETS_IMAGE}" docker/cite/ogc-api-maps
ets_rc=0
timeout "${CITE_TIMEOUT}" "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" --profile test run --rm cite-maps-runner > "$CITE_RESULTS_DIR/ets-runner.log" 2>&1 || ets_rc=$?

latest_xml="$(find "$CITE_RESULTS_DIR/raw" -name 'testng-results.xml' -print | sort | tail -n 1)"
if [[ -z "${latest_xml}" || ! -f "${latest_xml}" ]]; then
    cat "$CITE_RESULTS_DIR/ets-runner.log" >&2 || true
    echo "No testng-results.xml produced by ets-ogcapi-maps10" >&2
    exit 2
fi
cp "${latest_xml}" "$CITE_RESULTS_DIR/testng-results.xml"

parse_rc=0
python3 scripts/conformance/maps/evaluate_maps10.py \
    --pin "$ETS_PIN_FILE" \
    --results-xml "$CITE_RESULTS_DIR/testng-results.xml" \
    --source-sha "$TESTED_SHA" \
    --server-image "${HONUA_CITE_REQUESTED_SERVER_IMAGE:-}" \
    --observed-ets-sha "$ETS_COMMIT" \
    --output "$CITE_RESULTS_DIR/maps10-evidence.json" \
    --summary "$CITE_RESULTS_DIR/cite-maps-summary.md" \
    --diagnostic-mode || parse_rc=$?

if [[ "$VERBOSE" == "true" || "$parse_rc" -ne 0 ]]; then
    cat "$CITE_RESULTS_DIR/ets-runner.log"
fi
[[ "$ets_rc" -eq 124 ]] && exit 124
exit "$parse_rc"
