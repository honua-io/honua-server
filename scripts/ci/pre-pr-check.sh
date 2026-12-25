#!/usr/bin/env bash
HONUA_NL="$(printf '\nX')"; HONUA_NL="${HONUA_NL%X}"
HONUA_CR="$(printf '\rX')"; HONUA_CR="${HONUA_CR%X}"
set -euo pipefail

# Pre-PR validation with the SAME smart filters CI uses, so a local run only
# builds, formats, and tests what the diff actually touches instead of grinding
# the whole solution and every server-test shard every time.
#
# Scope is derived from the diff against a base ref (default: origin/trunk):
#   - build      -> scripts/ci/compute-affected-projects.sh (affected .csproj
#                   closure, or ALL when shared infrastructure changed), then
#                   PRUNED of test projects that neither run in this
#                   invocation nor contain changes. Pruning removes roots
#                   only: a kept project can still pull test assemblies back
#                   in. The evaluated MSBuild closure below is the real work.
#                   CI builds all test projects in its own shards. FULL mode
#                   disables pruning.
#   - server tests -> scripts/ci/honua-server-targeted-tests.sh picks the
#                   ADR-0037 shard subset (or run_all); that selector remains
#                   authoritative for WHICH SHARDS run (#2951 non-goal: it does
#                   not change ADR-0037 tier semantics). On top of it,
#                   scripts/ci/capability-impact.py's `select-local` crosswalk
#                   (docs/gis/data/feature-catalog.json's route/test/shard
#                   mapping — the SAME crosswalk the hosted shadow-comparison
#                   job validates; no parallel mapping) narrows a selected
#                   shard's `dotnet test --filter` down to just its proving
#                   tests, but ONLY when every changed file was safely
#                   accounted for (no unmatched source, not run_all — see
#                   "Capability narrowing" below for when this can and cannot
#                   apply). Otherwise the shard's normal full filter runs, same
#                   as before this change.
#   - unit tests -> only the *.Tests projects in the affected closure
#   - format     -> owning projects of the changed *.cs files, not Honua.sln.
#                   A linked shared source has no sibling project; its owners
#                   are the solution members whose Compile Include resolves to
#                   that file. --include alone does not bound project loading.
#                   FULL still formats the whole solution. The SMART/FAST cap
#                   uses GNU timeout, then gtimeout, and runs uncapped when
#                   neither is installed so a missing binary is not a format
#                   failure.
#
# Capability narrowing — known limitation: docs/gis/data/feature-catalog.json's
# `code_location` field is, today, almost always the endpoint-registry file
# rather than the actual handler implementation (a proof-ledger evidence
# ordering gap, not an intentional design choice). That means the crosswalk
# can confidently narrow a TEST file change (matched by test-class name) but
# essentially never a plain handler/service SOURCE file change — those still
# report `unmatchedSourceFiles` and fail closed. In practice: a PR touching
# only test files gets genuine per-test narrowing within its shard(s); a PR
# touching handler/service source (with or without tests) falls back to
# running the ADR-0037-selected shard(s) in full, exactly as pre-#2951 — never
# narrower, never broader. `--dry-run` shows exactly which case a given diff
# hits before you commit to a run.
#
# CLI flags (aliases for the escape-hatch env vars below): --full, --fast,
# --dry-run, --base <ref>, --unit-only, --affected-tests (units by default; --integration opts in).
# With --affected-tests, --lint-only runs just the vendor-term and clean-code checks, which need no
# build, and --skip-lint runs all but those two, for a machine that only builds.
#
# Escape hatches:
#   HONUA_PRE_PR_FULL=1     force the full suite (recommended before a release
#                           or a large cross-cutting refactor).
#   HONUA_PRE_PR_BASE=<ref> override the diff base ref (default origin/trunk).
#   HONUA_PRE_PR_BODY_FILE=<path> the pull request text, for the clean-code check: it can hold a
#                           quality-exception.
#   HONUA_PRE_PR_SKIP_AOT=1 skip the AOT publish step.
#   HONUA_PRE_PR_FAST=1     FAST tier: build + format + affected unit tests +
#                           architecture only; SKIP the heavy Honua.Server.Tests
#                           shards and the AOT publish (they run in CI / the merge
#                           queue). Used by the pre-push hook by default so the
#                           push loop stays quick. Run without it (the default
#                           SMART tier) or with HONUA_PRE_PR_FULL=1 before opening
#                           a PR for the full local gate.
#   HONUA_PRE_PR_TIMEOUT_COMMAND  override the SMART/FAST format time-cap
#                           binary (default: timeout, then gtimeout, then
#                           uncapped when neither is installed).
#   HONUA_PRE_PR_DRY_RUN=1  (or --dry-run) print the full resolved selection —
#                           build roots, the evaluated transitive closure,
#                           targeted shards, capability-narrowed filters,
#                           format scope — and exit 0 without restoring,
#                           building, formatting, or testing. MSBuild evaluates
#                           the dependency graph (no restore or compilation).
#                           --plan-json stays a selector plan and does not
#                           evaluate that graph.
#   HONUA_PRE_PR_PRINT_BUILD_PLAN=1  print only the resolved build set (the
#                           .slnf project list after pruning) and exit — a
#                           narrower predecessor of --dry-run kept for
#                           back-compat script integrations.
#   HONUA_PRE_PR_SHARD_PARALLELISM=<n>  how many server-test shards to run
#                           concurrently in SMART/FULL mode (default 2). Each
#                           shard is a separate dotnet-test process with its own
#                           Postgres container, so keep this modest.
#
# A diff containing only the same CI/docs paths excluded from hosted CI's
# BUILD_FILES takes a shell-only path: governance and shell fixtures run, but
# package restore, managed builds/tests, Docker and AOT do not.

BASE_REF="${HONUA_PRE_PR_BASE:-origin/trunk}"
FULL="${HONUA_PRE_PR_FULL:-0}"
FAST="${HONUA_PRE_PR_FAST:-0}"
DRY_RUN="${HONUA_PRE_PR_DRY_RUN:-0}"
UNIT_ONLY=0
AFFECTED_TESTS=0
INTEGRATION=0
LINT_ONLY=0
SKIP_LINT=0
PLAN_JSON=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        --unit-only) UNIT_ONLY=1; shift ;;
        --affected-tests) AFFECTED_TESTS=1; shift ;;
        --integration) INTEGRATION=1; shift ;;
        --lint-only) LINT_ONLY=1; shift ;;
        --skip-lint) SKIP_LINT=1; shift ;;
        --full) FULL=1; shift ;;
        --fast) FAST=1; shift ;;
        --dry-run) DRY_RUN=1; shift ;;
        --plan-json)
            PLAN_JSON="${2:-}"
            [[ -n "${PLAN_JSON}" ]] || { echo "--plan-json requires a path" >&2; exit 2; }
            DRY_RUN=1
            shift 2
            ;;
        --base)
            BASE_REF="${2:-}"
            if [[ -z "${BASE_REF}" ]]; then
                echo "❌ --base requires a value" >&2
                exit 2
            fi
            shift 2
            ;;
        -h|--help)
            sed -n '2,84p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *)
            echo "❌ unknown argument: $1" >&2
            exit 2
            ;;
    esac
done

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "${REPO_ROOT}"

# Resolve an interpreter that actually runs. `command -v python3` alone is not
# enough on Windows: the Microsoft Store ships a python3.exe App Execution
# Alias stub that is present on PATH but exits non-zero with "Python was not
# found", while the real interpreter installs as `python`/`py`. The old guard
# therefore passed, the stub failed, and the script blamed the code —
# reporting "architecture review found blocking issues" when Python was simply
# absent (#2871). Probe each candidate by executing it, and require Python 3 so
# a legacy `python` == python2 is not selected. On Linux `python3` matches
# first, exactly as before. Resolved early (rather than only before the local
# architecture review) because the capability-impact crosswalk validation and
# select-local narrowing below also need it.
PYTHON_BIN=""
for candidate in python3 python py; do
    if command -v "${candidate}" >/dev/null 2>&1 \
        && "${candidate}" -c 'import sys; sys.exit(0 if sys.version_info[0] == 3 else 1)' >/dev/null 2>&1; then
        PYTHON_BIN="${candidate}"
        break
    fi
done

if [[ "${AFFECTED_TESTS}" == "1" || "${UNIT_ONLY}" == "1" ]] && [[ -z "${PYTHON_BIN}" ]]; then
    echo "Python 3 is required for affected-test or unit-only feedback" >&2
    exit 2
fi

if [[ -n "${PLAN_JSON}" && ( "${AFFECTED_TESTS}" == "1" || "${UNIT_ONLY}" == "1" ) ]]; then
    echo "--plan-json cannot be combined with feedback modes; feedback is not a PR validation plan" >&2
    exit 2
fi

if [[ "${INTEGRATION}" == "1" && "${AFFECTED_TESTS}" != "1" ]]; then
    echo "--integration requires --affected-tests" >&2
    exit 2
fi

if [[ "${LINT_ONLY}${SKIP_LINT}" != "00" && "${AFFECTED_TESTS}" != "1" || "${LINT_ONLY}${SKIP_LINT}" == "11" ]]; then
    echo "--lint-only and --skip-lint require --affected-tests and exclude each other" >&2
    exit 2
fi

# Keep Stage 0 bounded even when a changed validation contract forces FULL.
# Hosted Format/Analyzers remain authoritative for analyzer diagnostics.
BUILD_FLAGS=(-p:TreatWarningsAsErrors=true)
if [[ "${AFFECTED_TESTS}" == "1" ]]; then
    stage0_cpu="${HONUA_STAGE0_MAX_CPU_COUNT:-5}"
    if [[ ! "${stage0_cpu}" =~ ^([1-9]|1[0-6])$ ]]; then
        echo "HONUA_STAGE0_MAX_CPU_COUNT must be an integer from 1 to 16" >&2
        exit 2
    fi
    export DOTNET_PROCESSOR_COUNT="${stage0_cpu}"
    BUILD_FLAGS+=(-p:RunAnalyzers=false -p:RunAnalyzersDuringBuild=false
        -p:UseSharedCompilation=false "-maxCpuCount:${stage0_cpu}" -nodeReuse:false)
