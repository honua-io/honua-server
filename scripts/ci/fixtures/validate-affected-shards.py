#!/usr/bin/env python3
"""Offline fixtures for the PR Gate affected-shard selector.

Runs against the REAL `.github/ci-shards.json`, so a routing change that
stopped a feature namespace from selecting its owning shard fails here rather
than silently shrinking the detector. No git, no network, no dotnet.

Every assertion is paired with a failure injection: the fixture proves the
check REJECTS a mutated input before it accepts the live one, so a green run
means the check is still load-bearing.
"""

from __future__ import annotations

import copy
import importlib.util
import json
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any, Callable, NamedTuple


REPO_ROOT = Path(__file__).resolve().parents[3]
SELECTOR = REPO_ROOT / "scripts/ci/compute-affected-shards.py"
CONFIG_PATH = REPO_ROOT / ".github/ci-shards.json"
WPS_TEST_PATH = "tests/dotnet/Honua.Protocols.OgcClassic.Tests/Source/Wps20/Wps20EndpointsTests.cs"
H3_TEST_PATHS = tuple(
    f"tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/FeatureServer/{name}.cs"
    for name in ("ProviderRoutedTileAndH3EndpointTests", "FeatureServerH3EntitlementTests")
)
TWO_FAMILY_ROUND = 2  # one child of the WPS family plus the H3 owner
HAZARD_RANK_MARGIN = 0.1  # minutes; ranks the WPS family just above the H3 owner

# The fields ci.yml::server-tests reads off its own matrix entries. An entry
# missing one of these would fail at run time inside the shard job, not here,
# so the shape is asserted at selection time.
REQUIRED_MATRIX_FIELDS = (
    "shard_name",
    "artifact_suffix",
    "log_name",
    "timeout_minutes",
    "test_timeout_minutes",
    "max_cpu_count",
    "filter",
    "csproj",
)


class FixtureError(AssertionError):
    """A fixture expectation was violated."""


# Memoised by runnable_method_index(); the tier injection resets it so the
# patched walk is re-derived rather than served from the live run.
_RUNNABLE_METHODS: dict[str, list[str]] | None = None


def load_module():
    spec = importlib.util.spec_from_file_location("compute_affected_shards", SELECTOR)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


sys.path.insert(0, str(REPO_ROOT / "scripts/ci"))
from shard_capacity_partition import capacity_split_names

selector = load_module()


def run_selector(changed_files: list[str], *, cap: int = 6) -> dict[str, Any]:
    """Drive the real CLI, so argument plumbing is covered too."""
    argv = [sys.executable, str(SELECTOR), "--changed-files", "-", "--cap", str(cap)]
    completed = subprocess.run(
        argv,
        input="\n".join(changed_files) + "\n",
        capture_output=True,
        text=True,
        cwd=str(REPO_ROOT),
    )
    if completed.returncode != 0:
        raise FixtureError(f"selector exited {completed.returncode}: {completed.stderr[-800:]}")
    return json.loads(completed.stdout)


def select_offline(
    config: dict[str, Any],
    changed_files: list[str],
    *,
    descriptor: dict[str, Any],
    projects: list[str] | None = None,
    cap: int = 6,
) -> dict[str, Any]:
    """Exercise the pure selection with a supplied router answer."""
    inputs = selector.SelectionInputs(descriptor, projects, cap,
                                      selector.count_test_class_hits(REPO_ROOT, config, changed_files))
    return selector.select(config, changed_files, inputs)


def router(
    config: dict[str, Any],
    changed_files: list[str],
    *,
    config_path: Path = CONFIG_PATH,
) -> dict[str, Any]:
    return selector.run_router(REPO_ROOT, selector.DEFAULT_ROUTER, config_path, changed_files)


def candidates(result: dict[str, Any]) -> set[str]:
    return set(result["shards"]) | set(result["dropped"])


def unique_owned_prefix(config: dict[str, Any], shard: dict[str, Any]) -> str | None:
    """A source/test prefix claimed only by this shard.

    Shared prefixes (the Core validation pipeline, the TestKit harness) are
    deliberately mapped to several shards, so they prove nothing about a single
    shard's ownership.
    """
    others = [
        prefix
        for other in config["shards"]
        if other["name"] != shard["name"]
        for prefix in other.get("paths", ())
    ]
    for prefix in shard.get("paths", ()):
        if not prefix.endswith("/"):
            continue
        if not prefix.startswith(("src/", "tests/")):
            continue
        if any(prefix.startswith(other) or other.startswith(prefix) for other in others):
            continue
        return prefix
    return None


def family_owned_prefix(config: dict[str, Any], shard: dict[str, Any]) -> str | None:
    """A source/test prefix claimed only by this shard's capacity family."""
    siblings = {
        other["name"] for other in config["shards"]
        if other["name"].rsplit(" ", 1)[-1].isdecimal()
        and shard["name"].rsplit(" ", 1)[-1].isdecimal()
        and other["name"].rsplit(" ", 1)[0] == shard["name"].rsplit(" ", 1)[0]
        and other.get("paths") == shard.get("paths")
    } - {shard["name"]}
    family_config = dict(config, shards=[other for other in config["shards"]
                                         if other["name"] not in siblings])
    return unique_owned_prefix(family_config, shard)


def runnable_method_index(classes: dict[str, dict[str, Any]]) -> dict[str, list[str]]:
    """`{class fqn: the methods a shard would actually run}` for the inventory.

    Resolved once and shared. The ownership walk below is every shard x ~1400
    classes, and deriving tiers inside that loop re-reads every test source per
    shard -- the fixture went from 55s to over two minutes before this.
    """
    global _RUNNABLE_METHODS
    if _RUNNABLE_METHODS is None:
        _RUNNABLE_METHODS = {
            fqn: selector.runnable_methods(REPO_ROOT, fqn, entry)
            for fqn, entry in classes.items()
        }
    return _RUNNABLE_METHODS


