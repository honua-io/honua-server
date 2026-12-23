#!/usr/bin/env python3
"""Tests for the shard-coverage / dangling-filter guard.

Focus is the dangling-filter half (a shard filter clause that selects no test
runs zero tests and PASSES, so CI stays green while coverage disappears) plus
the static-resolution contract: anything this guard cannot resolve must be
reported as UNRESOLVABLE, never silently passed.
"""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
from pathlib import Path

from shard_capacity_partition import expected_rank


SCRIPT = Path(__file__).with_name("check-server-test-shard-coverage.py")
SPEC = importlib.util.spec_from_file_location("shard_coverage", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)
REPOSITORY_ROOT = SCRIPT.parents[2]

KNOWN = MODULE.DEFAULT_CSPROJ
OTHER = "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj"
UNKNOWN = "tests/dotnet/Honua.Nowhere.Tests/Honua.Nowhere.Tests.csproj"


def inventory(*entries: tuple[str, str, tuple[str, ...]]) -> dict[str, dict]:
    """Synthetic class inventory. `has_tests` follows the methods by default;
    pass a `has_tests=` override through declared() for the mismatch cases."""
    return {
        fqn: {
            "csproj": csproj,
            "src": ["synthetic.cs"],
            "methods": set(methods),
            "has_tests": bool(methods),
        }
        for fqn, csproj, methods in entries
    }


def declared(fqn: str, csproj: str, *, methods: tuple[str, ...] = (),
             has_tests: bool = False) -> dict[str, dict]:
    """One inventory entry with `has_tests` decoupled from `methods`."""
    return {fqn: {"csproj": csproj, "src": ["synthetic.cs"],
                  "methods": set(methods), "has_tests": has_tests}}


def resolve(shard_defs: list[dict], classes: dict[str, dict]) -> dict[str, list]:
    parsed = {s["name"]: MODULE._FilterParser(s["filter"]).parse() for s in shard_defs}
    csprojs = {s["name"]: tuple(MODULE.shard_projects(s)) for s in shard_defs}
    return MODULE.find_dangling_filters(shard_defs, parsed, csprojs, classes)


def names(rows: list) -> list[str]:
    return [row[0] for row in rows]


def test_claims_follow_filter_changes_and_method_names() -> None:
    first = "FullyQualifiedName=Ns.AlphaTests.First"
    second = "FullyQualifiedName=Ns.AlphaTests.Second"
    for _ in range(2):
        assert MODULE.shard_claims(first, "Ns.AlphaTests.First")
        assert not MODULE.shard_claims(first, "Ns.AlphaTests.Second")
        assert not MODULE.shard_claims(second, "Ns.AlphaTests.First")
        assert MODULE.shard_claims(second, "Ns.AlphaTests.Second")


def test_malformed_filter_fails_after_valid_filter_lookup() -> None:
    valid = "(FullyQualifiedName~Ns.AlphaTests|FullyQualifiedName~Ns.BetaTests)"
    assert MODULE.shard_claims(valid, "Ns.AlphaTests.First")
    for _ in range(2):
        try:
            MODULE.shard_claims(valid[:-1], "Ns.AlphaTests.First")
        except ValueError:
            pass
        else:
            raise AssertionError("an unmatched parenthesis must reject the filter")


test_claims_follow_filter_changes_and_method_names()
test_malformed_filter_fails_after_valid_filter_lookup()


def test_clause_flattening_and_selection_pool() -> None:
    node = MODULE._FilterParser(
        "(FullyQualifiedName~A|FullyQualifiedName~B)&FullyQualifiedName!~C"
    ).parse()
    assert MODULE.iter_clauses(node) == [
        ("FullyQualifiedName", "~", "A"),
        ("FullyQualifiedName", "~", "B"),
        ("FullyQualifiedName", "!~", "C"),
    ]

    classes = inventory(
        ("Ns.AlphaTests", KNOWN, ("ShouldWork",)),
        ("Ns.BetaTests", OTHER, ("Ignored",)),
    )
    pool = MODULE.selection_pool(classes, KNOWN)
    # Only runnable method FQNs, and nothing from the other assembly.
    assert pool == ["Ns.AlphaTests.ShouldWork"]


def test_dead_clause_inside_a_live_or_is_flagged() -> None:
    """The #3255 / WorkflowGeneration shape.

    A filter is usually an OR of many clauses. When one clause's namespace is
    deleted the SHARD still runs (the other clauses match), so shard-level
    checking sees nothing wrong — while the tests that clause was written to run
    have silently left CI. The guard must therefore work clause by clause.
    """
    classes = inventory(("Ns.Features.Mcp.McpTests", KNOWN, ("Runs",)))
    result = resolve(
        [{
            "name": "MCP",
            "filter": "FullyQualifiedName~Ns.Features.Mcp"
                      "|FullyQualifiedName~Ns.Features.WorkflowGeneration",
        }],
        classes,
    )
    assert result["empty_shards"] == [], "shard-level check alone misses this"
    assert names(result["dead_positive"]) == ["MCP"]
    assert result["dead_positive"][0][2] == "~Ns.Features.WorkflowGeneration"
    assert result["unresolvable"] == []


def test_whole_shard_filter_selecting_nothing_is_flagged() -> None:
    classes = inventory(("Ns.Kept.KeptTests", KNOWN, ()))
    result = resolve(
        [{"name": "Gone", "filter": "FullyQualifiedName~Ns.Deleted"}], classes
    )
    assert names(result["empty_shards"]) == ["Gone"]
    assert names(result["dead_positive"]) == ["Gone"]


