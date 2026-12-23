#!/usr/bin/env python3
"""Shard scheduling, reviewed collection-group rebalance proposals and measured timeout budgets.

Timing is a scheduling hint, never selection or validation evidence. Recommendations
need passing TRX files and an explicit, reviewed collection/fixture grouping map.
`budgets` sets each sampled shard's `p90_test_minutes`, `test_timeout_minutes` and
`timeout_minutes` from its passing timing receipts (shard_budget_policy); with `--write`
it rewrites only those fields. No command changes routing or starts tests.
"""
from __future__ import annotations

import argparse
from collections import defaultdict
from datetime import datetime, timezone, timedelta
import hashlib
from functools import lru_cache
import importlib.util
import json
import math
from pathlib import Path
import statistics
import sys
from typing import NamedTuple
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parent))
from shard_projects import shard_projects

ROOT = Path(__file__).resolve().parents[2]
MONOLITH = 'tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj'


@lru_cache(maxsize=1)
def filter_parser():
    spec = importlib.util.spec_from_file_location('shard_coverage', Path(__file__).with_name('check-server-test-shard-coverage.py'))
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def canonical_filter(text, parser):
    def normalize(node):
        if node[0] == 'clause':
            return tuple(str(item).strip() for item in node)
        children = []
        for child in node[1]:
            value = normalize(child)
            children.extend(value[1] if value[0] == node[0] else [value])
        return (node[0], tuple(sorted(children, key=repr)))
    return normalize(parser._FilterParser(text.strip()).parse())


def fingerprint(config):
    entries = [{key: shard.get(key) for key in ('shard_name', 'csproj', 'csprojs', 'filter')}
               for shard in config['shards']]
    return hashlib.sha256(json.dumps(entries, sort_keys=True, separators=(',', ':')).encode()).hexdigest()


def without_slow_tests(shard):
    return '(' + shard['filter'] + ')&Tier!=Slow'


def effective_filter(shard, catalog):
    """Mirror run-server-test-shard.sh's default tier policy by project role."""
    roles = [catalog.get('projects', {}).get(project, {}).get('role')
             for project in shard_projects(shard)]
    # Unit/component projects own their Fast cases; unknown roles retain the
    # conservative legacy exclusion rather than accepting broader timing data.
    if any(role not in ('unit', 'component') for role in roles):
        return '(' + without_slow_tests(shard) + ')&Tier!=Fast'
    return without_slow_tests(shard)


def pull_request_filter(shard, catalog):
    """Before a merge only Honua.Server.Tests has its Fast tests in another job."""
    if shard_projects(shard) == [MONOLITH]:
        return effective_filter(shard, catalog)
    return without_slow_tests(shard)


def matches_projects(record, shard):
    projects = shard_projects(shard)
    if len(projects) > 1:
        return record.get('projects') == projects
    return record.get('project', projects[0]) == projects[0]


def load_catalog():
    return json.loads((ROOT / '.github/test-projects.json').read_text())


class RunCriteria(NamedTuple):
    filters: dict
    now: datetime
    max_age_days: int = 30


def observations(config, directory, *, now=None, max_age_days=30, catalog=None):
    """The usable runs of full CI."""
    catalog = load_catalog() if catalog is None else catalog
    filters = {shard['shard_name']: effective_filter(shard, catalog) for shard in config['shards']}
    return usable_runs(config, directory, RunCriteria(filters, now or datetime.now(timezone.utc), max_age_days))


def pull_request_observations(config, directory, now=None):
    """The usable runs of the shards as a pull request runs them."""
    catalog = load_catalog()
    filters = {shard['shard_name']: pull_request_filter(shard, catalog) for shard in config['shards']}
    return usable_runs(config, directory, RunCriteria(filters, now or datetime.now(timezone.utc)))


def usable_runs(config, directory, criteria):
    """Deduplicate copies and reject incomplete, old or differently filtered runs."""
    parser = filter_parser()
    now = criteria.now
    known = {s['shard_name']: s for s in config['shards']}
    expected = {name: canonical_filter(text, parser) for name, text in criteria.filters.items()}
    result, seen = defaultdict(list), set()
    if not directory.is_dir():
        return result
    for path in sorted(directory.rglob('*.timing.json')):
        try:
            record = json.loads(path.read_text())
            name = record['shard']
            started = datetime.fromisoformat(record['started_at'].replace('Z', '+00:00'))
            seconds = record['duration_seconds']
            if (name not in known or started.tzinfo is None
                    or not now - timedelta(days=criteria.max_age_days) <= started <= now
                    or record.get('status') != 'passed' or record.get('timed_out')
                    or record.get('exit_code', 0) != 0
                    or record.get('capacity_status', 'ok') not in ('ok', 'low_headroom')
                    or isinstance(seconds, bool) or not isinstance(seconds, (float, int))
                    or not math.isfinite(seconds) or seconds <= 0):
                continue
            if canonical_filter(record['filter'], parser) != expected[name]:
                continue
            if not matches_projects(record, known[name]):
                continue
            identity = (name, record['started_at'])
            if identity in seen:
                continue
            seen.add(identity)
            result[name].append({'seconds': seconds, 'started': started,
                                 'timing': str(path), 'trx': path.with_name(path.name.removesuffix('.timing.json') + '.trx')})
        except (ValueError, TypeError, KeyError, OSError, AttributeError, OverflowError):
            continue
    for name in result:
        result[name] = sorted(result[name], key=lambda x: x['started'])[-10:]
    return result


