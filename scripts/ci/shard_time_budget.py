"""PR Gate time budget for the affected-shard selection.

A shard slower than `max_shard_minutes` would set the gate's wall clock on its own, and a selection
past `max_total_minutes` holds more runners than one pull request may. Both, like the shards past the
cap, are named under `deferred_to_trunk` for the trunk runs after merge.
"""

from __future__ import annotations

from typing import Any, Sequence

TIME_BUDGET_KEY = "pr_time_budget"
DEFERRED_SKIP_REASON = "affected_shards_deferred_to_trunk"
OVER_CAP_REASON = "over_cap"
BUDGET_FIELDS = ("max_shard_minutes", "max_total_minutes")
HEAVY_PLACEMENT_KEY = "pr_heavy_placement"


class TimeBudgetError(ValueError):
    """The shard map's time budget is missing or malformed."""


def load_time_budget(config: dict[str, Any]) -> dict[str, float]:
    policy = config.get(TIME_BUDGET_KEY)
    if not isinstance(policy, dict):
        raise TimeBudgetError(f"the shard map declares no {TIME_BUDGET_KEY}")
    budget = {}
    for field in BUDGET_FIELDS:
        value = policy.get(field)
        if isinstance(value, bool) or not isinstance(value, (int, float)) or value <= 0:
            raise TimeBudgetError(f"{TIME_BUDGET_KEY}.{field} must be a positive number")
        budget[field] = float(value)
    return budget


def projected_minutes(selected: Sequence[dict[str, Any]]) -> dict[str, float]:
    """Runner-minute and wall-clock estimates for a parallel fan-out sized by `dispatch_rank`."""
    return {
        "projected_runner_minutes": round(sum(entry["dispatch_rank"] for entry in selected), 1),
        "projected_wall_clock_minutes": round(
            max((entry["dispatch_rank"] for entry in selected), default=0.0), 1
        ),
    }


def apply_time_budget(result: dict[str, Any], cap: int, budget: dict[str, float]) -> dict[str, Any]:
    """Re-spend an uncapped ranking against the cap and the budget, in ranking order.

    Run-all pins are selected outside both: they neither use a cap slot nor spend total minutes.
    """
    pinned = [entry for entry in result["selected"] if entry.get("run_all_pinned")]
    selected: list[dict[str, Any]] = []
    dropped: list[str] = []
    deferred: list[dict[str, Any]] = []
    for entry in result["selected"]:
        if entry.get("run_all_pinned"):
            continue
        verdict = placement(entry["dispatch_rank"], selected, cap, budget)
        if verdict == "selected":
            selected.append(entry)
        else:
            if verdict == OVER_CAP_REASON:
                dropped.append(entry["name"])
            deferred.append(deferred_entry(entry, verdict))
    selected = selected + pinned
    spent = {
        **result,
        **projected_minutes(selected),
        "cap": cap,
        "selected": selected,
        "shards": [entry["name"] for entry in selected],
        "dropped": dropped + result["dropped"],
        "time_budget": budget,
        "deferred_to_trunk": deferred,
    }
    if not selected and deferred:
        spent["skip"] = True
        spent["reason"] = DEFERRED_SKIP_REASON
    return spent


def deferred_entry(entry: dict[str, Any], reason: str) -> dict[str, Any]:
    return {"name": entry["name"], "minutes": entry["dispatch_rank"], "reason": reason}


def placement(minutes: float, selected: Sequence[dict[str, Any]], cap: int, budget: dict[str, float]) -> str:
    if minutes > budget["max_shard_minutes"]:
        return "over_shard_budget"
    if len(selected) >= cap:
        return OVER_CAP_REASON
    if sum(entry["dispatch_rank"] for entry in selected) + minutes > budget["max_total_minutes"]:
        return "over_total_budget"
    return "selected"


def deferred_summary(result: dict[str, Any]) -> list[str]:
    budget = result.get("time_budget") or {}
    limits = (
        f" (cap `{result.get('cap')}` shards, shard <= `{budget.get('max_shard_minutes')}` min, "
        f"selection <= `{budget.get('max_total_minutes')}` runner-minutes)"
        if budget else f" (cap `{result.get('cap')}` shards)"
    )
    lines = [
        f"Deferred to the trunk runs after merge{limits}:",
        "",
        "| Shard | Measured minutes | Reason |",
        "|---|---:|---|",
    ]
    lines += [
        f"| {entry['name']} | {entry['minutes']} | `{entry['reason']}` |"
        for entry in result["deferred_to_trunk"]
    ]
    return lines


def load_heavy_slowdown(config: dict[str, Any]) -> float:
    policy = config.get(HEAVY_PLACEMENT_KEY)
    value = policy.get("heavy_slowdown") if isinstance(policy, dict) else None
    if isinstance(value, bool) or not isinstance(value, (int, float)) or value <= 1:
        raise TimeBudgetError(f"{HEAVY_PLACEMENT_KEY}.heavy_slowdown must be a number greater than 1")
    return float(value)


OVERFLOW_POOL_NAME = "overflow"
HEAVY_POOL_NAME = "heavy"
OVERFLOW_LANE_THRESHOLD = 8