def test_and_composed_filter_is_resolved_per_clause() -> None:
    classes = inventory(("Ns.Admin.AdminTests", KNOWN, ("Runs",)))
    result = resolve(
        [{
            "name": "Admin",
            "filter": "FullyQualifiedName~Ns.Admin&FullyQualifiedName!~Ns.Admin.Legacy",
        }],
        classes,
    )
    # Live positive clause, and the exclusion no longer excludes anything.
    assert result["dead_positive"] == []
    assert result["empty_shards"] == []
    assert names(result["stale_negative"]) == ["Admin"]


def test_stale_exclusion_is_reported_but_not_a_positive_failure() -> None:
    """A dead `!~` cannot zero out a shard, so it is reported, not failed."""
    classes = inventory(("Ns.A.ATests", KNOWN, ("Runs",)))
    result = resolve(
        [{
            "name": "Shard",
            "filter": "FullyQualifiedName~Ns.A&FullyQualifiedName!~Ns.Vanished",
        }],
        classes,
    )
    assert result["stale_negative"] and result["dead_positive"] == []
    assert result["empty_shards"] == [] and result["unresolvable"] == []


def test_unknown_target_assembly_is_unresolvable_not_a_silent_pass() -> None:
    classes = inventory(("Ns.A.ATests", KNOWN, ()))
    result = resolve(
        [{"name": "Elsewhere", "filter": "FullyQualifiedName~Ns.A", "csproj": UNKNOWN}],
        classes,
    )
    assert names(result["unresolvable"]) == ["Elsewhere"]
    # It must NOT be quietly counted as fine just because it could not be read.
    assert result["dead_positive"] == [] and result["empty_shards"] == []


def test_non_fully_qualified_name_property_is_unresolvable() -> None:
    """Trait/Category clauses are not statically decidable, so report them."""
    classes = inventory(("Ns.A.ATests", KNOWN, ()))
    result = resolve(
        [{"name": "Traity", "filter": "FullyQualifiedName~Ns.A&Category=Fast"}],
        classes,
    )
    assert names(result["unresolvable"]) == ["Traity"]
    reason = result["unresolvable"][0][2]
    assert "Category" in reason


def test_method_level_clause_is_not_falsely_flagged() -> None:
    """A clause may name a test METHOD; class-only matching would false-fail."""
    classes = inventory(("Ns.A.ATests", KNOWN, ("Query_Filters_Rows",)))
    result = resolve(
        [{"name": "Method", "filter": "FullyQualifiedName~Query_Filters_Rows"}],
        classes,
    )
    assert result["dead_positive"] == [] and result["empty_shards"] == []


def test_exact_match_operator_resolves_against_method_fqns() -> None:
    classes = inventory(("Ns.A.ATests", KNOWN, ("Runs",)))
    live = resolve(
        [{"name": "Exact", "filter": "FullyQualifiedName=Ns.A.ATests.Runs"}], classes
    )
    assert live["dead_positive"] == []
    dead = resolve(
        [{"name": "Exact", "filter": "FullyQualifiedName=Ns.A.ATests.Gone"}], classes
    )
    assert names(dead["dead_positive"]) == ["Exact"]


def test_exact_class_name_is_not_treated_as_a_runnable_test() -> None:
    classes = inventory(("Ns.A.ATests", KNOWN, ("Runs",)))
    result = resolve(
        [{"name": "ExactClass", "filter": "FullyQualifiedName=Ns.A.ATests"}],
        classes,
    )
    assert names(result["empty_shards"]) == ["ExactClass"]
    assert names(result["dead_positive"]) == ["ExactClass"]


def test_test_attribute_inventory_covers_testkit_fact_subtypes() -> None:
    """A hardcoded attribute list under-enumerates classes, which both hides
    orphans and makes live filters look dangling. Discovery must be dynamic."""
    discovered = set(MODULE.discover_test_method_attributes())
    for expected in ("Fact", "Theory", "IntegrationTest", "UnitTest",
                     "CloudTest", "EmulatorTest", "ScaleTest", "RoutingTest"):
        assert expected in discovered, expected


def test_repository_shard_filters_all_select_at_least_one_test() -> None:
    """Regression lock against the live .github/ci-shards.json."""
    config = json.loads(
        (REPOSITORY_ROOT / ".github" / "ci-shards.json").read_text(encoding="utf-8")
    )
    shard_defs = config["shards"]
    classes = MODULE.enumerate_test_classes()
    assert len(classes) > 1000, "test inventory collapsed — enumerator is broken"
    result = resolve(shard_defs, classes)
    assert result["unresolvable"] == [], result["unresolvable"]
    assert result["empty_shards"] == [], result["empty_shards"]
    assert result["dead_positive"] == [], result["dead_positive"]


# --- --assert-owner / --assert-route contract (#3317) -------------------------

ASSERT_SHARDS = [
    {"name": "Raster", "filter": "FullyQualifiedName~Ns.Raster"},
    {"name": "Misc", "filter": "FullyQualifiedName~Ns.", "csproj": OTHER},
]


def assert_owner(fqn: str, csproj: str, shard: str, classes: dict[str, dict],
                 *, runnable: bool = True) -> MODULE.AssertionResult:
    parsed = {s["name"]: MODULE._FilterParser(s["filter"]).parse() for s in ASSERT_SHARDS}
    csprojs = {s["name"]: tuple(MODULE.shard_projects(s)) for s in ASSERT_SHARDS}
    return MODULE.evaluate_assertion(
        fqn, csproj, shard,
        require_runnable=runnable,
        parsed=parsed,
        shard_csproj=csprojs,
        all_classes=classes,
    )


