#!/bin/bash

# WMS 1.1.1 CITE conformance testing script for Honua Server.

set -euo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m'

CITE_COMPOSE_FILE="docker/cite/wms11/compose.yml"
source "$(dirname "${BASH_SOURCE[0]}")/../../ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$CITE_COMPOSE_FILE"
CITE_RESULTS_DIR="cite-wms11-results"
CITE_RESULTS_CONTAINER_DIR="/root/te_base/users/cite/logs"
CITE_TIMEOUT=1800
HONUA_HEALTHCHECK_TIMEOUT=300
POSTGRES_HEALTHCHECK_TIMEOUT=120
EXPECTED_TOTAL_TESTS=0
HONUA_CITE_WMS11_SERVER_PORT="${HONUA_CITE_WMS11_SERVER_PORT:-8098}"
export HONUA_CITE_WMS11_SERVER_PORT
PASSED_TESTS=0
FAILED_TESTS=0
SKIPPED_TESTS=0
CANTTELL_TESTS=0
TOTAL_TESTS=0

CLEANUP=true
INTERACTIVE=false
VERBOSE=false
PROFILE="default"
SKIP_BUILD="${HONUA_CITE_SKIP_BUILD:-false}"
WMS_PROFILE="queryable"
WMS_RECOMMENDED="true"
WMS_GETFEATUREINFO="true"
WMS_FEESCONSTRAINTS="false"
WMS_BBOXCONSTRAINTS="either"

set_profile_options() {
    local profile="$1"
    # The pinned ets-wms11 1.23 image counts the two wrapper tests plus every selected
    # conformance-class/test node: basic runs 99; queryable + recommended + GML runs 126.
    # Keep the completion proof profile-specific so a closed partial artifact cannot mask a
    # runner failure and a complete minimal artifact is not rejected as truncated.
    WMS_PROFILE="no"
    WMS_RECOMMENDED="false"
    WMS_GETFEATUREINFO="false"
    WMS_FEESCONSTRAINTS="false"
    WMS_BBOXCONSTRAINTS="either"

    case "$profile" in
        minimal)
            WMS_PROFILE="basic"
            WMS_RECOMMENDED="false"
            WMS_GETFEATUREINFO="false"
            EXPECTED_TOTAL_TESTS=99
            ;;
        default)
            WMS_PROFILE="queryable"
            WMS_RECOMMENDED="true"
            WMS_GETFEATUREINFO="true"
            EXPECTED_TOTAL_TESTS=126
            ;;
        full)
            WMS_PROFILE="queryable"
            WMS_RECOMMENDED="true"
            WMS_GETFEATUREINFO="true"
            WMS_BBOXCONSTRAINTS="either"
            EXPECTED_TOTAL_TESTS=126
            ;;
        *)
            echo -e "${RED}Unknown profile: $profile${NC}"
            exit 1
            ;;
    esac
}

echo -e "${BLUE}WMS 1.1.1 CITE Conformance Tests${NC}"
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
            echo "  --profile PROF    Use specific CITE profile (minimal|default|full)"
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

echo -e "${YELLOW}Starting CITE WMS 1.1.1 test environment...${NC}"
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

echo -e "${YELLOW}Seeding CITE WMS 1.1.1 database...${NC}"
POSTGRES_CONTAINER=$($COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps -q postgres)
if [[ -z "$POSTGRES_CONTAINER" ]]; then
    echo -e "${RED}Postgres container not found${NC}"
    exit 1
fi

docker cp docker/cite/shared/seed/mapserver.sql "$POSTGRES_CONTAINER":/tmp/cite-mapserver-seed.sql
docker exec -i "$POSTGRES_CONTAINER" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite_wms11 -f /tmp/cite-mapserver-seed.sql >/dev/null
echo -e "${GREEN}CITE WMS 1.1.1 database seeded${NC}"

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

echo -e "${YELLOW}Verifying WMS 1.1.1 endpoints...${NC}"
HONUA_BASE_URL="http://localhost:${HONUA_CITE_WMS11_SERVER_PORT}"
CAPS_URL_HOST="${HONUA_BASE_URL}/rest/services/cite/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.1"
CAPS_URL_CONTAINER="http://honua-server:8080/rest/services/cite/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.1.1"
CAPS_URL="$CAPS_URL_HOST"
GETMAP_URL="${HONUA_BASE_URL}/rest/services/cite/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.1.1&BBOX=-180,-90,180,90&SRS=EPSG:4326&WIDTH=256&HEIGHT=256&LAYERS=0&FORMAT=image/png&STYLES="