def check_feature_namespace_selects_its_shard(
    config: dict[str, Any], *, config_path: Path = CONFIG_PATH
) -> int:
    """A change under one feature namespace must select that namespace's shard.

    This is the property the whole lane rests on: if a diff under
    `src/Honua.Protocols/OgcClassic/Wfs20/` stops selecting `WFS`, PR Gate
    silently stops predicting the trailing matrix for that family.
    """
    covered = 0
    for shard in config["shards"]:
        prefix = family_owned_prefix(config, shard)
        if prefix is None:
            continue
        covered += 1
        probe = f"{prefix}AffectedShardsFixtureProbe.cs"
        result = select_offline(
            config,
            [probe],
            descriptor=router(config, [probe], config_path=config_path),
            projects=None,
            cap=6,
        )
        if shard.get("advisory"):
            if shard["name"] in candidates(result):
                raise FixtureError(f"advisory shard {shard['name']!r} entered gating selection")
            continue
        if shard["name"] not in candidates(result):
            raise FixtureError(
                f"a change under {prefix!r} did not select shard {shard['name']!r} "
                f"(reason={result['reason']}, candidates={sorted(candidates(result))[:8]})"
            )
    if covered < 10:
        raise FixtureError(
            f"only {covered} shards declare a uniquely owned source prefix; the "
            "namespace fixture has stopped covering the routing map"
        )
    return covered


def check_temporal_source_survives_the_cap(config: dict[str, Any]) -> None:
    changed = [
        "src/Honua.Server/Features/Temporal/TemporalHistoryEndpoints.cs",
        "src/Honua.Server/Features/Geocoding/Probe.cs",
        "src/Honua.Server/Hosting/Probe.cs",
        "src/Honua.Server/Features/Security/Probe.cs",
    ]
    owners = capacity_split_names(config, "Server Features Packages and Temporal")
    catch_all = set(capacity_split_names(config, "Server Features Miscellaneous"))

    def require_owner(shards: dict[str, Any]) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "shards.json"
            path.write_text(json.dumps(shards))
            descriptor = router(shards, changed, config_path=path)
            uncapped = select_offline(shards, changed, descriptor=descriptor, cap=len(shards["shards"]))
        result = selector.apply_time_budget(uncapped, 6, selector.time_budget.load_time_budget(shards))
        deferred = {entry["name"] for entry in result["deferred_to_trunk"]}
        if result["candidate_count"] <= len(result["shards"]):
            raise FixtureError("temporal probe must leave some candidates unselected")
        # The cap takes one child per family before later siblings. Every
        # temporal child remains a candidate; at least one must execute.
        if not set(owners) <= candidates(uncapped) or not set(owners) & set(result["shards"]):
            raise FixtureError(f"changed temporal source lost an executing owner: {result['shards']}")
        if catch_all & (candidates(result) | deferred):
            raise FixtureError(f"{catch_all!r} competes with {owners!r} for temporal source")

    require_owner(config)
    copied = copy.deepcopy(config)
    parent = next(shard for shard in copied["shards"] if shard["name"] in catch_all)
    parent["paths"].append("src/Honua.Server/Features/Temporal/")
    try:
        require_owner(copied)
    except FixtureError:
        return
    raise FixtureError("temporal cap probe accepted copied catch-all source ownership")


PIN_PROBE = ["tests/dotnet/Honua.TestKit/Helpers/EditableLayerRoundTrip.cs"]


def pin_inputs(config: dict[str, Any], descriptor: dict[str, Any], cap: int):
    pins = tuple(selector.resolve_run_all_pins(REPO_ROOT, config))
    hits = selector.count_test_class_hits(REPO_ROOT, config, PIN_PROBE)
    return selector.SelectionInputs(descriptor, None, cap, hits, (), pins)


def check_run_all_pins_survive_the_cap(config: dict[str, Any]) -> None:
    """The cross-protocol round-trip and parity owners run on every capped run_all, on top of the cap."""
    descriptor = router(config, PIN_PROBE)
    if not descriptor.get("run_all"):
        raise FixtureError("the round-trip helper no longer escalates to run_all; pick a live infrastructure_paths file")
    pins = set(pin_inputs(config, descriptor, 1).run_all_pins)
    if not pins:
        raise FixtureError(f"{selector.run_all_pins.RUN_ALL_PINS_KEY} resolved to no shard")
    if pins <= set(selector.select(config, PIN_PROBE, pin_inputs(config, descriptor, 1)._replace(run_all_pins=()))["shards"]):
        raise FixtureError("the pin probe keeps every pinned shard without pins; it proves nothing")
    for cap in (1, selector.DEFAULT_CAP):
        result = selector.select(config, PIN_PROBE, pin_inputs(config, descriptor, cap))
        if len(result["shards"]) != cap + len(pins) or not pins <= set(result["shards"]) - set(result["dropped"]):
            raise FixtureError(f"cap={cap} selected {result['shards']}; pins {sorted(pins)} must run on top of the cap")
    uncapped = selector.select(config, PIN_PROBE, pin_inputs(config, descriptor, len(config["shards"])))
    starved = {"max_shard_minutes": 0.1, "max_total_minutes": 0.1}
    if set(selector.apply_time_budget(uncapped, 1, starved)["shards"]) != pins:
        raise FixtureError("the time budget deferred or displaced a pinned shard")


def check_schema_changes_run_the_migration_tests(cap: int) -> None:
    """A migration, or the code that applies it, runs every shard of DatabaseMigrationTests before merge."""
    owners = {"Core and Cloud Contracts 5", "Core and Cloud Contracts 6"}
    for changed in (
        "src/Honua.Server/Migrations/999_NewMigration.sql",
        "src/Honua.Server/Migrations/083_AddNetworkDatasetTravelProfiles.sql",
        "src/Honua.Db/Postgres/Migrations/999_NewMigration.sql",
        "src/Honua.Db/Postgres/Features/Infrastructure/Migrations/PostgresDatabaseMigrationRunner.cs",
        "src/Honua.Core/Core/Features/Infrastructure/Migrations/MigrationSafetyClassifier.cs",
    ):
        missing = owners - set(run_selector([changed], cap=cap)["shards"])
        if missing:
            raise FixtureError(f"{changed} does not run {sorted(missing)}")


