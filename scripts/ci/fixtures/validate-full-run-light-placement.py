#!/usr/bin/env python3
"""Full-run light share: bounded heartbeat admission and a balanced, fail-safe shard split."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "scripts/ci"))

from shard_time_budget import (  # noqa: E402
    LIGHT_PLACEMENT_KEY,
    TimeBudgetError,
    light_runners,
    load_light_placement,
    measured_test_minutes,
    packed_minutes,
    place_light,
)

SELECT = ROOT / "scripts/ci/select-full-run-light-runners.sh"
SPLIT = ROOT / "scripts/ci/split-full-run-shards.py"
CATALOG = json.loads((ROOT / ".github/ci-shards.json").read_text())
POLICY = {"hosted_parallel": 16, "max_runners": 8, "reserve_idle": 4, "slowdown": 2.0, "target_utilization": 0.7}


def shard(name, rank, budget=30):
    return {"shard_name": name, "dispatch_rank": rank, "test_timeout_minutes": budget, "filter": f"F={name}"}


class LightPlacementTests(unittest.TestCase):
    def test_catalog_policy_matches_the_full_run_matrix_bound(self):
        placement = load_light_placement(CATALOG)
        workflow = (ROOT / ".github/workflows/ci.yml").read_text()
        bound = re.search(r"max-parallel: \$\{\{ inputs\.selective_base && .* \|\| (\d+) \}\}", workflow)
        self.assertEqual(placement["hosted_parallel"], int(bound.group(1)))

    def test_malformed_policy_is_rejected(self):
        for policy in (None, {}, {**POLICY, "max_runners": -1}, {**POLICY, "hosted_parallel": 0},
                       {**POLICY, "reserve_idle": True}, {**POLICY, "slowdown": 0.5}, {**POLICY, "slowdown": "2"}):
            with self.subTest(policy=policy):
                with self.assertRaises(TimeBudgetError):
                    load_light_placement({LIGHT_PLACEMENT_KEY: policy})

    def test_the_reserve_stays_idle_and_the_share_is_capped(self):
        expected = {0: 0, 4: 0, 5: 1, 9: 5, 12: 8, 16: 8}
        for idle, runners in expected.items():
            with self.subTest(idle=idle):
                self.assertEqual(light_runners(POLICY, idle), runners)
        self.assertEqual(light_runners({**POLICY, "max_runners": 0}, 12), 0)

    def test_no_runners_or_a_single_shard_keeps_everything_hosted(self):
        matrix = [shard("a", 5), shard("b", 1)]
        self.assertEqual(place_light(matrix, POLICY, 0), (matrix, []))
        self.assertEqual(place_light(matrix[:1], POLICY, 8), (matrix[:1], []))

    def test_both_pools_drain_at_about_the_same_time(self):
        matrix = [shard(f"s{index}", rank) for index, rank in enumerate([5.0] + [2.0] * 99)]
        hosted, light = place_light(matrix, POLICY, 8)
        hosted_drain = sum(entry["dispatch_rank"] for entry in hosted) / POLICY["hosted_parallel"]
        light_drain = packed_minutes([entry["dispatch_rank"] * POLICY["slowdown"] for entry in light], 8)
        self.assertLessEqual(light_drain, hosted_drain)
        # The gap stays under one more light job plus one hosted job spread over the hosted slots.
        self.assertLess(hosted_drain - light_drain, 2.0 * POLICY["slowdown"] + 2.0 / POLICY["hosted_parallel"])
        self.assertEqual(len(hosted) + len(light), len(matrix))
        self.assertIn(matrix[0], hosted)

    def test_shortest_shards_go_light_and_the_longest_stays_hosted(self):
        matrix = [shard("long", 9), shard("mid", 5), shard("short", 1), shard("tiny", 0.5)]
        hosted, light = place_light(matrix, {**POLICY, "hosted_parallel": 1}, 4)
        self.assertEqual([entry["shard_name"] for entry in light], ["short", "tiny"])
        self.assertEqual([entry["shard_name"] for entry in hosted], ["long", "mid"])

    def test_a_shard_the_slower_pool_would_push_past_its_budget_stays_hosted(self):
        matrix = [shard("long", 9), shard("tight", 1, budget=2), shard("roomy", 1, budget=30)]
        _, light = place_light(matrix, {**POLICY, "hosted_parallel": 1}, 4)
        self.assertEqual([entry["shard_name"] for entry in light], ["roomy"])

    def test_the_budget_check_uses_the_measured_test_run_when_there_is_one(self):
        matrix = [shard("long", 9), shard("measured", 4, budget=8), shard("unmeasured", 4, budget=8)]
        _, light = place_light(matrix, {**POLICY, "hosted_parallel": 1}, 4, {"measured": 1.5})
        self.assertEqual([entry["shard_name"] for entry in light], ["measured"])

    def test_measured_test_minutes_reads_the_catalog_p90(self):
        catalog = {"shards": [{"shard_name": "a", "p90_test_minutes": 1.2}, {"shard_name": "b"},
                              {"shard_name": "c", "p90_test_minutes": True}]}
        self.assertEqual(measured_test_minutes(catalog), {"a": 1.2})

    def test_almost_every_catalog_shard_fits_its_test_budget_on_a_light_runner(self):
        placement = load_light_placement(CATALOG)
        measured = measured_test_minutes(CATALOG)
        ranked = [entry for entry in CATALOG["shards"] if entry.get("dispatch_rank")]
        fitting = [entry for entry in ranked
                   if measured.get(entry["shard_name"], entry["dispatch_rank"]) * placement["slowdown"]
                   <= entry["test_timeout_minutes"] * placement["target_utilization"]]
        self.assertGreaterEqual(len(fitting) / len(ranked), 0.95)

    def test_light_estimate_packs_whole_jobs_onto_runners(self):
        self.assertEqual(packed_minutes([6, 6, 6], 2), 12)
        self.assertEqual(packed_minutes([], 2), 0)
        matrix = [shard("long", 10)] + [shard(f"s{index}", 3) for index in range(5)]
        hosted, light = place_light(matrix, {**POLICY, "hosted_parallel": 16}, 2)
        self.assertLessEqual(packed_minutes([entry["dispatch_rank"] * 2.0 for entry in light], 2), 10)
        self.assertEqual(len(light), 2)

    def test_unranked_shards_stay_hosted(self):
        matrix = [shard("long", 9), {"shard_name": "new", "test_timeout_minutes": 30}]
        self.assertEqual(place_light(matrix, {**POLICY, "hosted_parallel": 1}, 4)[1], [])

    def test_the_catalog_sends_a_minority_share_with_twelve_idle_runners(self):
        matrix = [shard(entry["shard_name"], entry["dispatch_rank"], entry["test_timeout_minutes"])
                  for entry in CATALOG["shards"]]
        placement = load_light_placement(CATALOG)
        runners = light_runners(placement, 12)
        hosted, light = place_light(matrix, placement, runners, measured_test_minutes(CATALOG))
        light_minutes = sum(entry["dispatch_rank"] for entry in light)
        total = sum(entry["dispatch_rank"] for entry in matrix)
        self.assertGreater(light_minutes, 0)
        self.assertLess(light_minutes, total / 2)
        self.assertEqual(len(hosted) + len(light), len(matrix))


class SplitOutputTests(unittest.TestCase):
    def run_split(self, idle):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            matrix = [shard(f"s{index}", rank) for index, rank in enumerate([5.0] + [2.0] * 40)]
            (path / "matrix.json").write_text(json.dumps(matrix))
            env = {**os.environ, "GITHUB_OUTPUT": str(path / "output")}
            env.pop("GITHUB_STEP_SUMMARY", None)
            subprocess.run([sys.executable, str(SPLIT), "--catalog", str(ROOT / ".github/ci-shards.json"),
                            "--matrix-file", str(path / "matrix.json"), "--idle", str(idle)],
                           env=env, check=True, capture_output=True, text=True)
            outputs = dict(line.split("=", 1) for line in (path / "output").read_text().splitlines())
            return matrix, outputs

    def test_outputs_cover_the_selection_once_without_test_filters(self):
        matrix, outputs = self.run_split(12)
        plan = json.loads(outputs["plan"])
        hosted, light = plan["hosted"], plan["light"]
        self.assertTrue(light)
        self.assertEqual(sorted(entry["shard_name"] for entry in hosted + light),
                         sorted(entry["shard_name"] for entry in matrix))
        self.assertFalse(any("filter" in entry for entry in hosted + light))
        self.assertEqual(set(outputs), {"plan"})
        self.assertEqual(plan["max_parallel"], min(8, len(light)))

    def test_no_idle_runners_keep_every_shard_hosted(self):
        matrix, outputs = self.run_split(0)
        plan = json.loads(outputs["plan"])
        self.assertEqual(plan["light"], [])
        self.assertEqual(len(plan["hosted"]), len(matrix))
        self.assertEqual(plan["max_parallel"], 1)


class LightAdmissionTests(unittest.TestCase):
    def idle(self, **options):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            heartbeat = options.get("heartbeat", {
                "instance": options.get("instance", "i-123abc"), "at": int(time.time()) - options.get("age", 0),
                "idle": options.get("idle", 12), "heavy": {"version": 1, "idle": 0}})
            (path / "heartbeat").write_text(heartbeat if isinstance(heartbeat, str) else json.dumps(heartbeat))
            (path / "aws").write_text("""#!/usr/bin/env bash