if ! curl -s -f "$CAPS_URL_HOST" > /dev/null; then
    echo -e "${RED}WMS 1.1.1 GetCapabilities endpoint not accessible${NC}"
    exit 1
fi

if ! curl -s -f "$GETMAP_URL" > /dev/null; then
    echo -e "${YELLOW}WMS 1.1.1 GetMap preflight failed; continuing to CITE execution for full diagnostics${NC}"
fi

echo -e "${GREEN}WMS 1.1.1 endpoints are accessible${NC}"

# The ets-wms11 profiles tests (profiles-basic-1/2, profiles-queryable-1/2/3) fetch
# http://cite.opengeospatial.org/OGCTestData/wms/1.1.1/null.xml before asserting
# anything about the server. That hostname is aliased to the in-network
# ogc-testdata-stub service (honua-server#3156) so the suite stays hermetic; verify
# the alias resolves and answers from inside the CITE network before spending a full
# suite run only to fail those five tests with ~135s connect timeouts each.
echo -e "${YELLOW}Verifying hermetic OGCTestData stub (cite.opengeospatial.org alias)...${NC}"
if ! $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" exec -T cite-engine \
    curl -sf -m 10 -o /dev/null "http://cite.opengeospatial.org/OGCTestData/wms/1.1.1/null.xml"; then
    echo -e "${RED}OGCTestData stub is not reachable via the cite.opengeospatial.org alias${NC}"
    echo "Check logs with: $COMPOSE_CMD -f $CITE_COMPOSE_FILE logs ogc-testdata-stub"
    exit 1
fi
echo -e "${GREEN}OGCTestData stub is serving cite.opengeospatial.org inside the CITE network${NC}"

if [[ "$INTERACTIVE" == "true" ]]; then
    echo -e "${BLUE}Interactive mode enabled${NC}"
    echo "Services are running at:"
    echo "  Honua Server:     $HONUA_BASE_URL"
    echo "  CITE Team Engine: http://localhost:${HONUA_CITE_WMS11_TEAMENGINE_PORT}/teamengine"
    echo "  PostgreSQL:       localhost:${HONUA_CITE_WMS11_POSTGRES_PORT}"
    echo ""
    echo "Press Ctrl+C to stop all services"
    tail -f /dev/null
fi

