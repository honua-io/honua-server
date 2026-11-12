#!/usr/bin/env bash
# net11 spike benchmark (never shipped). Compares two Native AOT publishes of Honua.Server
# on the same host against one seeded PostGIS container, alternating builds each round.
#   bench.sh <outdir> <rounds> <label>=<publish-dir> [<label>=<publish-dir> ...]
# Prints one TSV row per (round, build, scenario) to <outdir>/results.tsv.
set -uo pipefail
OUT=$1; ROUNDS=$2; shift 2
BUILDS=("$@")
mkdir -p "$OUT"
HERE=$(cd "$(dirname "$0")" && pwd)
PG=s-net11-bench-pg; PGPORT=55437; PORT=55480
PG_IMAGE=postgis/postgis:18-3.6
SERVER_CPUS=48-55; LOAD_CPUS=56-61; PG_CPUS=40-47
DURATION=${BENCH_DURATION:-20s}; WARMUP=${BENCH_WARMUP:-5s}; CONC=${BENCH_CONCURRENCY:-16}
KEY='X-API-Key: bench'   # dev-auth bypass: any key is admin, and a credential bypasses the output cache
BIN=$HOME/s-net11/bin; mkdir -p "$BIN"
LOGS=$HOME/s-net11/logs; mkdir -p "$LOGS"

log() { echo "$(date +%H:%M:%S) $*" >&2; }

if command -v oha >/dev/null; then OHA=$(command -v oha)
elif [ -x "$BIN/oha" ]; then OHA=$BIN/oha
else
  log "downloading oha load generator"
  curl -fsSL --retry 3 -o "$BIN/oha" "https://github.com/hatoo/oha/releases/latest/download/oha-linux-amd64" && chmod +x "$BIN/oha"
  OHA=$BIN/oha
fi
"$OHA" --version >&2 || { log "no load generator"; exit 2; }

port_pids() { ss -ltnpH "sport = :$PORT" 2>/dev/null | grep -oE 'pid=[0-9]+' | cut -d= -f2 | sort -u; }
cleanup() { [ -n "${SPID:-}" ] && kill "$SPID" 2>/dev/null; docker rm -f "$PG" >/dev/null 2>&1; }
trap cleanup EXIT
for p in $(port_pids); do log "stopping leftover listener pid $p on :$PORT"; kill "$p"; done; sleep 1

docker rm -f "$PG" >/dev/null 2>&1
docker run -d --rm --name "$PG" --cpuset-cpus "$PG_CPUS" -p "127.0.0.1:$PGPORT:5432" \
  -e POSTGRES_DB=honua_test -e POSTGRES_USER=test -e POSTGRES_PASSWORD=test \
  "$PG_IMAGE" -c max_connections=200 >/dev/null || exit 3
for _ in $(seq 1 120); do
  docker logs "$PG" 2>&1 | grep -q 'PostgreSQL init process complete' && \
    docker exec "$PG" pg_isready -U test -d honua_test >/dev/null 2>&1 && break
  sleep 1
done
docker exec "$PG" psql -v ON_ERROR_STOP=1 -U test -d honua_test -qc \
  'CREATE EXTENSION IF NOT EXISTS postgis; CREATE EXTENSION IF NOT EXISTS postgis_raster; CREATE EXTENSION IF NOT EXISTS unaccent; CREATE EXTENSION IF NOT EXISTS pgcrypto;' || exit 3

server_env() {
  exec env -i PATH=/usr/bin:/bin HOME="$HOME" \
    ASPNETCORE_URLS="http://127.0.0.1:$PORT" ASPNETCORE_ENVIRONMENT=Test \
    ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=$PGPORT;Database=honua_test;Username=test;Password=test" \
    ConnectionStrings__honua="Host=127.0.0.1;Port=$PGPORT;Database=honua_test;Username=test;Password=test" \
    HONUA_DEV_AUTH=true HONUA_DEV_AUTH_ALLOW_BYPASS=true HONUA_ADMIN_PASSWORD='BenchAdmin123!' \
    HONUA_REGISTER_TEST_INFRASTRUCTURE=true ASPNETCORE_FORWARDEDHEADERS_ENABLED=false \
    Licensing__DevGrantEdition=Pro Cache__Enabled=false RateLimiting__Enabled=false \
    Security__ConnectionEncryption__MasterKey='test-master-key-that-is-at-least-32-characters-long-for-security' \
    Security__ConnectionEncryption__Salt='dGVzdC1zYWx0LWZvci1lbmNyeXB0aW9uLXRlc3RpbmctcHVycG9zZXM=' \
    Database__QueryCache__EnableAutomaticCaching=false \
    Logging__LogLevel__Default=Warning Serilog__MinimumLevel__Default=Warning \
    "$@"
}

