#!/usr/bin/env python3
"""Offline fixtures for the PR Gate shard time budget, against the real shard map.

Each check is paired with a failure injection, so a green run proves the check still rejects the
defect it is written for.
"""

from __future__ import annotations

import copy
import importlib.util
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location(
    "validate_affected_shards", REPO_ROOT / "scripts/ci/fixtures/validate-affected-shards.py"
)
shard_fixtures = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(shard_fixtures)
selector = shard_fixtures.selector
budget_module = selector.time_budget
FixtureError = shard_fixtures.FixtureError
TESTKIT_PROBE = ["tests/dotnet/Honua.TestKit/AffectedShardsFixtureProbe.cs"]


def select_within_budget(config: dict[str, Any], changed: list[str], descriptor: dict[str, Any]) -> dict[str, Any]:
    uncapped = shard_fixtures.select_offline(config, changed, descriptor=descriptor, cap=len(config["shards"]))
    return selector.apply_time_budget(uncapped, selector.DEFAULT_CAP, budget_module.load_time_budget(config))


def check_budget_bounds_the_selection(config: dict[str, Any]) -> None:
    """No selected shard is over the shard limit, the total fits, and every candidate is accounted for.

    Runs on the real map and on its overflow copy, where the total budget must bind.
    """
    for candidate in (config, overflow_config(config)[0]):
        check_selection_within_budget(candidate)


def check_selection_within_budget(config: dict[str, Any]) -> None:
    budget = budget_module.load_time_budget(config)
    result = select_within_budget(config, TESTKIT_PROBE, shard_fixtures.router(config, TESTKIT_PROBE))
    over_limit = [e["name"] for e in result["selected"] if e["dispatch_rank"] > budget["max_shard_minutes"]]
    if over_limit:
        raise FixtureError(f"the time budget selected shards over {budget['max_shard_minutes']} min: {over_limit}")
    if result["projected_runner_minutes"] > budget["max_total_minutes"]:
        raise FixtureError(f"the time budget selected {result['projected_runner_minutes']} runner-minutes")
    accounted = result["shards"] + [entry["name"] for entry in result["deferred_to_trunk"]]
    if len(accounted) != len(set(accounted)) or len(accounted) != result["candidate_count"]:
        raise FixtureError("selected and deferred shards must partition the candidates")


def overflow_config(config: dict[str, Any]) -> tuple[dict[str, Any], list[dict[str, Any]]]:
    """A copy of the map whose slowest in-budget shards sit at the shard limit, past the total budget."""
    budget = budget_module.load_time_budget(config)
    mutated = copy.deepcopy(config)
    near_limit = sorted(
        (s for s in mutated["shards"] if s["dispatch_rank"] <= budget["max_shard_minutes"]),
        key=lambda shard: -shard["dispatch_rank"],
    )[: selector.DEFAULT_CAP]
    for shard in near_limit:
        shard["dispatch_rank"] = budget["max_shard_minutes"]
    return mutated, near_limit


def check_total_budget_defers_the_overflow(config: dict[str, Any]) -> None:
    budget = budget_module.load_time_budget(config)
    config, near_limit = overflow_config(config)
    if sum(s["dispatch_rank"] for s in near_limit) <= budget["max_total_minutes"]:
        raise FixtureError("the cap's worth of shards at the shard limit fits the total budget; refresh this fixture")
    targeted = {"run_all": False, "reason": "targeted", "shards": [s["name"] for s in near_limit]}
    result = select_within_budget(config, [], targeted)
    if result["projected_runner_minutes"] > budget["max_total_minutes"]:
        raise FixtureError(f"the total budget let {result['projected_runner_minutes']} runner-minutes through")
    if not any(entry["reason"] == "over_total_budget" for entry in result["deferred_to_trunk"]):
        raise FixtureError("a selection past the total budget did not defer the overflow")


def check_source_paths_have_budgeted_owners(config: dict[str, Any]) -> None:
    """A source change must retain a PR owner after the time budget is applied."""
    limit = budget_module.load_time_budget(config)["max_shard_minutes"]
    source_paths = {path for shard in config["shards"] for path in shard["paths"]
                    if path.startswith("src/")}
    fast_paths = {path for shard in config["shards"] if shard["dispatch_rank"] <= limit
                  for path in shard["paths"]}
    missing = sorted(path for path in source_paths
                     if not any(path.startswith(owner) for owner in fast_paths))
    if missing:
        raise FixtureError(f"source paths without a PR owner within {limit} min: {missing}")


def check_source_owner_failure_injection(config: dict[str, Any]) -> None:
    mutated = copy.deepcopy(config)
    path = "src/Honua.Server/Features/Geocoding/"
    owners = [shard for shard in mutated["shards"]
              if any(path.startswith(prefix) for prefix in shard["paths"])]
    assert owners, "The ownership failure injection needs the real Geocoding source path."
    limit = budget_module.load_time_budget(config)["max_shard_minutes"]
    for shard in owners:
        shard["dispatch_rank"] = limit + 1
    try:
        check_source_paths_have_budgeted_owners(mutated)
    except FixtureError as error:
        if path not in str(error):
            raise FixtureError("ownership injection did not identify the uncovered source path") from error
    else:
        raise FixtureError("accepted a source path whose every PR owner is over budget")


