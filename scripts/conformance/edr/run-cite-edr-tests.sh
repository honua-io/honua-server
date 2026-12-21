#!/bin/bash

set -euo pipefail

CITE_COMPOSE_FILE="docker/cite/ogc-api-edr/compose.yml"
CITE_CONFIG_FILE="docker/cite/ogc-api-edr/config/test-run-props.xml"
CITE_SEED_FILE="docker/cite/ogc-api-edr/seed.sql"
ETS_PIN_FILE="scripts/conformance/edr/ets_pin.json"
CITE_RESULTS_DIR="${HONUA_CITE_EDR_RESULTS_DIR:-cite-edr-results}"
CITE_TIMEOUT="${HONUA_CITE_EDR_TIMEOUT:-2400}"
HEALTHCHECK_TIMEOUT="${HONUA_CITE_EDR_HEALTHCHECK_TIMEOUT:-300}"
HONUA_CITE_EDR_SERVER_PORT="${HONUA_CITE_EDR_SERVER_PORT:-8102}"
CLEANUP=true
INTERACTIVE=false
VERBOSE=false
SKIP_BUILD="${HONUA_CITE_SKIP_BUILD:-false}"
SKIP_ETS_BUILD="${HONUA_CITE_SKIP_ETS_BUILD:-false}"
REQUIRE_SERVER_PROVENANCE="${HONUA_CITE_REQUIRE_SERVER_PROVENANCE:-false}"
SERVER_BUILD_MODE="${HONUA_CITE_SERVER_BUILD_MODE:-}"
REQUESTED_SERVER_IMAGE="${HONUA_CITE_REQUESTED_SERVER_IMAGE:-}"

read_pin() { python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))[sys.argv[2]])' "$ETS_PIN_FILE" "$1"; }
ETS_COMMIT="$(read_pin sourceCommit)"
ETS_IMAGE="$(read_pin dockerImage)"
MAX_AGE_SECONDS="$(read_pin maxEvidenceAgeSeconds)"

parse_args() {
    local profile="diagnostic"
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --profile) profile="$2"; shift 2 ;;
            --no-cleanup) CLEANUP=false; shift ;;
            --interactive) INTERACTIVE=true; CLEANUP=false; shift ;;
            --verbose) VERBOSE=true; shift ;;
            --skip-build) SKIP_BUILD=true; shift ;;
            --help|-h) echo "Usage: $0 [--profile diagnostic] [--no-cleanup] [--interactive] [--verbose] [--skip-build]"; exit 0 ;;
            *) echo "Unknown option: $1" >&2; exit 2 ;;
        esac
    done
    [[ "$profile" == "diagnostic" ]] || { echo "Unsupported EDR CITE profile: $profile" >&2; exit 2; }
}

validate_environment() {
    local tool
    for tool in curl docker python3; do
        command -v "$tool" >/dev/null || { echo "$tool is required" >&2; exit 2; }
    done
    COMPOSE_CMD=(docker compose)
    docker compose version >/dev/null 2>&1 || COMPOSE_CMD=(docker-compose)
    [[ "$REQUIRE_SERVER_PROVENANCE" =~ ^(true|false)$ ]] || exit 2
    [[ "$SKIP_ETS_BUILD" =~ ^(true|false)$ ]] || exit 2
    CHECKED_OUT_SHA="$(git rev-parse HEAD 2>/dev/null || true)"
    TESTED_SHA="${HONUA_CITE_TESTED_GIT_SHA:-$CHECKED_OUT_SHA}"
    if [[ -z "$SERVER_BUILD_MODE" ]]; then
        [[ "$SKIP_BUILD" == "true" ]] && SERVER_BUILD_MODE="local-existing" || SERVER_BUILD_MODE="source-build"
    fi
    if [[ "$SERVER_BUILD_MODE" == "local-existing" || "${GITHUB_ACTIONS:-false}" == "true" ]]; then
        REQUIRE_SERVER_PROVENANCE=true
        [[ "$TESTED_SHA" =~ ^[0-9a-f]{40}$ ]] || { echo "Full 40-char HONUA_CITE_TESTED_GIT_SHA required" >&2; exit 2; }
    fi
    if [[ "$SERVER_BUILD_MODE" == "source-build" && -n "$(git status --porcelain --untracked-files=all)" ]]; then
        echo "Clean Git worktree required for source-build CITE evidence" >&2
        exit 2
    fi
}

