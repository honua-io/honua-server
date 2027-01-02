#!/usr/bin/env python3
"""Offline fixtures for PR Gate build-host shard placement, against the real shard map.

A PR Gate shard runs on the build host whenever it is online and the shard's p90
test run there fits its time limit; other shards, forks and runs with an offline
host use hosted runners. Of the shards that fit, lanes of <= 8 stay 100% on heavy
(local handoff, $0 hosted cost) and lanes of > 8 split 80/20 across overflow and
heavy so both pools drain together. Each check has a failure injection.
"""

from __future__ import annotations

import copy
import importlib.util
import sys
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location(
    "validate_affected_shards", REPO_ROOT / "scripts/ci/fixtures/validate-affected-shards.py"
)
shard_fixtures = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(shard_fixtures)
selector = shard_fixtures.selector
budget_module = selector.time_budget
SERVER = selector.DEFAULT_TEST_PROJECT
PROBE = "tests/dotnet/Honua.TestKit/AffectedShardsFixtureProbe.cs"
OTHER = "tests/dotnet/Honua.Protocols.OgcApi.Tests/Honua.Protocols.OgcApi.Tests.csproj"
SLOW_ON_HEAVY = "Caching File Storage Styling and Infrastructure 2"


def placement(heavy: dict[str, float] | None = None, full_run: dict[str, float] | None = None) -> dict:
    return {"unmeasured_slowdown": 2.0, "target_utilization": 0.7,
            "heavy_test_minutes": heavy or {}, "test_minutes": full_run or {}}


def budgeted(entries: list[dict], minutes: float) -> list[dict]:
    return [{**entry, "test_timeout_minutes": minutes} for entry in entries]


def lane(ranks: list[float | None], csproj: str = SERVER, prefix: str = "s") -> list[dict]:
    return [{"shard_name": f"{prefix}{index}", "csproj": csproj, "dispatch_rank": rank}
            for index, rank in enumerate(ranks)]


def heavy_names(entries: list[dict]) -> list[str]:
    return [entry["shard_name"] for entry in entries if entry["heavy"]]


def pool_names(entries: list[dict]) -> list[str]:
    return [entry["runner_pool"] for entry in entries]