def check_admin_endpoint_tests_select_their_shard(cap: int) -> None:
    """These files are named by no other shard of their family, so only their own paths select it."""
    for name in ("RoleEndpointsTests", "RuntimeServerSettingsEndpointsTests"):
        selected = run_selector([f"tests/dotnet/Honua.Server.Tests/Features/Admin/{name}.cs"], cap=cap)["shards"]
        if "Server Features Admin Integrations and Automation 5" not in selected:
            raise FixtureError(f"{name}.cs does not select the shard that runs it: {selected}")


def check_run_all_pins_scope(config: dict[str, Any]) -> None:
    """The CLI passes pins to run_all only, and a pinned class no shard runs stops the selector."""
    pins = set(selector.resolve_run_all_pins(REPO_ROOT, config))
    if not pins <= set(run_selector(PIN_PROBE, cap=1)["shards"]):
        raise FixtureError("the selector CLI does not pass the pins into a run_all selection")
    owner = next(shard["name"] for shard in config["shards"] if shard["name"] not in pins and not shard.get("advisory"))
    targeted = {"run_all": False, "reason": "targeted", "shards": [owner]}
    if pins & set(selector.select(config, PIN_PROBE, pin_inputs(config, targeted, 1))["shards"]):
        raise FixtureError("pins joined a targeted answer; they belong to run_all only")
    renamed = {**config, selector.run_all_pins.RUN_ALL_PINS_KEY: ["RenamedAwayWriteRoundTripTests"]}
    try:
        selector.resolve_run_all_pins(REPO_ROOT, renamed)
    except selector.SelectionError:
        return
    raise FixtureError("a pinned class that no shard runs resolved silently")


def check_cap_is_enforced(config: dict[str, Any]) -> None:
    """A run_all router answer must never fan out past the cap."""
    probe = ["tests/dotnet/Honua.TestKit/AffectedShardsFixtureProbe.cs"]
    descriptor = router(config, probe)
    if not descriptor.get("run_all"):
        raise FixtureError(
            "the TestKit probe no longer escalates to run_all; pick a live "
            "infrastructure_paths entry for this fixture"
        )
    required_count = sum(not shard.get("advisory") for shard in config["shards"])
    for cap in (1, 3, 6):
        result = select_offline(config, probe, descriptor=descriptor, cap=cap)
        if len(result["shards"]) != cap:
            raise FixtureError(f"cap={cap} selected {len(result['shards'])} shards")
        if result["candidate_count"] != required_count:
            raise FixtureError(
                f"run_all should consider every required shard; got {result['candidate_count']}"
            )
        if len(result["dropped"]) != required_count - cap:
            raise FixtureError("dropped families were not reported")


def check_explicit_source_priority(config: dict[str, Any]) -> None:
    """Explicit ownership survives timing drift without overriding test ownership."""
    probe = copy.deepcopy(config)
    owners = capacity_split_names(probe, "Server Features Packages and Temporal")
    owner = next(shard for shard in probe["shards"] if shard["name"] == owners[0])
    competitor = next(shard for shard in probe["shards"] if shard["name"] not in owners)
    prefix = "src/Honua.Server/Features/Temporal/"
    for shard, rank in ((owner, 1), (competitor, 100)):
        shard.update(paths=[prefix], dispatch_rank=rank)
    changed = [prefix + "Probe.cs"]
    descriptor = {"run_all": False, "reason": "targeted", "shards": [owner["name"], competitor["name"]]}
    selected = select_offline(probe, changed, descriptor=descriptor, cap=1)
    if selected["shards"] != [owner["name"]]:
        raise FixtureError("explicit source owner lost its slot to timing drift")
    for enabled in (False, None):
        unmarked = copy.deepcopy(probe)
        for override in unmarked["targeted_override_prefixes"]:
            if enabled is None:
                override.pop("prioritize", None)
            else:
                override["prioritize"] = enabled
        selected = select_offline(unmarked, changed, descriptor=descriptor, cap=1)
        if selected["shards"] != [competitor["name"]]:
            raise FixtureError("unmarked source override changed priority")
    signals = selector.SelectionInputs(descriptor, None, 1, {competitor["name"]: 1})
    selected = selector.select(probe, changed, signals)
    if selected["shards"] != [competitor["name"]]:
        raise FixtureError("source priority displaced changed-test ownership")
    descriptor["shards"] = [competitor["name"]]
    if select_offline(probe, changed, descriptor=descriptor, cap=1)["candidate_count"] != 1:
        raise FixtureError("source priority admitted a noncandidate")


def check_largest_impact_first(config: dict[str, Any]) -> None:
    """Path hits outrank dispatch_rank: the shard owning more of the diff wins."""
    ranked = sorted(config["shards"], key=lambda shard: -float(shard.get("dispatch_rank") or 0))
    slow = next(s for s in ranked if unique_owned_prefix(config, s))
    fast = next(
        s
        for s in reversed(ranked)
        if unique_owned_prefix(config, s) and s["name"] != slow["name"]
    )
    slow_prefix = unique_owned_prefix(config, slow)
    fast_prefix = unique_owned_prefix(config, fast)
    changed = [f"{slow_prefix}One.cs"] + [f"{fast_prefix}Probe{index}.cs" for index in range(5)]
    descriptor = {"run_all": False, "reason": "targeted", "shards": [slow["name"], fast["name"]]}
    result = select_offline(config, changed, descriptor=descriptor, cap=6)
    if result["shards"][0] != fast["name"]:
        raise FixtureError(
            f"expected {fast['name']!r} (5 claimed files, dispatch_rank "
            f"{fast['dispatch_rank']}) to outrank {slow['name']!r} (1 file, "
            f"dispatch_rank {slow['dispatch_rank']}); got {result['shards']}"
        )


