#!/usr/bin/env python3
"""Static regression checks for the shared lean-gate command contract."""

from __future__ import annotations

import os
import re
import shlex
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[3]
ACTION = ROOT / ".github" / "actions" / "lean-gate" / "action.yml"
SCOPE_SCRIPT = ROOT / "scripts" / "ci" / "compute-lean-gate-build-scope.sh"
FORMAT_SCOPE_SCRIPT = ROOT / "scripts" / "ci" / "compute-lean-gate-format-scope.sh"
FORMAT_ACTION = ROOT / ".github" / "actions" / "format-check" / "action.yml"
PR_GATE = ROOT / ".github" / "workflows" / "pr-gate.yml"
PRE_PR = ROOT / "scripts" / "ci" / "pre-pr-check.sh"
TEXT = ACTION.read_text(encoding="utf-8")
PRE_PR_TEXT = PRE_PR.read_text(encoding="utf-8")
FORMAT_TEXT = FORMAT_ACTION.read_text(encoding="utf-8")


def require_server_fast_scheduling(text: str) -> None:
    step = re.search(
        r"^    - name: Run \.NET Tests \(Server Fast Tier\)\n(.*?)(?=^    - name: |\Z)",
        text, re.MULTILINE | re.DOTALL)
    if step is None:
        raise AssertionError("Server Fast tier must execute")
    invocation = re.search(r"dotnet test (?:[^\n]*\\\n)*[^\n]*", step[1])
    if invocation is None:
        raise AssertionError("Server Fast tier must invoke dotnet test")
    arguments = shlex.split(invocation[0].replace("\\\n", " "))
    if arguments.count("--") != 1:
        raise AssertionError("Server Fast tier must bind inline xUnit settings")
    settings = arguments[arguments.index("--") + 1:]
    if sorted(settings) != ["xUnit.MaxParallelThreads=4", "xUnit.ParallelAlgorithm=conservative"]:
        raise AssertionError("Server Fast tier must use four conservative collection workers")


require_server_fast_scheduling(TEXT)
for setting in ("xUnit.MaxParallelThreads=4", "xUnit.ParallelAlgorithm=conservative"):
    for replacement in ("", setting + " " + setting, setting.replace("=", "=invalid", 1)):
        try:
            require_server_fast_scheduling(TEXT.replace(setting, replacement))
        except AssertionError:
            pass
        else:
            raise AssertionError("Server Fast scheduling checker accepted missing or conflicting settings")


def require(pattern: str, description: str, text: str = TEXT) -> None:
    if re.search(pattern, text, flags=re.MULTILINE) is None:
        raise AssertionError(f"lean gate must {description}")


require(
    r"dotnet build Honua\.sln \\\s+--no-restore",
    "build from the assets produced by its explicit restore",
)
for condition in re.findall(r"^\s+if: (.*steps\.test-roots\.outputs\.count.*)$", FORMAT_TEXT, flags=re.MULTILINE):
    if "steps.test-roots.outcome == 'skipped' ||" not in condition:
        raise AssertionError(
            "format-check analyzer steps must run when test-roots is skipped: " + condition
        )
if len(re.findall(r"steps\.test-roots\.outcome == 'skipped' \|\|", FORMAT_TEXT)) != 2:
    raise AssertionError("format-check restore and build steps must both handle a skipped test-roots step")
# The source analyzer pass narrows to the affected closure, which is only sound
# while every global analyzer input forces a full scope.
if 'source_args+=(--filter "${target}")' not in FORMAT_TEXT:
    raise AssertionError("format-check source analyzer pass must narrow to the affected build filter")
def _affected_projects(*changed: str) -> list[str]:
    with tempfile.TemporaryDirectory(prefix="honua-affected-") as directory:
        listing = Path(directory) / "changed.txt"
        listing.write_text("".join(f"{path}\n" for path in changed), encoding="utf-8")
        return subprocess.run(
            ["bash", str(ROOT / "scripts" / "ci" / "compute-affected-projects.sh")],
            env={**os.environ, "HONUA_CHANGED_FILES_FILE": str(listing), "BASE_REF": "HEAD"},
            cwd=ROOT, capture_output=True, text=True, check=True,
        ).stdout.split()


_TEST_ROOT = "tests/dotnet/Honua.Architecture.SourceTests/Honua.Architecture.SourceTests.csproj"
for _config in (".editorconfig", "src/.editorconfig", "src/Directory.Build.props",
                "eng/Honua.BuildProfiles.props", "eng/Honua.ServerLockFiles.props"):
    if _affected_projects(_config, _TEST_ROOT) != ["ALL"]:
        raise AssertionError(f"{_config} must force a full analyzer scope even in a mixed diff")
