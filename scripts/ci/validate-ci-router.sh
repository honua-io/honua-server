#!/usr/bin/env bash
# Validate CI shard routing without starting runtime test runners.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
cd "${REPO_ROOT}"

require_command() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "$1 is required for CI router validation." >&2
    exit 2
  fi
}

require_command jq

# Resolve a Python 3 that actually runs (see scripts/ci/lib/python-resolve.sh).
# `require_command python3` is not enough on Windows, where the Microsoft Store
# python3 alias satisfies `command -v` but exits without running (#2886). When
# no interpreter runs, skip the Python-driven checks gracefully — the jq/shell
# validations above and below still run, and CI (where python3 is real) is
# unaffected.
# shellcheck source=scripts/ci/lib/python-resolve.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib/python-resolve.sh"
PYTHON_BIN="$(honua_resolve_python || true)"
if [[ -n "${PYTHON_BIN}" ]] && ! "${PYTHON_BIN}" -c \
    'import yaml; assert yaml.__version__.split(".")[0] == "6"' >/dev/null 2>&1; then
  # The generated-output controls execute the canonical OKF graph reader.
  # Bootstrap here so direct/local, batch CI and PR callers share the same
  # declared dependency and resolved interpreter. Reuse a supported installed
  # reader so valid offline/distro-managed Python environments need no pip write.
  "${PYTHON_BIN}" -m pip install -r "${SCRIPT_DIR}/okf-requirements.txt"
fi

# CR-safe jq: strip the CRLF the Windows jq binary emits in text mode (no-op on
# Linux). Sourced AFTER require_command above so that guard probes the real
# binary, not this wrapper function.
source "${SCRIPT_DIR}/lib/jq-cr-safe.sh"

# Validate the projection of this head without requiring feature PRs to commit
# it, and without rewriting the tracked page: drift is reported, not written.
if [[ -n "${PYTHON_BIN}" ]]; then
  "${PYTHON_BIN}" scripts/ci/generate-workflow-inventory.py --check
fi

# shellcheck source=scripts/ci/lib/router-fixtures.sh
source "${SCRIPT_DIR}/lib/router-fixtures.sh"
router_fixtures_init "$@"

if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-router-fixtures.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-router-fixtures.py
  run_fixture scripts-python-tests "${PYTHON_BIN}" scripts/ci/check-scripts-python-tests.py
  run_fixture scripts-python-tests-self-test "${PYTHON_BIN}" scripts/ci/check-scripts-python-tests.test.py
  run_fixture scripts-js-shell-tests "${PYTHON_BIN}" scripts/ci/check-scripts-js-shell-tests.py
  run_fixture scripts-js-shell-tests-self-test "${PYTHON_BIN}" scripts/ci/check-scripts-js-shell-tests.test.py
  run_fixture required-env-switches "${PYTHON_BIN}" scripts/ci/check-required-env-switches.py
  run_fixture required-env-switches-self-test "${PYTHON_BIN}" scripts/ci/check-required-env-switches.test.py
  run_fixture generated-file-ownership "${PYTHON_BIN}" scripts/ci/check-generated-file-ownership.test.py
  run_fixture workflow-inventory "${PYTHON_BIN}" scripts/ci/generate-workflow-inventory.test.py
  run_fixture codeql-pr-paths "${PYTHON_BIN}" scripts/ci/codeql-pr-paths.test.py
  run_fixture disabled-workflows "${PYTHON_BIN}" scripts/ci/check-disabled-workflows.test.py
  run_fixture export-portolan "${PYTHON_BIN}" scripts/ci/check-export-portolan.test.py
  run_fixture shard-identities-tests "${PYTHON_BIN}" scripts/ci/check-shard-identities.test.py
  run_fixture shard-identities "${PYTHON_BIN}" scripts/ci/check-shard-identities.py
  run_fixture publish-authorization-tests "${PYTHON_BIN}" scripts/ci/check-publish-authorization.test.py
  run_fixture publish-authorization "${PYTHON_BIN}" scripts/ci/check-publish-authorization.py
  run_fixture trivy-release-gate "${PYTHON_BIN}" scripts/ci/trivy-release-gate.test.py
  run_fixture hygiene-cancellation "${PYTHON_BIN}" scripts/ci/fixtures/test-repo-hygiene-cancellation.py
  run_fixture server-test-skips-tests "${PYTHON_BIN}" scripts/ci/check-server-test-skips.test.py
  run_fixture independent-proof-steps "${PYTHON_BIN}" scripts/ci/test-independent-proof-steps.py
  run_fixture workflow-env-binding "${PYTHON_BIN}" scripts/ci/test_workflow_env_binding.py
  run_fixture cert-verify-fixture-manifest "${PYTHON_BIN}" scripts/certification/test_verify_fixture_manifest.py
  run_fixture cert-verify-fixture-expansion-v2 "${PYTHON_BIN}" scripts/certification/test_verify_fixture_expansion_v2.py
  run_fixture cert-verify-terminal-error-receipts "${PYTHON_BIN}" scripts/certification/test_verify_terminal_error_receipts.py
  run_fixture ci-cut-rootfs-retry "${PYTHON_BIN}" scripts/ci/cut-rootfs-retry.test.py
  run_fixture ci-fixture-agent-notes "${PYTHON_BIN}" scripts/ci/fixtures/generate_agent_notes.py
  run_fixture ci-fixture-agent-notes-tests "${PYTHON_BIN}" scripts/ci/fixtures/generate_agent_notes.py --test
  run_fixture ci-fixture-capability-crosswalk "${PYTHON_BIN}" scripts/ci/fixtures/validate-capability-crosswalk-and-fixtures.py
  run_fixture ci-fixture-capability-crosswalk-tests "${PYTHON_BIN}" scripts/ci/fixtures/validate-capability-crosswalk-and-fixtures.py --test
  run_fixture ci-fixture-mcp-answer-provenance "${PYTHON_BIN}" scripts/ci/fixtures/validate_mcp_answer_provenance.py
  run_fixture ci-fixture-mcp-answer-provenance-tests "${PYTHON_BIN}" scripts/ci/fixtures/validate_mcp_answer_provenance.py --test
  run_fixture ci-fixture-open311-spec "${PYTHON_BIN}" scripts/ci/fixtures/validate_open311_spec.py
  run_fixture ci-fixture-open311-spec-tests "${PYTHON_BIN}" scripts/ci/fixtures/validate_open311_spec.py --test
  run_fixture ci-fixture-zarr-plan-explain "${PYTHON_BIN}" scripts/ci/fixtures/validate_zarr_plan_explain.py
  run_fixture ci-fixture-zarr-plan-explain-tests "${PYTHON_BIN}" scripts/ci/fixtures/validate_zarr_plan_explain.py --test
  run_fixture ci-generate-capability-concepts "${PYTHON_BIN}" scripts/ci/generate-capability-concepts.test.py
  run_fixture ci-gp-kind-lifecycle-matrix "${PYTHON_BIN}" scripts/ci/gp-kind-lifecycle-matrix.test.py
  run_fixture ci-layer-execution-proof-receipt "${PYTHON_BIN}" scripts/ci/test_layer_execution_proof_receipt.py
  run_fixture ci-review-paths "${PYTHON_BIN}" scripts/ci/review_paths.test.py
  run_fixture ci-multi-project-shard "${PYTHON_BIN}" scripts/ci/test-multi-project-shard.py
  run_fixture ci-nuget-lock-to-cyclonedx "${PYTHON_BIN}" scripts/ci/test-nuget-lock-to-cyclonedx.py
  run_fixture ci-shard-projects "${PYTHON_BIN}" scripts/ci/test-shard-projects.py
  run_fixture ci-summarize-arm64-gc-benchmark "${PYTHON_BIN}" scripts/ci/test-summarize-arm64-gc-benchmark.py
  run_fixture ci-aot-container-fixture "${PYTHON_BIN}" -m unittest discover -s scripts/ci -p 'test_aot_container_fixture.py' -v
  run_fixture ci-gp-devkit-publication "${PYTHON_BIN}" scripts/ci/test_gp_devkit_publication.py
  run_fixture ci-feature-response-checks "${PYTHON_BIN}" scripts/ci/test_feature_response_checks.py
  run_fixture ci-run-aot-soak "${PYTHON_BIN}" scripts/ci/test_run_aot_soak.py
  run_fixture ci-verify-aot-runtime-parity "${PYTHON_BIN}" scripts/ci/test_verify_aot_runtime_parity.py
  run_fixture ci-check-retired-terms "${PYTHON_BIN}" -m unittest discover -s scripts/ci/tests -p 'test_check_retired_terms.py' -v
  run_fixture conformance-edr-diagnostic "${PYTHON_BIN}" -m unittest discover -s scripts/conformance/edr/tests -p 'test_edr_diagnostic.py' -v
  run_fixture conformance-geozarr-profile "${PYTHON_BIN}" -m unittest discover -s scripts/conformance/geozarr -p 'test_validate_geozarr_profile.py' -v
  run_fixture conformance-schemathesis-gate "${PYTHON_BIN}" -m unittest discover -s scripts/conformance/ogcapi -p 'test_run_schemathesis.py' -v
  run_fixture docker-day2-chaos-and-recovery "${PYTHON_BIN}" -m unittest discover -s scripts/docker/retired/day2-chaos -p 'test_day2_chaos_and_recovery.py' -v
  run_fixture docker-deterministic-aot-failure "${PYTHON_BIN}" -m unittest discover -s scripts/docker -p 'test_is_deterministic_aot_failure.py' -v
  run_fixture docker-production-compose "${PYTHON_BIN}" -m unittest discover -s scripts/docker -p 'test_production_compose.py' -v
fi

run_fixture cite-wps20-provenance-policy bash scripts/conformance/cite/tests/test-wps20-runner-provenance-policy.sh

run_fixture normalization-consumer-admission node --test scripts/ci/admit-normalization-consumer.test.js scripts/ci/cancel-older-normalization-consumers.test.js
run_fixture heavy-shutdown-retry node --test scripts/ci/heavy-shutdown-retry.test.js
run_fixture scheduled-failure-issues node --test scripts/ci/scheduled-failure-issues.test.js
run_fixture cancelled-check-rerun node --test scripts/ci/cancelled-check-rerun.test.js
run_fixture review-revalidation node --test .github/scripts/revalidate-exact-head-review.test.cjs

echo "Validating review-first PR Gate transition..."
run_fixture scripts/ci/validate-review-first-dispatch.sh scripts/ci/validate-review-first-dispatch.sh

echo "Validating CI script fixtures..."
if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-trunk-signal-watchdog.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-trunk-signal-watchdog.py
  run_fixture full-ci-dispatch "${PYTHON_BIN}" scripts/ci/full-ci-dispatch.test.py
  run_fixture certified-image-dispatch "${PYTHON_BIN}" scripts/ci/certified-image-dispatch.test.py
  run_fixture routed-certification "${PYTHON_BIN}" scripts/ci/routed_certification.test.py
  run_fixture prune-dev-images "${PYTHON_BIN}" scripts/ci/prune-dev-images.test.py
  run_fixture cite-nightly-outcome "${PYTHON_BIN}" scripts/ci/cite-nightly-outcome.test.py
  run_fixture cite-receipt "${PYTHON_BIN}" scripts/ci/cite-receipt.test.py
  run_fixture release-promise-receipt "${PYTHON_BIN}" scripts/ci/release_promise_receipt.test.py
  run_fixture rc2-rigor-proof "${PYTHON_BIN}" scripts/ci/test_emit_rc2_rigor_proof.py
  run_fixture workflow-oidc-cache-provenance "${PYTHON_BIN}" scripts/ci/test_workflow_oidc_cache_provenance.py
  run_fixture check-trivy-sarif "${PYTHON_BIN}" scripts/ci/test_check_trivy_sarif.py
  run_fixture protocol-change-proofs "${PYTHON_BIN}" scripts/ci/protocol_change_proofs.test.py
  run_fixture previous-image-compat "${PYTHON_BIN}" scripts/ci/previous-image-compat.test.py
  run_fixture serving-smoke-verdict "${PYTHON_BIN}" scripts/ci/serving-smoke-verdict.test.py
  run_fixture scripts/ci/fixtures/validate-optional-pr-inputs.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-optional-pr-inputs.py
  run_fixture scripts/ci/fixtures/validate-pr-workflow-load.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pr-workflow-load.py
  run_fixture scripts/ci/fixtures/validate-ogc-rc-workflows.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-ogc-rc-workflows.py
  run_fixture scripts/ci/fixtures/validate-testcontainer-images.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-testcontainer-images.py
  run_fixture scripts/ci/fixtures/validate-gdal-driver-e2e.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-gdal-driver-e2e.py
  run_fixture scripts/ci/fixtures/validate-provider-http-smoke.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-provider-http-smoke.py
  run_fixture scripts/ci/fixtures/validate-scale-nightly-coverage.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-scale-nightly-coverage.py
  run_fixture scripts/ci/fixtures/validate-security-workflows.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-security-workflows.py
  run_fixture scripts/ci/apt-update-retry.test.py "${PYTHON_BIN}" scripts/ci/apt-update-retry.test.py
  run_fixture scripts/ci/fixtures/validate-advisory-runner.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-advisory-runner.py
  run_fixture scripts/ci/fixtures/validate-heavy-runners.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-heavy-runners.py
  run_fixture scripts/ci/fixtures/validate-runner-budget.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-runner-budget.py
  run_fixture scripts/ci/fixtures/validate-heavy-shard-placement.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-heavy-shard-placement.py
  run_fixture scripts/ci/fixtures/validate-full-run-light-placement.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-full-run-light-placement.py
  run_fixture scripts/ci/fixtures/validate-full-run-light-workflow.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-full-run-light-workflow.py
  run_fixture scripts/ci/fixtures/validate-trunk-full-run-pool.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-trunk-full-run-pool.py
  run_fixture scripts/ci/fixtures/test-server-test-shard-free-disk.py "${PYTHON_BIN}" scripts/ci/fixtures/test-server-test-shard-free-disk.py
  run_fixture scripts/ci/fixtures/test-affected-admission.py "${PYTHON_BIN}" scripts/ci/fixtures/test-affected-admission.py
  run_fixture scripts/ci/fixtures/validate-trunk-affected.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-trunk-affected.py
  run_fixture scripts/ci/fixtures/test-trunk-sanity-profiles.py "${PYTHON_BIN}" scripts/ci/fixtures/test-trunk-sanity-profiles.py
  run_fixture scripts/ci/fixtures/validate-affected-ci-lanes.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-affected-ci-lanes.py
  run_fixture scripts/ci/fixtures/validate-project-overlap.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-project-overlap.py
  run_fixture scripts/ci/fixtures/validate-native-tools-image.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-native-tools-image.py
  run_fixture scripts/ci/fixtures/validate-pr-gate-apt-provisioning.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pr-gate-apt-provisioning.py --self-test
  run_fixture scripts/ci/fixtures/validate-mcp-server-auth.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-mcp-server-auth.py
  run_fixture scripts/ci/check-evidence-workflow.test.py "${PYTHON_BIN}" scripts/ci/check-evidence-workflow.test.py
  run_fixture scripts/ci/check-retired-cache.test.py "${PYTHON_BIN}" scripts/ci/check-retired-cache.test.py
  run_fixture scripts/ci/check-retired-cache-workflow.test.py "${PYTHON_BIN}" scripts/ci/check-retired-cache-workflow.test.py
  run_fixture scripts/ci/collect-impact-routing-runs.test.py "${PYTHON_BIN}" scripts/ci/collect-impact-routing-runs.test.py
  run_fixture scripts/ci/audit-affected-shards.test.py "${PYTHON_BIN}" scripts/ci/audit-affected-shards.test.py
  run_fixture scripts/ci/affected-shard-verdict.test.py "${PYTHON_BIN}" scripts/ci/affected-shard-verdict.test.py
  run_fixture scripts/ci/download-affected-receipts.test.py "${PYTHON_BIN}" scripts/ci/download-affected-receipts.test.py