fi

# Stage 0 runs the PR Gate's format, architecture source and governance checks plus the
# affected units; component/integration shards are opt-in. Positive CI-only
# evidence then continues to the existing governance fast path.
scope_output="$(scripts/ci/classify-pre-pr-changes.sh "${BASE_REF}" HEAD 2>/dev/null || echo UNKNOWN)"
if [[ "${AFFECTED_TESTS}" == "1" ]]; then
    if [[ "${FULL}" == "1" || "${FAST}" == "1" || "${UNIT_ONLY}" == "1" ]]; then
        echo "--affected-tests cannot be combined with fast/full/unit-only modes" >&2
        exit 2
    fi
    gate_command=("${PYTHON_BIN}" scripts/ci/pr-gate-checks.py run --base "${BASE_REF}")
    [[ "${LINT_ONLY}" != "1" ]] || gate_command[2]=lint
    [[ "${DRY_RUN}" != "1" ]] || gate_command[2]=plan
    [[ "${LINT_ONLY}" != "1" ]] || exec "${gate_command[@]}"
    [[ "${SKIP_LINT}" != "1" ]] || gate_command+=(--skip-lint)
    [[ "${INTEGRATION}" != "1" ]] || gate_command+=(--integration)
    if [[ "${scope_output%%$'\n'*}" != "CI_ONLY" ]]; then
        exec "${gate_command[@]}"
    fi
    [[ "${INTEGRATION}" == "1" ]] || gate_command+=(--ci-only)
    "${gate_command[@]}"
fi

# Explicit developer feedback lane; never substitutes for fast/full PR gates.
if [[ "${UNIT_ONLY}" == "1" ]]; then
    if [[ "${FULL}" == "1" || "${FAST}" == "1" ]]; then
        echo "--unit-only cannot be combined with fast/full modes" >&2
        exit 2
    fi
    unit_operation=run
    [[ "${DRY_RUN}" != "1" ]] || unit_operation=plan
    exec "${PYTHON_BIN}" scripts/ci/test-projects.py "${unit_operation}" --base "${BASE_REF}"
fi

if ! command -v jq >/dev/null 2>&1; then
    # Hard requirement, not a soft one: jq reads .github/ci-shards.json and
    # composes the build set's solution filter, so there is no degraded mode
    # that still produces a trustworthy result. Fail loudly with the fix rather
    # than let anyone conclude the local gate "does not work here" — AGENTS.md
    # asks every PR to run this, and it is not preinstalled everywhere.
    echo "❌ jq is required (it reads .github/ci-shards.json and builds the .slnf build set)."
    echo "   Install it, then re-run:"
    echo "     Debian/Ubuntu/WSL : sudo apt-get install -y jq"
    echo "     macOS             : brew install jq"
    echo "     no sudo           : download a static binary from https://jqlang.github.io/jq/download/"
    echo "                         into a directory on your PATH"
    exit 1
fi

# CR-safe jq: the Windows jq binary writes stdout in text mode and appends a CR
# to every line, so captured values ("$(jq ...)"), emptiness/`:-` fallbacks
# (the shard monolith fallback and `run_all` comparison below) and shard-field
# env exports would carry a trailing CR. This wrapper strips it (no-op on Linux,
# so CI is unaffected) and supersedes the earlier per-call-site `tr -d '\r'` /
# `${var%${HONUA_CR}}` patches, which are now redundant. Sourced AFTER the presence
# guard above so that guard still probes the real jq binary, not this function.
source "$(dirname "${BASH_SOURCE[0]}")/lib/jq-cr-safe.sh"

# Unified cleanup: register scratch paths here (rather than a fresh `trap ...
# EXIT` per section) so later traps do not silently clobber earlier ones.
CLEANUP_PATHS=()
cleanup_scratch() {
    # Under `set -e`, a failing command as the LAST thing this trap runs
    # (e.g. the `[[ ]]` test below evaluating false when a path is empty)
    # overrides the exit status the script was already tearing down with —
    # `exit 0` from a --dry-run would otherwise surface as exit 1. The
    # trailing `return 0` guarantees the trap itself never changes $?.
    local path
    if [[ "${#CLEANUP_PATHS[@]}" -gt 0 ]]; then
        for path in "${CLEANUP_PATHS[@]}"; do
            [[ -n "${path}" ]] && rm -rf "${path}"
        done
    fi
    return 0
}
trap cleanup_scratch EXIT

# Resolve the base ref; if it is missing locally, fall back to a full run so we
# never silently under-test.
if [[ "${FULL}" != "1" ]] && ! git rev-parse --verify --quiet "${BASE_REF}" >/dev/null 2>&1; then
    echo "⚠️  Base ref '${BASE_REF}' not found locally — falling back to a full run."
    echo "    (fetch it, or set HONUA_PRE_PR_BASE, to enable smart filtering.)"
    FULL=1
fi

echo "🔍 Running pre-PR validation..."
# FULL is the most thorough tier and overrides the FAST shortcut.
if [[ "${FULL}" == "1" ]]; then
    FAST=0
fi

# Always collect committed, staged, unstaged and untracked files, even when
# FULL was explicitly requested or selected because the base is unavailable.
# Only positive,
# complete CI_ONLY evidence can bypass managed validation; UNKNOWN and NORMAL
# both continue through the existing fail-safe path.
PRE_PR_SCOPE="NORMAL"
PRE_PR_CHANGED_FILES=""

PRE_PR_SCOPE="$(head -1 <<< "${scope_output}")"
PRE_PR_CHANGED_FILES="$(tail -n +2 <<< "${scope_output}")"

# Freeze one complete manifest for every local selector.
if [[ "${PRE_PR_SCOPE}" == "UNKNOWN" ]]; then
    FULL=1
    FAST=0
fi
LOCAL_CHANGED_FILES="$(mktemp)"
CLEANUP_PATHS+=("${LOCAL_CHANGED_FILES}")
printf '%s\n' "${PRE_PR_CHANGED_FILES}" | sed '/^$/d' > "${LOCAL_CHANGED_FILES}"
export HONUA_CHANGED_FILES_FILE="${LOCAL_CHANGED_FILES}"

# FAST may compile only the source-topology suite when every changed path is an
# accounted-for implementation or test-body edit. Any contract, discovery, or
# unclassified input keeps the assembly-dependent catalogue. An unavailable
# guard cannot select the bounded path. A contract-bearing docs path must not
# take the CI-shell-only exit.
ARCHITECTURE_GUARD_REASON=""
if [[ "${FULL}" != "1" ]]; then
    if [[ -z "${PYTHON_BIN}" ]]; then
        ARCHITECTURE_GUARD_REASON="complete diff/interpreter unavailable"
    else
        GUARD_CHANGED_FILES="$(mktemp -p "${REPO_ROOT}" --suffix=.changed-files.txt)"
        CLEANUP_PATHS+=("${GUARD_CHANGED_FILES}")
        printf '%s\n' "${PRE_PR_CHANGED_FILES}" > "${GUARD_CHANGED_FILES}"
        ARCHITECTURE_GUARD_REASON="$("${PYTHON_BIN}" scripts/ci/pre-pr-contract-guard.py \
            --base "${BASE_REF}" --changed-files "${GUARD_CHANGED_FILES}")" \
            || ARCHITECTURE_GUARD_REASON="contract guard failed"
    fi
    if [[ -n "${ARCHITECTURE_GUARD_REASON}" ]]; then
        PRE_PR_SCOPE="NORMAL"
    fi
fi

if [[ "${PRE_PR_SCOPE}" == "CI_ONLY" && "${FULL}" != "1" ]]; then
    echo "    Mode: CI-SHELL-ONLY (committed + working tree vs ${BASE_REF})."
    if [[ "${DRY_RUN}" == "1" ]]; then
        if [[ -n "${PLAN_JSON}" ]]; then
            jq -n --arg base "${BASE_REF}" --rawfile files "${LOCAL_CHANGED_FILES}" \
                '{schemaVersion:1,mode:"ci-shell-only",base:$base,changedFilesStatus:"complete",changedFiles:($files|split("\n")|map(select(length>0))),buildProjects:[],serverShards:[],serverTestActions:[],unitTestActions:[],formatFiles:[]}' > "${PLAN_JSON}"
        fi
        changed_count="$(printf '%s\n' "${PRE_PR_CHANGED_FILES}" | sed '/^$/d' | wc -l | tr -d ' ')"
        echo ""
        echo "📋 Selection summary"
        echo "  - Mode: CI-SHELL-ONLY (${changed_count} changed file(s), all doc/CI-script-only)"
        echo "  - Would run: check-instructions-sync, validate-shell-syntax (changed .sh only),"
        echo "    validate-ci-router — no restore/build/format/test beyond the PR Gate checks"
        echo "    that --affected-tests runs."
        echo ""
        echo "🔎 Dry run complete — nothing was restored, built, formatted, or tested."
        exit 0
    fi
    echo "1. Checking canonical instructions..."
    bash scripts/ci/check-instructions-sync.sh

    mapfile -t changed_shell_scripts < <(
        printf '%s\n' "${PRE_PR_CHANGED_FILES}" \
            | sed '/^$/d' \
            | while IFS= read -r path; do
                [[ "${path}" == *.sh && -f "${path}" ]] && printf '%s\n' "${path}"
              done
    )
    echo "2. Checking changed shell script syntax..."
    scripts/ci/validate-shell-syntax.sh "${changed_shell_scripts[@]}"

    echo "3. Validating CI workflow and shard routing..."
    scripts/ci/validate-ci-router.sh

    echo "✅ CI shell-only pre-PR checks passed; managed build/test work was not required."
    exit 0
fi

