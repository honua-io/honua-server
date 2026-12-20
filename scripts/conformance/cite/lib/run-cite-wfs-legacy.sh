#!/bin/bash

# Shared OGC WFS 1.0 / 1.1 CITE conformance runner for Honua Server.
# Invoked by run-cite-wfs10-tests.sh and run-cite-wfs11-tests.sh.

set -euo pipefail

: "${WFS_SUITE_LABEL:?WFS_SUITE_LABEL is required (e.g. 'WFS 1.0')}"
: "${WFS_SLUG:?WFS_SLUG is required (e.g. 'wfs10')}"
: "${WFS_VERSION:?WFS_VERSION is required (e.g. '1.0.0')}"
: "${WFS_SERVER_PORT_DEFAULT:?WFS_SERVER_PORT_DEFAULT is required}"
: "${WFS_POSTGRES_PORT_DEFAULT:?WFS_POSTGRES_PORT_DEFAULT is required}"
: "${WFS_ENV_PREFIX:?WFS_ENV_PREFIX is required (e.g. 'HONUA_CITE_WFS10')}"

RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m'

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CITE_COMPOSE_FILE="docker/cite/${WFS_SLUG}/compose.yml"
CITE_RESULTS_DIR="cite-${WFS_SLUG}-results"
CITE_TIMEOUT=1800
HEALTHCHECK_TIMEOUT=300

SERVER_PORT_VAR="${WFS_ENV_PREFIX}_SERVER_PORT"
POSTGRES_PORT_VAR="${WFS_ENV_PREFIX}_POSTGRES_PORT"
TEAMENGINE_PORT_VAR="${WFS_ENV_PREFIX}_TEAMENGINE_PORT"

CLEANUP=true
INTERACTIVE=false
VERBOSE=false
PROFILE="basic"
SKIP_BUILD="${HONUA_CITE_SKIP_BUILD:-false}"
DRY_RUN_CONFIG=false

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
        --print-config)
            DRY_RUN_CONFIG=true
            shift
            ;;
        --help|-h)
            echo "Usage: $0 [OPTIONS]"
            echo ""
            echo "Options:"
            echo "  --no-cleanup      Don't cleanup containers after tests"
            echo "  --interactive     Run in interactive mode"
            echo "  --verbose         Enable verbose logging"
            echo "  --profile PROF    Use CITE profile: basic/default (default: basic)"
            echo "  --skip-build      Reuse existing honua-server:latest image"
            echo "  --print-config    Print resolved suite configuration and exit"
            echo "  --help, -h        Show this help"
            exit 0
            ;;
        *)
            echo -e "${RED}Unknown option: $1${NC}"
            exit 1
            ;;
    esac
done

if [[ "$DRY_RUN_CONFIG" == "true" ]]; then
    SERVER_PORT="${!SERVER_PORT_VAR:-$WFS_SERVER_PORT_DEFAULT}"
    POSTGRES_PORT="${!POSTGRES_PORT_VAR:-$WFS_POSTGRES_PORT_DEFAULT}"
    HONUA_WFS_URL="http://localhost:${SERVER_PORT}/wfs?service=WFS&version=${WFS_VERSION}&request=GetCapabilities"
    printf 'suite=%s\ncompose=%s\nresults=%s\nserver_port=%s\npostgres_port=%s\nwfs_url=%s\nprofile=%s\n' \
        "$WFS_SUITE_LABEL" "$CITE_COMPOSE_FILE" "$CITE_RESULTS_DIR" \
        "$SERVER_PORT" "$POSTGRES_PORT" "$HONUA_WFS_URL" "$PROFILE"
    exit 0
fi

source "${SCRIPT_DIR}/../../../ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$CITE_COMPOSE_FILE"
# Apply defaults only after isolation so ephemeral ports can be allocated when unset.
SERVER_PORT="${!SERVER_PORT_VAR:-$WFS_SERVER_PORT_DEFAULT}"
POSTGRES_PORT="${!POSTGRES_PORT_VAR:-$WFS_POSTGRES_PORT_DEFAULT}"
printf -v "$SERVER_PORT_VAR" '%s' "$SERVER_PORT"
printf -v "$POSTGRES_PORT_VAR" '%s' "$POSTGRES_PORT"
export "$SERVER_PORT_VAR" "$POSTGRES_PORT_VAR"
HONUA_BASE_URL="http://localhost:${SERVER_PORT}"
HONUA_WFS_URL="${HONUA_BASE_URL}/wfs?service=WFS&version=${WFS_VERSION}&request=GetCapabilities"

echo -e "${BLUE}OGC ${WFS_SUITE_LABEL} CITE Conformance Tests${NC}"
echo "===================================="

if ! command -v docker &> /dev/null; then
    echo -e "${RED}Docker not found. Please install Docker${NC}"
    exit 1
fi

if command -v docker-compose &> /dev/null; then
    COMPOSE_CMD="docker-compose"
elif docker compose version &> /dev/null; then
    COMPOSE_CMD="docker compose"
