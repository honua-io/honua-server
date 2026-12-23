#!/usr/bin/env python3
"""Conservative source catalog and feedback-only unit selection; never a PR gate."""
import argparse
import glob
import json
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parent))
from shard_projects import shard_projects

ROOT = Path(__file__).resolve().parents[2]
CATALOG = '.github/test-projects.json'
FOUNDATION_RUNNER = 'scripts/ci/run-foundation-family.sh'
ROLES = {'unit', 'mixed', 'component', 'integration', 'architecture', 'support', 'host'}


def documents(root, path, seen=None):
    seen = set() if seen is None else seen
    path = path.resolve()
    if path in seen:
        return []
    if not path.is_file() or not path.is_relative_to(root):
        raise ValueError(f'Missing/external XML build input: {path}')
    seen.add(path)
    tree = ET.parse(path)
    result = [(tree, path.parent)]
    for imported in tree.findall('.//Import'):
        value = imported.get('Project', '').replace('$(MSBuildThisFileDirectory)', str(path.parent) + '/')
        if '$(' in value or '@(' in value:
            raise ValueError(f'{path}: unresolved import {value}')
        result.extend(documents(root, path.parent / value.replace('\\', '/'), seen))
    return result


def build_documents(root, project):
    path = root / project
    seen = set()
    parsed = documents(root, path, seen)
    for parent in [path.parent, *path.parent.parents]:
        if not parent.is_relative_to(root):
            continue
        for name in ('Directory.Build.props', 'Directory.Build.targets'):
            if (parent / name).is_file():
                parsed.extend(documents(root, parent / name, seen))
    return parsed


def items(root, project, kind):
    result = []
    elements = [(item, base) for tree, base in build_documents(root, project) for item in tree.findall('.//' + kind)]
    for item, base in elements:
        value = item.get('Include')
        if not value:
            continue
        value = value.replace('$(MSBuildThisFileDirectory)', str(base) + '/')
        if '$(' in value or '@(' in value or ';' in value:
            raise ValueError(f'{project}: unresolved {kind} input {value}')
        path = base / value.replace('\\', '/')
        if kind == 'ProjectReference':
            path = path.resolve()
            if not path.is_file() or not path.is_relative_to(root):
                raise ValueError(f'{project}: missing/external reference {value}')
            result.append(path.relative_to(root).as_posix())
        else:
            if not glob.has_magic(str(path)) and not path.is_file():
                raise ValueError(f'{project}: missing literal {kind} input {value}')
            result.extend(Path(p).resolve().relative_to(root).as_posix() for p in glob.glob(str(path), recursive=True) if Path(p).is_file())
    return result


def closure(root, project):
    seen = set()
    pending = [project]
    while pending:
        current = pending.pop()
        if current not in seen:
            seen.add(current)
            pending.extend(items(root, current, 'ProjectReference'))
    return seen


def source_files(directory, suffix):
    for parent, directories, filenames in os.walk(directory):
        directories[:] = [name for name in directories if name not in {'bin', 'obj'}]
        for name in filenames:
            if name.endswith(suffix):
                yield Path(parent) / name


def discover(root):
    return sorted(p.relative_to(root).as_posix() for p in source_files(root / 'tests/dotnet', '.csproj'))


def sources(root, project):
    directory = (root / project).parent
    return {p.relative_to(root).as_posix() for p in source_files(directory, '.cs')} | set(items(root, project, 'Compile'))