def check_changed_test_file_selects_its_running_shard(config: dict[str, Any]) -> int:
    """A changed test file must select the shard whose `--filter` runs it.

    This is the signal that makes the cap usable on a run_all answer. Shard
    `paths` name individual test FILES for the protocol-split projects, so a
    diff that ADDS one is claimed by no routing entry at all and escalates --
    and then only the filter tells the truth about which shard family
    executes the changed test. Proven against live test classes rather than
    synthetic paths, because the claim is about the real filter grammar.
    """
    coverage, classes = selector.load_shard_coverage(REPO_ROOT)

    # One pass over the whole inventory: which shards run each class. Scored on
    # the RUNNABLE methods, matching the selector -- a class every shard skips
    # on tier cannot demonstrate ownership of one.
    runnable = runnable_method_index(classes)
    owners: dict[str, list[str]] = {}
    for shard in config["shards"]:
        if shard.get("advisory"):
            continue
        projects = selector.shard_projects(shard)
        for fqn, entry in classes.items():
            if entry["csproj"] not in projects or not entry["methods"]:
                continue
            if any(
                coverage.shard_claims(shard["filter"], f"{entry.get('fqn', fqn)}.{method}")
                for method in runnable[fqn]
            ):
                owners.setdefault(fqn, []).append(shard["name"])

    # Only a class exactly one shard runs proves ownership; a class two shards
    # both execute cannot rank one above the other.
    exclusive: dict[str, str] = {}
    for fqn, shard_names in owners.items():
        if len(shard_names) == 1 and shard_names[0] not in exclusive:
            exclusive[shard_names[0]] = classes[fqn]["src"][0]

    if len(exclusive) < 5:
        raise FixtureError(
            f"only {len(exclusive)} shards exclusively own a discoverable test class; "
            "the ownership fixture has stopped covering the filter map"
        )

    run_all = {
        "run_all": True,
        "reason": "infrastructure_change",
        "shards": [shard["name"] for shard in config["shards"]],
    }
    for shard_name, source in exclusive.items():
        hits = selector.count_test_class_hits(REPO_ROOT, config, [source])
        if hits is None or hits.get(shard_name, 0) < 1:
            raise FixtureError(
                f"changing {source!r} did not credit {shard_name!r}, the only shard "
                "whose filter runs it"
            )
        result = select_offline(config, [source], descriptor=run_all, cap=6)
        # Without the ownership term this ranks on dispatch_rank alone, which is
        # what put #4465's red shard at position 10 -- outside the cap.
        if shard_name not in result["shards"]:
            raise FixtureError(
                f"a run_all diff whose only changed test is {source!r} did not select "
                f"{shard_name!r}; got {result['shards']}"
            )
    return len(exclusive)


class MixedOwners(NamedTuple):
    wps: set[str]
    h3: dict[str, set[str]]


def expect_mixed_wps_h3_rejected(control: Callable[[], None], accepted_change: str) -> None:
    """A negative control must make the WPS/H3 check fail."""
    try:
        control()
    except FixtureError:
        return
    raise FixtureError(f"mixed WPS/H3 control accepted {accepted_change}")


def interleave_hazard(config: dict[str, Any], owners: MixedOwners) -> dict[str, Any]:
    """Rank the WPS split family just above the H3 owner; measured ranks and splits move."""
    hazard = copy.deepcopy(config)
    h3_owners = set().union(*owners.h3.values())
    h3_owner_rank = max(shard["dispatch_rank"] for shard in hazard["shards"] if shard["name"] in h3_owners)
    wps_families = {selector.SPLIT_CHILD_SUFFIX.sub("", name) for name in owners.wps}
    for shard in hazard["shards"]:
        if selector.SPLIT_CHILD_SUFFIX.sub("", shard["name"]) in wps_families:
            shard["dispatch_rank"] = h3_owner_rank + HAZARD_RANK_MARGIN
    return hazard


def hazard_cap(owners: MixedOwners) -> int:
    """A cap the WPS family can fill on its own when not interleaved."""
    return max(TWO_FAMILY_ROUND, min(selector.DEFAULT_CAP, len(owners.wps)))


class MixedDiffContext(NamedTuple):
    """The shard config under test, its on-disk copy and the admission cap."""

    candidate: dict[str, Any]
    path: Path
    cap: int


def selected_for_mixed_diff(context: MixedDiffContext, h3: str) -> set[str]:
    changed = [WPS_TEST_PATH, h3]
    candidate = context.candidate
    uncapped = select_offline(
        candidate, changed, descriptor=router(candidate, changed, config_path=context.path),
        cap=len(candidate["shards"]),
    )
    budget = selector.time_budget.load_time_budget(candidate)
    return set(selector.apply_time_budget(uncapped, context.cap, budget)["shards"])


def check_mixed_wps_h3(candidate: dict[str, Any], owners: MixedOwners, cap: int = selector.DEFAULT_CAP) -> None:
    """Every mixed WPS/H3 diff selects an owner of each file."""
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "ci-shards.json"
        path.write_text(json.dumps(candidate), encoding="utf-8")
        context = MixedDiffContext(candidate, path, cap)
        for h3, h3_owners in owners.h3.items():
            selected = selected_for_mixed_diff(context, h3)
            if not h3_owners <= selected or not owners.wps & selected:
                raise FixtureError(f"mixed WPS/H3 diff omitted an owning shard: {sorted(selected)}")


def check_wps_and_h3_tests_select_both_owners(config: dict[str, Any]) -> None:
    """A routed WPS file must not hide an unlisted H3 file in the same diff."""
    def owners_of(changed: str) -> set[str]:
        hits = selector.count_test_class_hits(REPO_ROOT, config, [changed])
        return {name for name, count in hits.items() if count}

    owners = MixedOwners(owners_of(WPS_TEST_PATH), {h3: owners_of(h3) for h3 in H3_TEST_PATHS})
    check_mixed_wps_h3(config, owners)

    hazard, cap = interleave_hazard(config, owners), hazard_cap(owners)
    check_mixed_wps_h3(hazard, owners, cap)
    interleave = selector.interleave_split_families
    selector.interleave_split_families = list
    try:
        expect_mixed_wps_h3_rejected(
            lambda: check_mixed_wps_h3(hazard, owners, cap),
            "a ranking that lets one split family take every slot",
        )
    finally:
        selector.interleave_split_families = interleave

    mutated = copy.deepcopy(config)
    for shard in mutated["shards"]:
        shard["paths"] = [path for path in shard.get("paths", []) if path not in H3_TEST_PATHS]
    expect_mixed_wps_h3_rejected(lambda: check_mixed_wps_h3(mutated, owners), "removal of the H3 routing paths")