_linked = set(_affected_projects("src/Honua.Server/Startup/ServerCoreSchemaMigrations.cs"))
for _consumer in ("tests/dotnet/Honua.OData.TestHost/Honua.OData.TestHost.csproj",
                  "tests/dotnet/Honua.TestKit.Postgres.Hosting/Honua.TestKit.Postgres.Hosting.csproj"):
    if _consumer not in _linked:
        raise AssertionError(f"a linked Compile input must affect its linking project {_consumer}")
if "tests/dotnet/Honua.Azure.UnitTests/Honua.Azure.UnitTests.csproj" not in _affected_projects(
        "tests/dotnet/Shared/AlertUnitSupport/AzurePublisherFake.cs"):
    raise AssertionError("a shared file outside any project must affect the projects that link it")
if "src/Honua.Geoprocessing/Cli/Honua.Geoprocessing.Cli.csproj" not in _affected_projects(
        "docker/worker-customcode-dotnet/harness/src/Program.cs", _TEST_ROOT):
    raise AssertionError("an MSBuild **/ include must also match files zero directories deep")
_large = ["eng/Honua.BuildProfiles.props", _TEST_ROOT] + [
    f"docs/internal/generated/long/path/for/a/large/diff/file-{index}.md" for index in range(3000)]
if _affected_projects(*_large) != ["ALL"]:
    raise AssertionError("a large diff must not lose the shared-configuration fallback to SIGPIPE")
# Property-based includes, checked in a throwaway repository with the same script.
with tempfile.TemporaryDirectory(prefix="honua-linked-") as _directory:
    _repo = Path(_directory)
    (_repo / "scripts" / "ci").mkdir(parents=True)
    (_repo / "scripts" / "ci" / "compute-affected-projects.sh").write_text(
        (ROOT / "scripts" / "ci" / "compute-affected-projects.sh").read_text(encoding="utf-8"), encoding="utf-8")
    for _name, _include in (("Known", "$(MSBuildThisFileDirectory)../shared/**/*.cs"),
                            ("Unknown", "$(SharedRoot)/x.cs"), ("Unrelated", "../other/*.cs")):
        (_repo / _name).mkdir()
        (_repo / _name / f"{_name}.csproj").write_text(
            f'<Project><ItemGroup><Compile Include="{_include}" /></ItemGroup></Project>\n', encoding="utf-8")
    subprocess.run(["git", "init", "-q", str(_repo)], check=True)
    _listing = _repo / "changed.txt"
    _listing.write_text("shared/a.cs\n", encoding="utf-8")
    subprocess.run(["git", "-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid",
                    "commit", "-q", "--allow-empty", "-m", "fixture"], cwd=_repo, check=True)
    _owners = set(subprocess.run(
        ["bash", str(_repo / "scripts" / "ci" / "compute-affected-projects.sh")],
        env={**os.environ, "HONUA_CHANGED_FILES_FILE": str(_listing), "BASE_REF": "HEAD"},
        cwd=_repo, capture_output=True, text=True, check=True).stdout.split())
    if _owners != {"Known/Known.csproj", "Unknown/Unknown.csproj"}:
        raise AssertionError(f"project-directory properties expand and unknown ones count as affected, got {_owners}")
