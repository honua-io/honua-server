#!/usr/bin/env bash
# OGC SensorThings API 1.0 CITE conformance runner (ogccite/ets-sta10:1.5).

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(cd "$SCRIPT_DIR/../../.." && pwd)"
COMPOSE_FILE="$PROJECT_ROOT/docker/cite/sta10/compose.yml"
SEED_FILE="$PROJECT_ROOT/docker/cite/sta10/seed.json"
BASELINE_FILE="$SCRIPT_DIR/sta10-baseline.json"
PARSER_SCRIPT="$SCRIPT_DIR/parse_sta10_results.py"

PROFILE="default"
STA10_LEVEL=3
SKIP_BUILD="${HONUA_CITE_SKIP_BUILD:-false}"
NO_CLEANUP=false
VERBOSE=false
RESULTS_DIR="${HONUA_CITE_STA10_RESULTS_DIR:-$PROJECT_ROOT/cite-sta10-results}"
SERVER_IMAGE="${HONUA_CITE_SERVER_IMAGE:-honua-server:latest}"
SERVER_PORT="${HONUA_CITE_STA10_SERVER_PORT:-8102}"
TEAMENGINE_PORT="${HONUA_CITE_STA10_TEAMENGINE_PORT:-8099}"
CITE_TIMEOUT="${CITE_TIMEOUT:-1800}"
STA_ROOT_URL="http://127.0.0.1:${SERVER_PORT}/sta/v1.1"
COMPOSE_PROJECT="honua-sta10-$(printf '%s' "$PROJECT_ROOT" | sha256sum | cut -c1-12)"

log() { echo "[cite-sta10] $*"; }
die() { echo "[cite-sta10] ERROR: $*" >&2; exit 1; }

usage() {
    cat <<EOF
Usage: $(basename "$0") [OPTIONS]
  --profile <default|core|cud|full|strict>  STA 1.0 profile (default: default)
  --skip-build                              Skip building honua-server image
  --no-cleanup | --keep-running             Leave containers running after tests
  --results-dir <dir>                       Results output directory
  --image <ref>                             Override Honua server image
  --verbose                                 Print parsed summary
  -h, --help                                Show this help
EOF
}

parse_cli() {
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --profile) PROFILE="$2"; shift 2 ;;
            --skip-build) SKIP_BUILD=true; shift ;;
            --no-cleanup|--keep-running) NO_CLEANUP=true; shift ;;
            --results-dir) RESULTS_DIR="$2"; shift 2 ;;
            --image) SERVER_IMAGE="$2"; shift 2 ;;
            --verbose) VERBOSE=true; shift ;;
            -h|--help) usage; exit 0 ;;
            *) die "Unknown option: $1" ;;
        esac
    done
    case "$PROFILE" in
        core|level-1) STA10_LEVEL=1 ;;
        cud|level-2) STA10_LEVEL=2 ;;
        default|full|level-3|strict) STA10_LEVEL=3 ;;
        *) die "Unsupported STA 1.0 CITE profile: $PROFILE" ;;
    esac
}

compose_cmd() {
    HONUA_CITE_SERVER_IMAGE="$SERVER_IMAGE" \
    HONUA_CITE_STA10_LEVEL="$STA10_LEVEL" \
    HONUA_CITE_STA10_PROFILE="$PROFILE" \
        docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" "$@"
}

cleanup_stack() {
    if [[ "$NO_CLEANUP" == "true" ]]; then
        log "Leaving compose stack running (--no-cleanup)."
        return
    fi
    log "Cleaning up containers and volumes..."
    compose_cmd --profile test down -v --remove-orphans >/dev/null 2>&1 || true
}

build_server_if_needed() {
    if [[ "$SKIP_BUILD" == "true" ]]; then
        log "Skipping Docker build (using $SERVER_IMAGE)"
        docker image inspect "$SERVER_IMAGE" >/dev/null 2>&1 || die "Image not found: $SERVER_IMAGE"
        return
    fi
    log "Building Honua Server JIT image ($SERVER_IMAGE)..."
    local args=(build -f "$PROJECT_ROOT/Dockerfile" -t "$SERVER_IMAGE")
    [[ -n "${GITHUB_TOKEN:-}" ]] && args+=(--secret "id=github_token,env=GITHUB_TOKEN")
    [[ -n "${GITHUB_ACTOR:-}" ]] && args+=(--build-arg "GITHUB_ACTOR=$GITHUB_ACTOR")
    docker buildx "${args[@]}" --load "$PROJECT_ROOT"
}

wait_for_http() {
    local label="$1" url="$2" max_wait="$3" elapsed=0
    while (( elapsed < max_wait )); do
        if curl -fsS "$url" >/dev/null 2>&1; then
            log "$label is ready."
            return 0
        fi
        sleep 2
        elapsed=$((elapsed + 2))
    done
    die "Timed out waiting for $label at $url"
}

