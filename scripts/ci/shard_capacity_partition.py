"""Shared conservation checks for capacity splits."""

import json
from pathlib import Path
from types import ModuleType
from typing import NamedTuple


REPORT_UPLOAD_FIELDS = ("upload_operator_eval_report", "upload_odata_evidence")
MEASURED_RANKS_PATH = Path(__file__).resolve().parent / "fixtures/measured-dispatch-ranks.json"


class PartitionSource(NamedTuple):
    coverage: ModuleType
    classes: dict


def current_source_paths(paths):
    relocated = []
    for path in paths:
        if path.startswith("src/Honua.Core/") and not path.startswith(
                ("src/Honua.Core/Core/", "src/Honua.Core/Abstractions/")):
            path = path.replace("src/Honua.Core/", "src/Honua.Core/Core/", 1)
        elif path.startswith("src/Honua.Protocols."):
            path = path.replace("src/Honua.Protocols.", "src/Honua.Protocols/", 1)
        relocated.append(path)
    return relocated


def check_method_partition(source, original, children):
    coverage, classes = source
    original = {**original, "paths": current_source_paths(original["paths"])}

    methods = coverage.selection_pool(classes, original["csproj"] or coverage.DEFAULT_CSPROJ)
    parent = coverage._FilterParser(original["filter"]).parse()
    expected = {method for method in methods if coverage._eval(parent, method)}
    parsed = [coverage._FilterParser(child["filter"]).parse() for child in children]
    selected = [{method for method in methods if coverage._eval(expression, method)} for expression in parsed]
    assert all(selected), "Empty child."
    assert set.union(*selected) == expected, "Lost original or leaked foreign methods."
    assert sum(map(len, selected)) == len(expected), "Duplicate method ownership."
    for child in children:
        for field in ("paths", "csproj", "max_cpu_count"):
            assert child[field] == original[field], f"Original {field} changed."
    # Report uploads use one fixed artifact name per run, so exactly one child keeps each upload.
    for field in REPORT_UPLOAD_FIELDS:
        uploads = sum(bool(child[field]) for child in children)
        assert uploads == int(bool(original[field])), f"Original {field} must move to exactly one child."
    return selected


def check_partition(source, original, children):
    selected = check_method_partition(source, original, children)
    coverage, classes = source
    parent = coverage._FilterParser(original["filter"]).parse()
    parsed = [coverage._FilterParser(child["filter"]).parse() for child in children]
    future_method = "FutureMethod_" + min(selected[0]).rsplit(".", 2)[-2]
    for entry in classes.values():
        if entry["csproj"] != original["csproj"]:
            continue
        fqn = entry["fqn"]
        owners = [coverage._eval(expression, fqn) for expression in parsed]
        assert sum(owners) == int(coverage._eval(parent, fqn)), f"Class ownership changed: {fqn}"
        for method in entry["methods"] | {future_method}:
            name = fqn + "." + method
            expected_owners = owners if coverage._eval(parent, name) else [False] * len(parsed)
            assert [coverage._eval(expression, name) for expression in parsed] == expected_owners, name
    return selected


def capacity_split_names(config, name):
    """The shard itself, or the numbered children it was split into for capacity."""
    names = [shard["name"] for shard in config["shards"]]
    if name in names:
        return [name]
    children = [candidate for candidate in names
                if candidate.startswith(f"{name} ") and candidate[len(name) + 1:].isdecimal()]
    assert children, f"{name} is neither a shard nor a capacity-split parent."
    return sorted(children, key=lambda candidate: int(candidate[len(name) + 1:]))


def rank_record():
    return json.loads(MEASURED_RANKS_PATH.read_text())


def measured_ranks():
    """The recorded median passing job minutes per shard (gate-model.md, "Measured ranks")."""
    return rank_record()["ranks"]


def expected_rank(name, inherited, estimates=None):
    """A split child's dispatch_rank: its measured rank, else its estimate, else its parent's."""
    record = rank_record()
    measured = record["ranks"]
    estimates = {**record["estimates"]["ranks"], **(estimates or {})}
    stale = sorted(set(estimates) & set(measured))
    assert not stale, f"Estimated rank kept after measurement: {stale}"
    if name in measured:
        return measured[name]
    return estimates.get(name, inherited)


def check_measured_ranks(config):
    """Every recorded measurement or estimate names a current shard and equals its dispatch_rank."""
    record = rank_record()
    estimated = record["estimates"]["ranks"]
    assert not set(estimated) & set(record["ranks"]), "Estimated rank kept after measurement."
    measured = {**record["ranks"], **estimated}
    ranks = {shard["name"]: shard["dispatch_rank"] for shard in config["shards"]}
    stale = sorted(name for name in measured if name not in ranks)
    assert not stale, f"Recorded rank for a removed shard: {stale}"
    drift = sorted(name for name, rank in measured.items() if ranks[name] != rank)
    assert not drift, f"dispatch_rank differs from its record: {drift}"
    return len(record["ranks"])