else
    echo -e "${RED}Docker Compose not found. Please install Docker Compose${NC}"
    exit 1
fi

if [[ ! -f "$CITE_COMPOSE_FILE" ]]; then
    echo -e "${RED}CITE Docker Compose file not found: $CITE_COMPOSE_FILE${NC}"
    exit 1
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

reset_results_dir() {
    mkdir -p "$CITE_RESULTS_DIR"
    docker run --rm \
        -v "$(pwd)/$CITE_RESULTS_DIR:/results" \
        alpine:3.22 \
        sh -c "rm -rf /results/* /results/.[!.]* /results/..?* 2>/dev/null || true; chown -R $(id -u):$(id -g) /results"
}

reset_results_dir

echo -e "${YELLOW}Starting ${WFS_SUITE_LABEL} CITE test environment...${NC}"
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" down --remove-orphans --volumes 2>/dev/null || true

export CITE_PROFILE="$PROFILE"
export HOST_UID="$(id -u)"
export HOST_GID="$(id -g)"

# Compose rejects a failed migration/seed dependency before the readiness wait.
# Retain its full diagnostic, including the exact missing migration name.
if ! $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up -d honua-server seed cite-teamengine; then
    $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs honua-server seed postgres >&2 || true
    exit 1
fi

echo -e "${YELLOW}Waiting for services to be ready...${NC}"

echo "Waiting for PostgreSQL..."
start_time=$(date +%s)
while true; do
    elapsed=$(($(date +%s) - start_time))
    if [[ $elapsed -gt $HEALTHCHECK_TIMEOUT ]]; then
        echo -e "${RED}Timeout waiting for PostgreSQL${NC}"
        $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs postgres
        exit 1
    fi
    if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps postgres | grep -q "healthy"; then
        break
    fi
    echo "PostgreSQL starting... (${elapsed}s elapsed)"
    sleep 5
done
echo -e "${GREEN}PostgreSQL is ready${NC}"

echo "Waiting for Honua Server..."
start_time=$(date +%s)
while true; do
    elapsed=$(($(date +%s) - start_time))
    if [[ $elapsed -gt $HEALTHCHECK_TIMEOUT ]]; then
        echo -e "${RED}Timeout waiting for Honua Server${NC}"
        $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs honua-server
        exit 1
    fi
    if curl -fsS "$HONUA_WFS_URL" > /dev/null; then
        break
    fi
    echo "Honua Server starting... (${elapsed}s elapsed)"
    sleep 10
done
echo -e "${GREEN}Honua Server is ready${NC}"

echo "Waiting for CITE Team Engine..."
start_time=$(date +%s)
while true; do
    elapsed=$(($(date +%s) - start_time))
    if [[ $elapsed -gt $HEALTHCHECK_TIMEOUT ]]; then
        echo -e "${RED}Timeout waiting for CITE Team Engine${NC}"
        $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs cite-teamengine
        exit 1
    fi
    if $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" ps cite-teamengine | grep -q "healthy"; then
        break
    fi
    echo "CITE Team Engine starting... (${elapsed}s elapsed)"
    sleep 15
done
echo -e "${GREEN}CITE Team Engine is ready${NC}"

if [[ "$INTERACTIVE" == "true" ]]; then
    echo -e "${BLUE}Interactive mode enabled${NC}"
    echo "Honua Server:        $HONUA_BASE_URL"
    echo "WFS GetCapabilities: $HONUA_WFS_URL"
    echo "CITE Team Engine:    http://localhost:${!TEAMENGINE_PORT_VAR:-}/teamengine"
    tail -f /dev/null
fi

echo -e "${YELLOW}Running ${WFS_SUITE_LABEL} CITE tests...${NC}"
set +e
timeout "$CITE_TIMEOUT" $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" up --no-deps --abort-on-container-exit --exit-code-from cite-runner cite-runner
TEST_EXIT_CODE=$?
set -e

echo -e "${YELLOW}Collecting logs...${NC}"
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs cite-runner > "$CITE_RESULTS_DIR/cite-runner.log" 2>&1 || true
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs honua-server > "$CITE_RESULTS_DIR/honua-server.log" 2>&1 || true
$COMPOSE_CMD -f "$CITE_COMPOSE_FILE" logs postgres > "$CITE_RESULTS_DIR/postgres.log" 2>&1 || true

curl -fsS "$HONUA_WFS_URL" -o "$CITE_RESULTS_DIR/capabilities.xml" || true

if [[ $TEST_EXIT_CODE -eq 124 ]]; then
    echo -e "${RED}${WFS_SUITE_LABEL} CITE tests timed out after ${CITE_TIMEOUT}s${NC}"
    exit 1
fi

if [[ $TEST_EXIT_CODE -eq 0 ]]; then
    echo -e "${GREEN}${WFS_SUITE_LABEL} CITE tests completed successfully${NC}"
else
    echo -e "${RED}${WFS_SUITE_LABEL} CITE tests failed with exit code $TEST_EXIT_CODE${NC}"
fi

exit "$TEST_EXIT_CODE"
