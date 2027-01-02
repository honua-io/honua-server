#!/usr/bin/env bash
set -uo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
compose_file="${repo_root}/docker/gp-reliability/compose.yml"
owned_server="$repo_root/scripts/ci/owned-server.py"
HONUA_GP_PORT="$(python3 "$owned_server" port --variable HONUA_GP_PORT --ci-default 18080)" || exit 2
HONUA_GP_PEER_PORT="$(python3 "$owned_server" port --variable HONUA_GP_PEER_PORT --ci-default 18081)" || exit 2
export HONUA_GP_PORT HONUA_GP_PEER_PORT
receipt_root="${HONUA_GP_RECEIPT_DIR:-${repo_root}/artifacts/gp-lifecycle}"
base_url="http://127.0.0.1:${HONUA_GP_PORT}"
api_key="gp-reliability-admin"
project_name="honua-gp-reliability-${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-$$}"
kms_state_dir=""
kms_network_id=""
topology_started=false
lane="${HONUA_GP_LANE:-lifecycle}"
run_url="${GITHUB_SERVER_URL:-https://github.com}/${GITHUB_REPOSITORY:-local}/actions/runs/${GITHUB_RUN_ID:-local}"
candidate_source_sha="${HONUA_GP_SOURCE_SHA:-}"
candidate_source_sha="${candidate_source_sha,,}"
payload='{"inputs":{"wkb":"AQEAAABQ/Bhz15pewNDVVuwv40JA","srid":4326,"distance":500}}'
native_source="$(jq -cn '{type:"FeatureCollection",features:[range(0;500) as $id|{type:"Feature",properties:{id:$id},geometry:{type:"Point",coordinates:[(-157.8583 + ($id % 100) / 10000), (21.3069 + ($id % 50) / 10000)]}}]}' | base64 -w0)"
native_payload="$(jq -cn --arg source "${native_source}" '{inputs:{source:$source,targetFormat:"GeoJSON",sourceFormat:"GeoJSON"}}')"
mkdir -p "${receipt_root}"
# #4401: which process a job ran is recorded per job id, never inferred from the
# scenario name. Most scenarios submit gdal.ogr2ogr with ${native_payload} under
# names that carry no "native" marker (duplicate-delivery, retry, stale-lease,
# queue-backlog, restart-*-results-read, ...), so a name-based guess would apply
# the geometry.buffer output check to an ogr2ogr point collection and fail every
# one of them. A FILE, not a shell variable: submit_async runs inside a command
# substitution subshell, so an assignment there would not survive.
job_process_root="${receipt_root}/.job-process"
mkdir -p "${job_process_root}"

case "${lane}" in
  output-store)
    declared_scenarios=(topology output-store-attestation cleanup)
    ;;
  heartbeat-recovery)
    declared_scenarios=(topology stale-lease cleanup)
    ;;
  terminal-result-recovery)
    declared_scenarios=(topology terminal-result-recovery cleanup)
    ;;
  output-store-outage)
    declared_scenarios=(topology output-write-failure cleanup)
    ;;
  crash-boundaries)
    declared_scenarios=(topology)
    for boundary in output-bytes-written-unpublished artifact-reference-published-terminal-cas-pending terminal-committed-registration-pending; do
      declared_scenarios+=("crash-${boundary}-worker" "crash-${boundary}-store")
    done
    declared_scenarios+=(cleanup)
    ;;
  output-store-dr)
    declared_scenarios=(topology output-store-attestation output-store-dr cleanup)
    ;;
  lifecycle)
    declared_scenarios=(topology output-store-attestation sync async cancel-claimed cancel-native-process-started \
      cancel-output-bytes-written-unpublished cancel-artifact-reference-published-terminal-cas-pending \
      mcp-cancel-native-process-started idempotency retry timeout-cooperative timeout-ignoring \
      restart-worker-accepted restart-worker-running restart-worker-terminal restart-worker-results-read \
      restart-server-accepted restart-server-running restart-server-terminal restart-server-results-read \
      restart-postgres-accepted restart-postgres-running restart-postgres-terminal restart-postgres-results-read \
      duplicate-delivery cleanup)
    ;;
  resilience)
    declared_scenarios=(topology poison-job stale-lease output-write-failure queue-backlog ttl-cleanup \
      retry-exhaustion output-size-cap tenant-quotas-backpressure-nondisclosure sustained-soak cleanup)
    ;;
  self-test)
    declared_scenarios=(assertion-failure follow-up cleanup)
    ;;
  *)
    echo "HONUA_GP_LANE must be output-store, output-store-outage, heartbeat-recovery, terminal-result-recovery, output-store-dr, crash-boundaries, lifecycle, resilience, or self-test" >&2
    exit 2
    ;;
esac

declare -A receipt_written=()
scenario_name=""
peer_url="http://127.0.0.1:${HONUA_GP_PEER_PORT:-18081}"
barrier_root="${HONUA_GP_BARRIER_ROOT-}"
[[ -n "$barrier_root" ]] || barrier_root="$receipt_root/barriers"
object_root="${HONUA_GP_OBJECT_ROOT-}"
[[ -n "$object_root" ]] || object_root="$receipt_root/objects"
export HONUA_GP_BARRIER_ROOT="$barrier_root" HONUA_GP_OBJECT_ROOT="$object_root"
mkdir -p "$barrier_root" "$object_root"
chmod 777 "$barrier_root" "$object_root"
scenario_started_at=""
scenario_state_file=""
scenario_transition_file=""
scenario_disruption_file=""
scenario_attempt_file=""
scenario_evidence_file=""
scenario_finding=""
scenario_cleanup_failure=""
preflight_failure=""
runtime_taint=""
failures=0
finished=0
observed_candidate_file="${receipt_root}/.observed-candidate.json"

now() { date -u +%Y-%m-%dT%H:%M:%SZ; }

scenario_fail() {
  scenario_finding="$1"
  return 1
}

scenario_state_reset() {
  scenario_name="$1"
  scenario_evidence_file="$receipt_root/.$scenario_name.evidence.json"
  jq -n '{}' > "$scenario_evidence_file"
  scenario_started_at="$(now)"
  scenario_state_file="${receipt_root}/.${scenario_name}.state.json"
  scenario_transition_file="${receipt_root}/.${scenario_name}.transitions.ndjson"
  scenario_disruption_file="${receipt_root}/.${scenario_name}.disruptions.ndjson"
  scenario_attempt_file="${receipt_root}/.${scenario_name}.attempts"
  scenario_finding=""
  : > "${scenario_transition_file}"
  : > "${scenario_disruption_file}"
  printf '1\n' > "${scenario_attempt_file}"
  jq -n '{sha256:null,bytes:0}' > "${scenario_state_file}"
}

record_transition() {
  local state="$1"
  [[ -n "${scenario_transition_file}" ]] || return 0
  jq -cn --arg observed_at "$(now)" --arg state "${state}" \
    '{observed_at:$observed_at,state:$state}' >> "${scenario_transition_file}"
}

record_disruption() {
  local component="$1" boundary="$2" action="$3"
  [[ -n "${scenario_disruption_file}" ]] || return 0
  jq -cn --arg observed_at "$(now)" --arg component "${component}" \
    --arg boundary "${boundary}" --arg action "${action}" \
    '{observed_at:$observed_at,component:$component,boundary:$boundary,action:$action}' \
    >> "${scenario_disruption_file}"
}

record_attempt() {
  local attempts="$1" current=1
  [[ -f "${scenario_attempt_file}" ]] && current="$(<"${scenario_attempt_file}")"
  (( attempts > current )) && printf '%s\n' "${attempts}" > "${scenario_attempt_file}"
}

set_scenario_evidence() {
  local value="$1"
  jq -e . <<<"$value" > "$scenario_evidence_file"
}

require_digest() {
  local name="$1" value="${!1:-}"
  if [[ ! "${value}" =~ ^[^[:space:]@]+@sha256:[0-9a-f]{64}$ ]]; then
    echo "${name} must be an exact image@sha256 digest" >&2
    return 1
  fi
}

compose() { docker compose --project-name "${project_name}" -f "${compose_file}" "$@"; }

# Job-store reads and the native entry hold: see gp-job-store.sh.
source "${repo_root}/scripts/qualification/gp-job-store.sh"
source "${repo_root}/scripts/qualification/gp-tenant-tokens.sh"

# The topology file is the single source of truth for the store contract: the
# provisioner is driven from the same declarations the containers bind, so a
# marker can never be written for a contract no host actually resolves.
compose_staging_value() {
  # Staging settings are scalars: the first colon separates the key from values
  # such as durations that carry their own colons, and quoting is incidental.
  grep -m1 -E "^[[:space:]]*Geoprocessing__OutputStaging__$1:" "${compose_file}" | cut -d: -f2- | tr -d '" '
}

provision_output_store() {
  local declared computed marker
  local -a arguments
  declared="$(compose_staging_value ConfigurationDigest)"
  [[ -n "${declared}" ]] || {
    preflight_failure="the topology does not declare an output store configuration digest"
    return 1
  }
  marker="${object_root}/.honua-gp-store.json"
  if [[ -e "${marker}" ]]; then
    # Re-run against a retained volume: read the contract already attested there
    # rather than declaring a second one over durable bytes.
    computed="$(jq -r '.ConfigurationDigest // empty' "${marker}" 2>/dev/null)"
  else
    arguments=(
      --root-path "${object_root}"
      --store-reference "$(compose_staging_value StoreReference)"
      --persistence-class "$(compose_staging_value PersistenceClass)"
      --backup-identity "$(compose_staging_value BackupIdentity)"
      --backup-store-references "$(compose_staging_value BackupStoreReferences__0)"
      --key-prefix "$(compose_staging_value KeyPrefix)"
      --max-inline-artifact-bytes "$(compose_staging_value MaxInlineArtifactBytes)"
      --read-lease-duration "$(compose_staging_value ReadLeaseDuration)"
      --sweep-interval "$(compose_staging_value SweepInterval)"
      --sweep-grace "$(compose_staging_value SweepGrace)"
      --orphan-retention "$(compose_staging_value OrphanRetention)"
    )
    computed="$("${repo_root}/scripts/operations/initialize-gp-output-store.sh" "${arguments[@]}")" || {
      preflight_failure="the shared output volume could not be provisioned from the declared store contract"
      return 1
    }
    chmod 644 "${marker}"
  fi
  # An independent SHA-256 of the same canonical form the runtime recomputes:
  # a mismatch here is a topology defect, not a container that failed to boot.
  [[ "${computed}" == "${declared}" ]] || {
    preflight_failure="provisioned store digest ${computed} does not match the topology's declared ${declared}"
    return 1
  }
}

auth_curl() { curl --fail-with-body --silent --show-error -H "X-API-Key: ${api_key}" "$@"; }
tenant_curl() { local token="$1"; shift; curl --silent --show-error -H "Authorization: Bearer ${token}" "$@"; }

image_id() {
  docker image inspect --format '{{index .RepoDigests 0}}' "$1"
}

verify_image_revision() {
  local name="$1" image="$2" revision
  revision="$(docker image inspect --format '{{index .Config.Labels "org.opencontainers.image.revision"}}' "${image}")"
  if [[ "${revision,,}" != "${candidate_source_sha}" ]]; then
    echo "${name} image revision '${revision}' does not match candidate ${candidate_source_sha}" >&2
    return 1
  fi
}

