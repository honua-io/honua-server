---
type: reference
title: "ADR-0095: Unified Test Standard and Enforceable Verification Policy"
description: "Codifies the 7-layer test vocabulary, API-surface coverage doctrine (no line/branch gates), fail-closed CI contracts, and architecture-test enforcement."
---
# ADR-0095: Unified Test Standard and Enforceable Verification Policy

## Status

Accepted (2026-12-22).

Builds on `ADR-0011` (API-surface and operation coverage), `ADR-0037` (CI test tiers, exact-split sharding, and non-skipping flake reporting), and `ADR-0042` (per-protocol test project split). Where older wording in `ADR-0011` or `ADR-0037` references line/branch code-coverage targets or removed coverage-upload tooling, this ADR supersedes it.

## Context

Tests are only a release gate if they use shared layer definitions, fail closed when infrastructure or filters break, and cover every implemented surface. Line and branch coverage percentages can read high while leaving entire endpoints, refusal paths, or validators untested; silent skips and vacuous architecture scans report green while exercising zero code.

To make test policy enforceable by CI and architecture tests rather than convention alone, this ADR records one standard across C#, Python, TypeScript/JavaScript, and shell test suites in `honua-server` (and serves as the reference contract for sibling public repositories).

## Decision

### 1. Core Doctrine: API-Surface Coverage (No Line or Branch Targets)

`honua-server` does **not** enforce line or branch code-coverage thresholds, coverage upload steps, or coverage-collector gates.

Instead, every implemented public surface must pass a **two-gate pattern**:

1. **Drift check** — the canonical inventory matches the live implementation (no unregistered surface, no stale allowlist entry).
2. **Coverage check** — every inventoried item has at least one real test at the required layer, with `discovered > 0` and zero silent skips.

| Surface | Canonical Inventory | Required Tests | Primary Gate |
|---|---|---|---|
| HTTP endpoints | `EndpointRegistry.All` (`src/Honua.Server/EndpointRegistry*.cs`, 33 partial files) | ≥1 `integration` test with `[Endpoint("METHOD /path")]`, plus anonymous denial for authorized routes | `tests/dotnet/Honua.Architecture.Tests/ApiSurfaceCoverageTests.cs`, `EndpointRegistryDriftTests.cs`, `tests/dotnet/Honua.Server.Tests/Features/Security/RouteAuthorizationInventoryGuardTests.cs` |
| Non-route operations (`WFS`, `gRPC`, dispatch) | `OperationRegistry.All` (`src/Honua.Server/OperationRegistry.cs`) | ≥1 `integration` test with `[InterfaceOperation(protocol, op)]` | `tests/dotnet/Honua.Architecture.Tests/OperationCoverageTests.cs` |
| MCP tools | Exported tool registry / tool schemas | ≥1 `integration` test plus ≥1 refusal or malformed-frame test per tool ID | Surface drift + coverage tests |
| Python gates, validators, and CLIs | AST entrypoints or surface manifest | ≥1 happy-path test plus ≥1 fail-closed test in a PR-wired CI job | Script unit test suites |
| JS/TS commands and launchers | Package `bin` / exported command list | ≥1 happy-path test plus ≥1 refusal test in a PR-wired CI job | Node/browser test suites |
| UI screens (sibling console) | Route/page inventory | ≥1 `component` render test (happy, empty/error, 401) plus `journey` tests for critical paths | Screen surface tests |

The generated files `.github/api-surface-projects.props` and `.github/api-surface-assemblies.txt` (produced by `scripts/ci/test-projects.py`, imported by `tests/dotnet/Honua.Architecture.Tests/Honua.Architecture.Tests.csproj`, and loaded by `ArchitectureTestHelpers.IntegrationTestAssemblies()`) are the **API-surface assembly catalog**. They must remain intact and non-empty.

### 2. Seven Canonical Test Layers

Use these **exact seven layer names** across test projects, markers, manifests, CI jobs, and documentation. Do not introduce synonyms (`smoke`, `functional`, `harness`) as layer names.

| Layer | Definition | Allowed Fakes | DB / Network / Clock / FS | Per-Test Budget | Tier (`Tiers.cs`) | CI Stage |
|---|---|---|---|---|---|---|
| `architecture` | Structural, dependency, registry-drift, and API-surface rules | None (reads assemblies, AST, or files) | None / None / None / read-only repo | < 200 ms | `Tier=Fast` | PR |
| `unit` | Pure logic of one unit with no I/O | In-memory kit fakes; mocks only at external edges | None / None / fake `TimeProvider` / none | < 100 ms | `Tier=Fast` | PR |
| `component` | One subsystem, handler, or CLI wired to real DI and serialization | Kit in-memory stores and scripted HTTP | Optional in-memory or SQLite / loopback `0` / fake / temp dir | < 1 s | `Tier=Fast` | PR |
| `integration` | Real host plus real database, process, container, or cross-module contract | External third-party SaaS/cloud only (scripted) | Real containerized PostgreSQL/PostGIS / loopback `0` / fake or DB clock / temp dir | < 15 s | `Tier=Integration` | PR (sharded), post-merge |
| `conformance` | External spec/protocol oracle (`OGC`, `CITE`, `WFS`, `MCP`, `STAC`, `CNG`) | None for protocol under test | Real host + DB / loopback `0` / real / temp dir | < 60 s | `Tier=Integration` or `Slow` | post-merge / nightly |
| `journey` | End-to-end user or operator flow against shipping artifacts | External billing/auth only | Real stack / loopback `0` / real / temp dir | < 120 s | `Tier=Slow` | PR (core), nightly, release gate |
| `live` | Real cloud environment, credentials, or deployed stack | None | Real cloud/DB / real TLS / real / real | < 180 s | `Tier=Slow` | nightly, release gate |

