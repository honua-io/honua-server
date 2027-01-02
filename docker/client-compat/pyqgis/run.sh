#!/usr/bin/env bash
# Runs the PyQGIS client compatibility suite against a running honua service
# and copies the generated .cert.json envelopes into /output.
set -euo pipefail

: "${HONUA_BASE_URL:=http://honua:5000}"
: "${HONUA_PYQGIS_SERVICE_ID:=test_service}"
: "${HONUA_PYQGIS_COLLECTION_ID:=0}"
: "${HONUA_ADMIN_API_KEY:=ClientCompatAdmin123!}"

cd /workspace

for attempt in 1 2 3 4 5 6 7 8; do
    if curl -fsS "${HONUA_BASE_URL}/healthz/live" >/dev/null 2>&1; then
        break
    fi
    sleep 5
done

mkdir -p /output

# tests/python/pyqgis/conftest.py honors HONUA_PYQGIS_OUTPUT_DIR and writes
# .cert.json envelopes there directly, so the lane never needs to write into
# the read-only tests/ bind mount.
export HONUA_PYQGIS_BASE_URL="${HONUA_BASE_URL}"
export HONUA_PYQGIS_SERVICE_ID
export HONUA_PYQGIS_COLLECTION_ID
export HONUA_ADMIN_API_KEY
export HONUA_PYQGIS_REQUIRE_WFS=1
export HONUA_PYQGIS_OUTPUT_DIR=/output
export QT_QPA_PLATFORM=offscreen

python3 -m pytest -c /dev/null --rootdir=. --confcutdir=tests/python/unit \
    -p no:cacheprovider tests/python/unit/test_pyqgis_evidence_output.py -q

status=0
xvfb-run -a pytest tests/python/pyqgis \
    -m pyqgis \
    --tb=short \
    -v \
    || status=$?

echo "PyQGIS lane complete (pytest exit ${status}); output written to /output."
exit "${status}"
