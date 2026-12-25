// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class GrpcRequestCountingGuardTests
{
    // Services from a library, which bind their own request messages.
    private static readonly Dictionary<string, string> LibraryMappings = new(StringComparer.Ordinal)
    {
        ["MapGrpcHealthChecksService"] = "WithMessageSizeLimit",
        // Mapped in Development only.
        ["MapGrpcReflectionService"] = "MapGrpcReflectionService",
    };

    private static readonly Lazy<CompilationUnitSyntax[]> GrpcSources = new(ReadGrpcSources);

    [ArchitectureTest]
    public void EveryMappedGrpcService_CountsItsRequestMessages()
    {
        var mappings = GrpcSources.Value
            .SelectMany(static source => source.DescendantNodes().OfType<InvocationExpressionSyntax>())
            .Where(static call => ArchitectureTestHelpers.GetInvokedMethodName(call) is { } name
                && name.StartsWith("MapGrpc", StringComparison.Ordinal)
                && name.EndsWith("Service", StringComparison.Ordinal))
            .ToList();

        mappings.Should().HaveCountGreaterThan(LibraryMappings.Count);
        mappings.Where(static mapping => !IsBounded(mapping)).Select(static mapping => mapping.ToString()).Should().BeEmpty(
            "a mapped gRPC service must call WithBodyLimitRefusal() and carry a [BindServiceMethod] whose binding uses "
            + "CountedRequestBinder; a library service must be listed in " + nameof(LibraryMappings));
    }

    private static bool IsBounded(InvocationExpressionSyntax mapping)
    {
        var chain = ArchitectureTestHelpers.GetFluentChainInvocations(mapping)
            .Select(ArchitectureTestHelpers.GetInvokedMethodName)
            .ToList();
        return mapping.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax service }
            ? chain.Contains("WithBodyLimitRefusal") && HasCountedBinding(service.TypeArgumentList.Arguments[0])
            : LibraryMappings.TryGetValue(chain[0]!, out var requiredCall) && chain.Contains(requiredCall);
    }

    private static bool HasCountedBinding(TypeSyntax service)
        => ClassesNamed(SimpleName(service))
            .SelectMany(static type => type.AttributeLists.SelectMany(static list => list.Attributes))
            .Where(static attribute => attribute.Name.ToString() == "BindServiceMethod")
            .SelectMany(static attribute => attribute.DescendantNodes().OfType<TypeOfExpressionSyntax>())
            .SelectMany(static binding => ClassesNamed(SimpleName(binding.Type)))
            .Any(static binding => binding.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Any(static created => SimpleName(created.Type) == "CountedRequestBinder"));

    private static IEnumerable<ClassDeclarationSyntax> ClassesNamed(string name)
        => GrpcSources.Value
            .SelectMany(static source => source.DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Where(type => type.Identifier.ValueText == name);

    private static string SimpleName(TypeSyntax type) => type.ToString().Split('.')[^1];

    private static CompilationUnitSyntax[] ReadGrpcSources()
    {
        var sourceRoot = ArchitectureTestHelpers.CombinePath(ArchitectureTestHelpers.ResolveRepositoryRoot(), "src");
        return
        [
            .. Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
                .Where(path => !ArchitectureTestHelpers.IsBuildOutputPath(Path.GetRelativePath(sourceRoot, path)))
                .Select(File.ReadAllText)
                .Where(static text => text.Contains("Grpc", StringComparison.Ordinal))
                .Select(ArchitectureTestHelpers.ParseSyntaxTree),
        ];
    }
}