mkdir -p "$CITE_RESULTS_DIR"
rm -rf "$CITE_RESULTS_DIR"/*

echo -e "${YELLOW}Capturing WMS 1.1.1 capabilities...${NC}"
if ! curl -s -f "$CAPS_URL_HOST" > "$CITE_RESULTS_DIR/capabilities.xml"; then
    echo -e "${RED}Failed to capture WMS 1.1.1 capabilities${NC}"
    exit 1
fi

set_profile_options "$PROFILE"

echo -e "${YELLOW}Running WMS 1.1.1 CITE conformance tests (profile: $PROFILE)...${NC}"
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" rm -f -s cite-runner >/dev/null 2>&1 || true
WMS_CAPABILITIES_URL="$CAPS_URL_CONTAINER" \
WMS_UPDATESEQUENCE="auto" \
WMS_HIGH_UPDATESEQUENCE="" \
WMS_LOW_UPDATESEQUENCE="" \
WMS_PROFILE="$WMS_PROFILE" \
WMS_RECOMMENDED="$WMS_RECOMMENDED" \
WMS_GETFEATUREINFO="$WMS_GETFEATUREINFO" \
WMS_FEESCONSTRAINTS="$WMS_FEESCONSTRAINTS" \
WMS_BBOXCONSTRAINTS="$WMS_BBOXCONSTRAINTS" \
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" --profile test up --force-recreate --exit-code-from cite-runner cite-runner || runner_exit=$?

# The TeamEngine container can return a non-zero process status after writing
# complete result artifacts. The normalized result files below are the
# authoritative outcome: preserve the raw status for diagnostics, then decide
# success only after parsing those artifacts.
runner_exit=${runner_exit:-0}
runner_timed_out=false
if [[ $runner_exit -ne 0 ]]; then
    echo -e "${YELLOW}CITE runner exited with status ${runner_exit}; validating extracted results before failing.${NC}"
fi

echo -e "${YELLOW}Waiting for CITE tests to complete...${NC}"
start_time=$(date +%s)
while true; do
    current_time=$(date +%s)
    elapsed=$((current_time - start_time))

    if [[ $elapsed -gt $CITE_TIMEOUT ]]; then
        echo -e "${RED}CITE tests timed out after ${CITE_TIMEOUT} seconds${NC}"
        runner_timed_out=true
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
    if [[ $runner_exit -eq 0 ]]; then
        container_exit_code=$(docker inspect --format '{{.State.ExitCode}}' "$CITE_RUNNER_CONTAINER" 2>/dev/null || true)
        if [[ "$container_exit_code" =~ ^[0-9]+$ && "$container_exit_code" -ne 0 ]]; then
            runner_exit="$container_exit_code"
        fi
    fi
    docker cp "$CITE_RUNNER_CONTAINER":"$CITE_RESULTS_CONTAINER_DIR"/. "$CITE_RESULTS_DIR/" 2>/dev/null || true
fi

echo -e "\n${BLUE}CITE Test Results Analysis${NC}"
echo "==============================="

RESULTS_FOUND=false
COMPLETE_RESULTS=false
if [[ -d "$CITE_RESULTS_DIR" && $(ls -A "$CITE_RESULTS_DIR" 2>/dev/null) ]]; then
    RESULTS_FOUND=true
    echo "Results saved to: $CITE_RESULTS_DIR/"

    RESULTS_XML=$(find "$CITE_RESULTS_DIR" -type f -name "testng-results.xml" | sort | tail -n 1)
    if [[ -n "$RESULTS_XML" && -f "$RESULTS_XML" ]]; then
        echo -e "${GREEN}Test result files found${NC}"
        TOTAL_TESTS=$(sed -n 's/.*total="\([0-9]\+\)".*/\1/p' "$RESULTS_XML" | head -n 1)
        PASSED_TESTS=$(sed -n 's/.*passed="\([0-9]\+\)".*/\1/p' "$RESULTS_XML" | head -n 1)
        FAILED_TESTS=$(sed -n 's/.*failed="\([0-9]\+\)".*/\1/p' "$RESULTS_XML" | head -n 1)
        SKIPPED_TESTS=$(sed -n 's/.*skipped="\([0-9]\+\)".*/\1/p' "$RESULTS_XML" | head -n 1)
        IGNORED_TESTS=$(sed -n 's/.*ignored="\([0-9]\+\)".*/\1/p' "$RESULTS_XML" | head -n 1)
        IGNORED_TESTS=${IGNORED_TESTS:-0}
        CANTTELL_TESTS=0
        if [[ "$TOTAL_TESTS" =~ ^[0-9]+$ && "$PASSED_TESTS" =~ ^[0-9]+$ &&
              "$FAILED_TESTS" =~ ^[0-9]+$ && "$SKIPPED_TESTS" =~ ^[0-9]+$ &&
              "$IGNORED_TESTS" =~ ^[0-9]+$ ]] &&
           (( TOTAL_TESTS == EXPECTED_TOTAL_TESTS &&
              TOTAL_TESTS == PASSED_TESTS + FAILED_TESTS + SKIPPED_TESTS + IGNORED_TESTS )) &&
           grep -q '</testng-results>' "$RESULTS_XML"; then
            COMPLETE_RESULTS=true
        fi
    else
        SESSION_DIR=$(find "$CITE_RESULTS_DIR" -maxdepth 1 -type d -name "cite-wms11-session-*" | sort | tail -n 1)
        RESULT_CODE_LINES=""
        if [[ -n "$SESSION_DIR" && -d "$SESSION_DIR" ]]; then
            RESULT_CODE_LINES=$(grep -Rho 'endtest result="[0-9]\+"' "$SESSION_DIR" 2>/dev/null || true)
        fi

        if [[ -n "$RESULT_CODE_LINES" ]]; then
            TOTAL_TESTS=$(printf '%s\n' "$RESULT_CODE_LINES" | wc -l | tr -d ' ')
            PASSED_TESTS=$(printf '%s\n' "$RESULT_CODE_LINES" | grep -c 'result="1"' || true)
            SKIPPED_TESTS=$(printf '%s\n' "$RESULT_CODE_LINES" | grep -c 'result="3"' || true)
            CANTTELL_TESTS=$(printf '%s\n' "$RESULT_CODE_LINES" | grep -c 'result="4"' || true)
            FAILED_TESTS=$((TOTAL_TESTS - PASSED_TESTS - SKIPPED_TESTS - CANTTELL_TESTS))
            if [[ "$EXPECTED_TOTAL_TESTS" =~ ^[0-9]+$ && "$EXPECTED_TOTAL_TESTS" -gt 0 ]] &&
               (( TOTAL_TESTS == EXPECTED_TOTAL_TESTS &&
                  TOTAL_TESTS == PASSED_TESTS + FAILED_TESTS + SKIPPED_TESTS + CANTTELL_TESTS )); then
                COMPLETE_RESULTS=true
            fi
        fi
    fi

    TOTAL_TESTS=${TOTAL_TESTS:-0}
    PASSED_TESTS=${PASSED_TESTS:-0}
    FAILED_TESTS=${FAILED_TESTS:-0}
    SKIPPED_TESTS=${SKIPPED_TESTS:-0}
    IGNORED_TESTS=${IGNORED_TESTS:-0}
    CANTTELL_TESTS=${CANTTELL_TESTS:-0}

    echo "Total tests executed: $TOTAL_TESTS"
    echo "Tests passed: $PASSED_TESTS"
    echo "Tests failed: $FAILED_TESTS"
    echo "Tests skipped: $SKIPPED_TESTS"
    echo "Tests ignored: $IGNORED_TESTS"
    echo "Tests canttell: $CANTTELL_TESTS"
