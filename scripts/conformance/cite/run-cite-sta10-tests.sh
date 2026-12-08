#!/bin/bash

# OGC SensorThings API 1.0 CITE conformance testing script for Honua Server
# Runs the official OGC Compliance and Interoperability Testing & Evaluation (CITE) suite (ets-sta10)

set -euo pipefail

# Colors for output
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m' # No Color

# Configuration
CITE_COMPOSE_FILE="docker/cite/sta10/compose.yml"
source "$(dirname "${BASH_SOURCE[0]}")/../../ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$CITE_COMPOSE_FILE"
CITE_RESULTS_DIR="cite-sta10-results"
CITE_RESULTS_CONTAINER_DIR="/root/te_base/users/cite/logs"
CITE_TIMEOUT=1800  # 30 minutes timeout
HONUA_HEALTHCHECK_TIMEOUT=300  # 5 minutes
POSTGRES_HEALTHCHECK_TIMEOUT=120  # 2 minutes
HONUA_CITE_STA10_SERVER_PORT="${HONUA_CITE_STA10_SERVER_PORT:-8102}"
HONUA_CITE_STA10_TEAMENGINE_PORT="${HONUA_CITE_STA10_TEAMENGINE_PORT:-8099}"
HONUA_CITE_STA10_POSTGRES_PORT="${HONUA_CITE_STA10_POSTGRES_PORT:-5448}"
export HONUA_CITE_STA10_SERVER_PORT HONUA_CITE_STA10_TEAMENGINE_PORT HONUA_CITE_STA10_POSTGRES_PORT
PASSED_TESTS=0
FAILED_TESTS=0
SKIPPED_TESTS=0
CANTTELL_TESTS=0
TOTAL_TESTS=0
RESULTS_SOURCE_DIR=""

echo -e "${BLUE}OGC SensorThings API 1.0 CITE Conformance Tests${NC}"
echo "================================================="

# Parse command line options
CLEANUP=true
INTERACTIVE=false
VERBOSE=false
PROFILE="default"
SKIP_BUILD="${HONUA_CITE_SKIP_BUILD:-false}"

while [[ $# -gt 0 ]]; do
    case $1 in
        --no-cleanup)
            CLEANUP=false
            shift
            ;;
        --interactive)
            INTERACTIVE=true
            shift
            ;;
        --verbose)
            VERBOSE=true
            shift
            ;;
        --profile)
            PROFILE="$2"
            shift 2
            ;;
        --skip-build)
            SKIP_BUILD=true
            shift
            ;;
        --help|-h)
            echo "Usage: $0 [OPTIONS]"
            echo ""
            echo "Options:"
            echo "  --no-cleanup      Don't cleanup containers after tests"
            echo "  --interactive     Run in interactive mode (keep containers running)"
            echo "  --verbose         Enable verbose logging"
            echo "  --profile PROF    Use specific CITE profile: default|full|level-3, cud|level-2, core|level-1 (default: default)"
            echo "  --skip-build      Reuse existing honua-server:latest image"
            echo "  --help, -h        Show this help"
            echo ""
            echo "Examples:"
            echo "  $0                        Run full STA 1.0 CITE suite (levels 1-3) with cleanup"
            echo "  $0 --no-cleanup           Run tests and keep containers for debugging"
            echo "  $0 --interactive          Run and keep everything running for manual testing"
            echo "  $0 --profile core         Run Sensing Core (level 1) only"
            exit 0
            ;;
        *)
            echo -e "${RED}Unknown option: $1${NC}"
            exit 1
            ;;
    esac
done

case "$PROFILE" in
    default|full|level-3|strict)
        STA10_LEVEL="3"
        ;;
    cud|level-2)
        STA10_LEVEL="2"
        ;;
    core|level-1)
        STA10_LEVEL="1"
        ;;
    *)
        echo -e "${RED}Unsupported STA 1.0 CITE profile: ${PROFILE}${NC}"
        echo "Supported profiles: default, full, level-3, strict, cud, level-2, core, level-1"
        exit 1
        ;;
esac

export HONUA_CITE_STA10_LEVEL="$STA10_LEVEL"
export HONUA_CITE_STA10_PROFILE="$PROFILE"