require(
    r"dotnet format Honua\.sln --verify-no-changes --no-restore ",
    "format without repeating restore after the full build",
    text=FORMAT_TEXT,
)
require(
    r"dotnet test tests/dotnet/Honua\.Server\.Tests/Honua\.Server\.Tests\.csproj \\\s+--no-build \\\s+--no-restore",
    "run the Server Fast smoke without rebuilding or restoring",
)
require(
    r"dotnet test tests/dotnet/Honua\.Architecture\.Tests/Honua\.Architecture\.Tests\.csproj \\\s+--no-build \\\s+--no-restore",
    "run architecture tests without rebuilding or restoring",
)
require(
    r"dotnet test tests/dotnet/Honua\.Ai\.UnitTests/Honua\.Ai\.UnitTests\.csproj \\\s+--no-build \\\s+--no-restore",
    "run the focused MCP roster drift smoke without rebuilding or restoring",
)
require(
    r'--filter "FullyQualifiedName~McpTaxonomyAlignmentTests\|FullyQualifiedName~CapabilityRegistryConformanceTests"',
    "gate the complete taxonomy-alignment and capability-registry conformance classes",
)
def require_local_mcp_filter(text: str) -> None:
    """Bind the complete filter to the actual MCP dotnet-test invocation.

    Accept a literal or one immutable-looking constant assignment before the
    call. Do not accept the right string elsewhere, a partial filter, or a
    correct constant that the command never uses. This is a static contract for
    the script's supported forms, not a general shell evaluator.
    """
    expected = "FullyQualifiedName~McpTaxonomyAlignmentTests|FullyQualifiedName~CapabilityRegistryConformanceTests"
    invocation = re.search(
        r"dotnet test tests/dotnet/Honua\.Ai\.UnitTests/Honua\.Ai\.UnitTests\.csproj"
        r"(?P<arguments>(?:[^\n]*\\\n)*[^\n]*)", text)
    if invocation is None:
        raise AssertionError("local pre-PR check must execute the MCP test project")
    arguments = invocation.group("arguments")
    filters = re.findall(r'--filter "([^"\n]*)"', arguments)
    if filters == [expected]:
        return
    assignments = list(re.finditer(r'^\s*(?:export )?MCP_GOVERNANCE_FILTER(?:\+)?=.*$', text, re.M))
    if (filters != ["${MCP_GOVERNANCE_FILTER}"] or len(assignments) != 1
            or assignments[0].start() >= invocation.start()
            or assignments[0].group().strip() != f'MCP_GOVERNANCE_FILTER="{expected}"'):
        raise AssertionError("lean gate must mirror the complete MCP drift class filter in the local pre-PR check")


require_local_mcp_filter(PRE_PR_TEXT)

# Mutation fixtures ensure resolving a constant does not weaken the contract.
for changed in (
    PRE_PR_TEXT.replace("FullyQualifiedName~McpTaxonomyAlignmentTests|FullyQualifiedName~CapabilityRegistryConformanceTests",
                        "FullyQualifiedName~McpTaxonomyAlignmentTests"),
    PRE_PR_TEXT.replace('--filter "${MCP_GOVERNANCE_FILTER}"', '--filter "FullyQualifiedName~McpTaxonomyAlignmentTests"'),
    PRE_PR_TEXT.replace('--filter "${MCP_GOVERNANCE_FILTER}"', '--filter "${OTHER_FILTER}"'),
    PRE_PR_TEXT + '\nMCP_GOVERNANCE_FILTER="FullyQualifiedName~McpTaxonomyAlignmentTests"\n',
):
    try:
        require_local_mcp_filter(changed)
    except AssertionError:
        pass
    else:
        raise AssertionError("local MCP filter checker accepted an incomplete or unbound filter")

# Every test/generator step must be excluded from build-only production, and
# restoration/compilation/format must be excluded from consumption-only testing.
steps = re.split(r"(?=^    - name: )", TEXT, flags=re.M)[1:]
for step in steps:
    name = step.splitlines()[0]
    if ('dotnet test ' in step or 'test-projects.py gate-fast' in step or 'Regenerate projections' in name):
        assert "if: inputs.phase != 'build'" in step, name
    if any(label in name for label in ['Compute gate build scope', 'Union producer test roots', 'Restore selected build scope', 'Build (warnings as errors)', 'Format Check']):
        assert "if: inputs.phase != 'test'" in step, name
# The producer shares a 10 GiB slice with runner services. Verify the actual
# restore/build steps rather than accepting resource settings elsewhere.
for name in ("Restore selected build scope", "Build (warnings as errors)"):
    step = next(step for step in steps if step.splitlines()[0] == f"    - name: {name}")
    for setting in ("DOTNET_PROCESSOR_COUNT: '4'", "DOTNET_CLI_USE_MSBUILD_SERVER: 'false'",
                    "MSBUILDDISABLENODEREUSE: '1'"):
        assert setting in step, (name, setting)
    invocations = re.findall(r"(?:dotnet build|scripts/ci/dotnet-restore-retry\.sh) (?:[^\n]*\\\n)*[^\n]*", step)
    assert len(invocations) == (2 if name.startswith("Build") else 1), name
    for invocation in invocations:
        arguments = shlex.split(invocation.replace("\\\n", " "))
        assert arguments.count('-maxcpucount:4') == 1, name
        assert not any(arg.startswith(('-m:', '/m:', '/maxcpucount:', '-maxcpucount:'))
                       and arg != '-maxcpucount:4' for arg in arguments), name
