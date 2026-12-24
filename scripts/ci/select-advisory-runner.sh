#!/usr/bin/env bash
# Read-only, bounded build-host admission. Never wakes or resizes the host.
#   select-advisory-runner.sh             heavy pool, else HOSTED_RUNNER
#   select-advisory-runner.sh trunk-full  trunk full-run pool, else empty: the caller keeps its usual runners
set -uo pipefail
export AWS_MAX_ATTEMPTS=1 AWS_EC2_METADATA_DISABLED=true

emit() {
  echo "runner=$1" >> "${GITHUB_OUTPUT}"
  echo "Advisory compute: $1 ($2)"
  exit 0
}

readonly RESERVED_HEAVY_RUNNERS=2
# Of twelve; two may be restarting. Six build-host runners took longer than hosted ones.
readonly MINIMUM_TRUNK_FULL_RUNNERS=10

pool="${1:-heavy}"
case "$pool" in
  heavy)
    hosted="$(jq -cn --arg label "${HOSTED_RUNNER:-ubuntu-latest}" '$label')"
    label="${HONUA_HEAVY_RUNNER:-}" ;;
  trunk-full)
    hosted=''
    label="${HONUA_TRUNK_FULL_RUNNER:-}" ;;
  *) echo "Unknown runner pool: $pool" >&2; exit 2 ;;
esac
jq -e '
  def labels: (type == "string" and length > 0) or
    (type == "array" and length > 0 and all(.[]; type == "string" and length > 0));
  (type == "array" and labels) or
  (type == "object" and (.group | type == "string" and length > 0) and
    ((has("labels") | not) or (.labels | labels)))'  <<< "$label" >/dev/null 2>&1 || emit "$hosted" "$pool pool not configured"
[[ -n "${AWS_ACCESS_KEY_ID:-}" ]] || emit "$hosted" 'no health credential'
instance="$(aws --cli-connect-timeout 5 --cli-read-timeout 5 autoscaling describe-auto-scaling-groups \
  --auto-scaling-group-names honua-lane-build-host \
  --query "AutoScalingGroups[0].Instances[?LifecycleState=='InService'] | [0].InstanceId" --output text)" || emit "$hosted" 'host unreadable'
heartbeat="$(aws --cli-connect-timeout 5 --cli-read-timeout 5 ssm get-parameter \
  --name /honua-lane-build-host/gate-runner/heartbeat --query Parameter.Value --output text)" || emit "$hosted" 'heartbeat unreadable'
proof="$(bash "$(dirname "${BASH_SOURCE[0]}")/gate-runner-heartbeat.sh" "$instance" <<< "$heartbeat")" || emit "$hosted" 'invalid heartbeat'
if [[ "$pool" == trunk-full ]]; then
  jq -e '.state != "booting"' <<< "$proof" >/dev/null || emit "$hosted" 'stale, replaced or booting host'
  jq -e --argjson minimum "$MINIMUM_TRUNK_FULL_RUNNERS" '.trunk_full | .version == 1 and (.idle | type) == "number" and
    .idle >= $minimum' <<< "$heartbeat" >/dev/null || emit "$hosted" 'too few idle trunk full-run runners'
  emit "$(jq -c . <<< "$label")" 'fresh idle trunk full-run pool'
fi
jq -e '.heavy_ready == true' <<< "$proof" >/dev/null || emit "$hosted" 'heavy pool busy or stale'
# Required PR Gate jobs come first: advisory work takes a heavy runner only
# while this many others stay idle for them. The proof above validated the count.
jq -e --argjson reserved "$RESERVED_HEAVY_RUNNERS" '.heavy.idle > $reserved' <<< "$heartbeat" >/dev/null ||
  emit "$hosted" 'idle heavy runners are reserved for required jobs'
emit "$(jq -c . <<< "$label")" 'fresh idle heavy runner'
