#!/usr/bin/env bash
# Pull the pinned GDAL proof image from docker/worker-gdal/Dockerfile with retries
# so transient registry EOFs do not abort execution-proof steps before tests run.
set -euo pipefail

dockerfile="${1:-docker/worker-gdal/Dockerfile}"
image="$(sed -n 's/^ARG GDAL_BASE_IMAGE=//p' "${dockerfile}")"
if [[ -z "${image}" ]]; then
  echo "::error::GDAL_BASE_IMAGE not found in ${dockerfile}" >&2
  exit 1
fi

for attempt in 1 2 3; do
  if docker pull "${image}"; then
    exit 0
  fi
  if [[ "${attempt}" -eq 3 ]]; then
    echo "::error::Failed to pull GDAL image ${image} after 3 attempts" >&2
    exit 1
  fi
  sleep "$((attempt * 5))"
done
