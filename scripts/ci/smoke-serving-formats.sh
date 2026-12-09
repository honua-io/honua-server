#!/usr/bin/env bash
# Native readers and font rendering must be exercised in the built runtime, where SDK libraries are absent.
# Usage: smoke-serving-formats.sh <image> [output-dir] [server-port] [postgres-port]
set -euo pipefail

IMAGE="${1:?image reference required (tag or image@sha256:...)}"
OUT="${2:-$(mktemp -d)}"
PORT="${3:-}"
PG_PORT="${4:-}"

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OWNED_SERVER="$REPO_ROOT/scripts/ci/owned-server.py"
PORT_REQUEST="${PORT:-${HONUA_AOT_GEOPARQUET_PORT:-}}"
PG_PORT_REQUEST="${PG_PORT:-${HONUA_AOT_GEOPARQUET_POSTGRES_PORT:-}}"
# Match owned-server's implicit automatic allocation outside CI.
CI_MODE="${CI:-}"
if [[ ! "${CI_MODE,,}" =~ ^(1|true|yes)$ ]]; then
  PORT_REQUEST="${PORT_REQUEST:-0}"
  PG_PORT_REQUEST="${PG_PORT_REQUEST:-0}"
fi
PORT="${PORT:-$(python3 "$OWNED_SERVER" port --variable HONUA_AOT_GEOPARQUET_PORT --ci-default 18912)}"
PG_PORT="${PG_PORT:-$(python3 "$OWNED_SERVER" port --variable HONUA_AOT_GEOPARQUET_POSTGRES_PORT --ci-default 18913)}"
# Rootless daemons share host listeners but have separate Docker port allocators.
if [[ "$PORT" == 0 ]]; then
  PORT="$(HONUA_AOT_GEOPARQUET_PORT=0 python3 "$OWNED_SERVER" port --variable HONUA_AOT_GEOPARQUET_PORT --ci-default 0)"
fi
if [[ "$PG_PORT" == 0 ]]; then
  PG_PORT="$(HONUA_AOT_GEOPARQUET_POSTGRES_PORT=0 python3 "$OWNED_SERVER" port --variable HONUA_AOT_GEOPARQUET_POSTGRES_PORT --ci-default 0)"
fi
# Helpers can resolve environment-driven automatic requests before these guards.
while [[ "$PG_PORT" == "$PORT" ]]; do
  if [[ "$PORT_REQUEST" == 0 ]]; then
    PORT="$(HONUA_AOT_GEOPARQUET_PORT=0 python3 "$OWNED_SERVER" port --variable HONUA_AOT_GEOPARQUET_PORT --ci-default 0)"
  elif [[ "$PG_PORT_REQUEST" == 0 ]]; then
    PG_PORT="$(HONUA_AOT_GEOPARQUET_POSTGRES_PORT=0 python3 "$OWNED_SERVER" port --variable HONUA_AOT_GEOPARQUET_POSTGRES_PORT --ci-default 0)"
  else
    printf 'HTTP and Postgres require distinct ports\n' >&2
    exit 2
  fi
done
COMPOSE_FILE="$REPO_ROOT/docker/cng/compose.yml"
SEED_FILE="$REPO_ROOT/docker/cng/seed.sql"
# Multi-arch PostGIS 17-3.5 (linux/amd64 + linux/arm64) so serving format smokes run natively on arm64.
POSTGIS_IMAGE="${HONUA_SMOKE_POSTGIS_IMAGE:-imresamu/postgis:17-3.5@sha256:35fe7dceda62bfe7d2965b0ba78d915ff9f901b5e0466d633ecc58421b5b5210}"
PROJECT="honua-serving-formats-smoke-$$"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

