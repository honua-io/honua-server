#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OWNED_SERVER="${ROOT_DIR}/scripts/ci/owned-server.py"
SCENARIO="${1:-all}"
CANDIDATE_IMAGE="${HONUA_EXAMPLES_CANDIDATE_IMAGE:-${HONUA_SERVER_IMAGE:-}}"

if [[ -n "${CANDIDATE_IMAGE}" ]]; then
  case "${CANDIDATE_IMAGE}" in
    *@sha256:*) ;;
    *) echo "effective candidate image must be digest-pinned" >&2; exit 2 ;;
  esac
  export HONUA_SERVER_IMAGE="${CANDIDATE_IMAGE}"
fi

declare -a CLEANUP_COMMANDS=()

run_cleanups() {
  local rc=$?
  local idx
  for (( idx=${#CLEANUP_COMMANDS[@]} - 1; idx >= 0; idx-- )); do
    if ! eval "${CLEANUP_COMMANDS[idx]}" >/dev/null 2>&1; then
      echo "Error: Compose cleanup failed." >&2
      if (( rc == 0 )); then
        rc=1
      fi
    fi
  done
  CLEANUP_COMMANDS=()
  return "$rc"
}

push_compose_cleanup() {
  local project="$1" http="$2" grpc="$3" postgres="$4" compose_file="$5" admin_key="${6:-}"
  local cmd
  if [[ -n "$admin_key" ]]; then
    printf -v cmd 'COMPOSE_PROJECT_NAME=%q HONUA_HTTP_PORT=%q HONUA_GRPC_PORT=%q POSTGRES_PORT=%q HONUA_ADMIN_PASSWORD=%q docker compose -f %q --project-directory %q down --remove-orphans --volumes' \
      "$project" "$http" "$grpc" "$postgres" "$admin_key" "$compose_file" "$ROOT_DIR"
  else
    printf -v cmd 'COMPOSE_PROJECT_NAME=%q HONUA_HTTP_PORT=%q HONUA_GRPC_PORT=%q POSTGRES_PORT=%q HONUA_STORAGE_VOLUME_NAME=%q docker compose -f %q --project-directory %q down --remove-orphans --volumes' \
      "$project" "$http" "$grpc" "$postgres" "${project}_storage" "$compose_file" "$ROOT_DIR"
  fi
  CLEANUP_COMMANDS+=("$cmd")
}

pop_cleanup() {
  local last=$(( ${#CLEANUP_COMMANDS[@]} - 1 ))
  if (( last >= 0 )); then
    if eval "${CLEANUP_COMMANDS[last]}" >/dev/null 2>&1; then
      unset 'CLEANUP_COMMANDS[last]'
    else
      echo "Warning: Compose cleanup failed; EXIT trap will retry." >&2
    fi
  fi
}

trap run_cleanups EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

run_stac_ops() {
  local project="honua-examples-stac-$$" http grpc postgres
  http="$(python3 "$OWNED_SERVER" port --variable HONUA_STAC_DEMO_HTTP_PORT --ci-default 18080)"
  grpc="$(python3 "$OWNED_SERVER" port --variable HONUA_STAC_DEMO_GRPC_PORT --ci-default 18083)"
  postgres="$(python3 "$OWNED_SERVER" port --variable HONUA_STAC_DEMO_POSTGRES_PORT --ci-default 55432)"
  push_compose_cleanup "$project" "$http" "$grpc" "$postgres" "${ROOT_DIR}/docker-compose.yml"
  HONUA_STAC_DEMO_PROJECT="$project" HONUA_STAC_DEMO_HTTP_PORT="$http" \
    HONUA_STAC_DEMO_GRPC_PORT="$grpc" HONUA_STAC_DEMO_POSTGRES_PORT="$postgres" \
    HONUA_STORAGE_VOLUME_NAME="${project}_storage" \
    bash "${ROOT_DIR}/scripts/demos/run-stac-ops-demo.sh" baseline
  python3 "$OWNED_SERVER" wait --container "$(docker compose -p "$project" -f "$ROOT_DIR/docker-compose.yml" ps -q honua)" \
    --container-port 8080 --url "http://127.0.0.1:$http/healthz/ready" --body Ready
  curl -fsS "http://127.0.0.1:$http/stac" | jq -e '.links | length > 0' >/dev/null
  curl -fsS "http://127.0.0.1:$http/stac/collections" | jq -e '.collections | length == 2' >/dev/null
  pop_cleanup
}

run_mobile_offline() {
  local project="honua-examples-mobile-$$" http grpc postgres
  http="$(python3 "$OWNED_SERVER" port --variable HONUA_MOBILE_OFFLINE_DEMO_HTTP_PORT --ci-default 18081)"
  grpc="$(python3 "$OWNED_SERVER" port --variable HONUA_MOBILE_OFFLINE_DEMO_GRPC_PORT --ci-default 18082)"
  postgres="$(python3 "$OWNED_SERVER" port --variable HONUA_MOBILE_OFFLINE_DEMO_POSTGRES_PORT --ci-default 55433)"
  push_compose_cleanup "$project" "$http" "$grpc" "$postgres" "${ROOT_DIR}/docker-compose.yml"
  HONUA_MOBILE_OFFLINE_DEMO_PROJECT="$project" HONUA_MOBILE_OFFLINE_DEMO_HTTP_PORT="$http" \
    HONUA_MOBILE_OFFLINE_DEMO_GRPC_PORT="$grpc" HONUA_MOBILE_OFFLINE_DEMO_POSTGRES_PORT="$postgres" \
    HONUA_STORAGE_VOLUME_NAME="${project}_storage" \
    bash "${ROOT_DIR}/scripts/demos/run-mobile-offline-demo.sh" baseline
  python3 "$OWNED_SERVER" wait --container "$(docker compose -p "$project" -f "$ROOT_DIR/docker-compose.yml" ps -q honua)" \
    --container-port 8080 --url "http://127.0.0.1:$http/healthz/ready" --body Ready
  curl -fsS "http://127.0.0.1:$http/rest/services/mobile_offline_demo/FeatureServer?f=json" \
    | jq -e '.layers | length == 2' >/dev/null
  curl -fsS "http://127.0.0.1:$http/rest/services/mobile_offline_demo/FeatureServer/68910/query?where=1%3D1&outFields=*&returnGeometry=true&f=json" \
    | jq -e '.features | length > 0' >/dev/null
  pop_cleanup
}

run_gp_local_dev() {
  local sample_root="${HONUA_SAMPLES_ROOT:-${ROOT_DIR}/../honua-samples}"
  local output="${ROOT_DIR}/artifacts/validated-examples/gp-result.txt"
  if [[ ! -f "${sample_root}/samples/gp-local-dev/submit-buffer.sh" ]]; then
    echo "Set HONUA_SAMPLES_ROOT to a honua-samples checkout." >&2
    return 2
  fi
  local project="honua-examples-gp-$$" http grpc postgres
  local admin_key
  admin_key="$(python3 -c 'import secrets; print(secrets.token_hex(32))')"
  http="$(python3 "$OWNED_SERVER" port --variable HONUA_EXAMPLES_GP_HTTP_PORT --ci-default 18084)"
  grpc="$(python3 "$OWNED_SERVER" port --variable HONUA_EXAMPLES_GP_GRPC_PORT --ci-default 18085)"
  postgres="$(python3 "$OWNED_SERVER" port --variable HONUA_EXAMPLES_GP_POSTGRES_PORT --ci-default 55434)"
  compose() {
    COMPOSE_PROJECT_NAME="${project}" HONUA_HTTP_PORT="$http" HONUA_GRPC_PORT="$grpc" POSTGRES_PORT="$postgres" \
      HONUA_ADMIN_PASSWORD="${admin_key}" docker compose -f "${ROOT_DIR}/docker/compose/docker-compose.gp-dev.yml" --project-directory "${ROOT_DIR}" "$@"
  }
  push_compose_cleanup "$project" "$http" "$grpc" "$postgres" "${ROOT_DIR}/docker/compose/docker-compose.gp-dev.yml" "$admin_key"
  if [[ -n "${CANDIDATE_IMAGE}" ]]; then
    compose up -d --no-build postgres honua
  else
    compose up -d --build postgres honua
  fi
  python3 "$OWNED_SERVER" wait --container "$(compose ps -q honua)" --container-port 8080 \
    --url "http://127.0.0.1:$http/healthz/ready" --body Ready --timeout 180
  mkdir -p "$(dirname "${output}")"
  BASE="http://127.0.0.1:$http" KEY="${admin_key}" bash "${sample_root}/samples/gp-local-dev/submit-buffer.sh" \
    | tee "${output}"
  grep -q 'successful' "${output}"
  pop_cleanup
}

case "${SCENARIO}" in
  stac-ops) run_stac_ops ;;
  mobile-offline) run_mobile_offline ;;
  gp-local-dev) run_gp_local_dev ;;
  all)
    run_stac_ops
    run_mobile_offline
    run_gp_local_dev
    ;;
  *) echo "usage: $0 [all|stac-ops|mobile-offline|gp-local-dev]" >&2; exit 2 ;;
esac