write_receipt() {
  local scenario="$1" outcome="$2" finding="${3:-}" job_id="${4:-}" terminal="${5:-}" output_sha="${6:-}"
  local path="${receipt_root}/${scenario}.json" completed_at attempts candidate_file
  if [[ -e "${path}" ]]; then
    receipt_written["${scenario}"]=$(( ${receipt_written["${scenario}"]:-0} + 1 ))
    return 1
  fi
  [[ -n "${output_sha}" ]] && jq --arg sha "${output_sha}" '.sha256=$sha' "${scenario_state_file}" > "${scenario_state_file}.tmp" && mv "${scenario_state_file}.tmp" "${scenario_state_file}"
  completed_at="$(now)"
  attempts=1; [[ -f "${scenario_attempt_file}" ]] && attempts="$(<"${scenario_attempt_file}")"
  candidate_file="${observed_candidate_file}"
  if [[ ! -f "${candidate_file}" ]]; then
    candidate_file="${receipt_root}/.empty-candidate.json"
    printf '%s\n' '{"requested":{"server_image":"","worker_image":"","source_sha":""},"observed":null}' > "${candidate_file}"
  fi
  # Evidence and transition histories can exceed the OS argument-size limit.
  # Read their files directly, then atomically publish only a complete receipt.
  jq -n \
    --slurpfile evidence "${scenario_evidence_file}" \
    --arg schema "honua.gp-lifecycle-receipt.v2" \
    --arg lane "${lane}" --arg scenario "${scenario}" --arg outcome "${outcome}" --arg finding "${finding}" \
    --arg job_id "${job_id}" --arg terminal "${terminal}" --arg source_sha "${candidate_source_sha}" \
    --arg started_at "${scenario_started_at:-${completed_at}}" --arg completed_at "${completed_at}" \
    --arg run_url "${run_url}" --argjson attempts "${attempts}" --slurpfile transitions "${scenario_transition_file}" \
    --slurpfile disruptions "${scenario_disruption_file}" --slurpfile output "${scenario_state_file}" --slurpfile candidate "${candidate_file}" \
    '{schema:$schema,lane:$lane,scenario:$scenario,outcome:$outcome,finding:(if $finding=="" then null else $finding end),started_at:$started_at,completed_at:$completed_at,attempt_count:$attempts,state_transitions:$transitions,disruptions:$disruptions,output:$output[0],job:{id:(if $job_id=="" then null else $job_id end),terminal_state:(if $terminal=="" then null else $terminal end)},evidence:$evidence[0],candidate:$candidate[0],source_sha:$source_sha,github:{run_url:$run_url,run_id:(env.GITHUB_RUN_ID // "local"),run_attempt:(env.GITHUB_RUN_ATTEMPT // "1")}}' \
    > "${path}.tmp" || { rm -f "${path}.tmp"; return 1; }
  mv "${path}.tmp" "${path}" || return 1
  receipt_written["${scenario}"]=1
}

wait_ready() {
  python3 "$owned_server" wait --container "$(compose ps -q server)" --container-port 8080 \
    --url "${base_url}/healthz/ready" --body Ready --timeout 180
}

wait_peer_ready() {
  python3 "$owned_server" wait --container "$(compose ps -q server-peer)" --container-port 8080 \
    --url "${peer_url}/healthz/ready" --body Ready --timeout 180
}

# Records/reads the process a job was submitted with. See ${job_process_root} above.
record_job_process() {
  local job="$1" process="$2"
  [[ -n "${job}" ]] || return 0
  printf '%s' "${process}" > "${job_process_root}/${job//[^A-Za-z0-9._-]/_}"
}

job_process_of() {
  local job="$1" path="${job_process_root}/${1//[^A-Za-z0-9._-]/_}"
  [[ -n "${job}" && -s "${path}" ]] || return 0
  cat "${path}"
}

submit_async() {
  local process="${1:-geometry.buffer}" body="${2:-${payload}}" response job
  response="$(auth_curl -H 'Content-Type: application/json' -H 'Prefer: respond-async' \
    -d "${body}" "${base_url}/ogc/processes/processes/${process}/execution")"
  job="$(jq -er '.jobID // .jobId' <<<"${response}")" || return 1
  record_job_process "${job}" "${process}"
  printf '%s' "${job}"
}

status_json() {
  local job_id="$1" body status attempts
  body="$(auth_curl "${base_url}/ogc/processes/jobs/${job_id}")" || return 1
  status="$(jq -r '.status // "unknown"' <<<"${body}")"
  attempts="$(jq -r '.attemptCount // 1' <<<"${body}")"
  record_transition "${status}"
  record_attempt "${attempts}"
  printf '%s' "${body}"
}

wait_terminal() {
  local job_id="$1" deadline=$((SECONDS + ${HONUA_GP_SCENARIO_TIMEOUT_SECONDS:-180})) body status
  while (( SECONDS < deadline )); do
    if body="$(status_json "${job_id}" 2>/dev/null)"; then
      status="$(jq -r '.status' <<<"${body}")"
      case "${status}" in successful|failed|dismissed) printf '%s' "${body}"; return 0;; esac
    fi
    sleep 1
  done
  return 1
}

wait_running() {
  local job_id="$1" deadline=$((SECONDS + 30)) body status
  while (( SECONDS < deadline )); do
    body="$(status_json "${job_id}" 2>/dev/null || true)"
    status="$(jq -r '.status // empty' <<<"${body}" 2>/dev/null || true)"
    [[ "${status}" == running ]] && return 0
    case "${status}" in successful|failed|dismissed) return 1;; esac
    sleep 0.01
  done
  return 1
}

barrier_directory() {
  printf '%s/%s' "$barrier_root" "$1"
}

wait_barrier() {
  local job="$1" barrier="$2" deadline=$((SECONDS + 60)) ready
  ready="$(barrier_directory "$job")/$barrier.ready.json"
  while (( SECONDS < deadline )); do
    [[ -s "$ready" ]] && { jq -e . "$ready" >/dev/null || return 1; return 0; }
    sleep 0.05
  done
  return 1
}

release_barrier() {
  local job="$1" barrier="$2"
  : > "$(barrier_directory "$job")/$barrier.release"
}

barrier_record() {
  local job="$1" barrier="$2" suffix="${3:-}" path
  [[ -n "$suffix" ]] || suffix=ready
  path="$(barrier_directory "$job")/$barrier.$suffix.json"
  [[ -s "$path" ]] && jq -c . "$path" || printf 'null'
}

object_file_count() {
  local job="$1"
  find "$object_root/gp/outputs/$job" -type f ! -name '*.hold' ! -name '*.readlease' ! -name '*.pending' -print 2>/dev/null | wc -l | tr -d ' '
}

result_status_code() {
  local job="$1" url="$2" body
  body="$(mktemp)"
  curl --silent --show-error -H "X-API-Key: $api_key" -o "$body" -w '%{http_code}' \
    "$url/ogc/processes/jobs/$job/results"
  rm -f "$body"
}

delete_capture() {
  local url="$1" job="$2" slot="$3" headers body code
  headers="$(mktemp)"; body="$(mktemp)"
  code="$(curl --silent --show-error -H "X-API-Key: $api_key" -X DELETE \
    -D "$headers" -o "$body" -w '%{http_code}' "$url/ogc/processes/jobs/$job")"
  printf '%s' "$code" > "$receipt_root/.$scenario_name.$slot.cancel-code"
  jq -c . "$body" > "$receipt_root/.$scenario_name.$slot.cancel.json" 2>/dev/null || printf '{}' > "$receipt_root/.$scenario_name.$slot.cancel.json"
  rm -f "$headers" "$body"
  printf '%s' "$code"
}