# ---------------------------------------------------------------------------
# Capability-scoped selection (#2951). Two independent fail-safes decide
# whether SMART mode's selectors (compute-affected-projects.sh,
# honua-server-targeted-tests.sh, and the capability-impact.py crosswalk
# below) can be trusted for THIS diff, before any of them run:
#
#   1. Cross-cutting trigger paths — edits to shared test infra or to the
#      selector/catalog inputs themselves. These can silently invalidate the
#      selection the SAME run would compute (e.g. editing ci-shards.json
#      changes what "shard X" even means), so they force FULL unconditionally
#      rather than trusting a selector that may now disagree with its own
#      inputs.
#   2. `capability-impact.py validate` — the crosswalk's own completeness
#      check (every proving test sharded, every capability known, allowlist
#      entries live). A stale/broken crosswalk must not be allowed to narrow
#      anything, so a validation failure also forces FULL.
# ---------------------------------------------------------------------------
CAPABILITY_SELECTION_JSON="{}"
if [[ "${FULL}" != "1" ]]; then
    CROSS_CUTTING_FULL_TRIGGERS="$(printf '%s\n' \
        'Directory.Build.props' \
        'Directory.Build.targets' \
        'Directory.Packages.props' \
        'scripts/ci/pre-pr-check.sh' \
        'scripts/ci/pre-pr-contract-guard.py' \
        'scripts/ci/pre-pr-dependency-plan.py' \
        'scripts/ci/compute-affected-projects.sh' \
        'scripts/ci/classify-pre-pr-changes.sh' \
        'tests/dotnet/Honua.Architecture.Tests/' \
        'tests/dotnet/Honua.TestKit/' \
        'tests/dotnet/Honua.TestKit.Abstractions/' \
        'tests/dotnet/Honua.TestKit.Postgres/' \
        'tests/dotnet/Honua.TestKit.Core/' \
        'tests/dotnet/Honua.TestKit.Hosting/' \
        'tests/dotnet/Honua.TestKit.Postgres.Hosting/' \
        '.github/ci-shards.json' \
        'scripts/ci/capability-impact.py' \
        'docs/gis/data/feature-catalog.json' \
        'docs/gis/data/capability-keys.v1.json' \
        '.github/capability-impact-allowlist.json' \
        '.github/workflows/')"
    cross_cutting_hit=""
    while IFS= read -r trigger_prefix; do
        [[ -z "${trigger_prefix}" ]] && continue
        if printf '%s\n' "${PRE_PR_CHANGED_FILES}" | grep -qE "^${trigger_prefix//./\\.}"; then
            cross_cutting_hit="${trigger_prefix}"
            break
        fi
    done <<< "${CROSS_CUTTING_FULL_TRIGGERS}"
    if [[ -n "${cross_cutting_hit}" ]]; then
        echo "⚠️  Cross-cutting path changed (${cross_cutting_hit}) — forcing FULL mode; the"
        echo "    scoped selectors themselves (or shared test infra) are not trustworthy mid-edit."
        echo "    (Deliberate. '.github/workflows/' stays on this list because the shard"
        echo "     selectors — the 'changes' and 'targeted-shards' jobs — live INSIDE"
        echo "     ci.yml, so a path-based 'it is only a workflow file' exemption would"
        echo "     exempt the file that hosts the selectors. Run --dry-run to inspect"
        echo "     this scope before compiling.)"
        FULL=1
    fi
fi

if [[ "${FULL}" != "1" ]]; then
    if [[ -z "${PYTHON_BIN}" ]]; then
        echo "⚠️  No python3 interpreter found — cannot validate the capability-impact"
        echo "    crosswalk, so falling back to FULL mode rather than trusting an"
        echo "    unvalidated selection."
        FULL=1
    elif ! "${PYTHON_BIN}" scripts/ci/capability-impact.py validate; then
        echo "⚠️  capability-impact crosswalk validation FAILED (see above) — falling"
        echo "    back to FULL mode rather than narrowing against a broken crosswalk."
        FULL=1
    fi
fi

if [[ "${FULL}" != "1" ]]; then
    CHANGED_FILES_LIST="$(mktemp -p "${REPO_ROOT}" --suffix=.changed-files.txt)"
    CLEANUP_PATHS+=("${CHANGED_FILES_LIST}")
    printf '%s\n' "${PRE_PR_CHANGED_FILES}" | sed '/^$/d' > "${CHANGED_FILES_LIST}"
    if ! CAPABILITY_SELECTION_JSON="$("${PYTHON_BIN}" scripts/ci/capability-impact.py select-local --changed-files "${CHANGED_FILES_LIST}")"; then
        echo "⚠️  capability-impact select-local failed — falling back to FULL mode."
        FULL=1
        CAPABILITY_SELECTION_JSON="{}"
    fi
fi

# Re-assert the FULL-overrides-FAST invariant: the cross-cutting/validation
# fail-safes above may have flipped FULL to 1 after the first check ran.
if [[ "${FULL}" == "1" ]]; then
    FAST=0
fi

if [[ "${FAST}" == "1" ]]; then
    echo "    Tier: FAST (build + format + unit + architecture; server-test shards"
    echo "          and AOT deferred to CI / the merge queue). Run without"
    echo "          HONUA_PRE_PR_FAST=1 for the full local gate before opening a PR."
fi
if [[ "${FULL}" == "1" ]]; then
    echo "    Mode: FULL (everything)."
    AFFECTED="ALL"
    TARGETED='{"run_all":true,"reason":"forced_full"}'
    CHANGED_CS=""
else
    echo "    Mode: SMART (diff vs ${BASE_REF}; set HONUA_PRE_PR_FULL=1 to force full)."
    AFFECTED="$(BASE_REF="${BASE_REF}" scripts/ci/compute-affected-projects.sh 2>/dev/null || echo ALL)"
    TARGETED="$(scripts/ci/honua-server-targeted-tests.sh --stdin < "${LOCAL_CHANGED_FILES}" 2>/dev/null || echo '{"run_all":true,"reason":"router_error"}')"
    CHANGED_CS="$(grep -E '\.cs$' "${LOCAL_CHANGED_FILES}" || true)"
fi

affected_contains() {
    # Usage: affected_contains <csproj-substring>
    [[ "${AFFECTED}" == "ALL" ]] && return 0
    printf '%s\n' "${AFFECTED}" | grep -qF "$1"
}

# ---------------------------------------------------------------------------
# Local run set — which test projects will this invocation actually execute.
# Shard selection is resolved HERE (not at test time) so the build step can
# prune test projects that never run locally. The affected closure of a
# shared-infrastructure edit (Honua.Core, Honua.Hosting, ...) is effectively
# the whole solution, and every test project copies its full dependency tree
# plus native runtime assets into bin/, so "build the closure" degrades into
# tens of GB and 10+ minutes spent compiling suites this script never runs
# (provider tests, unselected protocol shards). Pruning removes roots only.
# Honua.Architecture.Tests imports the coverage project list, so keeping that
# root pulls protocol, core, Postgres and other test assemblies back in.
# FAST uses the existing source-topology suite when the contract guard permits
# it. Default and FULL keep the assembly-dependent catalogue, and hosted CI
# is unchanged. A test project that is itself edited stays in the build, and
# FULL mode keeps the build-everything behavior.
# ---------------------------------------------------------------------------
UNIT_TEST_PROJECTS='tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj
tests/dotnet/Honua.Core.Security.Tests/Honua.Core.Security.Tests.csproj
tests/dotnet/Honua.LoadTests/Honua.LoadTests.csproj
tests/dotnet/Honua.Db.Postgres.Tests/Honua.Postgres.Tests.csproj
tests/dotnet/Honua.Ai.UnitTests/Honua.Ai.UnitTests.csproj'
ARCHITECTURE_TEST_PROJECT="tests/dotnet/Honua.Architecture.Tests/Honua.Architecture.Tests.csproj"
SOURCE_ARCHITECTURE_TEST_PROJECT="tests/dotnet/Honua.Architecture.SourceTests/Honua.Architecture.SourceTests.csproj"
MONOLITH_TEST_PROJECT="tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj"
BOUNDED_ARCHITECTURE=0
if [[ "${FAST}" == "1" && -z "${ARCHITECTURE_GUARD_REASON}" ]]; then
    BOUNDED_ARCHITECTURE=1
    echo "    Architecture: source topology guards (same assertions as the source suite)."
    echo "    Deferred to default/FULL local and hosted CI: all other architecture tests,"
    echo "    including route/operation coverage, parity, capability catalogue and proof discovery."
else
    echo "    Architecture: full catalogue/proof enforcement (${ARCHITECTURE_GUARD_REASON:-default/FULL mode})."
fi

RUN_ALL_SHARDS="$(jq -r '.run_all // false' <<< "${TARGETED}")"
SHARD_REASON="$(jq -r '.reason // "unknown"' <<< "${TARGETED}")"
if [[ "${FAST}" == "1" ]]; then
    SELECTED_SHARDS=""
elif [[ "${RUN_ALL_SHARDS}" == "true" ]]; then
    SELECTED_SHARDS="$(jq -r '.shards[].shard_name' .github/ci-shards.json)"
else
    SELECTED_SHARDS="$(jq -r '.shards[]?' <<< "${TARGETED}")"
fi

# A shard without a csproj runs against the Honua.Server.Tests monolith
# (mirroring run-server-test-shard.sh's fallback), so that project must be
# built whenever such a shard is selected.
SHARD_TEST_PROJECTS=""
while IFS= read -r shard_name; do
    [[ -z "${shard_name}" ]] && continue
    shard_csproj="$(jq -r --arg n "${shard_name}" \
        '.shards[] | select(.shard_name==$n) | (.csprojs // [(.csproj // "")])[]' .github/ci-shards.json)"
    SHARD_TEST_PROJECTS+="${shard_csproj:-${MONOLITH_TEST_PROJECT}}"${HONUA_NL}
done <<< "${SELECTED_SHARDS}"

