#!/usr/bin/env bash
# Runs the pinned Fraunhofer FROST-Client 0.46 SensorThings interop lane
# against Honua /sta/v1.1 and writes a client-interop-cert-v1 .cert.json envelope
# into /output.
set -uo pipefail

: "${HONUA_BASE_URL:=http://honua:5000}"
: "${HONUA_FROST_OUTPUT_DIR:=/output}"

for attempt in 1 2 3 4 5 6 7 8; do
    if curl -fsS "${HONUA_BASE_URL}/healthz/live" >/dev/null 2>&1; then
        break
    fi
    sleep 5
done

mkdir -p "${HONUA_FROST_OUTPUT_DIR}"

export HONUA_BASE_URL
export HONUA_FROST_OUTPUT_DIR
export HONUA_FROST_SERVER_COMMIT="${HONUA_FROST_SERVER_COMMIT:-${HONUA_SERVER_COMMIT:-${GITHUB_SHA:-}}}"

status=0
java -jar /opt/frost/frost-client-lane.jar || status=$?

echo "FROST-Client 0.46 lane complete (exit ${status}); output written to ${HONUA_FROST_OUTPUT_DIR}."
exit "${status}"