def check_non_runnable_tiers_are_not_credited(config: dict[str, Any]) -> int:
    """A changed test NO shard would execute must credit no shard at all.

    Honua.Server.Tests shards run `(<filter>)&Tier!=Slow&Tier!=Fast`
    (scripts/ci/run-server-test-shard.sh), so one of its classes whose tests are
    all Fast or all Slow is executed by no shard family no matter which one's
    `FullyQualifiedName` filter claims it. Crediting it anyway would hand that
    shard `test_class_hits` -- the top-priority ranking term -- for tests it
    never runs, and under a capped run_all answer that spends a slot a
    genuinely runnable affected shard needed.

    Discovered from the live inventory rather than naming a class: the point is
    that the rule holds for whatever the repository currently declares.
    """
    coverage, classes = selector.load_shard_coverage(REPO_ROOT)
    runnable = runnable_method_index(classes)

    # A source file can declare several classes and count_test_class_hits reads
    # the FILE, so only a file that is entirely tier-excluded proves anything.
    runnable_sources = {
        source
        for fqn, entry in classes.items()
        if runnable[fqn]
        for source in entry["src"]
    }

    proven = 0
    for fqn, entry in sorted(classes.items()):
        if not entry["methods"] or runnable[fqn]:
            continue
        source = entry["src"][0]
        if source in runnable_sources:
            continue
        claimed_by = [
            shard["name"]
            for shard in config["shards"]
            if entry["csproj"] in selector.shard_projects(shard)
            and any(
                coverage.shard_claims(shard["filter"], f"{entry.get('fqn', fqn)}.{method}")
                for method in entry["methods"]
            )
        ]
        if not claimed_by:
            continue
        hits = selector.count_test_class_hits(REPO_ROOT, config, [source])
        if hits is None:
            raise FixtureError("test-class ownership was unavailable")
        credited = sorted(name for name, count in hits.items() if count)
        if credited:
            raise FixtureError(
                f"{source!r} declares only tier-excluded tests, which no shard runs, "
                f"but it credited {credited}"
            )
        proven += 1
        if proven >= 3:
            break

    if proven == 0:
        raise FixtureError(
            "no entirely tier-excluded test class is claimed by a shard filter; the "
            "non-runnable-tier fixture has stopped covering anything"
        )
    return proven


def check_run_all_narrows_by_affected_projects(config: dict[str, Any]) -> None:
    """A run_all answer is narrowed to the shards the diff's closure can reach."""
    project = "tests/dotnet/Honua.Protocols.OData.Tests/Honua.Protocols.OData.Tests.csproj"
    owners = {
        shard["name"]
        for shard in config["shards"]
        if selector.shard_test_project(shard) == project
    }
    if not owners:
        raise FixtureError(f"no shard runs {project}; refresh this fixture")
    descriptor = {
        "run_all": True,
        "reason": "infrastructure_change",
        "shards": [shard["name"] for shard in config["shards"]],
    }
    result = select_offline(config, ["src/Honua.Core/Core/Models/Probe.cs"], descriptor=descriptor, projects=[project], cap=6)
    if result["reason"] != "run_all_narrowed_by_affected_projects":
        raise FixtureError(f"expected the closure to narrow run_all; got {result['reason']}")
    if not candidates(result) <= owners:
        raise FixtureError(
            f"narrowing leaked shards outside the closure: {sorted(candidates(result) - owners)}"
        )
    # ALL carries no narrowing information and must not be read as one.
    unnarrowed = select_offline(
        config, ["src/Honua.Core/Core/Models/Probe.cs"], descriptor=descriptor, projects=["ALL"], cap=6
    )
    if unnarrowed["reason"] != "run_all":
        raise FixtureError(f"a force-full closure must not narrow; got {unnarrowed['reason']}")


def check_targeted_answer_is_never_trimmed(config: dict[str, Any]) -> None:
    """The router's targeted answer is authoritative; the closure cannot drop it."""
    shard = next(s for s in config["shards"] if unique_owned_prefix(config, s))
    descriptor = {"run_all": False, "reason": "targeted", "shards": [shard["name"]]}
    result = select_offline(
        config,
        [f"{unique_owned_prefix(config, shard)}Probe.cs"],
        descriptor=descriptor,
        projects=["tests/dotnet/Honua.Definitely.Not.A.Real.Tests/Nope.csproj"],
        cap=6,
    )
    if result["shards"] != [shard["name"]]:
        raise FixtureError(
            f"a targeted router answer was trimmed by the project closure: {result['shards']}"
        )


def check_advisory_shards_are_excluded(config: dict[str, Any]) -> None:
    """The #1965 always-red buckets must never enter the false-red measurement."""
    mutated = copy.deepcopy(config)
    mutated["shards"][0]["advisory"] = True
    name = mutated["shards"][0]["name"]
    descriptor = {"run_all": True, "reason": "infrastructure_change", "shards": [s["name"] for s in mutated["shards"]]}
    result = select_offline(mutated, ["src/Honua.Core/Core/Models/Probe.cs"], descriptor=descriptor, cap=len(mutated["shards"]))
    if name in candidates(result):
        raise FixtureError(f"advisory shard {name!r} was selected")