def proposed(root, project):
    name = Path(project).stem
    tree = ET.parse(root / project)
    test = any(e.text == 'true' for e in tree.findall('.//IsTestProject')) or any(e.get('Include') == 'Microsoft.NET.Test.Sdk' for e in tree.findall('.//PackageReference'))
    role = 'unit' if name.endswith('.UnitTests') else 'component' if name.endswith('.ComponentTests') else 'architecture' if name in {'Honua.Architecture.Tests', 'Honua.Architecture.SourceTests'} else 'mixed' if test else 'support' if 'TestKit' in name else 'host'
    refs = closure(root, project)
    owners = sorted(p for p in refs if p.startswith('src/') and 'Analyzers' not in p)
    text = '\n'.join((root / p).read_text(errors='replace') for p in sources(root, project))
    resources = []
    if 'Testcontainers' in text or 'PostgresFixture' in text:
        resources.append('docker')
    for token, resource in [('PostgresFixture', 'postgres'), ('GdalCli', 'native-gdal')]:
        if token in text:
            resources.append(resource)
    if name == 'Honua.Architecture.SourceTests':
        # Guards inspect fixture names in source text; they do not provision those resources.
        resources = []
    if role == 'unit' and (resources or any('/Honua.Server/' in p or '/Honua.TestKit/' in p for p in refs) or any(token in text for token in ('WebApplicationFactory<', '[IntegrationTest', '[IntegrationTheory'))):
        role = 'mixed'
    return dict(role=role, shardRouted=name.endswith('.UnitTests') or name in {'Honua.Server.Tests', 'Honua.Ai.Tests', 'Honua.Geoprocessing.Cli.Tests'} or (name.startswith('Honua.Protocols.') and name.endswith('.Tests')), runtimeOwners=owners, resources=resources, isolated=role == 'unit',
                coverageRequired=test and role != 'architecture' and (role in {'unit', 'component'} or name.startswith(('Honua.Protocols.', 'Honua.Ai.')) or name in {'Honua.Server.Tests', 'Honua.ProviderSmoke.Tests', 'Honua.Worker.Gdal.Tests'}))


def generated(catalog):
    required = sorted(p for p, entry in catalog['projects'].items() if entry['coverageRequired'])
    props = '<Project>\n  <ItemGroup>\n' + ''.join(f'    <ProjectReference Include="$(MSBuildThisFileDirectory)../{p}" />\n' for p in required) + '  </ItemGroup>\n</Project>\n'
    assemblies = ''.join(Path(p).stem + '.dll\n' for p in required)
    return {'.github/api-surface-projects.props': props, '.github/api-surface-assemblies.txt': assemblies}


def validate_solution_members(root, entries):
    solution = root / 'Honua.sln'
    if not solution.is_file():
        return  # Synthetic catalog fixtures need not supply a solution.
    text = solution.read_text()
    members = {path.replace('\\', '/'): guid for path, guid in re.findall(
        r'Project\("[^"\n]+"\) = "[^"\n]+", "([^"\n]+\.csproj)", "([^"\n]+)"', text)}
    for project in entries:
        if project not in members:
            raise ValueError(f'{project}: catalog project missing from Honua.sln')
        guid = members[project]
        for suffix in ('ActiveCfg', 'Build.0'):
            if f'{guid}.Release|Any CPU.{suffix} = Release|Any CPU' not in text:
                raise ValueError(f'{project}: Honua.sln missing Release build configuration')


def validate_modular_shard_owners(catalog, registry):
    # Only dedicated modular suites opt into this complete source-ownership contract.
    # Legacy shard partitions retain their existing route/filter policy.
    for shard, project in ((s, p) for s in registry['shards'] for p in shard_projects(s)):
        entry = catalog['projects'].get(project)
        if not shard.get('supplemental_source_paths') or not entry or entry['role'] not in {'unit', 'component'}:
            continue
        for owner in entry['runtimeOwners']:
            prefix = Path(owner).parent.as_posix() + '/'
            # A full-owner infrastructure prefix already selects every shard;
            # do not rely on it if a targeted override can bypass run_all.
            covered = any(prefix.startswith(path) for path in shard['paths']) or (
                any(prefix.startswith(path) for path in registry.get('infrastructure_paths', []))
                and not any(override['prefix'].startswith(prefix) or prefix.startswith(override['prefix'])
                            for override in registry.get('targeted_override_prefixes', [])))
            if not covered:
                raise ValueError(f"{shard['shard_name']}: runtime owner missing shard route: {prefix}")