else
  echo "⚠️  Skipping CI script fixtures (no working Python 3)."
fi

echo "Validating data-only derived-artifact normalization..."
if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/validate-normalization-contract.sh env HONUA_NORMALIZATION_PYTHON="${PYTHON_BIN}" scripts/ci/validate-normalization-contract.sh
else
  echo "⚠️  Skipping data-only normalization validation (no working Python 3)."
fi

if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-generated-output-diff.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-generated-output-diff.py
  run_fixture scripts/ci/fixtures/validate-generated-files.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-generated-files.py
fi

echo "Validating secret-safe NuGet environment setup..."
if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/test-nuget-auth.py "${PYTHON_BIN}" scripts/ci/test-nuget-auth.py
fi

echo "Validating ci-shards.json structure..."
validate_shard_structure() {
jq -e '
  type == "object"
  and (.infrastructure_paths | type == "array")
  and (.unmapped_source_run_all_prefixes | type == "array")
  and (.default_shards_when_no_match | type == "array" and length > 0)
  and (.shards | type == "array" and length > 0)
  and (
    .pr_time_budget
    | type == "object"
    and (keys == ["max_shard_minutes", "max_total_minutes"])
    and (.max_shard_minutes | type == "number" and . > 0)
    and (.max_total_minutes | type == "number")
    and (.max_total_minutes >= .max_shard_minutes)
  )
  and (
    [
      .shards[]
      | (
          (.name | type == "string" and length > 0)
          and (.shard_name | type == "string" and length > 0)
          and (.dispatch_rank | type == "number" and . >= 0)
          and (.artifact_suffix | type == "string" and length > 0)
          and (.log_name | type == "string" and length > 0)
          and (.timeout_minutes | type == "number" and . > 0)
          and (.test_timeout_minutes | type == "number" and . > 0)
          and (.filter | type == "string" and length > 0)
          and (.paths | type == "array" and length > 0)
          and (.upload_operator_eval_report | type == "boolean")
          and (.upload_odata_evidence | type == "boolean")
        )
    ]
    | all
  )
  and (([.shards[].name] | length) == ([.shards[].name] | unique | length))
  and (([.shards[].artifact_suffix] | length) == ([.shards[].artifact_suffix] | unique | length))
  and (([.shards[].log_name] | length) == ([.shards[].log_name] | unique | length))
  and (
    # targeted_override_prefixes (optional) must be well-formed: each entry has a
    # non-empty prefix, a reason, and a non-empty shard list whose names ALL
    # reference real shards (a typo would silently route to no shard).
    (.targeted_override_prefixes // []) | (
      type == "array"
      and ([
        .[]
        | (.prefix | type == "string" and length > 0)
          and (.reason | type == "string" and length > 0)
          and ((has("prioritize") | not) or (.prioritize | type == "boolean"))
          and (.shards | type == "array" and length > 0)
      ] | all)
    )
  )
' .github/ci-shards.json >/dev/null
}
run_fixture shard-structure validate_shard_structure
if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture shard-structure-controls "${PYTHON_BIN}" scripts/ci/fixtures/test-shard-structure.py
fi

# #2721: the artifact registry must cover the exact unique shard-project set, and
# its package/restore contract must fail closed on RID leakage, tampering and limits.
# The one-off #2722 hosted transfer benchmark that used to be validated here was
# retired with its workflow; its measured result is retained in
# docs/internal/ci/server-test-transfer-benchmark.md and ADR-0074.
run_fixture scripts/ci/validate-server-test-binary-artifacts.sh scripts/ci/validate-server-test-binary-artifacts.sh
run_fixture scripts/ci/validate-server-test-shard-cache.sh scripts/ci/validate-server-test-shard-cache.sh
run_fixture scripts/ci/validate-server-test-reuse-benchmark.sh scripts/ci/validate-server-test-reuse-benchmark.sh

echo "Validating managed build producer and consumer contracts..."
if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-analyzer-test-filter.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-analyzer-test-filter.py
  run_fixture scripts/ci/fixtures/validate-partition-managed-producer.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-partition-managed-producer.py
  run_fixture scripts/ci/fixtures/validate-fast-test-selection.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-fast-test-selection.py
  run_fixture scripts/ci/fixtures/validate-scoped-restore.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-scoped-restore.py
  run_fixture scripts/ci/fixtures/validate-managed-test-build.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-managed-test-build.py
  run_fixture scripts/ci/fixtures/validate-artifact-install-cancellation.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-artifact-install-cancellation.py
  run_fixture scripts/ci/fixtures/validate-managed-ci-workflow.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-managed-ci-workflow.py
  run_fixture scripts/ci/fixtures/validate-matrix-file-transport.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-matrix-file-transport.py
  run_fixture scripts/ci/fixtures/validate-pr-managed-build.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pr-managed-build.py
  run_fixture scripts/ci/fixtures/validate-managed-sdk-selection.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-managed-sdk-selection.py
  run_fixture scripts/ci/fixtures/validate-host-package-fallback.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-host-package-fallback.py
fi
run_fixture managed-artifact-client node --test .github/actions/managed-test-artifacts/client.test.mjs

