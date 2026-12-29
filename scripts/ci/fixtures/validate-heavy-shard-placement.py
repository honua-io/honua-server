#!/usr/bin/env python3
"""Offline fixtures for PR Gate build-host shard placement, against the real shard map.

Every PR Gate shard runs on the build host whenever it is online (falling back to
hosted runners only for forks or an offline host). Within each producer lane,
<= 8 shards stay 100% on heavy (local handoff, $0 hosted cost) and > 8 shards
split 80/20 across overflow and heavy so both pools drain together. Each check
has a failure injection.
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


def lane(ranks: list[float | None], csproj: str = SERVER, prefix: str = "s") -> list[dict]:
    return [{"shard_name": f"{prefix}{index}", "csproj": csproj, "dispatch_rank": rank}
            for index, rank in enumerate(ranks)]


def heavy_names(entries: list[dict]) -> list[str]:
    return [entry["shard_name"] for entry in entries if entry["heavy"]]


def pool_names(entries: list[dict]) -> list[str]:
    return [entry["runner_pool"] for entry in entries]


class HeavyPlacementTests(unittest.TestCase):
    def test_every_shard_in_the_lane_goes_to_the_build_host(self):
        for ranks in ([8.0, 5.0, 4.0, 3.0, 2.0], [5.0], [6.0, 6.0], [8.0, None, 0.0, 2.0]):
            placed = budget_module.place_heavy(lane(ranks), 1.83)
            self.assertEqual(heavy_names(placed), [f"s{i}" for i in range(len(ranks))])

    def test_small_lanes_stay_heavy_and_large_lanes_split_eighty_twenty(self):
        for size in (1, 2, 5, 8):
            self.assertEqual(
                pool_names(budget_module.place_heavy(lane([float(size - i) for i in range(size)]), 1.83)),
                ["heavy"] * size,
            )
        self.assertEqual(
            pool_names(budget_module.place_heavy(lane([float(10 - i) for i in range(10)]), 1.83)),
            ["overflow", "overflow", "overflow", "overflow", "heavy"] * 2,
        )
        twenty = budget_module.place_heavy(lane([float(20 - i) for i in range(20)]), 1.83)
        self.assertEqual(pool_names(twenty).count("overflow"), 16)
        self.assertEqual(pool_names(twenty).count("heavy"), 4)

    def test_duplicate_names_keep_their_own_marks(self):
        include = lane([9.0, 2.0]) + lane([2.0], OTHER, "o")
        include[1]["shard_name"] = include[2]["shard_name"] = "same"
        placed = selector.place_heavy_shards(include, 1.83)
        self.assertEqual([entry["heavy"] for entry in placed], [True, True, True])
        self.assertEqual(pool_names(placed), ["heavy", "heavy", "heavy"])

    def test_each_producer_lane_is_placed_on_its_own(self):
        include = lane([9.0, 2.0]) + lane([4.0, 2.0], OTHER, "o")
        placed = selector.place_heavy_shards(include, 1.83)
        self.assertEqual([entry["shard_name"] for entry in placed], [entry["shard_name"] for entry in include])
        self.assertEqual(heavy_names(placed), ["s0", "s1", "o0", "o1"])
        self.assertEqual(pool_names(placed), ["heavy", "heavy", "heavy", "heavy"])

    def test_real_map_routes_every_shard_in_every_lane_with_balanced_pools(self):
        config = selector.load_config(shard_fixtures.CONFIG_PATH)
        slowdown = budget_module.load_heavy_slowdown(config)
        everything = {"run_all": True, "reason": "infrastructure_change",
                      "shards": [shard["name"] for shard in config["shards"]]}
        result = shard_fixtures.select_offline(config, [PROBE], descriptor=everything, cap=len(config["shards"]))
        placed = selector.place_heavy_shards(selector.matrix_include(result, config), slowdown)
        for group in selector.partition_producer_matrices(placed):
            if not group:
                continue
            self.assertTrue(all(entry["heavy"] for entry in group))
            pools = pool_names(group)
            self.assertTrue(set(pools) <= {"overflow", "heavy"})
            if len(group) > 8:
                overflow_share = pools.count("overflow") / len(group)
                self.assertGreaterEqual(overflow_share, 0.75)
                self.assertLessEqual(overflow_share, 0.85)
            else:
                self.assertEqual(pools, ["heavy"] * len(group))

    def test_slowdown_loader_rejects_a_missing_or_invalid_policy(self):
        config = selector.load_config(shard_fixtures.CONFIG_PATH)
        self.assertGreater(budget_module.load_heavy_slowdown(config), 1.0)
        for broken in (None, {}, {"heavy_slowdown": 0.5}, {"heavy_slowdown": 1}, {"heavy_slowdown": True}, {"heavy_slowdown": "1.8"}):
            mutated = copy.deepcopy(config)
            mutated.pop(budget_module.HEAVY_PLACEMENT_KEY)
            if broken is not None:
                mutated[budget_module.HEAVY_PLACEMENT_KEY] = broken
            with self.subTest(broken=broken), self.assertRaises(budget_module.TimeBudgetError):
                budget_module.load_heavy_slowdown(mutated)


class FailureInjectionTests(unittest.TestCase):
    def test_half_lane_exile_is_rejected(self):
        original = budget_module.place_heavy

        def half_only(group, _slowdown):
            return [{**entry, "heavy": index % 2 == 1, "runner_pool": "heavy"} for index, entry in enumerate(group)]

        budget_module.place_heavy = half_only
        try:
            result = unittest.TestResult()
            HeavyPlacementTests("test_every_shard_in_the_lane_goes_to_the_build_host").run(result)
            HeavyPlacementTests("test_small_lanes_stay_heavy_and_large_lanes_split_eighty_twenty").run(result)
            self.assertEqual(len(result.failures), 2)
        finally:
            budget_module.place_heavy = original


if __name__ == "__main__":
    sys.exit(0 if unittest.main(exit=False).result.wasSuccessful() else 1)