def artifact_projects(root):
    """Inventory every scheduled binary consumer, including foundation and gates."""
    helper = root / 'scripts/ci/managed-test-build.py'
    if not helper.is_file():
        # Synthetic catalog fixtures only contain their declared shard surface.
        return {project for shard in json.loads((root / '.github/ci-shards.json').read_text())['shards']
                for project in shard_projects(shard)}
    return set(json.loads(subprocess.check_output(
        ['python3', str(helper), 'inventory', '--root', str(root)], text=True)))


def workflow_test_projects(root):
    """Projects a workflow or action runs, as a dotnet test argument or through a project variable.

    A run with a narrow filter counts too, so this finds projects without any lane, not tests without one.
    """
    runs_project = re.compile(r'(?:dotnet test|\w*(?:CSPROJ|PROJECT)\w*:)\s+["\']?(tests/dotnet/[\w./-]+\.csproj)')
    sources = [*(root / '.github/workflows').glob('*.yml'), *(root / '.github/actions').glob('*/action.yml')]
    return {project for source in sources for line in source.read_text().splitlines()
            if not line.lstrip().startswith('#') for project in runs_project.findall(line)}


def validate_lanes(root, catalog, registry):
    runner = root / FOUNDATION_RUNNER
    if not runner.is_file():
        return  # Synthetic catalog fixtures need not supply the foundation families.
    foundation = set(subprocess.check_output(['bash', str(runner), 'list-all'], text=True).split())
    sharded = {project for shard in registry['shards'] for project in shard_projects(shard)}
    lanes = foundation | sharded | workflow_test_projects(root)
    for project, entry in catalog['projects'].items():
        if entry['role'] in {'support', 'host'}:
            continue
        if entry.get('notInCi'):
            if project in lanes:
                raise ValueError(f'{project}: catalogued as notInCi, but a CI lane runs it')
        elif project not in lanes:
            raise ValueError(f'{project}: no CI lane runs this test project; route it in .github/ci-shards.json, '
                             f'{FOUNDATION_RUNNER} or a workflow, or give the reason as notInCi')
        elif project in sharded - foundation and entry['role'] not in {'unit', 'component'}:
            raise ValueError(f'{project}: full CI shards leave out Fast tests and no foundation family runs its Fast tests')


