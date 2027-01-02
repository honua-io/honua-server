#!/usr/bin/env bash
# Evidence generation on manual dispatch or RC builds does not refresh the
# hand-maintained docs/cite-status.md summary. Fail when that summary is stale.
#
# Usage: scripts/ci/check-cite-status-freshness.sh [path-to-cite-status.md]
#
# Env:
#   CITE_STATUS_FRESHNESS_DAYS — staleness threshold in days (default: 14).
#
# Exit codes:
#   0 — snapshot has a valid, non-future "Last reviewed" date within the threshold.
#   1 — file is missing, "Last reviewed" date is missing, invalid, or in the
#       future, or snapshot is older than the threshold.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

cite_status_path="${1:-${REPO_ROOT}/docs/cite-status.md}"
threshold_days="${CITE_STATUS_FRESHNESS_DAYS:-14}"

if [[ ! -f "${cite_status_path}" ]]; then
  echo "::error::CITE status file not found: ${cite_status_path}" >&2
  exit 1
fi

last_reviewed="$(grep -m1 -oE 'Last reviewed:[[:space:]]*[0-9]{4}-[0-9]{2}-[0-9]{2}' "${cite_status_path}" \
  | grep -oE '[0-9]{4}-[0-9]{2}-[0-9]{2}' || true)"

if [[ -z "${last_reviewed}" ]]; then
  echo "::error::Could not find a 'Last reviewed: YYYY-MM-DD' line in ${cite_status_path}." >&2
  exit 1
fi

last_reviewed_epoch="$(date -u -d "${last_reviewed}" +%s 2>/dev/null || true)"
if [[ -z "${last_reviewed_epoch}" ]]; then
  echo "::error::Could not parse 'Last reviewed' date '${last_reviewed}' in ${cite_status_path}." >&2
  exit 1
fi

now_epoch="$(date -u +%s)"
if (( last_reviewed_epoch > now_epoch )); then
  echo "::error::CITE status 'Last reviewed' date (${last_reviewed}) is in the future." >&2
  exit 1
fi

age_days=$(( (now_epoch - last_reviewed_epoch) / 86400 ))

echo "CITE status last reviewed: ${last_reviewed} (${age_days} day(s) ago; threshold ${threshold_days} day(s))"

if (( age_days > threshold_days )); then
  echo "::error::docs/cite-status.md was last reviewed ${age_days} day(s) ago (${last_reviewed}), exceeding the ${threshold_days}-day freshness threshold. Update the snapshot from the latest CITE Evidence Report run (honua-server#2944)." >&2
  exit 1
fi

echo "CITE status freshness OK."