def check_matrix_include_shape(config: dict[str, Any]) -> None:
    """Matrix entries must carry everything the shard job and runner consume."""
    probe = ["tests/dotnet/Honua.TestKit/AffectedShardsFixtureProbe.cs"]
    result = select_offline(config, probe, descriptor=router(config, probe), cap=6)
    include = selector.matrix_include(result, config)
    if len(include) != len(result["shards"]):
        raise FixtureError("matrix_include does not match the selection")
    ranks = [entry["dispatch_rank"] for entry in include]
    if ranks != sorted(ranks, reverse=True):
        raise FixtureError(f"matrix_include must dispatch longest-first; got {ranks}")
    for entry in include:
        for field in REQUIRED_MATRIX_FIELDS:
            if field not in entry:
                raise FixtureError(f"matrix entry {entry.get('shard_name')!r} is missing {field!r}")
        if not entry["filter"] or not entry["log_name"] or not (entry["csproj"] or entry.get("csprojs")):
            raise FixtureError(f"matrix entry {entry.get('shard_name')!r} has an empty required field")
        if not isinstance(entry["timeout_minutes"], (int, float)):
            raise FixtureError(f"matrix entry {entry.get('shard_name')!r} has a non-numeric outer budget")
        if entry["timeout_minutes"] <= entry["test_timeout_minutes"]:
            raise FixtureError(
                f"matrix entry {entry.get('shard_name')!r} would cancel the runner before the "
                "inner cap could upload its receipt"
            )
    check_producer_partition(include)


def check_producer_partition(include: list[dict[str, Any]]) -> None:
    """Server.Tests closures start early; every other closure waits for the main producer."""
    early, held = selector.partition_producer_matrices(include)
    order = [entry["shard_name"] for entry in include]
    lanes = [[entry["shard_name"] for entry in lane] for lane in (early, held)]
    if sorted(lanes[0] + lanes[1]) != sorted(order) or any(
        lane != [name for name in order if name in lane] for lane in lanes
    ):
        raise FixtureError("producer partition dropped, duplicated, or reordered a selected shard")
    server = selector.DEFAULT_TEST_PROJECT
    if any(entry.get("csprojs") or entry.get("csproj") != server for entry in early):
        raise FixtureError("the early lane accepted a shard that is not an exact Server.Tests closure")
    if any(not entry.get("csprojs") and entry.get("csproj") == server for entry in held):
        raise FixtureError("a Server.Tests closure was held off the parallel producer")
    synthetic = [
        {"csproj": server, "shard_name": "server"},
        {"csproj": "tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj", "shard_name": "protocol"},
        {"csproj": "", "csprojs": [server, "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj"], "shard_name": "mixed"},
    ]
    synthetic_early, synthetic_held = selector.partition_producer_matrices(synthetic)
    if [entry["shard_name"] for entry in synthetic_early] != ["server"]:
        raise FixtureError("only an exact Server.Tests closure starts with the parallel producer")
    if [entry["shard_name"] for entry in synthetic_held] != ["protocol", "mixed"]:
        raise FixtureError("protocol and mixed closures must wait for the main producer")


def check_skip_paths() -> None:
    """Diffs that cannot move a shard must cost no runners at all."""
    docs_only = run_selector(["docs/index.md", "README.md"])
    if not docs_only["skip"] or docs_only["reason"] != "no_product_code":
        raise FixtureError(f"docs-only diff did not skip: {docs_only['reason']}")
    if docs_only["shards"]:
        raise FixtureError("a skipped selection must name no shards")

    workflow_only = run_selector([".github/workflows/pr-gate.yml", "scripts/ci/validate-ci-router.sh"])
    if not workflow_only["skip"] or workflow_only["reason"] != "no_product_code":
        raise FixtureError(f"CI-only diff did not skip: {workflow_only['reason']}")


def check_fixture_input_owners(config: dict[str, Any]) -> None:
    owners = {
        "tests/fixtures/gp/": "Protocol and Host Components",
        "tests/fixtures/plugins/": "Server Features Miscellaneous",
    }
    for prefix, expected_owner in owners.items():
        # Ownership must include the entire family even when it outgrows the PR cap.
        result = run_selector([f"{prefix}consumer-input.json"], cap=len(config["shards"]))
        expected = set(capacity_split_names(config, expected_owner))
        if set(result["shards"]) != expected:
            raise FixtureError(
                f"{prefix} selected {result['shards']}, expected only {expected_owner}"
            )


def check_shard_owned_roots_are_product_code(config: dict[str, Any]) -> int:
    """A diff limited to a shard INPUT outside `src/`/`tests/dotnet/` must run.

    Shard inputs also include telemetry contracts and GP, plugin and toolbox
    fixtures outside those trees. Their consumers must run when an input is
    the only changed file, even though it has no test namespace of its own.

    Derived from the live map: the assertion is that the admission test is
    never narrower than the router it wraps, whatever the map currently routes.
    """
    outside = sorted(
        {
            prefix
            for shard in config["shards"]
            for prefix in shard.get("paths") or ()
            if not prefix.startswith(selector.PRODUCT_CODE_PREFIXES)
        }
    )
    if not outside:
        raise FixtureError(
            "no shard routes a path outside src/ or tests/dotnet/; this check has "
            "stopped covering anything and the static prefixes would now suffice"
        )

    for prefix in outside:
        probe = f"{prefix}AffectedShardsFixtureProbe.json" if prefix.endswith("/") else prefix
        if not selector.has_product_code([probe], config):
            raise FixtureError(
                f"{probe!r} is routed by the shard map but was rejected as "
                "'no product code', so the lane would select nothing for it"
            )
        result = run_selector([probe])
        if result["skip"]:
            raise FixtureError(
                f"a diff limited to {probe!r} skipped with {result['reason']!r}"
            )
        if not result["shards"]:
            raise FixtureError(f"a diff limited to {probe!r} selected no shard")

    # Widening must not reach the router's run_all short-circuit. Every
    # `infrastructure_paths` entry that is not ALREADY product code by the
    # static floor (`tests/dotnet/Honua.TestKit/` is, and always was) has to
    # stay out, or a workflow-only diff would spend the whole cap re-confirming
    # trunk. check_skip_paths() asserts the same boundary from the far side.
    for infrastructure in config.get("infrastructure_paths") or ():
        if infrastructure.startswith(selector.PRODUCT_CODE_PREFIXES):
            continue
        if selector.has_product_code([f"{infrastructure}probe.txt"], config):
            raise FixtureError(
                f"infrastructure path {infrastructure!r} was admitted as product "
                "code; a CI-only diff would spend the whole cap"
            )
    return len(outside)