def test_assert_owner_passes_for_a_claimed_runnable_class() -> None:
    classes = inventory(("Ns.Raster.ZarrTests", KNOWN, ("Runs",)))
    result = assert_owner("Ns.Raster.ZarrTests", KNOWN, "Raster", classes)
    assert result.code == 0, result.message
    assert result.message.startswith("Owner assertion passed")


def test_assert_owner_uses_every_runnable_method() -> None:
    classes = inventory(("Ns.Raster.ZarrTests", KNOWN, ("First", "Second")))
    original = ASSERT_SHARDS[0]["filter"]
    try:
        # A method boundary selects the class's tests without selecting names
        # such as ZarrTestsExtra. A class-only equality selects no runnable test.
        for expression, expected in (
            ("FullyQualifiedName~Ns.Raster.ZarrTests.", 0),
            ("FullyQualifiedName=Ns.Raster.ZarrTests", 1),
            ("FullyQualifiedName=Ns.Raster.ZarrTests.First", 1),
        ):
            ASSERT_SHARDS[0]["filter"] = expression
            result = assert_owner("Ns.Raster.ZarrTests", KNOWN, "Raster", classes)
            assert result.code == expected, (expression, result)
    finally:
        ASSERT_SHARDS[0]["filter"] = original


def test_assert_owner_rejects_a_class_that_does_not_exist() -> None:
    classes = inventory(("Ns.Raster.ZarrTests", KNOWN, ("Runs",)))
    result = assert_owner("Ns.Raster.TypoTests", KNOWN, "Raster", classes)
    assert result.code == 1
    assert "not declared in any test project" in result.message


def test_assert_owner_rejects_a_class_declaring_no_recognised_test_method() -> None:
    """#3317: `claimed` and `runnable` are different properties.

    A helper/fixture class matches the filter string just as well as a test
    class does, so an assertion over one used to pass while proving nothing
    about what CI executes.
    """
    classes = inventory(("Ns.Raster.ZarrTestFixture", KNOWN, ()))
    result = assert_owner("Ns.Raster.ZarrTestFixture", KNOWN, "Raster", classes)
    assert result.code == 1
    assert "declares no test method" in result.message


def test_assert_owner_rejects_a_class_in_another_assembly() -> None:
    classes = inventory(("Ns.Raster.ZarrTests", OTHER, ("Runs",)))
    result = assert_owner("Ns.Raster.ZarrTests", KNOWN, "Raster", classes)
    assert result.code == 1
    assert "lives in" in result.message


def test_assert_owner_rejects_a_shard_that_targets_another_project() -> None:
    classes = inventory(("Ns.Raster.ZarrTests", KNOWN, ("Runs",)))
    result = assert_owner("Ns.Raster.ZarrTests", KNOWN, "Misc", classes)
    assert result.code == 1
    assert "not asserted project" in result.message


def test_assert_owner_rejects_a_filter_that_does_not_select_the_class() -> None:
    classes = inventory(("Ns.Other.OtherTests", KNOWN, ("Runs",)))
    result = assert_owner("Ns.Other.OtherTests", KNOWN, "Raster", classes)
    assert result.code == 1
    assert "does not select" in result.message


def test_assert_owner_rejects_an_unknown_shard_name_as_a_config_error() -> None:
    classes = inventory(("Ns.Raster.ZarrTests", KNOWN, ("Runs",)))
    result = assert_owner("Ns.Raster.ZarrTests", KNOWN, "Nope", classes)
    assert result.code == 2


def test_assert_route_keeps_its_weaker_synthetic_contract() -> None:
    """--assert-route must still work for a name that does not exist."""
    classes = inventory(("Ns.Raster.ZarrTests", KNOWN, ("Runs",)))
    result = assert_owner(
        "Ns.Raster.SomeFutureNamespaceTests", KNOWN, "Raster", classes,
        runnable=False,
    )
    assert result.code == 0, result.message
    assert result.message.startswith("Route assertion passed")


def test_declared_and_runnable_inventories_come_from_one_walk() -> None:
    """The delta must be measured, not assumed (#3317 acceptance criterion)."""
    every = MODULE.enumerate_classes()
    runnable = MODULE.runnable_classes(every)
    assert set(runnable) <= set(every)
    assert runnable == {
        fqn: entry for fqn, entry in every.items() if entry["has_tests"]
    }
    # Non-test classes exist (fixtures, helpers, DTOs), so the two inventories
    # are genuinely different sizes — the assertion above is not vacuous.
    assert len(every) > len(runnable) > 1000
    # The cached walk must be reused, not recomputed, or the guard's own test
    # suite pays for five full source walks (#3338 review).
    assert MODULE.enumerate_classes() is every


def test_enumerate_classes_is_cached() -> None:
    assert MODULE.enumerate_classes() is MODULE.enumerate_classes()


def test_every_runnable_class_resolved_at_least_one_method_name() -> None:
    """A class the enumerator half-understands must fail loudly, not vanish.

    `runnable_classes` keys on the ATTRIBUTE sighting, so such a class stays in
    the orphan/dangling checks; `unresolved_method_classes` is what turns it into
    an error instead of a silent hole in `selection_pool`.
    """
    assert MODULE.unresolved_method_classes(MODULE.enumerate_classes()) == []


# --- source-walk parser regressions (#3338 review) ----------------------------