# Check prerequisites
echo -e "${YELLOW}Checking prerequisites...${NC}"

if ! command -v docker &> /dev/null; then
    echo -e "${RED}Docker not found. Please install Docker${NC}"
    exit 1
fi

if ! command -v docker-compose &> /dev/null && ! command -v docker compose &> /dev/null; then
    echo -e "${RED}Docker Compose not found. Please install Docker Compose${NC}"
    exit 1
fi

if command -v docker-compose &> /dev/null; then
    COMPOSE_CMD="docker-compose"
else
    COMPOSE_CMD="docker compose"
fi

wait_for_postgres() {
    local start_time current_time elapsed

    start_time=$(date +%s)
    while true; do
        current_time=$(date +%s)
        elapsed=$((current_time - start_time))

        if [[ $elapsed -gt $POSTGRES_HEALTHCHECK_TIMEOUT ]]; then
            echo -e "${RED}Timeout waiting for Postgres to become healthy${NC}"
            echo "Check logs with: $COMPOSE_CMD -f $CITE_COMPOSE_FILE logs postgres"
            return 1
        fi

        if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps postgres | grep -q "healthy"; then
            return 0
        fi

        echo "Waiting for Postgres... (${elapsed}s elapsed)"
        sleep 5
    done
}

wait_for_honua_server() {
    local context_label="${1:-Honua Server}"
    local start_time current_time elapsed

    start_time=$(date +%s)
    while true; do
        current_time=$(date +%s)
        elapsed=$((current_time - start_time))

        if [[ $elapsed -gt $HONUA_HEALTHCHECK_TIMEOUT ]]; then
            echo -e "${RED}Timeout waiting for ${context_label} to become healthy${NC}"
            echo "Check logs with: $COMPOSE_CMD -f $CITE_COMPOSE_FILE logs honua-server"
            return 1
        fi

        if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps honua-server | grep -q "healthy"; then
            return 0
        fi

        if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps honua-server | grep -Eq "Exit|Restarting"; then
            return 2
        fi

        echo "Waiting for ${context_label}... (${elapsed}s elapsed)"
        sleep 5
    done
}

wait_for_http_endpoint() {
    local url="$1"
    local label="$2"
    local timeout="${3:-90}"
    local start_time current_time elapsed

    start_time=$(date +%s)
    while true; do
        if curl -sS -f --max-time 10 "$url" > /dev/null; then
            return 0
        fi

        current_time=$(date +%s)
        elapsed=$((current_time - start_time))
        if [[ $elapsed -ge $timeout ]]; then
            echo -e "${RED}${label} not accessible at ${url} after ${timeout}s${NC}"
            return 1
        fi

        sleep 3
    done
}

# Build Honua Server image unless an existing local image is requested.
if [[ "$SKIP_BUILD" == "true" ]]; then
    echo -e "${YELLOW}Skipping Honua Server Docker image build; using existing ${HONUA_CITE_SERVER_IMAGE:-honua-server:latest}${NC}"
else
    echo -e "${YELLOW}Building Honua Server Docker image...${NC}"
    if ! scripts/docker/build-with-github-packages.sh -t honua-server:latest .; then
        echo -e "${RED}Failed to build Honua Server Docker image${NC}"
        exit 1
    fi

    echo -e "${GREEN}Honua Server image built successfully${NC}"
fi

# Cleanup function
cleanup() {
    if [[ "$CLEANUP" == "true" && "$INTERACTIVE" == "false" ]]; then
        echo -e "\n${YELLOW}Cleaning up containers and networks...${NC}"
        $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" down --remove-orphans --volumes 2>/dev/null || true
    fi
}

trap cleanup EXIT

# Start the test environment
echo -e "${YELLOW}Starting CITE STA 1.0 test environment...${NC}"
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" down --remove-orphans --volumes 2>/dev/null || true

$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up -d postgres

echo -e "${YELLOW}Waiting for Postgres to be ready...${NC}"
if ! wait_for_postgres; then
    exit 1
fi
echo -e "${GREEN}Postgres is healthy${NC}"