def shard_runner_pool(index: int, lane_size: int = 0) -> str:
    """Keep lanes <= 8 shards 100% on heavy; split lanes > 8 shards 80/20 overflow/heavy.

    Normal/capped PRs utilize the EC2 build host 100% with local artifact handoff
    ($0 hosted cost). Large/full-matrix lanes route indices 0..3 of every 5
    longest-first shards to overflow and index 4 to heavy so all 8 EC2 heavy
    runners stay saturated while ubuntu-latest drains the overflow. When the
    overflow pool variable is unset, workflows fall through cleanly to heavy.
    """
    if lane_size <= OVERFLOW_LANE_THRESHOLD:
        return HEAVY_POOL_NAME
    return HEAVY_POOL_NAME if index % 5 == 4 else OVERFLOW_POOL_NAME


def place_heavy(lane: Sequence[dict[str, Any]], slowdown: float) -> list[dict[str, Any]]:
    """Route <= 8-shard lanes 100% to heavy and > 8-shard lanes 80/20 overflow/heavy.

    `slowdown` is retained for signature compatibility with config validation and callers.
    Every shard uses the build host when online, falling back to hosted runners only
    for forks or an offline host.
    """
    _ = slowdown
    lane_size = len(lane)
    return [
        {**entry, "heavy": True, "runner_pool": shard_runner_pool(index, lane_size)}
        for index, entry in enumerate(lane)
    ]


LIGHT_PLACEMENT_KEY = "full_run_light_placement"
LIGHT_COUNT_FIELDS = ("hosted_parallel", "max_runners", "reserve_idle")


def load_light_placement(config: dict[str, Any]) -> dict[str, Any]:
    policy = config.get(LIGHT_PLACEMENT_KEY)
    if not isinstance(policy, dict):
        raise TimeBudgetError(f"the shard map declares no {LIGHT_PLACEMENT_KEY}")
    placement = {}
    for field in LIGHT_COUNT_FIELDS:
        value = policy.get(field)
        if isinstance(value, bool) or not isinstance(value, int) or value < (1 if field == "hosted_parallel" else 0):
            raise TimeBudgetError(f"{LIGHT_PLACEMENT_KEY}.{field} must be a non-negative integer")
        placement[field] = value
    slowdown = policy.get("slowdown")
    if isinstance(slowdown, bool) or not isinstance(slowdown, (int, float)) or slowdown < 1:
        raise TimeBudgetError(f"{LIGHT_PLACEMENT_KEY}.slowdown must be a number of at least 1")
    placement["slowdown"] = float(slowdown)
    budget = config.get("shard_budget_policy")
    target = budget.get("target_utilization") if isinstance(budget, dict) else None
    if isinstance(target, bool) or not isinstance(target, (int, float)) or not 0 < target <= 1:
        raise TimeBudgetError("shard_budget_policy.target_utilization must be a number in (0, 1]")
    placement["target_utilization"] = float(target)
    placement["test_minutes"] = measured_test_minutes(config)
    return placement


def light_runners(placement: dict[str, Any], idle: int) -> int:
    """Idle light runners a full run may hold: the reserve stays free, at most max_runners."""
    return max(0, min(int(placement["max_runners"]), idle - int(placement["reserve_idle"])))


def packed_minutes(durations: Sequence[float], runners: int) -> float:
    """Wall clock of jobs started longest first, each on the runner that frees up first."""
    loads = [0.0] * runners
    for duration in sorted(durations, reverse=True):
        loads[loads.index(min(loads))] += duration
    return max(loads)


def measured_test_minutes(catalog: dict[str, Any]) -> dict[str, float]:
    """Each shard's measured p90 test-run minutes from the shard map, by shard name."""
    return {
        shard["shard_name"]: float(shard["p90_test_minutes"])
        for shard in catalog.get("shards", [])
        if isinstance(shard.get("p90_test_minutes"), (int, float)) and not isinstance(shard["p90_test_minutes"], bool)
    }


def place_light(
    matrix: Sequence[dict[str, Any]], placement: dict[str, Any], runners: int
) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """Split a full-run matrix into (hosted, light) so both pools drain at about the same time.

    Shortest shards go light first, while the light estimate (the slowed ranks packed longest first
    onto the runners) stays within the hosted estimate (the remaining ranks spread over
    hosted_parallel, never below the longest shard).
    The longest shard stays hosted, and so does a shard whose slowed test run would pass its test
    budget's target utilization. The test budget caps the test run alone, so the check uses the
    shard's measured p90 test minutes (placement["test_minutes"]), or its whole-job rank when it has
    no measurement.
    """
    test_minutes = placement.get("test_minutes", {})
    ranks = [entry.get("dispatch_rank") or 0.0 for entry in matrix]
    if runners < 1 or len(matrix) <= 1:
        return list(matrix), []
    slowdown = placement["slowdown"]
    longest = max(range(len(ranks)), key=ranks.__getitem__)
    hosted_total = sum(ranks)
    chosen: list[int] = []
    for rank, index in sorted((rank, index) for index, rank in enumerate(ranks) if index != longest and rank > 0):
        test_run = test_minutes.get(matrix[index].get("shard_name"), rank)
        if test_run * slowdown > (matrix[index].get("test_timeout_minutes") or 0) * placement["target_utilization"]:
            continue
        light_drain = packed_minutes([ranks[i] * slowdown for i in chosen + [index]], runners)
        hosted_drain = max((hosted_total - rank) / placement["hosted_parallel"], ranks[longest])
        if light_drain > hosted_drain:
            break
        chosen.append(index)
        hosted_total -= rank
    hosted = [entry for index, entry in enumerate(matrix) if index not in chosen]
    light = [entry for index, entry in enumerate(matrix) if index in chosen]
    return hosted, light