def walk(source: str, filename: str = "Sample.cs") -> dict[str, dict]:
    """Run the real walker over one synthetic file in a temp test project."""
    import tempfile
    from unittest import mock

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "proj").mkdir()
        (root / "proj" / filename).write_text(source, encoding="utf-8")
        with mock.patch.object(MODULE, "REPO_ROOT", root), \
             mock.patch.object(MODULE, "TEST_PROJECT_DIRS", {"proj": KNOWN}):
            MODULE.enumerate_classes.cache_clear()
            try:
                return {entry["fqn"]: entry for entry in MODULE.enumerate_classes().values()}
            finally:
                MODULE.enumerate_classes.cache_clear()


def test_comment_markers_inside_a_string_literal_do_not_eat_the_file() -> None:
    """Verified against two real classes.

    Stripping comments BEFORE string literals treated `//` in a URL and `/*` in a
    SQL LIKE pattern as comment starts, deleting the rest of the line (or up to
    the next `*/`) along with the braces on it. Depth tracking then desynced and
    every following class in the file disappeared from the inventory.
    """
    source = """\
namespace Ns;

public sealed class FirstTests
{
    [Fact]
    public void Filter() { var f = "name LIKE '%/*%'"; }

    [Fact]
    public void Hook() { var url = "https://example.invalid/webhook"; }
}

public sealed class SecondTests
{
    [Fact]
    public void Runs() { }
}
"""
    found = walk(source)
    assert "Ns.FirstTests" in found
    assert "Ns.SecondTests" in found, "a class was swallowed by a string-literal comment marker"
    assert found["Ns.FirstTests"]["methods"] == {"Filter", "Hook"}


def test_block_comment_marker_inside_a_verbatim_string_is_not_a_comment() -> None:
    source = """\
namespace Ns;

public sealed class FirstTests
{
    [Fact]
    public void Runs() { var sql = @"SELECT '/*' FROM t"; }
}

public sealed class SecondTests
{
    [Fact]
    public void Runs() { }
}
"""
    found = walk(source)
    assert {"Ns.FirstTests", "Ns.SecondTests"} <= set(found)


def test_bodyless_positional_record_does_not_swallow_the_next_class() -> None:
    """Verified against MockCacheHealthChecker / GeoTiffFuzzCorpus /
    EntitlementProbeRegistry, each declared after a namespace-level record."""
    source = """\
namespace Ns;

internal sealed record LogCall(string Name, int Count);

public sealed class AfterRecordTests
{
    [Fact]
    public void Runs() { }
}
"""
    found = walk(source)
    assert "Ns.LogCall" in found
    assert "Ns.AfterRecordTests" in found, "the bodyless record never closed"
    assert found["Ns.AfterRecordTests"]["has_tests"]


def test_record_struct_records_its_real_name_not_the_struct_keyword() -> None:
    source = """\
namespace Ns;

internal readonly record struct LogCall(string Name);

public sealed class AfterTests
{
    [Fact]
    public void Runs() { }
}
"""
    found = walk(source)
    assert "Ns.LogCall" in found
    assert "Ns.struct" not in found, "phantom class named after the struct keyword"
    assert "Ns.AfterTests" in found


def test_nested_brackets_in_an_attribute_do_not_hide_the_method() -> None:
    """`[InlineData(new[] { 1, 2 })]` closed the attribute block at the inner `]`,
    so the method name never resolved and the class was dropped entirely once
    `methods` became load-bearing."""
    source = """\
namespace Ns;

public sealed class InlineTests
{
    [Theory]
    [InlineData(new[] { 1, 2 })]
    [InlineData(new[] { 3, 4 })]
    public void Accepts(int[] values) { }
}
"""
    found = walk(source)
    assert found["Ns.InlineTests"]["methods"] == {"Accepts"}
    assert found["Ns.InlineTests"]["has_tests"]
    assert MODULE.unresolved_method_classes(found) == []


def test_nested_helper_classes_stay_nested() -> None:
    """xUnit reports `<namespace>.<top-level class>`, so a nested helper must NOT
    become its own inventory entry. Two real ones (FakeCrsRegistry,
    FakeCrsDetectionService inside SpatialReferenceResolverTests) were promoted
    to top level by the pre-fix depth desync."""
    source = """\
namespace Ns;

public sealed class OuterTests
{
    [Fact]
    public void Parses() { var wkt = "GEOGCS[\\"WGS 84\\"]"; }

    private sealed class FakeRegistry
    {
        public int Value => 1;
    }
}
"""
    found = walk(source)
    assert "Ns.OuterTests" in found
    assert "Ns.FakeRegistry" not in found, "a nested helper leaked to top level"
    assert found["Ns.OuterTests"]["methods"] == {"Parses"}


def test_attribute_seen_but_unparsed_method_keeps_the_class_runnable() -> None:
    """Belt and braces: even if a future shape defeats the method parser, the
    class must stay visible to the orphan check and be reported, never dropped."""
    entry = declared("Ns.OddTests", KNOWN, methods=(), has_tests=True)
    assert MODULE.runnable_classes(entry) == entry
    assert MODULE.unresolved_method_classes(entry) == ["Ns.OddTests"]