work="$(mktemp -d)"
: > "$work/empty-secret"
cat > "$work/override.yml" <<EOF
services:
  postgres:
    image: $POSTGIS_IMAGE
  honua-server:
    image: $IMAGE
    restart: "no"
    read_only: true
    cap_drop: [ALL]
    security_opt: [no-new-privileges:true]
    tmpfs:
      - /tmp/honua:rw,noexec,nosuid,size=512m,uid=1001,gid=1001,mode=750
    environment:
      TZ: Pacific/Honolulu
      PUBLIC_BASE_URL: http://honua-server:8080
      # appsettings.Test enables stores excluded from the PostGIS-only image.
      Experimental__Features__RedshiftProvider: "false"
      Experimental__Features__SnowflakeProvider: "false"
      Experimental__Features__DatabricksProvider: "false"
EOF
export HONUA_BIND_ADDRESS=127.0.0.1 HONUA_CNG_SERVER_PORT="$PORT" HONUA_CNG_POSTGRES_PORT="$PG_PORT"
export HONUA_GITHUB_ACTOR_SECRET_FILE="$work/empty-secret" HONUA_GITHUB_TOKEN_SECRET_FILE="$work/empty-secret"
compose() { docker compose -p "$PROJECT" -f "$COMPOSE_FILE" -f "$work/override.yml" "$@"; }
cleanup() {
  compose logs --no-color honua-server > "$OUT/honua-server.log" 2>&1 || true
  compose down --remove-orphans --volumes >/dev/null 2>&1 || true
  rm -rf "${work:?}"
}
trap cleanup EXIT

# Exercise ICU/tzdata through the actual managed runtime, not the build host.
if [[ "$(docker image inspect "$IMAGE" --format '{{ index .Config.Labels "honua.runtime.compilation" }}')" == jit ]]; then
  docker buildx build --target runtime-probe --output "type=local,dest=$work/probe" -f "$REPO_ROOT/Dockerfile" "$REPO_ROOT"
  chmod -R a+rX "$work/probe"
  docker run --rm --read-only --user 1001:1001 --cap-drop ALL --security-opt no-new-privileges \
    --tmpfs /tmp/honua:rw,noexec,nosuid,size=16m,uid=1001,gid=1001,mode=750 --env TZ=Pacific/Honolulu \
    --mount "type=bind,src=$work/probe,dst=/probe,readonly" --entrypoint dotnet \
    "$IMAGE" /probe/RuntimeProbe.dll > "$OUT/runtime-environment.txt"
fi

python3 -m venv "$work/python"
format_python="$work/python/bin/python"
"$format_python" -m pip install --quiet --only-binary=:all: --require-hashes -r "$REPO_ROOT/scripts/ci/requirements-image-smoke.txt"
"$format_python" "$REPO_ROOT/scripts/ci/test-serving-formats.py"
format_assertions="$REPO_ROOT/scripts/ci/verify-serving-formats.py"

fail() {
  echo "::error::Serving format smoke failed for ${IMAGE}: $*" >&2
  compose logs --no-color --tail 80 honua-server >&2 || true
  exit 1
}

wait_healthy() {
  local svc="$1" deadline=$((SECONDS + $2)) id
  id="$(compose ps -q "$svc")"
  until [[ "$(docker inspect -f '{{.State.Health.Status}}' "$id" 2>/dev/null)" == healthy ]]; do
    if (( SECONDS > deadline )); then fail "$svc did not become healthy"; fi
    sleep 5
  done
}

verify_persisted_store_refusal() {
  local profile id deadline exit_code
  profile="$(docker image inspect "$IMAGE" --format '{{ index .Config.Labels "honua.store.profile" }}')"
  [[ "$profile" == postgis ]] || return 0
  compose stop honua-server
  docker exec -i "$pg" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cng <<'SQL'
INSERT INTO honua.data_connections
  (name, host, port, database_name, username, provider_name, secret_ref, secret_type)
VALUES
  ('image-excluded-store', 'localhost', 3306, 'fixture', 'fixture', 'mysql',
   'env:HONUA_FORMAT_SMOKE', 'environment');
SQL
  compose up -d --no-build honua-server
  id="$(compose ps -a -q honua-server)"
  deadline=$((SECONDS + 90))
  while [[ "$(docker inspect -f '{{.State.Running}}' "$id")" == true ]]; do
    if (( SECONDS > deadline )); then fail 'persisted excluded store did not refuse startup'; fi
    sleep 1
  done
  exit_code="$(docker inspect -f '{{.State.ExitCode}}' "$id")"
  [[ "$exit_code" != 0 ]] || fail 'persisted excluded store exited successfully'
  compose logs --no-color honua-server > "$OUT/persisted-store-refusal.log"
  grep -F 'This image includes only the PostGIS data store.' "$OUT/persisted-store-refusal.log" >/dev/null \
    || fail 'persisted refusal did not name the store policy'
  grep -F -- '-full' "$OUT/persisted-store-refusal.log" >/dev/null \
    || fail 'persisted refusal did not name the full variant'
  printf 'profile=%s\nexit_code=%s\n' "$profile" "$exit_code" > "$OUT/persisted-store-refusal.txt"
}

