#!/bin/bash

# KML 2.2 CITE conformance testing script for Honua Server.
# Validates KML document output against the OGC KML 2.2 specification.

set -euo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m'

CITE_COMPOSE_FILE="docker/cite/kml22/compose.yml"
source "$(dirname "${BASH_SOURCE[0]}")/../../ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$CITE_COMPOSE_FILE"
CITE_RESULTS_DIR="cite-kml22-results"
CITE_RESULTS_CONTAINER_DIR="/root/te_base/users/cite/logs"
CITE_TIMEOUT=1800
HONUA_HEALTHCHECK_TIMEOUT=300
POSTGRES_HEALTHCHECK_TIMEOUT=120
HONUA_CITE_KML22_SERVER_PORT="${HONUA_CITE_KML22_SERVER_PORT:-8096}"
export HONUA_CITE_KML22_SERVER_PORT
PASSED_TESTS=0
FAILED_TESTS=0
SKIPPED_TESTS=0
CANTTELL_TESTS=0
TOTAL_TESTS=0

CLEANUP=true
INTERACTIVE=false
VERBOSE=false
PROFILE="applicable"
SKIP_BUILD="${HONUA_CITE_SKIP_BUILD:-false}"

echo -e "${BLUE}KML 2.2 CITE Conformance Tests${NC}"
echo "================================"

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
            echo "  --profile PROF    Test profile: applicable (default strict Level 1) or default (raw ETS)"
            echo "  --skip-build      Reuse existing honua-server:latest image"
            echo "  --help, -h        Show this help"
            exit 0
            ;;
        *)
            echo -e "${RED}Unknown option: $1${NC}"
            exit 1
            ;;
    esac
done

case "$PROFILE" in
    applicable|default)
        ;;
    *)
        echo -e "${RED}Unknown profile: $PROFILE${NC}"
        echo "Valid profiles: applicable, default"
        exit 1
        ;;
esac

export HONUA_CITE_KML22_PROFILE="$PROFILE"

echo -e "${YELLOW}Checking prerequisites...${NC}"

if ! command -v docker &> /dev/null; then
    echo -e "${RED}Docker not found. Please install Docker${NC}"
    exit 1
fi

if ! command -v python3 &> /dev/null; then
    echo -e "${RED}Python 3 not found. Please install Python 3${NC}"
    exit 2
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

if [[ "$SKIP_BUILD" == "true" ]]; then
    echo -e "${YELLOW}Skipping Honua Server Docker image build; using existing honua-server:latest${NC}"
else
    echo -e "${YELLOW}Building Honua Server Docker image...${NC}"
    if ! scripts/docker/build-with-github-packages.sh -t honua-server:latest .; then
        echo -e "${RED}Failed to build Honua Server Docker image${NC}"
        exit 1
    fi

    echo -e "${GREEN}Honua Server image built successfully${NC}"
fi

cleanup() {
    if [[ "$CLEANUP" == "true" && "$INTERACTIVE" == "false" ]]; then
        echo -e "\n${YELLOW}Cleaning up containers and networks...${NC}"
        $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" down --remove-orphans --volumes 2>/dev/null || true
    fi
}

trap cleanup EXIT

echo -e "${YELLOW}Starting CITE KML 2.2 test environment...${NC}"
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" down --remove-orphans --volumes 2>/dev/null || true
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up -d postgres

echo -e "${YELLOW}Waiting for Postgres to be ready...${NC}"
start_time=$(date +%s)
while true; do
    current_time=$(date +%s)
    elapsed=$((current_time - start_time))

    if [[ $elapsed -gt $POSTGRES_HEALTHCHECK_TIMEOUT ]]; then
        echo -e "${RED}Timeout waiting for Postgres to become healthy${NC}"
        echo "Check logs with: $COMPOSE_CMD -f $CITE_COMPOSE_FILE logs postgres"
        exit 1
    fi

    if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps postgres | grep -q "healthy"; then
        break
    fi

    echo "Waiting for Postgres... (${elapsed}s elapsed)"
    sleep 5
done

echo -e "${GREEN}Postgres is healthy${NC}"