def test_raster_serving_shard_owns_the_raster_serving_namespaces() -> None:
    """Regression lock for #3271: Cog/Zarr/Coverages have exactly one owner."""
    config = json.loads(
        (REPOSITORY_ROOT / ".github" / "ci-shards.json").read_text(encoding="utf-8")
    )
    shard_defs = config["shards"]
    parsed = {s["name"]: MODULE._FilterParser(s["filter"]).parse() for s in shard_defs}
    csprojs = {s["name"]: tuple(MODULE.shard_projects(s)) for s in shard_defs}
    classes = MODULE.enumerate_test_classes()
    raster = [
        key for key, entry in classes.items()
        if entry["fqn"].startswith((
            "Honua.Server.Tests.Features.Protocols.Cog.",
            "Honua.Server.Tests.Features.Protocols.Zarr.",
            "Honua.Server.Tests.Features.Protocols.Coverages.",
        ))
    ]
    assert len(raster) >= 7, raster
    for key in raster:
        entry = classes[key]
        for method in entry["methods"]:
            fqn = f"{entry['fqn']}.{method}"
            owners = [
                name for name, node in parsed.items()
                if entry["csproj"] in csprojs[name] and MODULE._eval(node, fqn)
            ]
            assert len(owners) == 1, (fqn, owners)
            assert owners[0].startswith("Raster Serving Scene Geometry and Terrain "), (fqn, owners)


def test_core_capacity_moves_have_exactly_one_server_assembly_owner() -> None:
    """Capacity moves leave the Core catch-all without orphaning or duplication."""
    config = json.loads(
        (REPOSITORY_ROOT / ".github" / "ci-shards.json").read_text(encoding="utf-8")
    )
    classes = MODULE.enumerate_test_classes()
    for name, owner in (
        ("CrsTransformationCorrectnessTests", "Core OGC Features and CRS"),
        ("OgcFeaturesEndpointTests", "Core OGC Features and CRS"),
        ("AttachmentEndpointTests", "Core Attachments"),
        ("PostgresAttachmentStoreTests", "Core Attachments"),
        ("QueryRelatedRecordsEndpointTests", "Core Related Records and Limits"),
        ("LimitsEnforcementTests", "Core Related Records and Limits"),
        # #3204: AdvancedSpatialQueryTests moved off `Core Endpoints` again. #4450
        # put it there, which took Core Endpoints to 82% of its budget; it now
        # shares a shard with StreamingFeatureServerEndpointTests, leaving the
        # 24.6m FeatureServerEndpointTests alone on the parent.
        ("AdvancedSpatialQueryTests", "Core Spatial Query and Streaming"),
        ("StreamingFeatureServerEndpointTests", "Core Spatial Query and Streaming"),
        ("Comprehensive.ApiSurfaceComplianceTests", "STAC and API Governance 2"),
        ("Comprehensive.TestQualityValidationTests", "STAC and API Governance 1"),
        ("PatchConcurrencyTests", "Core Mutation Concurrency"),
    ):
        fqn = f"Honua.Server.Tests.{name}"
        assert classes[f"{KNOWN}::{fqn}"]["csproj"] == KNOWN
        assert classes[f"{KNOWN}::{fqn}"]["has_tests"]
        owners = set()
        for method in classes[f"{KNOWN}::{fqn}"]["methods"]:
            selected = [
                shard["name"] for shard in config["shards"]
                if KNOWN in MODULE.shard_projects(shard)
                and MODULE._eval(MODULE._FilterParser(shard["filter"]).parse(), f"{fqn}.{method}")
            ]
            assert len(selected) == 1, (fqn, method, selected)
            owners.update(selected)
        expected = {owner} if isinstance(owner, str) else set(owner)
        assert owners == expected, (fqn, owners)


test_core_capacity_moves_have_exactly_one_server_assembly_owner()
test_clause_flattening_and_selection_pool()
test_dead_clause_inside_a_live_or_is_flagged()
test_whole_shard_filter_selecting_nothing_is_flagged()
test_and_composed_filter_is_resolved_per_clause()
test_stale_exclusion_is_reported_but_not_a_positive_failure()
test_unknown_target_assembly_is_unresolvable_not_a_silent_pass()
test_non_fully_qualified_name_property_is_unresolvable()
test_method_level_clause_is_not_falsely_flagged()
test_exact_match_operator_resolves_against_method_fqns()
test_exact_class_name_is_not_treated_as_a_runnable_test()
test_test_attribute_inventory_covers_testkit_fact_subtypes()
test_repository_shard_filters_all_select_at_least_one_test()
test_assert_owner_passes_for_a_claimed_runnable_class()
test_assert_owner_uses_every_runnable_method()
test_assert_owner_rejects_a_class_that_does_not_exist()
test_assert_owner_rejects_a_class_declaring_no_recognised_test_method()
test_assert_owner_rejects_a_class_in_another_assembly()
test_assert_owner_rejects_a_shard_that_targets_another_project()
test_assert_owner_rejects_a_filter_that_does_not_select_the_class()
test_assert_owner_rejects_an_unknown_shard_name_as_a_config_error()
test_assert_route_keeps_its_weaker_synthetic_contract()
test_declared_and_runnable_inventories_come_from_one_walk()
test_enumerate_classes_is_cached()
test_every_runnable_class_resolved_at_least_one_method_name()
test_comment_markers_inside_a_string_literal_do_not_eat_the_file()
test_block_comment_marker_inside_a_verbatim_string_is_not_a_comment()
test_bodyless_positional_record_does_not_swallow_the_next_class()
test_record_struct_records_its_real_name_not_the_struct_keyword()
test_nested_brackets_in_an_attribute_do_not_hide_the_method()
test_nested_helper_classes_stay_nested()
test_attribute_seen_but_unparsed_method_keeps_the_class_runnable()
test_raster_serving_shard_owns_the_raster_serving_namespaces()