docker image inspect "$IMAGE" \
  --format 'image={{if .RepoDigests}}{{index .RepoDigests 0}}{{else}}{{.Id}}{{end}}{{"\n"}}revision={{index .Config.Labels "org.opencontainers.image.revision"}}{{"\n"}}architecture={{.Architecture}}' \
  > "$OUT/image.txt"

compose up -d --no-build postgres
wait_healthy postgres 180
compose up -d --no-build honua-server
wait_healthy honua-server 300
compose exec -T honua-server /app/honua-healthcheck --security
compose stop honua-server
pg="$(compose ps -q postgres)"
docker cp "$SEED_FILE" "$pg:/tmp/cng-seed.sql"
docker exec -i "$pg" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cng -f /tmp/cng-seed.sql >/dev/null
docker exec -i "$pg" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cng < "$REPO_ROOT/scripts/ci/seed-serving-formats.sql" >/dev/null
seeded_feature_count="$(docker exec "$pg" psql -tA -U postgres -d honua_cng -c 'SELECT COUNT(*) FROM honua.features WHERE layer_id=1000')"
printf '%s\n' "$seeded_feature_count" > "$OUT/expected-feature-count.txt"
compose up -d --no-build honua-server
wait_healthy honua-server 300

python3 "$OWNED_SERVER" wait --container "$(compose ps -q honua-server)" --container-port 8080 \
  --url "http://127.0.0.1:${PORT}/healthz/ready" --body Ready --timeout 60

path="/rest/services/cng/FeatureServer/1000/query?where=1=1&outFields=*&f=parquet"
code="$(curl -sS --retry 3 --retry-all-errors -o "$OUT/cng.parquet" -w '%{http_code}' "http://127.0.0.1:${PORT}${path}")" \
  || fail "request failed (server crashed or refused the connection)"
bytes="$(wc -c < "$OUT/cng.parquet")"
head_magic="$(head -c 4 "$OUT/cng.parquet")"
tail_magic="$(tail -c 4 "$OUT/cng.parquet")"
printf 'GET %s\nHTTP %s\nbytes %s\nhead %s\ntail %s\n' "$path" "$code" "$bytes" "$head_magic" "$tail_magic" > "$OUT/http.txt"
cat "$OUT/image.txt" "$OUT/http.txt"

[[ "$code" == 200 ]] || fail "f=parquet answered HTTP ${code}"
if [[ "$head_magic" != PAR1 || "$tail_magic" != PAR1 ]]; then
  fail "f=parquet body is not a Parquet file (${bytes} bytes): $(head -c 300 "$OUT/cng.parquet" | tr -cd '[:print:]')"
fi
path="/rest/services/cng-map/MapServer/export?bbox=-180,-90,180,90&bboxSR=4326&size=256,256&format=png&f=image"
code="$(curl -sS --retry 3 --retry-all-errors -o "$OUT/cng.png" -w '%{http_code}' "http://127.0.0.1:${PORT}${path}")" \
  || fail "render request failed"
[[ "$code" == 200 ]] || fail "map export answered HTTP ${code}"
python3 - "$OUT/cng.png" <<'PYPNG'
from pathlib import Path
import sys
if Path(sys.argv[1]).read_bytes()[:8] != b'\x89PNG\r\n\x1a\n':
    raise SystemExit('Map export did not produce a PNG')