if [[ "${BOUNDED_ARCHITECTURE}" == "1" ]]; then
    RUN_TEST_PROJECTS="$(printf '%s\n%s\n%s\n' \
        "${UNIT_TEST_PROJECTS}" "${SOURCE_ARCHITECTURE_TEST_PROJECT}" "${SHARD_TEST_PROJECTS}" \
        | sed '/^$/d' | sort -u)"
else
    RUN_TEST_PROJECTS="$(printf '%s\n%s\n%s\n%s\n' \
        "${UNIT_TEST_PROJECTS}" "${ARCHITECTURE_TEST_PROJECT}" "${SOURCE_ARCHITECTURE_TEST_PROJECT}" "${SHARD_TEST_PROJECTS}" \
        | sed '/^$/d' | sort -u)"
fi

# ---------------------------------------------------------------------------
# Capability-narrowed per-shard test filter (#2951). ADR-0037's shard
# selection above (SELECTED_SHARDS) stays authoritative for WHICH shards run;
# this section only decides whether a selected shard's `dotnet test --filter`
# can be narrowed down to its proving tests instead of running the shard's
# whole partition.
#
# Narrowing is safe ONLY when the capability crosswalk accounted for every
# changed file with zero ambiguity: `runAll` is false AND `unmatchedSourceFiles`
# is empty. Given the catalog's current code_location fidelity (almost always
# the endpoint-registry file, not the real handler — see the header comment),
# this is realistically true only for diffs that touch test files (and
# docs/non-source files), not handler/service source. That is a known,
# documented limitation, not a bug: it means narrowing degrades gracefully to
# "no narrowing, run the shard's normal filter" — the exact pre-#2951
# behavior — rather than ever under-testing a source change it cannot map.
#
# Even when narrowing is safe, a shard is only narrowed if the capability
# selector's OWN shard list also names it — i.e. two independent selectors
# (ADR-0037's path-prefix router and the capability crosswalk) must agree a
# shard is in scope before its test set is reduced. A shard ADR-0037 selected
# that the crosswalk does not corroborate keeps running its full filter.
#
# The narrowed filter itself unions two clauses so a directly-edited test
# file's FULL class always runs (not just whichever of its methods happen to
# be catalogued as a capability's "proving test" — the catalog's proving-test
# lists are curated exemplars, not an exhaustive enumeration of every test
# method in a file):
#   - FullyQualifiedName=<test>  for every catalog-matched proving test
#   - FullyQualifiedName~<Class> for every changed tests/**/*.cs file's class
# Both clause sets are ANDed with the shard's own base filter, so a shard only
# ever runs a SUBSET of what it would have run anyway — never something
# outside its partition.
# ---------------------------------------------------------------------------
declare -A NARROWED_SHARD_FILTER=()
declare -A NARROWED_SHARD_REASON=()
# NOT `.runAll // true` — jq's `//` substitutes its right-hand side whenever
# the left side is `false` (not only `null`/missing), so that would silently
# turn a genuine `"runAll": false` into the string "true" and disable
# narrowing for every diff the crosswalk actually mapped cleanly. `has(...)`
# only falls back to `true` (fail-safe) when the field is truly absent (the
# "{}" sentinel used for FULL mode / a failed selection).
CAPABILITY_RUN_ALL="$(jq -r 'if has("runAll") then .runAll else true end' <<< "${CAPABILITY_SELECTION_JSON}" 2>/dev/null || echo true)"
CAPABILITY_UNMATCHED_COUNT="$(jq -r '.unmatchedSourceFiles | length' <<< "${CAPABILITY_SELECTION_JSON}" 2>/dev/null || echo 1)"
CAPABILITY_PROVING_TEST_COUNT="$(jq -r '.provingTestCount // 0' <<< "${CAPABILITY_SELECTION_JSON}" 2>/dev/null || echo 0)"
# Hard ceiling on a single shard's narrowed --filter argument, comfortably
# under cmd.exe's ~8191-char command-line limit (this script explicitly
# supports Windows/Git Bash) after accounting for the rest of the `dotnet
# test` invocation. A shard whose narrowed clause would exceed this falls
# back to its unmodified base filter instead of emitting an oversized
# --filter (#2951 review: a single widely-referenced source file such as
# src/Honua.Server/EndpointRegistry.cs can match 1,000+ catalog entries and
# 4,000+ proving tests, producing a ~600KB filter that breaks `dotnet test`
# on the Windows/Git Bash path).
NARROW_FILTER_MAX_CHARS=6000
if [[ "${FULL}" != "1" && "${CAPABILITY_RUN_ALL}" == "false" && "${CAPABILITY_UNMATCHED_COUNT}" == "0" && -n "${SELECTED_SHARDS//[[:space:]]/}" ]]; then
    mapfile -t changed_test_classes < <(
        printf '%s\n' "${PRE_PR_CHANGED_FILES}" | sed '/^$/d' | while IFS= read -r f; do
            case "${f}" in
                tests/*.cs) basename "${f}" .cs ;;
            esac
        done | sort -u
    )
    CHANGED_CLASS_CLAUSES=()
    for c in "${changed_test_classes[@]}"; do
        [[ -n "${c}" ]] && CHANGED_CLASS_CLAUSES+=("FullyQualifiedName~${c}")
    done

    mapfile -t capability_shards < <(jq -r '.shards[]?' <<< "${CAPABILITY_SELECTION_JSON}")
    while IFS= read -r shard_name; do
        [[ -z "${shard_name}" ]] && continue
        corroborated=""
        for cs in "${capability_shards[@]}"; do
            [[ "${cs}" == "${shard_name}" ]] && corroborated=1 && break
        done
        [[ -z "${corroborated}" ]] && continue

        # A shared filter must execute tests in every grouped assembly. A
        # capability's proving tests may cover only one member, so retain the
        # full group until capability selection becomes assembly-aware.
        grouped="$(jq -r --arg n "${shard_name}" '.shards[] | select(.shard_name==$n) | has("csprojs")' .github/ci-shards.json)"
        [[ "${grouped}" == "true" ]] && continue

        # Group by testsByShard (not the flat provingTests[] list) so a shard
        # only narrows on the proving tests it actually owns, instead of every
        # shard carrying the same combined clause for the whole diff.
        mapfile -t shard_proving_tests < <(jq -r --arg n "${shard_name}" '.testsByShard[$n][]?' <<< "${CAPABILITY_SELECTION_JSON}")
        NARROW_CLAUSES=("${CHANGED_CLASS_CLAUSES[@]}")
        for t in "${shard_proving_tests[@]}"; do
            [[ -n "${t}" ]] && NARROW_CLAUSES+=("FullyQualifiedName=${t}")
        done
        [[ ${#NARROW_CLAUSES[@]} -eq 0 ]] && continue

        shard_base_filter="$(jq -r --arg n "${shard_name}" '.shards[] | select(.shard_name==$n) | .filter // ""' .github/ci-shards.json)"
        [[ -z "${shard_base_filter}" ]] && continue

        NARROW_CLAUSE_EXPR="$(IFS='|'; echo "${NARROW_CLAUSES[*]}")"
        candidate_filter="(${shard_base_filter})&(${NARROW_CLAUSE_EXPR})"
        if [[ ${#candidate_filter} -gt ${NARROW_FILTER_MAX_CHARS} ]]; then
            echo "    (capability narrowing skipped for ${shard_name}: narrowed filter would be ${#candidate_filter} chars, over the ${NARROW_FILTER_MAX_CHARS}-char cap — running the shard's full filter instead)"
            continue
        fi

        NARROWED_SHARD_FILTER["${shard_name}"]="${candidate_filter}"
        NARROWED_SHARD_REASON["${shard_name}"]="capability-narrowed (${#shard_proving_tests[@]} proving tests, ${#changed_test_classes[@]} changed test classes)"
    done <<< "${SELECTED_SHARDS}"
fi

# Same frozen manifest — keep directly-edited test projects in the build
# even when they will not run locally.
CHANGED_FILES_ALL="${PRE_PR_CHANGED_FILES}"

test_project_kept() {
    # Usage: test_project_kept <csproj-path> -> 0 keep, 1 prune.
    # Non-test projects are always kept; test projects are kept when they
    # will run locally or contain changes themselves.
    local proj="$1"
    if [[ "${BOUNDED_ARCHITECTURE}" == "1" && "${proj}" == "${ARCHITECTURE_TEST_PROJECT}" ]]; then
        return 1
    fi
    [[ "${proj}" != tests/dotnet/* ]] && return 0
    grep -qxF "${proj}" <<< "${RUN_TEST_PROJECTS}" && return 0
    local dir
    dir="$(dirname "${proj}")/"
    grep -q "^${dir}" <<< "${CHANGED_FILES_ALL}" && return 0
    return 1
}

evaluate_dependency_graph() {
    local target="$1" configuration="${2:-Release}" graph
    graph="$(mktemp -p "${REPO_ROOT}" --suffix=.dependency-graph.json)"
    CLEANUP_PATHS+=("${graph}")
    # GenerateRestoreGraphFile evaluates imports and conditional ProjectReferences,
    # including Directory.Build.props's analyzer. It downloads and compiles nothing.
    dotnet msbuild "${target}" -t:GenerateRestoreGraphFile -p:Configuration="${configuration}" \
        -p:RestoreGraphOutputPath="${graph}" /v:quiet
    DEPENDENCY_GRAPH="${graph}"
}

report_dependency_closure() {
    local target="$1" label="${2:-Build}" configuration="${3:-Release}"
    # --plan-json is the offline selector contract. The human plan is --dry-run.
    if [[ -n "${PLAN_JSON}" ]]; then
        return 0
    fi
    if [[ -z "${PYTHON_BIN}" ]]; then
        echo "    ${label} dependency closure: not evaluated (python3 unavailable)."
        return 0
    fi
    evaluate_dependency_graph "${target}" "${configuration}"
    "${PYTHON_BIN}" scripts/ci/pre-pr-dependency-plan.py --root "${REPO_ROOT}" \
        --label "${label}" --configuration "${configuration}" "${DEPENDENCY_GRAPH}"
}

echo "1. Checking canonical instructions..."
bash scripts/ci/check-instructions-sync.sh

if [[ "${FULL}" == "1" ]]; then
    report_dependency_closure Honua.sln Build Release
    if [[ "${HONUA_PRE_PR_PRINT_BUILD_PLAN:-0}" == "1" ]]; then
        echo "BUILD PLAN: Honua.sln (FULL mode — every project)"
        exit 0
    fi
    if [[ "${DRY_RUN}" == "1" ]]; then
        echo "2-3. [dry-run] Would restore + build Honua.sln (FULL mode — every project)."
    else
        echo "2. Restoring packages (full solution)..."
        dotnet restore Honua.sln

        echo "3. Building with warnings as errors (full solution)..."
        # -p: not /p: — under Git Bash, MSYS path conversion rewrites a /-prefixed
        # switch into a Windows path, so MSBuild sees a bare
        # "p:TreatWarningsAsErrors=true" argument and rejects it as a second
        # project (MSB1008). The two forms are equivalent to MSBuild; the AOT step
        # below already uses -p: for the same reason.
        dotnet build Honua.sln --no-restore --configuration Release "${BUILD_FLAGS[@]}"
    fi
else
    # Compose the build set via a throwaway solution filter so shared
    # dependencies compile once. Both architecture suites are always included:
    # the complete reflection collector and the lightweight source guards.
    # The .slnf must live beside Honua.sln: its "path"/"projects" entries are
    # resolved relative to the filter file's directory, so a /tmp filter would
    # look for /tmp/Honua.sln and fail (MSB4014).
    SLNF="$(mktemp -p "${REPO_ROOT}" --suffix=.slnf)"
    CLEANUP_PATHS+=("${SLNF}")
    # A solution filter may only name projects that are members of Honua.sln.
    # Affected projects outside the solution (e.g. the customcode worker harness
    # under docker/, which has its own solution) must be dropped or MSBuild
    # fails with MSB5028; they are built by their own dedicated checks.
    #
    # MSBuild resolves a filter entry by string-matching it against the
    # solution's own project path strings, NOT by comparing resolved file
    # paths. Honua.sln spells them with backslashes ("src\Honua.Server\..."),
    # so a filter emitting POSIX separators names projects the solution
    # "does not contain" — MSB5028 at restore, before any check runs (#2871).
    # Keep the solution's literal spelling for every path we emit, and match
    # internally on a separator-normalized key so the rest of this script can
    # keep comparing against the forward-slash paths git and
    # compute-affected-projects.sh produce.
    declare -A sln_member_paths=()
    while IFS= read -r sln_proj; do
        [[ -z "${sln_proj}" ]] && continue
        sln_member_paths["${sln_proj//\\//}"]="${sln_proj}"
    done < <(grep -oE '"[^"]+\.csproj"' Honua.sln | tr -d '"' | tr -d '\r' | sort -u)
    sln_members="$(printf '%s\n' "${!sln_member_paths[@]}" | sort -u)"

    sln_literal_path() {
        # Usage: sln_literal_path <normalized-path> -> the path exactly as
        # Honua.sln spells it. Falls back to the input for paths the solution
        # does not list (nothing reaches the filter that way, but a silent
        # empty string would be worse than a visible MSB5028).
        printf '%s' "${sln_member_paths["$1"]:-$1}"
    }
    if [[ "${AFFECTED}" == "ALL" ]]; then
        # Shared infrastructure changed (props/sln/CI paths) or the affected
        # computation failed: every src project must compile, but test-project
        # pruning below still applies — that is where the bulk of the disk and
        # wall-clock goes.
        echo "   (build scope: all src projects — shared infrastructure changed)"
        candidates="${sln_members}"
    else
        candidates=""
        while IFS= read -r proj; do
            [[ -z "${proj}" ]] && continue
            if grep -qxF "${proj}" <<< "${sln_members}"; then
                candidates+="${proj}"${HONUA_NL}
            else
                echo "   (skipping ${proj} — not a Honua.sln member; built by its own gate)"
            fi
        done <<< "$(printf '%s\n' "${AFFECTED}" | sed 's#\\#/#g')"
    fi
    kept=""
    pruned_count=0
    while IFS= read -r proj; do
        [[ -z "${proj}" ]] && continue
        if test_project_kept "${proj}"; then
            kept+="${proj}"${HONUA_NL}
        else
            pruned_count=$((pruned_count + 1))
        fi
    done <<< "${candidates}"
    # Source topology guards always run. The catalogue project runs unless FAST
    # has positively accounted for every changed path.
    if [[ "${BOUNDED_ARCHITECTURE}" != "1" ]]; then
        kept+="${ARCHITECTURE_TEST_PROJECT}"${HONUA_NL}
    fi
    kept+="${SOURCE_ARCHITECTURE_TEST_PROJECT}"${HONUA_NL}
    # Group selection can add assemblies outside the changed-project closure.
    kept+="${SHARD_TEST_PROJECTS}"${HONUA_NL}
    kept+="${MONOLITH_TEST_PROJECT}"${HONUA_NL}
    kept+="$("${PYTHON_BIN}" scripts/ci/test-projects.py gate-fast-projects)"${HONUA_NL}
    projects_json="$(printf '%s' "${kept}" \
        | sed '/^$/d' \
        | while IFS= read -r proj; do sln_literal_path "${proj}"; printf '\n'; done \
        | jq -R . | jq -s 'unique')"
    jq -n --argjson p "${projects_json}" '{solution:{path:"Honua.sln",projects:$p}}' > "${SLNF}"
    echo "   (build roots: $(jq -r '.solution.projects|length' "${SLNF}") projects; removed ${pruned_count} test roots that neither run locally nor changed — references may pull them back in)"
    report_dependency_closure "${SLNF}" Build Release
    if [[ "${HONUA_PRE_PR_PRINT_BUILD_PLAN:-0}" == "1" ]]; then
        echo "BUILD PLAN:"
        jq -r '.solution.projects[]' "${SLNF}"
        exit 0
    fi

    if [[ "${DRY_RUN}" == "1" ]]; then
        echo "2-3. [dry-run] Would restore + build the $(jq -r '.solution.projects|length' "${SLNF}")-project set above."
    else
        echo "2. Restoring packages (build set only)..."
        dotnet restore "${SLNF}"

        echo "3. Building with warnings as errors..."
        # -p: not /p: — see the FULL-mode build above (MSB1008 under Git Bash).
        dotnet build "${SLNF}" --no-restore --configuration Release "${BUILD_FLAGS[@]}"
    fi
fi

# Resolve executable shard settings once for both the plan and actual execution.
resolved_shard_json() {
    local name="$1" filter
    filter="${NARROWED_SHARD_FILTER[${name}]:-}"
    jq -c --arg n "${name}" --arg narrowed "${filter}" \
        --arg fallback "${MONOLITH_TEST_PROJECT}" \
        --arg timeout "${HONUA_PRE_PR_SERVER_TEST_TIMEOUT_MINUTES:-}" \
        --arg cpu "${HONUA_PRE_PR_MAX_CPU_COUNT:-}" '
        .shards[] | select(.shard_name==$n) |
        .filter=(if $narrowed!="" then $narrowed else .filter end) |
        .csproj=(if has("csprojs") then "" elif (.csproj // "")=="" then $fallback else .csproj end) |
        .test_timeout_minutes=(if $timeout!="" then $timeout else (.test_timeout_minutes // .timeout_minutes) end) |
        .max_cpu_count=(if $cpu!="" then $cpu else (.max_cpu_count // "") end)
        ' .github/ci-shards.json
}

MCP_GOVERNANCE_FILTER="FullyQualifiedName~McpTaxonomyAlignmentTests|FullyQualifiedName~CapabilityRegistryConformanceTests"

unit_project_selected() {
    [[ "${AFFECTED}" == "ALL" ]] || affected_contains "$(basename "$1")"
}

if [[ -n "${PLAN_JSON}" ]]; then
    plan_scratch="$(mktemp -d)"
    CLEANUP_PATHS+=("${plan_scratch}")
    plan_projects='["ALL"]'
    [[ "${FULL}" == "1" ]] || plan_projects="$(jq '.solution.projects' "${SLNF}")"
    : > "${plan_scratch}/actions.jsonl"
    while IFS= read -r shard_name; do
        [[ -z "${shard_name}" ]] && continue
        shard_action="$(resolved_shard_json "${shard_name}")"
        [[ -n "${shard_action}" ]] || { echo "Unknown selected shard: ${shard_name}" >&2; exit 1; }
        printf '%s\n' "${shard_action}" >> "${plan_scratch}/actions.jsonl"
    done <<< "${SELECTED_SHARDS}"
    plan_units='[]'
    planned_full_suites=()
    for project in tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj \
        tests/dotnet/Honua.Core.Security.Tests/Honua.Core.Security.Tests.csproj \
        tests/dotnet/Honua.LoadTests/Honua.LoadTests.csproj \
        tests/dotnet/Honua.Db.Postgres.Tests/Honua.Postgres.Tests.csproj; do
        if unit_project_selected "${project}"; then
            plan_units="$(jq --arg project "${project}" '. + [{project:$project,filter:null,maxCpuCount:1}]' <<< "${plan_units}")"
            case "${project}" in
                tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj|tests/dotnet/Honua.Core.Security.Tests/Honua.Core.Security.Tests.csproj)
                    planned_full_suites+=(--completed-full-suite "${project}") ;;
            esac
        fi
    done
    fast_actions="$("${PYTHON_BIN}" scripts/ci/test-projects.py gate-fast-actions "${planned_full_suites[@]}")"
    plan_units="$(jq --argjson fast "${fast_actions}" '. + $fast + [{project:"tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj",filter:"Tier=Fast",maxCpuCount:1}]' <<< "${plan_units}")"
    plan_units="$(jq --arg filter "${MCP_GOVERNANCE_FILTER}" '. + [{project:"tests/dotnet/Honua.Ai.UnitTests/Honua.Ai.UnitTests.csproj",filter:$filter,maxCpuCount:1}]' <<< "${plan_units}")"
    printf '%s\n' "${plan_projects}" > "${plan_scratch}/projects.json"
    printf '%s\n' "${TARGETED}" > "${plan_scratch}/routing.json"
    printf '%s\n' "${plan_units}" > "${plan_scratch}/units.json"
    printf '%s\n' "${CHANGED_CS:-}" > "${plan_scratch}/format.txt"
    jq -n --arg base "${BASE_REF}" --arg full "${FULL}" --arg fast "${FAST}" \
        --arg status "${PRE_PR_SCOPE}" --arg architecture "${ARCHITECTURE_TEST_PROJECT}" \
        --arg sourceArchitecture "${SOURCE_ARCHITECTURE_TEST_PROJECT}" \
        --arg bounded "${BOUNDED_ARCHITECTURE}" \
        --slurpfile projects "${plan_scratch}/projects.json" --slurpfile routing "${plan_scratch}/routing.json" \
        --slurpfile actions "${plan_scratch}/actions.jsonl" --slurpfile units "${plan_scratch}/units.json" \
        --rawfile files "${LOCAL_CHANGED_FILES}" --rawfile format "${plan_scratch}/format.txt" '
        $projects[0] as $projects | $routing[0] as $routing | $units[0] as $units |
        {schemaVersion:1,base:$base,mode:(if $full=="1" then "full" else "smart" end),
          fast:($fast=="1"),changedFilesStatus:(if $status=="UNKNOWN" then "unknown" else "complete" end),
          changedFiles:(if $status=="UNKNOWN" then null else ($files|split("\n")|map(select(length>0))) end),
          buildProjects:$projects,selectionRouting:$routing,
          serverShards:{run_all:($fast!="1" and ($routing.run_all // false)),
            reason:(if $fast=="1" then "fast_tier_deferred" else $routing.reason end),shards:[$actions[].shard_name]},
          serverTestActions:$actions,unitTestActions:$units,
          architectureTestAction:(if $bounded=="1" then null else {project:$architecture,filter:null,maxCpuCount:1} end),
          sourceArchitectureTestAction:{project:$sourceArchitecture,filter:null,maxCpuCount:1},
          formatFiles:(if $full=="1" then ["ALL"] else ($format|split("\n")|map(select(length>0))) end)}' > "${PLAN_JSON}"
fi

# Collapse '.' and '..' without touching the filesystem. Compile Include
# paths are relative to the project and may use either separator.
pre_pr_normalize_relpath() {
    local input="${1//\\//}"
    local out="" part
    local IFS="/"
    local -a parts
    read -r -a parts <<< "${input}"
    for part in "${parts[@]}"; do
        case "${part}" in
            ""|".") ;;
            "..") out="${out%/*}" ;;
            *) out="${out}/${part}" ;;
        esac
    done
    printf '%s' "${out#/}"
}

# Solution members that compile a file living outside their directory.
# tests/dotnet/Shared has no sibling csproj; ownership is Compile Include.
pre_pr_index_linked_compile_owners() {
    local member include resolved
    while IFS= read -r member; do
        [[ -z "${member}" || ! -f "${member}" ]] && continue
        while IFS= read -r include; do
            [[ -z "${include}" ]] && continue
            # Globs and unevaluated MSBuild properties are not a file identity.
            case "${include}" in
                *'$('*|*'*'*|*'?'*) continue ;;
            esac
            resolved="$(pre_pr_normalize_relpath "$(dirname "${member}")/${include}")"
            [[ -z "${resolved}" ]] && continue
            linked_compile_owners["${resolved}"]="${linked_compile_owners[${resolved}]:-}${member}"${HONUA_NL}
        done < <(grep -oE 'Compile[[:space:]]+Include="[^"]+"' "${member}" 2>/dev/null \
            | sed -E 's/^Compile[[:space:]]+Include="([^"]+)"$/\1/' || true)
    done <<< "${sln_members}"
    return 0
}

# timeout, then gtimeout, matching scripts/ci/run-server-test-shard.sh.
# Neither installed is success-shaped: format still runs, uncapped.
select_pre_pr_format_timeout() {
    if [[ -n "${HONUA_PRE_PR_TIMEOUT_COMMAND:-}" ]]; then
        printf '%s' "${HONUA_PRE_PR_TIMEOUT_COMMAND}"
    elif command -v timeout >/dev/null 2>&1; then
        printf '%s' timeout
    elif command -v gtimeout >/dev/null 2>&1; then
        printf '%s' gtimeout
    fi
    return 0
}

# Keep format aligned with CI: builds enforce these baseline-aware rules.
# dotnet format does not load DiagnosticSuppressor (dotnet/sdk#51364).
review_build_diagnostics=(CA2000 IDE0063 RS0030 S1244 S2486 S108 CA1508 CA1851 S2699 S2077)

run_bounded_dotnet_format() {
    if [[ -n "${format_timeout_command}" ]]; then
        "${format_timeout_command}" 20m dotnet format "$@" --exclude-diagnostics "${review_build_diagnostics[@]}"
    else
        echo "   (no GNU timeout or gtimeout on PATH; running dotnet format without a time cap)"
        dotnet format "$@" --exclude-diagnostics "${review_build_diagnostics[@]}"
    fi
}

echo "4. Checking code format..."
# Scope by FULL (not AFFECTED): a force-full build scope (props/CI paths
# changed) does not widen the set of .cs files whose format could differ —
# CHANGED_CS is still the authoritative list in SMART mode.
FORMAT_PROJECT_COUNT=""
if [[ "${FULL}" == "1" ]]; then
    FORMAT_TARGET=(Honua.sln)
    format_scope_args=()
    changed_arr=()
else
    FORMAT_TARGET=()
    # Restrict to the changed files; if none, skip.
    # Only format files that still exist (a changed file may have been deleted
    # or moved) and that are tracked .cs source. The workspace is the owning
    # solution project, because --include does not stop Honua.sln from loading.
    mapfile -t changed_arr < <(printf '%s\n' "${CHANGED_CS}" | sed '/^$/d' | while IFS= read -r f; do [[ -f "${f}" ]] && printf '%s\n' "${f}"; done)
    if [[ ${#changed_arr[@]} -eq 0 ]]; then
        echo "   (no changed .cs files on disk — skipping format check)"
        FORMAT_TARGET=()
    else
        FORMAT_SLNF="$(mktemp -p "${REPO_ROOT}" --suffix=.slnf)"
        CLEANUP_PATHS+=("${FORMAT_SLNF}")
        format_projects=()
        declare -A linked_compile_owners=()
        linked_compile_index_built=0
        for file in "${changed_arr[@]}"; do
            dir="$(dirname "${file}")"
            project=""
            while [[ "${dir}" != "." && "${dir}" != "/" ]]; do
                mapfile -t owners < <(find "${dir}" -maxdepth 1 -name '*.csproj' -print)
                if [[ "${#owners[@]}" -eq 1 ]]; then
                    project="${owners[0]}"
                    break
                elif [[ "${#owners[@]}" -gt 1 ]]; then
                    echo "❌ Ambiguous format owner for ${file}; run the changed projects explicitly." >&2
                    exit 1
                fi
                dir="$(dirname "${dir}")"
            done
            if [[ -n "${project}" ]]; then
                if [[ -z "${sln_member_paths[${project}]:-}" ]]; then
                    echo "❌ No validated solution project owns ${file}; run its format check explicitly." >&2
                    exit 1
                fi
                format_projects+=("${sln_member_paths[${project}]}")
                continue
            fi
            if [[ "${linked_compile_index_built}" != "1" ]]; then
                pre_pr_index_linked_compile_owners
                linked_compile_index_built=1
            fi
            mapfile -t linked_owners < <(printf '%s\n' "${linked_compile_owners[${file}]:-}" | sed '/^$/d' | sort -u)
            if [[ ${#linked_owners[@]} -eq 0 ]]; then
                echo "❌ No validated solution project owns ${file}; run its format check explicitly." >&2
                exit 1
            fi
            for owner in "${linked_owners[@]}"; do
                format_projects+=("${sln_member_paths[${owner}]}")
            done
        done
        printf '%s\n' "${format_projects[@]}" | jq -R . | jq -s 'unique | {solution:{path:"Honua.sln",projects:.}}' > "${FORMAT_SLNF}"
        FORMAT_TARGET=("${FORMAT_SLNF}")
        format_scope_args=(--include "${changed_arr[@]}")
        FORMAT_PROJECT_COUNT="$(jq '.solution.projects|length' "${FORMAT_SLNF}")"
        echo "   Format workspace: ${FORMAT_PROJECT_COUNT} owning project(s)."
        report_dependency_closure "${FORMAT_SLNF}" Format Debug
    fi
fi
format_timeout_command=""
if [[ ${#FORMAT_TARGET[@]} -gt 0 && "${FULL}" != "1" ]]; then
    format_timeout_command="$(select_pre_pr_format_timeout)"
fi
if [[ ${#FORMAT_TARGET[@]} -eq 0 ]]; then
    : # already reported "skipping format check" above
elif [[ "${DRY_RUN}" == "1" ]]; then
    if [[ "${FULL}" == "1" ]]; then
        echo "   [dry-run] Would run 'dotnet format Honua.sln --verify-no-changes' (whole solution)."
    elif [[ -n "${format_timeout_command}" ]]; then
        echo "   [dry-run] Would run '${format_timeout_command} 20m dotnet format <owning-project workspace> --include <${#changed_arr[@]} changed .cs files> --verify-no-changes'."
    else
        echo "   [dry-run] Would run 'dotnet format <owning-project workspace> --include <${#changed_arr[@]} changed .cs files> --verify-no-changes' (no GNU timeout; uncapped)."
    fi
else
    # Diagnostic verbosity makes dotnet-format log every analyzed document —
    # on a 76-project solution that is minutes of pure console I/O. The
    # failure output at normal verbosity still names each unformatted file.
    if [[ "${FULL}" == "1" ]]; then
        if ! dotnet format "${FORMAT_TARGET[@]}" "${format_scope_args[@]}" --no-restore --verify-no-changes --exclude-diagnostics "${review_build_diagnostics[@]}"; then
            echo "❌ Format check failed. Running 'dotnet format' to fix..."
            dotnet format "${FORMAT_TARGET[@]}" "${format_scope_args[@]}" --no-restore --exclude-diagnostics "${review_build_diagnostics[@]}"
            echo "✅ Code formatted. Please review changes and commit if needed."
            exit 1
        fi
    elif ! run_bounded_dotnet_format "${FORMAT_TARGET[@]}" "${format_scope_args[@]}" --verify-no-changes; then
        echo "❌ Format check failed. Running 'dotnet format' to fix..."
        run_bounded_dotnet_format "${FORMAT_TARGET[@]}" "${format_scope_args[@]}"
        echo "✅ Code formatted. Please review changes and commit if needed."
        exit 1
    fi
fi

if [[ "${FAST}" == "1" ]] && ! affected_contains "Honua.Postgres.Tests.csproj" && ! affected_contains "Honua.LoadTests.csproj"; then
    echo "5. No selected database suites in FAST mode; skipping PostGIS pre-pull."
elif [[ "${DRY_RUN}" == "1" ]]; then
    echo "5. [dry-run] Would pre-pull Docker images and run .NET tests (see selection below)."
else
    echo "5. Pre-pulling Docker images for faster tests..."
    # Resolve the tag from PostgresFixture rather than hardcoding it. This step
    # used to pull postgis/postgis:16-3.4-alpine, which NO Testcontainers
    # fixture has ever requested — the `-alpine` tag belongs to
    # nightly-slow-tier.yml's `services:` block. So every local pre-PR run
    # downloaded an image nothing used and then let Testcontainers pull the real
    # one cold anyway. Reading the fixture keeps the two from drifting again.
    PREPULL_IMAGE="$(grep -oE 'postgis/postgis:[0-9]+(\.[0-9]+)*-[0-9]+(\.[0-9]+)*' \
        tests/dotnet/Honua.TestKit.Postgres/PostgresFixture.cs 2>/dev/null | head -n 1 || true)"
    if [[ -z "${PREPULL_IMAGE}" ]]; then
        echo "   ⚠️ Could not resolve the PostGIS image from PostgresFixture.cs; skipping pre-pull"
    else
        docker pull "${PREPULL_IMAGE}" > /dev/null 2>&1 \
            || echo "   ⚠️ Could not pre-pull ${PREPULL_IMAGE}"
    fi
fi

echo "6. Running .NET tests..."
mkdir -p ./artifacts/test-results

COMPLETED_UNIT_FULL_SUITES=()
run_unit_project() {
    local proj="$1"
    if unit_project_selected "${proj}"; then
        if [[ "${DRY_RUN}" == "1" ]]; then
            echo "   - [dry-run] would run ${proj} (full suite)"
            return
        fi
        echo "   - ${proj}"
        dotnet test "${proj}" \
            --no-build \
            --no-restore \
            --configuration Release \
            --logger "console;verbosity=minimal" \
            --results-directory ./artifacts/test-results \
            -- RunConfiguration.MaxCpuCount=1
        case "${proj}" in
            tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj|tests/dotnet/Honua.Core.Security.Tests/Honua.Core.Security.Tests.csproj)
                COMPLETED_UNIT_FULL_SUITES+=(--completed-full-suite "${proj}") ;;
        esac
    else
        echo "   - skip ${proj} (not affected)"
    fi
}

run_unit_project tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj
run_unit_project tests/dotnet/Honua.Core.Security.Tests/Honua.Core.Security.Tests.csproj
run_unit_project tests/dotnet/Honua.LoadTests/Honua.LoadTests.csproj
run_unit_project tests/dotnet/Honua.Db.Postgres.Tests/Honua.Postgres.Tests.csproj

# Mirror the retained Server Fast smoke as well as the migrated unit smoke.
if [[ "${DRY_RUN}" == "1" ]]; then
    echo "   - [dry-run] would run Honua.Server.Tests (Tier=Fast; no build/restore)"
else
    dotnet test tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj \
        --no-build --no-restore --configuration Release --filter "Tier=Fast" \
        --logger "console;verbosity=minimal" --results-directory ./artifacts/test-results \
        -- RunConfiguration.MaxCpuCount=1
fi

# Preserve migrated Fast coverage even when --fast skips integration shards.
if [[ "${DRY_RUN}" == "1" ]]; then
    echo "   - [dry-run] would run catalogued isolated units (Tier=Fast; no build/restore)"
else
    "${PYTHON_BIN}" scripts/ci/test-projects.py gate-fast "${COMPLETED_UNIT_FULL_SUITES[@]}"
fi

# Service-free MCP registry/taxonomy governance mirrors the required lean gate.
# Keep this class-level filter broad so new drift tests are covered automatically.
if [[ "${DRY_RUN}" == "1" ]]; then
    echo "   - [dry-run] would run tests/dotnet/Honua.Ai.UnitTests (MCP registry/taxonomy drift)"
else
    echo "   - tests/dotnet/Honua.Ai.UnitTests (MCP registry/taxonomy drift)"
    dotnet test tests/dotnet/Honua.Ai.UnitTests/Honua.Ai.UnitTests.csproj \
        --no-build \
        --no-restore \
        --configuration Release \
        --filter "${MCP_GOVERNANCE_FILTER}" \
        --logger "console;verbosity=minimal" \
        --results-directory ./artifacts/test-results \
        -- RunConfiguration.MaxCpuCount=1
fi

# Server-test shards: run the targeted subset (or all, when run_all). FAST tier
# skips them entirely (CI / the merge queue is the gate); otherwise run them in
# parallel — each shard is its own dotnet-test process with its own Postgres
# container, so parallelism is modest by default.
if [[ "${FAST}" == "1" ]]; then
    echo "   (FAST tier: skipping Honua.Server.Tests shards — they run in CI / the merge queue)"
else
    # RUN_ALL_SHARDS / SHARD_REASON / SELECTED_SHARDS were resolved before the
    # build step so the build set could be pruned to match.
    echo "   Honua.Server.Tests shards (router: ${SHARD_REASON})..."
    if [[ -z "${SELECTED_SHARDS//[[:space:]]/}" ]]; then
        echo "   (no server-test shards selected for this diff)"
    elif [[ "${DRY_RUN}" == "1" ]]; then
        while IFS= read -r shard_name; do
            [[ -z "${shard_name}" ]] && continue
            if [[ -n "${NARROWED_SHARD_FILTER[${shard_name}]+set}" ]]; then
                echo "   - [dry-run] ${shard_name}: ${NARROWED_SHARD_REASON[${shard_name}]}"
            else
                echo "   - [dry-run] ${shard_name}: full shard filter (no safe capability narrowing)"
            fi
        done <<< "${SELECTED_SHARDS}"
    else
        # Timing hints only reorder the canonical selection. Missing or invalid
        # evidence retains the original order and cannot remove a selected shard.
        if ordered_shards="$("${PYTHON_BIN}" scripts/ci/shard-timing-plan.py order \
            --timings-dir "${HONUA_LOCAL_CI_TIMINGS:-artifacts/test-results}" <<< "${SELECTED_SHARDS}")"; then
            SELECTED_SHARDS="${ordered_shards}"
        else
            echo "   ⚠️ timing ordering unavailable; preserving canonical shard order"
        fi
        SHARD_PARALLELISM="${HONUA_PRE_PR_SHARD_PARALLELISM:-2}"
        SHARD_STATUS_DIR="$(mktemp -d)"
        echo "   (parallelism=${SHARD_PARALLELISM}; per-shard logs under ${SHARD_STATUS_DIR})"

        run_one_shard() {
            local shard_name="$1"
            local safe="${shard_name//[^A-Za-z0-9_]/_}"
            local shard_json log_name filter max_cpu_count test_timeout_minutes csproj exclude_fast
            shard_json="$(resolved_shard_json "${shard_name}")"
            if [[ -z "${shard_json}" ]]; then
                echo "unknown" > "${SHARD_STATUS_DIR}/${safe}.status"
                echo "   ⚠️ unknown shard '${shard_name}'"
                return
            fi
            log_name="$(jq -r '.log_name' <<< "${shard_json}")"
            filter="$(jq -r '.filter' <<< "${shard_json}")"
            if [[ -n "${NARROWED_SHARD_FILTER[${shard_name}]+set}" ]]; then
                filter="${NARROWED_SHARD_FILTER[${shard_name}]}"
                echo "   - ${shard_name}: ${NARROWED_SHARD_REASON[${shard_name}]}"
            fi
            max_cpu_count="$(jq -r '.max_cpu_count // ""' <<< "${shard_json}")"
            test_timeout_minutes="$(jq -r '(.test_timeout_minutes // .timeout_minutes) | tostring' <<< "${shard_json}")"
            # Forward the shard's test project (ADR-0042 split protocol projects). When a shard has
            # no csproj, this is empty and run-server-test-shard.sh falls back to the Honua.Server.Tests
            # monolith — matching CI. Without this, protocol-project shards run their filter against the
            # monolith locally and silently match zero tests.
            csproj="$(jq -r '.csproj // ""' <<< "${shard_json}")"
            # As in PR Gate: only Honua.Server.Tests has its Fast tests in another step.
            exclude_fast=false
            if [[ "${csproj:-${MONOLITH_TEST_PROJECT}}" == "${MONOLITH_TEST_PROJECT}" ]]; then
                exclude_fast=true
            fi
            if HONUA_SERVER_TEST_SHARD_NAME="${shard_name}" \
               HONUA_SERVER_TEST_EXCLUDE_FAST="${exclude_fast}" \
               HONUA_SERVER_TEST_CSPROJ="${csproj}" \
               HONUA_SERVER_TEST_CSPROJS="$(jq -c ' .csprojs // null' <<< "${shard_json}")" \
               HONUA_SERVER_TEST_FILTER="${filter}" \
               HONUA_SERVER_TEST_LOG_NAME="${log_name}" \
               HONUA_SERVER_TEST_TIMEOUT_MINUTES="${HONUA_PRE_PR_SERVER_TEST_TIMEOUT_MINUTES:-${test_timeout_minutes}}" \
               HONUA_SERVER_TEST_MAX_CPU_COUNT="${HONUA_PRE_PR_MAX_CPU_COUNT:-${max_cpu_count}}" \
               HONUA_SERVER_TEST_RESULTS_DIR="./artifacts/test-results" \
               HONUA_SERVER_TEST_CONFIGURATION="Release" \
               HONUA_SERVER_TEST_HEARTBEAT_SECONDS="${HONUA_PRE_PR_HEARTBEAT_SECONDS:-30}" \
               scripts/ci/run-server-test-shard.sh > "${SHARD_STATUS_DIR}/${safe}.log" 2>&1; then
                echo "pass" > "${SHARD_STATUS_DIR}/${safe}.status"
                echo "   ✅ ${shard_name}"
            else
                echo "fail" > "${SHARD_STATUS_DIR}/${safe}.status"
                echo "   ❌ ${shard_name} — tail of ${SHARD_STATUS_DIR}/${safe}.log:"
                tail -n 25 "${SHARD_STATUS_DIR}/${safe}.log" 2>/dev/null | sed 's/^/        /' || true
            fi
        }

        while IFS= read -r shard_name; do
            [[ -z "${shard_name}" ]] && continue
            # Throttle to SHARD_PARALLELISM concurrent shards (poll-based so it
            # works regardless of `wait -n` availability).
            while [[ "$(jobs -rp | wc -l)" -ge "${SHARD_PARALLELISM}" ]]; do sleep 0.5; done
            run_one_shard "${shard_name}" &
        done <<< "${SELECTED_SHARDS}"
        wait

        shard_failed=0
        for s in "${SHARD_STATUS_DIR}"/*.status; do
            [[ -e "${s}" ]] || continue
            [[ "$(cat "${s}")" == "pass" ]] || shard_failed=1
        done
        if [[ "${shard_failed}" -eq 1 ]]; then
            echo "❌ One or more server-test shards failed (logs in ${SHARD_STATUS_DIR})."
            exit 1
        fi
        rm -rf "${SHARD_STATUS_DIR}"
    fi
fi

# Catalogue/proof discovery needs the test-assembly closure. FAST defers it only
# after the contract guard accounts for the diff. Default, FULL, and hosted CI
# still run it. Source guards stay read-only: stale projections fail and are
# regenerated by their owner, not by this script.
if [[ "${BOUNDED_ARCHITECTURE}" == "1" ]]; then
    echo "   - deferred ${ARCHITECTURE_TEST_PROJECT} (catalogue/proof; default/FULL local and hosted CI)"
elif [[ "${DRY_RUN}" == "1" ]]; then
    echo "   - [dry-run] would run ${ARCHITECTURE_TEST_PROJECT} (catalogue/proof enforcement)"
else
    echo "   - ${ARCHITECTURE_TEST_PROJECT} (catalogue/proof enforcement)"
    dotnet test "${ARCHITECTURE_TEST_PROJECT}" \
        --no-build \
        --no-restore \
        --configuration Release \
        --logger "console;verbosity=minimal" \
        --results-directory ./artifacts/test-results \
        -- RunConfiguration.MaxCpuCount=1
fi

# Source topology guards have no integration-test project references.
if [[ "${DRY_RUN}" == "1" ]]; then
    echo "   - [dry-run] would run tests/dotnet/Honua.Architecture.SourceTests (source/file guards)"
else
    echo "   - tests/dotnet/Honua.Architecture.SourceTests (source/file guards)"
    dotnet test "${SOURCE_ARCHITECTURE_TEST_PROJECT}" \
        --no-build \
        --no-restore \
        --configuration Release \
        --logger "console;verbosity=minimal" \
        --results-directory ./artifacts/test-results \
        -- RunConfiguration.MaxCpuCount=1
fi

if [[ "${HONUA_PRE_PR_SKIP_AOT:-0}" == "1" || "${FAST}" == "1" ]]; then
    echo "7. Skipping AOT build (FAST tier or HONUA_PRE_PR_SKIP_AOT=1; AOT verified in CI)."
elif [[ "${DRY_RUN}" == "1" ]]; then
    if [[ "${AFFECTED}" == "ALL" ]] || affected_contains "Honua.Server.csproj"; then
        echo "7. [dry-run] Would test the AOT build (Honua.Server affected)."
    else
        echo "7. [dry-run] Would skip AOT build (Honua.Server not affected)."
    fi
elif [[ "${AFFECTED}" == "ALL" ]] || affected_contains "Honua.Server.csproj"; then
    echo "7. Testing AOT build..."
    (
        cd src/Honua.Server
        dotnet publish \
            --configuration Release \
            --runtime linux-x64 \
            --self-contained \
            -p:PublishAot=true \
            -p:HonuaStoreProfile=postgis \
            -p:HonuaUbuntuRuntimePublish=true \
            -p:HonuaBuildProfile=full \
            -p:HonuaUseSkiaNoDependencies=true \
            -p:HonuaProtocolProfile=all \
            -p:InvariantGlobalization=true \
            -p:StripSymbols=true \
            -o ./publish
    )
else
    echo "7. Skipping AOT build (Honua.Server not affected)."
fi

if [[ "${DRY_RUN}" == "1" ]]; then
    echo "8. [dry-run] Would run the local architecture review."
elif [[ -n "${PYTHON_BIN}" ]]; then
    echo "8. Local architecture review..."
    # PYTHONIOENCODING=utf-8: the review prints emoji, but Python on Windows
    # defaults stdout to the ANSI code page (cp1252) and dies with
    # UnicodeEncodeError — while printing its own error message, so the real
    # verdict is lost and the run looks like a review failure. Already the
    # default on Linux, so this is a no-op in CI.
    PYTHONIOENCODING=utf-8 "${PYTHON_BIN}" scripts/ci/local-architecture-review.py || {
        echo "❌ Architecture review found blocking issues!"
        echo "   Fix violations before creating PR"
        exit 1
    }
else
    echo "8. Skipping local architecture review (requires python3)"
    echo "   OpenAI architecture review will run automatically in CI"
fi

# ---------------------------------------------------------------------------
# Honest summary (#2951) — deliberately plain/greppable so it can be pasted
# straight into the PR template's Testing section as the evidence for
# "Ran scripts/ci/pre-pr-check.sh and all checks passed".
# ---------------------------------------------------------------------------
echo ""
echo "📋 Selection summary"
if [[ "${FULL}" == "1" ]]; then
    echo "  - Mode: FULL (every project, every shard, whole-solution format)"
else
    if [[ "${FAST}" == "1" ]]; then
        echo "  - Mode: SMART, FAST tier (shards + AOT deferred to CI)"
    else
        echo "  - Mode: SMART"
    fi
    if [[ -n "${SLNF:-}" && -f "${SLNF:-/dev/null}" ]]; then
        echo "  - Build set: $(jq -r '.solution.projects|length' "${SLNF}") projects (AFFECTED=$([[ "${AFFECTED}" == "ALL" ]] && echo ALL || echo scoped))"
    fi
    if [[ "${BOUNDED_ARCHITECTURE}" == "1" ]]; then
        echo "  - Architecture: source topology; catalogue/proof deferred to default/FULL and hosted CI"
    else
        echo "  - Architecture: full catalogue/proof enforcement"
    fi
    if [[ -n "${FORMAT_PROJECT_COUNT}" ]]; then
        echo "  - Format scope: ${#changed_arr[@]} changed .cs file(s) in ${FORMAT_PROJECT_COUNT} owning project(s)"
    else
        echo "  - Format scope: ${#changed_arr[@]} changed .cs file(s)"
    fi
fi
echo "  - ADR-0037 shard router reason: ${SHARD_REASON:-n/a}"
if [[ -n "${SELECTED_SHARDS//[[:space:]]/}" ]]; then
    selected_count="$(printf '%s\n' "${SELECTED_SHARDS}" | sed '/^$/d' | wc -l | tr -d ' ')"
    total_count="$(jq -r '.shards | length' .github/ci-shards.json)"
    echo "  - Server-test shards: ${selected_count}/${total_count} selected"
    narrowed_count="${#NARROWED_SHARD_FILTER[@]}"
    if [[ "${narrowed_count}" -gt 0 ]]; then
        echo "    - ${narrowed_count} of those capability-narrowed to proving tests only: ${!NARROWED_SHARD_FILTER[*]}"
    fi
else
    echo "  - Server-test shards: none selected"
fi
if [[ "${CAPABILITY_SELECTION_JSON}" != "{}" ]]; then
    echo "  - Capability crosswalk: runAll=${CAPABILITY_RUN_ALL:-n/a}, reason=$(jq -r '.reason // "n/a"' <<< "${CAPABILITY_SELECTION_JSON}"), capabilities=$(jq -r '.capabilities|length' <<< "${CAPABILITY_SELECTION_JSON}"), provingTests=${CAPABILITY_PROVING_TEST_COUNT:-0}, unmatchedSourceFiles=${CAPABILITY_UNMATCHED_COUNT:-0}"
fi
echo ""

if [[ "${DRY_RUN}" == "1" ]]; then
    echo "🔎 Dry run complete — nothing was restored, built, formatted, or tested."
    exit 0
fi

echo "✅ All pre-PR checks passed! Ready to create PR."
echo ""
echo "📋 Don't forget:"
echo "  - Commit message format: 'type: description (#issue-number)'"
echo "  - PR title matches commit message"
echo "  - PR description includes 'Fixes #<number>' or 'Closes #<number>'"
echo "  - Monitor CI for LLM architecture review feedback"
echo "  - Run with HONUA_PRE_PR_FULL=1 before release / large refactors"
