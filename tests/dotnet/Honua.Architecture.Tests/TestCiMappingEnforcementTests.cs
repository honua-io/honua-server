// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class TestCiMappingEnforcementTests
{
    private const string TestProjectsCatalogRelativePath = ".github/test-projects.json";
    private const string ArtifactProjectsRelativePath = ".github/server-test-artifact-projects.json";
    private static readonly string[] NonExecutableRoles = ["support", "host"];
    private static readonly string[] IgnoredDirectories = ["bin", "obj"];

    [ArchitectureTest]
    public void EveryDotnetTestProject_MapsToCatalogAndActiveCiJob()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var unmapped = FindUnmappedTestProjects(root);

        unmapped.Should().BeEmpty(
            "every test project under tests/dotnet must be listed in .github/test-projects.json " +
            "and mapped to an active CI job or artifact inventory");
    }

    [ArchitectureTest]
    public void EveryDotnetTestSourceFile_BelongsToCataloguedProjectOrIsLinked()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var orphans = FindOrphanTestSourceFiles(root);

        orphans.Should().BeEmpty(
            "every .cs file under tests/dotnet must live inside a catalogued test project " +
            "or be referenced by at least one .csproj");
    }

    [ArchitectureTest]
    public async Task TrxExecutionTripwire_RejectsEmptyAndAllSkippedRuns()
    {
        var (exitCode, output, error) = await RepositoryPythonScript.RunAsync(
            "scripts/ci/assert-trx-executed.py",
            "--self-test");

        exitCode.Should().Be(0, $"assert-trx-executed.py --self-test failed: {output}{error}");
    }

    [UnitTest]
    public void RequireNonEmpty_EmptyCollection_Throws()
    {
        var act = () => ArchitectureTestHelpers.RequireNonEmpty(Array.Empty<string>(), "synthetic item");

        act.Should().Throw<InvalidOperationException>().WithMessage("*synthetic item*0*");
    }

    [UnitTest]
    public void FindUnmappedTestProjects_UnmappedProject_FailsClosed()
    {
        var root = Directory.CreateTempSubdirectory("honua-unmapped-proj-").FullName;
        try
        {
            SeedMinimalCiLayout(root, "tests/dotnet/Alpha.Tests/Alpha.Tests.csproj");
            WriteFile(root, "tests/dotnet/Orphan.Tests/Orphan.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

            var unmapped = FindUnmappedTestProjects(root);

            unmapped.Should().Contain(entry => entry.Contains("Orphan.Tests.csproj", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnitTest]
    public void FindOrphanTestSourceFiles_UnlinkedSharedFile_FailsClosed()
    {
        var root = Directory.CreateTempSubdirectory("honua-unlinked-cs-").FullName;
        try
        {
            SeedMinimalCiLayout(root, "tests/dotnet/Alpha.Tests/Alpha.Tests.csproj");
            WriteFile(root, "tests/dotnet/Alpha.Tests/AlphaTests.cs", "class AlphaTests {}");
            WriteFile(root, "tests/dotnet/Shared/UnlinkedHelper.cs", "class UnlinkedHelper {}");

            var orphans = FindOrphanTestSourceFiles(root);

            orphans.Should().Equal("tests/dotnet/Shared/UnlinkedHelper.cs");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static string[] FindUnmappedTestProjects(string root)
    {
        var dotnetRoot = Path.Join(root, "tests", "dotnet");
        var discovered = ArchitectureTestHelpers.RequireNonEmpty(
            EnumerateTestFiles(dotnetRoot, "*.csproj").Select(path => RelativePath(root, path)),
            "dotnet test .csproj file");
        var catalog = ReadCatalogProjects(root);
        var artifactProjects = ReadArtifactProjects(root);
        var workflowText = ReadWorkflowText(root);

        var unmapped = new List<string>();
        foreach (var project in discovered)
        {
            if (!catalog.TryGetValue(project, out var role))
            {
                unmapped.Add($"{project} (missing from {TestProjectsCatalogRelativePath})");
                continue;
            }

            if (NonExecutableRoles.Contains(role, StringComparer.Ordinal))
            {
                continue;
            }

            var stem = Path.GetFileNameWithoutExtension(project);
            if (!artifactProjects.Contains(project) && !workflowText.Contains(stem, StringComparison.Ordinal))
            {
                unmapped.Add($"{project} (role={role}; absent from artifact inventory and workflows)");
            }
        }

        return unmapped.OrderBy(entry => entry, StringComparer.Ordinal).ToArray();
    }

    internal static string[] FindOrphanTestSourceFiles(string root)
    {
        var dotnetRoot = Path.Join(root, "tests", "dotnet");
        var sourceFiles = ArchitectureTestHelpers.RequireNonEmpty(
            EnumerateTestFiles(dotnetRoot, "*.cs").Select(path => RelativePath(root, path)),
            "dotnet test .cs file");
        var catalogDirectories = ReadCatalogProjects(root).Keys
            .Select(project => Path.GetDirectoryName(project)!.Replace('\\', '/') + "/")
            .ToArray();
        var projectText = string.Join(
            '\n',
            ArchitectureTestHelpers.RequireNonEmpty(EnumerateTestFiles(dotnetRoot, "*.csproj"), "dotnet test .csproj file")
                .Select(File.ReadAllText));

        return sourceFiles
            .Where(file => !IsInsideAnyDirectory(file, catalogDirectories))
            .Where(file => !IsReferencedInProjectText(file, projectText))
            .OrderBy(file => file, StringComparer.Ordinal)
            .ToArray();
    }

    internal static IEnumerable<string> EnumerateTestFiles(string directory, string pattern)
        => Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => IgnoredDirectories.Contains(segment, StringComparer.Ordinal)));

    internal static string RelativePath(string root, string fullPath)
        => Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    internal static void WriteFile(string root, string relativePath, string content)
    {
        var fullPath = ArchitectureTestHelpers.CombinePath([root, .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    private static Dictionary<string, string> ReadCatalogProjects(string root)
    {
        var path = ArchitectureTestHelpers.CombinePath([root, .. TestProjectsCatalogRelativePath.Split('/')]);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var entries = document.RootElement.GetProperty("projects").EnumerateObject()
            .ToDictionary(
                property => property.Name,
                property => property.Value.GetProperty("role").GetString() ?? string.Empty,
                StringComparer.Ordinal);
        ArchitectureTestHelpers.RequireNonEmpty(entries, "catalogued test project");
        return entries;
    }

    private static HashSet<string> ReadArtifactProjects(string root)
    {
        var path = ArchitectureTestHelpers.CombinePath([root, .. ArtifactProjectsRelativePath.Split('/')]);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var projects = document.RootElement.GetProperty("projects").EnumerateArray()
            .Select(entry => entry.GetProperty("csproj").GetString() ?? string.Empty)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        ArchitectureTestHelpers.RequireNonEmpty(projects, "artifact-inventory test project");
        return projects;
    }

    private static string ReadWorkflowText(string root)
    {
        var files = new[] { Path.Join(root, ".github", "workflows"), Path.Join(root, ".github", "actions") }
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.yml", SearchOption.AllDirectories));
        var required = ArchitectureTestHelpers.RequireNonEmpty(files, "CI workflow YAML file");
        return string.Join('\n', required.Select(File.ReadAllText));
    }

    private static bool IsInsideAnyDirectory(string relativePath, string[] directories)
        => directories.Any(directory => relativePath.StartsWith(directory, StringComparison.Ordinal));

    private static bool IsReferencedInProjectText(string relativePath, string projectText)
    {
        var fileName = Path.GetFileName(relativePath);
        var folderName = Path.GetFileName(Path.GetDirectoryName(relativePath)) ?? string.Empty;
        return projectText.Contains(fileName, StringComparison.Ordinal)
            || (folderName.Length > 0 && projectText.Contains(folderName, StringComparison.Ordinal));
    }

    private static void SeedMinimalCiLayout(string root, string projectRelativePath)
    {
        WriteFile(root, projectRelativePath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        WriteFile(root, TestProjectsCatalogRelativePath, $$"""{ "projects": { "{{projectRelativePath}}": { "role": "unit" } } }""");
        WriteFile(root, ArtifactProjectsRelativePath, $$"""{ "projects": [ { "csproj": "{{projectRelativePath}}" } ] }""");
        WriteFile(root, ".github/workflows/ci.yml", "name: CI\n");
    }
}
