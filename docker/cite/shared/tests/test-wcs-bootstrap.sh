#!/usr/bin/env bash
# Raster extension discovery must precede migrations; the seed and a restart must keep the raster blocks.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)"
cd "$repo_root"
: "${HONUA_CITE_SERVER_IMAGE:?Set the pinned server image to test}"
export HONUA_CITE_SERVER_IMAGE HONUA_CITE_WCS20_SERVER_PORT=0 HONUA_CITE_WCS20_POSTGRES_PORT=0
compose=(docker compose -p "cite-wcs-bootstrap-${BASHPID}" -f docker/cite/wcs20/compose.yml)
finish() {
  result=$?
  if (( result != 0 )); then
    "${compose[@]}" logs honua-server postgres >&2 || true
  fi
  "${compose[@]}" down --volumes --remove-orphans >/dev/null
  exit "$result"
}
trap finish EXIT
"${compose[@]}" up --no-build --wait --wait-timeout 120 honua-server
# All provider migrations must have run from the image before the data seed.
count="$("${compose[@]}" exec -T postgres psql -U postgres -d honua_cite_wcs -Atc "SELECT count(*) FROM public.schema_versions WHERE scriptname LIKE 'Honua.Postgres.Migrations.%'")"
[[ "$count" -ge 5 ]]
"${compose[@]}" stop honua-server
"${compose[@]}" exec -T postgres psql -U postgres -d honua_cite_wcs -v ON_ERROR_STOP=1 < docker/cite/wcs20/seed.sql
"${compose[@]}" up --no-build --wait --wait-timeout 120 honua-server
"${compose[@]}" exec -T honua-server /app/honua-healthcheck --ready
count="$("${compose[@]}" exec -T postgres psql -U postgres -d honua_cite_wcs -Atc 'SELECT count(*) FROM honua.raster_data')"
[[ "$count" == 2 ]]
# Each coverage must have full-resolution blocks, which the WCS readers serve pixels from.
blocked="$("${compose[@]}" exec -T postgres psql -U postgres -d honua_cite_wcs -Atc 'SELECT count(DISTINCT raster_data_id) FROM honua.raster_blocks WHERE overview_factor = 1')"
[[ "$blocked" == 2 ]]
endpoint="$("${compose[@]}" port honua-server 8080)"
capabilities="$(curl --fail --silent --show-error --max-time 15 "http://localhost:${endpoint##*:}/ogc/services/cite/wcs?service=WCS&version=2.0.1&request=GetCapabilities")"
grep -q 'CoverageSummary' <<< "$capabilities"
echo 'PASS: WCS extension-first migration, data-only seed, restart and raster blocks'
