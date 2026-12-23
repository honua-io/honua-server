#!/bin/sh
# Shared TestNG count parsing and compliance-report helpers for CITE runners.

extract_count() {
    attr="$1"
    file="$2"
    value=$(grep -o "${attr}=\"[0-9][0-9]*\"" "$file" | head -n 1 | tr -cd '0-9')
    if [ -n "$value" ]; then
        printf '%s\n' "$value"
    else
        printf '0\n'
    fi
}

parse_testng_counts() {
    testng_file="$1"
    TOTAL=$(extract_count "total" "$testng_file")
    PASSED=$(extract_count "passed" "$testng_file")
    FAILED=$(extract_count "failed" "$testng_file")
    SKIPPED=$(extract_count "skipped" "$testng_file")
    IGNORED=$(extract_count "ignored" "$testng_file")
    SUM=$((PASSED + FAILED + SKIPPED + IGNORED))
    if [ "$SUM" -ne "$TOTAL" ]; then
        printf '%sInconsistent TestNG counts: total=%s != passed(%s) + failed(%s) + skipped(%s) + ignored(%s)%s\n' \
            "$RED" "$TOTAL" "$PASSED" "$FAILED" "$SKIPPED" "$IGNORED" "$NC"
        return 2
    fi
    return 0
}

derive_compliance_status() {
    if [ "$TOTAL" -le 0 ]; then
        COMPLIANCE_STATUS="UNKNOWN"
    elif [ "$FAILED" -eq 0 ] && [ "$SKIPPED" -eq 0 ] && [ "$IGNORED" -eq 0 ] && [ "${CANTTELL:-0}" -eq 0 ] && [ "${UNCOUNTED_FAILED:-0}" -eq 0 ] && [ "$PASSED" -eq "$TOTAL" ] && [ "${TEST_EXIT_CODE:-0}" -eq 0 ]; then
        COMPLIANCE_STATUS="COMPLIANT"
    elif [ "$PASSED" -gt 0 ]; then
        COMPLIANCE_STATUS="PARTIAL"
    else
        COMPLIANCE_STATUS="NON_COMPLIANT"
    fi
}

write_cite_compliance_report() {
    report_path="$1"
    extra_xml="${2:-}"
    cat > "$report_path" << EOF_REPORT
<?xml version="1.0" encoding="UTF-8"?>
<testReport>
    <summary>
        <testsRun>${TOTAL}</testsRun>
        <testsPassed>${PASSED}</testsPassed>
        <testsFailed>${FAILED}</testsFailed>
        <testsSkipped>${SKIPPED}</testsSkipped>
        <testsIgnored>${IGNORED}</testsIgnored>
${extra_xml}        <profile>${TEST_PROFILE}</profile>
        <timestamp>$(date -Iseconds)</timestamp>
    </summary>
    <status>${COMPLIANCE_STATUS}</status>
</testReport>
EOF_REPORT
}