assert steps[0].startswith('    - name: Validate gate phase')
assert steps[1].startswith('    - name: Pre-pull Testcontainers PostGIS image')
assert TEXT.index('Regenerate projections') < TEXT.index('Run .NET Tests (Architecture Source)')
assert "default: 'all'" in TEXT and 'all|build|test)' in TEXT
assert TEXT.count('/p:RunAnalyzers="${GATE_RUN_ANALYZERS}"') == 2
assert re.search(r"run-analyzers:.*?\n(?:.*\n)*?\s+default: 'true'", TEXT)
assert TEXT.count('/p:PublishAot=false') == 3
assert TEXT.count('/p:UseSharedCompilation=false') == 2
assert '--projects-file "${PRODUCER_PROJECTS_FILE}"' in TEXT
assert '--base-filter "${GATE_BUILD_FILTER}" --output "${GATE_BUILD_FILTER}"' in TEXT

# ---------------------------------------------------------------------------
# Affected-scope build contract (epic #3213).
#
# `PR Gate` narrows the warnings-as-errors build to a generated solution filter.
# The invariants below are the ones whose violation is silent rather than loud:
# a narrowed build that forgets --no-restore or the warnings-as-errors property
# weakens the required gate without failing, and a test step added without a
# matching entry in the scope script's REQUIRED_TEST_PROJECTS blows up at run
# time with an opaque "assembly not found" from `--no-build`.
# ---------------------------------------------------------------------------

require(
    r"^\s{2}build-scope:\s*$",
    "expose a `build-scope` input",
)
require(
    r"build-scope:.*?\n(?:.*\n)*?\s+default: 'full'",
    "default `build-scope` to full so a new caller cannot silently narrow the gate",
)
require(
    r"dotnet build \"\$\{GATE_BUILD_FILTER\}\" \\\s+--no-restore \\\s+"
    r"--configuration Release \\\s+(?:-graphBuild -maxcpucount:4 \\\s+)?"
    r"/p:TreatWarningsAsErrors=true",
    "build the affected solution filter with the same "
    "--no-restore/Release/warnings-as-errors contract as the full build",
)
require(
    r"run: scripts/ci/compute-lean-gate-build-scope\.sh",
    "compute the build scope with the shared script",
)

# ---------------------------------------------------------------------------
# Affected-scope FORMAT contract. The format check keeps the Honua.sln
# workspace in every mode; 'affected' only adds --include over the diff's
# surviving formattable files. The silent-violation shapes here: a scoped run
# that drops --verify-no-changes or --no-restore weakens the gate without
# failing, a new caller inheriting 'affected' by default would narrow a gate
# it never asked to narrow, and an 'affected' mode without a non-empty include
# list must fail loudly rather than quietly formatting nothing.
# ---------------------------------------------------------------------------

require(
    r"^\s{2}format-scope:\s*$",
    "expose a `format-scope` input",
)
require(
    r"format-scope:.*?\n(?:.*\n)*?\s+default: 'full'",
    "default `format-scope` to full so a new caller cannot silently narrow "
    "the format check",
)
require(
    r"uses: \./\.github/actions/format-check",
    "delegate format execution to the shared format action",
)
require(
    r"run: scripts/ci/compute-lean-gate-format-scope\.sh",
    "compute the format scope with the shared script",
    text=FORMAT_TEXT,
)
require(
    r"dotnet format Honua\.sln --verify-no-changes --no-restore --verbosity diagnostic \\\s+"
    r"--include \"\$\{include_paths\[@\]\}\"",
    "run the scoped format check over the same solution workspace with the "
    "same --verify-no-changes/--no-restore contract as the full run",
    text=FORMAT_TEXT,
)
# Analyzer contract: a producer build without inline format skips analyzers,
# so the format action must build the same scope with analyzers, code style and
# documentation diagnostics as errors, and only the inline caller may opt out.
require(
    r"analyzer-build:.*?\n(?:.*\n)*?\s+default: 'true'",
    "default the format action's analyzer build on",
    text=FORMAT_TEXT,
)
require(
    r"BUILD_SCOPE: \$\{\{ inputs\.format-scope \}\}\n(?:.*\n)*?\s+run: scripts/ci/compute-lean-gate-build-scope\.sh",
    "scope the analyzer build with the shared build-scope script",
    text=FORMAT_TEXT,
)
require(
    r"dotnet build \"\$\{target\}\" \\\s+--no-restore \\\s+--configuration Release \\\s+-graphBuild \\\s+"
    r"/p:TreatWarningsAsErrors=true \\\s+/p:HonuaAnalyzerPartition=\"\$\{ANALYZER_PARTITION\}\" \\\s+"
    r"/p:EnforceCodeStyleInBuild=true \\\s+/p:GenerateDocumentationFile=true",
    "build with analyzers, code style and documentation diagnostics as errors",
    text=FORMAT_TEXT,
)
require(
    r"uses: \./\.github/actions/format-check\n\s+with:\n\s+format-scope: \$\{\{ inputs\.format-scope \}\}\n(?:\s+#.*\n)*\s+analyzer-build: 'false'",
    "skip the format action's analyzer build only for the inline caller whose build ran analyzers",
)
# Drafts execute formatting while ready PRs retain both strict analyzer passes.
format_matrix = re.search(r"include: \$\{\{ fromJSON\(github.event.pull_request.draft && '([^']+)' \|\| '([^']+)'\) \}\}", PR_GATE.read_text())
if not format_matrix:
    raise AssertionError('format matrix must distinguish draft and ready PRs')