# Start Honua Server (runs migrations automatically)
echo -e "${YELLOW}Starting Honua Server...${NC}"
start_attempt=1
max_start_attempts=3
while true; do
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up -d honua-server || true

    echo -e "${YELLOW}Waiting for Honua Server to be ready...${NC}"
    if wait_for_honua_server "Honua Server"; then
        break
    fi

    if [[ $start_attempt -ge $max_start_attempts ]]; then
        echo -e "${RED}Honua Server failed to become healthy after ${max_start_attempts} attempts${NC}"
        $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs honua-server || true
        exit 1
    fi

    echo -e "${YELLOW}Honua Server startup failed (attempt ${start_attempt}/${max_start_attempts}); retrying...${NC}"
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" rm -f -s honua-server >/dev/null 2>&1 || true
    start_attempt=$((start_attempt + 1))
    sleep 5
done

echo -e "${GREEN}Honua Server is healthy${NC}"

HONUA_BASE_URL="http://localhost:${HONUA_CITE_STA10_SERVER_PORT}"
STA_ROOT_URL="${HONUA_BASE_URL}/sta/v1.1"

# Clear migration-seeded demo rows (which omit FeaturesOfInterest/Locations) so the
# STA database starts clean before loading the official OGC precondition fixture.
echo -e "${YELLOW}Resetting STA tables for clean CITE precondition fixture...${NC}"
POSTGRES_CONTAINER=$($COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps -q postgres)
if [[ -z "$POSTGRES_CONTAINER" ]]; then
    echo -e "${RED}Postgres container not found${NC}"
    exit 1
fi
docker exec -i "$POSTGRES_CONTAINER" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite_sta10 -c "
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
SELECT setval('honua.sta_thing_id_seq', 1, false);
SELECT setval('honua.sta_sensor_id_seq', 1, false);
SELECT setval('honua.sta_observed_property_id_seq', 1, false);
SELECT setval('honua.sta_datastream_id_seq', 1, false);
SELECT setval('honua.sta_observation_id_seq', 1, false);
SELECT setval('honua.sta_location_id_seq', 1, false);
SELECT setval('honua.sta_historical_location_id_seq', 1, false);
SELECT setval('honua.sta_feature_of_interest_id_seq', 1, false);
" >/dev/null

echo -e "${YELLOW}Verifying SensorThings API root endpoint...${NC}"
if ! wait_for_http_endpoint "$STA_ROOT_URL" "SensorThings API service root"; then
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs --tail=50 honua-server || true
    exit 1
fi

# Seed precondition fixture using the official OGC STA 1.0 Deep Insert payload
echo -e "${YELLOW}Seeding STA 1.0 precondition entities via Deep Insert...${NC}"
seed_response_file="$(mktemp)"
seed_http_code=$(curl -sS -o "$seed_response_file" -w "%{http_code}" \
    -X POST \
    -H "Content-Type: application/json" \
    --data-binary "@docker/cite/sta10/seed.json" \
    "${STA_ROOT_URL}/Things")

if [[ "$seed_http_code" != "201" ]]; then
    echo -e "${RED}Failed to seed STA 1.0 precondition fixture (HTTP ${seed_http_code})${NC}"
    cat "$seed_response_file"
    rm -f "$seed_response_file"
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs --tail=50 honua-server || true
    exit 1
fi
rm -f "$seed_response_file"
echo -e "${GREEN}STA 1.0 precondition entities seeded${NC}"

# Verify all 8 STA entity collections are populated and reachable
for entity_set in Things Locations HistoricalLocations Datastreams Sensors ObservedProperties Observations FeaturesOfInterest; do
    if ! wait_for_http_endpoint "${STA_ROOT_URL}/${entity_set}" "STA ${entity_set} endpoint" 30; then
        exit 1
    fi
done
echo -e "${GREEN}All SensorThings API endpoints are accessible${NC}"

# Start CITE engine after Honua Server is confirmed healthy and seeded
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up -d cite-engine