def order_names(names, config, samples):
    known = {s['shard_name'] for s in config['shards']}
    if len(names) != len(set(names)) or set(names) - known:
        raise ValueError('Selected shards must be unique canonical shard names')
    # Incomplete evidence cannot manufacture a duration for an unknown shard.
    if any(not samples.get(name) for name in names):
        return names
    positions = {name: i for i, name in enumerate(names)}
    return sorted(names, key=lambda n: (-statistics.median(x['seconds'] for x in samples[n]), positions[n]))


def duration(text):
    hours, minutes, seconds = text.split(':')
    value = int(hours) * 3600 + int(minutes) * 60 + float(seconds)
    if not math.isfinite(value) or value < 0:
        raise ValueError('Invalid test duration')
    return value


def class_times(path):
    """Use TRX method identity, never the customizable display name."""
    root = ET.parse(path).getroot()
    namespace = {'t': root.tag.split('}')[0].lstrip('{')}
    methods = {}
    for test in root.findall('.//t:TestDefinitions/t:UnitTest', namespace):
        method = test.find('t:TestMethod', namespace)
        if method is not None and method.get('className'):
            methods[test.get('id')] = method.get('className').split(',')[0].strip()
    totals = defaultdict(float)
    counters = root.find('.//t:ResultSummary/t:Counters', namespace)
    results = root.findall('.//t:Results/t:UnitTestResult', namespace)
    if (counters is None or int(counters.get('failed', '0')) or not results
            or any(int(counters.get(key, '-1')) != len(results) for key in ('total', 'executed', 'passed'))):
        raise ValueError('Missing or failing TRX')
    for result in results:
        # A skipped or unidentifiable result is incomplete class evidence.
        if result.get('outcome') != 'Passed' or result.get('testId') not in methods:
            raise ValueError('Incomplete TRX class identity or execution')
        totals[methods[result.get('testId')]] += duration(result.get('duration', ''))
    return dict(totals)


def project_class_history(shards, samples):
    source, history = {}, defaultdict(list)
    for shard in shards:
        previous = None
        for sample in samples[shard]:
            current = class_times(sample['trx'])
            if previous is not None and set(previous) != set(current):
                raise ValueError('Class inventory changed across retained runs')
            previous = current
            for name, seconds in current.items():
                if name in source and source[name] != shard:
                    raise ValueError('Class crosses existing shard boundaries')
                source[name] = shard
                history[name].append(seconds)
    return source, history


def validate_groups(grouped, history):
    flat = [c for g in grouped for c in g['classes']]
    if (not grouped or any(not g.get('name') or not g.get('classes') for g in grouped)
            or len(flat) != len(set(flat)) or set(flat) != set(history)
            or len({g['name'] for g in grouped}) != len(grouped)):
        raise ValueError('Groups must cover every observed class exactly once')