Layer invariants:

- **Exact layer assignment and non-vacuous scope.** Every test declares its layer via attribute, marker, or directory and uses only the dependencies allowed for that layer. Every architecture rule that scans types, files, or directories must assert `matchedCount > 0` and must not silently `continue` past missing directories.
- **No environment-flag downgrades.** In CI, `integration` and `live` tests must fail closed when a required tool, environment variable, or container is missing. Silent `Skip` converts broken infrastructure into green checks.

### 3. Layout, Naming, Structure, and Data-Driven Cases

- **Mirror source paths:**
  - C#: `tests/dotnet/<Assembly>.<Layer>Tests/` (or `<Assembly>.Tests/` for integration), matching `src/<Assembly>/<Dir>/<Type>.cs` → `<Dir>/<Type>Tests.cs`. Keep xUnit `[CollectionDefinition]` types co-located in test assemblies, never in class-library kit projects.
  - Python: `tests/<layer>/<pkg>/test_<module>.py` (or co-located `tools/<pkg>/tests/`) with `__init__.py` in every directory and no colliding basenames within a runner scope.
  - TypeScript/JS: `tests/<layer>/<pkg>/<mod>.test.{ts,mjs}` (`*.spec.ts` for browser `journey` tests).
  - Shell: `<script_dir>/tests/test_<script>.sh`.
- **Naming:** state unit, condition, and expected outcome (`<Unit>_<Condition>_<ExpectedOutcome>`, `test_<unit>_<condition>_<expected_outcome>`, or `'<unit> <condition> <expected outcome>'`). Avoid campaign-named grab-bag files and vague suffixes (`Works`, `HandlesGracefully`).
- **AAA and one behaviour per test:** keep Arrange, Act, and Assert cleanly separated and scoped to one contract per test.
- **Data-driven matrices:** use `[Theory]` with `[InlineData]`/`[MemberData]`, `@pytest.mark.parametrize`/`subTest`, or table-driven loops instead of copy-pasted test bodies. Custom trait attributes must implement `ITraitAttribute` with a discoverer so test filters actually see them.

### 4. Shared Test Kits and Cross-Repo Contracts

- **One shared kit per language per repository (Rule of Two).** Keep a helper local until a second test file in a different directory needs it, then promote it to the repository's single kit with typed signatures. Never import helpers from another `test_*.py` or `*Tests.cs` file.
  - In `honua-server`, consolidate C# shared helpers under `Honua.TestKit.{Abstractions,Core,Postgres}` (retiring duplicate single-consumer types and redundant linking), Python helpers under `tests/python/shared/` (one shared kit), JS helpers under `tests/js/shared/`, and shell CITE helpers under `scripts/conformance/cite/lib/` (e.g., `cite-result-gate.sh`).
- **Producer-owned pinned contracts.** Shared schemas and contract specs are owned by one producer repository. Consumers pin a versioned copy with recorded commit SHA and SHA-256 digest and fail CI on drift rather than publishing redundant multi-language fixture packages.

### 5. Fakes, Mocks, and Determinism