else
    echo -e "${RED}No test results found${NC}"
fi

if [[ "$VERBOSE" == "true" || $FAILED_TESTS -gt 0 ]]; then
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

cat > "$CITE_RESULTS_DIR/cite-wms11-summary.md" << EOF_SUMMARY
# WMS 1.1.1 CITE Conformance Test Results

## Summary

- **Total Tests**: $TOTAL_TESTS
- **Passed**: $PASSED_TESTS
- **Failed**: $FAILED_TESTS
- **Skipped**: $SKIPPED_TESTS
- **Ignored**: $IGNORED_TESTS
- **CantTell**: $CANTTELL_TESTS
- **Success Rate**: ${SUCCESS_RATE}%

## Environment

- **Profile**: $PROFILE
- **CITE Suite**: ets-wms11
- **Capabilities URL**: $CAPS_URL

## Artifacts

- capabilities.xml: captured WMS 1.1.1 capabilities document
- testng-results.xml: raw TeamEngine result summary (when available)

EOF_SUMMARY

echo -e "${GREEN}Summary report saved to: $CITE_RESULTS_DIR/cite-wms11-summary.md${NC}"

if [[ "$runner_timed_out" == "true" ]]; then
    echo -e "${RED}CITE runner timed out before completing all expected tests.${NC}"
    exit 124
elif [[ $runner_exit -ne 0 && "$COMPLETE_RESULTS" != "true" ]]; then
    echo -e "${RED}CITE runner failed before a complete result artifact was produced.${NC}"
    exit "$runner_exit"
elif [[ "$RESULTS_FOUND" != "true" ]]; then
    echo -e "${RED}CITE testing failed to execute properly.${NC}"
    exit 2
elif [[ "$COMPLETE_RESULTS" != "true" ]]; then
    echo -e "${RED}CITE results are incomplete or counts do not match expected total (${EXPECTED_TOTAL_TESTS}).${NC}"
    exit 2
elif [[ $FAILED_TESTS -gt 0 || $SKIPPED_TESTS -gt 0 || $IGNORED_TESTS -gt 0 || $CANTTELL_TESTS -gt 0 || $PASSED_TESTS -ne $TOTAL_TESTS ]]; then
    echo -e "${YELLOW}CITE testing completed with failures, skips, ignored, or CantTell results. Review results.${NC}"
    exit 1
elif [[ $TOTAL_TESTS -eq 0 ]]; then
    echo -e "${RED}CITE testing produced no executable tests.${NC}"
    exit 2
else
    echo -e "${GREEN}CITE conformance testing completed successfully!${NC}"
    exit 0
fi
