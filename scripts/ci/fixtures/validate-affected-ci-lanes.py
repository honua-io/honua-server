#!/usr/bin/env python3
"""Guard expensive trailing lanes without changing selection or PR/full coverage."""
import importlib.util
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

import yaml

ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location('affected_ci_lanes', ROOT / 'scripts/ci/affected-ci-lanes.py')
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)
TRAILING_SPEC = importlib.util.spec_from_file_location(
    'trailing_selection', ROOT / 'scripts/ci/trailing_selection.py')
TRAILING = importlib.util.module_from_spec(TRAILING_SPEC)
TRAILING_SPEC.loader.exec_module(TRAILING)


class AffectedLaneTests(unittest.TestCase):
    def test_pr_gate_postgres_lane_runs_for_seeds_migrations_provider_and_sql(self):
        for path in ['tests/seed/base-schema.sql', 'tests/seed/client-compat-auth-wave1.yaml',
                     'src/Honua.Server/Migrations/262_KeepSourceCatalogInMetadataDatabase.sql',
                     'src/Honua.Db/Postgres/Features/Admin/PostgreSqlLayerPublishingService.cs',
                     'src/Honua.Db/Postgres.Shared/PostgresConnectionFactory.cs',
                     'src/Honua.Db/Postgres/Migrations/001_Core.sql',
                     'tests/dotnet/Honua.Db.Postgres.Tests/Features/Import/ImportTests.cs',
                     'src/Honua.Server/Features/Catalog/Sql/catalog_layers.sql',
                     'scripts/ci/run-postgres-compat-tests.sh']:
            with self.subTest(path=path):
                self.assertTrue(MODULE.select_pr_gate([path])['postgres'])

    def test_pr_gate_aot_lane_runs_for_projects_packages_json_contexts_and_the_host(self):
        for path in ['src/Honua.Server/Honua.Server.csproj', 'src/Honua.Db/Postgres/Honua.Postgres.csproj',
                     'Directory.Packages.props', 'src/Honua.Server/Serialization/HonuaJsonContext.cs',
                     'src/Honua.Protocols/Stac/StacJsonContext.Generated.cs', 'src/Honua.Server/Program.cs',
                     'scripts/ci/aot-publish-smoke.sh', 'docker/Dockerfile.aot',
                     'eng/nuget-locks/honua-server.aot-postgis.linux-x64.lock.json',
                     'src/Honua.Server/aot-package-trim-warning-allowlist.txt',
                     'scripts/docker/server-lock-args.sh']:
            with self.subTest(path=path):
                self.assertTrue(MODULE.select_pr_gate([path])['aot'])

    def test_pr_gate_protocol_profiles_lane_runs_for_server_protocols_and_profile_props(self):
        for path in ['src/Honua.Server/Features/Admin/ReplicaManagementEndpoints.cs',
                     'src/Honua.Protocols/GeoServices/FeatureServer/Handler.cs',
                     'src/Honua.Protocols/OgcApi/Features/OgcFeaturesQueryHandler.cs',
                     'eng/Honua.ProtocolProfiles.props',
                     'eng/protocol-profiles.v1.json',
                     'scripts/ci/protocol-profile-selection.py',
                     'scripts/ci/build-selected-protocol-profiles.py']:
            with self.subTest(path=path):
                self.assertTrue(MODULE.select_pr_gate([path])['protocol_profiles'])
        workflow = yaml.load((ROOT / '.github/workflows/pr-gate.yml').read_text(), Loader=yaml.BaseLoader)
        jobs = workflow['jobs']
        job = jobs['protocol-profiles']
        self.assertIn("needs.affected-shards-select.outputs.protocol_profiles == 'true'", job['if'])
        self.assertIn('protocol-profiles', jobs['required']['needs'])
        scripts = '\n'.join(step.get('run', '') for step in job['steps'])
        self.assertIn('protocol-profile-selection.py', scripts)
        self.assertIn('build-selected-protocol-profiles.py', scripts)
        self.assertIn('"gsr"', scripts)
        self.assertIn('"ogc-api"', scripts)

    def test_pr_gate_lanes_cost_ordinary_pull_requests_nothing(self):
        for paths in [['docs/guides/publish/README.md'],
                      ['tests/dotnet/Honua.Server.Tests/Features/Admin/LayerTests.cs'],
                      ['tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj'],
                      ['samples/Quickstart/Program.cs'], ['Directory.Build.props'],
                      ['src/Honua.Db/SqlServer/SqlServerProvider.cs'], ['docker/cite/shared/seed/seed.sql'],
                      ['.github/workflows/pr-gate.yml'],
                      ['eng/nuget-locks/honua-server.serving-postgis.linux-x64.lock.json']]:
            with self.subTest(paths=paths):
                self.assertFalse(any(MODULE.select_pr_gate(paths).values()))
        stac = MODULE.select_pr_gate(['src/Honua.Protocols/Stac/SearchEndpoints.cs'])
        self.assertFalse(stac['postgres'])
        self.assertFalse(stac['aot'])
        self.assertTrue(stac['protocol_profiles'])

    def test_pr_gate_lanes_run_when_the_diff_is_unavailable(self):
        with tempfile.TemporaryDirectory() as directory:
            completed = subprocess.run([sys.executable, str(ROOT / 'scripts/ci/affected-ci-lanes.py'),
                                        '--range', 'no-such-base..HEAD', '--pr-gate'],
                                       cwd=directory, capture_output=True, text=True, check=True)
        self.assertEqual(completed.stdout.strip(), 'pr_gate_lanes={"postgres":true,"aot":true,"protocol_profiles":true,"js_typecheck":true}')

    def test_pr_gate_lanes_gate_their_jobs_and_the_required_context(self):
        workflow = yaml.load((ROOT / '.github/workflows/pr-gate.yml').read_text(), Loader=yaml.BaseLoader)
        jobs = workflow['jobs']
        select = jobs['affected-shards-select']
        step = next(item for item in select['steps'] if item.get('id') == 'pr-gate-lanes')
        self.assertIn('scripts/ci/affected-ci-lanes.py --range HEAD^1..HEAD --pr-gate', step['run'])
        for job_id, lane, output in (('postgres-compat', 'postgres', 'postgres_compat'),
                                     ('aot-publish-smoke', 'aot', 'aot_publish_smoke')):
            with self.subTest(job=job_id):
                self.assertIn(f'"{lane}":true', select['outputs'][output])
                self.assertIn(f"needs.affected-shards-select.outputs.{output} == 'true'", jobs[job_id]['if'])
                self.assertIn(job_id, jobs['required']['needs'])
        ci = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)
        baseline = re.search(r"POSTGRES_BASELINE='\[\{[^']*\"pg_service_image\":\"([^\"]+)\"",
                             (ROOT / '.github/workflows/ci.yml').read_text()).group(1)
        self.assertEqual(jobs['postgres-compat']['services']['postgres']['image'], baseline)
        runner = 'scripts/ci/run-postgres-compat-tests.sh'
        self.assertIn(runner, [item.get('run') for item in ci['jobs']['postgres-compat']['steps']])
        self.assertIn(runner, [item.get('run') for item in jobs['postgres-compat']['steps']])
        smoke = [item.get('run', '') for item in jobs['aot-publish-smoke']['steps']]
        self.assertTrue(any(command.startswith('scripts/ci/aot-publish-smoke.sh') for command in smoke))

    def test_aot_publish_smoke_uses_the_image_profile(self):
        dockerfile = (ROOT / 'docker/Dockerfile.aot').read_text()
        smoke = (ROOT / 'scripts/ci/aot-publish-smoke.sh').read_text()
        profile_line = next(line for line in dockerfile.splitlines() if line.strip().startswith('set -- "-p:HonuaStoreProfile='))
        defaults = re.findall(r'"(-p:[A-Za-z]+)=(?:\$\{[A-Z_]+:-([^}]+)\}|([^"$]+))"', profile_line)
        self.assertGreaterEqual(len(defaults), 5)
        for name, default, literal in defaults:
            with self.subTest(property=name):
                self.assertIn(f'{name}={default or literal}', smoke)
        for fixed in ('-p:InvariantGlobalization=true', '-p:PublishAot=true', '-p:StripSymbols=true',
                      'server-lock-args.sh aot', 'check-aot-package-trim-warnings.sh'):
            with self.subTest(fixed=fixed):
                self.assertIn(fixed, dockerfile)
                self.assertIn(fixed, smoke)
        self.assertIn('amd64) RUNTIME_ID="linux-x64"; OPT_PREF="Speed"', dockerfile)
        for preference in ('-p:OptimizationPreference=Speed', '-p:IlcOptimizationPreference=Speed', '--runtime linux-x64'):
            self.assertIn(preference, smoke)

    def test_unknown_shared_and_empty_changes_fail_closed(self):
        for paths in [[], ['unknown-input'], ['Directory.Build.props'],
                      ['src/Honua.Core/Core/Types.cs'], ['src/Honua.Hosting/Startup.cs'],
                      ['src/Honua.Server/Startup/JsonContextRegistration.cs'],
                      ['src/Honua.Server/EndpointRegistry.cs'],
                      ['tests/seed/base-schema.sql'], ['tests/seed/client-compat-v1.sql']]:
            with self.subTest(paths=paths):
                self.assertTrue(all(MODULE.select(paths).values()))

    def test_embedded_skills_select_source_lanes_and_certification_selects_none(self):
        measured = ['certification/bounded-roster/run-roster.sh',
                    'certification/client-protocol-requirements.v1.json',
                    'scripts/certification/verify-client-certification-receipts.py',
                    'docs/gis/data/operation-capability.v1.json',
                    '.github/workflows/client-roster-certification.yml',
                    'tests/dotnet/Honua.Architecture.Tests/FeatureCatalog/SceneAdminCapabilityMappingTests.cs']
        self.assertFalse(any(MODULE.select(measured).values()))
        skills = MODULE.select(['skills/honua-ops/SKILL.md'])
        self.assertEqual(skills, MODULE.select(['src/Honua.Ai/skills/honua-ops/SKILL.md']))
        self.assertEqual({lane for lane, enabled in skills.items() if enabled},
                         {'aot', 'docker', 'mcp', 'postgres', 'runtime'})
        self.assertTrue(all(MODULE.select(['certificates/new.json']).values()))

    def test_shared_setup_actions_keep_their_consumers(self):
        server = MODULE.select(['.github/actions/setup-honua-server/action.yml'])
        self.assertEqual(
            {lane for lane, enabled in server.items() if enabled},
            {'browser', 'mcp', 'postgres'},
        )
        mcp = MODULE.select(['.github/actions/setup-honua-mcp/action.yml'])
        self.assertEqual(
            {lane for lane, enabled in mcp.items() if enabled},
            {'mcp', 'postgres'},
        )

    def test_composite_action_selection_handles_unused_nested_and_fail_closed(self):
        self.assertFalse(any(MODULE.select(['.github/actions/format-check/action.yml']).values()))
        self.assertEqual(
            {lane for lane, enabled in MODULE.select(['.github/actions/managed-test-artifacts/action.yml']).items() if enabled},
            {'runtime'},
        )
        dotnet = MODULE.select(['.github/actions/setup-dotnet-ci/action.yml'])
        self.assertEqual(
            {lane for lane, enabled in dotnet.items() if enabled},
            {'aot', 'browser', 'mcp', 'postgres', 'python', 'runtime'},
        )
        for fail_closed_path in [
            '.github/actions/does-not-exist/action.yml',
            '.github/actions/README.md',
        ]:
            with self.subTest(path=fail_closed_path):
                self.assertTrue(all(MODULE.select([fail_closed_path]).values()))
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / '.github/workflows').mkdir(parents=True)
            (root / '.github/workflows/ci.yml').write_text((ROOT / '.github/workflows/ci.yml').read_text())
            broken = root / '.github/actions/broken'
            broken.mkdir(parents=True)
            (broken / 'action.yml').write_text('runs: [unterminated\n')
            self.assertTrue(all(MODULE.select(['.github/actions/broken/action.yml'], repo_root=root).values()))

    def test_cyclic_composite_actions_terminate_and_select_consuming_lane(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / '.github/workflows').mkdir(parents=True)
            (root / '.github/workflows/ci.yml').write_text(
                'jobs:\n'
                + ''.join(
                    f'  {job_id}:\n    steps:\n      - uses: ./.github/actions/cycle-a\n'
                    if lane == 'runtime'
                    else f'  {job_id}:\n    steps: []\n'
                    for lane, job_ids in MODULE.LANE_JOBS.items()
                    for job_id in job_ids
                )
            )
            for name, target in [('cycle-a', 'cycle-b'), ('cycle-b', 'cycle-a')]:
                action_dir = root / '.github/actions' / name
                action_dir.mkdir(parents=True)
                (action_dir / 'action.yml').write_text(
                    f'runs:\n  using: composite\n  steps:\n    - uses: ./.github/actions/{target}\n'
                )
            cyclic = MODULE.select(['.github/actions/cycle-b/action.yml'], repo_root=root)
            self.assertEqual({lane for lane, enabled in cyclic.items() if enabled}, {'runtime'})

    def test_lane_jobs_exist_in_ci_yml_and_gate_on_their_lane(self):
        jobs = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)['jobs']
        self.assertEqual(set(MODULE.LANE_JOBS), set(MODULE.LANES))
        mapped_jobs = {}
        for lane, job_ids in MODULE.LANE_JOBS.items():
            self.assertTrue(job_ids, f'Lane {lane} must map to at least one ci.yml job')
            gate_token = f'fromJson(needs.changes.outputs.specialized_lanes).{lane}'
            for job_id in job_ids:
                self.assertIn(job_id, jobs)
                self.assertIn(gate_token, jobs[job_id].get('if', ''))
                mapped_jobs[job_id] = lane
        for job_id, job in jobs.items():
            condition = job.get('if', '')
            if 'specialized_lanes).' in condition:
                self.assertIn(job_id, mapped_jobs, f'ci.yml job {job_id} gates on specialized_lanes but is missing from LANE_JOBS')

    def test_styling_and_mcp_seed_keep_direct_consumers(self):
        self.assertTrue(MODULE.select(['src/Honua.Server/Features/Styling/StyleEndpoints.cs'])['browser'])
        self.assertTrue(MODULE.select(['tests/seed/mcp.yaml'])['mcp'])

    def test_shared_seeds_keep_all_compatibility_consumers(self):
        for path in ['tests/seed/client-compat-v1.sql', 'tests/seed/base-schema.sql']:
            with self.subTest(path=path):
                self.assertTrue(all(MODULE.select([path]).values()))

    def test_scoped_unit_change_does_not_start_compatibility_fanout(self):
        self.assertFalse(any(MODULE.select(['tests/dotnet/Honua.Server.Tests/Utilities/ParserTests.cs']).values()))

    def test_each_lane_selects_its_own_inputs(self):
        inputs = {
            'aot': 'tests/native/AotSmoke.cs', 'docker': 'docker/Dockerfile',
            'postgres': 'src/Honua.Db/Postgres/Query.cs',
            'browser': 'tests/js-browser/maplibre.spec.ts',
            'python': 'tests/python/test_query.py', 'mcp': 'src/Honua.Ai/Features/Grounding/Tool.cs',
            'quickstart': 'scripts/docker/quickstart.sh',
            'runtime': 'scripts/ci/run-import-export-fidelity-proof.py',
        }
        for lane, path in inputs.items():
            with self.subTest(lane=lane):
                self.assertTrue(MODULE.select([path])[lane])

    def test_runtime_and_publish_inputs_keep_native_and_container_verification(self):
        for path in ['src/Honua.Protocols/Stac/SearchEndpoints.cs',
                     'src/Honua.Protocols/Stac/Honua.Protocols.Stac.csproj',
                     'src/Honua.Scene/SceneUrls.cs']:
            with self.subTest(path=path):
                selected = MODULE.select([path])
                self.assertTrue(selected['aot'])
                self.assertTrue(selected['docker'])

    def test_aot_lane_ignores_non_src_projects_and_keeps_scene_fixture_check(self):
        for path in ['docker/worker-customcode-dotnet/harness/warm/Harness.csproj',
                     'tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj']:
            with self.subTest(non_src_project=path):
                selected = MODULE.select([path])
                self.assertFalse(selected['aot'])
                self.assertFalse(selected['postgres'])
        for path in ['src/Honua.Server/Honua.Server.csproj',
                     'tests/native/AotSmoke.cs',
                     'src/Honua.Server/rd.xml',
                     'scripts/ci/verify-scene-fixture-publication.py',
                     'tests/python/test_scene_fixture_publication.py']:
            with self.subTest(aot_input=path):
                self.assertTrue(MODULE.select([path])['aot'])

    def test_runtime_lane_selects_proof_inputs_and_skips_unrelated_scripts(self):
        for path in [
            'src/Honua.Server/Program.cs',
            'docker/worker-gdal/Dockerfile',
            'docker/runtime/entrypoint.sh',
            'tests/fixtures/sample.gpkg',
            'tests/dotnet/Honua.Server.Tests/Features/Geoprocessing/Execution/LayerSourceExecutionProofTests.cs',
            'tests/dotnet/Honua.Server.Tests/Features/Eval/McpQueryWildcardPostgresIntegrationTests.cs',
            'tests/dotnet/Honua.Server.Tests/Infrastructure/TestServerFixture.cs',
            'tests/dotnet/Honua.Server.Tests/Features/Export/Writers/IndependentVectorExportFixtureTests.cs',
            'tests/dotnet/Honua.Db.Postgres.Tests/Features/Import/StreamingFileImportStagingTableTests.cs',
            'tests/dotnet/Honua.Db.Postgres.Tests/Features/Security/StoreProfileWritePolicyTests.cs',
            'tests/dotnet/Honua.Core.Tests/Features/Security/StoreProfileWritePolicyTests.cs',
            'tests/python/unit/test_import_export_fidelity_proof.py',
            'tests/python/unit/test_diff_baselines.py',
            'tests/baselines/client-compat/qgis/sample.cert.json',
            'docs/gis/data/client-certification-matrix.v1.json',
            'docs/gis/CROSS_CLIENT_CERTIFICATION_MATRIX.md',
            'scripts/client-compat/diff-baselines.py',
            'scripts/ci/fixtures/import-export-fidelity-baseline.json',
            'scripts/ci/run-import-export-fidelity-proof.py',
            'scripts/ci/decode-vector-export-proof.py',
        ]:
            with self.subTest(runtime_input=path):
                self.assertTrue(MODULE.select([path])['runtime'])
        self.assertFalse(MODULE.select([
            'scripts/ci/affected-ci-lanes.py',
            'tests/python/unit/test_other.py',
        ])['runtime'])
        jobs = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)['jobs']
        runtime_if = jobs['runtime-proofs']['if']
        self.assertIn("needs.changes.outputs.full_ci == 'true'", runtime_if)
        self.assertIn('fromJson(needs.changes.outputs.specialized_lanes).runtime', runtime_if)
        self.assertIn('changes', jobs['runtime-proofs']['needs'])
        gate_env = jobs['ci-gate']['steps'][0]['env']
        self.assertIn('fromJson(needs.changes.outputs.specialized_lanes).runtime', gate_env['REQUIRE_RUNTIME_PROOFS'])
        self.assertIn("needs.changes.outputs.full_ci == 'true'", gate_env['REQUIRE_RUNTIME_PROOFS'])

    def test_mcp_backend_changes_keep_certification(self):
        for path in ['src/Honua.Server/Features/Protocols/Grpc/HonuaFeatureService.cs',
                     'src/Honua.Server/Features/FeatureServer/Query.cs',
                     'src/Honua.Protocols/Stac/SearchEndpoints.cs']:
            with self.subTest(path=path):
                self.assertTrue(MODULE.select([path])['mcp'])

    def test_protocol_adapters_select_wire_compatibility(self):
        selected = MODULE.select(['src/Honua.Server/Features/Protocols/OgcFeatures/Query.cs'])
        self.assertTrue(selected['browser'])
        self.assertTrue(selected['python'])

    def test_shared_browser_harness_and_seed_changes_run_browser_suites(self):
        for path in ['tests/shared/js-bootstrap.ts', 'tests/seed/browser-compat.yaml']:
            with self.subTest(path=path):
                self.assertTrue(MODULE.select([path])['browser'])

    def test_compatibility_prerequisites_still_run(self):
        for path in ['src/Honua.Server/Program.cs', 'src/Honua.Ai/Features/Grounding/Tool.cs']:
            self.assertTrue(MODULE.select([path])['postgres'])

    def test_missing_diff_and_full_modes_run_all(self):
        for mode in ['true', 'false']:
            result = subprocess.run([sys.executable, str(ROOT / 'scripts/ci/affected-ci-lanes.py'),
                                     '--range', 'not-a-real-reference..HEAD', '--selective', mode],
                                    cwd=ROOT, text=True, capture_output=True, check=True)
            self.assertNotIn('false', result.stdout)

    def test_effective_full_ci_forces_whole_solution_producer(self):
        ci = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)
        step = next(step for step in ci['jobs']['build']['steps'] if step.get('id') == 'affected')
        self.assertEqual('${{ needs.changes.outputs.full_ci }}', step['env'].get('FULL_CI'))
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            scripts = root / 'scripts/ci'
            scripts.mkdir(parents=True)
            compute = scripts / 'compute-affected-projects.sh'
            compute.write_text('#!/bin/bash\n[[ "$FULL_CI" != true ]] || exit 99\necho tests/Example.csproj\n')
            compute.chmod(0o755)
            (scripts / 'protocol-profile-selection.py').write_text('print("{}")')
            for full_ci, expected in [('true', 'full'), ('false', 'affected')]:
                with self.subTest(full_ci=full_ci):
                    output = root / 'output'
                    output.write_text('')
                    env = dict(os.environ, FULL_CI=full_ci, RUNNER_TEMP=temporary, GITHUB_OUTPUT=str(output))
                    subprocess.run(['bash', '-e', '-c', step['run']], cwd=root, env=env,
                                   capture_output=True, text=True, check=True)
                    self.assertIn('mode=' + expected, output.read_text())

    def test_workflow_preserves_slow_first_build_reuse_and_full_fallback(self):
        ci = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)
        jobs = ci['jobs']
        checkout = next(step for step in jobs['build']['steps'] if 'actions/checkout@' in step.get('uses', ''))
        self.assertEqual('0', checkout.get('with', {}).get('fetch-depth'))
        scripts = '\n'.join(step.get('run', '') for step in jobs['targeted-shards']['steps'])
        self.assertIn('sort_by(-.dispatch_rank)', scripts)
        self.assertIn('build', jobs['server-tests']['needs'])
        parallelism = jobs['server-tests']['strategy']['max-parallel']
        self.assertEqual('${{ inputs.selective_base && '
                         'fromJson(needs.targeted-shards.outputs.affected_max_parallel) || 16 }}', parallelism)
        self.assertNotIn('full_ci', parallelism,
                         'Full coverage must not expand an affected run beyond its runner budget')
        compute = next(step for step in jobs['targeted-shards']['steps'] if step.get('id') == 'compute')
        self.assertIn('python3 scripts/ci/trailing_selection.py)" >> "$GITHUB_OUTPUT"', compute['run'])
        self.assertIn('--schedule-shards', compute['run'])
        self.assertEqual(
            "${{ steps.compute.outputs.schedule_shards }}",
            jobs['targeted-shards']['outputs']['schedule_shards'])
        self.assertIn(
            "needs.targeted-shards.outputs.schedule_shards != 'false'",
            jobs['server-tests']['if'])
        self.assertEqual(
            "${{ steps.filter.outputs.core_package }}",
            jobs['changes']['outputs']['core_package'])
        self.assertIn(
            "needs.changes.outputs.core_package == 'true'",
            jobs['core-package-compatibility']['if'])
        step = next(step for step in jobs['changes']['steps'] if step.get('id') == 'specialized')
        self.assertIn("trailing_selective == 'true'", step['env']['SELECTIVE'])
        self.assertIn("full_ci != 'true'", step['env']['SELECTIVE'])
        for job in ['js-integration-tests', 'maplibre-compat',
                    'docker-build', 'python-integration-tests', 'mcp-certification', 'quickstart-console-smoke']:
            self.assertIn('inputs.selective_base &&', jobs[job]['if'])
            self.assertIn("full_ci == 'true'", jobs[job]['if'])

    def test_selective_smoke_skip_is_proved_and_selected_lanes_still_run(self):
        jobs = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)['jobs']
        summary = next(step for step in jobs['test-all']['steps'] if step.get('name') == 'Check required test job results')
        receipts = next(step for step in jobs['test-all']['steps'] if step.get('name') == 'Verify server shard execution receipts')
        receipt_download = next(step for step in jobs['test-all']['steps'] if step.get('name') == 'Download server shard receipts')
        self.assertIn("schedule_shards != 'false'", receipt_download['if'])
        self.assertIn('no_shards_selected', receipts['env']['SELECT_REASON'])
        compute = next(step for step in jobs['targeted-shards']['steps'] if step.get('id') == 'compute')
        self.assertIn('needs.changes.outputs.full_ci', compute['run'])
        self.assertIn('SCHEDULE_SHARDS', summary['run'])
        self.assertIn('!= skipped', summary['run'])
        self.assertIn('!cancelled() && !failure()', jobs['aot-build']['if'])
        self.assertIn('!cancelled() && !failure()', jobs['mcp-certification']['if'])