def check_unrouted_test_selects_its_owning_shard(config: dict[str, Any]) -> str:
    """A changed test no `paths` entry claims must still select the shard that runs it.

    `no_path_match` is the router's DEFAULT, not an ownership answer: it returns
    `default_shards_when_no_match` for any file the map does not claim. Shard
    `paths` list individual test FILES for the protocol-split projects, so a
    changed test in one of them lands on that default -- naming the Core shard,
    a different assembly entirely -- while the family that actually runs the
    changed test is never selected.
    """
    coverage, classes = selector.load_shard_coverage(REPO_ROOT)
    runnable = runnable_method_index(classes)

    # Collected in memory first; only the survivors cost a router subprocess.
    candidates: list[tuple[str, str]] = []
    for fqn, entry in sorted(classes.items()):
        # Protocol-split projects are where the `paths` map is file-granular.
        if entry["csproj"] == selector.DEFAULT_TEST_PROJECT or not runnable[fqn]:
            continue
        owners = [
            shard["name"]
            for shard in config["shards"]
            if entry["csproj"] in selector.shard_projects(shard)
            and any(
                coverage.shard_claims(shard["filter"], f"{entry.get('fqn', fqn)}.{method}")
                for method in runnable[fqn]
            )
        ]
        # Only a class exactly one shard runs proves the owning shard was added.
        if len(owners) == 1:
            candidates.append((entry["src"][0], owners[0]))

    # Unit projects have broad directory routes, so a real routing gap need not
    # exist among the first classes after modularization. Create a precise gap
    # in a copied map while preserving every filter/assembly ownership rule.
    for source, owner in candidates:
        if owner in config.get("default_shards_when_no_match", []):
            continue
        probe_config = copy.deepcopy(config)
        for shard in probe_config["shards"]:
            shard["paths"] = [prefix for prefix in shard.get("paths", []) if not source.startswith(prefix)]
        with tempfile.TemporaryDirectory() as temporary:
            probe_path = Path(temporary) / "shards.json"
            probe_path.write_text(json.dumps(probe_config))
            descriptor = router(probe_config, [source], config_path=probe_path)
        if descriptor.get("reason") != "no_path_match":
            continue
        owners = [owner]

        result = select_offline(probe_config, [source], descriptor=descriptor, cap=6)
        if owners[0] not in result["shards"]:
            raise FixtureError(
                f"changing {source!r} answers {descriptor['reason']!r} and did not "
                f"select {owners[0]!r}, the only shard whose filter runs it; got "
                f"{result['shards']}"
            )
        # The router's default is kept alongside, never replaced.
        for name in descriptor["shards"]:
            if name not in result["shards"]:
                raise FixtureError(
                    f"the router's {name!r} answer was dropped from the selection"
                )
        return source

    raise FixtureError(
        "no changed test in a protocol-split project falls through to "
        "'no_path_match'; this check has stopped covering the routing gap"
    )


def check_failure_injections(config: dict[str, Any]) -> None:
    """Prove each check above rejects the specific defect it is written for.

    Each injection replaces `select` with a deliberately broken variant -- one
    that ignores the cap, one that forgets to drop advisory shards, one that
    never narrows a run_all answer, one that ranks by shard duration alone --
    and asserts the matching check FAILS. A check that still passes against its
    own defect is decoration, not a gate.
    """
    original = selector.select

    def ignores_the_cap(config, changed_files, inputs):
        return original(config, changed_files, inputs._replace(cap=len(config["shards"])))

    def forgets_advisory(config, changed_files, inputs):
        stripped = copy.deepcopy(config)
        for shard in stripped["shards"]:
            shard.pop("advisory", None)
        return original(stripped, changed_files, inputs)

    def never_narrows(config, changed_files, inputs):
        return original(config, changed_files, inputs._replace(affected_projects=None))

    def ranks_by_duration_only(config, changed_files, inputs):
        return original(config, [], inputs)

    def ignores_test_ownership(config, changed_files, inputs):
        return original(config, changed_files, inputs._replace(test_class_hits=None))

    injections = (
        ("cap", ignores_the_cap, lambda: check_cap_is_enforced(config)),
        ("advisory", forgets_advisory, lambda: check_advisory_shards_are_excluded(config)),
        (
            "run_all narrowing",
            never_narrows,
            lambda: check_run_all_narrows_by_affected_projects(config),
        ),
        ("largest-impact ordering", ranks_by_duration_only, lambda: check_largest_impact_first(config)),
        (
            "changed-test ownership",
            ignores_test_ownership,
            lambda: check_changed_test_file_selects_its_running_shard(config),
        ),
    )

    for label, broken, check in injections:
        selector.select = broken
        try:
            check()
        except FixtureError:
            continue
        finally:
            selector.select = original
        raise FixtureError(f"the {label!r} check accepted a selector that breaks it")
    selector.select = original

    # The product-code check runs ABOVE `select`, on has_product_code, so its
    # injection is the pre-fix admission test: the static prefixes alone.
    original_prefixes = selector.product_code_prefixes
    selector.product_code_prefixes = lambda config: selector.PRODUCT_CODE_PREFIXES
    try:
        check_shard_owned_roots_are_product_code(config)
    except FixtureError:
        pass
    else:
        raise FixtureError(
            "the shard-owned-roots check accepted an admission test narrower than "
            "the routing map"
        )
    finally:
        selector.product_code_prefixes = original_prefixes

    # The `no_path_match` check depends on the ownership term feeding the
    # candidate set, so its injection is an ownership walk that answers nothing.
    original_hits = selector.count_test_class_hits
    selector.count_test_class_hits = lambda root, config, changed_files: {}
    try:
        check_unrouted_test_selects_its_owning_shard(config)
    except FixtureError:
        pass
    else:
        raise FixtureError(
            "the unrouted-test check accepted a selection that keeps only the "
            "router's no_path_match default"
        )
    finally:
        selector.count_test_class_hits = original_hits

    # The tier check runs below `select`, on count_test_class_hits, so its
    # injection is the pre-fix ownership walk: score every declared method
    # regardless of tier. That is exactly the defect the check exists for.
    global _RUNNABLE_METHODS
    original_runnable = selector.runnable_methods
    selector.runnable_methods = lambda root, fqn, entry: list(entry["methods"])
    _RUNNABLE_METHODS = None
    try:
        check_non_runnable_tiers_are_not_credited(config)
    except FixtureError:
        pass
    else:
        raise FixtureError(
            "the non-runnable-tier check accepted an ownership walk that ignores tiers"
        )
    finally:
        selector.runnable_methods = original_runnable
        _RUNNABLE_METHODS = None

    # The namespace check reads the ROUTER's answer, and the router reads
    # ci-shards.json off disk -- so its injection has to be a mutated config
    # file, not a patched function.
    #
    # Deleting the shard's `paths` is NOT a usable injection: every mapped
    # source namespace also sits under an `unmapped_source_run_all_prefixes`
    # entry, so an unclaimed file escalates to run_all and the shard comes back
    # as a candidate anyway. (That safety net working is the point of #1897.)
    # Removing the shard from the routable set entirely is the mutation the
    # check must catch, and it is the shape a bad ci-shards.json edit actually
    # takes.
    with tempfile.TemporaryDirectory() as directory:
        victim = next(shard for shard in config["shards"] if unique_owned_prefix(config, shard))
        mutated = copy.deepcopy(config)
        mutated["shards"] = [
            shard for shard in mutated["shards"] if shard["name"] != victim["name"]
        ]
        mutated_path = Path(directory) / "ci-shards.json"
        mutated_path.write_text(json.dumps(mutated), encoding="utf-8")
        try:
            check_feature_namespace_selects_its_shard(config, config_path=mutated_path)
        except FixtureError:
            pass
        else:
            raise FixtureError(
                f"the feature-namespace check accepted a routing map that dropped "
                f"{victim['name']!r}"
            )


