// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class EndpointOutputCacheDecisionGuardTests
{
    private const string SourceRelativePath = "src";

    private static readonly string[] CredentialSurfaceMarkers =
    {
        "X-API-Key",
        "X-Esri-Authorization",
        "X-Honua-Embed-Key",
        "X-Honua-Token",
        "CredentialResponseCacheMetadata",
    };

    private static readonly HashSet<string> ReadVerbs = new(StringComparer.Ordinal)
    {
        "MapGet",
        "MapMethods",
    };

    private const string CacheDecisionMarker = "CacheOutput";

    [ArchitectureTest]
    public void EveryReadEndpointOnACredentialSurface_DeclaresACacheDecision()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var sourceRoot = ArchitectureTestHelpers.CombinePath(repoRoot, SourceRelativePath);
        Directory.Exists(sourceRoot)
            .Should().BeTrue($"the audited source directory should exist at {sourceRoot}");

        var endpointFiles = Directory.EnumerateFiles(sourceRoot, "*Endpoints.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(sourceRoot, "*Endpoints.*.cs", SearchOption.AllDirectories))
            .Where(path => !ArchitectureTestHelpers.IsBuildOutputPath(path))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal);

        var gaps = new List<string>();
        var scanned = 0;

        foreach (var file in endpointFiles)
        {
            var raw = File.ReadAllText(file);
            var commentFree = ArchitectureTestHelpers.StripComments(raw);
            if (!CredentialSurfaceMarkers.Any(marker => commentFree.Contains(marker, StringComparison.Ordinal)))
            {
                continue;
            }

            scanned++;
            gaps.AddRange(FindUncachedReadEndpointsInFile(repoRoot, file, raw));
        }

        scanned.Should().BeGreaterThan(
            0,
            "the guard depends on finding endpoint files that handle "
            + string.Join(", ", CredentialSurfaceMarkers)
            + "; zero matches usually means the header constants moved and this list needs to follow.");

        gaps.Should().BeEmpty(
            "a read route on a credential-handling endpoint file must call CacheOutput(...) on itself "
            + "or on its parent group. Responses that vary by a credential the caller presents, or that "
            + "carry a credential, are not a function of the URL the shared output cache keys on, so the "
            + "decision has to be stated rather than inherited from the base policy. Gaps:\n  - "
            + string.Join("\n  - ", gaps));
    }

    private static List<string> FindUncachedReadEndpointsInFile(string repoRoot, string file, string raw)
    {
        var gaps = new List<string>();
        var root = ArchitectureTestHelpers.ParseSyntaxTree(raw);

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var verb = ArchitectureTestHelpers.GetInvokedMethodName(invocation);
            if (verb is null || !ReadVerbs.Contains(verb) || invocation.ArgumentList.Arguments.Count == 0)
            {
                continue;
            }

            if (HasCacheDecision(ArchitectureTestHelpers.GetFluentChainInvocations(invocation))
                || HasGroupCacheDecision(invocation))
            {
                continue;
            }

            var route = ArchitectureTestHelpers.NormalizeWhitespace(invocation.ArgumentList.Arguments[0].Expression.ToString());
            gaps.Add($"{Path.GetRelativePath(repoRoot, file)}:{ArchitectureTestHelpers.GetLineNumber(invocation)} {verb} {route}");
        }

        return gaps;
    }

    private static bool HasGroupCacheDecision(InvocationExpressionSyntax invocation)
    {
        var receiver = ArchitectureTestHelpers.GetReceiverIdentifier(invocation);
        if (receiver is null)
        {
            return false;
        }

        var scope = ArchitectureTestHelpers.GetEnclosingCallableScope(invocation);
        var groupDecisions = ArchitectureTestHelpers.CollectGroupDecisionFlagsInScope(scope, invocation.SpanStart, HasCacheDecision);
        return groupDecisions.TryGetValue(receiver, out var groupHasDecision) && groupHasDecision;
    }

    private static bool HasCacheDecision(IReadOnlyList<InvocationExpressionSyntax> chain)
        => chain.Any(call => string.Equals(
            ArchitectureTestHelpers.GetInvokedMethodName(call),
            CacheDecisionMarker,
            StringComparison.Ordinal));
}
