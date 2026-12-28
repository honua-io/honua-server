// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Honua.Architecture.Tests;

internal static class EndpointBehaviorCoverageAnalyzer
{
    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private static readonly HashSet<string> IntegrationAttributes = new(StringComparer.Ordinal)
    {
        "IntegrationTest",
        "IntegrationTestAttribute",
        "IntegrationTheory",
        "IntegrationTheoryAttribute",
    };

    private static readonly HashSet<string> BodyReadMethods = new(StringComparer.Ordinal)
    {
        "ReadAsStringAsync",
        "ReadAsByteArrayAsync",
        "ReadAsStreamAsync",
        "ReadFromJsonAsync",
        "GetStringAsync",
        "GetByteArrayAsync",
        "GetStreamAsync",
        "GetFromJsonAsync",
        "Deserialize",
        "DeserializeAsync",
        "Decode",
        "AssertGeoServicesErrorAsync",
        "AssertGeoServicesError",
    };

    private static readonly HashSet<string> PayloadInspectionMembers = new(StringComparer.Ordinal)
    {
        "RootElement",
        "GetProperty",
        "TryGetProperty",
        "Trailers",
        "Detail",
        "Location",
        "ETag",
        "Allow",
        "RetryAfter",
        "ContentRange",
        "ContentLength",
        "ContentDisposition",
        "AcceptRanges",
    };

    private static readonly HashSet<string> HttpRequestMethods = new(StringComparer.Ordinal)
    {
        "GetAsync",
        "PostAsync",
        "PutAsync",
        "PatchAsync",
        "DeleteAsync",
        "SendAsync",
        "PostAsJsonAsync",
        "PutAsJsonAsync",
        "PatchAsJsonAsync",
    };

    private static readonly HashSet<string> NonHttpAssertionExclusions = new(StringComparer.Ordinal)
    {
        "StatusCode",
        "IsSuccessStatusCode",
        "ContentType",
        "MediaType",
    };

    private sealed record BehaviorSearchContext(
        List<MethodDeclarationSyntax> Siblings,
        HashSet<MethodDeclarationSyntax> Visited);

    private sealed record EndpointMethodBinding(
        string TypeName,
        MethodDeclarationSyntax Method,
        string[] Endpoints);

    private sealed record IndexedSources(
        Dictionary<string, List<MethodDeclarationSyntax>> MethodsByType,
        List<EndpointMethodBinding> EndpointMethods);