def recommend(config, samples, groups, *, minimum_runs=3):
    report = {'schema': 'honua.shard-balance/v1', 'advisory': True,
              'routingFingerprint': fingerprint(config), 'proposals': [], 'gaps': []}
    projects = defaultdict(list)
    for shard in config['shards']:
        members = shard_projects(shard)
        if len(members) == 1:
            projects[members[0]].append(shard['shard_name'])
    if groups is not None and (groups.get('schema') != 'honua.shard-balance-groups/v1'
                               or groups.get('routingFingerprint') != fingerprint(config)):
        raise ValueError('Grouping map must match the current routing fingerprint')
    candidates = []
    for project, shards in sorted(projects.items()):
        if len(shards) < 2:
            continue
        try:
            if any(len(samples.get(s, [])) < minimum_runs for s in shards):
                raise ValueError(f'Need {minimum_runs} distinct complete runs for every project shard')
            if groups is None or project not in groups.get('projects', {}):
                raise ValueError('Reviewed collection/fixture grouping map required')
            source, history = project_class_history(shards, samples)
            grouped = groups['projects'][project]
            validate_groups(grouped, history)
            weighted = [(g, sum(statistics.median(history[c]) for c in g['classes'])) for g in grouped]
            current_load = {s: 0.0 for s in shards}
            for c in history:
                current_load[source[c]] += statistics.median(history[c])
            loads, assignments = {s: 0.0 for s in shards}, []
            for group, seconds in sorted(weighted, key=lambda x: (-x[1], x[0]['name'])):
                destination = min(shards, key=lambda s: (loads[s], s))
                loads[destination] += seconds
                assignments.append({'group': group['name'], 'classes': sorted(group['classes']),
                                    'from': sorted({source[c] for c in group['classes']}), 'to': destination,
                                    'summedTestSeconds': round(seconds, 3)})
            observed = max(statistics.median(x['seconds'] for x in samples[s]) for s in shards)
            candidates.append((observed, {'project': project, 'shardCount': len(shards),
                'currentSummedTestSeconds': current_load, 'proposedSummedTestSeconds': loads,
                'assignments': assignments, 'improvesSummedBalance': max(loads.values()) < max(current_load.values()),
                'note': 'Summed test durations are a balancing heuristic, not predicted wall time. Review fixture groups, update canonical filters and run exact-ownership guards before applying.'}))
        except (ValueError, TypeError, KeyError, OSError, ET.ParseError) as error:
            report['gaps'].append({'project': project, 'reason': str(error)})
    report['proposals'] = [r for _, r in sorted(candidates, key=lambda x: (-x[0], x[1]['project']))[:2]]
    return report


def nearest_rank_p90(values):
    ordered = sorted(values)
    return ordered[max(1, math.ceil(0.9 * len(ordered))) - 1]


def budgets(config, samples, *, minimum_runs=3):
    """Inner cap = max(floor, multiplier x p90 test minutes); outer cap adds the job overhead.

    A shard with fewer than `minimum_runs` passing receipts keeps its committed budget.
    """
    policy = config['shard_budget_policy']
    multiplier = policy['p90_timeout_multiplier']
    floor = policy['min_test_timeout_minutes']
    overhead = policy['min_job_overhead_minutes']
    changes, unsampled = [], []
    for shard in config['shards']:
        name = shard['shard_name']
        minutes = [sample['seconds'] / 60 for sample in samples.get(name, [])]
        if len(minutes) < minimum_runs:
            unsampled.append(name)
            continue
        p90 = round(nearest_rank_p90(minutes), 1)
        inner = max(floor, math.ceil(multiplier * p90))
        before = (shard.get('p90_test_minutes'), shard['test_timeout_minutes'], shard['timeout_minutes'])
        shard['p90_test_minutes'] = p90
        shard['test_timeout_minutes'] = inner
        shard['timeout_minutes'] = inner + overhead
        if before != (p90, inner, inner + overhead):
            changes.append({'shard': name, 'runs': len(minutes), 'p90TestMinutes': p90,
                            'testTimeoutMinutes': [before[1], inner], 'timeoutMinutes': [before[2], inner + overhead]})
    return {'schema': 'honua.shard-budgets/v1', 'changes': changes, 'unsampled': unsampled,
            'testTimeoutMinutesTotal': sum(shard['test_timeout_minutes'] for shard in config['shards'])}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('operation', choices=['order', 'recommend', 'budgets'])
    parser.add_argument('--config', type=Path, default=ROOT / '.github/ci-shards.json')
    parser.add_argument('--timings-dir', type=Path, required=True)
    parser.add_argument('--groups-file', type=Path)
    parser.add_argument('--minimum-runs', type=int, default=3)
    parser.add_argument('--write', action='store_true', help='budgets: rewrite the timeout fields in --config')
    args = parser.parse_args(argv)
    if args.minimum_runs < 3:
        parser.error('At least three independent runs are required')
    config = json.loads(args.config.read_text())
    read_samples = pull_request_observations if args.operation == 'order' else observations
    samples = read_samples(config, args.timings_dir)
    if args.operation == 'order':
        names = [line.strip() for line in sys.stdin if line.strip()]
        print('\n'.join(order_names(names, config, samples)))
    elif args.operation == 'budgets':
        report = budgets(config, samples, minimum_runs=args.minimum_runs)
        if args.write:
            args.config.write_text(json.dumps(config, indent=2) + '\n')
        print(json.dumps(report, indent=2))
    else:
        groups = json.loads(args.groups_file.read_text()) if args.groups_file else None
        print(json.dumps(recommend(config, samples, groups, minimum_runs=args.minimum_runs), indent=2))
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except (ValueError, OSError, KeyError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(2)
