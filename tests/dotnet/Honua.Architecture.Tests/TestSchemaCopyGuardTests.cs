// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

// Test databases are clones of a template the production migration runner builds, and the compose
// stacks seed a server that ran its own migrations, so tests and seeds insert rows into the honua
// schema and never re-declare its tables. The allow-list names the tests that hand-build legacy or
// broken shapes on purpose to prove the migrations and the schema guard.
[Trait("Category", "Architecture")]
public sealed partial class TestSchemaCopyGuardTests
{
    private const string RelativeAllowList = "tests/dotnet/Honua.Architecture.Tests/test-schema-copy-allowlist.txt";
    private static readonly string[] ScannedExtensions = [".cs", ".yaml", ".yml", ".sql", ".py", ".mjs", ".js", ".ts", ".sh"];
    private static readonly string[] SkippedDirectories = ["bin", "obj", "node_modules", ".venv", "__pycache__", "TestResults"];
    private static readonly string[] ScannedRoots = ["tests", "docker"];

    [GeneratedRegex("""CREATE\s+(?:UNLOGGED\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?"?honua"?\s*\.""", RegexOptions.IgnoreCase)]
    private static partial Regex HonuaTableDeclaration();

    [ArchitectureTest]
    public void TestSources_DoNotDeclareHonuaTables_OutsideTheAllowList()
    {
        var allowed = AllowList();
        var offenders = Declarations()
            .Where(declaration => !allowed.Contains(declaration.Path))
            .Select(declaration => $"{declaration.Path}:{declaration.Line}")
            .ToArray();

        offenders.Should().BeEmpty(
            "test databases already carry every honua table the migrations create; insert rows instead of declaring tables");
    }

    [ArchitectureTest]
    public void AllowList_NamesOnlyFilesThatStillDeclareHonuaTables()
    {
        var declaring = Declarations().Select(declaration => declaration.Path).ToHashSet(StringComparer.Ordinal);

        AllowList().Where(path => !declaring.Contains(path)).Should().BeEmpty("delete allow-list lines that no longer apply");
    }

    [ArchitectureTest]
    public void AllowList_MustNotGrowFromTheCheckedOutBase()
    {
        var prior = SourceTextRatchet.ReadParentEntries(ArchitectureTestHelpers.ResolveRepositoryRoot(), RelativeAllowList);
        if (prior is null)
        {
            return;
        }

        AllowList().Except(prior, StringComparer.Ordinal).Should().BeEmpty(
            "a new test should build on the migrated template database rather than declare honua tables");
    }

    private static HashSet<string> AllowList()
        => SourceTextRatchet.ReadEntries(
                SourceTextRatchet.AbsolutePath(ArchitectureTestHelpers.ResolveRepositoryRoot(), RelativeAllowList))
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<(string Path, int Line)> Declarations()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var files = ScannedRoots
            .SelectMany(scannedRoot => EnumerateScannedFiles(Path.Join(root, scannedRoot)))
            .ToArray();
        files.Should().NotBeEmpty("schema-copy scan must inspect at least one file under tests or docker");

        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var index = 0; index < lines.Length; index++)
            {
                if (HonuaTableDeclaration().IsMatch(lines[index]))
                {
                    yield return (relative, index + 1);
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateScannedFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (ScannedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                yield return file;
            }
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (SkippedDirectories.Contains(Path.GetFileName(child), StringComparer.Ordinal))
            {
                continue;
            }

            foreach (var file in EnumerateScannedFiles(child))
            {
                yield return file;
            }
        }
    }
}
