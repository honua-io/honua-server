#!/usr/bin/env bash
# Called by .github/workflows/shard-timeout-budgets.yml after `shard-timing-plan.py budgets --write`
# re-based .github/ci-shards.json on a trunk checkout. Like publish-generated-files.sh it never writes
# trunk: drift is committed on one automation-owned branch and lands through an ordinary PR.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."

branch='automation/shard-timeout-budgets'
title='ci: re-base shard timeout budgets from measured p90'
config='.github/ci-shards.json'
repo="${GITHUB_REPOSITORY:?GITHUB_REPOSITORY is required to address the REST pulls API}"

if git diff --quiet HEAD -- "${config}"; then
  echo 'Shard timeout budgets already match the measured p90; nothing to publish.'
  exit 0
fi
: "${GH_TOKEN:?MERGE_TRAIN_TOKEN is required to publish a PR and trigger its admission checks}"

remote_branch="$(git ls-remote origin "refs/heads/${branch}")"
remote_branch="${remote_branch%%[[:space:]]*}"
git diff --stat HEAD -- "${config}"
git add -- "${config}"
git -c user.name='Mike McDougall' -c user.email='mike@honua.io' commit -q -m "${title}"

# The destination is a literal so validate-single-merge-authority.sh can prove it is not trunk; the
# lease confines the force to this bot-owned branch.
git -c credential.helper= -c 'credential.helper=!gh auth git-credential' \
  push --force-with-lease="refs/heads/automation/shard-timeout-budgets:${remote_branch}" \
  origin HEAD:refs/heads/automation/shard-timeout-budgets

body='Weekly re-base of server shard timeouts from the last week of CI full runs on trunk: per shard, `p90_test_minutes` from its passing timing receipts, an inner cap of max(`min_test_timeout_minutes`, `p90_timeout_multiplier` x p90) and an outer cap `min_job_overhead_minutes` above it (`shard_budget_policy` in .github/ci-shards.json). Shards with fewer than three receipts keep their budgets. The run summary of the Shard Timeout Budgets workflow lists every change.'
existing="$(gh api "repos/${repo}/pulls?state=open&base=trunk&head=${repo%%/*}:${branch}" --jq '.[0].number // empty')"
if [[ -n "${existing}" ]]; then
  echo "Updated existing shard-budget PR #${existing}."
else
  existing="$(gh api --method POST "repos/${repo}/pulls" \
    -f base=trunk -f head="${branch}" -f title="${title}" -f body="${body}" --jq '.number')"
  echo "Opened shard-budget PR #${existing}."
fi
