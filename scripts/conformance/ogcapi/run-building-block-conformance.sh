#!/usr/bin/env bash
# Run every vendored OGC API building-block validator against one exact server
# image. This lane is separate from the official ETS runs because CQL2, MVT,
# TMS 2.0, and Maps do not all have an official CITE suite.

set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$HERE/../../.." && pwd)"
COMPOSE_FILE="$REPO_ROOT/docker/cite/ogc-api-features/compose.yml"
if [[ -n "${HONUA_CONFORMANCE_SERVER_PORT:-}" ]]; then
    export HONUA_CITE_FEATURES_SERVER_PORT="$HONUA_CONFORMANCE_SERVER_PORT"
fi
source "$REPO_ROOT/scripts/ci/lib/isolate-test-compose.sh"
honua_isolate_test_compose "$COMPOSE_FILE"
COMPOSE_PROJECT_NAME="${COMPOSE_PROJECT_NAME:-honua-ogcapi-building-blocks}"
SERVER_IMAGE="${HONUA_CONFORMANCE_SERVER_IMAGE:-honua-server:latest}"
SOURCE_SHA="${HONUA_CONFORMANCE_SOURCE_SHA:-$(git -C "$REPO_ROOT" rev-parse HEAD)}"
SERVER_PORT="${HONUA_CONFORMANCE_SERVER_PORT:-$HONUA_CITE_FEATURES_SERVER_PORT}"
BASE_URL="${HONUA_BASE_URL:-http://127.0.0.1:${SERVER_PORT}}"
RESULTS_DIR="${HONUA_CONFORMANCE_RESULTS_DIR:-ogcapi-conformance-results}"
COLLECTION_ID="${HONUA_CONFORMANCE_COLLECTION_ID:-}"
# The throwaway server's own password, from its Compose file.
CONFORMANCE_ADMIN_KEY="$(sed -n 's/^ *- HONUA_ADMIN_PASSWORD=//p' "$(dirname "${BASH_SOURCE[0]}")/../../../docker/cite/ogc-api-features/compose.yml")"
VALIDATORS_CSV="${HONUA_CONFORMANCE_VALIDATORS:-cql2,mvt,maps,schemathesis}"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --validator)
            VALIDATORS_CSV="$2"
            shift 2
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

IFS=',' read -r -a SELECTED_VALIDATORS <<< "$VALIDATORS_CSV"
if [[ "${#SELECTED_VALIDATORS[@]}" -eq 0 ]]; then
    echo "HONUA_CONFORMANCE_VALIDATORS must list at least one validator" >&2
    exit 2
fi
for validator in "${SELECTED_VALIDATORS[@]}"; do
    case "$validator" in
        cql2|mvt|maps|schemathesis) ;;
        *)
            echo "Unknown OGC API building-block validator: $validator" >&2
            exit 2
            ;;
    esac
done

export COMPOSE_PROJECT_NAME
export HONUA_CITE_FEATURES_SERVER_PORT="$SERVER_PORT"
export HONUA_CITE_SERVER_IMAGE="$SERVER_IMAGE"
# The analytics operations of OGC API Features need the Pro edition, as the Maps, EDR and Processes suites do.
export HONUA_CITE_DEV_GRANT_EDITION=Pro

# Create the artifact directory before any prerequisite check so a setup
# failure still leaves a stable artifact target for the always-run upload step.
mkdir -p "$RESULTS_DIR"

if [[ ! "$SOURCE_SHA" =~ ^[0-9a-f]{40}$ ]]; then
    echo "HONUA_CONFORMANCE_SOURCE_SHA must be a full 40-character SHA" >&2
    exit 2
fi

if ! command -v docker >/dev/null 2>&1 || ! docker compose version >/dev/null 2>&1; then
    echo "Docker Compose is required" >&2
    exit 2
fi

if ! docker image inspect "$SERVER_IMAGE" >/dev/null 2>&1; then
    echo "candidate image is not available locally: $SERVER_IMAGE" >&2
    exit 2
fi

IMAGE_REVISION="$(docker image inspect "$SERVER_IMAGE" --format '{{ index .Config.Labels "org.opencontainers.image.revision" }}')"
if [[ "$IMAGE_REVISION" != "$SOURCE_SHA" ]]; then
    echo "candidate image revision '$IMAGE_REVISION' does not match source '$SOURCE_SHA'" >&2
    exit 1
fi