def test_method_partition_rejects_holes_duplicates_and_leaks() -> None:
    parent = MODULE._FilterParser("FullyQualifiedName~Ns.Tests").parse()
    parsed = {"rest": MODULE._FilterParser(
        "FullyQualifiedName~Ns.Tests&FullyQualifiedName!~Ns.Tests.Progress").parse(),
        "progress": MODULE._FilterParser("FullyQualifiedName~Ns.Tests.Progress").parse()}
    def errors(filters, fqn="Ns.Tests", methods=("Read", "Progress")):
        return MODULE.partition_claim_errors("split", parent, list(filters), filters,
                                             fqn, methods, "method")
    assert errors(parsed) == []
    assert "exactly one child" in errors({"rest": parsed["rest"]})[0]
    assert "rest, duplicate" in errors({**parsed, "duplicate": parsed["rest"]})[0]
    assert "leaks outside parent" in errors(
        {"leak": MODULE._FilterParser("FullyQualifiedName~Ns.Other").parse()},
        "Ns.Other", ("Read",))[0]
    # Default class partitions retain the prior class-FQN contract.
    assert MODULE.partition_claim_errors("split", parent, ["rest"], parsed,
                                         "Ns.Tests", ("Progress",)) == []


def test_method_partition_rejects_unresolved_runnable_methods() -> None:
    parent = MODULE._FilterParser("FullyQualifiedName~Ns.Tests").parse()
    children = {"all": parent}
    for methods, unresolved in (((), False), (("Parsed",), True)):
        assert "incomplete runnable-method inventory" in MODULE.partition_claim_errors(
            "split", parent, ["all"], children, "Ns.Tests", methods,
            "method", unresolved)[0]
    # Class-granularity validation retains the prior attribute-based contract.
    assert MODULE.partition_claim_errors("split", parent, ["all"], children,
                                         "Ns.Tests", (), "class", True) == []
    found = walk("""
namespace Ns;
public class Tests
{
    [Fact] public void Parsed() { }
    [Fact] public unknown_shape;
}
""")
    assert found["Ns.Tests"]["methods"] == {"Parsed"}
    assert MODULE.runnable_classes(found) == found
    assert MODULE.unresolved_method_classes(found) == ["Ns.Tests"]


def test_gp_nas_partition_preserves_every_runnable_method() -> None:
    config = json.loads((REPOSITORY_ROOT / ".github/ci-shards.json").read_text())
    partition = next(p for p in config["shard_partitions"]
                     if p["name"] == "GPServer and NAServer capacity partition")
    assert partition["granularity"] == "method"
    shards = {s["name"]: s for s in config["shards"]}
    parsed = {name: MODULE._FilterParser(s["filter"]).parse() for name, s in shards.items()}
    parent = MODULE._FilterParser(partition["filter"]).parse()
    classes = MODULE.runnable_classes(MODULE.enumerate_classes())
    selected = 0
    for key, info in classes.items():
        fqn = info["fqn"]
        if info["csproj"] != shards[partition["children"][0]]["csproj"]:
            continue
        assert MODULE.partition_claim_errors(partition["name"], parent,
            partition["children"], parsed, fqn, info["methods"], "method") == [], fqn
        if MODULE._eval(parent, fqn):
            selected += len(info["methods"])
    assert selected > 100
    soap = "Honua.Server.Tests.Features.Protocols.GeoServices.GPServer.GPServerSoapEndpointsTests"
    for method, expected in (("GetJobStatus_InvalidProgressHint_ReturnsSoapFaultBeforeJobLookup",
                             "GeoServices GPServer SOAP"),
                            ("SoapSubmitJob_PublishedName_UsesCanonicalPlanAndBinding",
                             "GeoServices GPServer SOAP")):
        assert method in classes[f"{shards[partition['children'][0]]['csproj']}::{soap}"]["methods"]
        assert [name for name in partition["children"]
                if MODULE._eval(parsed[name], soap + "." + method)] == [expected]

test_method_partition_rejects_holes_duplicates_and_leaks()
test_method_partition_rejects_unresolved_runnable_methods()
test_gp_nas_partition_preserves_every_runnable_method()


def _assert_packed_shard_contract(config: dict, originals: list[dict], estimates: dict) -> None:
    by_name = {s["name"]: s for s in config["shards"]}
    packed = by_name[originals[0]["name"]]
    for absorbed in originals[1:]:
        assert absorbed["name"] not in by_name
    assert packed["filter"] == "|".join(f"({s['filter']})" for s in originals)
    assert set(packed["paths"]) == {path for s in originals for path in s["paths"]}
    assert estimates[packed["name"]] == round(sum(s["dispatch_rank"] for s in originals), 1)
    assert packed["dispatch_rank"] == expected_rank(packed["name"], 0, estimates)
    for original in originals:
        for key in ("csproj", "max_cpu_count", "upload_operator_eval_report", "upload_odata_evidence"):
            assert packed.get(key) == original.get(key), (packed["name"], key)


def test_soap_packing_preserves_filters_paths_and_execution_contract() -> None:
    contract = json.loads((SCRIPT.parent / "fixtures/soap-packing-contract.json").read_text())
    config = json.loads((REPOSITORY_ROOT / ".github/ci-shards.json").read_text())
    _assert_packed_shard_contract(config, contract["originalShards"], contract["estimatedRanks"]["ranks"])


test_soap_packing_preserves_filters_paths_and_execution_contract()


