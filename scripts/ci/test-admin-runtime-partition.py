#!/usr/bin/env python3
"""Protect the measured Admin Runtime cut without changing its runnable test surface."""
import copy
import importlib.util
import json
from pathlib import Path

from shard_capacity_partition import current_source_paths

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('coverage', ROOT / 'scripts/ci/check-server-test-shard-coverage.py')
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)
CONFIG = json.loads((ROOT / '.github/ci-shards.json').read_text())
EVIDENCE = json.loads((ROOT / 'eng/ci/fixtures/shard-capacity/admin-runtime.json').read_text())
ORIGINAL = EVIDENCE['originalShard']
NAMES = ('Server Features Admin Runtime Operations', 'Server Features Admin Layer Publishing',
         'Server Features Admin Layer Publishing 2')
CHILDREN = [next(s for s in CONFIG['shards'] if s['name'] == n) for n in NAMES]
PROJECT = 'tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj'
METHODS = MODULE.selection_pool(MODULE.enumerate_test_classes(), PROJECT)
ORIGINAL_FILTER = MODULE._FilterParser(ORIGINAL['filter']).parse()
EXPECTED = {m for m in METHODS if MODULE._eval(ORIGINAL_FILTER, m)}
PUBLISHING = set(EVIDENCE['selectedPublishingMethods'])
assert EXPECTED and len(PUBLISHING) == 48 and PUBLISHING < EXPECTED


def check(children):
    # Parse each current filter once; mutated checks still receive fresh trees.
    filters = [MODULE._FilterParser(child['filter']).parse() for child in children]
    selected = [{m for m in METHODS if MODULE._eval(node, m)} for node in filters]
    assert all(selected), 'Empty child.'
    assert set.union(*selected) == EXPECTED, 'Lost original methods or leaked foreign methods.'
    assert sum(map(len, selected)) == len(EXPECTED), 'Duplicate method ownership.'
    assert PUBLISHING <= selected[1], 'Measured publishing methods changed ownership.'
    # Tests on one shared fixture cost about the same each, so neither shard may hold most of them.
    assert 2 * max(map(len, selected[1:])) <= 1.4 * sum(map(len, selected[1:])), 'Publishing tests are not balanced.'
    for child in children:
        assert child['paths'] == current_source_paths(ORIGINAL['paths']), 'An original source trigger changed.'
        assert child['csproj'] == ORIGINAL['csproj'] == '', 'Test assembly changed.'
        assert child['max_cpu_count'] == ORIGINAL['max_cpu_count'] == '', 'Parallelism changed.'
    return list(map(len, selected))


counts = check(CHILDREN)
# The canonical partition validator permits one legacy parent per active child.
parents = [p for p in CONFIG['shard_partitions'] if set(NAMES) & set(p['children'])]
assert len(parents) == 1, 'Split children must have exactly one legacy parent.'
parent = parents[0]
assert parent['name'] == 'Server Features Admin Operations'
assert parent['children'] == ['Server Features Admin Operations Endpoints', *NAMES]
assert parent['granularity'] == 'method'
first = sorted(PUBLISHING)[0]
foreign = sorted(set(METHODS) - EXPECTED)[0]
for mutation in ('lost', 'duplicated', 'foreign', 'trigger', 'parallelism', 'project'):
    changed = copy.deepcopy(CHILDREN)
    if mutation == 'lost':
        changed[1]['filter'] = '(' + changed[1]['filter'] + ')&FullyQualifiedName!=' + first
    elif mutation == 'duplicated':
        changed[0]['filter'] += '|FullyQualifiedName=' + first
    elif mutation == 'foreign':
        changed[1]['filter'] += '|FullyQualifiedName=' + foreign
    elif mutation == 'trigger':
        changed[0]['paths'] = changed[0]['paths'][1:]
    elif mutation == 'parallelism':
        changed[1]['max_cpu_count'] = '2'
    else:
        changed[1]['csproj'] = 'tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj'
    try:
        check(changed)
    except AssertionError:
        pass
    else:
        raise AssertionError(f'{mutation} mutation was accepted')
print(f'admin-runtime-partition=ok original_methods={len(EXPECTED)} child_methods={counts} negatives=6')

def test_admin_method_name_routes_keep_exactly_one_owner() -> None:
    """Layer-named methods leave these classes' primary Admin shard."""
    shards = {s["name"]: s for s in CONFIG["shards"] if PROJECT in MODULE.shard_projects(s)}
    parsed = {name: MODULE._FilterParser(s["filter"]).parse() for name, s in shards.items()}
    expected = {"Server Features Admin Integrations and Automation 4",
                "Server Features Admin Layer Management 2"}
    classes = MODULE.enumerate_classes()
    for suffix in ("TileCacheJobExecutorPublishTests", "ExternalServiceDiscoveryServiceTests"):
        fqn = "Honua.Server.Tests.Features.Admin." + suffix
        info = classes[f"{PROJECT}::{fqn}"]
        assert info["methods"], fqn
        actual = set()
        for method in info["methods"]:
            owners = [name for name, node in parsed.items() if MODULE._eval(node, fqn + "." + method)]
            assert len(owners) == 1, (fqn, method, owners)
            actual.update(owners)
        assert actual == expected, (fqn, actual)


test_admin_method_name_routes_keep_exactly_one_owner()