import json
_draft, _ready = (json.loads(value) for value in format_matrix.groups())
assert [row['check'] for row in _draft] == ['Format']
assert [(row['check'], row['analyzer-partition'], row['analyzer-build']) for row in _ready] == [
    ('Format', 'all', 'false'), ('Analyzers', 'source', 'true'), ('Analyzers (tests)', 'tests', 'true'), ('Analyzers (server tests)', 'tests', 'true')]
assert [row.get('analyzer-test-partition', 'all') for row in _ready] == ['all', 'all', 'other', 'server']
assert _draft == _ready[:1]
_format_job = PR_GATE.read_text().split('  format:\n', 1)[1].split('\n  fast-tests:', 1)[0]
_wait = _format_job.split('- name: Await exact-head review', 1)[1].split('- uses:', 1)[0]
assert "github.event.pull_request.draft != true" in _wait
for _name in ['Setup .NET', 'Restore', 'Format Check']:
    _step = _format_job.split('- name: ' + _name, 1)[1].split('- name:', 1)[0]
    assert "github.event.pull_request.draft == true" in _step
require(
    r"format-scope: affected\n\s+format: \$\{\{ matrix\.format \}\}\n"
    r"\s+analyzer-build: \$\{\{ matrix\.analyzer-build \}\}\n"
    r"\s+analyzer-partition: \$\{\{ matrix\.analyzer-partition \}\}",
    "pass each format matrix job its own check",
    text=PR_GATE.read_text(encoding="utf-8"),
)

require(
    r"include list is missing or empty",
    "fail loudly when format scope says 'affected' without a non-empty "
    "include list",
    text=FORMAT_TEXT,
)

if not SCOPE_SCRIPT.is_file():
    raise AssertionError(f"lean gate must ship {SCOPE_SCRIPT.relative_to(ROOT)}")
SCOPE_TEXT = SCOPE_SCRIPT.read_text(encoding="utf-8")

seeded = set()
for group_array in ("SERVER_TEST_PROJECTS", "ARCHITECTURE_TEST_PROJECTS"):
    block = re.search(rf"{group_array}=\(\n(.*?)\n\)", SCOPE_TEXT, flags=re.DOTALL)
    if block is None:
        raise AssertionError(f"compute-lean-gate-build-scope.sh must declare {group_array}")
    seeded |= set(re.findall(r'"([^"]+\.csproj)"', block.group(1)))

# Every project the gate's own `dotnet test` steps execute must be compiled by a
# narrowed build, because all of them run --no-build.
executed = set(re.findall(r"dotnet test (\S+\.csproj)", TEXT))
# Projection generation consumes Ai.Tests; native capability discovery also
# requires the GDAL test output. These are producer roots, not extra test runs.
generation_inputs = {
    "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj",
    "tests/dotnet/Honua.Worker.Gdal.Tests/Honua.Worker.Gdal.Tests.csproj",
}
executed |= generation_inputs

if seeded != executed:
    missing = sorted(executed - seeded)
    extra = sorted(seeded - executed)
    raise AssertionError(
        "compute-lean-gate-build-scope.sh test group roots must be exactly the "
        "projects the lean gate's --no-build verification and generation require; "
        f"missing={missing} unexpected={extra}"
    )

# ---------------------------------------------------------------------------
# Caller contract: only `PR Gate` narrows, and it must check out deeply enough
# for the narrowing to have a diff base at all. fetch-depth 1 would not fail —
# it would silently force-full every run and make the whole change a no-op.
# ---------------------------------------------------------------------------

