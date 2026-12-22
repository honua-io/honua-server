#!/bin/bash
# Shared fail-closed result parsing and exit-code gate helpers for legacy CITE runners.

cite_require_python3() {
    if ! command -v python3 &> /dev/null; then
        echo -e "${RED}Python 3 not found. Please install Python 3${NC}"
        exit 2
    fi
}

cite_check_prereqs() {
    if ! command -v docker &> /dev/null; then
        echo -e "${RED}Docker not found. Please install Docker${NC}"
        exit 1
    fi
    cite_require_python3
    if ! command -v docker-compose &> /dev/null && ! command -v docker compose &> /dev/null; then
        echo -e "${RED}Docker Compose not found. Please install Docker Compose${NC}"
        exit 1
    fi
    if command -v docker-compose &> /dev/null; then
        COMPOSE_CMD="docker-compose"
    else
        COMPOSE_CMD="docker compose"
    fi
}

cite_wait_for_runner() {
    local start_time current_time elapsed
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
}

cite_print_parsed_summary() {
    local results_dir="$1"
    if [[ "$RESULTS_FOUND" == "true" ]]; then
        echo "Results saved to: ${results_dir}/"
        echo "Total tests executed: $TOTAL_TESTS"
        echo "Tests passed: $PASSED_TESTS"
        echo "Tests failed: $FAILED_TESTS"
        echo "Tests skipped: $SKIPPED_TESTS"
        echo "Tests ignored: ${IGNORED_TESTS:-0}"
        echo "Tests canttell: $CANTTELL_TESTS"
    else
        echo -e "${RED}No authoritative test results found${NC}"
    fi
}

cite_ensure_server_image() {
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
}

cite_cleanup_compose() {
    if [[ "$CLEANUP" == "true" && "$INTERACTIVE" == "false" ]]; then
        echo -e "\n${YELLOW}Cleaning up containers and networks...${NC}"
        $COMPOSE_CMD -f "$CITE_COMPOSE_FILE" down --remove-orphans --volumes 2>/dev/null || true
    fi
}

cite_print_profile_usage() {
    local script_name="$1"
    cat <<EOF_USAGE
Usage: ${script_name} [OPTIONS]

Options:
  --no-cleanup      Don't cleanup containers after tests
  --interactive     Run in interactive mode (keep containers running)
  --verbose         Enable verbose logging
  --profile PROF    Use specific CITE profile (minimal|default|full)
  --skip-build      Reuse existing honua-server:latest image
  --help, -h        Show this help
EOF_USAGE
}

cite_adopt_container_exit_code() {
    local container_id="$1"
    if [[ -n "$container_id" && ${CITE_RUNNER_EXIT_CODE:-0} -eq 0 ]]; then
        local container_exit_code
        container_exit_code=$(docker inspect --format '{{.State.ExitCode}}' "$container_id" 2>/dev/null || true)
        if [[ "$container_exit_code" =~ ^[0-9]+$ && "$container_exit_code" -ne 0 ]]; then
            CITE_RUNNER_EXIT_CODE="$container_exit_code"
        fi
    fi
}

cite_parse_legacy_results() {
    local results_dir="$1"
    local mode="$2"
    shift 2
    local script_dir parse_env_file key value
    script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
    parse_env_file="$(mktemp)"
    PARSE_EXIT_CODE=0
    RESULTS_FOUND=false
    PARSE_ERROR=false
    IGNORED_TESTS=0
    COMPLIANCE_STATUS="UNKNOWN"

    python3 "${script_dir}/parse_legacy_cite_results.py" \
        --results-dir "$results_dir" \
        --mode "$mode" \
        --ets-exit-code "$CITE_RUNNER_EXIT_CODE" \
        "$@" \
        --output-env "$parse_env_file" || PARSE_EXIT_CODE=$?

    while IFS='=' read -r key value; do
        case "$key" in
            RESULTS_FOUND) RESULTS_FOUND="$value" ;;
            TOTAL_TESTS) TOTAL_TESTS="$value" ;;
            PASSED_TESTS) PASSED_TESTS="$value" ;;
            FAILED_TESTS) FAILED_TESTS="$value" ;;
            SKIPPED_TESTS) SKIPPED_TESTS="$value" ;;
            IGNORED_TESTS) IGNORED_TESTS="$value" ;;
            CANTTELL_TESTS) CANTTELL_TESTS="$value" ;;
            COMPLIANCE_STATUS) COMPLIANCE_STATUS="$value" ;;
            PARSE_ERROR) PARSE_ERROR="$value" ;;
        esac
    done < "$parse_env_file"
    rm -f "$parse_env_file"
}

cite_gate_passed() {
    [[ $PARSE_EXIT_CODE -eq 0 \
        && $CITE_RUNNER_EXIT_CODE -eq 0 \
        && "$PARSE_ERROR" != "true" \
        && "$RESULTS_FOUND" == "true" \
        && $TOTAL_TESTS -gt 0 \
        && $FAILED_TESTS -eq 0 \
        && $SKIPPED_TESTS -eq 0 \
        && ${IGNORED_TESTS:-0} -eq 0 \
        && $CANTTELL_TESTS -eq 0 \
        && $PASSED_TESTS -eq $TOTAL_TESTS ]]
}

cite_emit_exit_verdict() {
    local verdict_policy="$1"
    local compliance_ok=true
    if [[ "$verdict_policy" == "compliant" && "$COMPLIANCE_STATUS" != "COMPLIANT" ]]; then
        compliance_ok=false
    fi
    if cite_gate_passed && [[ "$compliance_ok" == "true" ]]; then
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
}

cite_exit_with_verdict() {
    cite_emit_exit_verdict "counts"
}

cite_exit_with_compliant_verdict() {
    cite_emit_exit_verdict "compliant"
}