def test_same_project_packing_preserves_filters_paths_and_execution_contract() -> None:
    contract = json.loads((SCRIPT.parent / "fixtures/same-project-packing-contract.json").read_text())
    config = json.loads((REPOSITORY_ROOT / ".github/ci-shards.json").read_text())
    estimates = contract["estimatedRanks"]["ranks"]
    for group in contract["groups"]:
        assert group["packedName"] == group["originalShards"][0]["name"]
        _assert_packed_shard_contract(config, group["originalShards"], estimates)


test_same_project_packing_preserves_filters_paths_and_execution_contract()



def test_core_attachments_split_preserves_union_and_disjoint_substring_ownership() -> None:
    """All 64 combinations, including a name matching multiple former terms."""
    config = json.loads((REPOSITORY_ROOT / ".github" / "ci-shards.json").read_text(encoding="utf-8"))
    names = {"Core Attachments", "Core Related Records and Limits", "Core OGC Features and CRS"}
    children = [s for s in config["shards"] if s["name"] in names]
    assert len(children) == 3
    terms = ["AttachmentEndpointTests", "PostgresAttachmentStoreTests", "QueryRelatedRecordsEndpointTests",
             "OgcFeaturesEndpointTests", "LimitsEnforcementTests", "Honua.Server.Tests.CrsTransformationCorrectnessTests"]
    parent = MODULE._FilterParser("|".join("FullyQualifiedName~" + term for term in terms)).parse()
    parsed = [(s["name"], MODULE._FilterParser(s["filter"]).parse()) for s in children]
    for mask in range(1 << len(terms)):
        fqn = ".".join(term for i, term in enumerate(terms) if mask & (1 << i)) or "NoMatchingClass"
        owners = [name for name, expression in parsed if MODULE._eval(expression, fqn)]
        assert len(owners) == int(MODULE._eval(parent, fqn)), (mask, fqn, owners)


def test_core_endpoint_split_preserves_methods_and_triggers() -> None:
    """Every original runnable method has one owner, including future methods."""
    config = json.loads((REPOSITORY_ROOT / ".github/ci-shards.json").read_text())
    partition = next(p for p in config["shard_partitions"]
                     if p["name"] == "Core and API Governance capacity rebalance")
    assert partition["granularity"] == "method"
    shards = {s["name"]: s for s in config["shards"]}
    children = ["Core Endpoints", "Core Endpoint Queries", "Core Endpoint Mutations"]
    assert all(name in partition["children"] for name in children)
    parent = MODULE._FilterParser("FullyQualifiedName~FeatureServerEndpointTests&FullyQualifiedName!~StreamingFeatureServerEndpointTests").parse()
    parsed = {name: MODULE._FilterParser(shards[name]["filter"]).parse() for name in children}
    classes = MODULE.runnable_classes(MODULE.enumerate_classes())
    selected = 0
    for info in classes.values():
        if info["csproj"] != KNOWN:
            continue
        assert MODULE.partition_claim_errors(partition["name"], parent, children,
            parsed, info["fqn"], info["methods"], "method") == [], info["fqn"]
        if MODULE._eval(parent, info["fqn"]):
            selected += len(info["methods"])
    assert selected > 100
    fqn = "Honua.Server.Tests.FeatureServerEndpointTests"
    for method, owner in (("QueryFeatures_WithFormatJson_ReturnsGeoServicesJsonFormat", "Core Endpoint Queries"),
                          ("ApplyEdits_WithAddOperation_ReturnsNewObjectId", "Core Endpoint Mutations"),
                          ("GetServiceMetadata_WithValidServiceId_ReturnsServiceInfo", "Core Endpoints"),
                          ("FutureMethod_RemainsCovered", "Core Endpoints")):
        assert [name for name in children if MODULE._eval(parsed[name], fqn + "." + method)] == [owner]
    for name in children:
        assert shards[name]["paths"] == shards["Core Endpoints"]["paths"]
        assert shards[name]["max_cpu_count"] == shards["Core Endpoints"]["max_cpu_count"]


test_core_attachments_split_preserves_union_and_disjoint_substring_ownership()
test_core_endpoint_split_preserves_methods_and_triggers()


def test_miscellaneous_partition_detects_missing_moved_methods() -> None:
    config = json.loads((REPOSITORY_ROOT / ".github/ci-shards.json").read_text())
    partition = next(p for p in config["shard_partitions"] if p["name"] == "Server Features Misc")
    assert partition["granularity"] == "method"
    shards = {s["name"]: s for s in config["shards"]}
    children = partition["children"]
    parent = MODULE._FilterParser(partition["filter"]).parse()
    parsed = {name: MODULE._FilterParser(shards[name]["filter"]).parse() for name in children}
    fqn = "Honua.Server.Tests.Features.Temporal.TemporalHistorySliceEndpointsTests"
    info = MODULE.enumerate_classes()[f"{KNOWN}::{fqn}"]
    methods = info["methods"]
    assert methods
    assert MODULE.partition_claim_errors(partition["name"], parent, children, parsed,
        fqn, methods, partition["granularity"]) == []
    moved = "Server Features Packages and Temporal 1"
    broken = dict(parsed)
    broken[moved] = MODULE._FilterParser(
        f"({shards[moved]['filter']})&FullyQualifiedName!~{fqn}."
    ).parse()
    errors = MODULE.partition_claim_errors(partition["name"], parent, children, broken,
        fqn, methods, partition["granularity"])
    assert len(errors) == len(methods), errors


test_miscellaneous_partition_detects_missing_moved_methods()

print("shard-filter-dangling-guard=ok")