cancel_barrier_job() {
  local target="$1" protocol="${2:-ogc}" job cancel_url="$base_url" request_at
  local mcp_ack=null cancel_source first_semantics second_semantics response_one response_two
  local process_ready output_ready terminal_ready signal_observed result_code_after result_code_late
  local child_pid="" child_alive worker_container="" original_child_pid="" original_worker_container="" child_probe
  request_at="$(now)"
  job="$(submit_async gdal.ogr2ogr "$native_payload")" || return 1

  # A worker paused at the native entry alone writes no claimed barrier.
  if ! native_entry_hold_active; then
    wait_barrier "$job" claimed || return 1
  fi
  if [[ "$target" != claimed ]]; then
    native_entry_hold_active || release_barrier "$job" claimed
    wait_barrier "$job" native-process-started || return 1
    process_ready="$(barrier_record "$job" native-process-started)"
    child_pid="$(jq -r '.childProcessId // empty' <<<"$process_ready")"
    worker_container="$(compose ps -q worker)"
    original_child_pid="$child_pid"; original_worker_container="$worker_container"
    if [[ "$target" == native-process-started ]]; then
      [[ -n "$child_pid" && -n "$worker_container" ]] || {
        scenario_fail "native-process-started barrier did not report a child PID"
        return 1
      }
      docker exec "$worker_container" kill -0 "$child_pid" >/dev/null 2>&1 || {
        scenario_fail "native child was not alive at the cancellation barrier"
        return 1
      }
    fi
  fi
  if [[ "$target" == output-bytes-written-unpublished || "$target" == artifact-reference-published-terminal-cas-pending ]]; then
    release_barrier "$job" native-process-started
    wait_barrier "$job" output-bytes-written-unpublished || return 1
  fi
  if [[ "$target" == artifact-reference-published-terminal-cas-pending ]]; then
    release_barrier "$job" output-bytes-written-unpublished
    wait_barrier "$job" artifact-reference-published-terminal-cas-pending || return 1
  fi

  if [[ "$target" == artifact-reference-published-terminal-cas-pending ]]; then
    compose restart server >/dev/null || return 1
    wait_ready || return 1
    cancel_url="$peer_url"
  elif [[ "$target" == claimed || "$target" == output-bytes-written-unpublished ]]; then
    cancel_url="$peer_url"
  fi

  if [[ "$protocol" == mcp ]]; then
    # The job was submitted through the first replica; the installed SDK cancels
    # it through the peer. The acknowledgement is not the cessation oracle.
    cancel_url="$peer_url"
    HONUA_GP_MCP_API_KEY="$api_key" node "$repo_root/scripts/qualification/mcp/cancel-durable-job.mjs" \
      "$cancel_url" "$job" > "$receipt_root/.$scenario_name.mcp-ack.json" || {
      scenario_fail "installed MCP client did not acknowledge repeat cancellation"
      return 1
    }
    mcp_ack="$(cat "$receipt_root/.$scenario_name.mcp-ack.json")"
    jq -e --arg job "$job" '.schema == "honua.gp-mcp-cancellation-ack/v1" and .jobId == $job
      and .tool == "honua_cancel_job" and .executionCessationProven == false
      and .sdkVersion == "1.32.1" and .clientLockSha256 == "5e6b28f4c29b82b799190e9e92083c7aca38b879afc7e242bee4320a711e195f"
      and .clientSource == "372d9ad1366a5fa28165e7ebbc7481e6e1ca13c4"
      and (.adapterSha256 | test("^[0-9a-f]{64}$")) and (.responses | length == 2)
      and all(.responses[]; .jobId == $job and .status == "cancellation_requested" and .cancellationRequested == true)' \
      <<< "$mcp_ack" >/dev/null || { scenario_fail "invalid MCP cancellation acknowledgement binding"; return 1; }
    cancel_source="installed MCP honua_cancel_job via $cancel_url"
    response_one=""; response_two=""
  else
    response_one="$(delete_capture "$cancel_url" "$job" first)"
    response_two="$(delete_capture "$cancel_url" "$job" second)"
    [[ "$response_one" =~ ^2[0-9][0-9]$ && "$response_two" == "$response_one" ]] || {
      scenario_fail "repeat cancellation did not preserve HTTP idempotency semantics"
      return 1
    }
    first_semantics="$(jq -c '{status,jobID,jobId}' "$receipt_root/.$scenario_name.first.cancel.json")"
    second_semantics="$(jq -c '{status,jobID,jobId}' "$receipt_root/.$scenario_name.second.cancel.json")"
    [[ "$first_semantics" == "$second_semantics" && "$first_semantics" != '{"status":null,"jobID":null,"jobId":null}' ]] || {
      scenario_fail "repeat cancellation changed the OGC response semantics"
      return 1
    }
    cancel_source="OGC DELETE via $cancel_url"
  fi

  terminal="$(wait_terminal "$job")" || return 1
  state="$(jq -r '.status' <<<"$terminal")"
  [[ "$state" == dismissed ]] || {
    scenario_fail "in-flight cancellation did not converge to Dismissed"
    return 1
  }
  jq -e 'all(.[]; .state != "successful")' <(jq -s '.' "$scenario_transition_file") >/dev/null || {
    scenario_fail "cancelled job was observed as Success after cancellation"
    return 1
  }
  result_code_after="$(result_status_code "$job" "$cancel_url")"
  [[ "$result_code_after" == 410 || "$result_code_after" == 404 ]] || {
    scenario_fail "cancelled job retained a readable result"
    return 1
  }
  sleep 2
  result_code_late="$(result_status_code "$job" "$cancel_url")"
  [[ "$result_code_late" == "$result_code_after" ]] || {
    scenario_fail "cancelled job later changed result visibility"
    return 1
  }

  process_ready="$(barrier_record "$job" native-process-started)"
  output_ready="$(barrier_record "$job" output-bytes-written-unpublished)"
  terminal_ready="$(barrier_record "$job" artifact-reference-published-terminal-cas-pending)"
  signal_observed='null'
  for barrier in claimed native-process-started output-bytes-written-unpublished artifact-reference-published-terminal-cas-pending; do
    candidate_signal="$(barrier_record "$job" "$barrier" signal-observed)"
    if [[ "$candidate_signal" != null ]]; then
      signal_observed="$candidate_signal"
      break
    fi
  done
  # Preserve the PID/container observed before cancellation even if a later
  # barrier read is missing. Transport failure is not process-exit evidence.
  child_pid="$original_child_pid"
  worker_container="$original_worker_container"
  if [[ -z "$child_pid" ]]; then
    child_pid="$(jq -r '.childProcessId // empty' <<<"$process_ready")"
    worker_container="$(compose ps -q worker)"
  fi
  child_alive=false
  if [[ -n "$child_pid" ]]; then
    [[ "$child_pid" =~ ^[1-9][0-9]*$ && -n "$worker_container" ]] || {
      scenario_fail "native child identity is invalid after cancellation"; return 1;
    }
    [[ "$(docker inspect --type container --format '{{.State.Running}}' "$worker_container")" == true ]] || {
      scenario_fail "original worker is not observable and running after cancellation"; return 1;
    }
    child_probe="$(docker exec "$worker_container" sh -c '
      test -d /proc && test -r /proc/self/stat || exit 71
      if test -d "/proc/$1"; then printf alive; else printf absent; fi
    ' sh "$child_pid")" || {
      scenario_fail "native child cessation probe failed after cancellation"; return 1;
    }
    [[ "$child_probe" == absent ]] || {
      scenario_fail "native child process remained alive or its absence was not proved after cancellation"
      return 1
    }
  fi

  record="$(job_record "$job")" || { scenario_fail "job record was not readable from the job store"; return 1; }
  pending="$(job_queue_position "$job" pending || true)"
  claimed_score="$(job_queue_position "$job" claimed || true)"
  after_objects="$(object_file_count "$job")"
  [[ "$after_objects" == 0 ]] || {
    scenario_fail "cancelled job retained staged objects after retention cleanup"
    return 1
  }
  set_scenario_evidence "$(jq -n \
    --arg request_at "$request_at" \
    --arg cancel_source "$cancel_source" --argjson mcp_ack "$mcp_ack" \
    --arg response_one "$response_one" --arg response_two "$response_two" \
    --arg result_code_after "$result_code_after" --arg result_code_late "$result_code_late" \
    --argjson process "$process_ready" --argjson output "$output_ready" --argjson terminal "$terminal_ready" \
    --argjson signal "$signal_observed" \
    --argjson child_alive "$child_alive" --argjson observed_child_pid "${child_pid:-null}" \
    --arg observed_worker "$worker_container" \
    --argjson record "$record" --arg pending "$pending" --arg claimed "$claimed_score" \
    --argjson objects_after "$after_objects" \
    --argjson transitions "$(jq -s '.' "$scenario_transition_file")" \
    '{request_at:$request_at,claim_at:$record.claimedAt,worker_id:$record.claimedBy,process:$process,output:$output,terminal_fence:$terminal,artifact_references:($record.artifactReferences // []),timeout_source:null,cancellation_source:$cancel_source,cancellation_responses:{first_http:$response_one,second_http:$response_two,mcp_acknowledgement:$mcp_ack},signal_observed_at:($signal.observedAt // null),child_process:{pid:$observed_child_pid,worker_container:$observed_worker,exit_observed:($child_alive|not)},terminal_history:$transitions,attempt_count:($record.attemptCount // null),queue_membership:{pending_score:(if $pending=="" then null else $pending end),claimed_score:(if $claimed=="" then null else $claimed end)},result_visibility:{after_terminal:$result_code_after,late:$result_code_late},object_inventory:{after_retention_cleanup:$objects_after}}')"
  write_receipt "$scenario_name" pass "" "$job" "$state"
}

# honua-server#4401: the digest below proves the results document is non-empty and stable,
# not that it is CORRECT — a numerically wrong buffer had the same sha shape as a right one.
# verify_buffer_semantics adds the missing half: it decodes the produced GeoJSON and checks
# the properties a buffer of the harness's fixed input point must have.
#
# The input is a Point at (-122.4194, 37.7749) buffered by 500 (see $payload). The checks are
# deliberately unit-agnostic — the harness runs against digest-pinned images whose CRS handling
# is what is under test — so they assert shape rather than an absolute radius:
#   * the output geometry is a Polygon, i.e. the operation transformed the input rather than
#     echoing it back;
#   * its ring is closed and has enough vertices to be a real buffer, not a degenerate box;
#   * its bounding box is non-degenerate and CONTAINS the input point, so the buffer is
#     centred on what was submitted rather than on the origin or on a stale fixture;
#   * the bbox is near-square, which a point buffer must be and a passthrough or a
#     wrong-CRS result is not.
verify_buffer_semantics() {
  local results_file="$1" geometry ring_count closed minx miny maxx maxy width height ratio
  local input_x=-122.4194 input_y=37.7749

  geometry="$(jq -c '
    [.. | objects | select(has("type") and has("coordinates")) | select(.type=="Polygon" or .type=="MultiPolygon")] | first // empty
  ' "${results_file}")" || return 1

  if [[ -z "${geometry}" || "${geometry}" == "null" ]]; then
    printf 'FINDING: buffer output contains no Polygon geometry'
    return 1
  fi

  ring_count="$(jq -r '[.. | arrays | select(length==2) | select(.[0]|type=="number")] | length' <<<"${geometry}")"
  if (( ring_count < 8 )); then
    printf 'FINDING: buffer output has only %s vertices; not a buffered polygon' "${ring_count}"
    return 1
  fi

  closed="$(jq -r '
    (if .type=="Polygon" then .coordinates[0] else .coordinates[0][0] end) as $r
    | if ($r[0] == $r[-1]) then "yes" else "no" end
  ' <<<"${geometry}")"
  if [[ "${closed}" != "yes" ]]; then
    printf 'FINDING: buffer output ring is not closed'
    return 1
  fi

  read -r minx miny maxx maxy <<<"$(jq -r '
    [.. | arrays | select(length==2) | select(.[0]|type=="number")] as $pts
    | [($pts | map(.[0]) | min), ($pts | map(.[1]) | min),
       ($pts | map(.[0]) | max), ($pts | map(.[1]) | max)] | @tsv
  ' <<<"${geometry}")"

  width="$(awk -v a="${maxx}" -v b="${minx}" 'BEGIN{printf "%.12f", a-b}')"
  height="$(awk -v a="${maxy}" -v b="${miny}" 'BEGIN{printf "%.12f", a-b}')"
  if awk -v w="${width}" -v h="${height}" 'BEGIN{exit !(w<=0 || h<=0)}'; then
    printf 'FINDING: buffer output bounding box is degenerate (%s x %s)' "${width}" "${height}"
    return 1
  fi

  if awk -v x="${input_x}" -v lo="${minx}" -v hi="${maxx}" 'BEGIN{exit !(x<lo || x>hi)}'; then
    printf 'FINDING: buffer output does not contain the input X %s (bbox %s..%s)' "${input_x}" "${minx}" "${maxx}"
    return 1
  fi
  if awk -v y="${input_y}" -v lo="${miny}" -v hi="${maxy}" 'BEGIN{exit !(y<lo || y>hi)}'; then
    printf 'FINDING: buffer output does not contain the input Y %s (bbox %s..%s)' "${input_y}" "${miny}" "${maxy}"
    return 1
  fi

  ratio="$(awk -v w="${width}" -v h="${height}" 'BEGIN{printf "%.6f", (w>h ? w/h : h/w)}')"
  if awk -v r="${ratio}" 'BEGIN{exit !(r > 2.0)}'; then
    printf 'FINDING: buffer of a point produced a %sx-elongated bbox; not a point buffer' "${ratio}"
    return 1
  fi

  return 0
}

result_digest() {
  local tmp digest bytes semantics process
  tmp="$(mktemp)"
  if ! auth_curl "${base_url}/ogc/processes/jobs/$1/results" > "${tmp}"; then
    rm -f "${tmp}"
    return 1
  fi
  digest="$(sha256sum "${tmp}" | cut -d' ' -f1)"
  bytes="$(wc -c < "${tmp}")"

  # #4401: a sha over a non-empty document passed for a numerically wrong output. The
  # semantic oracle below only describes the fixed geometry.buffer payload, so it applies
  # to jobs that actually submitted geometry.buffer — read back from the recorded process,
  # not guessed from the scenario name.
  process="$(job_process_of "$1")"
  if [[ "${HONUA_GP_VERIFY_BUFFER_SEMANTICS:-1}" == "1" && "${process}" == "geometry.buffer" ]]; then
    if ! semantics="$(verify_buffer_semantics "${tmp}")"; then
      jq -n --arg sha "${digest}" --argjson bytes "${bytes}" --arg semantics "${semantics}" \
        --arg process "${process}" \
        '{sha256:$sha,bytes:$bytes,process:$process,output_semantics:$semantics}' > "${scenario_state_file}"
      rm -f "${tmp}"
      printf '%s' "${semantics}" >&2
      return 1
    fi
    semantics=verified
  elif [[ -z "${process}" ]]; then
    # No recording means the job was not submitted through submit_async or
    # record_job_process; say so in the receipt rather than implying a clean pass.
    semantics=not-applicable-unrecorded-process
  else
    semantics="not-applicable-${process}"
  fi

  jq -n --arg sha "${digest}" --argjson bytes "${bytes}" --arg semantics "${semantics}" \
    --arg process "${process}" \
    '{sha256:$sha,bytes:$bytes,process:$process,output_semantics:$semantics}' > "${scenario_state_file}"
  rm -f "${tmp}"
  printf '%s' "${digest}"
}