PR_GATE_TEXT = PR_GATE.read_text(encoding="utf-8")
# Build-output caching belongs to the setup action that runs before lean-gate.
# Bound this match to that invocation so another job cannot satisfy it.
require(
    r"^  pr-gate:\n(?:(?!^  \S)[\s\S])*?"
    r"uses: \./\.github/actions/setup-dotnet-ci\n"
    r"        with:\n(?:          [^\n]*\n)*?"
    r"          enable-build-cache: \$\{\{ vars\.PR_GATE_BUILD_CACHE == 'true' "
    r"&& 'true' \|\| 'false' \}\}$",
    "opt PR Gate into build caching only through vars.PR_GATE_BUILD_CACHE, "
    "defaulting off",
    text=PR_GATE_TEXT,
)
require(
    r"uses: \./\.github/actions/lean-gate\n(?:.*\n)*?\s+build-scope: affected",
    "have pr-gate.yml pass build-scope: affected",
    text=PR_GATE_TEXT,
)
require(
    r"uses: \./\.github/actions/lean-gate\n(?:.*\n)*?\s+prepull-postgis: 'true'",
    "have PR Gate enable the PostGIS pre-pull",
    text=PR_GATE_TEXT,
)
require(
    r"format:\n[\s\S]*?uses: \./\.github/actions/format-check\n"
    r"\s+with:\n\s+format-scope: affected",
    "run affected-scope format in a parallel PR Gate job",
    text=PR_GATE_TEXT,
)
require(
    r"uses: \./\.github/actions/lean-gate\n(?:.*\n)*?\s+run-format: 'false'",
    "disable only the serialized PR format invocation",
    text=PR_GATE_TEXT,
)
def require_required_gate_contract(text: str) -> None:
    block = re.search(r"^  required:\n(?:(?!^  \S)[\s\S])*", text, re.MULTILINE)
    if block is None:
        raise AssertionError("lean gate must retain the required aggregator")
    expected_name = "${{ github.event.pull_request.draft && 'PR Gate (draft)' || 'PR Gate' }}"
    require(
        r"^    name: " + re.escape(expected_name) + r"$",
        "reserve the required PR Gate context for ready verification",
        text=block[0],
    )
    require(
        r"^    needs: \[pr-gate, fast-tests, fast-server-tests, format, ci-router-validation, affected-shards, server-test-producer, protocol-client-tests, serving-smoke-verdict, postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility\]$",
        "keep the fail-closed aggregator dependencies over build/tests, format, "
        "CI router validation, affected shards, the server-test producer, the protocol proofs, the path-gated lanes and the previous-image proof",
        text=block[0],
    )


require_required_gate_contract(PR_GATE_TEXT)
for old, new in (
    ("name: ${{ github.event.pull_request.draft && 'PR Gate (draft)' || 'PR Gate' }}", "name: PR Gate"),
    ("'PR Gate (draft)' || 'PR Gate'", "'PR Gate' || 'PR Gate (draft)'"),
    ("needs: [pr-gate, fast-tests, fast-server-tests, format, ci-router-validation, affected-shards, server-test-producer, protocol-client-tests, serving-smoke-verdict, postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]",
     "needs: [pr-gate, fast-tests, format, ci-router-validation, affected-shards, server-test-producer, protocol-client-tests, serving-smoke-verdict, postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]"),
    ("protocol-client-tests, serving-smoke-verdict, postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]",
     "protocol-client-tests, postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]"),
    ("serving-smoke-verdict, postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]",
     "serving-smoke-verdict, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]"),
    ("postgres-compat, aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]",
     "postgres-compat, protocol-profiles, js-typecheck, previous-image-compatibility]"),
    ("aot-publish-smoke, protocol-profiles, js-typecheck, previous-image-compatibility]",
     "aot-publish-smoke, js-typecheck, previous-image-compatibility]"),
    ("protocol-profiles, js-typecheck, previous-image-compatibility]",
     "protocol-profiles, previous-image-compatibility]"),
    ("js-typecheck, previous-image-compatibility]",
     "js-typecheck]"),
):
    if old not in PR_GATE_TEXT:
        raise AssertionError("required aggregator mutation must change the workflow")
    try:
        require_required_gate_contract(PR_GATE_TEXT.replace(old, new))
    except AssertionError:
        pass
    else:
        raise AssertionError("required aggregator checker accepted an unsafe context or missing dependency")
