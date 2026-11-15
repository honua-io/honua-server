#!/usr/bin/env python3
"""Conserve selections and execution policies for full-run capacity cuts."""
import copy
import importlib.util
import json
import math
from pathlib import Path

from shard_capacity_partition import PartitionSource, check_measured_ranks, check_method_partition, expected_rank

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("coverage", ROOT / "scripts/ci/check-server-test-shard-coverage.py")
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)
CONFIG = json.loads((ROOT / ".github/ci-shards.json").read_text())
CONTRACTS = json.loads((ROOT / "scripts/ci/fixtures/full-run-capacity-contracts.json").read_text())
CLASSES = MODULE.enumerate_test_classes()


def verify(original, children, estimates):
    original = {**original, "csproj": original.get("csproj", "")}
    children = [{**child, "csproj": child.get("csproj", "")} for child in children]
    selected = check_method_partition(PartitionSource(MODULE, CLASSES), original, children)
    parent = MODULE._FilterParser(original["filter"]).parse()
    parsed = [MODULE._FilterParser(child["filter"]).parse() for child in children]
    project = original["csproj"] or MODULE.DEFAULT_CSPROJ
    for entry in CLASSES.values():
        if entry["csproj"] != project:
            continue
        for method in entry["methods"] | {"FutureRegressionTest"}:
            name = entry["fqn"] + "." + method
            assert sum(MODULE._eval(expression, name) for expression in parsed) == int(MODULE._eval(parent, name)), name
    # A child keeps its parent's rank until a full run measures it (fixtures/measured-dispatch-ranks.json);
    # a contract may instead record an estimate from the parent's TRX. Estimates may not shrink the parent's cost.
    assert set(estimates) <= {child["name"] for child in children}, "Estimated rank for a foreign shard."
    assert not estimates or sum(estimates.values()) >= original["dispatch_rank"], "Estimates shrink the parent."
    for child in children:
        expected = expected_rank(child["name"], original["dispatch_rank"], estimates)
        assert child["dispatch_rank"] == expected, f"Dispatch rank differs from its measurement: {child['name']}"
    return selected


MUTATIONS = ("lost", "duplicate", "foreign", "budget", "trigger", "report", "odata", "rank")

for contract in CONTRACTS:
    original = contract["originalShard"]
    names = contract["children"]
    children = [next(shard for shard in CONFIG["shards"] if shard["name"] == name) for name in names]
    evidence = contract.get("estimatedRanks", {})
    estimates = evidence.get("ranks", {})
    if "assignedSpanMinutes" in evidence:
        assert evidence["sourceRun"] > 0 and evidence["artifact"]
        assert set(evidence["assignedSpanMinutes"]) == set(names) == set(estimates)
        for name, span in evidence["assignedSpanMinutes"].items():
            # Stored intervals are rounded to micro-minutes; allow only that rounding error.
            estimate = evidence["parentJobOverheadMinutes"] + span + evidence["headroomMinutes"]
            assert abs(estimates[name] - math.ceil((estimate - 0.000002) * 10) / 10) < 0.001

    selected = verify(original, children, estimates)
    for mutation in MUTATIONS:
        broken = copy.deepcopy(children)
        if mutation == "lost":
            broken[0]["filter"] += "&FullyQualifiedName!=" + min(selected[0])
        elif mutation == "duplicate":
            broken[1]["filter"] = original["filter"]
        elif mutation == "foreign":
            broken[0]["filter"] += "|FullyQualifiedName~Honua.Server.Tests."
        elif mutation == "budget":
            broken[0]["test_timeout_minutes"] += 1
        elif mutation == "trigger":
            broken[0]["paths"] = broken[0]["paths"][1:]
        elif mutation == "rank":
            broken[0]["dispatch_rank"] += 1
        else:
            field = "upload_operator_eval_report" if mutation == "report" else "upload_odata_evidence"
            for child in broken:
                child[field] = True
        try:
            verify(original, broken, estimates)
        except AssertionError:
            continue
        raise AssertionError(f"Accepted {mutation}: {original['name']}")
    assert not any(shard["name"] == original["name"] for shard in CONFIG["shards"])
    for partition in CONFIG["shard_partitions"]:
        assert original["name"] not in partition["children"]
        if set(names) & set(partition["children"]):
            assert set(names) <= set(partition["children"])
    for override in CONFIG["targeted_override_prefixes"]:
        assert original["name"] not in override["shards"]
        if set(names) & set(override["shards"]):
            assert set(names) <= set(override["shards"])
    print(f"full-run-capacity=ok parent={original['name']} methods={list(map(len, selected))} negatives={len(MUTATIONS)}")

print(f"measured-ranks=ok shards={check_measured_ranks(CONFIG)}")

for field in ("artifact_suffix", "log_name", "shard_name"):
    assert len({shard[field] for shard in CONFIG["shards"]}) == len(CONFIG["shards"]), field

# The fixed-name operator-eval-report upload fails without eval-report.json, so exactly one
# shard uploads it and that shard runs the harness test that writes the report.
REPORT_TEST = "Honua.Server.Tests.Features.Eval.EvalHarnessTests"
uploaders = [shard for shard in CONFIG["shards"] if shard["upload_operator_eval_report"]]
assert len(uploaders) == 1, [shard["name"] for shard in uploaders]
report_filter = MODULE._FilterParser(uploaders[0]["filter"]).parse()
report_methods = [entry["fqn"] + "." + method for entry in CLASSES.values()
                  if entry["fqn"] == REPORT_TEST for method in entry["methods"]]
assert report_methods and all(MODULE._eval(report_filter, name) for name in report_methods), uploaders[0]["name"]
print(f"operator-eval-report=ok shard={uploaders[0]['name']}")


# Every declared source trigger must retain an executing PR owner. A slow-only
# owner silently defers its tests to trunk, even though ordinary coverage passes.
def verify_pr_owners(config):
    shards = config["shards"]
    paths = {path for shard in shards for path in shard["paths"]}
    limit = config["pr_time_budget"]["max_shard_minutes"]
    eligible = [shard for shard in shards if shard["dispatch_rank"] <= limit]
    missing = sorted(path for path in paths
                     if not any(path.startswith(tuple(shard["paths"])) for shard in eligible))
    assert not missing, f"Source triggers without a budget-eligible PR owner: {missing}"
    return len(paths)


path_count = verify_pr_owners(CONFIG)
for mutation in ("slow-only", "new-ownerless-path"):
    broken = copy.deepcopy(CONFIG)
    if mutation == "slow-only":
        path = "src/Honua.Protocols/OData/"
        for shard in broken["shards"]:
            if path.startswith(tuple(shard["paths"])):
                shard["dispatch_rank"] = broken["pr_time_budget"]["max_shard_minutes"] + 1
    else:
        slow = copy.deepcopy(broken["shards"][0])
        slow["paths"] = ["src/FutureProtocol/"]
        slow["dispatch_rank"] = broken["pr_time_budget"]["max_shard_minutes"] + 1
        broken["shards"].append(slow)
    try:
        verify_pr_owners(broken)
    except AssertionError:
        continue
    raise AssertionError(f"Accepted {mutation} PR ownership.")
print(f"pr-budget-owners=ok source_triggers={path_count} negatives=2")