def validate(root, catalog):
    entries = catalog['projects']
    validate_solution_members(root, entries)
    if set(entries) != set(discover(root)):
        raise ValueError('Catalog project inventory differs; run test-projects.py update and review new entries')
    for project, entry in entries.items():
        if entry['role'] not in ROLES or not isinstance(entry['isolated'], bool) or not isinstance(entry['coverageRequired'], bool):
            raise ValueError(f'{project}: invalid role or flags')
        refs = closure(root, project)
        if project == 'tests/dotnet/Honua.Architecture.SourceTests/Honua.Architecture.SourceTests.csproj':
            allowed = {project, 'tests/dotnet/Honua.TestKit.Abstractions/Honua.TestKit.Abstractions.csproj', 'src/Honua.Analyzers/Honua.Analyzers.csproj'}
            if entry['role'] != 'architecture' or entry['coverageRequired'] or entry['runtimeOwners'] or entry['resources'] or entry['isolated']:
                raise ValueError(f'{project}: source architecture guards must remain resource-free architecture checks')
            if not refs <= allowed:
                raise ValueError(f'{project}: source architecture guards reference runtime or executable test projects')
        # Only the canonical full-coverage collector may load executable test assemblies.
        collector = project == 'tests/dotnet/Honua.Architecture.Tests/Honua.Architecture.Tests.csproj' and entry['role'] == 'architecture'
        if not collector:
            for reference in sorted(refs - {project}):
                if reference in entries and entries[reference]['role'] not in {'support', 'host'}:
                    raise ValueError(f'{project}: executable test dependency {reference} (including transitive support dependencies)')
        if not set(entry['runtimeOwners']) <= refs:
            raise ValueError(f'{project}: runtime owner outside dependency closure')
        if entry['role'] == 'component':
            for reference in refs - {project}:
                if '/Honua.Server/' in reference or '/Honua.TestKit/' in reference:
                    raise ValueError(f'{project}: component references full host infrastructure {reference}')
                if reference.startswith('src/') and 'Honua.Protocols.' in reference and reference not in entry['runtimeOwners']:
                    raise ValueError(f'{project}: component references unreviewed protocol {reference}')
        if not entry['isolated']:
            continue
        if entry['role'] != 'unit' or entry['resources']:
            raise ValueError(f'{project}: isolated unit cannot require external resources')
        allowed = set(entry['runtimeOwners'])
        for reference in refs - {project}:
            if reference.startswith('tests/') and not any('/' + name + '/' in reference for name in ('Honua.TestKit.Abstractions', 'Honua.TestKit.Core')):
                raise ValueError(f'{project}: isolated unit references test/integration project {reference}')
            if reference.startswith('src/') and (('/Honua.Server/' in reference) or ('Honua.Protocols.' in reference and reference not in allowed)):
                raise ValueError(f'{project}: forbidden runtime dependency {reference}')
        for reference in refs:
            packages = [e.get('Include', '') for tree, _base in build_documents(root, reference) for e in tree.findall('.//PackageReference')]
            if any('Testcontainers' in package or package == 'Microsoft.AspNetCore.Mvc.Testing' for package in packages):
                raise ValueError(f'{project}: integration package in isolated unit closure {reference}')
        core_kit = next((p for p in refs if '/Honua.TestKit.Core/' in p), None)
        if core_kit:
            pure_names = {'Honua.TestKit.Core', 'Honua.TestKit.Abstractions', 'Honua.Core', 'Honua.Core.Abstractions', 'Honua.Geometry', 'Honua.Analyzers'}
            if any(Path(p).stem not in pure_names for p in closure(root, core_kit)):
                raise ValueError(f'{project}: TestKit.Core has impure transitive dependencies')
        text = '\n'.join((root / p).read_text(errors='replace') for dependency in refs if dependency == project or '/Honua.TestKit.Core/' in dependency for p in sources(root, dependency))
        if any(token in text for token in ('Testcontainers', 'PostgresFixture', 'WebApplicationFactory<', '[IntegrationTest', '[IntegrationTheory')):
            raise ValueError(f'{project}: integration infrastructure in isolated unit sources (including links)')
    shard_path = root / '.github/ci-shards.json'
    if shard_path.is_file():
        registry = json.loads(shard_path.read_text())
        validate_modular_shard_owners(catalog, registry)
        validate_lanes(root, catalog, registry)
        registry_path = root / '.github/server-test-artifact-projects.json'
        if not registry_path.is_file():
            raise ValueError('Missing shard artifact inventory; run update')
        routed = artifact_projects(root)
        registered = {entry['csproj'] for entry in json.loads(registry_path.read_text())['projects']}
        if registered != routed:
            raise ValueError('Stale shard artifact inventory; run update')
    for path, content in generated(catalog).items():
        if not (root / path).is_file() or (root / path).read_text() != content:
            raise ValueError(f'{path}: stale generated coverage inventory; run update')


def selects_every_isolated_unit(path):
    """Shared build files and executable CI inputs reach every unit.

    Markdown under scripts/ci/ is documentation. A template edit next to a
    server test must not rebuild every isolated unit project.
    """
    if Path(path).name in {'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json', 'NuGet.config', 'Honua.sln'}:
        return True
    if path.startswith('.github/'):
        return True
    return path.startswith('scripts/ci/') and not path.endswith('.md')