- **Prefer real implementations or stateful kit in-memory fakes.** Standardize on one mocking library per language (`NSubstitute` in C#; `unittest.mock` with `spec=`/`autospec=True` in Python). Do not use bare unspecced mocks or no-op retry/fallback stubs.
- **Never mock the system under test or its own validators.** Mocks are restricted to external I/O boundaries when no kit fake or real container applies at that layer.
- **Inject clocks; no sleep synchronization.** Use `TimeProvider` (e.g., `tests/dotnet/Honua.TestKit.Core/Helpers/TransitionClock.cs`), injected clock callables, or fake timers with bounded readiness waits—never `Thread.Sleep`, literal `Task.Delay`, `time.sleep`, or `setTimeout` synchronization in `unit` or `component` tests.
- **Isolation:** bind ephemeral port `0`, seed PRNGs explicitly, allocate per-test temp directories during setup/fixture (never at import time), and avoid concurrent mutation of process-wide environment variables, `PATH`, or connection pools.
- **No wall-clock performance assertions on shared runners.** Assert structural complexity, query counts, resource deltas, or explicit cancellation/exit codes rather than elapsed milliseconds.

### 6. Effectiveness and Clean Test Code

- **Regression tests fail before the fix.** Every bug fix ships with a regression test covering the exact broken path, verified to fail before the fix.
- **Security tests include explicit refusals.** Cover anonymous `401`, wrong-role `403`, field-masking side channels, path/XML/symlink escapes, malformed wire frames, and fail-closed approval gates. Authorization allowlists (such as `tests/dotnet/Honua.Server.Tests/Features/Security/route-authorization-allowlist.txt`) shrink monotonically; net additions require security review.
- **Every test must be able to fail.** Ban unawaited async assertions, assertions gated behind unguarded `if` blocks, empty `catch`/`except` blocks, tautologies, and zero-assert tests.
- **Reviewable golden files.** Commit deterministic text/JSON goldens where feasible and require SHA-256 manifest verification when binary fixtures are unavoidable.
- **Clean code for tests.** Keep tests short and focused (target ≤ 60 lines per test and ≤ 500 lines per file), use strict typing (no `any` in TS/JS helpers), prefer semantic/ARIA/test-id locators over brittle CSS chains, call public APIs instead of private reflection (`BindingFlags.NonPublic`) or local copies of production logic, and avoid history or ticket comments.

### 7. Fail-Closed CI Contract

- **Exact shard/job mapping.** Every test project and file belongs to exactly one shard/job in `.github/ci-shards.json` (or the repository's language runner manifest), validated by `scripts/ci/check-server-test-shard-coverage.py` and `scripts/ci/validate-ci-router.sh`. Unmapped files, double-mapped classes, wildcard filters that drop files, and swallowed failures (`|| echo ::warning::`) must fail CI.
- **Non-vacuous execution.** Every required test job and surface gate asserts `planned > 0`, `executed == planned`, `skipped == 0`, and `failed == 0` from machine-readable results (TRX/JUnit/TAP). `ArchitectureTestHelpers.IntegrationTestAssemblies()` already fails when the assembly catalog is missing or empty; extend the same non-vacuous guarantee to every architecture scan and CI runner.
- **Bounded, issue-backed quarantine.** Quarantined tests are tracked by `scripts/ci/flake_quarantine.py` (schema `honua.flake-quarantine/v1`, maximum `25` entries, maximum age `14` days) and guarded against PR-local tampering by `scripts/ci/quarantine_pr_guard.py`. Quarantined tests remain visible in API-surface coverage, carry an active tracking issue and ISO expiry date, and never hide behind bare `Skip` attributes.

### 8. Current Enforcement and Ratchet Transition

Existing enforcement verified on `origin/trunk`:
- `ApiSurfaceCoverageTests.cs`, `OperationCoverageTests.cs`, `EndpointRegistryDriftTests.cs`, and `RouteAuthorizationInventoryGuardTests.cs` enforce API-surface and route-inventory gates against `.github/api-surface-assemblies.txt`.
- `ArchitectureTestHelpers.IntegrationTestAssemblies()` fails closed if the assembly catalog is missing or empty.
- `SourceArchitectureIsolationTests.cs` isolates `Honua.Architecture.SourceTests` to `Honua.TestKit.Abstractions`.
- `flake_quarantine.py` and `quarantine_pr_guard.py` enforce the 25-entry / 14-day quarantine contract.
- `Tiers.cs` (`Fast`, `Integration`, `Slow`) and `FlakyTestAttribute.cs` define the core xUnit tier and non-skipping flake metadata.

Known gaps addressed via shrink-only ratchets (without breaking trunk while migrating):
- Architecture rules that scan moved namespaces (`DependencyRulesTests.cs`, `VerticalSliceIsolationTests.cs`) or missing directories (`InfrastructureProtocolBackEdgeRatchetTests.cs`) must assert non-empty match sets rather than passing vacuously.
- `route-authorization-allowlist.txt` currently excludes 817 routes from `AuthorizedRouteAnonymousDenialMatrixTests.cs` and is ratcheted downward.
- `.github/ci-shards.json` (193 shards, 32 partitions) must converge on zero unmapped or double-mapped test files.
- Additional test-safety rules, unmapped-file ratchets, and silent-skip checks roll out through `Honua.Architecture.Tests` and CI post-steps using shrink-only baselines for pre-existing debt and hard failure on new violations.

## Consequences

- **Positive:** Single enforceable vocabulary and contract across languages; eliminates silent green passes from empty filters, skipped containers, or vacuous architecture scans; aligns test effort directly with the API and operational surface instead of line-coverage gaming.
- **Negative / Trade-offs:** Requires updating architecture tests when namespaces or directories move, maintaining explicit baselines while legacy gaps are retired, and running real containers/processes for `integration` tests instead of permissive mocks.
- **Out of scope:** Changing `EndpointRegistry` or `OperationRegistry` semantics, deleting grandfathered test fixtures without replacement coverage, or enforcing line/branch code-coverage percentages.

## Related Decisions

- `ADR-0011` — Testing strategy and API-surface coverage (line/branch targets superseded by this ADR; restoration tracked separately).
- `ADR-0037` — Unified CI test tier strategy (restoration tracked separately).
- `ADR-0042` — Per-protocol test project split (restoration tracked separately).
- [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md) — SDK Skills and MCP surface boundaries.
