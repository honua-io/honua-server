#!/usr/bin/env bash
# Prepare immutable upstream-equivalent images under the existing fixture tags.
# GitHub service containers must use mirrored references in the workflow itself:
# those pulls happen before checkout, so this script cannot prepare them.
set -euo pipefail

# Arguments: attempts per source, then one "timeout source" pair per source, tried in order.
pull_image() {
  local max_attempts="$1"
  shift
  local tried=("$@") pull_timeout source attempt rc
  while (( $# >= 2 )); do
    pull_timeout="$1" source="$2"
    shift 2
    for (( attempt = 1; attempt <= max_attempts; attempt++ )); do
      rc=0
      timeout "${pull_timeout}" docker pull --platform linux/amd64 "${source}" || rc=$?
      if (( rc == 0 )); then
        return 0
      fi
      # Exit 124 means timeout expired; move on instead of burning another full window.
      if (( rc == 124 )); then
        break
      fi
      if (( attempt < max_attempts )); then sleep 5; fi
    done
  done
  echo "::error::Could not pull required test image from any verified source (timeout, source): ${tried[*]}" >&2
  return 1
}

prepare_image() {
  local target="$1" mirror="$2" upstream="$3" digest="$4"
  local mirror_timeout="${5:-60s}" upstream_timeout="${6:-60s}" expected_id="${7:-}"
  if [[ -n "${expected_id}" ]]; then
    local current_id
    current_id="$(docker image inspect --format '{{.Id}}' "${target}" 2>/dev/null || true)"
    if [[ "${current_id}" == "${expected_id}" ]]; then
      return 0
    fi
  fi
  pull_image 2 "${mirror_timeout}" "${mirror}@${digest}" "${upstream_timeout}" "${upstream}@${digest}"
  # Both references name the same immutable manifest; select the pulled source.
  if docker image inspect "${mirror}@${digest}" >/dev/null 2>&1; then
    docker tag "${mirror}@${digest}" "${target}"
  else
    docker tag "${upstream}@${digest}" "${target}"
  fi
  docker image inspect "${target}" >/dev/null
}

# Images no public mirror carries; .github/workflows/mirror-test-images.yml copies each into GHCR.
GEOSERVER_MIRROR='ghcr.io/honua-io/test-images/geoserver:2.28.0'
GEOSERVER_UPSTREAM='docker.osgeo.org/geoserver:2.28.0'
GEOSERVER_DIGEST='sha256:7b85fe2fd5e6143c93fc2dc71db0a7f07dc966697da78050d327bfef1e05fa2b'

if [[ "${1:-}" == --mirror-map ]]; then
  printf '%s\t%s\t%s\n' "${GEOSERVER_MIRROR}" "${GEOSERVER_UPSTREAM}" "${GEOSERVER_DIGEST}"
  exit 0
fi

[[ "$#" -gt 0 ]] || { echo "Usage: $0 {ryuk|postgis18|postgis17|postgis16|mysql|postgres16|localstack|geoserver} ... | --mirror-map" >&2; exit 2; }
# Reject unknown inputs before mutating the image cache.
for image in "$@"; do
  case "${image}" in ryuk|postgis18|postgis17|postgis16|mysql|postgres16|localstack|geoserver) ;; *) echo "Unknown test image: ${image}" >&2; exit 2 ;; esac
done
for image in "$@"; do
  case "${image}" in
    ryuk)
      # Keep the complete upstream index digest, matching .NET Testcontainers.
      # The workflow selects this mirror explicitly; retain resource cleanup.
      ryuk='mirror.gcr.io/testcontainers/ryuk:0.14.0@sha256:7c1a8a9a47c780ed0f983770a662f80deb115d95cce3e2daa3d12115b8cd28f0'
      pull_image 2 60s "${ryuk}"
      docker image inspect "${ryuk}" >/dev/null
      ;;
    postgis18) prepare_image 'postgis/postgis:18-3.6' 'mirror.gcr.io/postgis/postgis:18-3.6' 'docker.io/postgis/postgis:18-3.6' 'sha256:7e00e8c3539fdd43f513b98806c8204714dcd09dea683c259e333d7690317119' ;;
    postgis17) prepare_image 'postgis/postgis:17-3.5' 'mirror.gcr.io/postgis/postgis:17-3.5' 'docker.io/postgis/postgis:17-3.5' 'sha256:8dfee83d8bd4c2873dc4a233c13ba2799a44f2edb16a0552d58715917fac32ba' ;;
    postgis16) prepare_image 'postgis/postgis:16-3.4' 'mirror.gcr.io/postgis/postgis:16-3.4' 'docker.io/postgis/postgis:16-3.4' 'sha256:44126d872ac91993766c341e369c539e8196614321765d36a6f1bab0419a5fa5' ;;
    mysql) prepare_image 'mysql:8.0.36' 'public.ecr.aws/docker/library/mysql:8.0.36' 'docker.io/library/mysql:8.0.36' 'sha256:65ce0889751900d2dd5fc5aa5a5fb59073d401fc43df2eae6bd6afb18e7626dd' ;;
    postgres16) prepare_image 'postgres:16-alpine' 'public.ecr.aws/docker/library/postgres:16-alpine' 'docker.io/library/postgres:16-alpine' 'sha256:1a66d744c1b459e13b05a8fca341da84cb63383e99ce262210efee5a319d4551' ;;
    localstack) prepare_image 'localstack/localstack:3.6.0' 'public.ecr.aws/localstack/localstack:3.6.0' 'docker.io/localstack/localstack:3.6.0' 'sha256:231148e6d60d040441ee0b418ab181eaedf30d18bca23ce5b44dfb863c40fb7c' 120s 300s ;;
    # A GHCR pull of this image takes well under a minute; a cold docker.osgeo.org pull can take
    # over ten. The bounds turn a stalled registry into a clear failure instead of a shard timeout.
    geoserver) prepare_image "${GEOSERVER_UPSTREAM}" "${GEOSERVER_MIRROR}" "${GEOSERVER_UPSTREAM}" "${GEOSERVER_DIGEST}" 240s 900s 'sha256:1482183ea32978078f2a416ae7fc91f2d8387dc9da9e6393c409b750031b24f6' ;;
  esac
done
