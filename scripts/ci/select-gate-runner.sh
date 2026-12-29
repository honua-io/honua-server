#!/usr/bin/env bash
# Chooses where the heavy PR Gate jobs run: the build-host runner label whenever
# the host heartbeat is fresh and online (even if runners are momentarily busy,
# letting GitHub Actions queue dispatch onto the host as slots free up), else
# ubuntu-latest. Wakes a stopped host for later runs but never waits longer than
# GATE_RUNNER_WAIT_SECONDS, and every failure selects the hosted runner so the
# gate cannot hang on an offline host.
#
# Inputs: HONUA_PR_GATE_RUNNER (label; empty disables), HONUA_HEAVY_RUNNER (the
# heavy pool's runs-on JSON; empty keeps start/shard jobs hosted), AWS
# credentials for the wake role, GITHUB_OUTPUT.
# Contract: honua-iac bootstrap/aws-build-host README.

set -uo pipefail

readonly HOSTED_RUNNER=ubuntu-latest
readonly BUILD_HOST_GROUP=honua-lane-build-host
readonly HEARTBEAT_PARAMETER=/honua-lane-build-host/gate-runner/heartbeat
readonly WAIT_SECONDS="${GATE_RUNNER_WAIT_SECONDS:-180}"
readonly POLL_SECONDS="${GATE_RUNNER_POLL_SECONDS:-10}"
# All start jobs (format, analyzers, fast-tests, fast-server-tests) run on the
# build host's heavy pool whenever the host heartbeat is fresh and online.
readonly ALL_START_JOBS=(format analyzers-source analyzers-server analyzers-other architecture unit-fast server-fast server-governance)

heavy_ready=false
start_heavy=","

select_runner() {
  echo "runner=$1" >> "${GITHUB_OUTPUT}"
  echo "heavy_ready=${heavy_ready}" >> "${GITHUB_OUTPUT}"
  echo "start_heavy=${start_heavy}" >> "${GITHUB_OUTPUT}"
  echo "PR Gate compute: $1 ($2); heavy_ready=${heavy_ready}; heavy start jobs: ${start_heavy}"
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    echo "PR Gate compute: \`$1\` ($2); heavy_ready=\`${heavy_ready}\`; heavy start jobs: \`${start_heavy}\`" >> "${GITHUB_STEP_SUMMARY}"
  fi
  exit 0
}

# Validates that HONUA_HEAVY_RUNNER is a single well-formed runs-on JSON selector.
heavy_pool_configured() {
  jq -es '
    def labels: (type == "string" and length > 0) or
      (type == "array" and length > 0 and all(.[]; type == "string" and length > 0));
    length == 1 and (.[0] |
      (type == "string" and length > 0) or
      (type == "array" and labels) or
      (type == "object" and (.group | type) == "string" and (.group | length) > 0 and
        ((has("labels") | not) or (.labels | labels))))' <<< "${HONUA_HEAVY_RUNNER:-}" >/dev/null 2>&1
}

all_start_jobs_csv() {
  local planned="," job
  for job in "${ALL_START_JOBS[@]}"; do
    planned+="${job},"
  done
  echo "${planned}"
}

group_field() {
  aws autoscaling describe-auto-scaling-groups --auto-scaling-group-names "${BUILD_HOST_GROUP}" \
    --query "AutoScalingGroups[0].$1" --output text
}

# Prints ready, busy or booting for the in-service instance's latest heartbeat.
host_state() {
  local instance heartbeat
  instance="$(group_field "Instances[?LifecycleState=='InService'] | [0].InstanceId")" || return 1
  heartbeat="$(aws ssm get-parameter --name "${HEARTBEAT_PARAMETER}" --query Parameter.Value --output text)" || return 1
  bash "$(dirname "${BASH_SOURCE[0]}")/gate-runner-heartbeat.sh" "${instance}" <<< "${heartbeat}"
}

label="${HONUA_PR_GATE_RUNNER:-}"
[[ -n "${label}" ]] || select_runner "${HOSTED_RUNNER}" "build-host runner not configured"
[[ -n "${AWS_ACCESS_KEY_ID:-}" ]] || select_runner "${HOSTED_RUNNER}" "no build-host wake credentials"

desired="$(group_field DesiredCapacity)" || select_runner "${HOSTED_RUNNER}" "build host unreadable"
if [[ "${desired}" == 0 ]]; then
  aws autoscaling set-desired-capacity --auto-scaling-group-name "${BUILD_HOST_GROUP}" --desired-capacity 1 ||
    select_runner "${HOSTED_RUNNER}" "build host wake failed"
fi

deadline=$((SECONDS + WAIT_SECONDS))
while true; do
  proof="$(host_state)" || proof='{"state":"unreadable","heavy_ready":false,"heavy_idle":0}'
  heavy_ready="$(jq -r '.heavy_ready == true' <<< "${proof}")"
  heavy_idle="$(jq -r 'if (.heavy_idle | type) == "number" then .heavy_idle else 0 end' <<< "${proof}")"
  state="$(jq -r '.state' <<< "${proof}")"
  case "${state}" in
    ready|busy)
      if [[ "${heavy_ready}" == true ]] && heavy_pool_configured; then
        start_heavy="$(all_start_jobs_csv)"
      fi
      select_runner "${label}" "build host online (${state}; ${heavy_idle} idle heavy runners)" ;;
  esac
  (( SECONDS < deadline )) || {
    heavy_ready=false
    start_heavy=","
    select_runner "${HOSTED_RUNNER}" "build host not ready within ${WAIT_SECONDS}s (${state})"
  }
  sleep "${POLL_SECONDS}"
done