# start_server <dir> <logfile>: sets SPID and COLD_MS (exec -> first "Ready" from /healthz/ready)
start_server() {
  local dir=$1 logf=$2 t0 t1 body
  t0=$(date +%s%N)
  (cd "$dir" && server_env taskset -c "$SERVER_CPUS" ./Honua.Server) >"$logf" 2>&1 &   # function execs: $! is the server
  SPID=$!
  COLD_MS=
  for _ in $(seq 1 6000); do
    body=$(curl -s --max-time 1 "http://127.0.0.1:$PORT/healthz/ready" 2>/dev/null)
    if [ "$body" = Ready ]; then t1=$(date +%s%N); COLD_MS=$(( (t1 - t0) / 1000000 )); return 0; fi
    kill -0 "$SPID" 2>/dev/null || { log "server exited; tail:"; tail -20 "$logf" >&2; return 1; }
    sleep 0.01
  done
  return 1
}
stop_server() {
  kill "$SPID" 2>/dev/null; wait "$SPID" 2>/dev/null; SPID=
  for _ in $(seq 1 100); do [ -z "$(port_pids)" ] && break; sleep 0.1; done
  local p; for p in $(port_pids); do kill "$p" 2>/dev/null; done; sleep 0.5
  # keep only a tail of each server log; full logs are large
  for f in "$LOGS"/*.log; do [ -f "$f" ] && tail -c 200000 "$f" > "$f.tail" && rm -f "$f"; done
}
rss_kb() { awk '/^VmRSS/{print $2}' "/proc/$1/status"; }
metric() { # sum of a Prometheus metric family (all label sets)
  curl -s -H "$KEY" "http://127.0.0.1:$PORT/metrics" | awk -v m="$1" 'index($1, m"{")==1 || $1==m {s+=$2} END {printf "%.0f\n", s}'
}
metricf() { curl -s -H "$KEY" "http://127.0.0.1:$PORT/metrics" | awk -v m="$1" 'index($1, m"{")==1 || $1==m {s+=$2} END {printf "%.6f\n", s}'; }

# Migrate with the first build, then seed.
first_dir=${BUILDS[0]#*=}
start_server "$first_dir" "$LOGS/migrate.log" || { log "migration boot failed"; exit 4; }
log "migrated in ${COLD_MS}ms"
stop_server
docker cp "$HERE/bench-seed.sql" "$PG:/tmp/bench-seed.sql"
docker exec "$PG" psql -v ON_ERROR_STOP=1 -U test -d honua_test -qf /tmp/bench-seed.sql >/dev/null || { log "seed failed"; exit 4; }
docker exec "$PG" psql -U test -d honua_test -Atc "select count(*) from features where layer_id=1000" >&2

# Discover scenario URLs once.
start_server "$first_dir" "$LOGS/discover.log" || exit 4
B="http://127.0.0.1:$PORT"
curl -s -H "$KEY" "$B/metrics" | grep -E '^(dotnet_gc|process_runtime_dotnet_gc)' | cut -c1-120 | sort -u | head -30 > "$OUT/metric-names.txt"
OGC_ID=$(curl -s "$B/ogc/features/collections?f=json" | python3 -c 'import json,sys; d=json.load(sys.stdin); print(next((c["id"] for c in d.get("collections",[]) if "1000" in c["id"] or "cng" in c["id"]), d["collections"][0]["id"] if d.get("collections") else ""))' 2>/dev/null)
log "ogc collection: ${OGC_ID:-none}"
declare -A URL
URL[gs_query]="$B/rest/services/cng/FeatureServer/1000/query?where=1%3D1&outFields=*&f=json&resultRecordCount=1000&returnGeometry=true"
URL[ogc_items]="$B/ogc/features/collections/${OGC_ID}/items?limit=1000&f=json"
URL[vt_tile]="$B/rest/services/cng/VectorTileServer/tile/3/3/4.pbf"
for s in "${!URL[@]}"; do
  code=$(curl -s -o "$OUT/probe-$s.bin" -w '%{http_code} %{size_download}' -H "$KEY" "${URL[$s]}")
  log "probe $s -> $code"; echo "$s ${URL[$s]} $code" >> "$OUT/urls.txt"
done
stop_server

printf 'round\tbuild\tscenario\tcold_ms\tidle_rss_kb\trps\tp50_ms\tp99_ms\tok\terr\talloc_bytes_per_req\tgc_pause_ms\tgc_count\tbytes_per_resp\tsanity\n' > "$OUT/results.tsv"
for r in $(seq 1 "$ROUNDS"); do
  order=("${BUILDS[@]}"); if (( r % 2 == 0 )); then order=($(printf '%s\n' "${BUILDS[@]}" | tac)); fi
  for b in "${order[@]}"; do
    label=${b%%=*}; dir=${b#*=}
    start_server "$dir" "$LOGS/server-$label-$r.log" || { log "boot failed $label r$r"; continue; }
    cold=$COLD_MS; sleep 15; idle=$(rss_kb "$SPID")
    printf '%s\t%s\t%s\t%s\t%s\t\t\t\t\t\t\t\t\n' "$r" "$label" boot "$cold" "$idle" >> "$OUT/results.tsv"
    for s in gs_query ogc_items vt_tile; do
      taskset -c "$LOAD_CPUS" "$OHA" --no-tui -z "$WARMUP" -c "$CONC" -H "$KEY" "${URL[$s]}" >/dev/null 2>&1
      a0=$(metric dotnet_gc_heap_total_allocated_bytes_total); p0=$(metricf dotnet_gc_pause_time_seconds_total); g0=$(metric dotnet_gc_collections_total)
      taskset -c "$LOAD_CPUS" "$OHA" --no-tui --output-format json -z "$DURATION" -c "$CONC" -H "$KEY" "${URL[$s]}" > "$OUT/oha-$label-$r-$s.json" 2>/dev/null
      a1=$(metric dotnet_gc_heap_total_allocated_bytes_total); p1=$(metricf dotnet_gc_pause_time_seconds_total); g1=$(metric dotnet_gc_collections_total)
      python3 -I - "$OUT/oha-$label-$r-$s.json" "$r" "$label" "$s" "$a0" "$a1" "$p0" "$p1" "$g0" "$g1" >> "$OUT/results.tsv" <<'PY'
import json, sys
f, r, label, s, a0, a1, p0, p1, g0, g1 = sys.argv[1:]
d = json.load(open(f)); sm = d["summary"]; lp = d.get("latencyPercentiles", {})
codes = d.get("statusCodeDistribution", {})
ok = sum(v for k, v in codes.items() if k.startswith("2")); err = sum(codes.values()) - ok + sum(d.get("errorDistribution", {}).values())
alloc = (float(a1) - float(a0)) / ok if ok else 0
print("\t".join(map(str, [r, label, s, "", "", round(sm["requestsPerSec"], 1),
      round(lp.get("p50", 0) * 1000, 2), round(lp.get("p99", 0) * 1000, 2), ok, err,
      round(alloc), round((float(p1) - float(p0)) * 1000, 1), int(float(g1) - float(g0)),
      round(sm.get("sizePerRequest") or 0),
      "OK" if ok and ok >= 0.99 * sum(codes.values()) and (sm.get("sizePerRequest") or 0) > 20000 else "BAD"])))
PY
    done
    printf '%s\t%s\t%s\t\t%s\t\t\t\t\t\t\t\t\n' "$r" "$label" after_load "$(rss_kb "$SPID")" >> "$OUT/results.tsv"
    stop_server
    log "round $r $label done (cold ${cold}ms, idle ${idle}kB)"
  done
done
log "bench complete"