require(
    r"ci-router-validation:\n[\s\S]*?run: scripts/ci/pr-touches-ci-surface\.sh --github-output",
    "classify every PR Gate run for CI-surface changes before deciding "
    "whether to run the router/merge-authority guards",
    text=PR_GATE_TEXT,
)
require(
    r"steps\.ci-surface\.outputs\.ci_surface == 'true'\n"
    r"\s+run: \|\n\s+scripts/ci/validate-ci-router\.sh\n"
    r"\s+bash scripts/ci/validate-single-merge-authority\.sh",
    "run both trunk-only router guard scripts in PR Gate when a PR touches "
    "the CI surface",
    text=PR_GATE_TEXT,
)
require(
    r"format:\n[\s\S]*?- name: Await exact-head review\n"
    r"\s+if: env\.REVIEW_FIRST_MODE == 'enforce'[\s\S]*?exit 1",
    "fail the format job on enforced attempt 1 so rerun-failed-jobs releases it",
    text=PR_GATE_TEXT,
)
require(
    r"required:\n[\s\S]*?- name: Revalidate exact-head review before success\n"
    r"\s+if: env\.REVIEW_FIRST_MODE == 'enforce'[\s\S]*?"
    r"require\(`\$\{process\.env\.GITHUB_WORKSPACE\}/\.github/scripts/revalidate-exact-head-review\.cjs`\);\n"
    r"\s+await revalidate\(\{ github, context, core, expectedHead: '\$\{\{ github\.event\.pull_request\.head\.sha \}\}' \}\);",
    "revalidate exact-head review after both parallel paths complete",
    text=PR_GATE_TEXT,
)
require(
    r"uses: actions/checkout@[^\n]+\n\s+with:\n\s+fetch-depth: 2",
    "have pr-gate.yml check out with fetch-depth 2 so the merge ref's base "
    "parent exists locally",
    text=PR_GATE_TEXT,
)

# ---------------------------------------------------------------------------
# Behavioural smoke for the scope script's fail-safe directions. Both scripts
# must at minimum parse, and the two "never narrow" paths must actually not
# narrow — a regression here does not fail loudly at run time, it quietly builds
# less than the gate promises.
# ---------------------------------------------------------------------------

PREPULL_SCRIPT = ROOT / "scripts" / "ci" / "prepull-testcontainers-postgis.sh"
if not PREPULL_SCRIPT.is_file():
    raise AssertionError(f"lean gate must ship {PREPULL_SCRIPT.relative_to(ROOT)}")
PREPULL_TEXT = PREPULL_SCRIPT.read_text(encoding="utf-8")

# The governance assertions stay on the required PR Gate path. Pin both ends
# of the concurrency contract: start the best-effort image pull before restore
# and build, then await it immediately before the Testcontainers-backed test.
require(
    r"\s+- name: Pre-pull Testcontainers PostGIS image \(background\)\n"
    r"\s+if: inputs\.phase != 'build' && inputs\.prepull-postgis == 'true'\n"
    r"\s+shell: bash\n\s+run: scripts/ci/prepull-testcontainers-postgis\.sh",
    "start the Testcontainers PostGIS pre-pull only for verification phases",
)
require(
    r"- name: Await Testcontainers PostGIS pre-pull\n"
    r"\s+if: inputs\.phase != 'build' && inputs\.prepull-postgis == 'true' && "
    r"contains\(fromJSON\('\[\"all\",\"server-governance\"\]'\), inputs\.test-group\)\n"
    r"\s+shell: bash\n"
    r"\s+run: scripts/ci/prepull-testcontainers-postgis\.sh --await\n\n"
    r"\s+- name: Run \.NET Tests \(Server Governance/Drift\)",
    "await the PostGIS pre-pull immediately before Server Governance/Drift",
)
require(
    r"dotnet test tests/dotnet/Honua\.Server\.Tests/Honua\.Server\.Tests\.csproj \\\n"
    r"\s+--no-build \\\n\s+--no-restore \\\n\s+--configuration Release \\\n"
    r'\s+--filter "Category=Architecture\|FullyQualifiedName~AlertPreviewFloorTests"',
    "preserve the complete Server governance/drift filter and retained alerting Preview floors",
    text=TEXT,
)
require(
    r'FIXTURE="tests/dotnet/Honua\.TestKit\.Postgres/PostgresFixture\.cs"[\s\S]*?'
    r'resolve_image\(\) \{[\s\S]*?grep[^\n]+"\$\{FIXTURE\}"[\s\S]*?\}[\s\S]*?'
    r'image="\$\(resolve_image \|\| true\)"[\s\S]*?'
    r'nohup docker pull "\$\{image\}" > "\$\{LOG_FILE\}" 2>&1 &$',
    "resolve the PostGIS image from the Testcontainers fixture and pull it asynchronously",
    text=PREPULL_TEXT,
)
if not FORMAT_SCOPE_SCRIPT.is_file():
    raise AssertionError(
        f"lean gate must ship {FORMAT_SCOPE_SCRIPT.relative_to(ROOT)}"
    )