def plan(root, catalog, changed):
    selected = []
    broad = any(selects_every_isolated_unit(p) for p in changed)
    reasons = []
    eligible_inputs = set()
    eligible_directories = []
    candidates = []
    reference_inputs = {}
    project_closures = {}
    for project, entry in catalog['projects'].items():
        if entry['role'] != 'unit' or not entry['isolated']:
            continue
        refs = closure(root, project)
        project_closures[project] = refs
        for reference in refs:
            if reference not in reference_inputs:
                reference_inputs[reference] = sources(root, reference) | set(items(root, reference, 'Content')) | set(items(root, reference, 'EmbeddedResource'))
        inputs = set().union(*(reference_inputs[p] for p in refs)) | refs
        directories = [(root / p).parent.relative_to(root).as_posix() + '/' for p in refs]
        eligible_inputs |= inputs
        eligible_directories.extend(directories)
        candidates.append((project, inputs, directories))
    # Known non-unit test sources are handled by the canonical shard router.
    # They are not unknown runtime inputs; unit-linked consumers still match
    # their own inputs below. Keep unregistered tests and src/eng fail-closed.
    nonunit_sources = set()
    nonunit_directories = []
    for project, entry in catalog['projects'].items():
        if entry['role'] not in {'mixed', 'component', 'integration', 'architecture'}:
            continue
        nonunit_sources.update(p for p in sources(root, project) if p.startswith('tests/'))
        nonunit_directories.append((root / project).parent.relative_to(root).as_posix() + '/')
    known_nonunit = {p for p in changed if p.startswith('tests/') and p.endswith('.cs')
                     and (p in nonunit_sources or any(p.startswith(d) for d in nonunit_directories))}
    unknown = [p for p in changed if p not in known_nonunit and (p.startswith(('src/', 'tests/', 'eng/')) or Path(p).suffix in {'.props', '.targets'}) and p not in eligible_inputs and not any(p.startswith(d) for d in eligible_directories)]
    if unknown:
        broad = True
        reasons.append('Unaccounted source/test/build inputs select all eligible units: ' + ', '.join(unknown))
    for project, inputs, directories in candidates:
        if broad or any(p in inputs or any(p.startswith(d) for d in directories) for p in changed):
            selected.append(project)
    dependencies = sorted(set().union(*(project_closures[p] for p in selected)) if selected else set())
    return {'schema': 'honua.unit-feedback/v1', 'feedbackOnly': True, 'validatesPullRequest': False,
            'selectedProjects': sorted(selected), 'forwardBuildClosure': dependencies,
            'selectionReasons': reasons,
            'commands': ([['dotnet', 'build', '<temporary-unit-selection.slnf>', '--configuration', 'Release', '-p:TreatWarningsAsErrors=true', '-p:UseSharedCompilation=false']] if selected else []) + [['dotnet', 'test', p, '--no-build', '--no-restore', '--configuration', 'Release'] for p in sorted(selected)],
            'fullGatesRequired': True, 'shardRoutingAuthority': '.github/ci-shards.json'}


def gate_fast_projects(catalog, completed=()):
    # Unconditional, like the original Server Fast smoke: source moves must not
    # drop required coverage on an unrelated/docs-only change.
    return sorted(p for p, entry in catalog['projects'].items()
                  if entry['role'] == 'unit' and entry['isolated'] and p not in completed)


def gate_fast_actions(projects):
    return [{'project': project,
             'filter': ('Tier=Fast&FullyQualifiedName!~McpTaxonomyAlignmentTests&FullyQualifiedName!~CapabilityRegistryConformanceTests'
                        if Path(project).stem == 'Honua.Ai.UnitTests' else 'Tier=Fast'),
             'maxCpuCount': 1} for project in projects]


def execute_gate_fast(root, projects):
    for action in gate_fast_actions(projects):
        project = action['project']
        snapshot = os.environ.get('HONUA_TEST_QUARANTINE_FILE')
        if snapshot and os.environ.get('HONUA_TEST_QUARANTINE_OBSERVE') != 'true':
            from flake_quarantine import exclude_filter, load_snapshot
            action['filter'] = exclude_filter(action['filter'], load_snapshot(snapshot), project)
        subprocess.run(['dotnet', 'test', project, '--no-build', '--no-restore',
                        '--configuration', 'Release', '--filter',
                        action['filter'],
                        '--logger', 'trx;LogFileName=lean-fast-' + Path(project).stem + '.trx',
                        '--logger', 'console;verbosity=minimal',
                        '--results-directory', str(root / 'artifacts/test-results')],
                       cwd=root, check=True)