printf '%s\\n' "$*" >> "$MOCK_DIR/calls"
[[ "$AWS_MAX_ATTEMPTS" == 1 && "$AWS_EC2_METADATA_DISABLED" == true ]] || exit 9
case "$*" in
  *describe-auto-scaling-groups*honua-light-runners*) [[ "$MOCK_ERROR" != host ]] || exit 1; echo i-123abc;;
  *get-parameter*/honua-light-runners/heartbeat*) [[ "$MOCK_ERROR" != heartbeat ]] || exit 1; cat "$MOCK_DIR/heartbeat";;
  *) exit 8;;
esac
""")
            (path / "aws").chmod(0o755)
            env = {**os.environ, "PATH": f"{directory}:{os.environ['PATH']}", "MOCK_DIR": directory,
                   "MOCK_ERROR": options.get("error", "")}
            env.pop("AWS_ACCESS_KEY_ID", None)
            if options.get("credential", True):
                env["AWS_ACCESS_KEY_ID"] = "fixture"
            result = subprocess.run(["bash", str(SELECT)], env=env, capture_output=True, text=True, check=True)
            calls = (path / "calls").read_text() if (path / "calls").exists() else ""
            self.assertNotIn("set-desired-capacity", calls)
            self.assertIn("Light pool:", result.stderr)
            return int(result.stdout.strip()), calls

    def test_fresh_heartbeat_reports_its_idle_runners(self):
        for idle in (0, 5, 12):
            with self.subTest(idle=idle):
                self.assertEqual(self.idle(idle=idle)[0], idle)

    def test_integral_float_idle_count_prints_an_integer(self):
        self.assertEqual(self.idle(idle=6.0)[0], 6)

    def test_any_doubt_reports_no_idle_runners(self):
        cases = ({"credential": False}, {"error": "host"}, {"error": "heartbeat"}, {"age": 100}, {"age": -100},
                 {"instance": "i-old"}, {"idle": 17}, {"idle": 2.5}, {"idle": "12"}, {"heartbeat": "not json"},
                 {"heartbeat": '{"instance":"i-123abc"}\n{"instance":"i-123abc"}'})
        for options in cases:
            with self.subTest(options=options):
                self.assertEqual(self.idle(**options)[0], 0)

    def test_absent_credential_never_queries_aws(self):
        self.assertEqual(self.idle(credential=False)[1], "")


if __name__ == "__main__":
    unittest.main()