$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up -d honua-server

echo -e "${YELLOW}Waiting for Honua Server to be ready (migrations)...${NC}"
start_time=$(date +%s)
while true; do
    current_time=$(date +%s)
    elapsed=$((current_time - start_time))

    if [[ $elapsed -gt $HONUA_HEALTHCHECK_TIMEOUT ]]; then
        echo -e "${RED}Timeout waiting for Honua Server to become healthy${NC}"
        echo "Check logs with: $COMPOSE_CMD -f $CITE_COMPOSE_FILE logs honua-server"
        exit 1
    fi

    if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps honua-server | grep -q "healthy"; then
        break
    fi

    echo "Waiting for Honua Server... (${elapsed}s elapsed)"
    sleep 5
done

echo -e "${GREEN}Honua Server is healthy${NC}"

echo -e "${YELLOW}Stopping Honua Server to seed data...${NC}"
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" stop honua-server

echo -e "${YELLOW}Seeding CITE database...${NC}"
POSTGRES_CONTAINER=$($COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps -q postgres)
if [[ -z "$POSTGRES_CONTAINER" ]]; then
    echo -e "${RED}Postgres container not found${NC}"
    exit 1
fi

docker cp docker/cite/shared/seed/mapserver.sql "$POSTGRES_CONTAINER":/tmp/cite-mapserver-seed.sql
docker exec -i "$POSTGRES_CONTAINER" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite_kml -f /tmp/cite-mapserver-seed.sql >/dev/null
echo -e "${GREEN}CITE database seeded${NC}"

$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up -d honua-server cite-engine

echo -e "${YELLOW}Waiting for Honua Server to be ready...${NC}"
start_time=$(date +%s)
while true; do
    current_time=$(date +%s)
    elapsed=$((current_time - start_time))

    if [[ $elapsed -gt $HONUA_HEALTHCHECK_TIMEOUT ]]; then
        echo -e "${RED}Timeout waiting for Honua Server to become healthy${NC}"
        echo "Check logs with: $COMPOSE_CMD -f $CITE_COMPOSE_FILE logs honua-server"
        exit 1
    fi

    if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps honua-server | grep -q "healthy"; then
        break
    fi

    echo "Waiting for Honua Server... (${elapsed}s elapsed)"
    sleep 5
done

echo -e "${GREEN}Honua Server is healthy${NC}"

HONUA_BASE_URL="http://localhost:${HONUA_CITE_KML22_SERVER_PORT}"
KML_URL_HOST="$HONUA_BASE_URL/rest/services/cite/MapServer/generateKml"

echo -e "${YELLOW}Verifying KML endpoint...${NC}"
# The container healthcheck is /healthz/ready, which gates on migrations + database + cache health
# but NOT on the in-memory service catalog being warm. After the post-seed server restart there is a
# brief window where /healthz/ready returns 200 while the seeded `cite` MapServer service has not yet
# been loaded, so a single-shot probe of generateKml can race the catalog warm-up and 404. Poll the
# endpoint until it actually serves (bounded) instead of probing once. If it never becomes accessible
# the loop still fails after the timeout, so a genuine endpoint break is not masked.
KML_ENDPOINT_TIMEOUT="${KML_ENDPOINT_TIMEOUT:-60}"
kml_start_time=$(date +%s)
until curl -s -f "$KML_URL_HOST" > /dev/null; do
    if [[ $(( $(date +%s) - kml_start_time )) -ge $KML_ENDPOINT_TIMEOUT ]]; then
        echo -e "${RED}KML generateKml endpoint not accessible after ${KML_ENDPOINT_TIMEOUT}s${NC}"
        echo "Check logs with: $COMPOSE_CMD -f $CITE_COMPOSE_FILE logs honua-server"
        exit 1
    fi
    echo "Waiting for KML generateKml endpoint (service catalog warm-up)..."
    sleep 2
done

echo -e "${GREEN}KML endpoint is accessible${NC}"

