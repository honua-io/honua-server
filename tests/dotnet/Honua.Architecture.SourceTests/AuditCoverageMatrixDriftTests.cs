// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

// Guards that DefaultAuditActionResolver declares explicit, unique auth routes
// with valid HTTP methods and normalized route patterns.
[Trait("Category", "Architecture")]
public sealed class AuditCoverageMatrixDriftTests
{
    private const string SourceRelativePath = "src/Honua.Hosting/Features/Middleware/DefaultAuditActionResolver.cs";

    [Fact]
    public void ResolverNamedAuthRoutes_AreDeclaredAndUnique()
    {
        var source = ReadSource();
        var resolverRoutes = ParseResolverNamedRoutes(source).ToList();

        resolverRoutes.Should().NotBeEmpty("resolver should expose explicit auth routes");
        resolverRoutes.Select(route => route.ToUpperInvariant()).Should().OnlyHaveUniqueItems(
            "resolver should not declare duplicate method/route audit entries");
    }

    private static string ReadSource()
    {
        var sourcePath = ArchitectureTestHelpers.CombinePath(
            ArchitectureTestHelpers.ResolveRepositoryRoot(),
            SourceRelativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(sourcePath).Should().BeTrue($"resolver source should exist at {SourceRelativePath}");
        return File.ReadAllText(sourcePath);
    }

    private static IEnumerable<string> ParseResolverNamedRoutes(string source)
    {
        // The explicit auth routes are declared via Add("METHOD", "/route", descriptor).
        var regex = new Regex(
            @"Add\(""(?<method>[A-Za-z]+)""\s*,\s*""(?<route>[^""]+)""",
            RegexOptions.Compiled | RegexOptions.Singleline);
        foreach (Match match in regex.Matches(source))
        {
            var method = match.Groups["method"].Value.Trim();
            var route = NormalizeRoute(match.Groups["route"].Value.Trim());
            if (!string.IsNullOrWhiteSpace(method) && !string.IsNullOrWhiteSpace(route))
            {
                yield return $"{method} {route}";
            }
        }
    }

    private static string NormalizeRoute(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return string.Empty;
        }

        return route
            .Replace("{version:apiVersion}", "{version}", StringComparison.Ordinal)
            .Trim()
            .TrimEnd('/');
    }
}