if [[ "$INTERACTIVE" == "true" ]]; then
    echo -e "${BLUE}Interactive mode enabled${NC}"
    echo "Services are running at:"
    echo "  Honua Server:     $HONUA_BASE_URL"
    echo "  STA Service Root: $STA_ROOT_URL"
    echo "  CITE Team Engine: http://localhost:${HONUA_CITE_STA10_TEAMENGINE_PORT}/teamengine"
    echo "  PostgreSQL:       localhost:${HONUA_CITE_STA10_POSTGRES_PORT}"
    echo ""
    echo "Run CITE tests manually via Team Engine web interface"
    echo "Press Ctrl+C to stop all services"

    tail -f /dev/null
fi

# Create results directory
mkdir -p "$CITE_RESULTS_DIR"
rm -rf "$CITE_RESULTS_DIR"/*

# Capture service root document for diagnostics
curl -sS -f "$STA_ROOT_URL" > "$CITE_RESULTS_DIR/service-root.json"

# Run CITE tests
echo -e "${YELLOW}Running OGC SensorThings API 1.0 CITE conformance tests (profile=${PROFILE}, level=${STA10_LEVEL})...${NC}"
echo "This may take several minutes..."
test_run_started_epoch=$(date +%s)

run_cite_runner() {
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" rm -f -s cite-runner >/dev/null 2>&1 || true
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" --profile test up --force-recreate cite-runner
}

runner_attempt=1
max_runner_attempts=2
while true; do
    if run_cite_runner; then
        break
    fi

    if [[ $runner_attempt -ge $max_runner_attempts ]]; then
        echo -e "${RED}CITE runner failed after ${runner_attempt} attempt(s)${NC}"
        exit 1
    fi

    echo -e "${YELLOW}CITE runner failed on attempt ${runner_attempt}; retrying once...${NC}"
    runner_attempt=$((runner_attempt + 1))
    sleep 10
done

# Wait for tests to complete
echo -e "${YELLOW}Waiting for CITE tests to complete...${NC}"
start_time=$(date +%s)

while true; do
    current_time=$(date +%s)
    elapsed=$((current_time - start_time))

    if [[ $elapsed -gt $CITE_TIMEOUT ]]; then
        echo -e "${RED}CITE tests timed out after ${CITE_TIMEOUT} seconds${NC}"
        break
    fi

    if ! $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps cite-runner | grep -q "Up"; then
        break
    fi

    if [[ $((elapsed % 30)) -eq 0 ]]; then
        echo "CITE tests running... (${elapsed}s elapsed)"
    fi

    sleep 5
done

# Copy results from Docker volume
echo -e "${YELLOW}Extracting CITE test results...${NC}"
CITE_RUNNER_CONTAINER=$($COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps -aq cite-runner 2>/dev/null | tail -n 1 || echo "")
if [[ -n "$CITE_RUNNER_CONTAINER" ]]; then
    docker cp "$CITE_RUNNER_CONTAINER":"$CITE_RESULTS_CONTAINER_DIR"/. "$CITE_RESULTS_DIR/" 2>/dev/null || true
fi

LATEST_SESSION_DIR=$(find "$CITE_RESULTS_DIR" -mindepth 1 -maxdepth 1 -type d -name "cite-sta10-session-*" -printf '%T@ %p\n' 2>/dev/null | awk -v start="$test_run_started_epoch" '$1 + 0 >= (start - 5) { print }' | sort -n | tail -n 1 | cut -d' ' -f2- || true)
if [[ -n "${LATEST_SESSION_DIR:-}" && -d "$LATEST_SESSION_DIR" ]]; then
    RESULTS_SOURCE_DIR="$LATEST_SESSION_DIR"
    echo "Detected latest CITE session: $(basename "$LATEST_SESSION_DIR")"
else
    RESULTS_SOURCE_DIR="$CITE_RESULTS_DIR"
    echo -e "${YELLOW}No session-specific directory found; falling back to full results directory${NC}"
fi

# Analyze results via strict parser + baseline gate
echo -e "\n${BLUE}CITE Test Results Analysis${NC}"
echo "==============================="

SUMMARY_FILE="$CITE_RESULTS_DIR/cite-sta10-summary.md"
REPORT_JSON="$CITE_RESULTS_DIR/cite-sta10-results.json"
SERVER_VERSION="${HONUA_CITE_TESTED_GIT_SHA:-$(git describe --tags --always 2>/dev/null || echo "unknown")}"
PARSE_EXIT=1

RESULTS_XML=$(find "$RESULTS_SOURCE_DIR" -type f -name "testng-results.xml" 2>/dev/null | sort | tail -n 1 || true)
if [[ -n "$RESULTS_XML" && -f "$RESULTS_XML" ]]; then
    echo -e "${GREEN}Test result files found: $RESULTS_XML${NC}"
    set +e
    python3 scripts/conformance/cite/parse_sta10_results.py \
        --input "$RESULTS_XML" \
        --baseline scripts/conformance/cite/sta10-baseline.json \
        --profile "$PROFILE" \
        --json-out "$REPORT_JSON" \
        --summary-out "$SUMMARY_FILE" \
        --sta-root-url "$STA_ROOT_URL" \
        --server-version "$SERVER_VERSION" \
        --generator "$0"
    PARSE_EXIT=$?
    set -e

    if [[ -f "$REPORT_JSON" ]]; then
        TOTAL_TESTS=$(jq -r '.evaluated.total // 0' "$REPORT_JSON")
        PASSED_TESTS=$(jq -r '.evaluated.passed // 0' "$REPORT_JSON")
        FAILED_TESTS=$(jq -r '.evaluated.failed // 0' "$REPORT_JSON")
        SKIPPED_TESTS=$(jq -r '.evaluated.skipped // 0' "$REPORT_JSON")
        CANTTELL_TESTS=$(jq -r '.evaluated.canttell // 0' "$REPORT_JSON")
    fi

    echo "Evaluated tests: $TOTAL_TESTS (Passed: $PASSED_TESTS, Failed: $FAILED_TESTS, Skipped: $SKIPPED_TESTS, CantTell: $CANTTELL_TESTS)"
    if [[ $PARSE_EXIT -eq 0 ]]; then
        echo -e "${GREEN}All evaluated STA 1.0 CITE conformance tests passed!${NC}"
    else
        echo -e "${YELLOW}Some evaluated STA 1.0 CITE tests failed. Review $SUMMARY_FILE for details.${NC}"
    fi
else
    echo -e "${RED}No testng-results.xml found under $RESULTS_SOURCE_DIR${NC}"
    cat > "$SUMMARY_FILE" << EOF
# OGC SensorThings API 1.0 CITE Conformance Test Results

**Execution Date**: $(date -u +%Y-%m-%dT%H:%M:%SZ)
**Profile**: $PROFILE (Conformance Level $STA10_LEVEL)
**Honua Server Version**: $SERVER_VERSION

## Test Summary

- **Total Tests**: 0
- **Passed**: 0
- **Failed**: 0
- **Skipped**: 0
- **CantTell**: 0
- **Success Rate**: 0%

## Results

**ERROR**: No testng-results.xml output was produced by TeamEngine.

---
Generated by: $0
EOF
fi

cp "$SUMMARY_FILE" "$CITE_RESULTS_DIR/cite-summary.md"

# Show logs if verbose or if tests failed
if [[ "$VERBOSE" == "true" || $PARSE_EXIT -ne 0 ]]; then
    echo -e "\n${BLUE}Service Logs${NC}"
    echo "==============="
    echo -e "${YELLOW}Honua Server logs:${NC}"
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs --tail=50 honua-server || true

    echo -e "\n${YELLOW}CITE Runner logs:${NC}"
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs cite-runner || true
fi

echo -e "${GREEN}Summary report saved to: $SUMMARY_FILE${NC}"

if [[ $PARSE_EXIT -eq 0 && $FAILED_TESTS -eq 0 && $SKIPPED_TESTS -eq 0 && $CANTTELL_TESTS -eq 0 && $TOTAL_TESTS -gt 0 ]]; then
    echo -e "\n${GREEN}CITE conformance testing completed successfully!${NC}"
    exit 0
elif [[ $TOTAL_TESTS -gt 0 ]]; then
    echo -e "\n${YELLOW}CITE testing completed with failures, skips, or CantTell results. Review results.${NC}"
    exit 1
else
    echo -e "\n${RED}CITE testing failed to execute properly.${NC}"
    exit 1
fi
