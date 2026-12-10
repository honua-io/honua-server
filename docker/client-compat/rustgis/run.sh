#!/usr/bin/env bash
# Runs the RustGIS client journeys against the Compose `honua` service and writes one
# .cert.json envelope per protocol into /output.
#
# The script never aborts before pytest finishes: the lane conftest writes the
# envelopes at session teardown, and failures are carried in them. The pytest exit
# status is returned last.
set -uo pipefail

: "${HONUA_BASE_URL:=http://honua:5000}"

cd /workspace

for attempt in 1 2 3 4 5 6 7 8; do
    if curl -fsS "${HONUA_BASE_URL}/healthz/live" >/dev/null 2>&1; then
        break
    fi
    sleep 5
done

mkdir -p /output

export HONUA_RUSTGIS_BASE_URL="${HONUA_BASE_URL}"
export HONUA_RUSTGIS_OUTPUT_DIR=/output
export HONUA_RUSTGIS_SERVER_COMMIT="${HONUA_RUSTGIS_SERVER_COMMIT:-${HONUA_SERVER_COMMIT:-${GITHUB_SHA:-}}}"
if [[ -z "${HONUA_RUSTGIS_SERVER_COMMIT}" ]]; then
    unset HONUA_RUSTGIS_SERVER_COMMIT
    echo "note: HONUA_RUSTGIS_SERVER_COMMIT is unset; the envelope will record server_commit=unknown."
fi

# --confcutdir keeps the shared integration-suite conftest (testcontainers, psycopg)
# out of collection; tests/python/shared is imported as a normal package.
pytest tests/python/rustgis_client \
    --confcutdir=tests/python/rustgis_client \
    --override-ini="addopts=" \
    -v \
    --tb=short
status=$?

echo "RustGIS lane complete (pytest exit ${status}); envelopes written to /output:"
ls -la /output || true

exit "${status}"