def execute(root, result):
    if not result['selectedProjects']:
        return
    solution = root / 'Honua.sln'
    if not solution.is_file():
        raise ValueError('Combined feedback build requires Honua.sln')
    with tempfile.TemporaryDirectory(prefix='.honua-unit-feedback-', dir=root) as temporary:
        selection = Path(temporary) / 'units.slnf'
        selection.write_text(json.dumps({'solution': {'path': str(solution), 'projects': result['selectedProjects']}}))
        for planned in result['commands']:
            command = [str(selection) if arg == '<temporary-unit-selection.slnf>' else arg for arg in planned]
            subprocess.run(command, cwd=root, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('operation', choices=['update', 'validate', 'plan', 'run', 'role', 'gate-fast-projects', 'gate-fast-actions', 'gate-fast'])
    parser.add_argument('--project')
    parser.add_argument('--completed-full-suite', action='append', default=[], choices=[
        'tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj',
        'tests/dotnet/Honua.Core.Security.Tests/Honua.Core.Security.Tests.csproj'])
    parser.add_argument('--root', type=Path, default=ROOT)
    parser.add_argument('--base', default='origin/trunk')
    parser.add_argument('--changed', action='append')
    args = parser.parse_args()
    root = args.root.resolve()
    path = root / CATALOG
    catalog = json.loads(path.read_text()) if path.exists() else {'schema': 'honua.test-projects/v1', 'projects': {}}
    if args.operation == 'role':
        project = Path(args.project)
        if project.is_absolute():
            project = project.resolve().relative_to(root)
        print(catalog['projects'][project.as_posix()]['role'])
        return
    if args.operation == 'update':
        catalog['projects'] = {p: catalog['projects'].get(p) or proposed(root, p) for p in discover(root)}
        path.write_text(json.dumps(catalog, indent=2) + '\n')
        for relative, content in generated(catalog).items():
            (root / relative).write_text(content)
        registry_path = root / '.github/server-test-artifact-projects.json'
        if registry_path.is_file():
            registry = json.loads(registry_path.read_text())
            shard_file = root / '.github/ci-shards.json'
            routed = artifact_projects(root)
            registry['projects'] = [entry for entry in registry['projects'] if entry['csproj'] in routed]
            known = {entry['csproj'] for entry in registry['projects']}
            for project in sorted(routed - known):
                registry['projects'].append({'csproj': project, 'artifact_suffix': Path(project).stem.lower().replace('.', '-'), 'proof_filter': 'FullyQualifiedName~Honua'})
            registry_path.write_text(json.dumps(registry, indent=2) + '\n')
        print('Updated inventory; review roles, runtimeOwners, resources and isolation before commit.')
        return
    validate(root, catalog)
    if args.operation == 'validate':
        return
    if args.operation in {'gate-fast-projects', 'gate-fast-actions', 'gate-fast'}:
        projects = gate_fast_projects(catalog, args.completed_full_suite)
        if args.operation == 'gate-fast-projects':
            print('\n'.join(projects))
        elif args.operation == 'gate-fast-actions':
            print(json.dumps(gate_fast_actions(projects)))
        else:
            execute_gate_fast(root, projects)
        return
    changed = args.changed
    if changed is None:
        script_dir = str(Path(__file__).resolve().parent)
        if script_dir not in sys.path:
            sys.path.insert(0, script_dir)
        import local_change_manifest
        changed = local_change_manifest.read_local_manifest(root, args.base)
    result = plan(root, catalog, changed)
    print(json.dumps(result, indent=2), flush=True)
    if args.operation == 'run':
        execute(root, result)
        print('Unit feedback complete. Full PR gates remain required.')


if __name__ == '__main__':
    try:
        main()
    except (ValueError, OSError, ET.ParseError, subprocess.CalledProcessError, KeyError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(2)
