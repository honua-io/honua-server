#!/usr/bin/env bash
# Runs Docker client lanes one after another against the server image that is already built.
#
# Usage: BUILD_OUTCOME=success scripts/client-compat/run-lanes.sh <lane>[,<lane>...] <evidence-directory>
#
# Each lane gets a fresh database, seed and server. A failed lane does not stop the next one.
# The evidence of every lane is kept in <evidence-directory>/evidence-client-compat-<lane>, the
# layout that stage-artifacts.sh reads. Exits 1 when a lane failed.
set -uo pipefail

IFS=',' read -r -a lanes <<< "${1:?name at least one lane}"
evidence_directory="${2:?name the evidence directory}"
compose_file=docker/client-compat/compose.yml
failed=()

run_lane() {
  local lane=$1 evidence=artifacts/client-interop/$1 exit_code=1
  local compose=(docker compose -f "${compose_file}" --profile "${lane}")
  mkdir -p "${evidence}"
  if [[ "${BUILD_OUTCOME:-}" == success ]]; then
    "${compose[@]}" build seed "${lane}"
    exit_code=$?
  fi
  if [[ "${exit_code}" -eq 0 ]]; then
    # The server image already exists, so compose reuses it without rebuilding.
    "${compose[@]}" run --rm "${lane}" 2>&1 | tee "${evidence}/lane.log"
    exit_code=${PIPESTATUS[0]}
  fi
  if [[ "${exit_code}" -ne 0 ]]; then
    printf 'lane=%s\nexit_code=%s\nrun_url=%s\n' "${lane}" "${exit_code}" "${RUN_URL:-}" > "${evidence}/lane-exit-code.txt"
    "${compose[@]}" logs --no-color postgres seed honua "${lane}" > "${evidence}/compose.log" 2>&1
  else
    rm -f "${evidence}/lane.log"
  fi
  # Leftovers would give the next lane this lane's server and database.
  docker compose -f "${compose_file}" down --remove-orphans --volumes || exit_code=1
  mkdir -p "${evidence_directory}"
  cp -R "${evidence}" "${evidence_directory}/evidence-client-compat-${lane}" || return 1
  return "${exit_code}"
}

for lane in "${lanes[@]}"; do
  echo "::group::Client lane ${lane}"
  run_lane "${lane}"
  exit_code=$?
  echo "::endgroup::"
  if [[ "${exit_code}" -ne 0 ]]; then
    echo "::error::Lane ${lane} exited with code ${exit_code}"
    failed+=("${lane}")
  fi
done
[[ "${#failed[@]}" -eq 0 ]]
