// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed partial class TestSkipEnforcementTests
{
    private const string StaticSkipBaselineRelativePath = "tests/dotnet/Honua.Architecture.Tests/static-skip-baseline.txt";
    private const string CloudIntegrationPrefix = "tests/dotnet/Honua.CloudIntegration.Tests/";
    private static readonly string[] SkippableAttributeNames =
    [
        "SkippableFact",
        "SkippableFactAttribute",
        "SkippableTheory",
        "SkippableTheoryAttribute",
    ];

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

    [UnitTest]
    public void ScanStaticSkips_DetectsSkipAttributes_AndIgnoresComments()
    {
        var root = Directory.CreateTempSubdirectory("honua-static-skip-").FullName;
        try
        {
            const string relative = "tests/dotnet/Sample.Tests/SampleTests.cs";
            TestCiMappingEnforcementTests.WriteFile(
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
        var root = Directory.CreateTempSubdirectory("honua-dynamic-skip-").FullName;
        try
        {
            TestCiMappingEnforcementTests.WriteFile(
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
            TestCiMappingEnforcementTests.WriteFile(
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

    internal static string[] ScanStaticSkips(string directory, string root)
    {
        var files = ArchitectureTestHelpers.RequireNonEmpty(
            TestCiMappingEnforcementTests.EnumerateTestFiles(directory, "*.cs"),
            "dotnet test .cs file");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("Skip", StringComparison.Ordinal))
            {
                continue;
            }

            CollectStaticSkipsInFile(TestCiMappingEnforcementTests.RelativePath(root, file), text, counts);
        }

        return counts
            .Select(pair => pair.Value == 1 ? pair.Key : $"{pair.Key}\tx{pair.Value.ToString(CultureInfo.InvariantCulture)}")
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToArray();
    }

    internal static string[] ScanDisallowedDynamicSkips(string directory, string root)
    {
        var files = ArchitectureTestHelpers.RequireNonEmpty(
            TestCiMappingEnforcementTests.EnumerateTestFiles(directory, "*.cs"),
            "dotnet test .cs file");
        var offenders = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var relative = TestCiMappingEnforcementTests.RelativePath(root, file);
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

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
