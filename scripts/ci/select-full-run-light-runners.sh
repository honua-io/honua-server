#!/usr/bin/env bash
# Read-only, bounded light-pool admission for full-run server-test shards. Prints the light
# host's idle runner count; a missing credential, any read failure, or a stale, replaced or
# booting host prints 0, which keeps every shard hosted. Never wakes or resizes the host.
set -uo pipefail
export AWS_MAX_ATTEMPTS=1 AWS_EC2_METADATA_DISABLED=true

readonly LIGHT_GROUP=honua-light-runners
readonly HEARTBEAT_PARAMETER=/honua-light-runners/heartbeat
readonly MAX_LIGHT_RUNNERS=16

emit() {
  echo "$1"
  echo "Light pool: $1 idle runners ($2)" >&2
  exit 0
}

[[ -n "${AWS_ACCESS_KEY_ID:-}" ]] || emit 0 'no health credential'
instance="$(aws --cli-connect-timeout 5 --cli-read-timeout 5 autoscaling describe-auto-scaling-groups \
  --auto-scaling-group-names "${LIGHT_GROUP}" \
  --query "AutoScalingGroups[0].Instances[?LifecycleState=='InService'] | [0].InstanceId" --output text)" ||
  emit 0 'host unreadable'
heartbeat="$(aws --cli-connect-timeout 5 --cli-read-timeout 5 ssm get-parameter \
  --name "${HEARTBEAT_PARAMETER}" --query Parameter.Value --output text)" || emit 0 'heartbeat unreadable'
proof="$(bash "$(dirname "${BASH_SOURCE[0]}")/gate-runner-heartbeat.sh" "${instance}" <<< "${heartbeat}")" ||
  emit 0 'invalid heartbeat'
[[ "$(jq -r '.state' <<< "${proof}")" != booting ]] || emit 0 'stale, replaced or booting host'
idle="$(jq -r --argjson max "${MAX_LIGHT_RUNNERS}" '
  if (.idle | type) == "number" and .idle == (.idle | floor) and .idle >= 0 and .idle <= $max
  then .idle | floor else 0 end' <<< "${heartbeat}")" || emit 0 'invalid idle count'
emit "${idle}" 'fresh heartbeat'