# Canonicalizes an OGC results document with the requesting host's own origin
# replaced by a fixed token, so two hosts sharing one store compare equal on the
# durable descriptor while any change to a link's path still fails the compare.
normalized_descriptor() {
  jq -cS --arg base "$2" 'walk(if type == "string" and startswith($base)
    then "{host}" + .[($base | length):] else . end)' <<<"$1"
}

# Deployment qualification for referenced output staging (#3900). Proves the
# candidate rejects an unattested container-local directory, publishes
# credential-free store evidence, and keeps staged bytes byte-identical when
# every producer and consumer container is replaced rather than restarted.
run_output_store_attestation() {
  local scenario="${1:-output-store-attestation}" job terminal state declared
  local ephemeral_root ephemeral_log ephemeral_code attestation
  local before_ids after_ids objects worker_before worker_after worker_attestation
  local content_before content_after sha_before sha_after descriptor_before descriptor_after
  local content_type_before content_type_after content_bytes
  local -a rejection

  declared="$(compose_staging_value ConfigurationDigest)"

  # An existing directory that is not the attested shared mount stands in for
  # container-local ephemeral storage: the server must refuse it, and must not
  # quietly provision it into a supported store.
  ephemeral_root="${receipt_root}/.unattested-store"
  rm -rf "${ephemeral_root}"; mkdir -p "${ephemeral_root}"; chmod 777 "${ephemeral_root}"
  ephemeral_log="$(mktemp)"
  rejection=(
    run --rm --no-deps -T
    -v "${ephemeral_root}:/var/lib/honua/gp-unattested"
    -e Geoprocessing__OutputStaging__LocalRootPath=/var/lib/honua/gp-unattested
    server
  )
  timeout 180 docker compose --project-name "${project_name}" -f "${compose_file}" "${rejection[@]}" > "${ephemeral_log}" 2>&1
  ephemeral_code=$?
  if (( ephemeral_code == 124 || ephemeral_code == 137 )); then
    rm -f "${ephemeral_log}"
    write_receipt "${scenario}" fail "FINDING: unattested store startup timed out rather than failing closed"
    return 1
  fi
  if (( ephemeral_code == 0 )); then
    rm -f "${ephemeral_log}"
    write_receipt "${scenario}" fail "FINDING: an unattested container-local directory satisfied the supported-store precondition"
    return 1
  fi
  if ! grep -qi attestation "${ephemeral_log}"; then
    rm -f "${ephemeral_log}"
    write_receipt "${scenario}" fail "FINDING: unattested store rejection did not name the missing attestation"
    return 1
  fi
  rm -f "${ephemeral_log}"
  if [[ -n "$(find "${ephemeral_root}" -mindepth 1 -print -quit 2>/dev/null)" ]]; then
    write_receipt "${scenario}" fail "FINDING: the rejected store root was provisioned by the server"
    return 1
  fi
  rm -rf "${ephemeral_root}"

  # Credential-free evidence for the release and DR record, path-free by contract.
  # Structured sinks render the same event with and without quoted values.
  attestation="$(compose logs server 2>/dev/null | grep -o 'GP output store attestation: .*' | tr -d '"' | tail -1)"
  if [[ -z "${attestation}" || "${attestation}" != *"configurationDigest=${declared}"* ]]; then
    write_receipt "${scenario}" fail "FINDING: the runtime did not publish the declared store attestation"
    return 1
  fi
  if [[ "${attestation}" == *"$(compose_staging_value LocalRootPath)"* ]]; then
    write_receipt "${scenario}" fail "FINDING: the store attestation disclosed a mount path"
    return 1
  fi

  # A referenced output: MaxInlineArtifactBytes is 1 KiB, so this stages bytes.
  job="$(submit_async gdal.ogr2ogr "${native_payload}")" || {
    write_receipt "${scenario}" fail "submission failed"; return 1; }
  terminal="$(wait_terminal "${job}")" || {
    write_receipt "${scenario}" fail "FINDING: staged output job did not reach a terminal state" "${job}"; return 1; }
  state="$(jq -r '.status' <<<"${terminal}")"
  [[ "${state}" == successful ]] || {
    printf '%s\n' "${terminal}" > "${scenario_evidence_file}"
    write_receipt "${scenario}" fail "unexpected terminal state" "${job}" "${state}"; return 1; }
  objects="$(object_file_count "${job}")"
  (( objects > 0 )) || {
    write_receipt "${scenario}" fail "FINDING: output was not staged by reference on the shared volume" "${job}" "${state}"
    return 1
  }

  content_before="$(mktemp)"
  content_type_before="$(auth_curl -o "${content_before}" -w '%{content_type}' "${base_url}/api/geoprocessing/jobs/${job}/artifacts/0/content")" || {
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: staged artifact was unreadable through the normal server read path" "${job}" "${state}"
    return 1
  }
  content_bytes="$(wc -c < "${content_before}")"
  if [[ "${content_type_before%%;*}" != application/geo+json ]] || (( content_bytes <= 1024 )); then
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: staged GeoJSON media type or byte length is incorrect" "${job}" "${state}"
    return 1
  fi
  jq -n --argjson bytes "${content_bytes}" '{sha256:null,bytes:$bytes}' > "${scenario_state_file}"
  sha_before="$(sha256sum "${content_before}" | cut -d' ' -f1)"
  if ! python3 "${repo_root}/scripts/qualification/verify-gp-store-artifact.py" "${content_before}"; then
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: staged output differs from independently expected fixture values and coordinates" "${job}" "${state}"
    return 1
  fi
  descriptor_before="$(auth_curl "${base_url}/ogc/processes/jobs/${job}/results")" || {
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: staged output descriptor was unreadable" "${job}" "${state}"
    return 1
  }

  # Replacement, not restart: every server and worker container is destroyed and
  # recreated, so only the shared volume can carry these bytes across.
  before_ids="$(compose ps -q server server-peer worker | LC_ALL=C sort | paste -sd, -)"
  worker_before="$(compose ps -q worker | head -1)"
  record_disruption store replacement before-replace
  if [[ "${scenario}" == output-store-dr ]]; then
    python3 "${repo_root}/scripts/qualification/gp-store-recovery.py" \
      --compose-file "${compose_file}" --project "${project_name}" \
      --object-root "${object_root}" --backup-dir "${receipt_root}/backups" \
      --receipt "${receipt_root}/.recovery.json" || {
        rm -f "${content_before}"
        write_receipt "${scenario}" fail "FINDING: staged-output backup/restore failed" "${job}" "${state}"; return 1; }
  else
    compose up -d --force-recreate server server-peer worker >/dev/null || {
      rm -f "${content_before}"
      write_receipt "${scenario}" fail "replacement containers failed to start" "${job}" "${state}"; return 1; }
  fi
  wait_ready && wait_peer_ready || {
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: the replaced topology did not become ready against the attested store" "${job}" "${state}"
    return 1
  }
  record_disruption store replacement after-replace
  after_ids="$(compose ps -q server server-peer worker | LC_ALL=C sort | paste -sd, -)"
  if [[ -z "${before_ids}" || "${before_ids}" == "${after_ids}" ]]; then
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: containers were restarted rather than replaced" "${job}" "${state}"
    return 1
  fi
  # The worker has no health check and the read path below does not need it, so
  # an aggregate identity change could otherwise pass with the replacement worker
  # dead on its own store attestation. Assert the producer explicitly.
  worker_after="$(compose ps -q worker | head -1)"
  if [[ -z "${worker_before}" || -z "${worker_after}" || "${worker_before}" == "${worker_after}" ]]; then
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: the worker was not replaced" "${job}" "${state}"
    return 1
  fi
  # The worker publishes its attestation as it starts, concurrently with the
  # servers this scenario already waited on; poll rather than sample once.
  worker_attestation=""
  for _ in $(seq 1 60); do
    [[ "$(docker inspect -f '{{.State.Running}}' "${worker_after}" 2>/dev/null)" == true ]] || break
    worker_attestation="$(docker logs "${worker_after}" 2>&1 | grep -o 'GP output store attestation: .*' | tr -d '"' | tail -1)"
    [[ -z "${worker_attestation}" ]] || break
    sleep 1
  done
  if [[ "$(docker inspect -f '{{.State.Running}}' "${worker_after}" 2>/dev/null)" != true ]]; then
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: the replacement worker did not stay up against the attested store" "${job}" "${state}"
    return 1
  fi
  if [[ "${worker_attestation}" != *"configurationDigest=${declared}"* ]]; then
    rm -f "${content_before}"
    write_receipt "${scenario}" fail "FINDING: the replacement worker did not resolve the declared store identity" "${job}" "${state}"
    return 1
  fi

  # Read back through a replacement host that never produced these bytes.
  content_after="$(mktemp)"
  content_type_after="$(auth_curl -o "${content_after}" -w '%{content_type}' "${peer_url}/api/geoprocessing/jobs/${job}/artifacts/0/content")" || {
    rm -f "${content_before}" "${content_after}"
    write_receipt "${scenario}" fail "FINDING: staged artifact was lost across server and worker replacement" "${job}" "${state}"
    return 1
  }
  sha_after="$(sha256sum "${content_after}" | cut -d' ' -f1)"
  descriptor_after="$(auth_curl "${peer_url}/ogc/processes/jobs/${job}/results")" || {
    rm -f "${content_before}" "${content_after}"
    write_receipt "${scenario}" fail "FINDING: staged output descriptor was lost across replacement" "${job}" "${state}"
    return 1
  }
  if [[ "${content_type_after}" != "${content_type_before}" ]] || ! cmp -s "${content_before}" "${content_after}"; then
    rm -f "${content_before}" "${content_after}"
    write_receipt "${scenario}" fail "FINDING: staged output bytes changed across server and worker replacement" "${job}" "${state}"
    return 1
  fi
  rm -f "${content_before}" "${content_after}"
  [[ "${sha_before}" == "${sha_after}" ]] || {
    write_receipt "${scenario}" fail "FINDING: staged output checksum changed across replacement" "${job}" "${state}"; return 1; }
  # Staged artifact links are built from the requesting host's own base URL, so
  # the same durable descriptor renders a different origin on the peer. Normalize
  # the origin away and compare everything else — ids, kinds, titles, content
  # types and the artifact route path — exactly.
  [[ "$(normalized_descriptor "${descriptor_before}" "${base_url}")" \
     == "$(normalized_descriptor "${descriptor_after}" "${peer_url}")" ]] || {
    write_receipt "${scenario}" fail "FINDING: staged output descriptor changed across replacement" "${job}" "${state}"; return 1; }

  set_scenario_evidence "$(jq -n --arg digest "${declared}" --arg attestation "${attestation}" --arg worker_attestation "${worker_attestation}" --arg sha_before "${sha_before}" --arg sha_after "${sha_after}" --arg before_ids "${before_ids}" --arg after_ids "${after_ids}" --argjson objects "${objects}" --argjson descriptor "$(normalized_descriptor "${descriptor_after}" "${peer_url}")" '{store:{configuration_digest:$digest,attestation:$attestation,worker_attestation:$worker_attestation},unattested_root:{accepted:false,self_provisioned:false},staged_objects:$objects,replacement:{before_container_ids:$before_ids,after_container_ids:$after_ids},artifact:{sha256_before:$sha_before,sha256_after:$sha_after,descriptor_after_host_normalized:$descriptor}}')"
  if [[ "${scenario}" == output-store-dr ]]; then
    jq --slurpfile recovery "${receipt_root}/.recovery.json" '.recovery=$recovery[0]' \
      "${scenario_evidence_file}" > "${scenario_evidence_file}.tmp" || return 1
    mv "${scenario_evidence_file}.tmp" "${scenario_evidence_file}"
  fi
  write_receipt "${scenario}" pass "" "${job}" "${state}" "${sha_after}"
}

