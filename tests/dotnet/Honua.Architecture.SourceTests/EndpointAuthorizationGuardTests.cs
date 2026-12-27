// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class EndpointAuthorizationGuardTests
{
    private static readonly string[] FeaturesRelativePaths = ["src/Honua.Server/Features", "src/Honua.Ai/Features"];
    private const string SurfacePlaneEndpointsRelativePath = "src/Honua.Server/Startup/ServerSurfacePlaneEndpoints.cs";
    private const string BaselineRelativePath = "tests/dotnet/Honua.Architecture.SourceTests/endpoint-authorization-baseline.txt";
    private static readonly string[] MutationVerbs = ["MapPost", "MapPut", "MapDelete", "MapPatch"];
    private static readonly string[] BaselinedVerbs = ["MapGet", "MapMethods"];

    // Mutation routes that are reachable without credentials on purpose and authorize inside the
    // handler. The MCP POST dispatcher admits only the anonymous handshake, discovery and listing,
    // and rejects anonymous tools/call and resources/read; the MCP DELETE checks that the session
    // belongs to the caller. Add an entry only with that kind of in-handler check.
    private static readonly string[] ReviewedAnonymousMutationRoutes =
    [
        "src/Honua.Ai/Features/Protocols/Mcp/Mcp/McpEndpointExtensions.cs MapDelete RoutePath",
        "src/Honua.Ai/Features/Protocols/Mcp/Mcp/McpEndpointExtensions.cs MapPost RoutePath",
    ];

    // Public gRPC services mapped without an explicit route-level RequireAdminAuthorization() call
    // because their RPCs serve public/data-plane operations or authorize per RPC inside the handler.
    private static readonly string[] ReviewedNonAdminGrpcServices =
    [
        "src/Honua.Server/Startup/ServerSurfacePlaneEndpoints.cs Honua.Server.Features.Protocols.Grpc.HonuaFeatureService",
        "src/Honua.Server/Startup/ServerSurfacePlaneEndpoints.cs Honua.Geoprocessing.HonuaProcessService",
        "src/Honua.Server/Startup/ServerSurfacePlaneEndpoints.cs Honua.Scene.Grpc.HonuaSceneGrpcService",
        "src/Honua.Server/Startup/ServerSurfacePlaneEndpoints.cs Honua.Scene.Grpc.HonuaTileGrpcService",
        "src/Honua.Server/Startup/ServerSurfacePlaneEndpoints.cs Honua.Scene.Grpc.HonuaElevationGrpcService",
    ];

    private static readonly string[] AuthOptInMarkers =
    {
        "RequireAuthorization",
        "RequireAdminAuthorization",
        // Narrow operation-approval policy: admits only full administrators
        // or scoped admin API keys carrying the explicit admin:approve grant.
        "RequireAdminApproveAuthorization",
        "RequireAdminApiKey",
        "RequirePermission",
        "RequireRole",
        "RequireScope",
        "AllowAnonymous",
        // Temporal history auth helpers wrap RequireAuthorization with a distinct
        // policy per surface (history read, diff read, rollback execute); recognize them explicitly.
        "RequireTemporalHistoryRead",
        "RequireTemporalDiffRead",
        "RequireTemporalRollbackExecute",
        // Read-only ops-reader policy (A12): a method-aware Require*Authorization helper that admits
        // ops:read/admin for safe reads while still requiring full admin write for mutating routes.
        "RequireOpsReadAuthorization",
        // Controlled-conformance mutation policy: a narrowly scoped write
        // credential for the scheduled SDK conformance runner, additionally gated per run by an
        // ownership token checked inside each handler.
        "RequireConformanceMutateAuthorization",
    };

    // Helpers that take a route builder and apply AllowAnonymous or an authorization policy to it,
    // trusted only inside the directory that defines them.
    private const string SensorThingsDirectory = "src/Honua.Protocols/SensorThings/";
    private static readonly string[] SensorThingsAuthorizationWrappers =
    {
        "ConfigureCoreWrite",
        "ConfigureReadAuthorization",
        "ConfigureWriteAuthorization",
    };

    [ArchitectureTest]
    public void EveryMutationEndpoint_HasExplicitAuthorizationDecision()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();

        var found = FindUnmarkedRoutes(repoRoot, MutationVerbs);
        var gaps = SubtractMultiset(found, ReviewedAnonymousMutationRoutes);
        var stale = SubtractMultiset(ReviewedAnonymousMutationRoutes, found);

        stale.Should().BeEmpty("reviewed anonymous mutation routes must still exist unmarked: " + string.Join("; ", stale));
        gaps.Should().BeEmpty(
            "every HTTP mutation route in any src project must call one of "
            + string.Join(", ", AuthOptInMarkers)
            + " on the route itself, its parent group or the group passed into its mapping method; intentionally "
            + "public endpoints must opt in via AllowAnonymous() so the decision is visible to reviewers. Unmarked: "
            + string.Join("; ", gaps));
    }

    [ArchitectureTest]
    public void EveryReadEndpoint_HasExplicitAuthorizationDecisionOrReviewedBaselineEntry()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var gaps = FindUnmarkedRoutes(repoRoot, BaselinedVerbs);
        var baseline = ReadBaseline(repoRoot);

        var unreviewed = SubtractMultiset(gaps, baseline);
        var stale = SubtractMultiset(baseline, gaps);

        unreviewed.Should().BeEmpty(
            "there is no fallback authorization policy, so a GET or MapMethods route without an authorization "
            + "marker is anonymous unless its handler checks access; mark the route or group, or add the route to "
            + BaselineRelativePath + " after confirming the handler's access check. Unreviewed: "
            + string.Join("; ", unreviewed));
        stale.Should().BeEmpty(
            "baseline entries must match an unmarked route; remove entries for routes that were marked, renamed "
            + "or deleted from " + BaselineRelativePath + ". Stale: " + string.Join("; ", stale));
    }

    [ArchitectureTest]
    public void GrpcSpecServiceMapping_RequiresCanonicalAdminAuthorization()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var discovered = DiscoverGrpcServiceMappings(repoRoot);

        discovered.Should().NotBeEmpty("the gRPC authorization guard must discover MapGrpcService<T>() calls under src/");

        var specMappings = discovered
            .Where(d => string.Equals(d.RelativePath, SurfacePlaneEndpointsRelativePath, StringComparison.Ordinal)
                && string.Equals(d.ServiceType, "Honua.Server.Features.Spec.HonuaSpecService", StringComparison.Ordinal))
            .ToList();

        specMappings.Should().ContainSingle(
            "geospatial.v1.SpecService must be mapped once in " + SurfacePlaneEndpointsRelativePath);
        specMappings[0].RequiresAdmin.Should().BeTrue(
            "geospatial.v1.SpecService plan/apply/cancel operations must inherit the same "
            + "Admin authorization policy as their POST-based REST twins before handler execution");

        var unmarkedGrpc = discovered
            .Where(d => !d.RequiresAdmin)
            .Select(d => d.RelativePath + " " + d.ServiceType)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        SubtractMultiset(ReviewedNonAdminGrpcServices, unmarkedGrpc).Should().BeEmpty(
            "reviewed non-admin gRPC services must still exist unmarked");
        SubtractMultiset(unmarkedGrpc, ReviewedNonAdminGrpcServices).Should().BeEmpty(
            "every MapGrpcService<T>() call must call RequireAdminAuthorization() or be explicitly listed in "
            + nameof(ReviewedNonAdminGrpcServices) + " after confirming its RPC-level auth");
    }

    private static List<(string RelativePath, string ServiceType, bool RequiresAdmin)> DiscoverGrpcServiceMappings(string repoRoot)
    {
        var discovered = new List<(string RelativePath, string ServiceType, bool RequiresAdmin)>();
        foreach (var file in EnumerateSourceFiles(repoRoot))
        {
            var root = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file));
            var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');

            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax
                    {
                        Name: GenericNameSyntax { Identifier.ValueText: "MapGrpcService", TypeArgumentList.Arguments.Count: 1 } genericName,
                    })
                {
                    continue;
                }

                var serviceType = ArchitectureTestHelpers.NormalizeWhitespace(genericName.TypeArgumentList.Arguments[0].ToString());
                var requiresAdmin = ArchitectureTestHelpers.GetFluentChainInvocations(invocation).Any(call =>
                    string.Equals(ArchitectureTestHelpers.GetInvokedMethodName(call), "RequireAdminAuthorization", StringComparison.Ordinal));
                discovered.Add((relativePath, serviceType, requiresAdmin));
            }
        }

        return discovered;
    }

    [ArchitectureTest]
    public void AuditedFeaturesDirectory_ContainsEndpointFiles()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var featureRoots = FeaturesRelativePaths.Select(path => ArchitectureTestHelpers.CombinePath(repoRoot, path)).ToArray();
        foreach (var featuresRoot in featureRoots)
        {
            EnumerateEndpointFiles(featuresRoot).Should().NotBeEmpty();
        }

        var fileCount = featureRoots.Sum(path => EnumerateEndpointFiles(path).Count());

        fileCount.Should().BeGreaterThan(50,
            "the architecture guard depends on scanning *Endpoints.cs and *Endpoints.*.cs files in src/Honua.Server/Features; "
            + "a count this low usually means the directory layout changed and the scanner needs to follow.");
    }

    private static List<string> FindUnmarkedRoutes(string repoRoot, IReadOnlyCollection<string> verbs)
    {
        var gaps = new List<string>();
        var verbSet = new HashSet<string>(verbs, StringComparer.Ordinal);
        var totalScanned = 0;

        foreach (var file in EnumerateSourceFiles(repoRoot))
        {
            var root = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file));
            var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var (found, scannedCount) = FindUnmarkedRoutesInFile(relativePath, root, verbSet);
            totalScanned += scannedCount;
            gaps.AddRange(found.Select(route => relativePath + " " + route));
        }

        totalScanned.Should().BeGreaterThan(0,
            "the route authorization guard must discover Map* route registrations under src/");

        gaps.Sort(StringComparer.Ordinal);
        return gaps;
    }

    private static IEnumerable<string> EnumerateSourceFiles(string repoRoot)
    {
        var sourceRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");
        return Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !ArchitectureTestHelpers.IsBuildOutputPath(Path.GetRelativePath(sourceRoot, path)));
    }

    private static IEnumerable<string> EnumerateEndpointFiles(string root)
        => Directory.EnumerateFiles(root, "*Endpoints.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(root, "*Endpoints.*.cs", SearchOption.AllDirectories))
            .Where(path => !ArchitectureTestHelpers.IsBuildOutputPath(path))
            .Distinct(StringComparer.Ordinal);

    private static (List<string> Unmarked, int ScannedCount) FindUnmarkedRoutesInFile(
        string relativePath,
        CompilationUnitSyntax root,
        HashSet<string> verbs)
    {
        var results = new List<string>();
        var scannedCount = 0;

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax || invocation.ArgumentList.Arguments.Count == 0)
            {
                continue;
            }

            var verb = ArchitectureTestHelpers.GetInvokedMethodName(invocation);
            if (verb is null || !verbs.Contains(verb))
            {
                continue;
            }

            scannedCount++;
            if (HasAuthorizationDecision(relativePath, root, invocation))
            {
                continue;
            }

            var route = ArchitectureTestHelpers.NormalizeWhitespace(invocation.ArgumentList.Arguments[0].Expression.ToString());
            results.Add(verb + " " + route);
        }

        return (results, scannedCount);
    }

    private static bool HasAuthorizationDecision(
        string relativePath,
        CompilationUnitSyntax root,
        InvocationExpressionSyntax invocation)
    {
        var chain = ArchitectureTestHelpers.GetFluentChainInvocations(invocation);
        if (HasAuthMarker(chain) || IsInsideAuthorizationWrapper(relativePath, invocation))
        {
            return true;
        }

        var receiver = ArchitectureTestHelpers.GetReceiverIdentifier(invocation);
        if (receiver is not null && IsAuthorizedReceiver(root, invocation, receiver))
        {
            return true;
        }

        var assignedVar = ArchitectureTestHelpers.GetAssignedVariableName(invocation);
        return assignedVar is not null && HasPostStatementAuthCall(invocation, assignedVar);
    }

    private static bool HasAuthMarker(IReadOnlyList<InvocationExpressionSyntax> chain)
        => chain.Any(call =>
        {
            var name = ArchitectureTestHelpers.GetInvokedMethodName(call);
            return name is not null && AuthOptInMarkers.Any(marker =>
                string.Equals(name, marker, StringComparison.Ordinal) ||
                name.Contains(marker, StringComparison.Ordinal));
        });

    private static bool IsAuthorizedReceiver(
        CompilationUnitSyntax root,
        InvocationExpressionSyntax invocation,
        string receiver)
    {
        var scope = ArchitectureTestHelpers.GetEnclosingCallableScope(invocation);
        var groupFlags = ArchitectureTestHelpers.CollectGroupDecisionFlagsInScope(
            scope,
            invocation.SpanStart,
            HasAuthMarker);

        if (groupFlags.TryGetValue(receiver, out var hasGroupAuth))
        {
            return hasGroupAuth;
        }

        return IsAuthorizedGroupParameter(root, scope, receiver);
    }

    private static bool IsInsideAuthorizationWrapper(string relativePath, InvocationExpressionSyntax invocation)
    {
        if (!relativePath.StartsWith(SensorThingsDirectory, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ancestor in invocation.Ancestors().OfType<InvocationExpressionSyntax>())
        {
            var name = ArchitectureTestHelpers.GetInvokedMethodName(ancestor);
            if (name is not null && SensorThingsAuthorizationWrappers.Contains(name, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // A route mapped on a builder parameter of a private helper, e.g.
    // `private static void MapImportRoutes(IEndpointRouteBuilder group, ...)`, inherits the
    // group's decision when every use of that helper in the file passes an authorized MapGroup
    // variable as its first argument.
    private static bool IsAuthorizedGroupParameter(
        CompilationUnitSyntax root,
        SyntaxNode scope,
        string receiver)
    {
        if (scope is not MethodDeclarationSyntax method || !IsPrivateStaticRouteHelper(method, receiver))
        {
            return false;
        }

        var methodName = method.Identifier.ValueText;
        var uses = root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(call => string.Equals(ArchitectureTestHelpers.GetInvokedMethodName(call), methodName, StringComparison.Ordinal))
            .ToList();

        return uses.Count > 0 && uses.All(PassesAuthorizedGroup);
    }

    private static bool IsPrivateStaticRouteHelper(MethodDeclarationSyntax method, string receiver)
    {
        var isPrivateStatic = method.Modifiers.Any(m => m.ValueText == "private")
            && method.Modifiers.Any(m => m.ValueText == "static");
        if (!isPrivateStatic || method.ParameterList.Parameters.Count == 0)
        {
            return false;
        }

        var firstParam = method.ParameterList.Parameters[0];
        if (!string.Equals(firstParam.Identifier.ValueText, receiver, StringComparison.Ordinal))
        {
            return false;
        }

        return (firstParam.Type?.ToString() ?? string.Empty) is
            "IEndpointRouteBuilder" or "RouteGroupBuilder" or "IVersionedEndpointRouteBuilder"
            or "Microsoft.AspNetCore.Routing.IEndpointRouteBuilder"
            or "Microsoft.AspNetCore.Routing.RouteGroupBuilder"
            or "Asp.Versioning.Builder.IVersionedEndpointRouteBuilder";
    }

    private static bool PassesAuthorizedGroup(InvocationExpressionSyntax call)
    {
        if (call.ArgumentList.Arguments.Count == 0)
        {
            return false;
        }

        if (call.ArgumentList.Arguments[0].Expression is not IdentifierNameSyntax argId)
        {
            return false;
        }

        var callerScope = ArchitectureTestHelpers.GetEnclosingCallableScope(call);
        var callerGroups = ArchitectureTestHelpers.CollectGroupDecisionFlagsInScope(
            callerScope,
            call.SpanStart,
            HasAuthMarker);

        return callerGroups.TryGetValue(argId.Identifier.ValueText, out var authorized) && authorized;
    }

    private static bool HasPostStatementAuthCall(InvocationExpressionSyntax invocation, string assignedVariable)
    {
        foreach (var statement in ArchitectureTestHelpers.GetSubsequentStatementsInBlock(invocation))
        {
            foreach (var call in statement.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var receiver = ArchitectureTestHelpers.GetReceiverIdentifier(call);
                if (!string.Equals(receiver, assignedVariable, StringComparison.Ordinal))
                {
                    continue;
                }

                var methodName = ArchitectureTestHelpers.GetInvokedMethodName(call);
                if (methodName is not null && AuthOptInMarkers.Any(marker =>
                        string.Equals(methodName, marker, StringComparison.Ordinal) ||
                        methodName.Contains(marker, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<string> ReadBaseline(string repoRoot)
        => File.ReadAllLines(ArchitectureTestHelpers.CombinePath(repoRoot, BaselineRelativePath))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();

    private static List<string> SubtractMultiset(IEnumerable<string> source, IEnumerable<string> toRemove)
    {
        var remaining = source.ToList();
        foreach (var entry in toRemove)
        {
            remaining.Remove(entry);
        }

        return remaining;
    }
}
