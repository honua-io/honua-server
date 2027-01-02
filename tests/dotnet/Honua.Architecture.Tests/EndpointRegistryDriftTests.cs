// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class EndpointRegistryDriftTests
{
    private const string FeaturesRelativePath = "src/Honua.Server/Features";

    private static readonly HashSet<string> ScannedVerbs = new(StringComparer.Ordinal)
    {
        "MapGet",
        "MapPost",
        "MapPut",
        "MapDelete",
        "MapPatch",
    };

    private static readonly Regex VersionPlaceholderRegex = new(
        @"v\{version(?::[^{}]+)?\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RouteConstraintRegex = new(
        @"\{(?<name>[^{}:]+):[^{}]+\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MapCallRegex = new(
        @"(?:^|[^\w])(?<name>Map[A-Za-z0-9_]+)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] EnforcedPrefixes =
    {
        "/api/",
        "/rest/",
        "/odata",
        "/ogc/",
        "/stac",
        "/scenes/",
        "/static/",
        "/elevation/",
        "/tiles/",
        "/terrain/",
        "/healthz/",
        "/metrics",
        "/monitoring/",
        "/oauth/",
        "/csp-violation-report",
        "/samples/",
        "/docs",
        "/v1/",
        "/mcp",
        "/wfs",
        "/wps",
        "/openapi.json",
    };

    // Routes declared under the audited features that are intentionally not catalogued; none today.
    private static readonly HashSet<(string Method, string Path)> SourceExclusions = [];

    private static readonly HashSet<(string Method, string Path)> KnownNonFeatureRegistryEntries = new()
    {
        // Prometheus exporter mounted by ServiceDefaults.
        ("GET", "/metrics"),
        // Scalar interactive API explorer wired in Program.cs.
        ("GET", "/docs"),
    };

    [ArchitectureTest]
    public void EveryDiscoveredEndpoint_IsRegisteredInEndpointRegistry()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var featuresRoot = ArchitectureTestHelpers.CombinePath(repoRoot, FeaturesRelativePath);
        Directory.Exists(featuresRoot)
            .Should().BeTrue($"the audited features directory should exist at {featuresRoot}");

        var discovered = ScanAllModuleEndpoints(repoRoot);
        var registered = BuildRegistrySet();
        registered.Should().NotBeEmpty("EndpointRegistry must contain registered endpoints");

        var enforceable = discovered
            .Where(d => StartsWithEnforcedPrefix(d.Path))
            .Where(d => !SourceExclusions.Contains((d.Method, d.Path)))
            .ToList();
        enforceable.Should().NotBeEmpty("the endpoint scan must match at least one enforceable route");

        var missing = enforceable
            .Where(d => !registered.Contains((d.Method, d.Path)))
            .Select(d => $"{d.Method} {d.Path}  (declared in {d.SourceFile}:{d.Line})")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        missing.Should().BeEmpty(
            "every Map{Get,Post,Put,Delete,Patch} route declared under "
            + FeaturesRelativePath
            + " or extracted src/Honua.* modules must also appear in EndpointRegistry.All; add the missing entries to keep the "
            + "registry and the route table in sync. If a route really should not be catalogued "
            + "(e.g. a test-only probe), extend the SourceExclusions set in this test with a "
            + "justification comment.");
    }

    [ArchitectureTest]
    public void EveryRegistryEntry_RetainsAMappedSource()
    {
        // The reverse-direction check is only as strict as our scanner can
        // afford: a path is considered anchored if any of its segments,
        // combined with a recognised MapGroup prefix elsewhere in the
        // features tree, appears as a literal route in source.
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var featuresRoot = ArchitectureTestHelpers.CombinePath(repoRoot, FeaturesRelativePath);
        var anchorRoots = new[] { featuresRoot }
            .Concat(ExtractedModuleRoots(repoRoot))
            .Where(Directory.Exists)
            .ToArray();
        var literalRoutes = CollectLiteralRouteFragments(anchorRoots);
        literalRoutes.FullRoutes.Should().NotBeEmpty("source roots must contain literal route fragments");

        var registry = BuildRegistrySet();
        registry.Should().NotBeEmpty("EndpointRegistry must contain registered endpoints");

        var orphans = registry
            .Where(entry => !KnownNonFeatureRegistryEntries.Contains(entry))
            .Where(entry => !IsAnchoredInFeatures(entry.Path, literalRoutes))
            .Select(entry => $"{entry.Method} {entry.Path}")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        orphans.Should().BeEmpty(
            "EndpointRegistry.All declares the listed entries but no Map-style call under "
            + FeaturesRelativePath + " or extracted src/Honua.* modules references the leaf route fragment; if the route is "
            + "wired outside the audited source roots (e.g. Program.cs or a Startup helper), add it "
            + "to " + nameof(KnownNonFeatureRegistryEntries) + " with a justification.");
    }

    [ArchitectureTest]
    public void FeatureScan_FindsASubstantialNumberOfEndpoints()
    {
        // Guards against a regression where the scanner or directory layout
        // changes and the scan silently passes because it discovered nothing.
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();

        var discovered = ScanAllModuleEndpoints(repoRoot);

        discovered.Count.Should().BeGreaterThan(200,
            "the scanner should detect well over two hundred Map{Get,Post,...} calls; "
            + "a count this low usually means the scanner stopped matching the source layout.");
    }

    [ArchitectureTest]
    public void ExtractedEndpointFiles_AreIncludedInStaticScan()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var discovered = ScanAllModuleEndpoints(repoRoot);

        discovered.Should().Contain(
            endpoint => string.Equals(
                endpoint.SourceFile.Replace('\\', '/'),
                "src/Honua.Protocols/OgcApi/Records/OgcRecordsEndpoints.cs",
                StringComparison.Ordinal),
            "extracted endpoint files wired outside Honua.Server must still be audited for registry drift");
    }

    [ArchitectureTest]
    public void IsFileWiredFromSource_RequiresCallSiteOutsideDeclaringFile()
    {
        var syntaxRoot = ArchitectureTestHelpers.ParseSyntaxTree(
            "public static class SampleEndpoints { public static void MapSample(this object app) { } }");
        const string declaringFile = "src/Honua.Protocols/Sample/SampleEndpoints.cs";

        var selfOnly = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["MapSample"] = new(StringComparer.OrdinalIgnoreCase) { declaringFile },
        };
        var wiredElsewhere = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["MapSample"] = new(StringComparer.OrdinalIgnoreCase)
            {
                declaringFile,
                "src/Honua.Protocols/Sample/SampleModule.cs",
            },
        };

        IsFileWiredFromSource(declaringFile, syntaxRoot, selfOnly).Should().BeFalse();
        IsFileWiredFromSource(declaringFile, syntaxRoot, wiredElsewhere).Should().BeTrue();
    }

    private static HashSet<(string Method, string Path)> BuildRegistrySet()
        => EndpointRegistry.All
            .Select(entry => (entry.Method.ToUpperInvariant(), NormalizeRoute(entry.Path)))
            .ToHashSet();

    private static bool StartsWithEnforcedPrefix(string path)
        => EnforcedPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal));

    private static IEnumerable<string> ExtractedModuleRoots(string repoRoot)
    {
        var srcRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");
        return Directory.Exists(srcRoot)
            ? Directory.EnumerateDirectories(srcRoot, "Honua.*", SearchOption.TopDirectoryOnly)
                .Where(dir => !string.Equals(Path.GetFileName(dir), "Honua.Server", StringComparison.Ordinal))
            : Enumerable.Empty<string>();
    }

    private static LiteralRouteIndex CollectLiteralRouteFragments(IReadOnlyCollection<string> roots)
    {
        var fullRoutes = new HashSet<string>(StringComparer.Ordinal);
        var groupPrefixes = new HashSet<string>(StringComparer.Ordinal);
        var combinedText = new System.Text.StringBuilder();

        foreach (var root in roots)
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                if (ArchitectureTestHelpers.IsBuildOutputPath(file))
                {
                    continue;
                }

                combinedText.Append(ArchitectureTestHelpers.StripComments(File.ReadAllText(file)));
                combinedText.Append('\n');
            }
        }

        foreach (var file in roots.SelectMany(EnumerateEndpointFiles))
        {
            var syntaxRoot = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file));
            foreach (var invocation in syntaxRoot.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var kind = ArchitectureTestHelpers.GetInvokedMethodName(invocation);
                if (kind is null || !kind.StartsWith("Map", StringComparison.Ordinal))
                {
                    continue;
                }

                if (invocation.ArgumentList.Arguments.Count == 0)
                {
                    continue;
                }

                var routeText = ExtractRouteFragment(invocation.ArgumentList.Arguments[0].Expression);
                if (routeText is null)
                {
                    continue;
                }

                var normalised = NormalizeRoute(routeText);
                fullRoutes.Add(normalised);
                if (string.Equals(kind, "MapGroup", StringComparison.Ordinal))
                {
                    groupPrefixes.Add(normalised);
                }
            }
        }

        return new LiteralRouteIndex(fullRoutes, groupPrefixes, combinedText.ToString());
    }

    private static string? TryExtractStringLiteral(ExpressionSyntax expression)
        => expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression)
            ? literal.Token.ValueText
            : null;

    private static string? ExtractRouteFragment(ExpressionSyntax expression)
    {
        if (TryExtractStringLiteral(expression) is { } literal)
        {
            return literal;
        }

        if (expression is InterpolatedStringExpressionSyntax interpolated)
        {
            var start = interpolated.StringStartToken.Text.Length;
            var end = interpolated.StringEndToken.Text.Length;
            var full = interpolated.ToString();
            if (full.Length >= start + end)
            {
                return full[start..^end]
                    .Replace("{{", "{", StringComparison.Ordinal)
                    .Replace("}}", "}", StringComparison.Ordinal);
            }
        }

        return null;
    }

    private static bool IsAnchoredInFeatures(string normalisedRegistryPath, LiteralRouteIndex index)
    {
        if (index.FullRoutes.Contains(normalisedRegistryPath))
        {
            return true;
        }

        // (prefix, suffix) split across MapGroup + Map*.
        foreach (var prefix in index.GroupPrefixes)
        {
            if (!normalisedRegistryPath.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var suffix = normalisedRegistryPath[prefix.Length..];
            if (suffix.Length == 0)
            {
                return true;
            }

            if (index.FullRoutes.Contains(suffix))
            {
                return true;
            }
        }

        return HasInterpolatedTemplateMatch(normalisedRegistryPath, index);
    }

    private static bool HasInterpolatedTemplateMatch(string registryPath, LiteralRouteIndex index)
    {
        for (var slashIndex = registryPath.Length; slashIndex > 0; slashIndex--)
        {
            if (slashIndex < registryPath.Length && registryPath[slashIndex] != '/')
            {
                continue;
            }

            var head = registryPath[..slashIndex];
            var tail = registryPath[slashIndex..];

            if (!index.CombinedSource.Contains(head, StringComparison.Ordinal))
            {
                continue;
            }

            if (tail.Length == 0)
            {
                return true;
            }

            var interpolated = tail.Replace("{", "{{", StringComparison.Ordinal)
                                   .Replace("}", "}}", StringComparison.Ordinal);

            if (index.CombinedSource.Contains(tail, StringComparison.Ordinal)
                || index.CombinedSource.Contains(interpolated, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record LiteralRouteIndex(
        HashSet<string> FullRoutes,
        HashSet<string> GroupPrefixes,
        string CombinedSource);

    private static List<DiscoveredEndpoint> ScanAllModuleEndpoints(string repoRoot)
    {
        var featuresRoot = ArchitectureTestHelpers.CombinePath(repoRoot, FeaturesRelativePath);
        var roots = new List<string> { featuresRoot };
        roots.AddRange(ExtractedModuleRoots(repoRoot));
        var wiringCallSites = LoadWiringCallSites(repoRoot);

        var discovered = new List<DiscoveredEndpoint>();
        foreach (var root in roots.Where(Directory.Exists).Distinct(StringComparer.Ordinal))
        {
            discovered.AddRange(ScanFeatureEndpoints(root, repoRoot, wiringCallSites));
        }

        return discovered;
    }

    private static List<DiscoveredEndpoint> ScanFeatureEndpoints(
        string featuresRoot,
        string repoRoot,
        IReadOnlyDictionary<string, HashSet<string>> wiringCallSites)
    {
        var discovered = new List<DiscoveredEndpoint>();

        foreach (var file in EnumerateEndpointFiles(featuresRoot))
        {
            var relativeFile = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var syntaxRoot = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file));
            if (!IsFileWiredFromSource(relativeFile, syntaxRoot, wiringCallSites))
            {
                continue;
            }

            var groupPrefixes = ResolveGroupPrefixes(syntaxRoot);

            foreach (var invocation in syntaxRoot.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var methodName = ArchitectureTestHelpers.GetInvokedMethodName(invocation);
                if (methodName is null || !ScannedVerbs.Contains(methodName))
                {
                    continue;
                }

                if (invocation.ArgumentList.Arguments.Count == 0)
                {
                    continue;
                }

                var route = TryExtractStringLiteral(invocation.ArgumentList.Arguments[0].Expression);
                if (route is null)
                {
                    continue;
                }

                var verb = methodName.Substring("Map".Length).ToUpperInvariant();
                var receiver = ArchitectureTestHelpers.GetReceiverIdentifier(invocation);
                var lineNumber = ArchitectureTestHelpers.GetLineNumber(invocation);

                foreach (var prefix in ResolveReceiverPrefixes(syntaxRoot, invocation, receiver, groupPrefixes))
                {
                    discovered.Add(new DiscoveredEndpoint(
                        verb,
                        NormalizeRoute(prefix + route),
                        relativeFile,
                        lineNumber));
                }
            }
        }

        return discovered;
    }

    // A helper such as `private static void MapQueryRoutes(RouteGroupBuilder group)` maps its routes
    // once for every group its callers pass in, so each caller's prefix yields a separate route.
    private static List<string> ResolveReceiverPrefixes(
        CompilationUnitSyntax syntaxRoot,
        InvocationExpressionSyntax invocation,
        string? receiver,
        Dictionary<string, string> groupPrefixes)
    {
        if (receiver is null)
        {
            return [string.Empty];
        }

        var helper = invocation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (helper?.ParameterList.Parameters.FirstOrDefault()?.Identifier.ValueText == receiver)
        {
            var callerPrefixes = syntaxRoot.DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Where(call => ArchitectureTestHelpers.GetInvokedMethodName(call) == helper.Identifier.ValueText)
                .Select(call => call.ArgumentList.Arguments.FirstOrDefault()?.Expression)
                .OfType<IdentifierNameSyntax>()
                .Where(argument => groupPrefixes.ContainsKey(argument.Identifier.ValueText))
                .Select(argument => groupPrefixes[argument.Identifier.ValueText])
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (callerPrefixes.Count > 0)
            {
                return callerPrefixes;
            }
        }

        return [groupPrefixes.GetValueOrDefault(receiver, string.Empty)];
    }

    private static Dictionary<string, HashSet<string>> LoadWiringCallSites(string repoRoot)
    {
        var callSites = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var srcRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");
        if (!Directory.Exists(srcRoot))
        {
            return callSites;
        }

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (ArchitectureTestHelpers.IsBuildOutputPath(file))
            {
                continue;
            }

            var relativeFile = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var stripped = ArchitectureTestHelpers.StripComments(File.ReadAllText(file));
            foreach (Match match in MapCallRegex.Matches(stripped))
            {
                var name = match.Groups["name"].Value;
                if (!callSites.TryGetValue(name, out var files))
                {
                    files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    callSites[name] = files;
                }

                files.Add(relativeFile);
            }
        }

        return callSites;
    }

    internal static bool IsFileWiredFromSource(
        string declaringFile,
        CompilationUnitSyntax syntaxRoot,
        IReadOnlyDictionary<string, HashSet<string>> wiringCallSites)
    {
        var publicMapMethods = syntaxRoot.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(method =>
                method.Modifiers.Any(m => m.ValueText == "public")
                && method.Modifiers.Any(m => m.ValueText == "static")
                && method.Identifier.ValueText.StartsWith("Map", StringComparison.Ordinal)
                && method.ParameterList.Parameters.Count > 0
                && method.ParameterList.Parameters[0].Modifiers.Any(m => m.ValueText == "this"))
            .Select(method => method.Identifier.ValueText)
            .ToList();

        if (publicMapMethods.Count == 0)
        {
            return true;
        }

        return publicMapMethods.Any(name =>
            wiringCallSites.TryGetValue(name, out var callers)
            && callers.Any(caller => !string.Equals(caller, declaringFile, StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> EnumerateEndpointFiles(string featuresRoot)
    {
        return Directory.EnumerateFiles(featuresRoot, "*Endpoints.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(featuresRoot, "*Endpoints.*.cs", SearchOption.AllDirectories))
            .Where(file => !ArchitectureTestHelpers.IsBuildOutputPath(file))
            .Distinct(StringComparer.Ordinal);
    }

    private static Dictionary<string, string> ResolveGroupPrefixes(CompilationUnitSyntax syntaxRoot)
    {
        var raw = CollectRawGroupAssignments(syntaxRoot);
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var iteration = 0; iteration < raw.Count + 1; iteration++)
        {
            var madeProgress = false;
            foreach (var (variable, parent, prefix) in raw)
            {
                if (resolved.ContainsKey(variable))
                {
                    continue;
                }

                resolved[variable] = parent is not null && resolved.TryGetValue(parent, out var parentPrefix)
                    ? parentPrefix + prefix
                    : prefix;
                madeProgress = true;
            }

            if (!madeProgress)
            {
                break;
            }
        }

        return resolved;
    }

    private static List<(string Var, string? Parent, string Prefix)> CollectRawGroupAssignments(CompilationUnitSyntax syntaxRoot)
    {
        var raw = new List<(string Var, string? Parent, string Prefix)>();
        foreach (var invocation in syntaxRoot.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!string.Equals(ArchitectureTestHelpers.GetInvokedMethodName(invocation), "MapGroup", StringComparison.Ordinal)
                || invocation.ArgumentList.Arguments.Count == 0)
            {
                continue;
            }

            if (TryExtractStringLiteral(invocation.ArgumentList.Arguments[0].Expression) is { } prefix
                && ArchitectureTestHelpers.GetAssignedVariableName(invocation) is { } variable)
            {
                raw.Add((variable, ArchitectureTestHelpers.GetReceiverIdentifier(invocation), prefix));
            }
        }

        return raw;
    }

    private static string NormalizeRoute(string route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return route;
        }

        var normalised = VersionPlaceholderRegex.Replace(route, "v1");
        normalised = RouteConstraintRegex.Replace(normalised, "{${name}}");
        normalised = Regex.Replace(normalised, "//+", "/");

        if (normalised.Length > 1 && normalised.EndsWith('/'))
        {
            normalised = normalised.TrimEnd('/');
        }

        return normalised;
    }

    private sealed record DiscoveredEndpoint(string Method, string Path, string SourceFile, int Line);
}