cleanup() {
    local rc=$?
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" logs --no-color honua-server > "$CITE_RESULTS_DIR/honua-server.log" 2>&1 || true
    if [[ "$CLEANUP" == "true" ]]; then
        "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" --profile test down --remove-orphans --volumes >/dev/null 2>&1 || true
    fi
    return "$rc"
}

prepare_server() {
    if [[ "$SKIP_BUILD" == "true" ]]; then
        docker image inspect honua-server:latest >/dev/null
    else
        scripts/docker/build-with-github-packages.sh --build-arg "HONUA_GIT_SHA=$TESTED_SHA" -t honua-server:latest .
    fi
    mkdir -p "$CITE_RESULTS_DIR"
    [[ -z "$(find "$CITE_RESULTS_DIR" -mindepth 1 -print -quit)" ]] || { echo "Results dir must be empty: $CITE_RESULTS_DIR" >&2; exit 2; }
    mkdir -p "$CITE_RESULTS_DIR/raw"
    cp "$CITE_CONFIG_FILE" "$CITE_RESULTS_DIR/test-run-props.xml"
    export HONUA_CITE_EDR_RESULTS_PATH="$(cd "$CITE_RESULTS_DIR" && pwd)"
    export HONUA_CITE_HOST_UID="$(id -u)" HONUA_CITE_HOST_GID="$(id -g)" HONUA_CITE_EDR_SERVER_PORT
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" --profile test down --remove-orphans --volumes >/dev/null 2>&1 || true
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" up -d postgres honua-server
}

