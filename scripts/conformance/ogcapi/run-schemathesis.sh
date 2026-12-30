#!/usr/bin/env bash
# Schemathesis broad-net gate for Honua Server.
#
# Property-fuzzes every OGC API operation described by honua's own OpenAPI
# document against the live server. The headline signal is
# `response_schema_conformance` (responses must match the schema they declare)
# plus `not_a_server_error` (no 5xx). `status_code_conformance` and
# `content_type_conformance` are run in an advisory pass because honua's OpenAPI
# legitimately under-documents some 404/406 responses — those are
# API-governance documentation gaps, not server defects, and are tracked
# separately rather than blocking this gate.
#
# Usage:
#   run-schemathesis.sh [--base-url URL] [--schema URL] [--max-examples N] [--strict]
#
# --strict makes the advisory checks blocking too (use once the OpenAPI 404/406
# response documentation gaps are closed).
set -euo pipefail

BASE_URL="${HONUA_BASE_URL:-http://127.0.0.1:8080}"
SCHEMA_URL=""
MAX_EXAMPLES="${SCHEMATHESIS_MAX_EXAMPLES:-15}"
WORKERS="${SCHEMATHESIS_WORKERS:-4}"
PYTHON_BIN="${PYTHON_BIN:-python3}"
STRICT=false
REPORT_DIR="${SCHEMATHESIS_REPORT_DIR:-ogcapi-schemathesis-results}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --base-url) BASE_URL="$2"; shift 2 ;;
    --schema) SCHEMA_URL="$2"; shift 2 ;;
    --max-examples) MAX_EXAMPLES="$2"; shift 2 ;;
    --workers) WORKERS="$2"; shift 2 ;;
    --strict) STRICT=true; shift ;;
    --help|-h)
      grep '^#' "$0" | sed 's/^# \{0,1\}//'
      exit 0 ;;
    *) echo "Unknown option: $1" >&2; exit 1 ;;
  esac
done

SCHEMA_URL="${SCHEMA_URL:-${BASE_URL}/openapi.json}"

# UTF-8 so the schemathesis banner doesn't crash on a non-UTF8 console (Windows).
export PYTHONIOENCODING=utf-8
export PYTHONUTF8=1

# schemathesis 4.x has no generated console entrypoint on some installs; invoke
# the package callable directly so the gate works regardless of PATH shims.
st() {
  "$PYTHON_BIN" -c "from schemathesis.cli import schemathesis; schemathesis()" "$@"
}

if ! "$PYTHON_BIN" -c "import schemathesis" 2>/dev/null; then
  echo "ERROR: schemathesis not installed. Run: pip install schemathesis" >&2
  exit 2
fi

mkdir -p "$REPORT_DIR"

echo "== Schemathesis broad-net gate =="
echo "   schema:   $SCHEMA_URL"
echo "   base-url: $BASE_URL"
echo "   examples: $MAX_EXAMPLES, workers: $WORKERS, strict: $STRICT"

# Blocking pass: a response that violates its own declared schema, or any 5xx,
# is a genuine server defect. A single worker and request retries absorb the
# connection resets a loaded server produces, so every other non-zero exit
# (an unreadable schema, a crash, a rejected option) fails the gate.
BLOCKING_JUNIT="$REPORT_DIR/schemathesis-blocking.xml"
rm -f "$BLOCKING_JUNIT"
echo
echo "-- blocking checks: response_schema_conformance, not_a_server_error --"
set +e
st run "$SCHEMA_URL" \
  -u "$BASE_URL" \
  --checks response_schema_conformance,not_a_server_error \
  --phases fuzzing \
  --workers 1 \
  --request-retries 3 \
  --max-examples "$MAX_EXAMPLES" \
  --suppress-health-check all \
  --report junit --report-junit-path "$BLOCKING_JUNIT" \
  2>&1 | tee "$REPORT_DIR/schemathesis-blocking.log"
BLOCKING_RC=${PIPESTATUS[0]}

# An exit code of 0 proves nothing when no operation was exercised.
"$PYTHON_BIN" - "$BLOCKING_JUNIT" <<'PY'
import sys
import xml.etree.ElementTree as ET

try:
    root = ET.parse(sys.argv[1]).getroot()
except (OSError, ET.ParseError) as error:
    raise SystemExit(f"   no usable JUnit report: {error}")
cases = list(root.iter("testcase"))
skipped = [case for case in cases if case.find("skipped") is not None]
failed = [case for case in cases if case.find("failure") is not None or case.find("error") is not None]
print(f"   operations exercised: {len(cases) - len(skipped)}, skipped: {len(skipped)}, failed: {len(failed)}")
raise SystemExit(0 if len(cases) > len(skipped) and not failed else 1)
PY
BLOCKING_REPORT_RC=$?
set -e

# Advisory pass: status-code / content-type documentation completeness.
echo
echo "-- advisory checks: status_code_conformance, content_type_conformance --"
set +e
st run "$SCHEMA_URL" \
  -u "$BASE_URL" \
  --checks status_code_conformance,content_type_conformance \
  --phases fuzzing \
  --workers "$WORKERS" \
  --max-examples "$MAX_EXAMPLES" \
  --suppress-health-check all \
  2>&1 | tee "$REPORT_DIR/schemathesis-advisory.log"
ADVISORY_RC=${PIPESTATUS[0]}
set -e

echo
echo "== Schemathesis summary =="
echo "   blocking checks exit: $BLOCKING_RC, report check exit: $BLOCKING_REPORT_RC"
echo "   advisory checks exit: $ADVISORY_RC (documentation gaps; non-blocking unless --strict)"

if [[ "$BLOCKING_RC" -ne 0 || "$BLOCKING_REPORT_RC" -ne 0 ]]; then
  echo "FAIL: response_schema_conformance / not_a_server_error found defects, or the checks did not run."
  exit 1
fi
if [[ "$STRICT" == "true" && "$ADVISORY_RC" -ne 0 ]]; then
  echo "FAIL (strict): advisory status/content-type checks found gaps."
  exit 1
fi
echo "Schemathesis broad-net gate PASSED (blocking checks clean)."
exit 0