class HeavyPlacementTests(unittest.TestCase):
    def test_every_shard_that_fits_goes_to_the_build_host(self):
        for ranks in ([8.0, 5.0, 4.0, 3.0, 2.0], [5.0], [6.0, 6.0], [8.0, None, 0.0, 2.0]):
            placed = budget_module.place_heavy(lane(ranks), placement())
            self.assertEqual(heavy_names(placed), [f"s{i}" for i in range(len(ranks))])

    def test_small_lanes_stay_heavy_and_large_lanes_split_eighty_twenty(self):
        for size in (1, 2, 5, 8):
            self.assertEqual(
                pool_names(budget_module.place_heavy(lane([float(size - i) for i in range(size)]), placement())),
                ["heavy"] * size,
            )
        self.assertEqual(
            pool_names(budget_module.place_heavy(lane([float(10 - i) for i in range(10)]), placement())),
            ["overflow", "overflow", "overflow", "overflow", "heavy"] * 2,
        )
        twenty = budget_module.place_heavy(lane([float(20 - i) for i in range(20)]), placement())
        self.assertEqual(pool_names(twenty).count("overflow"), 16)
        self.assertEqual(pool_names(twenty).count("heavy"), 4)

    def test_duplicate_names_keep_their_own_marks(self):
        include = lane([9.0, 2.0]) + lane([2.0], OTHER, "o")
        include[1]["shard_name"] = include[2]["shard_name"] = "same"
        placed = selector.place_heavy_shards(include, placement())
        self.assertEqual([entry["heavy"] for entry in placed], [True, True, True])
        self.assertEqual(pool_names(placed), ["heavy", "heavy", "heavy"])

    def test_each_producer_lane_is_placed_on_its_own(self):
        include = lane([9.0, 2.0]) + lane([4.0, 2.0], OTHER, "o")
        placed = selector.place_heavy_shards(include, placement())
        self.assertEqual([entry["shard_name"] for entry in placed], [entry["shard_name"] for entry in include])
        self.assertEqual(heavy_names(placed), ["s0", "s1", "o0", "o1"])
        self.assertEqual(pool_names(placed), ["heavy", "heavy", "heavy", "heavy"])

    def test_real_map_routes_every_fitting_shard_with_balanced_pools(self):
        config = selector.load_config(shard_fixtures.CONFIG_PATH)
        policy = budget_module.load_heavy_placement(config)
        everything = {"run_all": True, "reason": "infrastructure_change",
                      "shards": [shard["name"] for shard in config["shards"]]}
        result = shard_fixtures.select_offline(config, [PROBE], descriptor=everything, cap=len(config["shards"]))
        placed = selector.place_heavy_shards(selector.matrix_include(result, config), policy)
        for group in selector.partition_producer_matrices(placed):
            if not group:
                continue
            self.assertEqual([budget_module.fits_heavy(entry, policy) for entry in group],
                             [entry["heavy"] for entry in group])
            group = [entry for entry in group if entry["heavy"]]
            pools = pool_names(group)
            self.assertTrue(set(pools) <= {"overflow", "heavy"})
            if len(group) > 8:
                overflow_share = pools.count("overflow") / len(group)
                self.assertGreaterEqual(overflow_share, 0.75)
                self.assertLessEqual(overflow_share, 0.85)
            else:
                self.assertEqual(pools, ["heavy"] * len(group))

    def test_a_shard_whose_measured_heavy_run_passes_its_budget_stays_hosted(self):
        entries = budgeted(lane([5.0, 3.0, 2.0]), 8)
        placed = budget_module.place_heavy(entries, placement({"s0": 8.1, "s1": 5.7, "s2": 5.6}))
        self.assertEqual([False, False, True], [entry["heavy"] for entry in placed])
        self.assertEqual(["hosted", "hosted", "heavy"], pool_names(placed))

    def test_an_unmeasured_shard_is_estimated_from_its_full_run_or_rank(self):
        entries = budgeted(lane([9.0, 1.0, 3.0]), 8)
        placed = budget_module.place_heavy(entries, placement(full_run={"s0": 1.0, "s1": 4.0}))
        self.assertEqual(["s0"], heavy_names(placed))

    def test_a_heavy_measurement_wins_over_the_estimate(self):
        entries = budgeted(lane([9.0]), 8)
        self.assertEqual(["s0"], heavy_names(budget_module.place_heavy(entries, placement({"s0": 1.0}))))

    def test_hosted_shards_do_not_count_towards_the_overflow_split(self):
        entries = budgeted(lane([float(20 - index) for index in range(10)]), 8)
        measured = {f"s{index}": 8.0 if index < 2 else 1.0 for index in range(10)}
        self.assertEqual(["hosted"] * 2 + ["heavy"] * 8,
                         pool_names(budget_module.place_heavy(entries, placement(measured))))

    def test_real_map_keeps_the_shard_that_times_out_on_the_build_host_hosted(self):
        config = selector.load_config(shard_fixtures.CONFIG_PATH)
        placed = selector.place_heavy_shards(
            selector.matrix_include({"shards": [SLOW_ON_HEAVY, "WFS 9"]}, config),
            budget_module.load_heavy_placement(config))
        self.assertEqual({SLOW_ON_HEAVY: False, "WFS 9": True},
                         {entry["shard_name"]: entry["heavy"] for entry in placed})

    def test_real_map_measures_only_shards_it_declares(self):
        config = selector.load_config(shard_fixtures.CONFIG_PATH)
        measured = budget_module.load_heavy_placement(config)["heavy_test_minutes"]
        self.assertEqual(set(), set(measured) - {shard["shard_name"] for shard in config["shards"]})

    def test_placement_loader_rejects_a_missing_or_invalid_policy(self):
        config = selector.load_config(shard_fixtures.CONFIG_PATH)
        valid = {"unmeasured_slowdown": 1.5, "p90_test_minutes": {}}
        config[budget_module.HEAVY_PLACEMENT_KEY] = valid
        budget_module.load_heavy_placement(config)
        for broken in (None, {}, {**valid, "unmeasured_slowdown": 0.5}, {**valid, "unmeasured_slowdown": 1},
                       {**valid, "unmeasured_slowdown": True}, {**valid, "unmeasured_slowdown": "1.8"},
                       {"unmeasured_slowdown": 1.5}, {**valid, "p90_test_minutes": {"s0": 0}},
                       {**valid, "p90_test_minutes": {"s0": True}}):
            mutated = copy.deepcopy(config)
            mutated[budget_module.HEAVY_PLACEMENT_KEY] = broken
            with self.subTest(broken=broken), self.assertRaises(budget_module.TimeBudgetError):
                budget_module.load_heavy_placement(mutated)


class FailureInjectionTests(unittest.TestCase):
    def test_half_lane_exile_is_rejected(self):
        original = budget_module.place_heavy

        def half_only(group, _placement):
            return [{**entry, "heavy": index % 2 == 1, "runner_pool": "heavy"} for index, entry in enumerate(group)]

        budget_module.place_heavy = half_only
        try:
            result = unittest.TestResult()
            HeavyPlacementTests("test_every_shard_that_fits_goes_to_the_build_host").run(result)
            HeavyPlacementTests("test_small_lanes_stay_heavy_and_large_lanes_split_eighty_twenty").run(result)
            self.assertEqual(len(result.failures), 2)
        finally:
            budget_module.place_heavy = original


if __name__ == "__main__":
    sys.exit(0 if unittest.main(exit=False).result.wasSuccessful() else 1)
