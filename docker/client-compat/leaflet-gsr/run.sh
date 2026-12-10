#!/usr/bin/env bash
# Runs the Leaflet GSR plugin Playwright suite against the compose honua service,
# copies its .cert.json envelopes and the rendered screenshots into /output, and
# exits with the suite's status after the evidence is on disk. The admin_sample
# service the query and identify specs read is seeded here, in this lane's own
# database: its layer ids overlap the shared fixture's portal tiers, so it stays
# out of the frozen client seed every lane shares.
set -uo pipefail

: "${HONUA_BASE_URL:=http://honua:5000}"

cd /workspace/tests/js-browser

for attempt in 1 2 3 4 5 6 7 8; do
    if curl -fsS "${HONUA_BASE_URL}/healthz/live" >/dev/null 2>&1; then
        break
    fi
    sleep 5
done

bash /workspace/tests/seed/apply-yaml-seed.sh /workspace/tests/seed/admin-sample-feature-server.yaml || exit 1

mkdir -p /output
npm ci --no-audit --no-fund
npx playwright test
status=$?

shopt -s nullglob
for f in evidence/*.cert.json; do
    cp "$f" /output/
done
if [[ -d test-results ]]; then
    cp -r test-results /output/playwright-results
fi

echo "Leaflet GSR lane complete (playwright exit ${status}); output written to /output."
exit "${status}"
