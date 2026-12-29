#!/usr/bin/env bash
# Read-only, bounded build-host admission. Never wakes or resizes the host.
#   select-advisory-runner.sh             heavy pool whenever host is fresh and online, else HOSTED_RUNNER
#   select-advisory-runner.sh trunk-full  trunk full-run pool whenever host is fresh and online, else empty
set -uo pipefail
export AWS_MAX_ATTEMPTS=1 AWS_EC2_METADATA_DISABLED=true

emit() {
  echo "runner=$1" >> "${GITHUB_OUTPUT}"
  echo "Advisory compute: $1 ($2)"
  exit 0
}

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
jq -es '
  def labels: (type == "string" and length > 0) or
    (type == "array" and length > 0 and all(.[]; type == "string" and length > 0));
  length == 1 and (.[0] |
    (type == "array" and labels) or
    (type == "object" and (.group | type) == "string" and (.group | length) > 0 and
      ((has("labels") | not) or (.labels | labels))))' <<< "$label" >/dev/null 2>&1 || emit "$hosted" "$pool pool not configured"
[[ -n "${AWS_ACCESS_KEY_ID:-}" ]] || emit "$hosted" 'no health credential'
instance="$(aws --cli-connect-timeout 5 --cli-read-timeout 5 autoscaling describe-auto-scaling-groups \
  --auto-scaling-group-names honua-lane-build-host \
  --query "AutoScalingGroups[0].Instances[?LifecycleState=='InService'] | [0].InstanceId" --output text)" || emit "$hosted" 'host unreadable'
heartbeat="$(aws --cli-connect-timeout 5 --cli-read-timeout 5 ssm get-parameter \
  --name /honua-lane-build-host/gate-runner/heartbeat --query Parameter.Value --output text)" || emit "$hosted" 'heartbeat unreadable'
proof="$(bash "$(dirname "${BASH_SOURCE[0]}")/gate-runner-heartbeat.sh" "$instance" <<< "$heartbeat")" || emit "$hosted" 'invalid heartbeat'
if [[ "$pool" == trunk-full ]]; then
  jq -e '.state != "booting"' <<< "$proof" >/dev/null || emit "$hosted" 'stale, replaced or booting host'
  jq -e '.trunk_full | type == "object" and .version == 1 and (.idle | type) == "number" and (.idle | floor == .) and .idle >= 0 and .idle <= 64' <<< "$heartbeat" >/dev/null || emit "$hosted" 'trunk full-run pool unavailable'
  emit "$(jq -c . <<< "$label")" 'fresh online trunk full-run pool'
fi
jq -e '.heavy_ready == true' <<< "$proof" >/dev/null || emit "$hosted" 'heavy pool offline or stale'
emit "$(jq -c . <<< "$label")" 'fresh online heavy runner'