def test_admin_auth_capacity_split_preserves_methods_and_paths() -> None:
    """The former seven-class selection has exactly one owner after the split."""
    config = json.loads((REPOSITORY_ROOT / ".github/ci-shards.json").read_text())
    shards = {s["name"]: s for s in config["shards"]}
    children = ["Server Features Admin Authentication and Credentials",
                "Server Features Admin OAuth and OIDC", "Server Features Admin API Keys",
                "Server Features Admin Client Certificates"]
    classes = ["AdminAuthEndpointsTests", "OAuthClientEndpointsTests",
               "OidcJwtBearerValidationTests", "OidcProviderEndpointsTests",
               "AdminApiKeyEndpointsTests", "ClientCertificateAdminEndpointsTests",
               "OperatorBearerTokenServiceTests"]
    parent = MODULE._FilterParser("|".join(
        "FullyQualifiedName~Honua.Server.Tests.Features.Admin." + name for name in classes)).parse()
    parsed = {name: MODULE._FilterParser(shards[name]["filter"]).parse() for name in children}
    selected_classes = set()
    for info in MODULE.runnable_classes(MODULE.enumerate_classes()).values():
        if info["csproj"] != KNOWN:
            continue
        assert MODULE.partition_claim_errors("Admin authentication capacity split", parent,
            children, parsed, info["fqn"], info["methods"], "method") == [], info["fqn"]
        if MODULE._eval(parent, info["fqn"]):
            selected_classes.add(info["fqn"].rsplit(".", 1)[-1])
    assert selected_classes == set(classes)
    baseline = json.loads((REPOSITORY_ROOT /
        "scripts/ci/fixtures/admin-auth-capacity-baseline.json").read_text())["originalShard"]
    for name in children:
        child = shards[name]
        for field in ("paths", "csproj", "max_cpu_count", "upload_operator_eval_report",
                      "upload_odata_evidence"):
            assert child[field] == baseline[field], (name, field)
        assert child["dispatch_rank"] == expected_rank(name, baseline["dispatch_rank"]), (name, "dispatch_rank")
    assert len({shards[name]["artifact_suffix"] for name in children}) == len(children)
    assert len({shards[name]["log_name"] for name in children}) == len(children)


test_admin_auth_capacity_split_preserves_methods_and_paths()


def run_main_against(shards: list[dict], classes: dict[str, dict], extra_args: tuple[str, ...] = ()) -> int:
    real_config, real_enumerate, real_argv = MODULE.CONFIG_FILE, MODULE.enumerate_classes, sys.argv
    with tempfile.TemporaryDirectory() as directory:
        config = Path(directory) / "ci-shards.json"
        config.write_text(json.dumps({"shards": shards}), encoding="utf-8")
        MODULE.CONFIG_FILE = config
        MODULE.enumerate_classes = lambda: classes
        sys.argv = [str(SCRIPT), *extra_args]
        try:
            return MODULE.main()
        finally:
            MODULE.CONFIG_FILE, MODULE.enumerate_classes, sys.argv = real_config, real_enumerate, real_argv


def inventory_with_fqn(*entries: tuple[str, str, tuple[str, ...]]) -> dict[str, dict]:
    classes = inventory(*entries)
    for fqn, entry in classes.items():
        entry.update(fqn=fqn, unresolved_methods=False)
    return classes


def test_a_test_class_no_shard_claims_fails_the_guard() -> None:
    shards = [{"name": "Claimed", "csproj": KNOWN, "filter": "FullyQualifiedName~Ns.ClaimedTests"}]
    claimed = ("Ns.ClaimedTests", KNOWN, ("Runs",))
    assert run_main_against(shards, inventory_with_fqn(claimed)) == 0
    unclaimed = ("Ns.NewlyAddedTests", KNOWN, ("NeverRuns",))
    assert run_main_against(shards, inventory_with_fqn(claimed, unclaimed)) == 1


test_a_test_class_no_shard_claims_fails_the_guard()


def test_fail_on_multi_rejects_double_claimed_class() -> None:
    shards = [
        {"name": "First", "csproj": KNOWN, "filter": "FullyQualifiedName~Ns.SharedTests"},
        {"name": "Second", "csproj": KNOWN, "filter": "FullyQualifiedName~Ns.SharedTests"},
    ]
    classes = inventory_with_fqn(("Ns.SharedTests", KNOWN, ("Runs",)))
    assert run_main_against(shards, classes, ("--report-multi",)) == 0
    assert run_main_against(shards, classes, ("--fail-on-multi",)) == 1
    single = [{"name": "Only", "csproj": KNOWN, "filter": "FullyQualifiedName~Ns.SharedTests"}]
    assert run_main_against(single, classes, ("--report-multi", "--fail-on-multi")) == 0


def test_fail_on_stale_exclusion_rejects_dead_negative_clause() -> None:
    shards = [{
        "name": "One",
        "csproj": KNOWN,
        "filter": "FullyQualifiedName~Ns.LiveTests&FullyQualifiedName!~Ns.DeletedTests",
    }]
    classes = inventory_with_fqn(("Ns.LiveTests", KNOWN, ("Runs",)))
    assert run_main_against(shards, classes) == 0
    assert run_main_against(shards, classes, ("--fail-on-stale-exclusion",)) == 1
    clean = [{"name": "One", "csproj": KNOWN, "filter": "FullyQualifiedName~Ns.LiveTests"}]
    assert run_main_against(clean, classes, ("--fail-on-stale-exclusion",)) == 0


test_fail_on_multi_rejects_double_claimed_class()
test_fail_on_stale_exclusion_rejects_dead_negative_clause()