class ShardWidthTests(unittest.TestCase):
    def affected_width(self, shards):
        result = subprocess.run(
            [sys.executable, str(ROOT / 'scripts/ci/trailing_selection.py')],
            input='[' + ','.join('{}' for _ in range(shards)) + ']',
            capture_output=True, text=True, check=True)
        return int(result.stdout)

    def test_narrow_affected_runs_keep_pr_safe_width(self):
        self.assertEqual(2, self.affected_width(1))
        self.assertEqual(2, self.affected_width(30))

    def test_broad_affected_runs_double_width_without_reaching_full(self):
        self.assertEqual(2, self.affected_width(31))
        self.assertEqual(2, self.affected_width(134))

    def test_selective_no_path_match_skips_default_smoke_shards(self):
        self.assertFalse(TRAILING.affected_run_schedules_shards("no_path_match"))
        self.assertTrue(TRAILING.affected_run_schedules_shards("targeted"))
        self.assertTrue(TRAILING.affected_run_schedules_shards("unmapped_source_change"))

    def test_core_package_skips_measured_docs_workflow_ci_and_tests(self):
        measured = [
            ".github/workflows/compose-release-lifecycle.yml",
            ".github/workflows/nightly-container-build.yml",
            "docs/guides/deploy/choose-serving-image.md",
            "docs/guides/deploy/cloud-deployments.md",
            "scripts/ci/test-store-profile-workflows.py",
            "scripts/ci/test_immutable_container_tags.py",
            "tests/dotnet/Honua.Architecture.Tests/NightlyImageCertificationTests.cs",
        ]
        self.assertTrue(TRAILING.core_package_required([]))
        self.assertFalse(TRAILING.core_package_required(measured))
        self.assertTrue(TRAILING.core_package_required(measured + ["src/Honua.Core/Core/Honua.Core.csproj"]))
        self.assertTrue(TRAILING.core_package_required(["Directory.Build.props"]))

    def test_core_package_runs_only_on_pack_inputs(self):
        for path in ["docker/Dockerfile.aot", ".github/ci-shards.json", "skills/honua-ops/SKILL.md",
                     "certification/client-protocol-requirements.v1.json",
                     "scripts/certification/verify-client-certification-receipts.py",
                     "src/Honua.Server/Features/Ogc/OgcHandlers.cs", "src/Honua.Server/Directory.Build.props",
                     "scripts/ci/analyzer-baseline-notes/x.md", ".github/test-projects.json"]:
            with self.subTest(path=path):
                self.assertFalse(TRAILING.core_package_required([path]))
        for path in ["src/Honua.Core/Abstractions/IFeatureStore.cs", "src/Honua.Analyzers/CommitRule.cs",
                     "src/Directory.Build.props", "Directory.Packages.props", "global.json", "NuGet.config",
                     ".editorconfig", "LICENSE", "README.md", "eng/schema/reviewed-migration-hashes.v1.json",
                     "eng/nuget-locks/Honua.Core.lock.json", "scripts/ci/analyzer-baseline/BannedSymbols.txt",
                     ".github/actions/setup-dotnet-ci/action.yml"]:
            with self.subTest(path=path):
                self.assertTrue(TRAILING.core_package_required(["docs/x.md", path]))

    def test_core_package_inputs_cover_every_file_the_pack_reads(self):
        sources = {ROOT / 'src/Honua.Core/Core/Honua.Core.csproj': 'src/Honua.Core/Core',
                   ROOT / 'src/Honua.Core/Abstractions/Honua.Core.Abstractions.csproj': 'src/Honua.Core/Abstractions',
                   ROOT / 'Directory.Build.props': '', ROOT / 'Directory.Build.targets': ''}
        pattern = re.compile(r'<(?:None|EmbeddedResource|Compile|Content|AdditionalFiles'
                             r'|GlobalAnalyzerConfigFiles|ProjectReference|Import)\s[^>]*?'
                             r'(?:Include|Project)="([^"]+)"')
        for source, base in sources.items():
            for include in pattern.findall(source.read_text(encoding='utf-8')):
                path = include.replace('$(MSBuildThisFileDirectory)', '').replace('\\', '/')
                path = re.split(r'[*$]', path)[0] or 'x'
                resolved = os.path.normpath(os.path.join(base, path)).replace(os.sep, '/')
                with self.subTest(source=source.name, include=include):
                    self.assertTrue(TRAILING.core_package_required([resolved + ('/x' if (ROOT / resolved).is_dir() else '')]))

    def test_repository_metadata_skips_build_and_core_package(self):
        # 44254098776 built, formatted and packed Core for .github/codeql/pr-paths.txt alone.
        metadata = [
            ".github/codeql/pr-paths.txt",
            ".github/ISSUE_TEMPLATE/bug.yml",
            ".github/CODEOWNERS",
            ".github/dependabot.yml",
            ".github/hygiene.json",
        ]
        self.assertFalse(TRAILING.core_package_required(metadata))
        ci = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(), Loader=yaml.BaseLoader)
        run = ci['jobs']['changes']['steps']
        script = next(step['run'] for step in run if 'REPO_METADATA=' in step.get('run', ''))
        self.assertIn(f"REPO_METADATA='{TRAILING.REPO_METADATA}'", script)
        self.assertEqual(2, script.count('-e "^${REPO_METADATA}"'))


if __name__ == '__main__':
    unittest.main()