def deferred_only_config(config: dict[str, Any]) -> tuple[dict[str, Any], dict[str, Any]]:
    """A copy of the map in which the slowest shard with a uniquely owned prefix is over budget."""
    limit = budget_module.load_time_budget(config)["max_shard_minutes"]
    mutated = copy.deepcopy(config)
    slow = next(
        shard
        for shard in sorted(mutated["shards"], key=lambda s: -s["dispatch_rank"])
        if shard_fixtures.unique_owned_prefix(mutated, shard)
    )
    slow["dispatch_rank"] = max(slow["dispatch_rank"], limit + 1)
    return mutated, slow


def check_all_deferred_selection_skips_offline(config: dict[str, Any]) -> None:
    config, slow = deferred_only_config(config)
    probe = [f"{shard_fixtures.unique_owned_prefix(config, slow)}AffectedShardsFixtureProbe.cs"]
    result = select_within_budget(config, probe, shard_fixtures.router(config, probe))
    if result["shards"] or result["reason"] != budget_module.DEFERRED_SKIP_REASON:
        raise FixtureError(f"selection ran {result['shards']} for a diff owned only by {slow['name']!r}")


def check_all_deferred_selection_through_the_cli(config: dict[str, Any]) -> None:
    """The CLI receipt, step summary and `deferred_to_trunk` output all name the deferred shard."""
    config, slow = deferred_only_config(config)
    probe = f"{shard_fixtures.unique_owned_prefix(config, slow)}AffectedShardsFixtureProbe.cs\n"
    with tempfile.TemporaryDirectory() as directory:
        output = Path(directory) / "github-output"
        mutated = Path(directory) / "ci-shards.json"
        mutated.write_text(json.dumps(config), encoding="utf-8")
        completed = subprocess.run(
            [sys.executable, str(shard_fixtures.SELECTOR), "--changed-files", "-", "--time-budget", "--github-output",
             "--config", str(mutated)],
            input=probe, capture_output=True, text=True, cwd=str(REPO_ROOT),
            env={**os.environ, "GITHUB_OUTPUT": str(output)},
        )
        if completed.returncode != 0:
            raise FixtureError(f"selector exited {completed.returncode}: {completed.stderr[-800:]}")
        outputs = dict(line.split("=", 1) for line in output.read_text(encoding="utf-8").splitlines())
    result = json.loads(completed.stdout)
    deferred = [entry["name"] for entry in result["deferred_to_trunk"]]
    if not result["skip"] or result["reason"] != budget_module.DEFERRED_SKIP_REASON or slow["name"] not in deferred:
        raise FixtureError(f"the CLI did not defer {slow['name']!r}: {result['reason']} {deferred}")
    if json.loads(outputs.get("deferred_to_trunk", "[]")) != deferred:
        raise FixtureError("the deferred_to_trunk step output does not match the receipt")
    if slow["name"] not in completed.stderr:
        raise FixtureError("the step summary does not name the deferred shard")


def run_all_descriptor(config: dict[str, Any]) -> dict[str, Any]:
    return {"run_all": True, "reason": "infrastructure_change", "shards": [s["name"] for s in config["shards"]]}


def check_deferred_names_every_shard_the_pr_does_not_run(result: dict[str, Any]) -> None:
    deferred = {entry["name"]: entry["reason"] for entry in result["deferred_to_trunk"]}
    unrun = set(result["dropped"]) | {name for name in deferred}
    if set(result["shards"]) & unrun:
        raise FixtureError("a shard is both selected and deferred")
    if len(result["shards"]) + len(deferred) != result["candidate_count"]:
        raise FixtureError(f"{result['candidate_count'] - len(result['shards']) - len(deferred)} candidate shards "
                           "are neither run nor named under deferred_to_trunk")
    if any(deferred.get(name) != budget_module.OVER_CAP_REASON for name in result["dropped"]):
        raise FixtureError("a shard the cap dropped is missing from deferred_to_trunk as over_cap")


def check_capped_selection_defers_every_dropped_shard(config: dict[str, Any]) -> None:
    """A run_all answer over the cap names every shard it does not run, with and without the time budget."""
    descriptor = run_all_descriptor(config)
    budgeted = select_within_budget(config, [], descriptor)
    capped = shard_fixtures.select_offline(config, [], descriptor=descriptor, cap=selector.DEFAULT_CAP)
    for result in (budgeted, capped):
        if not result["dropped"]:
            raise FixtureError("a run_all answer dropped no shard past the cap; refresh this fixture")
        check_deferred_names_every_shard_the_pr_does_not_run(result)


