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
#   run-schemathesis.sh [--base-url URL] [--schema URL] [--collection ID] [--max-examples N] [--strict]
#
# HONUA_API_KEY signs the requests in, so that writes get past sign-in.
#
# --strict makes the advisory checks blocking too (use once the OpenAPI 404/406
# response documentation gaps are closed).
set -euo pipefail

BASE_URL="${HONUA_BASE_URL:-http://127.0.0.1:8080}"
SCHEMA_URL=""
COLLECTION="${HONUA_CONFORMANCE_COLLECTION_ID:-1}"
MAX_EXAMPLES="${SCHEMATHESIS_MAX_EXAMPLES:-15}"
WORKERS="${SCHEMATHESIS_WORKERS:-4}"
PYTHON_BIN="${PYTHON_BIN:-python3}"
STRICT=false
REPORT_DIR="${SCHEMATHESIS_REPORT_DIR:-ogcapi-schemathesis-results}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --base-url) BASE_URL="$2"; shift 2 ;;
    --schema) SCHEMA_URL="$2"; shift 2 ;;
    --collection) COLLECTION="$2"; shift 2 ;;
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
# The paths of the OpenAPI document are relative to this address, and -u replaces the one it declares.
API_URL="${BASE_URL}/ogc/features"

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
echo "   api:      $API_URL"
echo "   examples: $MAX_EXAMPLES, workers: $WORKERS, strict: $STRICT"

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# Not in the report directory: the configuration holds the key.
TARGET_DIR="$(mktemp -d)"
trap 'rm -rf "$TARGET_DIR"' EXIT
if ! "$PYTHON_BIN" "$HERE/write_schemathesis_config.py" "$API_URL" "$COLLECTION" "$TARGET_DIR"; then
  echo "FAIL: $API_URL has no collection '$COLLECTION' with features, so there is nothing to check."
  exit 1
fi

# Blocking pass: a response that violates its own declared schema, or any 5xx,
# is a genuine server defect. A single worker and request retries absorb the
# connection resets a loaded server produces, so every other non-zero exit
# (an unreadable schema, a crash, a rejected option) fails the gate.
BLOCKING_FAILED=false

blocking_pass() {
  local name="$1" phases="$2" junit="$REPORT_DIR/schemathesis-$1.xml" exit_code report_exit_code
  shift 2
  rm -f "$junit"
  echo
  echo "-- blocking checks with $name values: response_schema_conformance, not_a_server_error --"
  set +e
  SCHEMATHESIS_HOOKS=schemathesis_reach PYTHONPATH="$HERE${PYTHONPATH:+:$PYTHONPATH}" st "$@" run "$SCHEMA_URL" \
    -u "$API_URL" \
    --checks response_schema_conformance,not_a_server_error \
    --phases "$phases" \
    --workers 1 \
    --request-retries 3 \
    --max-examples "$MAX_EXAMPLES" \
    --suppress-health-check all \
    --report junit --report-junit-path "$junit" \
    2>&1 | tee "$REPORT_DIR/schemathesis-$name.log"
  exit_code=${PIPESTATUS[0]}

  # An exit code of 0 proves nothing when no operation was exercised.
  "$PYTHON_BIN" - "$junit" <<'PY'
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
raise SystemExit(0 if cases and not skipped and not failed else 1)
PY
  report_exit_code=$?
  set -e
  echo "   $name values: exit $exit_code, report check exit $report_exit_code"
  if [[ "$exit_code" -ne 0 || "$report_exit_code" -ne 0 ]]; then
    BLOCKING_FAILED=true
  fi
}

# Existing names and a key take the requests past sign-in and the lookup. This pass goes first, because
# the generated keys of the next one lock the client out.
export SCHEMATHESIS_ANSWERS="$REPORT_DIR/schemathesis-answers.txt"
export SCHEMATHESIS_TARGET="$TARGET_DIR/target.json"
rm -f "$SCHEMATHESIS_ANSWERS"
echo
echo "-- one request to each operation that should succeed --"
"$PYTHON_BIN" "$HERE/schemathesis_seeds.py" "$SCHEMA_URL" "$API_URL" || BLOCKING_FAILED=true
blocking_pass existing examples,fuzzing --config-file "$TARGET_DIR/schemathesis.toml"
echo
echo "-- operations of the OpenAPI document that gave a success answer --"
"$PYTHON_BIN" "$HERE/schemathesis_reach.py" "$SCHEMA_URL" "$SCHEMATHESIS_ANSWERS" \
  "$HERE/not-checked-operations.json" || BLOCKING_FAILED=true
unset SCHEMATHESIS_ANSWERS SCHEMATHESIS_TARGET

blocking_pass generated fuzzing

# Advisory pass: status-code / content-type documentation completeness.
echo
echo "-- advisory checks: status_code_conformance, content_type_conformance --"
set +e
st run "$SCHEMA_URL" \
  -u "$API_URL" \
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
echo "   blocking checks failed: $BLOCKING_FAILED"
echo "   advisory checks exit: $ADVISORY_RC (documentation gaps; non-blocking unless --strict)"

if [[ "$BLOCKING_FAILED" == "true" ]]; then
  echo "FAIL: response_schema_conformance / not_a_server_error found defects, or an operation was not checked on a success answer."
  exit 1
fi
if [[ "$STRICT" == "true" && "$ADVISORY_RC" -ne 0 ]]; then
  echo "FAIL (strict): advisory status/content-type checks found gaps."
  exit 1
fi
echo "Schemathesis broad-net gate PASSED (blocking checks clean)."
exit 0