run_sync() {
  local scenario=sync response
  if response="$(auth_curl -H 'Content-Type: application/json' -d "${payload}" "${base_url}/ogc/processes/processes/geometry.buffer/execution")" && jq -e 'type == "object" and length > 0 and (.status? == null)' <<<"${response}" >/dev/null; then
    local output_sha output_bytes
    output_sha="$(sha256sum <<<"${response}" | cut -d' ' -f1)"; output_bytes="$(wc -c <<<"${response}")"
    jq -n --arg sha "${output_sha}" --argjson bytes "${output_bytes}" '{sha256:$sha,bytes:$bytes}' > "${scenario_state_file}"
    write_receipt "${scenario}" pass "" "" successful "${output_sha}"
  else
    write_receipt "${scenario}" fail "synchronous execution failed"; return 1
  fi
}

run_async_baseline() {
  local scenario=async job terminal state progress digest
  job="$(submit_async)" || { write_receipt "${scenario}" fail "async submission failed"; return 1; }
  terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "FINDING: lost job or terminal timeout" "${job}"; return 1; }
  state="$(jq -r '.status' <<<"${terminal}")"
  [[ "${state}" == successful ]] || { write_receipt "${scenario}" fail "unexpected terminal state" "${job}" "${state}"; return 1; }
  progress="$(jq -r '.progress // empty' <<<"${terminal}")"
  [[ "${progress}" == 100 ]] || { write_receipt "${scenario}" fail "FINDING: terminal success did not retain 100 percent progress" "${job}" "${state}"; return 1; }
  digest="$(result_digest "${job}")" || { write_receipt "${scenario}" fail "FINDING: successful job has orphaned output" "${job}" "${state}"; return 1; }
  write_receipt "${scenario}" pass "" "${job}" "${state}" "${digest}"
}

run_duplicate_delivery() {
  local scenario=duplicate-delivery job terminal state digest record attempts deadline
  # Two consumers are required: re-deliver after the first has claimed and begun executing.
  compose up -d --scale worker=2 worker >/dev/null
  job="$(submit_async gdal.ogr2ogr "${native_payload}")" || { write_receipt "${scenario}" fail "submission failed"; return 1; }
  wait_running "${job}" || { write_receipt "${scenario}" fail "job did not reach running before redelivery" "${job}"; return 1; }
  requeue_claimed_job "${job}" || { write_receipt "${scenario}" fail "running job could not be returned to the queue" "${job}"; return 1; }
  deadline=$((SECONDS + 30)); attempts=0
  while (( SECONDS < deadline )); do
    record="$(job_record "${job}" || printf '{}')"
    attempts="$(jq -r '.attemptCount // 0' <<<"${record}")"
    (( attempts >= 2 )) && break
    sleep 0.1
  done
  (( attempts >= 2 )) || { write_receipt "${scenario}" fail "FINDING: redelivery was not claimed" "${job}"; return 1; }
  terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "FINDING: duplicate delivery lost job" "${job}"; return 1; }
  state="$(jq -r '.status' <<<"${terminal}")"
  digest="$(result_digest "${job}" 2>/dev/null || true)"
  [[ "${state}" == successful && -n "${digest}" ]] || { write_receipt "${scenario}" fail "FINDING: duplicate delivery produced invalid terminal/output" "${job}" "${state}" "${digest}"; return 1; }
  write_receipt "${scenario}" pass "" "${job}" "${state}" "${digest}"
}

run_cancel_barrier() {
  local target="$1"
  scenario_name="cancel-$target"
  cancel_barrier_job "$target"
}

run_mcp_cancel_barrier() {
  cancel_barrier_job native-process-started mcp
}

run_idempotency() {
  local scenario=idempotency key="gp-qualification-$(date +%s%N)" first second
  first="$(auth_curl -H 'Content-Type: application/json' -H 'Prefer: respond-async' -H "Idempotency-Key: ${key}" \
    -d "${payload}" "${base_url}/ogc/processes/processes/geometry.buffer/execution" | jq -er '.jobID // .jobId')" || {
      write_receipt "${scenario}" fail "first idempotent submission failed"; return 1;
    }
  second="$(auth_curl -H 'Content-Type: application/json' -H 'Prefer: respond-async' -H "Idempotency-Key: ${key}" \
    -d "${payload}" "${base_url}/ogc/processes/processes/geometry.buffer/execution" | jq -er '.jobID // .jobId')" || {
      write_receipt "${scenario}" fail "second idempotent submission failed" "${first}"; return 1;
    }
  if [[ "${first}" != "${second}" ]]; then
    write_receipt "${scenario}" fail "FINDING: identical Idempotency-Key created two jobs" "${first}"
    return 1
  fi
  # Submitted with raw curl rather than submit_async, so record the process by hand
  # to keep result_digest's buffer-output check applied to this scenario (#4401).
  record_job_process "${first}" geometry.buffer
  local terminal state digest
  terminal="$(wait_terminal "${first}")" || { write_receipt "${scenario}" fail "FINDING: idempotent job lost" "${first}"; return 1; }
  state="$(jq -r '.status' <<<"${terminal}")"; digest="$(result_digest "${first}" 2>/dev/null || true)"
  [[ "${state}" == successful && -n "${digest}" ]] || { write_receipt "${scenario}" fail "idempotent job terminal/output invalid" "${first}" "${state}" "${digest}"; return 1; }
  write_receipt "${scenario}" pass "" "${first}" "${state}" "${digest}"
}

run_retry() {
  local scenario=retry job terminal state digest
  # Stop the native worker so cancellation deterministically wins before execution.
  compose stop worker >/dev/null
  job="$(submit_async gdal.ogr2ogr "${native_payload}")" || { write_receipt "${scenario}" fail "retry seed submission failed"; compose start worker >/dev/null; return 1; }
  auth_curl -X DELETE "${base_url}/ogc/processes/jobs/${job}" >/dev/null || true
  terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "cancelled retry seed was lost" "${job}"; compose start worker >/dev/null; return 1; }
  state="$(jq -r '.status' <<<"${terminal}")"
  if [[ "${state}" != dismissed ]]; then
    write_receipt "${scenario}" fail "retry seed did not reach dismissed" "${job}" "${state}"; compose start worker >/dev/null; return 1
  fi
  auth_curl -H 'Content-Type: application/json' -X POST -d '{}' "${base_url}/api/v1/admin/jobs/${job}/retry" >/dev/null || {
    write_receipt "${scenario}" fail "manual retry request failed" "${job}" "${state}"; compose start worker >/dev/null; return 1;
  }
  compose start worker >/dev/null
  local deadline=$((SECONDS + ${HONUA_GP_SCENARIO_TIMEOUT_SECONDS:-180}))
  terminal=""
  while (( SECONDS < deadline )); do
    terminal="$(status_json "${job}" 2>/dev/null || true)"
    state="$(jq -r '.status // empty' <<<"${terminal}" 2>/dev/null || true)"
    case "${state}" in successful|failed) break;; esac
    sleep 1
  done
  [[ "${state}" == successful || "${state}" == failed ]] || { write_receipt "${scenario}" fail "FINDING: retried job was lost" "${job}" "${state}"; return 1; }
  state="$(jq -r '.status' <<<"${terminal}")"; digest="$(result_digest "${job}" 2>/dev/null || true)"
  [[ "${state}" == successful && -n "${digest}" ]] || { write_receipt "${scenario}" fail "FINDING: retry terminal/output invalid" "${job}" "${state}" "${digest}"; return 1; }
  write_receipt "${scenario}" pass "" "${job}" "${state}" "${digest}"
}

run_timeout_live() {
  local job="" state="" result=0 cleanup_result=0
  # The case changes exported settings only in its function scope. On every
  # return (including an assertion failure), recreate the topology using the
  # caller's original values before another scenario can run.
  run_timeout_case "$@" || result=$?
  (( result == 0 )) || keep_held_worker_logs
  compose up -d --force-recreate server server-peer worker >/dev/null || cleanup_result=$?
  if (( cleanup_result == 0 )); then
    wait_ready && wait_peer_ready || cleanup_result=$?
  fi
  if (( cleanup_result != 0 )); then
    scenario_cleanup_failure="timeout qualification topology restoration failed"
    runtime_taint="${scenario_cleanup_failure}"
    scenario_finding="${scenario_finding:+${scenario_finding}; }${scenario_cleanup_failure}"
    return 1
  fi
  (( result == 0 )) || return "$result"
  write_receipt "$scenario_name" pass "" "$job" "$state"
}

