// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed partial class TestCiMappingAndSkipEnforcementTests
{
    private const string StaticSkipBaselineRelativePath = "tests/dotnet/Honua.Architecture.Tests/static-skip-baseline.txt";
    private const string TestProjectsCatalogRelativePath = ".github/test-projects.json";
    private const string ArtifactProjectsRelativePath = ".github/server-test-artifact-projects.json";
    private const string CloudIntegrationPrefix = "tests/dotnet/Honua.CloudIntegration.Tests/";
    private static readonly string[] NonExecutableRoles = ["support", "host"];
    private static readonly string[] IgnoredDirectories = ["bin", "obj"];
    private static readonly string[] SkippableAttributeNames =
    [
        "SkippableFact",
        "SkippableFactAttribute",
        "SkippableTheory",
        "SkippableTheoryAttribute",
    ];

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
    public void StaticSkipAttributes_MatchShrinkOnlyBaseline()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var actual = ScanStaticSkips(Path.Join(root, "tests", "dotnet"), root);
        var baseline = SourceTextRatchet.ReadEntries(SourceTextRatchet.AbsolutePath(root, StaticSkipBaselineRelativePath));

        var added = actual.Except(baseline, StringComparer.Ordinal).OrderBy(entry => entry, StringComparer.Ordinal).ToArray();
        var stale = baseline.Except(actual, StringComparer.Ordinal).OrderBy(entry => entry, StringComparer.Ordinal).ToArray();

        added.Should().BeEmpty("new static Skip= attributes are forbidden; fix or route tests explicitly");
        stale.Should().BeEmpty("remove resolved entries from static-skip-baseline.txt");
    }

    [ArchitectureTest]
    public void StaticSkipBaseline_MustNotGrowFromTheCheckedOutBase()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var current = SourceTextRatchet.ReadEntries(SourceTextRatchet.AbsolutePath(root, StaticSkipBaselineRelativePath));
        var prior = SourceTextRatchet.ReadParentEntries(root, StaticSkipBaselineRelativePath);
        if (prior is null)
        {
            return;
        }

        current.Except(prior, StringComparer.Ordinal).Should().BeEmpty(
            "static-skip-baseline.txt is shrink-only and must not gain new entries");
    }

    [ArchitectureTest]
    public void DynamicSkips_RemainConfinedToCloudIntegrationProject()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var offenders = ScanDisallowedDynamicSkips(Path.Join(root, "tests", "dotnet"), root);

        offenders.Should().BeEmpty(
            "Skip.If, Skip.IfNot, and SkippableFact/SkippableTheory are only allowed in Honua.CloudIntegration.Tests " +
            "where assert-trx-executed.py verifies execution counts");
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
        var root = CreateTempRoot("honua-unmapped-proj-");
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
        var root = CreateTempRoot("honua-unlinked-cs-");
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

    [UnitTest]
    public void ScanStaticSkips_DetectsSkipAttributes_AndIgnoresComments()
    {
        var root = CreateTempRoot("honua-static-skip-");
        try
        {
            const string relative = "tests/dotnet/Sample.Tests/SampleTests.cs";
            WriteFile(
                root,
                relative,
                """
                // [Fact(Skip = "ignored comment")]
                public class SampleTests
                {
                    [UnitTest(Skip = "deferred reason")]
                    public void DeferredTest() {}

                    [IntegrationTest(Skip = SomeConstant)]
                    public void ConstantSkipTest() {}
                }
                """);

            var skips = ScanStaticSkips(Path.Join(root, "tests", "dotnet"), root);

            skips.Should().BeEquivalentTo(
            [
                $"{relative}\t[UnitTest(Skip = \"deferred reason\")]",
                $"{relative}\t[IntegrationTest(Skip = SomeConstant)]",
            ]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnitTest]
    public void ScanDisallowedDynamicSkips_DetectsDynamicSkipsOutsideCloudIntegration()
    {
        var root = CreateTempRoot("honua-dynamic-skip-");
        try
        {
            WriteFile(
                root,
                "tests/dotnet/Sample.Tests/DynamicSkipTests.cs",
                """
                // Skip.If(true, "comment ignored");
                public class DynamicSkipTests
                {
                    [SkippableFact]
                    public void SkippedAtRuntime() => Skip.If(true, "missing env");
                }
                """);
            WriteFile(
                root,
                CloudIntegrationPrefix + "AllowedCloudTests.cs",
                """
                public class AllowedCloudTests
                {
                    [SkippableFact]
                    public void Allowed() => Skip.If(true, "cloud env");
                }
                """);

            var offenders = ScanDisallowedDynamicSkips(Path.Join(root, "tests", "dotnet"), root);

            offenders.Should().BeEquivalentTo(
            [
                "tests/dotnet/Sample.Tests/DynamicSkipTests.cs\tSkip.If",
                "tests/dotnet/Sample.Tests/DynamicSkipTests.cs\t[SkippableFact]",
            ]);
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

    internal static string[] ScanStaticSkips(string directory, string root)
    {
        var files = ArchitectureTestHelpers.RequireNonEmpty(EnumerateTestFiles(directory, "*.cs"), "dotnet test .cs file");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("Skip", StringComparison.Ordinal))
            {
                continue;
            }

            CollectStaticSkipsInFile(RelativePath(root, file), text, counts);
        }

        return FormatCounts(counts);
    }

    internal static string[] ScanDisallowedDynamicSkips(string directory, string root)
    {
        var files = ArchitectureTestHelpers.RequireNonEmpty(EnumerateTestFiles(directory, "*.cs"), "dotnet test .cs file");
        var offenders = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var relative = RelativePath(root, file);
            if (relative.StartsWith(CloudIntegrationPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (!text.Contains("Skip", StringComparison.Ordinal))
            {
                continue;
            }

            CollectDynamicSkipsInFile(relative, text, offenders);
        }

        return offenders.ToArray();
    }

    private static void CollectStaticSkipsInFile(string relative, string text, Dictionary<string, int> counts)
    {
        var tree = CSharpSyntaxTree.ParseText(text).GetRoot();
        foreach (var attribute in tree.DescendantNodes().OfType<AttributeSyntax>())
        {
            var hasSkipArgument = attribute.ArgumentList?.Arguments
                .Any(argument => string.Equals(argument.NameEquals?.Name.Identifier.ValueText, "Skip", StringComparison.Ordinal)) == true;
            if (!hasSkipArgument)
            {
                continue;
            }

            var collapsed = Whitespace().Replace($"[{attribute}]", " ").Trim();
            var key = $"{relative}\t{collapsed}";
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
    }

    private static void CollectDynamicSkipsInFile(string relative, string text, SortedSet<string> offenders)
    {
        var tree = CSharpSyntaxTree.ParseText(text).GetRoot();
        foreach (var attribute in tree.DescendantNodes().OfType<AttributeSyntax>())
        {
            var name = attribute.Name.ToString().Split('.').Last();
            if (SkippableAttributeNames.Contains(name, StringComparer.Ordinal))
            {
                offenders.Add($"{relative}\t[{name}]");
            }
        }

        foreach (var invocation in tree.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is MemberAccessExpressionSyntax access
                && string.Equals(access.Expression.ToString(), "Skip", StringComparison.Ordinal)
                && access.Name.Identifier.ValueText is "If" or "IfNot")
            {
                offenders.Add($"{relative}\tSkip.{access.Name.Identifier.ValueText}");
            }
        }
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

    private static IEnumerable<string> EnumerateTestFiles(string directory, string pattern)
        => Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => IgnoredDirectories.Contains(segment, StringComparer.Ordinal)));

    private static bool IsInsideAnyDirectory(string relativePath, string[] directories)
        => directories.Any(directory => relativePath.StartsWith(directory, StringComparison.Ordinal));

    private static bool IsReferencedInProjectText(string relativePath, string projectText)
    {
        var fileName = Path.GetFileName(relativePath);
        var folderName = Path.GetFileName(Path.GetDirectoryName(relativePath)) ?? string.Empty;
        return projectText.Contains(fileName, StringComparison.Ordinal)
            || (folderName.Length > 0 && projectText.Contains(folderName, StringComparison.Ordinal));
    }

    private static string[] FormatCounts(Dictionary<string, int> counts)
        => counts
            .Select(pair => pair.Value == 1 ? pair.Key : $"{pair.Key}\tx{pair.Value.ToString(CultureInfo.InvariantCulture)}")
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToArray();

    private static string RelativePath(string root, string fullPath)
        => Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    private static string CreateTempRoot(string prefix)
        => Directory.CreateTempSubdirectory(prefix).FullName;

    private static void SeedMinimalCiLayout(string root, string projectRelativePath)
    {
        WriteFile(root, projectRelativePath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        WriteFile(root, TestProjectsCatalogRelativePath, $$"""{ "projects": { "{{projectRelativePath}}": { "role": "unit" } } }""");
        WriteFile(root, ArtifactProjectsRelativePath, $$"""{ "projects": [ { "csproj": "{{projectRelativePath}}" } ] }""");
        WriteFile(root, ".github/workflows/ci.yml", "name: CI\n");
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var fullPath = ArchitectureTestHelpers.CombinePath([root, .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