rm -f "$RESULTS_DIR"/candidate.json "$RESULTS_DIR"/conformance.json \
    "$RESULTS_DIR"/validator-status.tsv "$RESULTS_DIR"/summary.md \
    "$RESULTS_DIR"/*.log

compose() {
    docker compose -f "$COMPOSE_FILE" "$@"
}

cleanup() {
    compose down --remove-orphans --volumes >/dev/null 2>&1 || true
}
trap cleanup EXIT

wait_for_service() {
    local service="$1"
    local timeout_seconds="${2:-300}"
    local started elapsed status
    started="$(date +%s)"
    while true; do
        status="$(compose ps --format '{{.Service}} {{.State}} {{.Health}}' "$service" 2>/dev/null || true)"
        if [[ "$status" == *" healthy"* ]]; then
            return 0
        fi
        if [[ "$status" == *"exited"* || "$status" == *"restarting"* ]]; then
            echo "${service} did not become healthy: ${status}" >&2
            compose logs --tail=100 "$service" >&2 || true
            return 1
        fi
        elapsed=$(( $(date +%s) - started ))
        if (( elapsed >= timeout_seconds )); then
            echo "timed out waiting for ${service} (${elapsed}s)" >&2
            compose logs --tail=100 "$service" >&2 || true
            return 1
        fi
        sleep 5
    done
}

wait_for_endpoint() {
    local url="$1"
    local timeout_seconds="${2:-120}"
    local started elapsed
    started="$(date +%s)"
    while true; do
        if curl --silent --show-error --fail --max-time 10 "$url" >/dev/null 2>&1; then
            return 0
        fi
        elapsed=$(( $(date +%s) - started ))
        if (( elapsed >= timeout_seconds )); then
            echo "timed out waiting for ${url}" >&2
            compose logs --tail=100 honua-server >&2 || true
            return 1
        fi
        sleep 5
    done
}

echo "== OGC API building-block conformance =="
echo "candidate source: $SOURCE_SHA"
echo "candidate image:  $SERVER_IMAGE"
echo "image revision:   $IMAGE_REVISION"

compose down --remove-orphans --volumes >/dev/null 2>&1 || true
compose up -d postgres
wait_for_service postgres 180

postgres_container="$(compose ps -q postgres)"
if [[ -z "$postgres_container" ]]; then
    echo "Postgres container was not created" >&2
    exit 1
fi
# Extensions come before the first server start: they add the raster migrations, which the server refuses to
# add to a database that is already in use. The PostGIS image has no H3 extension, and its Debian
# release is only in the archive of the package repository.
docker exec "$postgres_container" bash -c '
    sed -i "s#http://apt.postgresql.org#https://apt-archive.postgresql.org#" /etc/apt/sources.list.d/pgdg.list
    apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends postgresql-16-h3
' >/dev/null
docker exec "$postgres_container" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite \
    -c 'CREATE EXTENSION h3_postgis CASCADE' >/dev/null

# Start once for migrations, then seed the same database before the server
# caches the catalog. The seed is the existing deterministic Features CITE
# fixture, shared by the CQL2 and tile validators.
compose up -d honua-server
wait_for_service honua-server 300
compose stop honua-server

for seed in docker/cite/ogc-api-features/seed.sql scripts/conformance/ogcapi/building-blocks-seed.sql; do
    docker exec -i "$postgres_container" psql -v ON_ERROR_STOP=1 -U postgres -d honua_cite <"$REPO_ROOT/$seed" >/dev/null
done

compose up -d honua-server
wait_for_service honua-server 300
wait_for_endpoint "$BASE_URL/ogc/features/conformance"
wait_for_endpoint "$BASE_URL/ogc/features/collections"

curl --silent --show-error --fail "$BASE_URL/ogc/features/collections" \
    > "$RESULTS_DIR/collections.json"
if [[ -z "$COLLECTION_ID" ]]; then
    COLLECTION_ID="$(python3 - "$RESULTS_DIR/collections.json" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="utf-8") as stream:
    collections = json.load(stream).get("collections", [])
if not collections or not isinstance(collections[0].get("id"), str):
    raise SystemExit("the candidate returned no usable OGC Features collection")
print(collections[0]["id"])
PY
)"
fi
if [[ -z "$COLLECTION_ID" ]]; then
    echo "candidate collection ID is empty" >&2
    exit 1
fi

curl --silent --show-error --fail "$BASE_URL/ogc/features/conformance" \
    > "$RESULTS_DIR/conformance.json"
cat > "$RESULTS_DIR/candidate.json" <<EOF
{
  "sourceSha": "$SOURCE_SHA",
  "image": "$SERVER_IMAGE",
  "imageRevision": "$IMAGE_REVISION",
  "baseUrl": "$BASE_URL",
  "collectionId": "$COLLECTION_ID"
}
EOF

# Keep the declaration boundary executable: these discovery classes are required
# by GDAL and QGIS and proven by live building-block behaviour and seeded tests.
# This lane is not a complete ETS-equivalent class certification. Part 2 CRS
# also has the complete ETS class in cite-evidence-report.yml. Exact equality
# rejects unevidenced optional classes. OgcFeaturesTransactionTests exercises
# create, replace, update, delete, and conditional writes;
# OgcFeaturesCql2SpatialClassTests and the cql2 validator's spatial-class checks
# exercise every function and literal type of the three spatial classes;
# OgcFeaturesEnhancementsTests asserts the same declaration boundary.
python3 - "$RESULTS_DIR/conformance.json" <<'PY'
import json
import sys

expected = {
    "http://www.opengis.net/spec/ogcapi-features-2/1.0/conf/crs",
    "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/queryables",
    "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/filter",
    "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/features-filter",
    "http://www.opengis.net/spec/cql2/1.0/conf/basic-cql2",
    "http://www.opengis.net/spec/cql2/1.0/conf/cql2-text",
    "http://www.opengis.net/spec/cql2/1.0/conf/cql2-json",
    "http://www.opengis.net/spec/cql2/1.0/conf/basic-spatial-functions",
    "http://www.opengis.net/spec/cql2/1.0/conf/basic-spatial-functions-plus",
    "http://www.opengis.net/spec/cql2/1.0/conf/spatial-functions",
    "http://www.opengis.net/spec/ogcapi-features-4/1.0/conf/create-replace-delete",
    "http://www.opengis.net/spec/ogcapi-features-4/1.0/conf/update",
}
target_prefixes = (
    "http://www.opengis.net/spec/ogcapi-features-2/",
    "http://www.opengis.net/spec/ogcapi-features-3/",
    "http://www.opengis.net/spec/ogcapi-features-4/",
    "http://www.opengis.net/spec/cql2/1.0/conf/",
)

with open(sys.argv[1], encoding="utf-8") as stream:
    declaration = json.load(stream)
actual = {
    value
    for value in declaration.get("conformsTo", [])
    if isinstance(value, str) and value.startswith(target_prefixes)
}
if actual != expected:
    print("targeted Features/CQL2 declaration does not match the evidenced set", file=sys.stderr)
    print(f"  missing: {sorted(expected - actual)}", file=sys.stderr)
    print(f"  extra:   {sorted(actual - expected)}", file=sys.stderr)
    raise SystemExit(1)
print(f"declaration boundary valid ({len(actual)} evidenced Part 2/3/4/CQL2 classes)")
PY

run_validator() {
    local name="$1"
    shift
    local log_file="$RESULTS_DIR/${name}.log"
    local exit_code
    echo "-- ${name} --"
    set +e
    "$@" >"$log_file" 2>&1
    exit_code=$?
    set -e
    printf '%s\t%s\n' "$name" "$exit_code" >> "$RESULTS_DIR/validator-status.tsv"
    cat "$log_file"
    if (( exit_code != 0 )); then
        echo "${name} failed with exit code ${exit_code}" >&2
    fi
    return 0
}

: > "$RESULTS_DIR/validator-status.tsv"
for validator in "${SELECTED_VALIDATORS[@]}"; do
    case "$validator" in
        cql2)
            run_validator cql2 \
                python3 "$HERE/cql2_validator.py" \
                --base-url "$BASE_URL" --collection "$COLLECTION_ID" --geom-field shape --category-field category
            ;;
        mvt)
            run_validator mvt \
                node "$HERE/mvt_validator.mjs" --base-url "$BASE_URL" --collection "$COLLECTION_ID"
            ;;
        maps)
            run_validator maps \
                node "$HERE/maps_validator.mjs" --base-url "$BASE_URL" --collection "$COLLECTION_ID"
            ;;
        schemathesis)
            HONUA_API_KEY="$CONFORMANCE_ADMIN_KEY" SCHEMATHESIS_REPORT_DIR="$RESULTS_DIR/schemathesis" run_validator schemathesis \
                bash "$HERE/run-schemathesis.sh" --base-url "$BASE_URL" --collection "$COLLECTION_ID" --max-examples "${SCHEMATHESIS_MAX_EXAMPLES:-15}"
            ;;
    esac
done

overall_status=0
# Executable scripts disallow ANSI-C quoting under the merge-authority guard.
while IFS="$(printf '\t')" read -r name exit_code; do
    if [[ "$exit_code" != "0" ]]; then
        overall_status=1
    fi
done < "$RESULTS_DIR/validator-status.tsv"

if [[ "$VALIDATORS_CSV" == "cql2,mvt,maps,schemathesis" ]]; then
    VALIDATOR_SCOPE_NOTE="The lane runs the complete existing validator set."
else
    VALIDATOR_SCOPE_NOTE="The lane ran the selected validator subset: \`${VALIDATORS_CSV}\`."
fi

cat > "$RESULTS_DIR/summary.md" <<EOF
# OGC API building-block conformance

- Candidate source SHA: \`$SOURCE_SHA\`
- Candidate image: \`$SERVER_IMAGE\`
- Image revision label: \`$IMAGE_REVISION\`
- Features conformance declaration: \`conformance.json\`

## Validators

| Validator | Exit code |
| --- | ---: |
$(sed -e 's/^/| `/; s/\t/` | /; s/$/ |/' "$RESULTS_DIR/validator-status.tsv")

${VALIDATOR_SCOPE_NOTE} A validator failure is
blocking; no selected validator is treated as optional or skipped.
EOF

if (( overall_status != 0 )); then
    echo "OGC API building-block conformance FAILED"
    exit "$overall_status"
fi
echo "OGC API building-block conformance PASSED"