run_timeout_case() {
  local mode="$1" record terminal retry_code result_code failed_terminal_count
  local request_at signal_file object_count_before object_count_after process_ready child_pid worker_container current_worker_container worker_running child_probe child_alive signal_deadline child_exit_deadline
  local behavior="native production executor"
  local -x HONUA_GP_QUALIFICATION_BARRIER_ROOT=/run/honua/qualification
  local -x HONUA_GP_TIMEOUT_SECONDS=2
  local -x HONUA_GP_QUALIFICATION_EXECUTOR_MODE=""
  local -x HONUA_GP_QUALIFICATION_PAUSE_AT=native-process-started
  if [[ "$mode" == ignore-cancellation ]]; then
    export HONUA_GP_QUALIFICATION_EXECUTOR_MODE=ignore-cancellation
    behavior="native production executor ignores operator cancellation; timeout remains authoritative"
  fi
  compose up -d --force-recreate server server-peer worker >/dev/null || {
    scenario_fail "timeout qualification topology could not be recreated"
    return 1
  }
  wait_ready && wait_peer_ready || return 1
  request_at="$(now)"
  job="$(submit_async gdal.ogr2ogr "$native_payload")" || return 1
  object_count_before="$(object_file_count "$job")"
  record="$(job_record "$job" || true)"
  jq -e '.timeoutPolicy.maxDuration != null' <<<"$record" >/dev/null || {
    scenario_fail "supported workload timeout was not persisted on the submitted job"
    return 1
  }
  wait_barrier "$job" native-process-started || return 1
  process_ready="$(barrier_record "$job" native-process-started)"
  child_pid="$(jq -r '.childProcessId // empty' <<<"$process_ready")"
  worker_container="$(compose ps -q worker)"
  [[ -n "$child_pid" && -n "$worker_container" ]] || {
    scenario_fail "native-process-started barrier did not report a child PID"
    return 1
  }
  docker exec "$worker_container" kill -0 "$child_pid" >/dev/null 2>&1 || {
    scenario_fail "native child was not alive at the execution barrier"
    return 1
  }
  signal_file="$(barrier_directory "$job")/native-process-started.signal-observed.json"
  signal_deadline=$((SECONDS + 60))

  # Retry is not accepted while execution is live. In ignore mode the durable
  # operator cancellation is also sent while the real native child is alive;
  # timeout must still win and terminate the child.
  retry_code="$(curl --silent --show-error -H "X-API-Key: $api_key" -H 'Content-Type: application/json' \
    -o /dev/null -w '%{http_code}' -X POST -d '{}' "$base_url/api/v1/admin/jobs/$job/retry")"
  if [[ "$mode" == ignore-cancellation ]]; then
    delete_capture "$peer_url" "$job" first >/dev/null || return 1
    delete_capture "$peer_url" "$job" second >/dev/null || return 1
  fi
  while [[ ! -s "$signal_file" ]]; do
    (( SECONDS < signal_deadline )) || return 1
    sleep 0.05
  done
  [[ "$child_pid" =~ ^[1-9][0-9]*$ && -n "$worker_container" ]] || {
    scenario_fail "native child identity is invalid after timeout"
    return 1
  }
  child_alive=true
  child_exit_deadline=$((SECONDS + 30))
  while true; do
    current_worker_container="$(compose ps -q worker)" || {
      scenario_fail "original worker container identity could not be verified after timeout"
      return 1
    }
    [[ "$current_worker_container" == "$worker_container" ]] || {
      scenario_fail "original worker container changed before native child exit was observed after timeout"
      return 1
    }
    worker_running="$(docker inspect --type container --format '{{.State.Running}}' "$worker_container")" && [[ "$worker_running" == true ]] || {
      scenario_fail "original worker is not observable and running after timeout"
      return 1
    }
    child_probe="$(docker exec "$worker_container" sh -c '
      test -d /proc && test -r /proc/self/stat || exit 71
      if test -d "/proc/$1"; then printf alive; else printf absent; fi
    ' sh "$child_pid")" || {
      scenario_fail "native child cessation probe failed after timeout"
      return 1
    }
    if [[ "$child_probe" == absent ]]; then
      child_alive=false
      break
    fi
    if [[ "$child_probe" != alive ]]; then
      scenario_fail "native child process remained alive or its absence was not proved after timeout"
      return 1
    fi
    if (( SECONDS >= child_exit_deadline )); then
      scenario_fail "native child process remained alive after timeout"
      return 1
    fi
    sleep 0.05
  done
  compose kill -s TERM worker >/dev/null || true
  compose up -d worker >/dev/null || return 1

  terminal="$(wait_terminal "$job")" || return 1
  state="$(jq -r '.status' <<<"$terminal")"
  [[ "$state" == failed ]] || {
    scenario_fail "supported timeout did not produce Failed"
    return 1
  }
  jq -e 'all(.[]; .state != "successful")' <(jq -s '.' "$scenario_transition_file") >/dev/null || {
    scenario_fail "timed-out job was observed as Success"
    return 1
  }
  failed_terminal_count="$(jq -s '[.[] | select(.state == "failed")] | length' "$scenario_transition_file")"
  [[ "$failed_terminal_count" == 1 ]] || {
    scenario_fail "supported timeout produced more than one Failed terminal observation"
    return 1
  }
  [[ ! "$retry_code" =~ ^2[0-9][0-9]$ ]] || {
    scenario_fail "retry was accepted while the timed executor was live"
    return 1
  }
  result_code="$(result_status_code "$job" "$base_url")"
  [[ "$result_code" == 500 ]] || {
    scenario_fail "timed-out job exposed a readable result"
    return 1
  }
  sleep 2
  object_count_after="$(object_file_count "$job")"
  [[ "$object_count_after" == 0 ]] || {
    scenario_fail "timed-out job retained staged objects after retention cleanup"
    return 1
  }
  record="$(job_record "$job")" || { scenario_fail "job record was not readable from the job store"; return 1; }
  pending="$(job_queue_position "$job" pending || true)"
  claimed_score="$(job_queue_position "$job" claimed || true)"
  set_scenario_evidence "$(jq -n \
    --arg request_at "$request_at" --arg behavior "$behavior" \
    --arg retry_code "$retry_code" --arg result_code "$result_code" \
    --argjson record "$record" --argjson signal "$(barrier_record "$job" native-process-started signal-observed)" \
    --argjson process "$(barrier_record "$job" native-process-started)" \
    --argjson transitions "$(jq -s '.' "$scenario_transition_file")" \
    --arg pending "$pending" --arg claimed "$claimed_score" \
    --argjson before "$object_count_before" --argjson after "$object_count_after" \
    --argjson child_alive "$child_alive" --argjson observed_child_pid "$child_pid" \
    --arg observed_worker "$worker_container" --argjson failed_terminal_count "$failed_terminal_count" \
    '{request_at:$request_at,claim_at:$record.claimedAt,worker_id:$record.claimedBy,process:$process,artifact_references:($record.artifactReferences // []),timeout_source:"supported workload policy batch.timeout_seconds",cancellation_source:(if $behavior|startswith("native production executor ignores") then "OGC DELETE via peer" else null end),signal_observed_at:($signal.observedAt // null),child_process:{pid:$observed_child_pid,worker_container:$observed_worker,exit_observed:($child_alive|not)},terminal_history:$transitions,terminal_failure_count:$failed_terminal_count,attempt_count:($record.attemptCount // null),queue_membership:{pending_score:(if $pending=="" then null else $pending end),claimed_score:(if $claimed=="" then null else $claimed end)},retry_race_http:$retry_code,result_visibility:{after_terminal:$result_code},object_inventory:{before:$before,after_retention_cleanup:$after}}')"
}

run_timeout_cooperative() {
  run_timeout_live cooperative
}

run_timeout_ignoring() {
  run_timeout_live ignore-cancellation
}

run_disruption() {
  local component="$1" boundary="$2" scenario="restart-${component}-${boundary}" job terminal state before after process=geometry.buffer body="${payload}"
  if [[ "${component}" == worker || "${boundary}" == running ]]; then process=gdal.ogr2ogr; body="${native_payload}"; fi
  job="$(submit_async "${process}" "${body}")" || { write_receipt "${scenario}" fail "submission failed"; return 1; }
  if [[ "${boundary}" == running ]] && ! wait_running "${job}"; then
    write_receipt "${scenario}" fail "FINDING: job reached terminal state before running boundary could be disrupted" "${job}"
    return 1
  fi
  if [[ "${boundary}" == terminal || "${boundary}" == results-read ]]; then
    terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "FINDING: pre-restart terminal timeout" "${job}"; return 1; }
    [[ "${boundary}" == results-read ]] && before="$(result_digest "${job}" 2>/dev/null || true)"
  fi
  record_disruption "${component}" "${boundary}" before-kill
  compose kill -s KILL "${component}" >/dev/null
  record_disruption "${component}" "${boundary}" after-kill
  compose start "${component}" >/dev/null
  record_disruption "${component}" "${boundary}" after-restart
  [[ "${component}" != server ]] || wait_ready
  terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "FINDING: job lost across kill/restart" "${job}"; return 1; }
  state="$(jq -r '.status' <<<"${terminal}")"
  after="$(result_digest "${job}" 2>/dev/null || true)"
  if [[ "${state}" != successful || -z "${after}" || ( "${boundary}" == results-read && "${before}" != "${after}" ) ]]; then
    write_receipt "${scenario}" fail "FINDING: duplicate terminal state or orphaned/changed output" "${job}" "${state}" "${after}"; return 1
  fi
  write_receipt "${scenario}" pass "" "${job}" "${state}" "${after}"
}

run_poison_job() {
  local scenario=poison-job poison="poison-$(date +%s%N)" result=0
  run_poison_job_checks || result=$?
  # The poison row must not outlive its scenario: later lanes measure the reconciler.
  delete_job_row "${poison}" || runtime_taint="poison row ${poison} could not be removed"
  return "${result}"
}

run_poison_job_checks() {
  local job terminal digest status deadline
  compose stop worker >/dev/null
  # A native job waits in the queue while the worker is stopped; a managed one may not.
  job="$(submit_async gdal.ogr2ogr "${native_payload}")" || { compose start worker >/dev/null; write_receipt "${scenario}" fail "valid submission failed"; return 1; }
  insert_poison_job "${poison}" "${job}" || { compose start worker >/dev/null; write_receipt "${scenario}" fail "poison row could not be queued ahead of the valid job" "${job}"; return 1; }
  compose start worker >/dev/null
  terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "FINDING: poison blocked queue progress" "${job}"; return 1; }
  digest="$(result_digest "${job}" 2>/dev/null || true)"
  [[ "$(jq -r .status <<<"${terminal}")" == successful && -n "${digest}" ]] || { write_receipt "${scenario}" fail "FINDING: poison affected valid job" "${job}"; return 1; }
  # Leaving the queue is not enough: a claimed poison row that never ends holds a claim forever.
  deadline=$((SECONDS + ${HONUA_GP_SCENARIO_TIMEOUT_SECONDS:-180}))
  while status="$(job_row_status "${poison}")" || { write_receipt "${scenario}" fail "poison row status could not be read" "${job}"; return 1; }
        [[ "${status}" =~ ^(Queued|Provisioning|Running)$ ]] && (( SECONDS < deadline )); do sleep 2; done
  [[ ! "${status}" =~ ^(Queued|Provisioning|Running)$ ]] || { write_receipt "${scenario}" fail "FINDING: poison row stranded in ${status}" "${job}"; return 1; }
  write_receipt "${scenario}" pass "poison_status=${status:-removed}" "${job}" successful "${digest}"
}

run_stale_lease() {
  source "${repo_root}/scripts/qualification/gp-heartbeat-recovery.sh"
  run_heartbeat_recovery
}

run_output_write_failure() {
  # Release native execution into an actual unavailable staged store.
  source "${repo_root}/scripts/qualification/gp-store-crash.sh"
  run_store_crash_boundary native-process-started store
}

run_backlog() {
  local scenario=queue-backlog count="${HONUA_GP_BACKLOG_JOBS:-20}" depth job terminal digest; local -a jobs=()
  compose stop worker >/dev/null
  for ((i=0;i<count;i++)); do jobs+=("$(submit_async gdal.ogr2ogr "${native_payload}")") || { compose start worker >/dev/null; return 1; }; done
  depth="$(pending_queue_depth)"; compose start worker >/dev/null
  (( depth >= count )) || { write_receipt "${scenario}" fail "FINDING: expected backlog ${count}, saw ${depth}"; return 1; }
  for job in "${jobs[@]}"; do terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "FINDING: backlog did not drain" "${job}"; return 1; }; digest="$(result_digest "${job}" 2>/dev/null || true)"; [[ "$(jq -r .status <<<"${terminal}")" == successful && -n "${digest}" ]] || { write_receipt "${scenario}" fail "FINDING: backlog output missing" "${job}"; return 1; }; done
  write_receipt "${scenario}" pass "peak_depth=${depth};submitted=${count}" "${job}" successful "${digest}"
}

run_ttl_cleanup() {
  local scenario=ttl-cleanup job
  job="$(submit_async)"; wait_terminal "${job}" >/dev/null || return 1; result_digest "${job}" >/dev/null || return 1
  expire_terminal_job "${job}" || { write_receipt "${scenario}" fail "terminal job could not be expired" "${job}"; return 1; }
  local deadline=$((SECONDS + 60))
  while job_row_exists "${job}" && (( SECONDS < deadline )); do sleep 1; done
  ! job_row_exists "${job}" || { write_receipt "${scenario}" fail "FINDING: expired record remains" "${job}"; return 1; }
  write_receipt "${scenario}" pass "" "${job}" expired
}