def check_uncapped_selection_defers_nothing(config: dict[str, Any]) -> None:
    """A cross-cutting change runs every shard, and a selection under the cap runs all it names."""
    prefixes = config.get(selector.FULL_SHARD_PATHS_KEY) or []
    if not prefixes:
        raise FixtureError("the shard map declares no full_shard_paths; refresh this fixture")
    changed = [f"{prefixes[0]}DeferredToTrunkFixtureProbe.cs"]
    inputs = selector.SelectionInputs(run_all_descriptor(config), None, selector.DEFAULT_CAP,
                                      selector.count_test_class_hits(REPO_ROOT, config, changed))
    full = selector.select_full(config, changed, inputs)
    one = next(s for s in config["shards"] if s["dispatch_rank"] <= budget_module.load_time_budget(config)["max_shard_minutes"])
    targeted = select_within_budget(config, [], {"run_all": False, "reason": "targeted", "shards": [one["name"]]})
    for label, result in (("cross-cutting", full), ("under-cap", targeted)):
        if result["deferred_to_trunk"] or result["dropped"]:
            raise FixtureError(f"an uncapped {label} selection deferred {result['deferred_to_trunk']}")


def check_deferral_failure_injections(config: dict[str, Any]) -> None:
    """Each deferral check rejects the defect it is written for."""
    original_budget = selector.apply_time_budget
    original_result = selector.selection_result
    original_full = selector.select_full

    def forgets_cap_drops(result: dict[str, Any], cap: int, budget: dict[str, float]) -> dict[str, Any]:
        spent = original_budget(result, cap, budget)
        spent["deferred_to_trunk"] = [e for e in spent["deferred_to_trunk"]
                                      if e["reason"] != budget_module.OVER_CAP_REASON]
        return spent

    def forgets_cap_drops_unbudgeted(*args: Any, **kwargs: Any) -> dict[str, Any]:
        result = original_result(*args, **kwargs)
        result["deferred_to_trunk"] = []
        return result

    def defers_a_shard_it_runs(*args: Any, **kwargs: Any) -> dict[str, Any]:
        result = original_full(*args, **kwargs)
        result["deferred_to_trunk"] = [{"name": result["shards"][0], "minutes": 1.0,
                                        "reason": budget_module.OVER_CAP_REASON}]
        return result

    injections = (
        ("apply_time_budget", forgets_cap_drops, check_capped_selection_defers_every_dropped_shard),
        ("selection_result", forgets_cap_drops_unbudgeted, check_capped_selection_defers_every_dropped_shard),
        ("select_full", defers_a_shard_it_runs, check_uncapped_selection_defers_nothing),
    )
    for name, broken, check in injections:
        original = getattr(selector, name)
        setattr(selector, name, broken)
        try:
            check(config)
        except FixtureError:
            continue
        finally:
            setattr(selector, name, original)
        raise FixtureError(f"{check.__name__} accepted {broken.__name__}")


def check_failure_injections(config: dict[str, Any]) -> None:
    original = selector.apply_time_budget

    def ignores_the_budget(result: dict[str, Any], cap: int, budget: dict[str, float]) -> dict[str, Any]:
        return original(result, cap, {field: float("inf") for field in budget})

    selector.apply_time_budget = ignores_the_budget
    try:
        for check in (check_budget_bounds_the_selection, check_total_budget_defers_the_overflow,
                      check_all_deferred_selection_skips_offline):
            try:
                check(config)
            except FixtureError:
                continue
            raise FixtureError(f"{check.__name__} accepted a selection that ignores the time budget")
    finally:
        selector.apply_time_budget = original

    for broken in (None, {"max_shard_minutes": 10}, {"max_shard_minutes": 0, "max_total_minutes": 45},
                   {"max_shard_minutes": True, "max_total_minutes": 45},
                   {"max_shard_minutes": "10", "max_total_minutes": 45}):
        mutated = {key: value for key, value in config.items() if key != budget_module.TIME_BUDGET_KEY}
        if broken is not None:
            mutated[budget_module.TIME_BUDGET_KEY] = broken
        try:
            budget_module.load_time_budget(mutated)
        except budget_module.TimeBudgetError:
            continue
        raise FixtureError(f"the time budget loader accepted {broken!r}")


def main() -> int:
    config = selector.load_config(shard_fixtures.CONFIG_PATH)
    check_source_paths_have_budgeted_owners(config)
    check_source_owner_failure_injection(config)
    check_budget_bounds_the_selection(config)
    check_total_budget_defers_the_overflow(config)
    check_all_deferred_selection_skips_offline(config)
    check_all_deferred_selection_through_the_cli(config)
    check_capped_selection_defers_every_dropped_shard(config)
    check_uncapped_selection_defers_nothing(config)
    check_deferral_failure_injections(config)
    check_failure_injections(config)
    limit = budget_module.load_time_budget(config)["max_shard_minutes"]
    selectable = sum(shard["dispatch_rank"] <= limit for shard in config["shards"])
    print(f"shard-time-budget=ok (selects {selectable} and defers {len(config['shards']) - selectable} "
          f"of {len(config['shards'])} shards)")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except FixtureError as error:
        print(f"::error::validate-shard-time-budget: {error}", file=sys.stderr)
        raise SystemExit(1)
