// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpGuideResourceTests
{
    private const string CapabilityConceptPrefix = "honua://capability/";

    [UnitTheory]
    [InlineData("guides")]
    [InlineData("get-started")]
    public void EveryResourceNameInTheGuides_IsServed(string folder)
    {
        var served = McpTaxonomyAlignmentTests.BuildResources()
            .SelectMany(resource => resource.Describe().Select(descriptor => descriptor.Uri)
                .Concat(resource.DescribeTemplates().Select(descriptor => descriptor.UriTemplate)))
            .Select(WithoutParameterNames)
            .ToArray();

        var unknown = Directory
            .EnumerateFiles(RepositoryPaths.Resolve("docs", folder), "*.md", SearchOption.AllDirectories)
            .SelectMany(page => ResourceName().Matches(File.ReadAllText(page))
                .Select(match => (Page: Path.GetFileName(page), Name: match.Value)))
            .Where(mention => !mention.Name.StartsWith(CapabilityConceptPrefix, StringComparison.Ordinal))
            .Where(mention => !IsServed(served, WithoutParameterNames(mention.Name)));

        unknown.Should().BeEmpty();
    }

    // "honua://deployments/…" in a guide stands for every item below that address.
    private static bool IsServed(string[] served, string name) => name.EndsWith('/')
        ? served.Any(uri => uri.StartsWith(name, StringComparison.Ordinal))
        : served.Contains(name, StringComparer.Ordinal);

    private static string WithoutParameterNames(string uri) => ParameterName().Replace(uri, "{}");

    [GeneratedRegex(@"honua://[A-Za-z][A-Za-z{}/_-]*")]
    private static partial Regex ResourceName();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex ParameterName();
}