run_retry_exhaustion() {
  local scenario=retry-exhaustion job terminal state
  compose stop worker >/dev/null; job="$(submit_async gdal.ogr2ogr "${native_payload}")" || { compose start worker >/dev/null; return 1; }
  strand_exhausted_claim "${job}" || { compose start worker >/dev/null; write_receipt "${scenario}" fail "queued job could not be stranded" "${job}"; return 1; }
  compose start worker >/dev/null
  terminal="$(wait_terminal "${job}")" || { write_receipt "${scenario}" fail "FINDING: exhausted retry never terminated" "${job}"; return 1; }
  state="$(jq -r .status <<<"${terminal}")"; [[ "${state}" == failed ]] || { write_receipt "${scenario}" fail "FINDING: exhausted retry executed again" "${job}" "${state}"; return 1; }
  write_receipt "${scenario}" pass "" "${job}" "${state}"
}

run_output_size_cap() {
  local scenario=output-size-cap job terminal state
  export HONUA_GP_MAX_ARTIFACT_BYTES=1024
  compose up -d --force-recreate server server-peer >/dev/null; wait_ready && wait_peer_ready || { unset HONUA_GP_MAX_ARTIFACT_BYTES; return 1; }
  job="$(submit_async)" || { unset HONUA_GP_MAX_ARTIFACT_BYTES; compose up -d --force-recreate server server-peer >/dev/null; wait_ready && wait_peer_ready || true; return 1; }
  terminal="$(wait_terminal "${job}")" || true; state="$(jq -r '.status // empty' <<<"${terminal:-{}}" 2>/dev/null || true)"
  unset HONUA_GP_MAX_ARTIFACT_BYTES; compose up -d --force-recreate server server-peer >/dev/null; wait_ready && wait_peer_ready || return 1
  [[ "${state}" == failed ]] || { write_receipt "${scenario}" fail "FINDING: oversized artifact was not rejected" "${job}" "${state}"; return 1; }
  result_digest "${job}" >/dev/null 2>&1 && { write_receipt "${scenario}" fail "FINDING: rejected oversized artifact exposed output" "${job}" "${state}"; return 1; }
  write_receipt "${scenario}" pass "MaxArtifactBytes=1024" "${job}" "${state}"
}

run_tenant_limits() {
  local scenario=tenant-quotas-backpressure-nondisclosure a="${HONUA_GP_TENANT_A_TOKEN:-}" b="${HONUA_GP_TENANT_B_TOKEN:-}"
  local tmp="" headers="" job="" retry="" result=0 cleanup_result=0
  [[ -n "${a}" && -n "${b}" ]] || { write_receipt "${scenario}" fail "two tenant bearer tokens are required"; return 1; }
  tmp="$(mktemp)" || return 1
  headers="$(mktemp)" || { rm -f "${tmp}"; return 1; }
  export HONUA_GP_MAX_CONCURRENT_PARTITION=1 HONUA_GP_MAX_CONCURRENT_GLOBAL=2
  run_tenant_limits_checks || result=$?
  rm -f "${tmp}" "${headers}"
  unset HONUA_GP_MAX_CONCURRENT_PARTITION HONUA_GP_MAX_CONCURRENT_GLOBAL
  compose up -d --force-recreate server >/dev/null || cleanup_result=$?
  if (( cleanup_result == 0 )); then
    wait_ready || cleanup_result=$?
  fi
  compose start worker >/dev/null || cleanup_result=$?
  if (( cleanup_result != 0 )); then
    scenario_cleanup_failure="tenant limits qualification topology restoration failed"
    runtime_taint="${scenario_cleanup_failure}"
    scenario_finding="${scenario_finding:+${scenario_finding}; }${scenario_cleanup_failure}"
    return 1
  fi
  (( result == 0 )) || return "${result}"
  write_receipt "${scenario}" pass "quota_status=503;retry_after=${retry};cross_tenant_status=404" "${job}" queued
}

run_tenant_limits_checks() {
  local code body
  compose up -d --force-recreate server >/dev/null || return 1
  wait_ready || return 1
  provision_tenant_role || { write_receipt "${scenario}" fail "non-admin tenant execute role could not be provisioned"; return 1; }
  compose stop worker >/dev/null || return 1
  code="$(tenant_curl "${a}" -o "${tmp}" -w '%{http_code}' -H 'Content-Type: application/json' -H 'Prefer: respond-async' -d "${native_payload}" "${base_url}/ogc/processes/processes/gdal.ogr2ogr/execution")"
  job="$(jq -r '.jobID // .jobId // empty' "${tmp}")"
  [[ "${code}" == 201 && -n "${job}" ]] || { write_receipt "${scenario}" fail "tenant A seed failed: HTTP ${code}"; return 1; }
  code="$(tenant_curl "${a}" -D "${headers}" -o "${tmp}" -w '%{http_code}' -H 'Content-Type: application/json' -H 'Prefer: respond-async' -d "${native_payload}" "${base_url}/ogc/processes/processes/gdal.ogr2ogr/execution")"
  retry="$(awk 'tolower($1)=="retry-after:" {gsub("\r","");print $2}' "${headers}")"
  [[ "${code}" == 503 && -n "${retry}" ]] || { write_receipt "${scenario}" fail "FINDING: quota/concurrency lacked 503 Retry-After" "${job}"; return 1; }
  code="$(tenant_curl "${b}" -o "${tmp}" -w '%{http_code}' "${base_url}/ogc/processes/jobs/${job}")"
  body="$(<"${tmp}")"
  [[ "${code}" == 404 && "${body}" != *"${job}"* ]] || { write_receipt "${scenario}" fail "FINDING: cross-tenant existence disclosed" "${job}"; return 1; }
}

run_soak() {
  local scenario=sustained-soak duration="${HONUA_GP_SOAK_SECONDS:-900}" concurrency="${HONUA_GP_SOAK_CONCURRENCY:-8}" submitted=0 verified=0 failed=0 job terminal before after
  local end=$((SECONDS+duration))
  local -a jobs
  while ((SECONDS<end)); do jobs=(); for ((i=0;i<concurrency;i++)); do job="$(submit_async)" && jobs+=("${job}") && submitted=$((submitted+1)) || failed=$((failed+1)); done; for job in "${jobs[@]}"; do terminal="$(wait_terminal "${job}")" || { failed=$((failed+1)); continue; }; before="$(result_digest "${job}" 2>/dev/null || true)"; compose restart server >/dev/null; wait_ready || true; after="$(result_digest "${job}" 2>/dev/null || true)"; [[ "$(jq -r .status <<<"${terminal}")" == successful && -n "${before}" && "${before}" == "${after}" ]] && verified=$((verified+1)) || failed=$((failed+1)); done; done
  [[ ${submitted} -gt 0 && ${failed} -eq 0 && ${verified} -eq ${submitted} ]] || { write_receipt "${scenario}" fail "FINDING: duration=${duration};concurrency=${concurrency};submitted=${submitted};verified=${verified};failed=${failed}"; return 1; }
  write_receipt "${scenario}" pass "duration=${duration};concurrency=${concurrency};submitted=${submitted};durable_outputs_verified=${verified}"
}

start_test_keys() {
  kms_state_dir="$(mktemp -d)" || return 1
  export HONUA_GP_KMS_NETWORK="${project_name}-kms"
  export HONUA_GP_KMS_ENV_FILE="$kms_state_dir/server.env" HONUA_GP_WORKER_KMS_ENV_FILE="$kms_state_dir/worker.env"
  kms_network_id="$(docker network create "$HONUA_GP_KMS_NETWORK")" || return 1
  HONUA_TEST_KMS_ID_FILE="$kms_state_dir/container-id" "$repo_root/scripts/ci/start-test-kms.sh" \
    "${project_name}-kms-service" "$HONUA_GP_KMS_NETWORK" > "$HONUA_GP_KMS_ENV_FILE" || return 1
  awk '!/^Operations__SecretChannel__AwsKmsConnectionKeyArn=/' "$HONUA_GP_KMS_ENV_FILE" > "$HONUA_GP_WORKER_KMS_ENV_FILE"
}

run_topology() {
  local name value backlog_jobs backlog_cap soak_seconds soak_concurrency
  for name in docker curl jq python3; do
    command -v "${name}" >/dev/null || { preflight_failure="missing required command: ${name}"; return 1; }
  done
  require_digest HONUA_SERVER_IMAGE || { preflight_failure="HONUA_SERVER_IMAGE is not an exact digest"; return 1; }
  require_digest HONUA_WORKER_IMAGE || { preflight_failure="HONUA_WORKER_IMAGE is not an exact digest"; return 1; }
  [[ "${candidate_source_sha}" =~ ^[0-9a-f]{40}$ ]] || { preflight_failure="HONUA_GP_SOURCE_SHA is not a full source SHA"; return 1; }
  if [[ "${lane}" == resilience ]]; then
    qualification_tenant_tokens || return 1
    backlog_jobs="${HONUA_GP_BACKLOG_JOBS:-20}"; backlog_cap="${HONUA_GP_BACKLOG_COST_CAP:-20}"
    soak_seconds="${HONUA_GP_SOAK_SECONDS:-900}"; soak_concurrency="${HONUA_GP_SOAK_CONCURRENCY:-8}"
    [[ "${backlog_jobs}" =~ ^[0-9]+$ && "${backlog_cap}" =~ ^[0-9]+$ ]] || {
      preflight_failure="backlog and cost cap must be integers"; return 1;
    }
    (( backlog_jobs > 0 && backlog_jobs <= backlog_cap )) || {
      preflight_failure="backlog ${backlog_jobs} exceeds cost cap ${backlog_cap}"; return 1;
    }
    [[ "${soak_seconds}" =~ ^[1-9][0-9]*$ && "${soak_concurrency}" =~ ^[1-9][0-9]*$ ]] || {
      preflight_failure="soak duration and concurrency must be positive integers"; return 1;
    }
  fi
  start_test_keys || { preflight_failure="managed test keys could not be provisioned"; return 1; }
  jq -n --arg server "${HONUA_SERVER_IMAGE:-}" --arg worker "${HONUA_WORKER_IMAGE:-}" \
    --arg source_sha "${candidate_source_sha}" \
    '{requested:{server_image:$server,worker_image:$worker,source_sha:$source_sha},observed:null}' \
    > "${observed_candidate_file}"
  if [[ "${HONUA_GP_SKIP_PULL:-false}" != true ]]; then
    compose pull || { preflight_failure="candidate image pull failed"; return 1; }
  fi
  # Referenced output staging is fail-closed: without an attested volume the
  # candidate cannot reach readiness at all, so provision before the first start.
  topology_started=true
  provision_output_store || return 1
  compose up -d || { preflight_failure="candidate topology failed to start"; return 1; }
  wait_ready && wait_peer_ready || { preflight_failure="topology did not become ready"; return 1; }
  wait_native_worker || { preflight_failure="native worker did not announce itself"; return 1; }
  read_running_identity || { preflight_failure="candidate identity could not be read from running containers"; return 1; }
  candidate_matches_request || { preflight_failure="running candidate identity does not match requested source/images"; return 1; }
}

