#!/usr/bin/env bash
# Live regression: current migrations precede seed writes; stale journals fail by name.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)"
cd "$repo_root"
: "${HONUA_CITE_SERVER_IMAGE:?Set the pinned server image to test}"
export HONUA_CITE_SERVER_IMAGE
project="cite-bootstrap-${BASHPID}"
compose_file=""
cleanup() {
  if [[ -n "$compose_file" ]]; then
    docker compose -p "$project" -f "$compose_file" down --volumes --remove-orphans >/dev/null
  fi
}
finish() {
  result=$?
  if (( result != 0 )) && [[ -n "$compose_file" ]]; then
    docker compose -p "$project" -f "$compose_file" logs honua-server seed postgres >&2 || true
  fi
  cleanup
  exit "$result"
}
trap finish EXIT
# Bare assertions ([[ ]], grep -q) fail without output; name the failing line in the job log.
trap 'echo "ERROR: ${suite:-setup}: line ${LINENO} exited $?: ${BASH_COMMAND}" >&2' ERR
# Random host ports keep this test isolated from other local/CI fixtures.
export HONUA_CITE_WFS10_SERVER_PORT=0 HONUA_CITE_WFS10_POSTGRES_PORT=0
export HONUA_CITE_WFS11_SERVER_PORT=0 HONUA_CITE_WFS11_POSTGRES_PORT=0
export HONUA_CITE_WFS20_SERVER_PORT=0 HONUA_CITE_WFS20_POSTGRES_PORT=0
for suite in wfs10 wfs11 wfs20; do
  compose_file="docker/cite/$suite/compose.yml"
  compose=(docker compose -p "$project" -f "$compose_file")
  "${compose[@]}" up -d seed
  seed_id="$("${compose[@]}" ps -aq seed)"
  exit_code="$(docker wait "$seed_id")"
  "${compose[@]}" logs seed
  [[ "$exit_code" == 0 ]]
  "${compose[@]}" exec -T honua-server /app/honua-healthcheck --ready
  endpoint="$("${compose[@]}" port honua-server 8080)"
  expected=17
  [[ "$suite" == wfs20 ]] && expected=2
  actual="$("${compose[@]}" exec -T postgres psql -U postgres -d honua_cite -Atc 'SELECT count(*) FROM honua.layers')"
  [[ "$actual" == "$expected" ]]
  # The server picks up the seeded catalog on its next configuration-generation poll.
  capabilities=/tmp/"$project"-capabilities.xml
  deadline=$((SECONDS + 30))
  until curl --fail --silent --show-error --max-time 15 "http://localhost:${endpoint##*:}/wfs?service=WFS&version=2.0.0&request=GetCapabilities" > "$capabilities" \
    && grep -q 'admin_boundaries' "$capabilities"; do
    if (( SECONDS >= deadline )); then
      echo "ERROR: $suite capabilities never listed admin_boundaries; last layer names:" >&2
      grep -o '<[A-Za-z:]*Name>[^<]*</[A-Za-z:]*Name>' "$capabilities" >&2 || true
      exit 1
    fi
    sleep 1
  done
  rm "$capabilities"
  if [[ "$suite" == wfs20 ]]; then
    "${compose[@]}" up --wait --wait-timeout 120 cite-auth-proxy
    endpoint="$("${compose[@]}" port honua-server 8080)"
    query='service=WFS&version=2.0.0&request=DropStoredQuery&storedquery_id=urn:honua:cite:absent'
    status="$(curl -sS -o /dev/null -w '%{http_code}' "http://localhost:${endpoint##*:}/wfs?$query")"
    [[ "$status" == 401 ]]
    if response="$(docker run --rm --network "$(docker inspect "$("${compose[@]}" ps -q honua-server)" --format '{{range $name, $_ := .NetworkSettings.Networks}}{{$name}}{{end}}')" curlimages/curl:8.14.1 --fail-with-body --silent --show-error --max-time 15 "http://cite-auth-proxy:8080/wfs?$query")"; then
      echo 'ERROR: dropping a nonexistent stored query unexpectedly succeeded' >&2
      exit 1
    fi
    grep -q 'InvalidParameterValue' <<< "$response"
    grep -q 'storedquery_id' <<< "$response"
  fi
  # A journal mismatch must be rejected before any data mutation, with the
  # exact missing migration in the diagnostic. Only mutate our throwaway DB.
  "${compose[@]}" exec -T postgres psql -U postgres -d honua_cite -v ON_ERROR_STOP=1 -c "DELETE FROM public.schema_versions WHERE scriptname = 'Honua.Server.Migrations.031_CreateMetadataV2Snapshot.sql'"
  if output="$("${compose[@]}" run --rm --no-deps seed 2>&1)"; then
    echo 'ERROR: missing schema floor was accepted' >&2
    exit 1
  fi
  grep -F 'missing migration Honua.Server.Migrations.031_CreateMetadataV2Snapshot.sql' <<< "$output"
  actual="$("${compose[@]}" exec -T postgres psql -U postgres -d honua_cite -Atc 'SELECT count(*) FROM honua.layers')"
  [[ "$actual" == "$expected" ]]
  cleanup
  compose_file=""
  echo "PASS: $suite migration-first boot, seeded catalog, and missing-floor rejection"
done