# #3054: the OUTER GitHub job cap must clear the INNER dotnet-test cap by enough
# room for the non-test part of the job (checkout, setup-dotnet, restore or
# binary materialization, artifact uploads). If it does not, the runner cancels
# the job before run-server-test-shard.sh can classify the timeout and upload
# its log/timing/TRX artifacts, and the failure surfaces as an unattributable
# cancellation instead of an actionable capacity signal.
echo "Validating shard timeout budgets..."
validate_shard_budgets() {
local budget_violations
budget_violations="$(jq -r '
  (.shard_budget_policy.min_job_overhead_minutes // 10) as $gap
  | .shards[]
  | select((.timeout_minutes - .test_timeout_minutes) < $gap)
  | "  \(.name): timeout_minutes=\(.timeout_minutes) test_timeout_minutes=\(.test_timeout_minutes) (gap \(.timeout_minutes - .test_timeout_minutes) < \($gap))"
' .github/ci-shards.json)"
if [[ -n "${budget_violations}" ]]; then
  echo "::error::shard timeout_minutes must exceed test_timeout_minutes by at least shard_budget_policy.min_job_overhead_minutes" >&2
  printf '%s\n' "${budget_violations}" >&2
  exit 1
fi
}
run_fixture shard-budgets validate_shard_budgets

echo "Validating shard headroom instrumentation..."
run_fixture scripts/ci/fixtures/validate-shard-headroom.sh scripts/ci/fixtures/validate-shard-headroom.sh

if [[ -n "${PYTHON_BIN}" ]]; then
  echo "Validating positive shard execution evidence..."
  run_fixture scripts/ci/test-shard-execution-evidence.py "${PYTHON_BIN}" scripts/ci/test-shard-execution-evidence.py

  echo "Validating GitHub Actions baseline measurement contract..."
  run_fixture scripts/ci/fixtures/validate-actions-baseline.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-actions-baseline.py

  echo "Validating external sample inputs..."
  run_fixture tests/python/unit/test_validated_sample_inputs.py "${PYTHON_BIN}" tests/python/unit/test_validated_sample_inputs.py

  echo "Validating server-test archive entry checks..."
  run_fixture scripts/ci/validate-server-test-archive.test.py "${PYTHON_BIN}" scripts/ci/validate-server-test-archive.test.py

  echo "Validating native-image content-address inputs contract..."
  run_fixture scripts/ci/trusted-pr-workflow-run.test.js node --test scripts/ci/trusted-pr-workflow-run.test.js
  run_fixture scripts/ci/trusted-pr-workflow-run-draft-admission.test.js node --test scripts/ci/trusted-pr-workflow-run-draft-admission.test.js
  run_fixture scripts/ci/native-image-impact.py "${PYTHON_BIN}" scripts/ci/native-image-impact.py validate
  run_fixture native-image-impact-tests "${PYTHON_BIN}" -m unittest discover \
    -s tests/python/unit \
    -p 'test_native_image_impact.py' \
    -v
else
  echo "⚠️  Skipping Actions baseline fixture (no working Python 3: tried python3/python/py)"
fi

echo "Validating targeted_override_prefixes reference real shards..."
validate_override_references() {
jq -e '
  ([.shards[].name]) as $names
  | (.targeted_override_prefixes // [])
  | all(.shards[] | . as $s | $names | index($s) != null)
' .github/ci-shards.json >/dev/null \
  || { echo "::error::a targeted_override_prefixes entry references an unknown shard name" >&2; exit 1; }
}
run_fixture override-references validate_override_references

# The PR Gate affected-shard detector selects from this same shard map, so a
# routing edit that stops a feature namespace selecting its owning shard has to
# fail here rather than quietly shrinking the pre-merge detector. Offline: no
# git, no network, no dotnet.
echo "Validating PR Gate affected-shard selection..."
if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-affected-shards.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-affected-shards.py
  run_fixture scripts/ci/fixtures/validate-pr-gate-type-ranking.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pr-gate-type-ranking.py
  run_fixture scripts/ci/fixtures/validate-source-test-pins.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-source-test-pins.py
else
  echo "⚠️  Skipping PR Gate affected-shard selection (no working Python 3)."
fi

echo "Checking shell script syntax..."
run_fixture scripts/ci/validate-shell-syntax.sh scripts/ci/validate-shell-syntax.sh

echo "Checking local pre-PR change routing..."
run_fixture scripts/ci/fixtures/validate-pre-pr-routing.sh scripts/ci/fixtures/validate-pre-pr-routing.sh
if [[ -n "${PYTHON_BIN}" ]]; then
  echo "Checking local FAST dependency closure and changed-contract guards..."
  run_fixture scripts/ci/fixtures/validate-pre-pr-closure.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pre-pr-closure.py
fi

# The PR Gate docs-only exit decides which required-gate steps skip, so its
# classifier is validated with the other routing logic. Offline: scratch git
# repositories only.
echo "Checking the PR Gate docs-only exit..."
run_fixture scripts/ci/fixtures/validate-docs-only-diff.sh scripts/ci/fixtures/validate-docs-only-diff.sh

if [[ -n "${PYTHON_BIN}" ]]; then
  echo "Checking Python helper syntax..."
  run_fixture python-syntax "${PYTHON_BIN}" -m py_compile scripts/ci/*.py

  echo "Checking OData pilot tooling..."
  run_fixture odata-pilot "${PYTHON_BIN}" -m unittest discover -s scripts/ci/odata-pilot -p 'test_*.py'

  echo "Checking Docker integration gate timeout budget..."
  run_fixture scripts/ci/validate-docker-gate-timeouts.py "${PYTHON_BIN}" scripts/ci/validate-docker-gate-timeouts.py

  echo "Checking workflow YAML syntax..."
  run_fixture workflow-yaml "${PYTHON_BIN}" - <<'PY'
from pathlib import Path
try:
    import yaml
except ModuleNotFoundError:
    print("PyYAML is not installed; GitHub will still parse workflow YAML before running jobs.")
    raise SystemExit(0)

for path in sorted(Path(".github/workflows").glob("*.yml")):
    with path.open("r", encoding="utf-8") as handle:
        yaml.safe_load(handle)
PY
else
  echo "⚠️  Skipping Python helper/timeout/YAML checks (no working Python 3: tried python3/python/py)"
fi

# A shard split for capacity is replaced by numbered children ("<name> 1".."<name> N") that
# keep every routing path, so route assertions may name the split parent: it expands to
# all of its children.
expand_split_shards() {
  jq -ec '
    [.shards[].name] as $names
    | [$requested[] as $requested_name
       | if ($names | index($requested_name)) then [$requested_name]
         else [$names[] | select(startswith($requested_name + " ")
                                 and (ltrimstr($requested_name + " ") | test("^[0-9]+$")))]
         end
       | if length == 0 then error("unknown shard: \($requested_name)") else .[] end]
  ' --argjson requested "$1" .github/ci-shards.json
}

_assert_descriptor() {
  local name="$1"
  local changed_files="$2"
  local expected_reason="$3"
  local expected_run_all="$4"
  local expected_shard="$5"
  local descriptor

  descriptor="$(printf '%s\n' "${changed_files}" | scripts/ci/honua-server-targeted-tests.sh --stdin)"
  echo "${name}: ${descriptor}"

  jq -e \
    --arg expected_reason "${expected_reason}" \
    --argjson expected_run_all "${expected_run_all}" \
    '.reason == $expected_reason and .run_all == $expected_run_all' \
    <<< "${descriptor}" >/dev/null

  if [[ -n "${expected_shard}" ]]; then
    jq -e --argjson expected "$(expand_split_shards "$(jq -cn --arg s "${expected_shard}" '[$s]')")" \
      '. as $descriptor | all($expected[]; . as $shard | $descriptor.shards | index($shard))' \
      <<< "${descriptor}" >/dev/null
  fi
}

# Assert that a given changed-file set routes to a targeted subset that EXCLUDES
# an unrelated shard. This is the correctness guard for #1897: a single-protocol
# change must not silently drag in unrelated shards (e.g. a FeatureServer-only
# change must NOT select GeoServices ImageServer), and must not be run_all.
_assert_excludes_shard() {
  local name="$1"
  local changed_files="$2"
  local excluded_shard="$3"
  local descriptor

  descriptor="$(printf '%s\n' "${changed_files}" | scripts/ci/honua-server-targeted-tests.sh --stdin)"
  echo "${name}: ${descriptor}"

  # Must be a targeted (non-run_all) descriptor.
  jq -e '.run_all == false and .reason == "targeted"' <<< "${descriptor}" >/dev/null

  # The excluded shard (every child, when it was split) must NOT be present.
  local excluded
  excluded="$(expand_split_shards "$(jq -cn --arg s "${excluded_shard}" '[$s]')")"
  if jq -e --argjson excluded "${excluded}" \
      '. as $descriptor | any($excluded[]; . as $shard | $descriptor.shards | index($shard))' \
      <<< "${descriptor}" >/dev/null; then
    echo "::error::${name}: expected shard '${excluded_shard}' to be EXCLUDED but it was selected" >&2
    exit 1
  fi
}

# Assert a targeted descriptor selects exactly the expected shard set. Use this
# for measured cumulative diffs where accidental widening would recreate most
# of the cost that path routing is intended to avoid.
_assert_exact_shards() {
  local name="$1"
  local changed_files="$2"
  local expected_shards_json="$3"
  local descriptor

  descriptor="$(printf '%s\n' "${changed_files}" | scripts/ci/honua-server-targeted-tests.sh --stdin)"
  echo "${name}: ${descriptor}"

  jq -e --argjson expected "$(expand_split_shards "${expected_shards_json}")" '
    .run_all == false
    and .reason == "targeted"
    and ((.shards | sort) == ($expected | sort))
  ' <<< "${descriptor}" >/dev/null
}

# A change that no shard claims runs these smoke shards only. Shard 6 is left out: with it the
# defaults fill the PR Gate limit of six shards and leave no place for the owner of a changed test.
_assert_default_shards() {
  local name="$1"
  local changed_files="$2"
  local descriptor

  descriptor="$(printf '%s\n' "${changed_files}" | scripts/ci/honua-server-targeted-tests.sh --stdin)"
  echo "${name}: ${descriptor}"

  jq -e '
    .run_all == false
    and .reason == "no_path_match"
    and ((.shards | sort) == [range(1; 6) | "Core and Cloud Contracts \(.)"])
  ' <<< "${descriptor}" >/dev/null
}

assert_descriptor() { run_fixture "routing:$1" _assert_descriptor "$@"; }

assert_default_shards() { run_fixture "routing:$1" _assert_default_shards "$@"; }

assert_excludes_shard() { run_fixture "routing:$1" _assert_excludes_shard "$@"; }

assert_exact_shards() { run_fixture "routing:$1" _assert_exact_shards "$@"; }

echo "Dry-running shard router cases..."
# #6318: both class/complement children retain every original WMS source trigger.
for changed in \
  tests/dotnet/Honua.Protocols.OgcClassic.Tests/Source/Wms/OgcClassicWmsTests.cs \
  tests/dotnet/Honua.Protocols.OgcClassic.Tests/Source/Wms/RenderedRasterBaselineTests.cs; do
  assert_exact_shards "wms-capacity-${changed##*/}" "${changed}" \
    '["OGC Classic Maps Core","OGC Classic Maps Supporting"]'
done
for child in "OGC Classic Maps Core" "OGC Classic Maps Supporting"; do
  assert_descriptor "wms-capacity-runtime-${child}" \
    "src/Honua.Protocols/OgcClassic/Wms/WmsRequestHandlers.cs" "targeted" false "${child}"
  assert_descriptor "wms-capacity-registration-${child}" \
    "src/Honua.Server/EndpointRegistry.cs" "targeted" false "${child}"
done
# #6332: every inherited trigger selects both whole-class FeatureServer children.
for changed in \
  tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/FeatureServer/FeatureServerMutationScenarioTests.cs \
  tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/FeatureServer/FeatureServerQueryParameterTests.cs \
  tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/FeatureServer/FeatureServerReplicationTests.cs; do
  assert_exact_shards "featureserver-capacity-${changed##*/}" "${changed}" \
    '["FeatureServer Editing and Relationships","FeatureServer Query Services and Replication"]'
done
for child in "FeatureServer Editing and Relationships" "FeatureServer Query Services and Replication"; do
  assert_descriptor "featureserver-capacity-runtime-${child}" \
    "src/Honua.Protocols/GeoServices/FeatureServer/FeatureServerEndpoints.cs" "targeted" false "${child}"
  assert_descriptor "featureserver-capacity-registration-${child}" \
    "src/Honua.Server/EndpointRegistry.cs" "targeted" false "${child}"
  assert_excludes_shard "featureserver-capacity-imageserver-exclusion-${child}" \
    "src/Honua.Protocols/GeoServices/ImageServer/ImageServerEndpoints.cs" "${child}"
  assert_excludes_shard "featureserver-capacity-scene-exclusion-${child}" \
    "src/Honua.Protocols/Scene/SceneServerEndpoints.cs" "${child}"
  assert_excludes_shard "featureserver-capacity-auth-exclusion-${child}" \
    "src/Honua.Hosting/Features/Authentication/JwtBearerSupport.cs" "${child}"
  assert_excludes_shard "featureserver-capacity-raster-exclusion-${child}" \
    "src/Honua.Core/Core/Features/Raster/ZarrParser/ZarrMetadataExtractor.cs" "${child}"
done
# The serialized [Collection("Database")] write-path concurrency class owns its
# own shard; it must route there and nowhere else.
assert_exact_shards \
  "core-capacity-PatchConcurrencyTests" \
  "tests/dotnet/Honua.Server.Tests/PatchConcurrencyTests.cs" \
  '["Core Mutation Concurrency"]'
assert_exact_shards \
  "core-capacity-ApiSurfaceComplianceTests" \
  "tests/dotnet/Honua.Server.Tests/Comprehensive/ApiSurfaceComplianceTests.cs" \
  '["STAC and API Governance"]'
assert_exact_shards \
  "core-capacity-TestQualityValidationTests" \
  "tests/dotnet/Honua.Server.Tests/Comprehensive/TestQualityValidationTests.cs" \
  '["STAC and API Governance"]'
# Whole-class capacity moves must update path routing and executable ownership.
assert_exact_shards \
  "core-capacity-CrsTransformationCorrectnessTests" \
  "tests/dotnet/Honua.Server.Tests/CrsTransformationCorrectnessTests.cs" \
  '["Core Attachments","Core Related Records and Limits","Core OGC Features and CRS"]'
# #3204 headroom rebalance: AdvancedSpatialQueryTests and
# StreamingFeatureServerEndpointTests moved out of `Core Endpoints` into their own
# shard (#4450 putting the former here is what took Core Endpoints to 82% of its
# budget). Both children sit on the same source tree, so a change to the class must
# still select BOTH — a one-shard answer would mean half the pair stopped running.
assert_exact_shards \
  "core-capacity-AdvancedSpatialQueryTests" \
  "tests/dotnet/Honua.Server.Tests/AdvancedSpatialQueryTests.cs" \
  '["Core Endpoints","Core Endpoint Queries","Core Endpoint Mutations","Core Spatial Query and Streaming"]'
# The STAC capacity split leaves both children on the same source tree, so a
# change under it must still select BOTH of them (a one-shard answer here would
# mean half the STAC assembly stopped running on a STAC diff).
assert_exact_shards \
  "stac-capacity-split-items" \
  "tests/dotnet/Honua.Protocols.Stac.Tests/Source/StacItemsTests.cs" \
  '["STAC Protocol","STAC Items and Collections"]'
assert_exact_shards \
  "stac-capacity-split-source" \
  "src/Honua.Protocols/Stac/StacEndpoints.cs" \
  '["Protocol and Host Components","Protocol Units","STAC Items and Collections","STAC Protocol","STAC and API Governance"]'
# --- #3204 September 2026 shard-headroom rebalance --------------------------
# Every capacity split below leaves both children on the same source tree, so a
# change under that tree must select BOTH children; a one-shard answer would mean
# the split silently halved what runs on a diff that touches it.
# `assert_exact_shards` is used where the tree belongs to one protocol test
# project; `assert_descriptor` where the file also sits under the broad
# Honua.Server.Tests path prefixes that several catch-all shards already claim.
assert_exact_shards \
  "headroom-split-migration-source-imports" \
  "tests/dotnet/Honua.Server.Tests/Import/GeoservicesImportEndpointTests.cs" \
  '["Migration","Migration Source Imports"]'
assert_exact_shards \
  "headroom-split-cloud-streaming-import" \
  "tests/dotnet/Honua.Server.Tests/Import/StreamingImportTests.cs" \
  '["Cloud and Streaming Import","File and Raster Import"]'
assert_exact_shards \
  "geojson-preview-validation-import-owner" \
  "tests/dotnet/Honua.Server.Tests/Import/GeoJsonPreviewValidationTests.cs" \
  '["File and Raster Import"]'
assert_exact_shards \
  "geometry-audit-test-only-owner" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/FeatureServer/GeoServicesGeometryConverterAuditTests.cs" \
  '["FeatureServer Editing and Relationships","FeatureServer Query Services and Replication"]'
assert_exact_shards \
  "headroom-split-geoservices-imageserver" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/Catalog/GeoservicesCatalogEndpointTests.cs" \
  '["GeoServices Catalog and ImageServer Support","GeoServices ImageServer Rendering and Support","GeoServices ImageServer Raster Rendering","GeoServices ImageServer"]'
assert_exact_shards \
  "headroom-split-odata-errors" \
  "tests/dotnet/Honua.Protocols.OData.Tests/Source/ODataErrorHandlingTests.cs" \
  '["OData Core","OData Core Endpoints","OData Errors and Conformance"]'
assert_exact_shards \
  "headroom-split-mcp-auth" \
  "tests/dotnet/Honua.Ai.Tests/Source/McpBearerAuthenticationTests.cs" \
  '["MCP Authentication and Governance","MCP Endpoints","MCP and Sessions"]'
# Honua.Server.Tests classes: assert the NEW child is selected (the broad
# Features/ path prefixes legitimately add the catch-all shards as well).
assert_descriptor \
  "headroom-split-identity" \
  "tests/dotnet/Honua.Server.Tests/Features/Identity/ScimProvisioningEndpointsTests.cs" \
  "targeted" \
  "false" \
  "Server Features Identity"
assert_descriptor \
  "headroom-split-capabilities" \
  "tests/dotnet/Honua.Server.Tests/Features/Capabilities/CapabilityManifestEndpointTests.cs" \
  "targeted" \
  "false" \
  "Server Features Capabilities"
assert_descriptor \
  "headroom-split-elevation-terrain" \
  "tests/dotnet/Honua.Server.Tests/Features/Protocols/Elevation/ElevationEndpointTests.cs" \
  "targeted" \
  "false" \
  "Elevation and Terrain Analysis"
assert_descriptor \
  "headroom-split-packages-temporal" \
  "tests/dotnet/Honua.Server.Tests/Features/Forms/FormPackageEndpointsTests.cs" \
  "targeted" \
  "false" \
  "Server Features Packages and Temporal"
assert_descriptor \
  "forms-store-retains-field-workflow-owner" \
  "src/Honua.Db/Postgres/Features/Forms/PostgresFormPackageStore.cs" \
  "targeted" \
  "false" \
  "Server Features Miscellaneous"
assert_descriptor \
  "headroom-split-ogc-tiles-endpoints-crs" \
  "tests/dotnet/Honua.Protocols.OgcApi.Tests/Source/Tiles/OgcTilesEndpointTests.cs" \
  "targeted" \
  "false" \
  "OGC API Tiles Endpoints and CRS"
# The dominant class kept on each parent must still select the parent.
assert_descriptor \
  "headroom-split-parent-mapserver" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/MapServer/MapServerEndpointTests.cs" \
  "targeted" \
  "false" \
  "GeoServices MapServer"
assert_descriptor \
  "mapserver-source-split-export" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/MapServer/MapServerExportEndpointTests.cs" \
  "targeted" \
  "false" \
  "GeoServices MapServer Export"
assert_descriptor \
  "mapserver-source-split-identify" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/MapServer/MapServerIdentifyEndpointTests.cs" \
  "targeted" \
  "false" \
  "GeoServices MapServer Identify"
assert_descriptor \
  "mapserver-source-split-shared-export" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/MapServer/MapServerEndpointTestBase.cs" \
  "targeted" \
  "false" \
  "GeoServices MapServer Export"
assert_descriptor \
  "mapserver-source-split-shared-identify" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/MapServer/MapServerEndpointTestBase.cs" \
  "targeted" \
  "false" \
  "GeoServices MapServer Identify"
# The MapServer minor classes moved into an existing shard rather than a new one;
# that shard must now be selected by a MapServer diff.
assert_descriptor \
  "headroom-move-mapserver-minor" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/MapServer/MapServerDynamicJoinTests.cs" \
  "targeted" \
  "false" \
  "GeoServices Geometry VectorTile and Versioning"

assert_default_shards "ci-shards-only" ".github/ci-shards.json"

assert_default_shards "ci-script-only" "scripts/ci/honua-server-targeted-tests.sh"

assert_descriptor \
  "feature-server-slice" \
  "src/Honua.Protocols/GeoServices/FeatureServer/FeatureServerEndpoints.cs" \
  "targeted" \
  "false" \
  "FeatureServer Query Services and Replication"

assert_descriptor \
  "shared-infrastructure" \
  "src/Honua.Server/Features/Infrastructure/Hosting/FeatureRegistrationExtensions.cs" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"

assert_descriptor \
  "unmapped-source" \
  "src/Honua.Server/Features/NewFeature/NewEndpoint.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"

# A change to the shared Honua.Core validation pipeline must target the protocol
# shards that exercise it (query/edit/metadata validation) instead of escalating
# to run_all. ResourceValidator/CommonQueryValidator are consumed by the
# GeoServices, OGC API, OGC Classic, OData, STAC, Geometry, Operator Eval, Admin
# and MCP and Sessions query/edit paths, so a validation-only diff is targeted, not run_all.
assert_descriptor \
  "core-validation-targeted" \
  "src/Honua.Core/Core/Features/Validation/ResourceValidator.cs" \
  "targeted" \
  "false" \
  "OGC API Maps Basic and Conformance"

assert_descriptor \
  "maps-source-basic" \
  "src/Honua.Protocols/OgcApi/Maps/OgcMapsEndpoints.cs" \
  "targeted" \
  "false" \
  "OGC API Maps Basic and Conformance"
assert_descriptor \
  "maps-source-rendering" \
  "src/Honua.Protocols/OgcApi/Maps/OgcMapsEndpoints.cs" \
  "targeted" \
  "false" \
  "OGC API Maps Rendering and Records"
assert_descriptor \
  "maps-tests-basic" \
  "tests/dotnet/Honua.Protocols.OgcApi.Tests/Source/Maps/OgcMapsBasicTests.cs" \
  "targeted" \
  "false" \
  "OGC API Maps Basic and Conformance"
assert_descriptor \
  "maps-tests-rendering" \
  "tests/dotnet/Honua.Protocols.OgcApi.Tests/Source/Maps/OgcMapsParameterValidationTests.cs" \
  "targeted" \
  "false" \
  "OGC API Maps Rendering and Records"
assert_descriptor \
  "records-tests" \
  "tests/dotnet/Honua.Protocols.OgcApi.Tests/Source/Records/OgcRecordsEndpointTests.cs" \
  "targeted" \
  "false" \
  "OGC API Maps Rendering and Records"
assert_descriptor \
  "core-validation-maps-rendering" \
  "src/Honua.Core/Core/Features/Validation/ResourceValidator.cs" \
  "targeted" \
  "false" \
  "OGC API Maps Rendering and Records"

assert_descriptor \
  "core-validation-targeted-features" \
  "src/Honua.Core/Core/Features/Validation/CommonQueryValidator.cs" \
  "targeted" \
  "false" \
  "OGC API Features"

# Publishing persistence is a bounded MCP and Sessions/operator surface. Its canonical
# Core and Cloud Contracts/Postgres models and stores are exercised by the MCP and Sessions promotion-resource
# tests plus the Core and Cloud Contracts shard's Postgres server-composition proof, so changes in
# that slice target both owners instead of tripping the unmapped-source net.
assert_descriptor \
  "publishing-core-targeted" \
  "src/Honua.Core/Core/Features/Publishing/Domain/PublishingJsonContext.cs" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"
assert_descriptor \
  "publishing-core-includes-mcp" \
  "src/Honua.Core/Core/Features/Publishing/Domain/PublishingJsonContext.cs" \
  "targeted" \
  "false" \
  "MCP and Sessions"
assert_descriptor \
  "publishing-postgres-targeted" \
  "src/Honua.Db/Postgres/Features/Publishing/PostgresPublishedServiceStore.cs" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"
assert_descriptor \
  "publishing-postgres-includes-mcp" \
  "src/Honua.Db/Postgres/Features/Publishing/PostgresDeploymentStore.cs" \
  "targeted" \
  "false" \
  "MCP and Sessions"
assert_excludes_shard \
  "publishing-excludes-imageserver" \
  "src/Honua.Db/Postgres/Features/Publishing/PostgresDeploymentStore.cs" \
  "GeoServices ImageServer"

# The promotion migration is selected by the Core and Cloud Contracts shard's migration/startup
# coverage. Keep this exact-file mapping narrow: unrelated future migrations
# remain unmapped and therefore fail safe until their owners are declared.
assert_descriptor \
  "promotion-migration-targeted" \
  "src/Honua.Server/Migrations/082_CreatePromotionStores.sql" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"

# Client-compat Seed classes and the focused promotion Startup composition test
# are selected by the Core and Cloud Contracts catch-all filter. Claim their paths explicitly so a
# test-only edit does not instantiate every server-test shard.
assert_descriptor \
  "client-compat-seed-targeted" \
  "tests/dotnet/Honua.Server.Tests/Seed/ClientCompatSeedSequenceTests.cs" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"
assert_descriptor \
  "promotion-startup-targeted" \
  "tests/dotnet/Honua.Server.Tests/Startup/PostgresPromotionSurfaceRegistrationTests.cs" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"

# Do not weaken the global Postgres DI fail-safe. Arbitrary changes to the
# shared registrar can affect every Postgres-backed fixture and must run all.
assert_descriptor \
  "postgres-service-registration-still-run-all" \
  "src/Honua.Db/Postgres/ServiceCollectionExtensions.cs" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"

# ---------------------------------------------------------------------------
# #1897 guard cases: feature PRs must route to a targeted subset, not run_all,
# and must not pull in unrelated shards — while genuinely cross-cutting changes
# still escalate to run_all. These lock in the routing fix against regression.
# ---------------------------------------------------------------------------

# A project add/remove that only touches Honua.sln (no other signal) must NOT
# run all 40 shards. With Honua.sln removed from infrastructure_paths it falls
# to the smoke shard via default_shards_when_no_match.
assert_default_shards "sln-only-not-run-all" "Honua.sln"

# A single GeoServices FeatureServer change targets the FeatureServer shards and
# must EXCLUDE the unrelated GeoServices ImageServer shard (correctness: do not
# over-run, but do not under-test the FeatureServer family).
assert_excludes_shard \
  "featureserver-excludes-imageserver" \
  "src/Honua.Protocols/GeoServices/FeatureServer/FeatureServerQueryHandler.cs" \
  "GeoServices ImageServer"

# Conversely, a single GeoServices ImageServer change targets ImageServer and
# must EXCLUDE the FeatureServer Query Services and Replication shard.
assert_excludes_shard \
  "imageserver-excludes-featureserver" \
  "src/Honua.Protocols/GeoServices/ImageServer/ImageServerEndpoints.cs" \
  "FeatureServer Query Services and Replication"

# An OData-only feature change targets the OData shard family (targeted, not
# run_all) and excludes an unrelated protocol shard.
assert_excludes_shard \
  "odata-excludes-wfs" \
  "src/Honua.Protocols/OData/Features/ODataEndpoints.cs" \
  "WFS"

# Scene source and tests select both complementary whole-class owners.
assert_exact_shards \
  "scene-targeted" \
  "src/Honua.Protocols/Scene/SceneServerEndpoints.cs" \
  '["Protocol and Host Components","Protocol Units","Scene","Scene I3S Resources"]'
assert_exact_shards \
  "scene-assets-targeted" \
  "src/Honua.Scene/Assets/HostedI3sSceneResourceProvider.cs" \
  '["Operator Eval Harness","Provider and AI Units","Protocol and Host Components","Protocol Units","Scene","Scene I3S Resources","Runtime Units","gRPC Protocol and Scene"]'
assert_exact_shards \
  "scene-tests-targeted" \
  "tests/dotnet/Honua.Protocols.Scene.Tests/Source/I3sProductionResourceEndpointTests.cs" \
  '["Scene","Scene I3S Resources"]'
assert_excludes_shard \
  "scene-excludes-featureserver" \
  "src/Honua.Protocols/Scene/SceneServerEndpoints.cs" \
  "FeatureServer Query Services and Replication"

# A Geocoding (GeocodeServer) change targets the dedicated Geocoding shard and
# excludes unrelated shards. Before this shard existed, geocoding source lived
# under the unmapped-source net AND its tests matched no shard filter, so any
# geocoding-only PR escalated to run_all while never running geocoding tests in
# a targeted run. This locks in that a geocoding change is now targeted.
assert_descriptor \
  "geocoding-targeted" \
  "src/Honua.Geocoding/Features/Geocoding/Domain/GeocodeMagicKey.cs" \
  "targeted" \
  "false" \
  "Geocoding"
assert_excludes_shard \
  "geocoding-excludes-imageserver" \
  "src/Honua.Server/Features/Geocoding/GeocodingHandler.cs" \
  "GeoServices ImageServer"

# Cross-cutting safety preserved: the shared test harness (TestKit /
# PostgresFixture / SeedRunner) and the shared canonical query pipeline in
# Honua.Core/Queries still escalate to run_all.
assert_descriptor \
  "testkit-still-run-all" \
  "tests/dotnet/Honua.TestKit.Postgres/PostgresFixture.cs" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"

assert_descriptor \
  "core-query-pipeline-still-run-all" \
  "src/Honua.Core/Core/Queries/FeatureQuery.cs" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"

# A brand-new, not-yet-mapped top-level protocol area (e.g. a future
# src/Honua.Protocols/Wcps/ landing before its shard is added) trips the
# unmapped-source safety net and runs run_all until an owning shard is mapped —
# never a silent skip.
assert_descriptor \
  "new-unmapped-protocol-run-all" \
  "src/Honua.Protocols/Wcps/WcpsEndpoints.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"

# SensorThings (STA) now HAS a shard (#1899): a change confined to it must route
# to the dedicated SensorThings shard (targeted), not run_all and not a silent
# skip. Before #1899 its tests matched no filter and never ran.
assert_descriptor \
  "sensorthings-targeted" \
  "src/Honua.Protocols/SensorThings/SensorThingsEndpoints.cs" \
  "targeted" \
  "false" \
  "SensorThings"

# The shared host-rendering pipeline (Honua.Hosting) is cross-cutting: a change
# there must run_all rather than mis-route to a single render protocol.
assert_descriptor \
  "hosting-rendering-run-all" \
  "src/Honua.Hosting/Features/Rendering/RasterMapRenderingPipeline.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"

# Supplemental modular dependencies must preserve unknown shared-area fallback.
assert_descriptor \
  "modular-geometry-dependency-preserves-fallback" \
  "src/Honua.Geometry/FutureGeometryService.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"
assert_descriptor \
  "modular-provider-dependency-preserves-fallback" \
  "src/Honua.Db/Postgres/Features/FutureUnknown.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"

# #2693: bounded operator paths observed in merge-train child 29142991789
# already had known test owners, but missing path ownership caused the entire
# cumulative descriptor to fall through to unmapped_source_change.
assert_descriptor \
  "hosting-tiles-targets-geometry" \
  "src/Honua.Hosting/Features/Tiles/TilePackageWriter.cs" \
  "targeted" \
  "false" \
  "Raster Serving Scene Geometry and Terrain"
assert_descriptor \
  "hosting-tiles-includes-imageserver" \
  "src/Honua.Hosting/Features/Tiles/TilePackageWriter.cs" \
  "targeted" \
  "false" \
  "GeoServices ImageServer"
assert_descriptor \
  "routing-feature-targets-naserver" \
  "src/Honua.Routing/Features/Routing/Providers/PgRoutingProvider.cs" \
  "targeted" \
  "false" \
  "GeoServices GPServer and NAServer"
# Capacity partitions: a GPServer diff selects all GPServer siblings.
assert_descriptor \
  "gpserver-source-targets-gpserver-endpoints" \
  "src/Honua.Protocols/GeoServices/GPServer/GPServerEndpoints.cs" \
  "targeted" \
  "false" \
  "GeoServices GPServer Endpoints"
assert_descriptor \
  "gpserver-source-targets-gpserver-naserver" \
  "src/Honua.Protocols/GeoServices/GPServer/GPServerEndpoints.cs" \
  "targeted" \
  "false" \
  "GeoServices GPServer and NAServer"
assert_descriptor \
  "gpserver-source-targets-soap" \
  "src/Honua.Protocols/GeoServices/GPServer/GPServerEndpoints.cs" \
  "targeted" \
  "false" \
  "GeoServices GPServer SOAP"
assert_descriptor \
  "gpserver-source-targets-durable-aliases" \
  "src/Honua.Protocols/GeoServices/GPServer/GPServerEndpoints.cs" \
  "targeted" \
  "false" \
  "GeoServices GPServer Durable and Aliases"
# 2026-09-14 capacity split: gRPC source selects both Operator Eval children
# (GrpcProcessServiceIntegrationTests stays in the parent); Scene tests only
# run in gRPC Protocol and Scene.
assert_descriptor \
  "grpc-source-targets-grpc-protocol-scene" \
  "src/Honua.Server/Features/Protocols/Grpc/HonuaFeatureService.cs" \
  "targeted" \
  "false" \
  "gRPC Protocol and Scene"
assert_descriptor \
  "grpc-source-targets-operator-eval" \
  "src/Honua.Server/Features/Protocols/Grpc/HonuaFeatureService.cs" \
  "targeted" \
  "false" \
  "Operator Eval Harness"
assert_descriptor \
  "grpc-tests-target-grpc-protocol-scene" \
  "tests/dotnet/Honua.Server.Tests/Features/Protocols/Grpc/SceneGrpcIntegrationTests.cs" \
  "targeted" \
  "false" \
  "gRPC Protocol and Scene"
assert_descriptor \
  "routing-feature-includes-server-tests-owner" \
  "src/Honua.Routing/Features/Routing/Providers/PgRoutingProvider.cs" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"
assert_descriptor \
  "imageserver-registry-targets-imageserver" \
  "src/Honua.Server/EndpointRegistry.ImageServer.cs" \
  "targeted" \
  "false" \
  "GeoServices ImageServer"
assert_descriptor \
  "imageserver-registry-includes-governance" \
  "src/Honua.Server/EndpointRegistry.ImageServer.cs" \
  "targeted" \
  "false" \
  "STAC and API Governance"
assert_descriptor \
  "naserver-pgrouting-test-targeted" \
  "tests/dotnet/Honua.Server.Tests/Routing/NAServerPgRoutingEndToEndTests.cs" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"
assert_descriptor \
  "routing-solver-test-targeted" \
  "tests/dotnet/Honua.Server.Tests/Routing/LocationAllocationSolverTests.cs" \
  "targeted" \
  "false" \
  "Core and Cloud Contracts"
assert_descriptor \
  "compact-tile-writer-test-targeted" \
  "tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/Tiles/CompactTilePackageWriterTests.cs" \
  "targeted" \
  "false" \
  "GeoServices Catalog and ImageServer Support"
assert_exact_shards \
  "measured-tile-routing-imageserver-batch" \
  "$(printf '%s\n%s\n%s\n%s' \
      'src/Honua.Hosting/Features/Tiles/CompactTilePackageWriter.cs' \
      'src/Honua.Routing/Features/Routing/Domain/RoutingModels.cs' \
      'src/Honua.Server/EndpointRegistry.ImageServer.cs' \
      'tests/dotnet/Honua.Server.Tests/Routing/NAServerPgRoutingEndToEndTests.cs')" \
  '["SensorThings Unit and Component","Protocol and Host Components","Provider and AI Units","Core and Cloud Contracts","Elevation and Terrain Analysis","GeoServices Catalog and ImageServer Support","GeoServices GPServer Durable and Aliases","GeoServices GPServer SOAP","GeoServices GPServer and NAServer","GeoServices ImageServer","GeoServices ImageServer Raster Rendering","GeoServices ImageServer Rendering and Support","Runtime Units","Protocol Units","Raster Serving Scene Geometry and Terrain","STAC and API Governance"]'

# Follow-up proof from draft PR #2700: pure routing tests share the Core and Cloud Contracts owner
# with the real pgRouting fixture and must not widen the canonical NAServer diff.
assert_exact_shards \
  "location-allocation-routing-batch" \
  "$(printf '%s\n%s\n%s' \
      'src/Honua.Routing/Features/Routing/Providers/LocationAllocationSolver.cs' \
      'src/Honua.Protocols/GeoServices/NAServer/NAServerParameterTranslation.cs' \
      'tests/dotnet/Honua.Server.Tests/Routing/LocationAllocationSolverTests.cs')" \
  '["Protocol and Host Components","Provider and AI Units","Core and Cloud Contracts","GeoServices GPServer Durable and Aliases","GeoServices GPServer SOAP","GeoServices GPServer and NAServer","Runtime Units","Protocol Units"]'

# #2712: migration 083 and the exact pgRouting TestKit fixture are bounded
# companions to the canonical Routing/NAServer slice. Keep other migrations
# and shared TestKit files on their existing fail-safe paths.
assert_exact_shards \
  "routing-profile-migration-owner" \
  "src/Honua.Server/Migrations/083_AddNetworkDatasetTravelProfiles.sql" \
  '["Core and Cloud Contracts"]'
assert_exact_shards \
  "routing-topology-lifecycle-migration-owner" \
  "src/Honua.Server/Migrations/084_CreateNetworkTopologyGenerations.sql" \
  '["Core and Cloud Contracts"]'
assert_exact_shards \
  "network-dataset-admin-exact-owner" \
  "tests/dotnet/Honua.Server.Tests/Features/Admin/NetworkDatasetAdminEndpointsTests.cs" \
  '["Server Features Admin Network and Jobs"]'
assert_descriptor \
  "network-dataset-admin-source-owner" \
  "src/Honua.Server/Features/Admin/NetworkDatasetAdminEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Network and Jobs"
assert_exact_shards \
  "pgrouting-fixture-owner" \
  "tests/dotnet/Honua.TestKit/PgRoutingFixture.cs" \
  '["Core and Cloud Contracts"]'
assert_exact_shards \
  "routing-profile-cumulative-batch" \
  "$(printf '%s\n%s\n%s\n%s\n%s' \
      'src/Honua.Routing/Features/Routing/Providers/NetworkDatasetRegistry.cs' \
      'src/Honua.Protocols/GeoServices/NAServer/NAServerEndpoints.cs' \
      'src/Honua.Server/Migrations/083_AddNetworkDatasetTravelProfiles.sql' \
      'tests/dotnet/Honua.TestKit/PgRoutingFixture.cs' \
      'tests/dotnet/Honua.Server.Tests/Routing/NetworkDatasetValidationTests.cs')" \
  '["Protocol and Host Components","Provider and AI Units","Core and Cloud Contracts","GeoServices GPServer Durable and Aliases","GeoServices GPServer SOAP","GeoServices GPServer and NAServer","Runtime Units","Protocol Units"]'
assert_exact_shards \
  "routing-topology-lifecycle-cumulative-batch" \
  "$(printf '%s\n%s\n%s\n%s' \
      'src/Honua.Routing/Features/Routing/Providers/PostgresNetworkDatasetStore.cs' \
      'src/Honua.Server/Migrations/084_CreateNetworkTopologyGenerations.sql' \
      'tests/dotnet/Honua.Server.Tests/Routing/NetworkTopologyLifecycleTests.cs' \
      'tests/dotnet/Honua.Server.Tests/Features/Admin/NetworkDatasetAdminEndpointsTests.cs')" \
  '["Protocol and Host Components","Provider and AI Units","Core and Cloud Contracts","GeoServices GPServer Durable and Aliases","GeoServices GPServer SOAP","GeoServices GPServer and NAServer","Runtime Units","Protocol Units","Server Features Admin Network and Jobs"]'
assert_descriptor \
  "unknown-migration-still-run-all" \
  "src/Honua.Server/Migrations/999_FutureUnmappedMigration.sql" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"
assert_descriptor \
  "unrelated-testkit-still-run-all" \
  "tests/dotnet/Honua.TestKit/FutureSharedFixture.cs" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"

# #2709: the four shards carved from the former Server Features Miscellaneous shard
# retained a shared source-path list after their filters diverged, so the Zarr
# registrar was routed to the one shard whose filter could actually discover its
# tests — then the Misc catch-all. #3271 gave Zarr (with COG and Coverages) a
# real owner, `Raster Serving Scene Geometry and Terrain`; the exclusions below still pin the carved shards
# out, and the exact-owner assertion now names the raster shard.
assert_exact_shards \
  "zarr-server-source-exact-owner" \
  "src/Honua.Server/Features/Protocols/Zarr/ZarrServiceCollectionExtensions.cs" \
  '["Raster Serving Scene Geometry and Terrain","Elevation and Terrain Analysis"]'
# Per-shard exclusion assertions for this path were dropped in #3229 as redundant
# against the exact-set assertion above; the same reasoning applies to the raster
# owners added below.

# #3271: the three raster-SERVING protocol adapters route to one owning shard.
# COG used to land in `Caching File Storage Styling and Infrastructure` (a cloud-provider/contract bucket) and
# Coverages in the Misc catch-all, so a raster-serving regression surfaced
# somewhere unrelated or inside a 60-minute shard. Coverages also carried the
# same #2709 leftover as Zarr — shards carved out of Misc kept its source path
# after their filters diverged — which the exact-set assertions below now pin.
assert_exact_shards \
  "cog-server-source-exact-owner" \
  "src/Honua.Server/Features/Protocols/Cog/CogEndpoints.cs" \
  '["Raster Serving Scene Geometry and Terrain","Elevation and Terrain Analysis"]'
assert_exact_shards \
  "coverages-server-source-exact-owner" \
  "src/Honua.Server/Features/Protocols/Coverages/Multidimensional/MultidimensionalCoverageEndpoints.cs" \
  '["Raster Serving Scene Geometry and Terrain","Elevation and Terrain Analysis"]'
# The test file itself also sits under the broad tests/.../Features/ prefix that
# the Misc catch-all family claims, so an exact-set assertion does not apply:
# assert INCLUSION of the new owner plus the exclusion that actually moved —
# Caching File Storage Styling and Infrastructure no longer runs COG.
assert_descriptor \
  "cog-test-source-includes-raster-serving" \
  "tests/dotnet/Honua.Server.Tests/Features/Protocols/Cog/CogEndpointTests.cs" \
  "targeted" \
  "false" \
  "Raster Serving Scene Geometry and Terrain"
assert_excludes_shard \
  "cog-test-source-excludes-cloud-contract" \
  "tests/dotnet/Honua.Server.Tests/Features/Protocols/Cog/CogEndpointTests.cs" \
  "Caching File Storage Styling and Infrastructure"

# Representative cumulative diff from #2702: shared raster changes retain the
# ImageServer/coverage/WCS owners, while the server Zarr registrar adds only its
# executable owner — the `Raster Serving Scene Geometry and Terrain` shard since #3271 (previously the Misc
# catch-all).
assert_exact_shards \
  "zarr-point-slice-cumulative-batch" \
  "$(printf '%s\n%s\n%s\n%s\n%s' \
      'src/Honua.Core/Core/Features/Raster/Abstractions/IZarrPointSliceReader.cs' \
      'src/Honua.Protocols/GeoServices/ImageServer/Handlers/ImageServerIdentifyHandler.cs' \
      'src/Honua.Protocols/GeoServices/ImageServer/ImageServerEndpoints.cs' \
      'src/Honua.Server/Features/Protocols/Zarr/ZarrServiceCollectionExtensions.cs' \
      'tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/ImageServer/ImageServerZarrTestFixture.cs')" \
  '["SensorThings Unit and Component","Protocol and Host Components","Provider and AI Units","Elevation and Terrain Analysis","GeoServices Catalog and ImageServer Support","GeoServices ImageServer","GeoServices ImageServer Raster Rendering","GeoServices ImageServer Rendering and Support","Runtime Units","Protocol Units","OGC API Tiles Coverages and Processes","OGC API Tiles Endpoints and CRS","Raster Serving Scene Geometry and Terrain","WFS"]'

# Narrowing Zarr must not remove the carved shards' actual feature-area paths.
assert_descriptor \
  "data-enrichment-source-retains-owner" \
  "src/Honua.Server/Features/DataEnrichment/DataEnrichmentServiceCollectionExtensions.cs" \
  "targeted" \
  "false" \
  "Server Features Data Enrichment and Capabilities"
assert_exact_shards \
  "streaming-source-exact-owners" \
  "src/Honua.Server/Features/Streaming/FeatureStreamEndpoints.cs" \
  '["Server Features Data Enrichment and Capabilities","Server Features Miscellaneous","Server Features Sharing","Server Features Sharing OAuth and Portal","Server Features Streaming Endpoints","Server Features Streaming Transports","Server Features Streaming Snapshot and Conformance","Server Features Capabilities"]'
assert_exact_shards \
  "streaming-test-exact-owners" \
  "tests/dotnet/Honua.Server.Tests/Features/Streaming/FeatureStreamSnapshotEndpointsTests.cs" \
  '["Server Features Miscellaneous","Server Features Spec Printing and Static Maps","Server Features Streaming Endpoints","Server Features Streaming Transports","Server Features Streaming Snapshot and Conformance"]'
for child in "Server Features Streaming Transports" "Server Features Streaming Endpoints"; do
  assert_descriptor "streaming-endpoint-test-${child}" \
    "tests/dotnet/Honua.Server.Tests/Features/Streaming/FeatureStreamEndpointsTests.cs" \
    "targeted" false "${child}"
done
assert_excludes_shard \
  "streaming-test-excludes-data-enrichment-sharing" \
  "tests/dotnet/Honua.Server.Tests/Features/Streaming/FeatureStreamSnapshotEndpointsTests.cs" \
  "Server Features Data Enrichment and Capabilities"
# Root Admin paths retain the Operations owner and every child of the
# measured Runtime/Layer Publishing partition.
assert_exact_shards \
  "root-admin-test-exact-owner" \
  "tests/dotnet/Honua.Server.Tests/Admin/LayerPublishingIntegrationTests.cs" \
  '["Server Features Admin Layer Publishing","Server Features Admin Layer Publishing 2","Server Features Admin Operations Endpoints","Server Features Admin Runtime Operations"]'
assert_exact_shards \
  "root-admin-endpoint-test-exact-owner" \
  "tests/dotnet/Honua.Server.Tests/AdminEndpointTests.cs" \
  '["Server Features Admin Layer Publishing","Server Features Admin Layer Publishing 2","Server Features Admin Operations Endpoints","Server Features Admin Runtime Operations"]'
assert_descriptor \
  "collaboration-source-retains-owner" \
  "src/Honua.Server/Features/Collaboration/FeatureLocks/FeatureLockServices.cs" \
  "targeted" \
  "false" \
  "Server Features Collaboration Mobile and Identity"
assert_excludes_shard \
  "collaboration-source-excludes-studio-child" \
  "src/Honua.Server/Features/Collaboration/FeatureLocks/FeatureLockServices.cs" \
  "Server Features Analytics Studio Export and Reporting"
assert_excludes_shard \
  "collaboration-source-excludes-analytics-child" \
  "src/Honua.Server/Features/Collaboration/FeatureLocks/FeatureLockServices.cs" \
  "Server Features Analytics Studio Export and Reporting"
assert_descriptor \
  "reporting-source-retains-owner" \
  "src/Honua.Server/Features/Reporting/AnalysisReportEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Analytics Studio Export and Reporting"
assert_excludes_shard \
  "reporting-source-excludes-collaboration-child" \
  "src/Honua.Server/Features/Reporting/AnalysisReportEndpoints.cs" \
  "Server Features Collaboration Mobile and Identity"
assert_descriptor \
  "spec-source-retains-owner" \
  "src/Honua.Server/Features/Spec/HonuaSpecService.cs" \
  "targeted" \
  "false" \
  "Server Features Spec Printing and Static Maps"

# Keep the safety net for a future unrelated Routing area; #2693 claims only
# the existing Features/Routing slice.
assert_descriptor \
  "unknown-routing-area-still-run-all" \
  "src/Honua.Routing/Features/Future/FutureRouter.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"

# ---------------------------------------------------------------------------
# targeted_override_prefixes guard (ADR-0037 targeting follow-up): endpoint-
# registration PLUMBING and shared Honua.Hosting FEATURE-AREA dirs route to a
# representative SMOKE / auth subset instead of run_all. The always-on
# architecture/governance guards (EndpointRegistry/OperationRegistry drift +
# coverage, proof-ledger; Honua.Architecture.Tests on the build job) run on
# every PR regardless and catch a registration mistake, so a smoke subset here
# is safe. These lock in the narrowed triggers against regression.
# ---------------------------------------------------------------------------

# EndpointRegistry.cs alone: registration plumbing -> smoke subset, NOT run_all,
# and NOT a silent skip. Includes the API/governance shard.
assert_descriptor \
  "endpoint-registry-plumbing-smoke" \
  "src/Honua.Server/EndpointRegistry.cs" \
  "targeted" \
  "false" \
  "STAC and API Governance"
assert_descriptor \
  "endpoint-registry-includes-mcp-sessions" \
  "src/Honua.Server/EndpointRegistry.cs" \
  "targeted" \
  "false" \
  "MCP and Sessions"
assert_excludes_shard \
  "endpoint-registry-excludes-wfs-endpoints" \
  "src/Honua.Server/EndpointRegistry.cs" \
  "WFS Endpoints"

# Program.cs (route registration) -> same smoke subset, NOT run_all.
assert_descriptor \
  "program-registration-smoke" \
  "src/Honua.Server/Program.cs" \
  "targeted" \
  "false" \
  "FeatureServer Query Services and Replication"
assert_descriptor \
  "program-registration-includes-mcp-sessions" \
  "src/Honua.Server/Program.cs" \
  "targeted" \
  "false" \
  "MCP and Sessions"

# Startup/JsonContextRegistration.cs sits under the infrastructure_paths prefix
# src/Honua.Server/Startup/ but the override must WIN so a JSON-context tweak
# routes to the smoke subset instead of forcing run_all.
assert_descriptor \
  "jsoncontext-registration-smoke" \
  "src/Honua.Server/Startup/JsonContextRegistration.cs" \
  "targeted" \
  "false" \
  "OData Core"
assert_descriptor \
  "jsoncontext-registration-includes-mcp-sessions" \
  "src/Honua.Server/Startup/JsonContextRegistration.cs" \
  "targeted" \
  "false" \
  "MCP and Sessions"

# The shared WMTS TopLeftCorner formatter has three bounded consumers. Keep a
# change to that exact file on the classic WMTS, OGC API Tiles, and ImageServer
# owners instead of tripping the unmapped shared-protocol run_all safety net.
assert_exact_shards \
  "shared-wmts-formatter-bounded-owners" \
  "src/Honua.Protocols/Ogc.Shared/Common/WmtsTileMatrixFormatting.cs" \
  '["GeoServices ImageServer","OGC API Tiles Coverages and Processes 1","OGC API Tiles Coverages and Processes 2","OGC API Tiles Coverages and Processes 3","OGC API Tiles Coverages and Processes 4","OGC Classic WMTS","Protocol and Host Components","Protocol Units"]'

# An endpoint-ADDING feature PR touches the registration plumbing AND a feature
# dir under a shard's paths: it runs the smoke subset PLUS that feature's owning
# shard (here GeoServices ImageServer), and is targeted, not run_all.
assert_descriptor \
  "endpoint-adding-feature-includes-feature-shard" \
  "$(printf '%s\n%s\n%s' \
      'src/Honua.Server/EndpointRegistry.cs' \
      'src/Honua.Server/Program.cs' \
      'src/Honua.Protocols/GeoServices/ImageServer/ImageServerEndpoints.cs')" \
  "targeted" \
  "false" \
  "GeoServices ImageServer"
assert_descriptor \
  "endpoint-adding-feature-includes-smoke" \
  "$(printf '%s\n%s' \
      'src/Honua.Server/EndpointRegistry.cs' \
      'src/Honua.Protocols/GeoServices/ImageServer/ImageServerEndpoints.cs')" \
  "targeted" \
  "false" \
  "MCP and Sessions"

# A Honua.Hosting/Features/Authentication/ change -> auth/security shards, NOT
# run_all and NOT a silent skip.
assert_descriptor \
  "hosting-authentication-auth-shards" \
  "src/Honua.Hosting/Features/Authentication/JwtBearerSupport.cs" \
  "targeted" \
  "false" \
  "Security and Authorization"
assert_descriptor \
  "hosting-authentication-includes-infrastructure-tests" \
  "src/Honua.Hosting/Features/Authentication/JwtBearerSupport.cs" \
  "targeted" \
  "false" \
  "Caching File Storage Styling and Infrastructure"
assert_excludes_shard \
  "hosting-authentication-excludes-featureserver" \
  "src/Honua.Hosting/Features/Authentication/JwtBearerSupport.cs" \
  "FeatureServer Query Services and Replication"

# A Honua.Hosting/Features/Security/ change -> same auth/security shards.
assert_descriptor \
  "hosting-security-auth-shards" \
  "src/Honua.Hosting/Features/Security/SecretReferenceResolver.cs" \
  "targeted" \
  "false" \
  "Security and Authorization"
assert_descriptor \
  "hosting-security-includes-infrastructure-tests" \
  "src/Honua.Hosting/Features/Security/SecretReferenceResolver.cs" \
  "targeted" \
  "false" \
  "Caching File Storage Styling and Infrastructure"

# Conservatism guards: the override must NOT widen run_all coverage. A NON-override
# Startup file (DI/host bootstrap core) must STILL run_all, and a generic unmapped
# Honua.Server source file must STILL run_all.
assert_descriptor \
  "startup-bootstrap-core-still-run-all" \
  "src/Honua.Server/Startup/InfrastructureCompositionRoot.cs" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"
assert_descriptor \
  "non-override-hosting-feature-still-run-all" \
  "src/Honua.Hosting/Features/Caching/HostResponseCache.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"

# A registration override mixed with a genuinely cross-cutting Core and Cloud Contracts change still
# escalates to run_all (the Core and Cloud Contracts file is not override-claimed): override must not
# mask a real infrastructure change.
assert_descriptor \
  "override-plus-core-still-run-all" \
  "$(printf '%s\n%s' \
      'src/Honua.Server/Startup/JsonContextRegistration.cs' \
      'src/Honua.Core/Core/Queries/FeatureQuery.cs')" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"

# ---------------------------------------------------------------------------
# #1897 src-dir->shard mapping (follow-up to #2035): mapping each feature's
# SOURCE tree to the shard(s) whose filter runs its tests stops the
# unmapped_source_change run_all from firing on normal feature PRs. These lock
# in the four MEASURED regressions (#1939/#1944/#1961/#1963) — each must now be
# targeted AND must include the shard that runs its OWN feature's tests.
# ---------------------------------------------------------------------------

# Capability registry changes are covered by the always-on Core and Cloud Contracts foundation tests,
# the server capability projection tests, and the admin feature-overview projection.
# They must not trigger the 50+ shard unmapped-source fallback.
assert_descriptor \
  "core-capability-registry-targeted" \
  "src/Honua.Core/Core/Features/Capabilities/CapabilityRegistry.cs" \
  "targeted" \
  "false" \
  "Server Features Data Enrichment and Capabilities"
assert_descriptor \
  "core-capability-registry-includes-admin-governance" \
  "src/Honua.Core/Core/Features/Capabilities/CapabilityRegistry.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Catalog and Configuration"
assert_excludes_shard \
  "core-capability-registry-excludes-unrelated-admin-operations" \
  "src/Honua.Core/Core/Features/Capabilities/CapabilityRegistry.cs" \
  "Server Features Admin Runtime Operations"

# src/Honua.Core/Core/Features/Raster/ is the shared raster pipeline
# adapted by ImageServer + OGC API Coverages + Wcs(WFS). A raster change targets
# those raster-rendering shards (incl. GeoServices ImageServer which runs the
# ImageServer raster-sampling tests), NOT run_all.
assert_descriptor \
  "raster-core-targeted" \
  "src/Honua.Core/Core/Features/Raster/ZarrParser/ZarrMetadataExtractor.cs" \
  "targeted" \
  "false" \
  "GeoServices ImageServer"
assert_excludes_shard \
  "raster-core-excludes-featureserver" \
  "src/Honua.Core/Core/Features/Raster/ZarrParser/ZarrMetadataExtractor.cs" \
  "FeatureServer Query Services and Replication"

# #1944 collaboration: src/Honua.Server/Features/Collaboration/ (and the Core and Cloud Contracts
# slice) is owned by the Server Features Miscellaneous catch-all (Features.Collaboration.*
# tests). A collaboration change targets that shard, NOT run_all.
assert_descriptor \
  "collaboration-targeted" \
  "$(printf '%s\n%s' \
      'src/Honua.Core/Core/Features/Collaboration/FeatureLocks/FeatureEditGuard.cs' \
      'src/Honua.Server/Features/Collaboration/FeatureLocks/FeatureLockServices.cs')" \
  "targeted" \
  "false" \
  "Server Features Miscellaneous"

# #1961 output-formats: the shared format/geometry host services in
# src/Honua.Hosting/Features/Services/ (GeoParquet writer, GeometryService,
# SpatialReference/Raster helpers) are mapped to every query/format consumer
# shard (FeatureServer/OData/OGC Features/WFS families, Infra & Security which
# runs GeometryService/RasterParsingHelpers tests, Server Features Miscellaneous which
# runs Export/FeatureStore, and Core and Cloud Contracts). A change there is targeted across that
# consumer set, NOT run_all — and includes the FeatureServer query shard that
# the #1961 FeatureServerQueryHandler change exercises.
assert_descriptor \
  "hosting-output-format-services-targeted" \
  "$(printf '%s\n%s' \
      'src/Honua.Hosting/Features/Services/GeoParquetFeatureWriter.cs' \
      'src/Honua.Protocols/GeoServices/FeatureServer/FeatureServerQueryHandler.cs')" \
  "targeted" \
  "false" \
  "FeatureServer Query Services and Replication"
# Its own OData query path is included too.
assert_descriptor \
  "hosting-output-format-services-includes-odata" \
  "src/Honua.Hosting/Features/Services/GeoParquetFeatureWriter.cs" \
  "targeted" \
  "false" \
  "OData Core"

# The cross-protocol read parity suite (Features.ProtocolParity) runs in Server Features
# Miscellaneous 8, so a change to one protocol's read, query or serialization source alone
# must select that shard. Its capacity siblings carry the same paths, as every split child does.
for changed in \
  src/Honua.Protocols/OgcApi/Features/OgcFeaturesQueryHandler.Csv.cs \
  src/Honua.Protocols/OgcClassic/Wfs20/Services/Wfs20Handler.GetFeature.cs \
  src/Honua.Protocols/OData/Features/ODataStreamingQueryHandler.Writing.cs \
  src/Honua.Protocols/Stac/Services/StacMappingService.cs \
  src/Honua.Protocols/GeoServices/FeatureServer/Services/QueryFormatters.cs \
  src/Honua.Server/Features/Protocols/Grpc/GrpcConversionHelpers.cs \
  src/Honua.Ai/Features/Protocols/Mcp/Mcp/MapTools/QueryFeaturesTool.cs; do
  assert_descriptor "protocol-read-source-runs-parity-${changed##*/}" "${changed}" \
    "targeted" false "Server Features Miscellaneous 8"
done
assert_excludes_shard \
  "protocol-edit-source-skips-parity" \
  "src/Honua.Protocols/OgcApi/Features/OgcFeaturesTransactionHandler.cs" \
  "Server Features Miscellaneous 8"

# oauth: the GeoServices Sharing source (src/Honua.Protocols/GeoServices/
# Sharing/) is owned by the Server Features Miscellaneous catch-all (Features.Sharing.*),
# the Admin OAuth endpoints by the Admin & Console shard (Features.Admin.*), and
# the Hosting/Features/Authentication override routes to the auth/security
# shards. The combined PR is targeted, NOT run_all, and runs its own tests'
# shards (Server Features Admin Authentication and Credentials for OAuthClientEndpointsTests).
assert_descriptor \
  "oauth-sharing-source-targeted" \
  "src/Honua.Protocols/GeoServices/Sharing/SharingOAuth2Endpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Miscellaneous"
assert_descriptor \
  "oauth-admin-endpoints-targeted" \
  "src/Honua.Server/Features/Admin/OAuthClientEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Authentication and Credentials"
assert_descriptor \
  "admin-api-key-targeted" \
  "src/Honua.Server/Features/Admin/AdminApiKeyEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Authentication and Credentials"
assert_descriptor \
  "tenant-admin-targeted" \
  "src/Honua.Server/Features/Admin/TenantAdminEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Authorization"
assert_descriptor \
  "shared-admin-endpoints-own-authentication-tests" \
  "src/Honua.Server/Features/Admin/AdminEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Authentication and Credentials"
assert_descriptor \
  "identity-admin-owns-platform-provider-tests" \
  "src/Honua.Server/Features/Admin/IdentityAdminEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Platform and Connections"
assert_descriptor \
  "tile-cache-source-owns-service-tests" \
  "src/Honua.Server/Features/Admin/TileOperations/TileCacheJobService.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "configuration-redactor-owns-unit-tests" \
  "src/Honua.Server/Features/Admin/Services/ConfigurationSecretRedactor.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "external-service-discovery-owns-unit-tests" \
  "src/Honua.Server/Features/Admin/Services/ExternalServiceDiscoveryService.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "deploy-control-targeted" \
  "src/Honua.Server/Features/Admin/DeployControlEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Release Control"
assert_descriptor \
  "deploy-control-includes-admin-authorization" \
  "src/Honua.Server/Features/Admin/DeployControlEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Authorization"
assert_descriptor \
  "secure-connection-targeted" \
  "src/Honua.Server/Features/Admin/SecureConnectionEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Platform and Connections"
assert_descriptor \
  "federation-admin-targeted" \
  "src/Honua.Server/Features/Admin/Federation/FederationEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Governance and Sharing"
for child in "OData Core Endpoints" "OData Core"; do
  for source in "src/Honua.Server/Program.cs" "tests/dotnet/Honua.Protocols.OData.Tests/Source/ODataEndpointTests.cs"; do
    assert_descriptor "odata-core-capacity-${child}-${source}" "${source}" "targeted" "false" "${child}"
  done
done
for child in "Server Features Console Sessions and Access" "Server Features Console and Alerts"; do
  assert_descriptor \
    "console-session-targeted-${child}" \
    "src/Honua.Server/Features/Console/ConsoleSessionEndpoints.cs" \
    "targeted" \
    "false" \
    "${child}"
done
assert_descriptor \
  "feature-overview-targeted" \
  "src/Honua.Server/Features/Admin/FeatureOverviewEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Catalog and Configuration"
assert_descriptor \
  "alert-admin-targeted" \
  "src/Honua.Server/Features/Admin/AlertAdminEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "alert-admin-includes-admin-authorization" \
  "src/Honua.Server/Features/Admin/AlertAdminEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Authorization"
assert_descriptor \
  "proposal-source-includes-agentic-ops-owner" \
  "src/Honua.Server/Features/Admin/ProposalEndpoints.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "proposal-model-includes-agentic-ops-owner" \
  "src/Honua.Server/Features/Admin/Models/ProposalModels.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "alert-source-includes-agentic-ops-owner" \
  "src/Honua.Server/Features/Alerts/AlertDispatchBackgroundService.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "alert-core-includes-agentic-ops-owner" \
  "src/Honua.Core/Core/Features/Alerts/Domain/AlertModels.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "alert-postgres-includes-agentic-ops-owner" \
  "src/Honua.Db/Postgres/Features/Alerts/PostgresAlertDispatchStore.cs" \
  "targeted" \
  "false" \
  "Server Features Admin Integrations and Automation"
assert_descriptor \
  "authorization-core-includes-studio-owner" \
  "src/Honua.Core/Core/Features/Authorization/PermissionResolver.cs" \
  "targeted" \
  "false" \
  "Server Features Analytics Studio Export and Reporting"
assert_descriptor \
  "authorization-postgres-includes-studio-owner" \
  "src/Honua.Db/Postgres/Features/Authorization/PostgresRlsPolicyStore.cs" \
  "targeted" \
  "false" \
  "Server Features Analytics Studio Export and Reporting"
assert_descriptor \
  "forms-core-includes-studio-owner" \
  "src/Honua.Core/Core/Features/Forms/Packages/FormPackageContracts.cs" \
  "targeted" \
  "false" \
  "Server Features Analytics Studio Export and Reporting"
assert_descriptor \
  "forms-postgres-includes-studio-owner" \
  "src/Honua.Db/Postgres/Features/Forms/PostgresFormPackageStore.cs" \
  "targeted" \
  "false" \
  "Server Features Analytics Studio Export and Reporting"

# A Server/Features/Infrastructure FEATURE subdir (ControlPlane/Errors/Helpers)
# maps to Caching File Storage Styling and Infrastructure (Features.Infrastructure.* tests), NOT run_all —
# while the shared host-wiring subdirs (Hosting/Middleware/Services/Monitoring)
# still escalate via infrastructure_paths (asserted below).
assert_descriptor \
  "infra-feature-controlplane-targeted" \
  "src/Honua.Server/Features/Infrastructure/ControlPlane/DeployWorkflowService.cs" \
  "targeted" \
  "false" \
  "Caching File Storage Styling and Infrastructure"
# The deploy/coordinated-release/telemetry ControlPlane source actually lives at
# src/Honua.Server/Features/ControlPlane/ (sibling of Features/Infrastructure/),
# while its tests live under tests/.../Features/Infrastructure/ControlPlane/. That
# path is claimed by the Caching File Storage Styling and Infrastructure shard so a reconciler/telemetry change
# targets it instead of tripping the unmapped-source run_all net.
assert_descriptor \
  "controlplane-source-targeted" \
  "src/Honua.Server/Features/ControlPlane/DeployWorkflowReconciler.cs" \
  "targeted" \
  "false" \
  "Caching File Storage Styling and Infrastructure"
assert_descriptor \
  "core-caching-targeted-to-split-child" \
  "src/Honua.Core/Core/Features/Caching/CacheOptions.cs" \
  "targeted" \
  "false" \
  "Caching File Storage Styling and Infrastructure"
assert_descriptor \
  "file-storage-targeted-to-split-child" \
  "src/Honua.Server/Features/FileStorage/FileStorageServiceCollectionExtensions.cs" \
  "targeted" \
  "false" \
  "Caching File Storage Styling and Infrastructure"
assert_descriptor \
  "styling-targeted-to-split-child" \
  "src/Honua.Server/Features/Styling/OgcStyleProjection.cs" \
  "targeted" \
  "false" \
  "Caching File Storage Styling and Infrastructure"
assert_descriptor \
  "infra-hosting-wiring-still-run-all" \
  "src/Honua.Server/Features/Infrastructure/Hosting/FeatureRegistrationExtensions.cs" \
  "infrastructure_change" \
  "true" \
  "Core and Cloud Contracts"

# Cross-cutting Core and Cloud Contracts feature trees NOT mapped to a shard still run_all (the
# unmapped-source net): e.g. src/Honua.Core/Core/Features/Geometry/ has no owning
# shard and must not be silently narrowed.
assert_descriptor \
  "core-geometry-feature-still-run-all" \
  "src/Honua.Core/Core/Features/Geometry/GeometryOperations.cs" \
  "unmapped_source_change" \
  "true" \
  "Core and Cloud Contracts"

# ---------------------------------------------------------------------------
# #1899 guard, BOTH directions:
#
#   1. Every Honua.Server.Tests class must be claimed by at least one shard
#      filter (in the correct test assembly) or it never runs in CI. A new test
#      class in an unmapped namespace fails CI here instead of silently never
#      running.
#   2. Every shard filter — and every individual clause inside it — must select
#      at least one test. `dotnet test --filter` exits 0 when nothing matches,
#      so a filter naming a renamed/moved/deleted namespace runs ZERO tests and
#      PASSES: CI stays green while that coverage silently disappears. Because
#      filters are typically an OR of many clauses, one dead clause is invisible
#      at shard level, so the check is clause-level. Filters that cannot be
#      resolved statically are reported as failures, never passed by default.
# ---------------------------------------------------------------------------
if [[ -n "${PYTHON_BIN}" ]]; then
echo "Checking flake-hunt report contract..."
# The nightly flake hunt reads the same shard definitions; its summarizer decides
# what counts as a flake candidate and whether the evidence is complete enough to
# report at all. Untested, it silently emits an empty green report.
run_fixture scripts/ci/summarize-flaky-detection.test.py "${PYTHON_BIN}" scripts/ci/summarize-flaky-detection.test.py
run_fixture scripts/ci/test-workflow-input-hardening.py "${PYTHON_BIN}" scripts/ci/test-workflow-input-hardening.py
run_fixture scripts/ci/test-workflow-token-permissions.py "${PYTHON_BIN}" scripts/ci/test-workflow-token-permissions.py

echo "Checking shard headroom audit and its drain guard..."
# #3204: the audit decides whether a shard still has room, and its
# --max-utilization guard is what names a crowded shard on the PR that fills it.
# Untested, a wrong "latest run" reading would silently stop reporting.
run_fixture scripts/ci/audit-shard-headroom.test.py "${PYTHON_BIN}" scripts/ci/audit-shard-headroom.test.py
run_fixture scripts/ci/fixtures/validate-shard-timing-plan.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-shard-timing-plan.py

echo "Checking shard filter/test-class coverage in both directions..."
  run_fixture scripts/ci/test-governance-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-governance-capacity-partition.py
run_fixture scripts/ci/test-geoservices-support-partition.py "${PYTHON_BIN}" scripts/ci/test-geoservices-support-partition.py
run_fixture scripts/ci/test-admin-authorization-partition.py "${PYTHON_BIN}" scripts/ci/test-admin-authorization-partition.py
run_fixture scripts/ci/test-admin-runtime-partition.py "${PYTHON_BIN}" scripts/ci/test-admin-runtime-partition.py
run_fixture scripts/ci/test-wms-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-wms-capacity-partition.py
run_fixture scripts/ci/test-featureserver-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-featureserver-capacity-partition.py
run_fixture scripts/ci/test-mcp-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-mcp-capacity-partition.py
run_fixture scripts/ci/test-console-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-console-capacity-partition.py
run_fixture scripts/ci/test-odata-core-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-odata-core-capacity-partition.py
run_fixture scripts/ci/test-full-run-capacity-partitions.py "${PYTHON_BIN}" scripts/ci/test-full-run-capacity-partitions.py
run_fixture scripts/ci/test-pr-owner-coverage.py "${PYTHON_BIN}" scripts/ci/test-pr-owner-coverage.py
run_fixture scripts/ci/test-shard-image-selection.py "${PYTHON_BIN}" scripts/ci/test-shard-image-selection.py
run_fixture scripts/ci/test-replica-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-replica-capacity-partition.py
run_fixture scripts/ci/test-streaming-capacity-partition.py "${PYTHON_BIN}" scripts/ci/test-streaming-capacity-partition.py
run_fixture scripts/ci/test-live-output-capacity-partitions.py "${PYTHON_BIN}" scripts/ci/test-live-output-capacity-partitions.py
run_fixture scripts/ci/check-server-test-shard-coverage.test.py "${PYTHON_BIN}" scripts/ci/check-server-test-shard-coverage.test.py
run_fixture scripts/ci/check-server-test-shard-coverage.py "${PYTHON_BIN}" scripts/ci/check-server-test-shard-coverage.py \
  --assert-owner \
    "Honua.Server.Tests.Import.GeoJsonPreviewValidationTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "File and Raster Import 3" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms.CatalogCapabilitiesMetadataTests" \
    "tests/dotnet/Honua.Protocols.OgcClassic.Tests/Honua.Protocols.OgcClassic.Tests.csproj" \
    "OGC Classic Maps Supporting" \
  --assert-owner \
    "Honua.Server.Tests.Features.Styling.OgcStylesEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Styling Styles Endpoints" \
  --assert-owner \
    "Honua.Server.Tests.Features.Styling.OgcStylesDepthTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Styling Depth and Catalog" \
  --assert-owner \
    "Honua.Server.Tests.Features.Styling.StyleCatalogPhase2Tests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Styling Depth and Catalog" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Api.Styles.OgcStylesCaseAuthorizationTests" \
    "tests/dotnet/Honua.Protocols.OgcApi.UnitTests/Honua.Protocols.OgcApi.UnitTests.csproj" \
    "Protocol Units" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps.OgcMapsBasicTests" \
    "tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj" \
    "OGC API Maps Basic and Conformance" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps.OgcMapsConformanceTests" \
    "tests/dotnet/Honua.Protocols.OgcApi.ComponentTests/Honua.Protocols.OgcApi.ComponentTests.csproj" \
    "Protocol and Host Components" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps.OgcMapsParameterValidationTests" \
    "tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj" \
    "OGC API Maps Rendering and Records 2" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Api.Records.OgcRecordsEndpointTests" \
    "tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj" \
    "OGC API Maps Rendering and Records 1" \
  --assert-owner \
    "Honua.Protocols.Ogc.Classic.Wps20.Wps20ConformanceEchoTests" \
    "tests/dotnet/Honua.Protocols.OgcClassic.Tests/Honua.Protocols.OgcClassic.Tests.csproj" \
    "WFS 8" \
  `# Method-split classes (including Wps20EndpointsTests, ImageServerEndpointsTests and` \
  `# SceneGrpcIntegrationTests) are pinned by shard_partitions, full-run-capacity and` \
  `# real-inventory tests above.` \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.Tiles.CompactTilePackageWriterTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.UnitTests/Honua.Protocols.GeoServices.UnitTests.csproj" \
    "Protocol Units" \
  --assert-owner \
    "Honua.Server.Tests.PatchConcurrencyTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Core Mutation Concurrency" \
  --assert-owner \
    "Honua.Server.Tests.CrsTransformationCorrectnessTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Core OGC Features and CRS" \
  --assert-owner \
    "Honua.Server.Tests.AdvancedSpatialQueryTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Core Spatial Query and Streaming" \
  --assert-owner \
    "Honua.Server.Tests.Comprehensive.ApiSurfaceComplianceTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "STAC and API Governance 2" \
  --assert-owner \
    "Honua.Server.Tests.Comprehensive.TestQualityValidationTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "STAC and API Governance 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Stac.StacItemsTests" \
    "tests/dotnet/Honua.Protocols.Stac.Tests/Honua.Protocols.Stac.Tests.csproj" \
    "STAC Items and Collections" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Stac.StacCollectionsTests" \
    "tests/dotnet/Honua.Protocols.Stac.Tests/Honua.Protocols.Stac.Tests.csproj" \
    "STAC Items and Collections" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Stac.StacSearchTests" \
    "tests/dotnet/Honua.Protocols.Stac.Tests/Honua.Protocols.Stac.Tests.csproj" \
    "STAC Protocol 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Stac.RetiredHostedSampleTests" \
    "tests/dotnet/Honua.Protocols.Stac.Tests/Honua.Protocols.Stac.Tests.csproj" \
    "STAC Protocol 2" \
  `# #3204 September 2026 shard-headroom rebalance: pin one class on each side of` \
  `# every capacity split, so a later filter edit cannot quietly move a heavy` \
  `# class back onto the shard the split took it off (or orphan it entirely).` \
  --assert-owner \
    "Honua.Server.Tests.Features.SpatialAnalytics.SpatialAnalyticsRestTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Analytics Studio Export and Reporting 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Identity.ScimProvisioningEndpointsTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Identity" \
  --assert-owner \
    "Honua.Server.Tests.Features.Mobile.FieldCollection.FieldCollectionSyncEndpointsTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Collaboration Mobile and Identity 1" \
  --assert-owner \
    "Honua.Server.Tests.Import.GeoservicesImportEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Migration Source Imports" \
  --assert-owner \
    "Honua.Server.Tests.Import.ImportJobExecutorTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "File and Raster Import 1" \
  --assert-owner \
    "Honua.Server.Tests.Import.ToolboxTranslationEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Migration 1" \
  --assert-owner \
    "Honua.Server.Tests.Import.ImportProgressRepairTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Migration 3" \
  --assert-owner \
    "Honua.Server.Tests.Import.ImportExecutionJobQueueTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Migration 3" \
  --assert-owner \
    "Honua.Server.Tests.Import.StreamingImportTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Cloud and Streaming Import 2" \
  --assert-owner \
    "Honua.Server.Tests.Import.RasterImportEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "File and Raster Import 3" \
  --assert-owner \
    "Honua.Server.Tests.Features.Capabilities.CapabilityManifestEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Capabilities" \
  --assert-owner \
    "Honua.Server.Tests.Features.DataEnrichment.DataEnrichmentJobIntegrationTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Data Enrichment and Capabilities" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Elevation.ElevationEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Elevation and Terrain Analysis" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Cog.CogEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Raster Serving Scene Geometry and Terrain 2" \
  --assert-owner \
    "Honua.Server.Tests.Features.Streaming.FeatureStreamAdmissionTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Streaming Endpoints 3" \
  --assert-owner \
    "Honua.Server.Tests.StreamingFeatureServerEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Core Spatial Query and Streaming" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.MapServer.MapServerEndpointTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj" \
    "GeoServices MapServer" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.MapServer.MapServerExportEndpointTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj" \
    "GeoServices MapServer Export" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.MapServer.MapServerIdentifyEndpointTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj" \
    "GeoServices MapServer Identify" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.GPServer.GPServerEndpointTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj" \
    "GeoServices GPServer Endpoints" \
  --assert-owner \
    "Honua.Server.Tests.Features.Geoprocessing.GrpcProcessServiceIntegrationTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Operator Eval Harness 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Eval.EvalHarnessTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Operator Eval Harness 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer.VersionManagementServerEndpointTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj" \
    "GeoServices Versioning 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.MapServer.MapServerDynamicJoinTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj" \
    "GeoServices Geometry VectorTile and Versioning 4" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.OData.ODataErrorHandlingTests" \
    "tests/dotnet/Honua.Protocols.OData.Tests/Honua.Protocols.OData.Tests.csproj" \
    "OData Errors and Conformance" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.OData.ODataEndpointTests" \
    "tests/dotnet/Honua.Protocols.OData.Tests/Honua.Protocols.OData.Tests.csproj" \
    "OData Core Endpoints" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.OData.ODataFilterFunctionTests" \
    "tests/dotnet/Honua.Protocols.OData.Tests/Honua.Protocols.OData.Tests.csproj" \
    "OData Pagination and Spatial" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.OData.ODataFilterMatrixTests" \
    "tests/dotnet/Honua.Protocols.OData.Tests/Honua.Protocols.OData.Tests.csproj" \
    "OData Advanced and Filters" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles.OgcTilesEndpointTests" \
    "tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj" \
    "OGC API Tiles Endpoints and CRS" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Ogc.Api.Processes.OgcProcessesDismissJobTests" \
    "tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj" \
    "OGC API Tiles Coverages and Processes 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Mcp.McpBearerAuthenticationTests" \
    "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj" \
    "MCP Authentication and Governance" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Mcp.McpEndpointIntegrationTests" \
    "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj" \
    "MCP Endpoints" \
  --assert-owner \
    "Honua.Server.Tests.Routing.NAServerPgRoutingEndToEndTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Core and Cloud Contracts 4" \
  --assert-owner \
    "Honua.Server.Tests.Routing.NetworkDatasetValidationTests" \
    "tests/dotnet/Honua.Routing.UnitTests/Honua.Routing.UnitTests.csproj" \
    "Runtime Units" \
  --assert-owner \
    "Honua.Server.Tests.Routing.PgRoutingProviderIntegrationTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Core and Cloud Contracts 4" \
  --assert-owner \
    "Honua.Server.Tests.Import.PostgresMigrationStyleApplicatorTests" \
    "tests/dotnet/Honua.Db.Postgres.UnitTests/Honua.Postgres.UnitTests.csproj" \
    "Provider and AI Units" \
  --assert-owner \
    "Honua.Server.Tests.Features.Admin.AdminAuthEndpointsTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Admin Authentication and Credentials" \
  --assert-owner \
    "Honua.Server.Tests.Features.Admin.UserManagementEndpointsTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Admin Authorization 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Admin.PlatformAdminEndpointsTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Admin Platform and Connections" \
  --assert-owner \
    "Honua.Server.Tests.Features.Admin.ConfigurationSecretRedactorTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Admin Integrations and Automation 4" \
  --assert-owner \
    "Honua.Server.Tests.Features.Admin.AlertAdminEndpointsTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Admin Alert Endpoints" \
  --assert-owner \
    "Honua.Server.Tests.Features.Admin.AgenticOpsLoopDeadLetterE2eTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Admin Integrations and Automation 2" \
  `# Synthetic probe, not a real class (#2709): proves an unknown future` \
  `# Features.Protocols.* namespace still falls through to the Server Features` \
  `# Misc catch-all. --assert-route skips the class-exists check that` \
  `# --assert-owner applies; it must not be used for a class that does exist.` \
  --assert-route \
    "Honua.Server.Tests.Features.Protocols.Future.FutureEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Miscellaneous 8" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Mcp.McpBearerAuthenticationTests" \
    "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj" \
    "MCP Authentication and Governance" \
  `# --- #3259: the 20 classes that matched no shard filter and never ran ---` \
  `# Honua.Ai.Tests assembly -> MCP and Sessions family.` \
  --assert-owner \
    "Honua.Ai.Tests.Capabilities.CapabilityRegistryConformanceTests" \
    "tests/dotnet/Honua.Ai.UnitTests/Honua.Ai.UnitTests.csproj" \
    "Provider and AI Units" \
  --assert-owner \
    "Honua.Ai.Tests.Capabilities.McpRegistryCompositionTests" \
    "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj" \
    "MCP and Sessions 2" \
  `# ADR-0076 (#3255) retired the server-side generation families, deleting` \
  `# AnalysisGenerationServiceTests along with them, so the #3259 owner` \
  `# assertion for that class is dropped rather than repointed.` \
  --assert-owner \
    "Honua.Server.Tests.Features.Infrastructure.Rendering.RasterRenderingUnavailableExceptionTests" \
    "tests/dotnet/Honua.Ai.UnitTests/Honua.Ai.UnitTests.csproj" \
    "Provider and AI Units" \
  `# Edit-owner coverage belongs to the GeoServices assembly, not Server.Tests.` \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.EditOwnerSubjectTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj" \
    "FeatureServer Editing and Relationships" \
  `# Honua.Protocols.GeoServices.Tests assembly: two classes use the` \
  `# Honua.Protocols.GeoServices.Tests.Source.* namespace root instead of the` \
  `# Honua.Server.Tests.Features.Protocols.GeoServices.* root every filter used.` \
  --assert-owner \
    "Honua.Protocols.GeoServices.Tests.Source.FeatureServer.GeoServicesGeometryConverterAuditTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.UnitTests/Honua.Protocols.GeoServices.UnitTests.csproj" \
    "Protocol Units" \
  --assert-owner \
    "Honua.Protocols.GeoServices.Tests.Source.FeatureServer.Services.FeatureQuantizerTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.UnitTests/Honua.Protocols.GeoServices.UnitTests.csproj" \
    "Protocol Units" \
  --assert-owner \
    "Honua.Protocols.GeoServices.Tests.Source.ImageServer.ImageServerRenderingRuleMappingTests" \
    "tests/dotnet/Honua.Protocols.GeoServices.UnitTests/Honua.Protocols.GeoServices.UnitTests.csproj" \
    "Protocol Units" \
  `# Honua.Server.Tests assembly. AlertNotificationRateLimiterTests was swallowed` \
  `# by the Admin-family '!~RateLimit' exclusion, now narrowed to` \
  `# '!~Honua.Server.Tests.Features.Admin.RateLimit'.` \
  --assert-owner \
    "Honua.Server.Tests.Features.Alerts.AlertNotificationRateLimiterTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Server Features Console and Alerts 2" \
  --assert-owner \
    "Honua.Server.Tests.Import.AwsS3ShapefileImportTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Cloud and Streaming Import 2" \
  --assert-owner \
    "Honua.Server.Tests.Import.AwsS3UploadProgressTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Cloud and Streaming Import 2" \
  --assert-owner \
    "Honua.Server.Tests.Import.AzureBlobShapefileImportTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Cloud and Streaming Import 2" \
  --assert-owner \
    "Honua.Server.Tests.Import.ImportValidationErrorMessageTests" \
    "tests/dotnet/Honua.Import.UnitTests/Honua.Import.UnitTests.csproj" \
    "Runtime Units" \
  `# The FileImport clause '~Honua.Server.Tests.Import.EmulatorCloudStorage' was` \
  `# dangling: the classes in EmulatorCloudStorageImportTests.cs are named` \
  `# EmulatorAwsS3CloudStorageImportTests / EmulatorAzureBlobCloudStorageImportTests,` \
  `# so no FQN ever contained 'Import.EmulatorCloudStorage'. Narrowed to` \
  `# '~Honua.Server.Tests.Import.Emulator', which claims both.` \
  --assert-owner \
    "Honua.Server.Tests.Import.EmulatorAwsS3CloudStorageImportTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Cloud and Streaming Import 2" \
  --assert-owner \
    "Honua.Server.Tests.Import.EmulatorAzureBlobCloudStorageImportTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Cloud and Streaming Import 2" \
  `# #3271 Raster Serving Scene Geometry and Terrain: the three raster-serving namespaces are pinned to the` \
  `# shard that now owns them, so a rename back into the Misc catch-all or the` \
  `# Caching File Storage Styling and Infrastructure bucket fails here rather than silently re-hiding them.` \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Cog.CogEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Raster Serving Scene Geometry and Terrain 2" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Zarr.ZarrEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Raster Serving Scene Geometry and Terrain 2" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Zarr.DatacubeTileEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Raster Serving Scene Geometry and Terrain 1" \
  --assert-owner \
    "Honua.Server.Tests.Features.Protocols.Coverages.Multidimensional.MultidimensionalCoverageEndpointTests" \
    "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj" \
    "Raster Serving Scene Geometry and Terrain 1"
else
  echo "⚠️  Skipping shard filter/test-class coverage checks (no working Python 3: tried python3/python/py)"
fi

echo "Validating .NET Foundation Tests family split..."
run_fixture scripts/ci/validate-foundation-families.sh scripts/ci/validate-foundation-families.sh

echo "Validating shared-router local test feedback..."
if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-local-test-feedback.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-local-test-feedback.py
  run_fixture scripts/ci/fixtures/validate-pr-gate-checks.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pr-gate-checks.py
  run_fixture scripts/ci/fixtures/validate-pr-lints.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pr-lints.py
else
  echo "⚠️  Skipping local feedback fixtures (no working Python 3)."
fi

if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-rename-selection.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-rename-selection.py
  run_fixture scripts/ci/fixtures/validate-working-tree-manifest.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-working-tree-manifest.py
  run_fixture scripts/ci/fixtures/validate-pre-push-receipt.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-pre-push-receipt.py
  run_fixture scripts/ci/fixtures/validate-restore-inputs.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-restore-inputs.py
fi

if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/validate-serving-image-boundary.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-serving-image-boundary.py
  run_fixture scripts/ci/fixtures/validate-promote-verified-image.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-promote-verified-image.py
  run_fixture scripts/ci/fixtures/validate-shard-resources.py "${PYTHON_BIN}" scripts/ci/fixtures/validate-shard-resources.py
  run_fixture scripts/ci/fixtures/test-owned-server.py "${PYTHON_BIN}" scripts/ci/fixtures/test-owned-server.py
  run_fixture scripts/ci/fixtures/test-quickstart-console-smoke.py "${PYTHON_BIN}" scripts/ci/fixtures/test-quickstart-console-smoke.py
  run_fixture scripts/ci/test-store-profile-workflows.py "${PYTHON_BIN}" scripts/ci/test-store-profile-workflows.py
  run_fixture scripts/ci/test-core-package-consumers.py "${PYTHON_BIN}" scripts/ci/test-core-package-consumers.py
  run_fixture scripts/ci/test-manual-rollback-readiness.py "${PYTHON_BIN}" scripts/ci/test-manual-rollback-readiness.py
fi

if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/fixtures/test-js-bootstrap-cleanup.py "${PYTHON_BIN}" scripts/ci/fixtures/test-js-bootstrap-cleanup.py
  run_fixture scripts/ci/fixtures/test-owned-server.py "${PYTHON_BIN}" scripts/ci/fixtures/test-owned-server.py
  run_fixture scripts/ci/fixtures/test-quickstart-console-smoke.py "${PYTHON_BIN}" scripts/ci/fixtures/test-quickstart-console-smoke.py
  run_fixture scripts/ci/fixtures/test-shell-server-ownership.py "${PYTHON_BIN}" scripts/ci/fixtures/test-shell-server-ownership.py
fi

if [[ -n "${PYTHON_BIN}" ]]; then
  run_fixture scripts/ci/test-quarantine-sweep.py "${PYTHON_BIN}" scripts/ci/test-quarantine-sweep.py
  run_fixture scripts/ci/test-flake-quarantine.py "${PYTHON_BIN}" scripts/ci/test-flake-quarantine.py
  run_fixture scripts/ci/test-shard-rank-drift.py "${PYTHON_BIN}" scripts/ci/test-shard-rank-drift.py
  run_fixture scripts/ci/test-runner-cancellation.py "${PYTHON_BIN}" scripts/ci/test-runner-cancellation.py
fi

router_fixtures_finish
echo "CI router validation passed."