    internal static (string[] Missing, string[] Stale) EvaluateCoverage(
        IEnumerable<string> registered,
        IReadOnlySet<string> covered,
        IReadOnlySet<string> baseline)
    {
        var unverified = registered
            .Where(ep => !IsEndpointCovered(ep, covered))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static ep => ep, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var unverifiedSet = new HashSet<string>(unverified, StringComparer.OrdinalIgnoreCase);
        var missing = unverified.Where(ep => !baseline.Contains(ep)).ToArray();
        var stale = baseline
            .Where(ep => !unverifiedSet.Contains(ep))
            .OrderBy(static ep => ep, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (missing, stale);
    }

    internal static string[] CollectRegisteredEndpoints(string repoRoot)
    {
        var serverDir = ArchitectureTestHelpers.CombinePath(repoRoot, "src", "Honua.Server");
        var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(serverDir, "EndpointRegistry*.cs", SearchOption.TopDirectoryOnly))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), ParseOptions, path: path).GetRoot();
            foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                if (TryExtractEndpointPair(creation) is { } key)
                {
                    endpoints.Add(key);
                }
            }
        }

        return endpoints.OrderBy(static ep => ep, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static HashSet<string> CollectBehaviorCoveredEndpoints(string testsRoot)
    {
        var sources = new List<(string Label, string Source)>();
        foreach (var path in Directory.EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = path.Replace('\\', '/');
            if (normalized.Contains("/bin/", StringComparison.Ordinal) || normalized.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }

            var content = File.ReadAllText(path);
            if (content.Contains("[Endpoint(", StringComparison.Ordinal)
                || content.Contains("partial class ", StringComparison.Ordinal))
            {
                sources.Add((normalized, content));
            }
        }

        return CollectBehaviorCoveredFromSources(sources);
    }

    internal static HashSet<string> CollectBehaviorCoveredFromSources(IEnumerable<(string Label, string Source)> sources)
    {
        var index = new IndexedSources(new Dictionary<string, List<MethodDeclarationSyntax>>(StringComparer.Ordinal), []);
        foreach (var entry in sources)
        {
            IndexSourceMethods(entry, index);
        }

        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in index.EndpointMethods)
        {
            var context = new BehaviorSearchContext(index.MethodsByType[binding.TypeName], []);
            if (HasBehaviorAssertion(binding.Method, context, 0))
            {
                covered.UnionWith(binding.Endpoints);
            }
        }

        return covered;
    }

    private static void IndexSourceMethods((string Label, string Source) entry, IndexedSources index)
    {
        var root = CSharpSyntaxTree.ParseText(entry.Source, ParseOptions, path: entry.Label).GetRoot();
        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var typeName = typeDecl.Identifier.Text;
            if (!index.MethodsByType.TryGetValue(typeName, out var list))
            {
                list = [];
                index.MethodsByType[typeName] = list;
            }

            foreach (var method in typeDecl.Members.OfType<MethodDeclarationSyntax>())
            {
                list.Add(method);
                var endpoints = ExtractIntegrationEndpoints(method);
                if (endpoints.Length > 0)
                {
                    index.EndpointMethods.Add(new EndpointMethodBinding(typeName, method, endpoints));
                }
            }
        }
    }

    private static bool IsEndpointCovered(string endpoint, IReadOnlySet<string> covered)
    {
        if (covered.Contains(endpoint))
        {
            return true;
        }

        var space = endpoint.IndexOf(' ');
        return space > 0 && covered.Contains("* " + endpoint[(space + 1)..]);
    }

    private static string? TryExtractEndpointPair(BaseObjectCreationExpressionSyntax creation)
    {
        var args = creation.ArgumentList?.Arguments;
        if (args is null || args.Value.Count < 2)
        {
            return null;
        }

        if (args.Value[0].Expression is not LiteralExpressionSyntax methodLit
            || !methodLit.IsKind(SyntaxKind.StringLiteralExpression)
            || args.Value[1].Expression is not LiteralExpressionSyntax pathLit
            || !pathLit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            return null;
        }

        var method = methodLit.Token.ValueText.Trim().ToUpperInvariant();
        var route = pathLit.Token.ValueText.Trim();
        return method.Length > 0 && route.StartsWith('/') ? $"{method} {route}" : null;
    }

    private static string[] ExtractIntegrationEndpoints(MethodDeclarationSyntax method)
    {
        var attributes = method.AttributeLists.SelectMany(static list => list.Attributes).ToArray();
        if (!attributes.Any(static attr => IntegrationAttributes.Contains(attr.Name.ToString())))
        {
            return [];
        }

        var endpoints = new List<string>();
        foreach (var attr in attributes)
        {
            if (attr.Name.ToString() is not ("Endpoint" or "EndpointAttribute"))
            {
                continue;
            }

            if (attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal
                && literal.IsKind(SyntaxKind.StringLiteralExpression))
            {
                endpoints.Add(NormalizeEndpoint(literal.Token.ValueText));
            }
        }

        return endpoints.ToArray();
    }

    private static string NormalizeEndpoint(string raw)
    {
        var parts = raw.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return raw.Trim();
        }

        var path = parts[1].Trim();
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        return $"{parts[0].ToUpperInvariant()} {path}";
    }

    private static bool HasBehaviorAssertion(
        MethodDeclarationSyntax method,
        BehaviorSearchContext context,
        int depth)
    {
        if (depth > 3 || !context.Visited.Add(method))
        {
            return false;
        }

        SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        if (body is null)
        {
            return false;
        }

        if (DirectlyInspectsBehavior(body))
        {
            return true;
        }

        foreach (var invocation in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (GetInvokedName(invocation) is not { } calledName)
            {
                continue;
            }

            foreach (var candidate in context.Siblings.Where(m => m.Identifier.Text == calledName))
            {
                if (HasBehaviorAssertion(candidate, context, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool DirectlyInspectsBehavior(SyntaxNode body)
    {
        var invocations = body.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        var memberAccesses = body.DescendantNodes().OfType<MemberAccessExpressionSyntax>().ToArray();
        if (invocations.Any(static inv => GetInvokedName(inv) is { } name && BodyReadMethods.Contains(name))
            || memberAccesses.Any(static access => PayloadInspectionMembers.Contains(access.Name.Identifier.Text)))
        {
            return true;
        }

        var httpCallCount = invocations.Count(static inv => GetInvokedName(inv) is { } name && HttpRequestMethods.Contains(name));
        var hasGet = invocations.Any(static inv => GetInvokedName(inv) is "GetAsync" or "GetFromJsonAsync");
        return (httpCallCount >= 2 && hasGet) || (httpCallCount == 0 && HasNonStatusAssertion(invocations));
    }

    private static bool HasNonStatusAssertion(InvocationExpressionSyntax[] invocations)
    {
        foreach (var inv in invocations)
        {
            var name = GetInvokedName(inv);
            if (name is not ("Should" or "Equal" or "NotEqual" or "True" or "False" or "Contains" or "NotEmpty" or "Single"))
            {
                continue;
            }

            var text = inv.ToString();
            if (!NonHttpAssertionExclusions.Any(excl => text.Contains(excl, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetInvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
        _ => null,
    };
}