PROTOCOL_CLIENT_LANES = {
    "src/Honua.Protocols/GeoServices/FeatureServer/RoutedClientLane.cs": {"leaflet-gsr", "gdal", "pyqgis"},
    "src/Honua.Protocols/GeoServices/MapServer/RoutedClientLane.cs": {"leaflet-gsr", "gdal", "pyqgis"},
    "src/Honua.Protocols/OgcClassic/Wfs20/RoutedClientLane.cs": {"owslib", "pyqgis"},
    "src/Honua.Protocols/OgcClassic/Wms/RoutedClientLane.cs": {"owslib", "pyqgis"},
    "src/Honua.Protocols/OgcClassic/Wmts/RoutedClientLane.cs": {"owslib", "pyqgis"},
    "src/Honua.Protocols/OgcApi/Features/RoutedClientLane.cs": {"gdal", "owslib"},
    "src/Honua.Protocols/Stac/RoutedClientLane.cs": {"pystac"},
    "src/Honua.Server/Features/Protocols/Elevation/RoutedClientLane.cs": {"cesium", "openlayers"},
    "src/Honua.Server/Features/Protocols/Terrain/RoutedClientLane.cs": {"cesium", "openlayers"},
    "src/Honua.Hosting/Features/Validation/LayerValidationHelpers.cs": {"cesium", "openlayers"},
}


def check_protocol_changes_select_their_client_lanes() -> None:
    for changed, required in PROTOCOL_CLIENT_LANES.items():
        lanes = {entry["lane"] for entry in run_selector([changed], cap=1)["client_lanes"]}
        if not required <= lanes:
            raise FixtureError(f"{changed} selected client lanes {sorted(lanes)}, missing {sorted(required - lanes)}")
    if run_selector(["docs/reference/RoutedClientLane.md"])["client_lanes"]:
        raise FixtureError("a documentation-only change selected client lanes")


def main() -> int:
    subprocess.run([sys.executable, str(REPO_ROOT / "scripts/ci/fixtures/validate-odata-unit-routing.py")], check=True, cwd=REPO_ROOT)
    config = selector.load_config(CONFIG_PATH)
    covered = check_feature_namespace_selects_its_shard(config)
    check_cap_is_enforced(config)
    check_temporal_source_survives_the_cap(config)
    check_run_all_pins_survive_the_cap(config)
    check_run_all_pins_scope(config)
    check_schema_changes_run_the_migration_tests(cap=6)
    check_admin_endpoint_tests_select_their_shard(cap=6)
    check_explicit_source_priority(config)
    check_largest_impact_first(config)
    owned = check_changed_test_file_selects_its_running_shard(config)
    check_wps_and_h3_tests_select_both_owners(config)
    tiered = check_non_runnable_tiers_are_not_credited(config)
    unrouted = check_unrouted_test_selects_its_owning_shard(config)
    check_fixture_input_owners(config)
    roots = check_shard_owned_roots_are_product_code(config)
    check_run_all_narrows_by_affected_projects(config)
    check_targeted_answer_is_never_trimmed(config)
    check_advisory_shards_are_excluded(config)
    check_matrix_include_shape(config)
    check_protocol_changes_select_their_client_lanes()
    check_skip_paths()
    check_failure_injections(config)
    subprocess.run([sys.executable, str(REPO_ROOT / "scripts/ci/fixtures/validate-shard-time-budget.py")],
                   check=True, cwd=REPO_ROOT)
    subprocess.run([sys.executable, str(REPO_ROOT / "scripts/ci/fixtures/validate-full-shard-paths.py")],
                   check=True, cwd=REPO_ROOT)
    print(
        f"affected-shards=ok (namespace routing proven for {covered} and changed-test "
        f"ownership for {owned} of {len(config['shards'])} shard families; "
        f"tier exclusion proven on {tiered} non-runnable classes; "
        f"unrouted-test ownership via {unrouted}; "
        f"{roots} shard-owned roots outside src//tests-dotnet admitted; "
        f"cap={selector.DEFAULT_CAP})"
    )
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except FixtureError as error:
        print(f"::error::validate-affected-shards: {error}", file=sys.stderr)
        raise SystemExit(1)