record_server_provenance() {
    local cid iid extra=()
    cid="$("${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" ps --all -q honua-server | sed '/^$/d')"
    [[ "$(wc -l <<< "$cid")" -eq 1 && -n "$cid" ]] || { echo "Expected exactly one honua-server container" >&2; exit 2; }
    iid="$(docker inspect --format '{{.Image}}' "$cid")"
    docker image inspect "$iid" > "$CITE_RESULTS_DIR/honua-server-image-inspect.json"
    [[ "$REQUIRE_SERVER_PROVENANCE" == "true" ]] && extra+=(--require-tested-git-sha)
    python3 scripts/conformance/cite/write_wps20_provenance.py \
        --tested-git-sha "$TESTED_SHA" --checkout-git-sha "$CHECKED_OUT_SHA" \
        --server-container-id "$cid" --server-image-id "$iid" \
        --server-build-mode "$SERVER_BUILD_MODE" --requested-server-image "$REQUESTED_SERVER_IMAGE" \
        --image-inspect "$CITE_RESULTS_DIR/honua-server-image-inspect.json" \
        --output "$CITE_RESULTS_DIR/honua-server-provenance.json" "${extra[@]}"
}

wait_for_server() {
    local deadline=$((SECONDS + HEALTHCHECK_TIMEOUT))
    until curl -sfm 5 "http://localhost:${HONUA_CITE_EDR_SERVER_PORT}/healthz/ready" >/dev/null; do
        (( SECONDS < deadline )) || { echo "Timed out waiting for Honua Server" >&2; exit 2; }
        sleep 5
    done
}

# The server's first boot creates the schema; it is stopped while the coverages are written so
# it reads the seeded catalog when it starts again.
seed_coverages() {
    wait_for_server
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" stop honua-server
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" exec -T postgres \
        psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite_edr < "$CITE_SEED_FILE" >/dev/null
    "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" up -d honua-server
}

preflight_edr_endpoints() {
    local base="http://localhost:${HONUA_CITE_EDR_SERVER_PORT}"
    wait_for_server
    curl -sSfm 20 -H 'Accept: application/json' "${base}/edr" > "$CITE_RESULTS_DIR/landing-page.json"
    curl -sSfm 20 -H 'Accept: application/json' "${base}/edr/conformance" > "$CITE_RESULTS_DIR/conformance.json"
    curl -sSfm 20 -H 'Accept: application/json' "${base}/edr/collections" > "$CITE_RESULTS_DIR/collections.json"
    python3 -c 'import json,sys; cols=json.load(open(sys.argv[1])).get("collections",[]); sys.exit(0 if cols else 1)' \
        "$CITE_RESULTS_DIR/collections.json" || {
        echo "No EDR-visible raster collection seeded at /edr/collections; refusing empty ETS run" >&2
        exit 2
    }
}

run_ets_and_parse() {
    if [[ "$SKIP_ETS_BUILD" == "true" ]]; then
        docker run --rm --entrypoint cat "$ETS_IMAGE" /opt/ets/PROVENANCE | grep -Fxq "commit=${ETS_COMMIT}" \
            || { echo "ETS image commit does not match pinned ${ETS_COMMIT}" >&2; exit 2; }
    else
        "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" --profile test build cite-runner
    fi
    docker run --rm --entrypoint cat "$ETS_IMAGE" /opt/ets/PROVENANCE > "$CITE_RESULTS_DIR/ets-provenance.txt"
    docker image inspect "$ETS_IMAGE" > "$CITE_RESULTS_DIR/ets-image-inspect.json"
    if [[ "$INTERACTIVE" == "true" ]]; then
        echo "Interactive mode ready at http://localhost:${HONUA_CITE_EDR_SERVER_PORT}/edr"
        tail -f /dev/null
    fi
    local started completed rc=0 parse_rc=0 run_url=""
    started="$(date -u +'%Y-%m-%dT%H:%M:%SZ')"
    timeout "$CITE_TIMEOUT" "${COMPOSE_CMD[@]}" -f "$CITE_COMPOSE_FILE" --profile test run --rm cite-runner > "$CITE_RESULTS_DIR/ets-runner.log" 2>&1 || rc=$?
    completed="$(date -u +'%Y-%m-%dT%H:%M:%SZ')"
    [[ -n "${GITHUB_RUN_ID:-}" ]] && run_url="${GITHUB_SERVER_URL:-}/${GITHUB_REPOSITORY:-}/actions/runs/${GITHUB_RUN_ID}"
    python3 scripts/conformance/edr/parse_edr_results.py \
        --input "$CITE_RESULTS_DIR/raw" --provenance "$CITE_RESULTS_DIR/honua-server-provenance.json" \
        --config "$CITE_RESULTS_DIR/test-run-props.xml" --ets-provenance "$CITE_RESULTS_DIR/ets-provenance.txt" \
        --summary "$CITE_RESULTS_DIR/cite-edr-summary.md" --json "$CITE_RESULTS_DIR/cite-edr-diagnostic.json" \
        --ets-exit-code "$rc" --started-at "$started" --completed-at "$completed" \
        --run-url "$run_url" --max-age-seconds "$MAX_AGE_SECONDS" || parse_rc=$?
    if [[ "$VERBOSE" == "true" || "$parse_rc" -ne 0 ]]; then
        cat "$CITE_RESULTS_DIR/ets-runner.log"
    fi
    [[ "$rc" -eq 124 ]] && exit 124
    exit "$parse_rc"
}

source "$(dirname "${BASH_SOURCE[0]}")/../../ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$CITE_COMPOSE_FILE"
parse_args "$@"
validate_environment
trap cleanup EXIT
prepare_server
seed_coverages
record_server_provenance
preflight_edr_endpoints
run_ets_and_parse
