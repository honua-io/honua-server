#!/usr/bin/env python3
"""Offline regression fixtures for FAST selection and real closure reporting."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[1]


class PrePrClosureTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.run_command("git", "init", "-q")
        self.run_command("git", "config", "user.name", "Mike McDougall")
        self.run_command("git", "config", "user.email", "mike@honua.io")
        for name in ("pre-pr-check.sh", "pre-pr-contract-guard.py", "pre-pr-dependency-plan.py",
                     "classify-pre-pr-changes.sh", "compute-affected-projects.sh", "lib/jq-cr-safe.sh"):
            target = self.root / "scripts/ci" / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(SCRIPTS / name, target)
        self.write("scripts/ci/check-instructions-sync.sh", "#!/bin/bash\ntrue\n", executable=True)
        self.write("scripts/ci/honua-server-targeted-tests.sh", '#!/bin/bash\necho \'{"run_all":false,"shards":[],"reason":"fixture"}\'\n', executable=True)
        self.write("scripts/ci/capability-impact.py", '''import json, sys
if sys.argv[1] != 'validate':
    print(json.dumps({'runAll': True, 'reason': 'fixture', 'capabilities': [],
                      'unmatchedSourceFiles': [], 'provingTestCount': 0}))
''')
        self.write("scripts/ci/pr-gate-checks.py", "import sys\nprint('gate checks:', *sys.argv[1:])\n")
        self.write("scripts/ci/test-projects.py", '''import json, sys
if sys.argv[1] == "gate-fast-actions":
    print("[]")
''')
        self.projects = [
            "src/Honua.Geometry/Honua.Geometry.csproj",
            "src/Honua.Analyzers/Honua.Analyzers.csproj",
            "src/Honua.Server/Honua.Server.csproj",
            "tests/dotnet/Honua.Core.Tests/Honua.Core.Tests.csproj",
            "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj",
            "tests/dotnet/Honua.Server.Tests/Honua.Server.Tests.csproj",
            "tests/dotnet/Honua.Protocols.GeoServices.Tests/Honua.Protocols.GeoServices.Tests.csproj",
            "tests/dotnet/Honua.Architecture.Tests/Honua.Architecture.Tests.csproj",
        ]
        for project in self.projects:
            self.write(project, '<Project Sdk="Microsoft.NET.Sdk" />')
        arch = self.projects[-1]
        refs = ''.join(f'<ProjectReference Include="{os.path.relpath(self.root / ref, (self.root / arch).parent)}" />'
                       for ref in self.projects[5:7])
        self.write(arch, '<Project>' + refs + '</Project>')
        self.source_architecture = "tests/dotnet/Honua.Architecture.SourceTests/Honua.Architecture.SourceTests.csproj"
        self.write(self.source_architecture, '<Project />')
        self.write("src/Honua.Geometry/Repair.cs", 'internal class Repair\n{\n    internal int Value()\n    {\n        return 1;\n    }\n}\n')
        self.test_path = "tests/dotnet/Honua.Core.Tests/RepairTests.cs"
        self.test_source = '''public class RepairTests
{
    [Endpoint(
        "GET /old")]
    public void Repair()
    {
        Assert.Equal(1, 1);
    }
}
'''
        self.write(self.test_path, self.test_source)
        self.protocol_helper = "src/Honua.Protocols/GeoServices/InputRepair.cs"
        self.write(self.protocol_helper, "internal class InputRepair\n{\n    public int Value()\n    {\n        return 1;\n    }\n}\n")
        self.constraint_test = "tests/dotnet/Honua.Core.Tests/ConstraintTests.cs"
        self.write(self.constraint_test, self.test_source.replace("GET /old", "GET /old/{id:[a-z]+}/suffix"))
        self.write(".github/ci-shards.json", '{"shards":[]}')
        self.write("Honua.sln", '\n'.join(f'Project("guid") = "p", "{p.replace(chr(47), chr(92))}", "guid"\nEndProject' for p in self.projects))
        self.write("scripts/ci/local-architecture-review.py", "raise SystemExit(0)\n")
        # MSBuild evaluation is the only graph command. Other dotnet verbs are
        # recorded and succeed so a format-cap fixture can run past --dry-run.
        self.write("bin/dotnet", '''#!/usr/bin/env python3
import json, os, pathlib, sys, xml.etree.ElementTree as ET
log = os.environ.get("HONUA_DOTNET_LOG")
if log:
    with open(log, "a", encoding="utf-8") as handle:
        handle.write(json.dumps(sys.argv[1:]) + chr(10))
if len(sys.argv) < 2 or sys.argv[1] != "msbuild":
    raise SystemExit(0)
root = pathlib.Path.cwd()
target = pathlib.Path(sys.argv[2])
out = next(arg.split('=', 1)[1] for arg in sys.argv if arg.startswith('-p:RestoreGraphOutputPath='))

def norm(value):
    return value.replace('\\\\', '/')

if target.suffix == '.slnf':
    roots = [root / norm(p) for p in json.loads(target.read_text())['solution']['projects']]
elif target.suffix == '.sln':
    roots = list(root.rglob('*.csproj'))
else:
    roots = [target.resolve()]
projects = {}
def visit(p):
    p = p.resolve()
    if str(p) in projects:
        return
    projects[str(p)] = {}
    for ref in ET.parse(p).iter('ProjectReference'):
        visit(p.parent / norm(ref.attrib['Include']))
for p in roots:
    visit(p)
visit(root / 'src/Honua.Analyzers/Honua.Analyzers.csproj')
pathlib.Path(out).write_text(json.dumps({'projects': projects}))
''', executable=True)
        self.commit()
        self.base = self.run_command("git", "rev-parse", "HEAD").strip()

    def write(self, path, text, executable=False):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text)
        if executable:
            target.chmod(0o755)

    def run_command(self, *args):
        return subprocess.check_output(args, cwd=self.root, text=True, stderr=subprocess.STDOUT)

    def commit(self):
        self.run_command("git", "add", ".")
        self.run_command("git", "commit", "-qm", "test: closure fixture")

    def plan(self, *args):
        result = self.execute("--dry-run", *args)
        self.assertEqual(result.returncode, 0, result.stdout)
        return result.stdout

    def execute(self, *args, env_extra=None, path=None):
        env = dict(os.environ)
        env["PATH"] = path if path is not None else str(self.root / "bin") + os.pathsep + os.environ["PATH"]
        env["HONUA_PRE_PR_FULL"] = "0"
        env["HONUA_PRE_PR_FAST"] = "0"
        if env_extra:
            env.update(env_extra)
        return subprocess.run(["bash", "scripts/ci/pre-pr-check.sh", "--base", self.base, *args],
                              cwd=self.root, env=env, text=True,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT)

    def path_without_gnu_timeout(self):
        bindir = Path(tempfile.mkdtemp(prefix="honua-no-timeout-"))
        self.addCleanup(shutil.rmtree, bindir, True)
        seen = set()
        for directory in os.environ["PATH"].split(os.pathsep):
            if not directory or not os.path.isdir(directory):
                continue
            for entry in os.listdir(directory):
                if entry in seen or entry in ("timeout", "gtimeout", "dotnet"):
                    continue
                src = Path(directory) / entry
                if src.is_file() and os.access(src, os.X_OK):
                    os.symlink(src, bindir / entry)
                    seen.add(entry)
        os.symlink(self.root / "bin" / "dotnet", bindir / "dotnet")
        return str(bindir)

    def guard(self, paths):
        self.write(".git/paths.txt", '\n'.join(paths))
        return self.run_command("python3", "scripts/ci/pre-pr-contract-guard.py",
                                "--base", self.base, "--changed-files", ".git/paths.txt").strip()

    def source_repair(self):
        self.write("src/Honua.Geometry/Repair.cs", 'internal class Repair\n{\n    internal int Value()\n    {\n        return 2;\n    }\n}\n')
        self.commit()

    def test_affected_ci_only_changes_keep_governance_fast_path(self):
        self.write("scripts/ci/fixture-ci-only.sh", "#!/bin/bash\ntrue\n", executable=True)
        self.commit()
        result = self.execute("--affected-tests", "--dry-run")
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("Mode: CI-SHELL-ONLY", result.stdout)
        self.assertIn("no restore/build/format/test", result.stdout)
        self.assertIn(f"gate checks: plan --base {self.base} --ci-only", result.stdout)
        self.assertFalse((self.root / "artifacts/test-results/local-feedback").exists())

    def test_ci_only_change_fails_with_its_gate_checks(self):
        self.write("scripts/ci/fixture-ci-only.sh", "#!/bin/bash\ntrue\n", executable=True)
        self.write("scripts/ci/pr-gate-checks.py", "raise SystemExit(1)\n")
        self.commit()
        self.assertEqual(self.execute("--affected-tests").returncode, 1)

    def test_lint_only_change_check_runs_nothing_else(self):
        self.write("scripts/ci/fixture-ci-only.sh", "#!/bin/bash\ntrue\n", executable=True)
        self.commit()
        result = self.execute("--affected-tests", "--lint-only")
        self.assertEqual((result.returncode, result.stdout), (0, f"gate checks: lint --base {self.base}\n"))
        for flags in (("--lint-only",), ("--affected-tests", "--lint-only", "--skip-lint")):
            self.assertEqual(self.execute(*flags).returncode, 2)

    def test_stage_zero_full_fallback_bounds_build_without_analyzers(self):
        path = self.root / "scripts/ci/pre-pr-check.sh"
        path.write_text(path.read_text() + "\n# Changed validation contract.\n")
        self.commit()
        log = self.root / ".git/dotnet-log.jsonl"
        result = self.execute("--affected-tests", env_extra={
            "HONUA_DOTNET_LOG": str(log), "HONUA_STAGE0_MAX_CPU_COUNT": "4",
        })
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("Mode: FULL", result.stdout)
        builds = [json.loads(line) for line in log.read_text().splitlines()
                  if json.loads(line)[0] == "build"]
        self.assertTrue(builds)
        for build in builds:
            self.assertIn("-maxCpuCount:4", build)
            self.assertIn("-p:RunAnalyzers=false", build)
            self.assertIn("-p:RunAnalyzersDuringBuild=false", build)
            self.assertIn("-p:TreatWarningsAsErrors=true", build)
            self.assertIn("-nodeReuse:false", build)

    def test_fast_source_closure_and_format_owner(self):
        self.source_repair()
        output = self.plan("--fast")
        self.assertIn("Architecture: source topology", output)
        self.assertIn("Deferred to default/FULL local and hosted CI", output)
        self.assertIn("Honua.Architecture.SourceTests.csproj", output)
        self.assertNotIn("   tests/dotnet/Honua.Architecture.Tests/Honua.Architecture.Tests.csproj", output)
        self.assertNotIn("   tests/dotnet/Honua.Protocols.GeoServices.Tests/", output)
        self.assertIn("Format dependency closure: 2 projects", output)
        self.assertIn("0 test projects; evaluated Debug graph", output)
        self.assertIn("Format workspace: 1 owning project", output)

    def test_grouped_shard_keeps_full_filter_for_sibling_assemblies(self):
        for grouped in (True, False):
            with self.subTest(grouped=grouped):
                shard = {'shard_name': 'fixture', 'filter': 'FullyQualifiedName~Honua',
                         'test_timeout_minutes': 20}
                shard.update({'csprojs': self.projects[3:5]} if grouped else {'csproj': self.projects[3]})
                self.write('.github/ci-shards.json', json.dumps({'shards': [shard]}))
                self.write('scripts/ci/honua-server-targeted-tests.sh',
                           '#!/bin/bash\necho \'{"run_all":false,"shards":["fixture"],"reason":"fixture"}\'\n',
                           executable=True)
                selection = {'runAll': False, 'reason': 'fixture', 'capabilities': ['fixture'],
                             'unmatchedSourceFiles': [], 'provingTestCount': 1,
                             'shards': ['fixture'], 'testsByShard': {'fixture': ['Honua.RepairTests.Repair']}}
                self.write('scripts/ci/capability-impact.py',
                           'import json,sys\nif sys.argv[1] != "validate": print(json.dumps(' + repr(selection) + '))\n')
                self.commit()
                self.base = self.run_command('git', 'rev-parse', 'HEAD').strip()
                self.write(self.test_path, self.test_source.replace('Assert.Equal(1, 1)', 'Assert.Equal(2, 2)'))
                output = self.plan()
                self.assertIn('Server-test shards: 1/1 selected', output)
                self.assertEqual(not grouped, '1 of those capability-narrowed' in output, output)
                build = self.execute(env_extra={'HONUA_PRE_PR_PRINT_BUILD_PLAN': '1'})
                self.assertEqual(build.returncode, 0, build.stdout)
                if grouped:
                    for project in self.projects[3:5]:
                        self.assertIn(project, build.stdout.replace('\\', '/'))

    def test_default_preserves_transitive_test_closure(self):
        self.source_repair()
        output = self.plan()
        self.assertIn("Architecture: full catalogue/proof enforcement", output)
        self.assertIn("   tests/dotnet/Honua.Protocols.GeoServices.Tests/", output)
        self.assertNotIn("Deferred to default/FULL local", output)

    def test_full_overrides_fast(self):
        self.source_repair()
        output = self.plan("--fast", "--full")
        self.assertIn("Mode: FULL", output)
        self.assertIn("Architecture: full catalogue/proof enforcement", output)

    def test_test_body_only_can_defer_but_multiline_route_cannot(self):
        self.write(self.test_path, self.test_source.replace('Assert.Equal(1, 1)', 'Assert.Equal(2, 2)'))
        self.assertEqual(self.guard([self.test_path]), '')
        self.commit()
        self.assertIn("Architecture: source topology", self.plan("--fast"))
        self.write(self.test_path, self.test_source.replace('GET /old', 'GET /new'))
        self.assertIn("metadata", self.guard([self.test_path]))
        self.assertIn("Architecture: full catalogue/proof enforcement", self.plan("--fast"))

    def test_new_removed_renamed_and_unclassified_inputs_fail_closed(self):
        path = "src/Honua.Geometry/New.cs"
        self.write(path, 'internal class New {}')
        self.assertIn("new or untracked", self.guard([path]))
        (self.root / "src/Honua.Geometry/Repair.cs").unlink()
        self.assertIn("removed", self.guard(["src/Honua.Geometry/Repair.cs"]))
        self.write(self.test_path, self.test_source.replace('void Repair()', 'void Renamed()'))
        self.assertIn("metadata", self.guard([self.test_path]))
        self.assertIn("unclassified", self.guard(["Directory.Build.props"]))

    def test_staged_discovery_edit_cannot_cancel_into_deferral(self):
        self.write(self.test_path, self.test_source.replace('GET /old', 'GET /new'))
        self.run_command('git', 'add', self.test_path)
        self.write(self.test_path, self.test_source)
        self.assertIn("metadata", self.guard([self.test_path]))

    def test_coverage_attribute_constant_changes_cannot_defer(self):
        source = self.test_source.replace('"GET /old"', 'Route')
        source = source.replace('    [Endpoint(', '    private const string Route = "GET /old";\n    [Endpoint(')
        self.write(self.test_path, source)
        self.commit()
        self.base = self.run_command('git', 'rev-parse', 'HEAD').strip()
        self.write(self.test_path, source.replace('"GET /old"', '"GET /new"'))
        self.assertIn("metadata", self.guard([self.test_path]))

    def test_route_source_and_parity_data_force_catalogue(self):
        self.write("src/Honua.Geometry/Repair.cs", 'internal class Repair { void Route() { app.MapGet("/new", Handler); } }')
        self.assertIn("route/capability", self.guard(["src/Honua.Geometry/Repair.cs"]))
        self.assertIn("Architecture: full catalogue/proof enforcement", self.plan("--fast"))
        self.write("docs/gis/data/geoservices-rest-parity.json", '{}')
        output = self.plan("--fast")
        self.assertNotIn("Mode: CI-SHELL-ONLY", output)
        self.assertIn("Architecture: full catalogue/proof enforcement", output)

    def test_protocol_helper_body_can_defer_but_registration_cannot(self):
        source = (self.root / self.protocol_helper).read_text()
        self.write(self.protocol_helper, source.replace("return 1;", "return 2;"))
        self.assertEqual(self.guard([self.protocol_helper]), "")
        self.write(self.protocol_helper, source.replace("return 1;", 'app.MapGet("/rest/new", Handler); return 1;'))
        self.assertIn("route/capability", self.guard([self.protocol_helper]))

    def test_route_constraint_bracket_does_not_hide_changed_suffix(self):
        source = (self.root / self.constraint_test).read_text()
        self.write(self.constraint_test, source.replace("/suffix", "/changed"))
        self.assertIn("metadata", self.guard([self.constraint_test]))

    def test_ordinary_docs_keep_shell_only_path(self):
        self.write("README.md", "A documentation-only repair.\n")
        output = self.plan("--fast")
        self.assertIn("Mode: CI-SHELL-ONLY", output)
        self.assertNotIn("dependency closure:", output)

    def test_public_declarations_and_preprocessor_edits_force_catalogue(self):
        path = "src/Honua.Geometry/Repair.cs"
        self.write(path, "public class Repair {}\n")
        self.assertIn("route/capability", self.guard([path]))
        self.write(self.test_path, "#if OMIT_PROOFS\n" + self.test_source + "#endif\n")
        self.assertIn("metadata", self.guard([self.test_path]))

    def test_selector_edits_escalate_full(self):
        self.source_repair()
        with (self.root / 'scripts/ci/pre-pr-contract-guard.py').open('a') as f:
            f.write('\n# selector repair\n')
        output = self.plan("--fast")
        self.assertIn("forcing FULL mode", output)

    def test_linked_shared_source_maps_to_compile_include_owner(self):
        shared = "tests/dotnet/Shared/ProtocolUnits/Ai/McpTestFactory.cs"
        source = "internal class McpTestFactory\n{\n    internal int Value()\n    {\n        return 1;\n    }\n}\n"
        self.write(shared, source)
        unit = "tests/dotnet/Honua.Ai.UnitTests/Honua.Ai.UnitTests.csproj"
        self.write(unit, '<Project Sdk="Microsoft.NET.Sdk">\n  <ItemGroup>\n'
                   '    <Compile Include="../Shared/ProtocolUnits/Ai/McpTestFactory.cs" '
                   'Link="Shared/McpTestFactory.cs" />\n  </ItemGroup>\n</Project>\n')
        ai = self.root / "tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj"
        ai.write_text('<Project Sdk="Microsoft.NET.Sdk">\n  <ItemGroup>\n'
                      '    <Compile Include="..\\Shared\\ProtocolUnits\\Ai\\McpTestFactory.cs" '
                      'Link="Shared/McpTestFactory.cs" />\n  </ItemGroup>\n</Project>\n')
        projects = [*self.projects, unit]
        self.write("Honua.sln", '\n'.join(
            f'Project("guid") = "p", "{project.replace(chr(47), chr(92))}", "guid"\nEndProject'
            for project in projects))
        self.commit()
        self.base = self.run_command("git", "rev-parse", "HEAD").strip()
        self.write(shared, source.replace("return 1;", "return 2;"))
        output = self.plan("--fast")
        self.assertIn("Format workspace: 2 owning project", output)
        self.assertIn("tests/dotnet/Honua.Ai.UnitTests/Honua.Ai.UnitTests.csproj", output)
        self.assertIn("tests/dotnet/Honua.Ai.Tests/Honua.Ai.Tests.csproj", output)
        self.assertNotIn("No validated solution project owns", output)

    def test_missing_gnu_timeout_is_not_a_format_failure(self):
        self.source_repair()
        log = tempfile.NamedTemporaryFile(prefix="honua-dotnet-log-", delete=False)
        log.close()
        self.addCleanup(os.remove, log.name)
        result = self.execute("--fast", env_extra={"HONUA_DOTNET_LOG": log.name},
                              path=self.path_without_gnu_timeout())
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertNotIn("Format check failed", result.stdout)
        self.assertIn("without a time cap", result.stdout)
        self.assertIn('"format"', Path(log.name).read_text(encoding="utf-8"))

    def test_gtimeout_bounds_format_when_timeout_is_absent(self):
        self.source_repair()
        bindir = Path(self.path_without_gnu_timeout())
        called = tempfile.NamedTemporaryFile(prefix="honua-gtimeout-", delete=False)
        called.close()
        self.addCleanup(os.remove, called.name)
        gtimeout = bindir / "gtimeout"
        gtimeout.write_text('#!/bin/bash\nprintf "%s\\n" "$*" > "$HONUA_GTIMEOUT_LOG"\nshift\nexec "$@"\n')
        gtimeout.chmod(0o755)
        log = tempfile.NamedTemporaryFile(prefix="honua-dotnet-log-", delete=False)
        log.close()
        self.addCleanup(os.remove, log.name)
        result = self.execute("--fast", env_extra={
            "HONUA_DOTNET_LOG": log.name,
            "HONUA_GTIMEOUT_LOG": called.name,
        }, path=str(bindir))
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertNotIn("Format check failed", result.stdout)
        self.assertNotIn("without a time cap", result.stdout)
        self.assertIn("20m", Path(called.name).read_text(encoding="utf-8"))
        self.assertIn('"format"', Path(log.name).read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
