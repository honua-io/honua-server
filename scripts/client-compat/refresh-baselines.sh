#!/usr/bin/env bash
# Re-runs the docker/client-compat matrix and overwrites tests/baselines/client-compat
# with the resulting envelopes. Intended for scheduled baseline-refresh PRs;
# do NOT run in regular CI.
#
# Usage:
#   ./scripts/client-compat/refresh-baselines.sh           # all lanes
#   ./scripts/client-compat/refresh-baselines.sh cesium    # one lane
#   ./scripts/client-compat/refresh-baselines.sh gdal cesium  # subset
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
COMPOSE_FILE="${ROOT_DIR}/docker/client-compat/compose.yml"
OUTPUT_DIR="${ROOT_DIR}/artifacts/client-interop"
BASELINE_DIR="${ROOT_DIR}/tests/baselines/client-compat"
SERVER_COMMIT="$(git -C "$ROOT_DIR" rev-parse HEAD)"
export HONUA_SERVER_COMMIT="$SERVER_COMMIT"

# Derive the lane list from docker/client-compat/lanes.json.
mapfile -t DEFAULT_LANES < <(
    python3 -c 'import json, sys; print("\n".join(json.loads(sys.stdin.read())))' \
        < <(python3 "${ROOT_DIR}/scripts/client-compat/client_lanes.py" matrix)
)
if (( ${#DEFAULT_LANES[@]} == 0 )); then
    echo "::error::No client-compat matrix lanes found in docker/client-compat/lanes.json." >&2
    exit 1
fi
ALLOWED_LANES=("${DEFAULT_LANES[@]}")

if (( $# == 0 )); then
    LANES=("${DEFAULT_LANES[@]}")
else
    LANES=("$@")
fi

# Reject typos so we don't silently no-op a lane refresh request.
for lane in "${LANES[@]}"; do
    found=0
    for allowed in "${ALLOWED_LANES[@]}"; do
        if [[ "$lane" == "$allowed" ]]; then
            found=1
            break
        fi
    done
    if (( found == 0 )); then
        echo "::error::Unknown lane '$lane'. Allowed: ${ALLOWED_LANES[*]}" >&2
        exit 2
    fi
done

cd "$ROOT_DIR"

echo "Refreshing client-compat baselines via docker compose..."
echo "  Lanes: ${LANES[*]}"
echo "  Server commit: ${SERVER_COMMIT}"
rm -rf "$OUTPUT_DIR"
mkdir -p "$OUTPUT_DIR"

# Run lanes one at a time with `run`, which starts each lane once honua and the
# seed report healthy. `up --abort-on-container-exit` would stop the stack when
# the first container exits, before every lane has written its evidence.
for lane in "${LANES[@]}"; do
    echo
    echo "===> Refreshing lane: $lane"
    docker compose -f "$COMPOSE_FILE" \
        --profile "$lane" \
        build seed honua "$lane"
    if docker compose -f "$COMPOSE_FILE" \
            --profile "$lane" \
            run --rm \
            "$lane"; then
        echo "lane $lane: ok"
    else
        echo "::warning::lane $lane exited non-zero; any evidence it managed to write will still be copied to baselines."
    fi
    docker compose -f "$COMPOSE_FILE" down --remove-orphans
done

mkdir -p "$BASELINE_DIR"

shopt -s nullglob
for envelope in "$OUTPUT_DIR"/**/*.cert.json; do
    lane_dir="$(basename "$(dirname "$envelope")")"
    target_dir="$BASELINE_DIR/$lane_dir"
    mkdir -p "$target_dir"
    # Drop run_id-prefixed filenames so the baseline is stable.
    name="$(basename "$envelope")"
    stripped="${name#*-}"
    cp "$envelope" "$target_dir/$stripped"
done

echo
echo "Baseline directory now contains:"
find "$BASELINE_DIR" -name '*.cert.json' -printf '  %p\n'
echo
echo "Review the diff and open a baseline-bump PR if accepted."