read_running_identity() {
  local component container image_id config_image revision refs
  local json
  json="$(<"${observed_candidate_file}")"
  for component in server server-peer worker; do
    container="$(compose ps -q "${component}")" || return 1
    [[ -n "${container}" ]] || return 1
    image_id="$(docker inspect --format '{{.Image}}' "${container}")" || return 1
    config_image="$(docker inspect --format '{{.Config.Image}}' "${container}")" || return 1
    revision="$(docker inspect --format '{{index .Config.Labels "org.opencontainers.image.revision"}}' "${container}")" || return 1
    refs="$(docker image inspect --format '{{json .RepoDigests}}' "${image_id}")" || return 1
    json="$(jq -c --arg component "${component}" --arg container "${container}" --arg image_id "${image_id}" \
      --arg config_image "${config_image}" --arg revision "${revision}" --argjson refs "${refs}" \
      '.observed=(.observed // {}) | .observed[$component]={container_id:$container,image_id:$image_id,image_ref:$config_image,repo_digests:$refs,revision:$revision}' \
      <<<"${json}")" || return 1
  done
  printf '%s\n' "${json}" | jq '.observed as $observed | .observed=$observed' > "${observed_candidate_file}.tmp"
  mv "${observed_candidate_file}.tmp" "${observed_candidate_file}"
}

candidate_matches_request() {
  local server worker
  server="$(jq -r '.observed.server.image_ref // empty' "${observed_candidate_file}")"
  worker="$(jq -r '.observed.worker.image_ref // empty' "${observed_candidate_file}")"
  [[ "${server}" == "${HONUA_SERVER_IMAGE}" && "${worker}" == "${HONUA_WORKER_IMAGE}" ]] || return 1
  [[ "$(jq -r '.observed.server.revision // empty' "${observed_candidate_file}")" == "${candidate_source_sha}" ]] || return 1
  [[ "$(jq -r '.observed.worker.revision // empty' "${observed_candidate_file}")" == "${candidate_source_sha}" ]] || return 1
}

run_scenario() {
  local name="$1" function="$2" result=0 outcome finding
  shift 2
  scenario_state_reset "${name}"
  if [[ -n "${runtime_taint}" && "${name}" != cleanup ]]; then
    write_receipt "${name}" fail "not executed: ${runtime_taint}"
    return 1
  fi
  "${function}" "$@" || result=$?
  outcome=pass; finding=""
  if (( result != 0 )); then
    outcome=fail
    finding="${scenario_finding:-${preflight_failure:-scenario execution failed}}"
    if [[ "${lane}" != self-test && -f "${observed_candidate_file}" ]]; then
      compose logs --no-color --tail 1000 > "${receipt_root}/${name}.log" 2>&1 || true
    fi
  fi
  if [[ ! -e "${receipt_root}/${name}.json" ]]; then
    write_receipt "${name}" "${outcome}" "${finding}"
  fi
  (( result == 0 ))
}

self_test_assertion_failure() { scenario_fail "intentional assertion failure"; }
self_test_follow_up() {
  [[ -z "${scenario_finding}" ]] || return 1
  # A real replacement proof carries a decoded results document larger than
  # Linux's single-argument limit. Exercise receipt and summary serialization
  # with that boundary, without depending on Docker or an executed job.
  jq -n '{payload: ("x" * 262144)}' > "${scenario_evidence_file}"
}
self_test_cleanup() { return 0; }

write_summary() {
  local declared_json missing_json duplicates_json scenario missing_count duplicate_count receipt_count
  local receipts_file="${receipt_root}/.summary-receipts.ndjson"
  declared_json="$(printf '%s\n' "${declared_scenarios[@]}" | jq -Rsc 'split("\n")|map(select(length>0))')"
  missing_json='[]'; duplicates_json='[]'
  : > "${receipts_file}"
  for scenario in "${declared_scenarios[@]}"; do
    if [[ ! -f "${receipt_root}/${scenario}.json" ]] || ! jq -se 'length == 1 and (.[0] | type == "object" and (.outcome == "pass" or .outcome == "fail"))' "${receipt_root}/${scenario}.json" >/dev/null 2>&1; then
      missing_json="$(jq --arg scenario "${scenario}" '. + [$scenario]' <<<"${missing_json}")"
    else
      jq -c . "${receipt_root}/${scenario}.json" >> "${receipts_file}" || return 1
    fi
    if (( ${receipt_written["${scenario}"]:-0} > 1 )); then
      duplicates_json="$(jq --arg scenario "${scenario}" --argjson count "${receipt_written["${scenario}"]}" '. + [{scenario:$scenario,attempts:$count}]' <<<"${duplicates_json}")"
    fi
  done
  missing_count="$(jq 'length' <<<"${missing_json}")"; duplicate_count="$(jq 'length' <<<"${duplicates_json}")"; receipt_count="$(jq -s 'length' "${receipts_file}")"
  jq -n --arg schema "honua.gp-qualification-summary.v2" --arg lane "${lane}" \
    --arg generated_at "$(now)" --arg run_url "${run_url}" --argjson declared "${declared_json}" \
    --slurpfile receipts "${receipts_file}" --argjson missing "${missing_json}" --argjson duplicates "${duplicates_json}" \
    --argjson declared_count "${#declared_scenarios[@]}" --argjson receipt_count "${receipt_count}" \
    --argjson missing_count "${missing_count}" --argjson duplicate_count "${duplicate_count}" \
    '{schema:$schema,lane:$lane,generated_at:$generated_at,github_run_url:$run_url,declared_scenarios:$declared,declared_scenario_count:$declared_count,receipt_count:$receipt_count,missing_scenarios:$missing,duplicate_receipts:$duplicates,passed:($receipts|map(select(.outcome=="pass"))|length),failed:($receipts|map(select(.outcome=="fail"))|length),scenarios:$receipts}' \
    > "${receipt_root}/summary.json"
  (( missing_count == 0 && duplicate_count == 0 && receipt_count == ${#declared_scenarios[@]} ))
}

fill_missing_receipts() {
  local scenario
  for scenario in "${declared_scenarios[@]}"; do
    if [[ ! -f "${receipt_root}/${scenario}.json" ]]; then
      scenario_state_reset "${scenario}"
      write_receipt "${scenario}" fail "preflight failure: ${preflight_failure:-scenario was not executed}"
    fi
  done
}

cleanup_runtime() {
  local failed=0
  if [[ $topology_started == true ]]; then
    compose --profile crash-boundaries down --volumes --remove-orphans >/dev/null || failed=1
  fi
  if [[ -n $kms_state_dir && -s "$kms_state_dir/container-id" ]]; then
    docker rm -f "$(<"$kms_state_dir/container-id")" >/dev/null || failed=1
  fi
  if [[ -n $kms_network_id ]]; then docker network rm "$kms_network_id" >/dev/null || failed=1; fi
  if [[ -n $kms_state_dir ]]; then
    rm -f "$kms_state_dir/server.env" "$kms_state_dir/worker.env" "$kms_state_dir/container-id" || failed=1
    rmdir "$kms_state_dir" || failed=1
  fi
  if ((failed)); then scenario_cleanup_failure="qualification runtime cleanup failed"; return 1; fi
}

finish() {
  local status=$?
  (( finished == 1 )) && return
  finished=1
  if [[ "${lane}" != self-test ]]; then
    run_scenario cleanup cleanup_runtime || failures=$((failures + 1))
  else
    run_scenario cleanup self_test_cleanup || failures=$((failures + 1))
  fi
  fill_missing_receipts
  write_summary || failures=$((failures + 1))
  trap - EXIT
  exit "${failures}"
}

trap finish EXIT

if [[ "${lane}" == self-test ]]; then
  run_scenario assertion-failure self_test_assertion_failure || failures=$((failures + 1))
  run_scenario follow-up self_test_follow_up || failures=$((failures + 1))
else
  run_scenario topology run_topology || {
    failures=$((failures + 1))
    fill_missing_receipts
  }
  if [[ -z "${preflight_failure}" ]]; then
    if [[ "${lane}" == heartbeat-recovery ]]; then
      run_scenario stale-lease run_stale_lease || failures=$((failures + 1))
    elif [[ "${lane}" == terminal-result-recovery ]]; then
      source "${repo_root}/scripts/qualification/gp-store-crash.sh"
      run_scenario terminal-result-recovery run_store_crash_boundary terminal-committed-registration-pending worker || failures=$((failures + 1))
    elif [[ "${lane}" == output-store-outage ]]; then
      run_scenario output-write-failure run_output_write_failure || failures=$((failures + 1))
    elif [[ "${lane}" == output-store || "${lane}" == output-store-dr ]]; then
      run_scenario output-store-attestation run_output_store_attestation || failures=$((failures + 1))
      if [[ "${lane}" == output-store-dr ]]; then
        run_scenario output-store-dr run_output_store_attestation output-store-dr || failures=$((failures + 1))
      fi
    elif [[ "${lane}" == crash-boundaries ]]; then
      source "${repo_root}/scripts/qualification/gp-store-crash.sh"
      for boundary in output-bytes-written-unpublished artifact-reference-published-terminal-cas-pending terminal-committed-registration-pending; do
        for disruption in worker store; do
          run_scenario "crash-${boundary}-${disruption}" run_store_crash_boundary "$boundary" "$disruption" || failures=$((failures + 1))
        done
      done
    elif [[ "${lane}" == lifecycle ]]; then
      run_scenario output-store-attestation run_output_store_attestation || failures=$((failures + 1))
      run_scenario sync run_sync || failures=$((failures + 1))
      run_scenario async run_async_baseline || failures=$((failures + 1))
      export HONUA_GP_QUALIFICATION_BARRIER_ROOT=/run/honua/qualification
      compose up -d --force-recreate worker >/dev/null || failures=$((failures + 1))
      run_scenario cancel-claimed run_cancel_barrier claimed || failures=$((failures + 1))
      run_scenario cancel-native-process-started with_native_entry_hold run_cancel_barrier native-process-started || failures=$((failures + 1))
      run_scenario cancel-output-bytes-written-unpublished run_cancel_barrier output-bytes-written-unpublished || failures=$((failures + 1))
      run_scenario cancel-artifact-reference-published-terminal-cas-pending run_cancel_barrier artifact-reference-published-terminal-cas-pending || failures=$((failures + 1))
      run_scenario mcp-cancel-native-process-started with_native_entry_hold run_mcp_cancel_barrier || failures=$((failures + 1))
      unset HONUA_GP_QUALIFICATION_BARRIER_ROOT
      compose up -d --force-recreate worker >/dev/null || failures=$((failures + 1))
      run_scenario idempotency run_idempotency || failures=$((failures + 1))
      run_scenario retry run_retry || failures=$((failures + 1))
      run_scenario timeout-cooperative run_timeout_cooperative || failures=$((failures + 1))
      run_scenario timeout-ignoring run_timeout_ignoring || failures=$((failures + 1))
      for component in worker server postgres; do
        for boundary in accepted running terminal results-read; do
          run_scenario "restart-${component}-${boundary}" run_disruption "${component}" "${boundary}" || failures=$((failures + 1))
        done
      done
      run_scenario duplicate-delivery run_duplicate_delivery || failures=$((failures + 1))
    else
      run_scenario poison-job run_poison_job || failures=$((failures + 1))
      run_scenario stale-lease run_stale_lease || failures=$((failures + 1))
      run_scenario output-write-failure run_output_write_failure || failures=$((failures + 1))
      run_scenario queue-backlog run_backlog || failures=$((failures + 1))
      run_scenario ttl-cleanup run_ttl_cleanup || failures=$((failures + 1))
      run_scenario retry-exhaustion run_retry_exhaustion || failures=$((failures + 1))
      run_scenario output-size-cap run_output_size_cap || failures=$((failures + 1))
      run_scenario tenant-quotas-backpressure-nondisclosure run_tenant_limits || failures=$((failures + 1))
      run_scenario sustained-soak run_soak || failures=$((failures + 1))
    fi
  fi
fi
exit 0
