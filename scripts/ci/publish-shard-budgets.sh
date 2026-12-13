#!/usr/bin/env bash
# Called by .github/workflows/shard-timeout-budgets.yml after `shard-timing-plan.py budgets --write`
# re-based .github/ci-shards.json on a trunk checkout. Like publish-generated-files.sh it never writes
# trunk: a change is committed on a new automation branch per run and lands through an ordinary PR,
# which replaces any older shard-budget PR. Nothing is force-pushed.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."

prefix='automation/shard-timeout-budgets-'
title='ci: re-base shard timeout budgets from measured p90'
config='.github/ci-shards.json'
repo="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required to address the REST pulls API}"
: "${GH_TOKEN:?MERGE_TRAIN_TOKEN is required to publish a PR and trigger its admission checks}"
run_id="${GITHUB_RUN_ID:?GITHUB_RUN_ID names the automation branch}"

superseded="$(gh api --paginate "repos/${repo}/pulls?state=open&base=trunk&per_page=100" \
  --jq ".[] | select(.head.ref | startswith(\"${prefix}\")) | \"\(.number) \(.head.ref)\"")"

close_superseded() {
  local number ref
  while read -r number ref; do
    [[ -n "${number}" ]] || continue
    gh api --method PATCH "repos/${repo}/pulls/${number}" -f state=closed --silent
    gh api --method DELETE "repos/${repo}/git/refs/heads/${ref}" --silent || true
    echo "Closed superseded shard-budget PR #${number}."
  done <<<"${superseded}"
}

if git diff --quiet HEAD -- "${config}"; then
  echo 'Shard timeout budgets already match the measured p90; nothing to publish.'
  close_superseded
  exit 0
fi

git diff --stat HEAD -- "${config}"
git add -- "${config}"
git -c user.name='Mike McDougall' -c user.email='mike@honua.io' commit -q -m "${title}"
git -c credential.helper= -c 'credential.helper=!gh auth git-credential' \
  push origin "HEAD:refs/heads/automation/shard-timeout-budgets-${run_id}"

body='Weekly re-base of server shard timeouts from the last week of CI full runs on trunk: per shard, `p90_test_minutes` from its passing timing receipts, an inner cap of max(`min_test_timeout_minutes`, `p90_timeout_multiplier` x p90) and an outer cap `min_job_overhead_minutes` above it (`shard_budget_policy` in .github/ci-shards.json). Shards with fewer than three receipts keep their budgets. The run summary of the Shard Timeout Budgets workflow lists every change.'
number="$(gh api --method POST "repos/${repo}/pulls" \
  -f base=trunk -f head="${prefix}${run_id}" -f title="${title}" -f body="${body}" --jq '.number')"
echo "Opened shard-budget PR #${number}."
close_superseded
