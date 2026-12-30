#!/usr/bin/env bash
# Runs the R sf/ows4R certification suite against the Compose honua service and
# writes one .cert.json envelope per protocol (ogc-features, wfs) into /output
# for the baseline-diff step.
#
# Mounts docker/client-compat/compose.yml must provide for this lane:
#   ../../docker/client-compat/r-sf:/workspace/docker/client-compat/r-sf:ro
#   ../../tests:/workspace/tests:ro     seed/config inputs for receipt digests
#   ../../artifacts/client-interop/r-sf:/output               envelope output directory
set -uo pipefail

: "${HONUA_BASE_URL:=http://honua:5000}"
: "${HONUA_R_SF_SERVICE_ID:=test_service}"
: "${HONUA_R_SF_COLLECTION_ID:=0}"

cd /workspace

# The compose healthcheck already orders this lane after honua is healthy; a
# few belt-and-braces retries cover slow first-boots.
for attempt in 1 2 3 4 5 6 7 8; do
    if curl -fsS "${HONUA_BASE_URL}/healthz/live" >/dev/null 2>&1; then
        break
    fi
    sleep 5
done

mkdir -p /output

# The suite and receipt inputs are read-only; envelopes belong in /output.
export HONUA_R_SF_BASE_URL="${HONUA_BASE_URL}"
export HONUA_R_SF_OUTPUT_DIR=/output
export HONUA_R_SF_SERVICE_ID
export HONUA_R_SF_COLLECTION_ID
export HONUA_R_CERT_DIR=/workspace/docker/client-compat/r-sf/certification

# The driver traps every case individually and always writes both envelopes,
# including when cases fail; its exit status is returned after the listing.
status=0
Rscript /workspace/docker/client-compat/r-sf/certification/run_sf_lane.R || status=$?
Rscript /workspace/docker/client-compat/r-sf/certification/test_admin_credentials.R || status=1

echo "R sf/ows4R lane complete (exit ${status}); output written to /output."
ls -1 /output
exit "${status}"
