#!/usr/bin/env bash
# Run Honua.Postgres.Tests against the PostGIS service container under an inner time budget.
#
# Environment:
#   PG_IMAGE              image label named in failure annotations
#   TEST_TIMEOUT_MINUTES  inner test budget, below the job's timeout-minutes
#   COLLECT_COVERAGE      "true" collects XPlat coverage with coverlet.runsettings
set -euo pipefail

: "${PG_IMAGE:?PG_IMAGE is required}"
: "${TEST_TIMEOUT_MINUTES:?TEST_TIMEOUT_MINUTES is required}"

test_args=(
  python3 scripts/ci/run-quarantine-filtered-tests.py
  dotnet test tests/dotnet/Honua.Db.Postgres.Tests/Honua.Postgres.Tests.csproj
  --configuration Release
  --no-build
  --logger "console;verbosity=detailed"
  --results-directory ./artifacts/test-results
)
if [ "${COLLECT_COVERAGE:-false}" = "true" ]; then
  test_args+=(--collect:"XPlat Code Coverage" --settings coverlet.runsettings)
fi
rc=0
start="${SECONDS}"
timeout --kill-after=30s "${TEST_TIMEOUT_MINUTES}m" "${test_args[@]}" || rc=$?
elapsed=$(( SECONDS - start ))
# rc 124: `timeout` sent SIGTERM at the deadline, a proven inner timeout. rc 137 alone is not
# proof: GNU timeout reports 137 both when its own --kill-after SIGKILL fires and when the command
# is SIGKILLed from outside (e.g. the OOM killer) well before the deadline. The wrapper cannot
# deliver any KILL before the budget has elapsed, so a 137 at or after the deadline is the
# kill-after path, while an early 137 is runner resource loss and must not carry the inner-timeout
# marker the merge-train classifier routes through its leg-flake/leg-hang rule.
if [ "${rc}" -eq 124 ] || { [ "${rc}" -eq 137 ] && [ "${elapsed}" -ge $(( TEST_TIMEOUT_MINUTES * 60 )) ]; }; then
  echo "::error::HONUA_MATRIX_LEG_INNER_TIMEOUT image='${PG_IMAGE}' step='Run Postgres compatibility tests' exceeded its ${TEST_TIMEOUT_MINUTES}m inner test budget; killed early instead of burning the job cap."
  exit 124
fi
if [ "${rc}" -eq 137 ]; then
  echo "::error::dotnet test for image '${PG_IMAGE}' died from SIGKILL after ${elapsed}s, before its ${TEST_TIMEOUT_MINUTES}m inner test budget elapsed. That signal came from outside the timeout wrapper (suspect the OOM killer), so this is runner resource loss, not evidence of an inner timeout."
  exit "${rc}"
fi
exit "${rc}"