PYPNG
admin_key="$(compose config --format json | python3 -c 'import json,sys; print(json.load(sys.stdin)["services"]["honua-server"]["environment"]["HONUA_ADMIN_PASSWORD"])')"
for format in gpkg shapefile; do
  case "$format" in
    gpkg) fixture=survey-sites.gpkg ;;
    shapefile) fixture=survey-sites-shapefile.zip ;;
  esac
  code="$(curl -sS --max-time 120 -o "$OUT/import-$format.json" -w '%{http_code}' \
    -H "X-API-Key: $admin_key" \
    -F "File=@$REPO_ROOT/tests/fixtures/external-format-corpus/v1/$fixture" \
    -F "TableName=smoke_reader_$format" -F LoadMode=Replace \
    "http://127.0.0.1:${PORT}/api/v1/admin/import/upload")" || fail "$format import request failed"
  [[ "$code" == 200 ]] || fail "$format import answered HTTP ${code}"
  "$format_python" "$format_assertions" import "$OUT/import-$format.json" --feature-count 3
done
path="/api/v1/admin/services/cng/layers/1000/export?format=gpkg"
code="$(curl -sS --max-time 120 -H "X-API-Key: $admin_key" -o "$OUT/cng.gpkg" -w '%{http_code}' "http://127.0.0.1:${PORT}${path}")" \
  || fail "GeoPackage export failed"
[[ "$code" == 200 ]] || fail "GeoPackage export answered HTTP ${code}"
"$format_python" "$format_assertions" gpkg "$OUT/cng.gpkg" --feature-count "$seeded_feature_count"
path="/rest/services/cng-map/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0"
code="$(curl -sS --max-time 120 -o "$OUT/wms-capabilities.xml" -w '%{http_code}' "http://127.0.0.1:${PORT}${path}")" \
  || fail "WMS capabilities request failed"
[[ "$code" == 200 ]] || fail "WMS capabilities answered HTTP ${code}"
legend_layer="$(python3 - "$OUT/wms-capabilities.xml" <<'PYLAYER'
import sys
import xml.etree.ElementTree as ElementTree
names = [element.text for element in ElementTree.parse(sys.argv[1]).iter('{http://www.opengis.net/wms}Name')
         if element.text and element.text.endswith(':cng-features')]
if len(names) != 1:
    raise SystemExit(f'WMS capabilities name the CNG layer {len(names)} times')
print(names[0])
PYLAYER
)" || fail "WMS capabilities do not name the CNG layer"
path="/rest/services/cng-map/MapServer/WMS?SERVICE=WMS&REQUEST=GetLegendGraphic&VERSION=1.3.0&LAYER=missing-${legend_layer}&FORMAT=image/png&WIDTH=24&HEIGHT=24&TRANSPARENT=TRUE"
code="$(curl -sS --max-time 120 -o "$OUT/legend.png" -w '%{http_code}' "http://127.0.0.1:${PORT}${path}")" \
  || fail "legend request failed"
[[ "$code" == 200 ]] || fail "legend answered HTTP ${code}"
"$format_python" "$format_assertions" legend "$OUT/legend.png"
path="/rest/services/cng-map/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&LAYERS=missing&STYLES=&CRS=EPSG:4326&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=128&FORMAT=image/png&EXCEPTIONS=INIMAGE"
code="$(curl -sS --max-time 120 -o "$OUT/exception.png" -w '%{http_code}' "http://127.0.0.1:${PORT}${path}")" \
  || fail "WMS exception image request failed"
[[ "$code" == 200 ]] || fail "WMS exception image answered HTTP ${code}"
"$format_python" "$format_assertions" exception "$OUT/exception.png"
# The container must still be serving after the encoder ran: a native crash exits the process.
wait_healthy honua-server 60
verify_persisted_store_refusal
echo "Serving format smoke passed: ${bytes} bytes of GeoParquet from ${IMAGE}"