for script in (SCOPE_SCRIPT, FORMAT_SCOPE_SCRIPT, PREPULL_SCRIPT):
    if subprocess.run(["bash", "-n", str(script)]).returncode != 0:
        raise AssertionError(f"{script.relative_to(ROOT)} is not valid bash")


def scope_mode(script: Path, **overrides: str) -> str:
    with tempfile.TemporaryDirectory() as tmp:
        output = Path(tmp) / "gh-output"
        output.touch()
        env = {
            **os.environ,
            "GITHUB_OUTPUT": str(output),
            "GATE_FILTER_PATH": str(Path(tmp) / "gate.slnf"),
            "GATE_FORMAT_INCLUDE_PATH": str(Path(tmp) / "format-include.txt"),
            **overrides,
        }
        result = subprocess.run(
            [str(script)], env=env, capture_output=True, text=True
        )
        if result.returncode != 0:
            raise AssertionError(
                f"{script.name} exited {result.returncode}: {result.stderr}"
            )
        modes = re.findall(r"^mode=(\S+)$", output.read_text(encoding="utf-8"), re.M)
        if len(modes) != 1:
            raise AssertionError(f"expected exactly one mode= output, got {modes}")
        return modes[0]


if scope_mode(SCOPE_SCRIPT, BUILD_SCOPE="full", GITHUB_EVENT_NAME="pull_request") != "full":
    raise AssertionError("build-scope=full must never narrow the build")
if scope_mode(SCOPE_SCRIPT, BUILD_SCOPE="affected", GITHUB_EVENT_NAME="merge_group") != "full":
    raise AssertionError(
        "a merge_group batch has no trustworthy diff base and must build the "
        "full solution; it is the backstop for the per-PR narrowing"
    )
if scope_mode(FORMAT_SCOPE_SCRIPT, FORMAT_SCOPE="full", GITHUB_EVENT_NAME="pull_request") != "full":
    raise AssertionError("format-scope=full must never narrow the format check")
if scope_mode(FORMAT_SCOPE_SCRIPT, FORMAT_SCOPE="affected", GITHUB_EVENT_NAME="merge_group") != "full":
    raise AssertionError(
        "a merge_group batch has no trustworthy diff base and must format the "
        "full solution; it is the backstop for the per-PR --include narrowing"
    )

print("Lean-gate command contract fixtures passed.")

# Dynamic isolated Fast projects must be the same reviewed catalog in build and run.
require(r'python3 scripts/ci/test-projects\.py gate-fast-projects',
        'seed catalogued unit Fast projects in the combined build', text=SCOPE_TEXT)
require(r'unit-fast\) ROOT_PROJECTS=\("\$\{UNIT_FAST_TEST_PROJECTS\[@\]\}"\)',
        'build the dynamic Fast smoke inputs in the job that runs them', text=SCOPE_TEXT)
require(r'architecture\) ROOT_PROJECTS=\("\$\{ARCHITECTURE_TEST_PROJECTS\[@\]\}" "\$\{SERVER_TEST_PROJECTS\[@\]\}"\)',
        'build Server.Tests for the admin parity export that projection regeneration runs', text=SCOPE_TEXT)
require(
    r"- name: Regenerate admin parity exports\n"
    r"\s+if: inputs\.phase != 'build' && contains\(fromJSON\('\[\"server-fast\",\"server-governance\"\]'\), inputs\.test-group\)\n"
    r"[\s\S]*?generate-admin-operation-parity-exports\.sh --configuration Release --no-build --no-restore",
    "refresh the admin parity exports Server.Tests compares before the server groups test",
)
assert TEXT.index("- name: Regenerate admin parity exports") < TEXT.index("- name: Run .NET Tests (Server Fast Tier)")
require(r'python3 scripts/ci/test-projects\.py gate-fast\s',
        'execute the catalogued isolated Fast smoke without another build')
require(
    r"python3 -m unittest discover -s certification/bounded-roster/tests",
    "run bounded-roster unit tests in PR Gate",
    text=PR_GATE_TEXT,
)
