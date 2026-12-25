#!/usr/bin/env python3
"""Affected local feedback using the canonical unit planner and shard router; not a PR gate."""
import argparse
import functools
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait
import importlib.util
import itertools
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import time
import xml.etree.ElementTree as ET
import uuid

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
from shard_projects import shard_projects

MONOLITH = 'tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj'
MAX_STAGE0_CPU_COUNT = 16
DEFAULT_TEST_PARALLELISM = 3


def planner(root):
    spec = importlib.util.spec_from_file_location('feedback_catalog', root / 'scripts/ci/test-projects.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def order_shards(root, plan, timings):
    spec = importlib.util.spec_from_file_location('feedback_timing', root / 'scripts/ci/shard-timing-plan.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    config = json.loads((root / '.github/ci-shards.json').read_text())
    names = list(dict.fromkeys(s['name'] for s in plan['shards']))
    ordered = module.order_names(names, config, module.pull_request_observations(config, timings))
    positions = {name: index for index, name in enumerate(ordered)}
    plan['shards'] = sorted(plan['shards'], key=lambda shard: positions[shard['name']])
    plan['ordering'] = {'changed': names != ordered, 'timingsDirectory': str(timings),
                        'policy': 'longest-first only with complete compatible timing hints; selection unchanged'}


def changed_files(root, base):
    # The same classifier pre-pr-check freezes, including staged paths that no
    # longer exist in the worktree. Load it from this script's repository so a
    # fixture checkout does not need its own copy.
    spec = importlib.util.spec_from_file_location(
        'local_change_manifest', ROOT / 'scripts/ci/local_change_manifest.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.read_local_manifest(root, base)


def route(root, changed):
    if not changed:
        return {'run_all': False, 'shards': [], 'reason': 'no_changes'}
    return json.loads(subprocess.check_output(
        ['bash', 'scripts/ci/honua-server-targeted-tests.sh', '--stdin'],
        input='\n'.join(changed), text=True, cwd=root))


def make_plan(catalog, unit_plan, routing, registry, changed):
    if not isinstance(routing, dict) or type(routing.get('run_all')) is not bool:
        raise ValueError('Canonical router must report a boolean run_all')
    if not isinstance(routing.get('shards'), list) or any(not isinstance(n, str) or not n for n in routing['shards']):
        raise ValueError('Canonical router must report a shard-name list')
    units = sorted(set(unit_plan['selectedProjects']))
    known = catalog['projects']
    shards = []
    skips = []
    requested = set(routing.get('shards', []))
    names = {s['shard_name'] for s in registry['shards']}
    # Router identifiers can be registry name or display shard_name.
    aliases = {s.get('name', s['shard_name']): s['shard_name'] for s in registry['shards']}
    requested = {aliases.get(n, n) for n in requested}
    if not routing.get('run_all') and requested - names:
        raise ValueError('Unknown routed shards: ' + ', '.join(sorted(requested - names)))
    expanded = [{**s, 'csproj': p} for s in registry['shards'] for p in shard_projects(s)]
    for shard in expanded:
        name = shard['shard_name']
        if not routing.get('run_all') and name not in requested:
            skips.append({'shard': name, 'reason': 'not selected by canonical router'})
            continue
        project = shard.get('csproj') or MONOLITH
        entry = known[project]
        if entry['role'] == 'architecture':
            raise ValueError('Architecture project cannot enter feedback selection')
        if project in units:
            skips.append({'shard': name, 'reason': 'selected isolated unit full suite covers this shard'})
            continue
        expression = shard.get('filter')
        if not expression:
            raise ValueError('Selected shard has no filter: ' + name)
        effective = '(' + expression + ')&Tier!=Slow'
        if project == MONOLITH:
            effective = '(' + effective + ')&Tier!=Fast'
        shards.append({'name': name, 'project': project, 'filter': expression,
                       'effectiveFilter': effective, 'resources': entry['resources'],
                       'timeoutMinutes': shard.get('test_timeout_minutes', shard.get('timeout_minutes')),
                       'maxCpuCount': shard.get('max_cpu_count')})
    projects = sorted(set(units) | {s['project'] for s in shards})
    for project in units:
        if known[project]['role'] != 'unit' or not known[project]['isolated']:
            raise ValueError('Unit planner selected a non-isolated project: ' + project)
    return {'schema': 'honua.local-test-feedback/v1', 'feedbackOnly': True,
            'validatesPullRequest': False, 'fullGatesRequired': True,
            'changedFiles': changed, 'projects': projects, 'units': units,
            'unitExecutions': [{'project': p, 'filter': None, 'scope': 'full suite',
                                'resources': known[p]['resources']} for p in units],
            'shards': shards,
            'resources': sorted({r for p in projects for r in known[p]['resources']}),
            'selectionReasons': unit_plan.get('selectionReasons', []) + [routing.get('reason', 'canonical router')],
            'skips': skips, 'emptySelection': not projects}


def unit_feedback(plan, catalog):
    known = catalog['projects']
    excluded = [shard for shard in plan['shards'] if known[shard['project']]['role'] != 'unit']
    plan['shards'] = [shard for shard in plan['shards'] if known[shard['project']]['role'] == 'unit']
    plan['skips'].extend({'shard': shard['name'], 'reason': 'integration feedback is opt-in'}
                         for shard in excluded)
    plan['projects'] = sorted(set(plan['units']) | {shard['project'] for shard in plan['shards']})
    plan['resources'] = sorted({resource for project in plan['projects'] for resource in known[project]['resources']})
    plan['emptySelection'] = not plan['projects']
    return plan


def require_tests(directory):
    reports = list(Path(directory).glob('*.trx'))
    total = 0
    executed = 0
    for report in reports:
        for node in ET.parse(report).getroot().iter():
            if node.tag.rsplit('}', 1)[-1] == 'Counters':
                total += int(node.attrib.get('total', '0'))
                executed += int(node.attrib.get('executed', '0'))
    if total <= 0 or executed <= 0:
        raise ValueError('No tests recorded in fresh TRX results: ' + str(directory))


def feedback_environment():
    cpu_count = int(os.environ.get('HONUA_STAGE0_MAX_CPU_COUNT', '5'))
    if not 1 <= cpu_count <= MAX_STAGE0_CPU_COUNT:
        raise ValueError(f'HONUA_STAGE0_MAX_CPU_COUNT must be between 1 and {MAX_STAGE0_CPU_COUNT}')
    env = os.environ.copy()
    env['DOTNET_PROCESSOR_COUNT'] = str(cpu_count)
    return env


def build_feedback(root, projects, invoke):
    env = feedback_environment()
    test_parallelism(env)  # fail before the build, not after it
    with tempfile.TemporaryDirectory(prefix='.honua-local-feedback-', dir=root) as temporary:
        selection = Path(temporary) / 'feedback.slnf'
        selection.write_text(json.dumps({'solution': {'path': str(root / 'Honua.sln'), 'projects': projects}}))
        properties = ['-p:TreatWarningsAsErrors=true', '-p:UseSharedCompilation=false',
                      '-p:RunAnalyzers=false', '-p:RunAnalyzersDuringBuild=false',
                      f'-maxCpuCount:{env["DOTNET_PROCESSOR_COUNT"]}', '-nodeReuse:false']
        invoke(['dotnet', 'restore', str(selection), *properties], cwd=root, check=True, env=env)
        invoke(['dotnet', 'build', str(selection), '--no-restore', '--configuration', 'Release',
                *properties], cwd=root, check=True, env=env)


def shard_environment(execution_env, shard, directory):
    env = execution_env.copy()
    env.update({'HONUA_SERVER_TEST_SHARD_NAME': shard['name'], 'HONUA_SERVER_TEST_CSPROJ': shard['project'],
                'HONUA_SERVER_TEST_FILTER': shard['filter'], 'HONUA_SERVER_TEST_LOG_NAME': 'feedback',
                'HONUA_SERVER_TEST_CONFIGURATION': 'Release', 'HONUA_SERVER_TEST_RESULTS_DIR': str(directory),
                'HONUA_SERVER_TEST_EXCLUDE_SLOW': 'true', 'HONUA_SERVER_TEST_EXCLUDE_FAST': str(shard['project'] == MONOLITH).lower()})
    for key, value in [('HONUA_SERVER_TEST_TIMEOUT_MINUTES', shard['timeoutMinutes']),
                       ('HONUA_SERVER_TEST_MAX_CPU_COUNT', shard['maxCpuCount'])]:
        if value is not None:
            env[key] = str(value)
        else:
            env.pop(key, None)
    return env


def test_parallelism(env):
    # The no-build test processes are independent; bound them by the job's worker budget.
    cpu_count = int(env['DOTNET_PROCESSOR_COUNT'])
    value = int(env.get('HONUA_STAGE0_TEST_PARALLELISM', str(min(DEFAULT_TEST_PARALLELISM, cpu_count))))
    if not 1 <= value <= cpu_count:
        raise ValueError('HONUA_STAGE0_TEST_PARALLELISM must be between 1 and the stage-0 CPU count')
    return value


def feedback_test_jobs(plan, results, execution_env):
    jobs = []
    for index, project in enumerate(plan['units']):
        directory = results / ('unit-' + str(index))
        jobs.append((['dotnet', 'test', project, '--no-build', '--no-restore', '--configuration', 'Release',
                      '--logger', 'trx;LogFileName=feedback.trx', '--results-directory', str(directory)],
                     execution_env, directory))
    for index, shard in enumerate(plan['shards']):
        directory = results / ('shard-' + str(index))
        jobs.append((['bash', 'scripts/ci/run-server-test-shard.sh'],
                     shard_environment(execution_env, shard, directory), directory))
    return jobs


def run_feedback_tests(plan, results, invoke):
    execution_env = feedback_environment()
    def run_job(command, env, directory):
        directory.mkdir()
        invoke(command, check=True, env=env)
        require_tests(directory)
    limit = test_parallelism(execution_env)
    queued = iter(feedback_test_jobs(plan, results, execution_env))
    with ThreadPoolExecutor(max_workers=limit) as pool:
        # Only this thread submits, one job per free slot. A failure or a Ctrl-C handled
        # here, however late, starts nothing new; leaving the pool waits for running jobs.
        running = {pool.submit(run_job, *job) for job in itertools.islice(queued, limit)}
        while running:
            done, running = wait(running, return_when=FIRST_COMPLETED)
            failed = [future for future in done if future.exception()]
            if failed:
                wait(running)
                raise failed[0].exception()
            running |= {pool.submit(run_job, *job) for job in itertools.islice(queued, len(done))}


def command_invoker(results, status, run):
    """Run one logged, timed command; safe to call from several test threads."""
    lock = threading.Lock()
    def invoke(command, **kwargs):
        with lock:
            index = len(status['commands'])
            log = results / ('command-' + str(index) + '.log')
            status['commands'].append({'command': command, 'log': str(log), 'status': 'running'})
            print('Feedback command log: ' + str(log), flush=True)
        entry = status['commands'][index]
        started = time.monotonic()
        try:
            with log.open('w') as output:
                run(command, stdout=output, stderr=subprocess.STDOUT, **kwargs)
        finally:
            entry['durationSeconds'] = round(time.monotonic() - started, 3)
            print(f'Feedback timing: {command[0]} {command[1]}={entry["durationSeconds"]}s', flush=True)
        entry['status'] = 'passed'
    return invoke


def reuse_build(_root, _projects, _invoke):
    """The caller already built every project of the plan."""


def execute(root, plan, run=subprocess.run, results_directory=None, build=build_feedback):
    if not plan['projects']:
        print('No affected tests selected; no validation verdict was produced.', file=sys.stderr)
        return None
    results_root = (Path(results_directory) if results_directory else root / 'artifacts/test-results/local-feedback').resolve()
    results = results_root / uuid.uuid4().hex
    results.mkdir(parents=True, exist_ok=False)
    (results / 'plan.json').write_text(json.dumps(plan, indent=2) + '\n')
    status = {'feedbackOnly': True, 'validatesPullRequest': False, 'fullGatesRequired': True,
              'status': 'running', 'source': plan.get('source'), 'commands': []}
    invoke = command_invoker(results, status, functools.partial(run, cwd=root))
    # PATH dotnet preserves the supervisor/Flow admission wrapper.
    try:
        (results / 'result.json').write_text(json.dumps(status, indent=2) + '\n')
        build(root, plan['projects'], invoke)
        run_feedback_tests(plan, results, invoke)
        status['status'] = 'passed'
    except (Exception, KeyboardInterrupt) as error:
        status['status'] = 'cancelled' if isinstance(error, KeyboardInterrupt) else 'failed'
        status['error'] = str(error)
        for entry in status['commands']:
            if entry['status'] == 'running':
                entry['status'] = 'failed'
        raise
    finally:
        (results / 'result.json').write_text(json.dumps(status, indent=2) + '\n')
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('operation', choices=['plan', 'run'])
    parser.add_argument('--root', type=Path, default=ROOT)
    parser.add_argument('--base', default='origin/trunk')
    parser.add_argument('--dry-run', action='store_true')
    parser.add_argument('--unit-only', action='store_true', help='Omit component/integration shards')
    parser.add_argument('--results-directory', type=Path, help='Parent for a unique retained feedback run directory')
    parser.add_argument('--timings-dir', type=Path, help='Optional retained timing evidence; affects order only')
    parser.add_argument('--built-plan', type=Path, help='Run this earlier plan output; its projects are already built')
    args = parser.parse_args()
    if args.built_plan and args.operation != 'run':
        parser.error('--built-plan needs the run operation')
    root = args.root.resolve()
    if args.built_plan:
        execute(root, json.loads(args.built_plan.read_text()), results_directory=args.results_directory,
                build=reuse_build)
        return
    module = planner(root)
    catalog = json.loads((root / '.github/test-projects.json').read_text())
    module.validate(root, catalog)
    changed = changed_files(root, args.base)
    unit_plan = module.plan(root, catalog, changed)
    routing = route(root, changed)
    result = make_plan(catalog, unit_plan, routing, json.loads((root / '.github/ci-shards.json').read_text()), changed)
    if args.unit_only:
        result = unit_feedback(result, catalog)
    try:
        order_shards(root, result, args.timings_dir or Path(os.environ.get('HONUA_LOCAL_CI_TIMINGS', str(root / 'artifacts/test-results'))))
    except (ValueError, OSError, KeyError):
        result['ordering'] = {'changed': False, 'reason': 'timing hints unavailable; canonical order retained'}
    result['source'] = {'base': args.base,
                        'baseHead': subprocess.check_output(['git', 'rev-parse', args.base], cwd=root, text=True).strip(),
                        'head': subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=root, text=True).strip(),
                        'workingTreeIncluded': True}
    # Check the combined forward closure, not just the direct test project names.
    for project in result['projects']:
        for dependency in module.closure(root, project):
            if catalog['projects'].get(dependency, {}).get('role') == 'architecture':
                raise ValueError('Architecture dependency cannot enter feedback: ' + dependency)
    print(json.dumps(result, indent=2), flush=True)
    if args.operation == 'run' and not args.dry_run:
        execute(root, result, results_directory=args.results_directory)
        print('Feedback execution finished. Full PR gates remain required.')


if __name__ == '__main__':
    try:
        main()
    except (ValueError, OSError, KeyError, ET.ParseError, subprocess.CalledProcessError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(2)
