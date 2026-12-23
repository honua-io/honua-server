#!/usr/bin/env bash

# OGC API - Maps conformance verification for Honua Server.
# This runner uses the server integration conformance suite while
# external OGC CITE publication for Maps is still maturing.

set -euo pipefail

RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m'

RESULTS_DIR="ogc-maps-results"
CONFIGURATION="Release"
VERBOSE=false

TEST_PROJECTS=(
    tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj
    tests/dotnet/Honua.Protocols.OgcApi.ComponentTests/Honua.Protocols.OgcApi.ComponentTests.csproj
    tests/dotnet/Honua.Protocols.OgcApi.UnitTests/Honua.Protocols.OgcApi.UnitTests.csproj
)
TEST_FILTER="FullyQualifiedName~OgcMapsConformanceTests|FullyQualifiedName~OgcMapsBasicTests|FullyQualifiedName~OgcMapsConformanceHandlerTests"

usage() {
    cat <<EOF
Usage: $0 [OPTIONS]

Options:
  --results-dir <path>      Output directory (default: ogc-maps-results)
  --configuration <config>  dotnet test configuration (default: Release)
  --verbose                 Print dotnet test output to console
  --help, -h                Show this help
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --results-dir)
            RESULTS_DIR="$2"
            shift 2
            ;;
        --configuration)
            CONFIGURATION="$2"
            shift 2
            ;;
        --verbose)
            VERBOSE=true
            shift
            ;;
        --help|-h)
            usage
            exit 0
            ;;
        *)
            echo -e "${RED}Unknown option: $1${NC}"
            usage
            exit 1
            ;;
    esac
done

if ! command -v dotnet >/dev/null 2>&1; then
    echo -e "${RED}dotnet SDK is required${NC}"
    exit 1
fi

mkdir -p "$RESULTS_DIR"

LOG_FILE="$RESULTS_DIR/ogc-maps-conformance.log"
SUMMARY_FILE="$RESULTS_DIR/ogc-maps-summary.md"

rm -f "$RESULTS_DIR"/*.trx "$LOG_FILE" "$SUMMARY_FILE"

echo -e "${BLUE}OGC API - Maps Conformance Tests${NC}"
echo "================================="

TEST_EXIT_CODE=0
for project in "${TEST_PROJECTS[@]}"; do
    dotnet test "$project" \
        --configuration "$CONFIGURATION" \
        --filter "$TEST_FILTER" \
        --results-directory "$RESULTS_DIR" \
        --logger "trx;LogFileName=$(basename "$project" .csproj).trx" \
        >> "$LOG_FILE" 2>&1 || TEST_EXIT_CODE=$?
done

if [[ "$VERBOSE" == "true" ]]; then
    cat "$LOG_FILE"
fi

TOTAL_TESTS=0
PASSED_TESTS=0
FAILED_TESTS=0
SKIPPED_TESTS=0

counter() {
    sed -n "s/.*<Counters.* $2=\"\([0-9]\+\)\".*/\1/p" "$1" | head -n 1
}

for project in "${TEST_PROJECTS[@]}"; do
    trx="$RESULTS_DIR/$(basename "$project" .csproj).trx"
    total=0
    if [[ -f "$trx" ]]; then
        total=$(counter "$trx" total)
        total=${total:-0}
    fi
    if [[ "$total" -eq 0 ]]; then
        echo -e "${RED}No conformance tests were executed in $project${NC}"
        [[ "$TEST_EXIT_CODE" -ne 0 ]] || TEST_EXIT_CODE=1
        continue
    fi
    passed=$(counter "$trx" passed)
    failed=$(counter "$trx" failed)
    executed=$(counter "$trx" executed)
    TOTAL_TESTS=$((TOTAL_TESTS + total))
    PASSED_TESTS=$((PASSED_TESTS + passed))
    FAILED_TESTS=$((FAILED_TESTS + failed))
    SKIPPED_TESTS=$((SKIPPED_TESTS + total - executed))
done

if [[ "$TOTAL_TESTS" -gt 0 ]]; then
    SUCCESS_RATE=$(awk -v p="$PASSED_TESTS" -v t="$TOTAL_TESTS" 'BEGIN { printf "%.1f", (p/t)*100 }')
else
    SUCCESS_RATE="0.0"
fi

{
    echo "# OGC API - Maps Conformance Summary"
    echo
    echo "- Test projects: \`${TEST_PROJECTS[*]}\`"
    echo "- Configuration: \`$CONFIGURATION\`"
    echo "- Filter: \`$TEST_FILTER\`"
    echo "- TRX: \`$RESULTS_DIR/*.trx\`"
    echo "- Raw log: \`$LOG_FILE\`"
    echo
    echo "## Results"
    echo
    echo "- Total Tests: $TOTAL_TESTS"
    echo "- Passed: $PASSED_TESTS"
    echo "- Failed: $FAILED_TESTS"
    echo "- Skipped: $SKIPPED_TESTS"
    echo "- Success Rate: ${SUCCESS_RATE}%"
    echo
    if [[ "$TEST_EXIT_CODE" -eq 0 ]]; then
        echo "Status: PASS"
    else
        echo "Status: FAIL (dotnet test exit code: $TEST_EXIT_CODE)"
    fi
} > "$SUMMARY_FILE"

echo "Summary report saved to: $SUMMARY_FILE"
echo "Raw test log saved to: $LOG_FILE"

if [[ "$TEST_EXIT_CODE" -ne 0 ]]; then
    echo -e "${RED}OGC API - Maps conformance tests failed${NC}"
    exit "$TEST_EXIT_CODE"
fi

if [[ "$FAILED_TESTS" -ne 0 ]]; then
    echo -e "${RED}OGC API - Maps conformance tests reported failures${NC}"
    exit 1
fi

if [[ "$SKIPPED_TESTS" -ne 0 ]]; then
    echo -e "${RED}OGC API - Maps conformance tests reported skipped tests${NC}"
    exit 1
fi

echo -e "${GREEN}OGC API - Maps conformance tests passed${NC}"