seed_sta10_fixture() {
    log "Clearing STA rows and resetting STA sequences..."
    compose_cmd exec -T postgres psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite_sta10 <<'SQL' >/dev/null
TRUNCATE TABLE
    honua.sta_observation,
    honua.sta_datastream,
    honua.sta_historical_location_location,
    honua.sta_historical_location,
    honua.sta_thing_location,
    honua.sta_feature_of_interest,
    honua.sta_location,
    honua.sta_observed_property,
    honua.sta_sensor,
    honua.sta_thing
RESTART IDENTITY CASCADE;
SQL

    wait_for_http "STA v1.1 service root" "$STA_ROOT_URL" 60
    log "Seeding official OGC STA 1.0 precondition fixture via Deep Insert..."
    local status
    status="$(curl -sS -o "$RESULTS_DIR/seed-response.json" -w "%{http_code}" \
        -X POST "${STA_ROOT_URL}/Things" \
        -H "Content-Type: application/json" \
        --data-binary "@$SEED_FILE")"
    [[ "$status" == "201" ]] || die "Deep insert seed failed with HTTP $status ($(cat "$RESULTS_DIR/seed-response.json"))"
    curl -fsS "${STA_ROOT_URL}/Observations(1)/resultTime/\$value" >/dev/null \
        || die "Precondition check failed: Observations(1)/resultTime/\$value not readable"
}

run_ets_and_extract() {
    log "Running OGC STA 1.0 CITE suite (profile=$PROFILE, level=$STA10_LEVEL)..."
    local attempt=1
    while true; do
        compose_cmd rm -f -s cite-runner >/dev/null 2>&1 || true
        local runner_rc=0
        if HONUA_CITE_SERVER_IMAGE="$SERVER_IMAGE" \
            HONUA_CITE_STA10_LEVEL="$STA10_LEVEL" \
            HONUA_CITE_STA10_PROFILE="$PROFILE" \
            timeout "$CITE_TIMEOUT" docker compose -p "$COMPOSE_PROJECT" -f "$COMPOSE_FILE" \
            --profile test up --force-recreate --exit-code-from cite-runner cite-runner; then
            break
        else
            runner_rc=$?
        fi
        if [[ $runner_rc -eq 124 ]]; then
            echo "[cite-sta10] ERROR: CITE runner timed out after ${CITE_TIMEOUT}s" >&2
            compose_cmd stop cite-runner >/dev/null 2>&1 || true
            exit 124
        fi
        (( attempt >= 2 )) && die "CITE runner failed after $attempt attempt(s)"
        log "CITE runner attempt $attempt failed; retrying once..."
        attempt=$((attempt + 1))
        sleep 10
    done

    local runner_id
    runner_id="$(compose_cmd ps -aq cite-runner 2>/dev/null | tail -n 1 || true)"
    [[ -n "$runner_id" ]] || die "Could not locate cite-runner container to extract results"
    docker cp "${runner_id}:/root/te_base/users/cite/logs/." "$RESULTS_DIR/"
}

evaluate_results() {
    local summary_md="$RESULTS_DIR/cite-sta10-summary.md"
    local report_json="$RESULTS_DIR/cite-sta10-results.json"
    local server_ver="${HONUA_CITE_TESTED_GIT_SHA:-$(git -C "$PROJECT_ROOT" describe --tags --always 2>/dev/null || echo "unknown")}"
    local results_xml
    results_xml="$(find "$RESULTS_DIR" -type f -name "testng-results.xml" 2>/dev/null | sort | tail -n 1 || true)"
    [[ -n "$results_xml" && -f "$results_xml" ]] || die "No testng-results.xml found under $RESULTS_DIR"

    set +e
    python3 "$PARSER_SCRIPT" \
        --input "$results_xml" \
        --baseline "$BASELINE_FILE" \
        --profile "$PROFILE" \
        --json-out "$report_json" \
        --summary-out "$summary_md" \
        --sta-root-url "$STA_ROOT_URL" \
        --server-version "$server_ver" \
        --generator "$0"
    local parse_rc=$?
    set -e

    echo "Summary report saved to: $summary_md"
    if [[ "$VERBOSE" == "true" && -f "$summary_md" ]]; then
        cat "$summary_md"
    fi
    return "$parse_rc"
}

main() {
    parse_cli "$@"
    trap cleanup_stack EXIT
    rm -rf "$RESULTS_DIR"
    mkdir -p "$RESULTS_DIR"
    build_server_if_needed

    log "Starting PostgreSQL and Honua Server..."
    compose_cmd up -d postgres honua-server
    wait_for_http "Honua Server healthz/ready" "http://127.0.0.1:${SERVER_PORT}/healthz/ready" 120
    seed_sta10_fixture

    log "Starting TeamEngine..."
    compose_cmd up -d cite-engine
    wait_for_http "TeamEngine" "http://127.0.0.1:${TEAMENGINE_PORT}/teamengine" 180

    run_ets_and_extract
    evaluate_results
    log "CITE conformance testing completed successfully!"
}

main "$@"