if [[ "$INTERACTIVE" == "true" ]]; then
    echo -e "${BLUE}Interactive mode enabled${NC}"
    echo "Services are running at:"
    echo "  Honua Server:     $HONUA_BASE_URL"
    echo "  CITE Team Engine: http://localhost:${HONUA_CITE_KML22_TEAMENGINE_PORT}/teamengine"
    echo "  PostgreSQL:       localhost:${HONUA_CITE_KML22_POSTGRES_PORT}"
    echo ""
    echo "Press Ctrl+C to stop all services"
    tail -f /dev/null
fi

mkdir -p "$CITE_RESULTS_DIR"
rm -rf "$CITE_RESULTS_DIR"/*

echo -e "${YELLOW}Capturing KML output...${NC}"
if ! curl -s -f "$KML_URL_HOST" > "$CITE_RESULTS_DIR/output.kml"; then
    echo -e "${RED}Failed to capture KML output${NC}"
    exit 1
fi

echo -e "${YELLOW}Running KML 2.2 CITE conformance tests (profile: $PROFILE)...${NC}"
if [[ "$PROFILE" == "applicable" ]]; then
    echo -e "${YELLOW}Running KML 2.2 Level 1 applicable TestNG suite with strict no-skip output.${NC}"
else
    echo -e "${YELLOW}Running the raw KML 2.2 ETS default profile, which includes Level 2/3 skips for this Level 1 document.${NC}"
fi
CITE_RUNNER_EXIT_CODE=0
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" rm -f -s cite-runner >/dev/null 2>&1 || true
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" --profile test up --force-recreate --exit-code-from cite-runner cite-runner || CITE_RUNNER_EXIT_CODE=$?

echo -e "${YELLOW}Waiting for CITE tests to complete...${NC}"
start_time=$(date +%s)
while true; do
    current_time=$(date +%s)
    elapsed=$((current_time - start_time))

    if [[ $elapsed -gt $CITE_TIMEOUT ]]; then
        echo -e "${RED}CITE tests timed out after ${CITE_TIMEOUT} seconds${NC}"
        CITE_RUNNER_EXIT_CODE=124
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

echo -e "${YELLOW}Extracting CITE test results...${NC}"
CITE_RUNNER_CONTAINER=$($COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps -aq cite-runner 2>/dev/null | tail -n 1 || echo "")
if [[ -n "$CITE_RUNNER_CONTAINER" ]]; then
    if [[ $CITE_RUNNER_EXIT_CODE -eq 0 ]]; then
        CONTAINER_EXIT_CODE=$(docker inspect --format '{{.State.ExitCode}}' "$CITE_RUNNER_CONTAINER" 2>/dev/null || true)
        if [[ "$CONTAINER_EXIT_CODE" =~ ^[0-9]+$ && "$CONTAINER_EXIT_CODE" -ne 0 ]]; then
            CITE_RUNNER_EXIT_CODE="$CONTAINER_EXIT_CODE"
        fi
    fi
    docker cp "$CITE_RUNNER_CONTAINER":"$CITE_RESULTS_CONTAINER_DIR"/. "$CITE_RESULTS_DIR/" 2>/dev/null || true
fi

echo -e "\n${BLUE}CITE Test Results Analysis${NC}"
echo "==============================="

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PARSE_ENV_FILE="$(mktemp)"
PARSE_EXIT_CODE=0
RESULTS_FOUND=false
PARSE_ERROR=false

python3 "${SCRIPT_DIR}/parse_legacy_cite_results.py" \
    --results-dir "$CITE_RESULTS_DIR" \
    --mode testng-or-session \
    --session-prefix cite-kml22-session- \
    --ets-exit-code "$CITE_RUNNER_EXIT_CODE" \
    --output-env "$PARSE_ENV_FILE" || PARSE_EXIT_CODE=$?

while IFS='=' read -r key value; do
    case "$key" in
        RESULTS_FOUND) RESULTS_FOUND="$value" ;;
        TOTAL_TESTS) TOTAL_TESTS="$value" ;;
        PASSED_TESTS) PASSED_TESTS="$value" ;;
        FAILED_TESTS) FAILED_TESTS="$value" ;;
        SKIPPED_TESTS) SKIPPED_TESTS="$value" ;;
        CANTTELL_TESTS) CANTTELL_TESTS="$value" ;;
        PARSE_ERROR) PARSE_ERROR="$value" ;;
    esac
done < "$PARSE_ENV_FILE"
rm -f "$PARSE_ENV_FILE"

if [[ "$RESULTS_FOUND" == "true" ]]; then
    echo "Results saved to: $CITE_RESULTS_DIR/"
    echo "Total tests executed: $TOTAL_TESTS"
    echo "Tests passed: $PASSED_TESTS"
    echo "Tests failed: $FAILED_TESTS"
    echo "Tests skipped: $SKIPPED_TESTS"
    echo "Tests canttell: $CANTTELL_TESTS"
else
    echo -e "${RED}No authoritative test results found${NC}"
fi

if [[ "$VERBOSE" == "true" || $FAILED_TESTS -gt 0 || $PARSE_EXIT_CODE -ne 0 ]]; then
    echo -e "\n${BLUE}Service Logs${NC}"
    echo "==============="
    echo -e "${YELLOW}Honua Server logs:${NC}"
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs --tail=50 honua-server || true

    echo -e "\n${YELLOW}CITE Runner logs:${NC}"
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs cite-runner || true
fi

SUCCESS_RATE=0
if [[ ${TOTAL_TESTS:-0} -gt 0 ]]; then
    SUCCESS_RATE=$((PASSED_TESTS * 100 / TOTAL_TESTS))
fi

cat > "$CITE_RESULTS_DIR/cite-kml22-summary.md" << EOF_SUMMARY
# KML 2.2 CITE Conformance Test Results

## Summary

- **Total Tests**: $TOTAL_TESTS
- **Passed**: $PASSED_TESTS
- **Failed**: $FAILED_TESTS
- **Skipped**: $SKIPPED_TESTS
- **CantTell**: $CANTTELL_TESTS
- **Success Rate**: ${SUCCESS_RATE}%

## Environment

- **Profile**: $PROFILE
- **CITE Suite**: ets-kml22
- **KML URL**: $KML_URL_HOST

## Artifacts

- output.kml: captured KML document
- testng-results.xml: raw TeamEngine result summary (when available)

EOF_SUMMARY

echo -e "${GREEN}Summary report saved to: $CITE_RESULTS_DIR/cite-kml22-summary.md${NC}"

if [[ $PARSE_EXIT_CODE -eq 0 && $CITE_RUNNER_EXIT_CODE -eq 0 && "$PARSE_ERROR" != "true" && "$RESULTS_FOUND" == "true" && $FAILED_TESTS -eq 0 && $SKIPPED_TESTS -eq 0 && $CANTTELL_TESTS -eq 0 && $TOTAL_TESTS -gt 0 && $PASSED_TESTS -eq $TOTAL_TESTS ]]; then
    echo -e "${GREEN}CITE conformance testing completed successfully!${NC}"
    exit 0
elif [[ $CITE_RUNNER_EXIT_CODE -eq 124 ]]; then
    echo -e "${RED}CITE testing timed out.${NC}"
    exit 124
elif [[ "$PARSE_ERROR" == "true" || "$RESULTS_FOUND" != "true" ]]; then
    echo -e "${RED}CITE testing failed to execute properly or produced malformed results.${NC}"
    exit "${PARSE_EXIT_CODE:-2}"
elif [[ $CITE_RUNNER_EXIT_CODE -ne 0 ]]; then
    echo -e "${RED}CITE runner exited with status ${CITE_RUNNER_EXIT_CODE}.${NC}"
    exit "${PARSE_EXIT_CODE:-$CITE_RUNNER_EXIT_CODE}"
elif [[ $TOTAL_TESTS -eq 0 ]]; then
    echo -e "${RED}CITE testing produced no executable tests.${NC}"
    exit "${PARSE_EXIT_CODE:-2}"
else
    echo -e "${YELLOW}CITE testing completed with failures, skips, or CantTell results. Review results.${NC}"
    exit "${PARSE_EXIT_CODE:-1}"
fi
