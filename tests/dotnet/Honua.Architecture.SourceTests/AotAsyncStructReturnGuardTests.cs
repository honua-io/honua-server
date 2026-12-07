// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

// Guards Native AOT paths against new async methods that return structs across ValueTask chains
// or private/internal floating-point structs across Task chains. Existing public domain structs
// stay on a tight audited baseline so the surface can only shrink.
[Trait("Category", "Architecture")]
public sealed class AotAsyncStructReturnGuardTests
{
    private static readonly HashSet<string> AuditedAsyncValueTaskStructs = new(StringComparer.Ordinal)
    {
        "CrsDefinition",
        "Feature",
        "FeatureEditReceiptReplay",
        "FeatureExtent",
        "FeatureQuery",
        "HeavyWorkAdmissionDecision",
        "Lease",
        "LockEvaluation",
        "RasterCatalogSpatialPredicate",
        "RasterExtent",
        "RealtimePosition",
        "ScalingResult",
        "StorageBoundFeatureRead",
        "StyleLayerDescriptor",
    };

    private static readonly HashSet<string> AuditedNonPublicFloatingPointTaskStructs = new(StringComparer.Ordinal)
    {
        "AzureMonitorScalarReading",
        "CloudWatchSignalReading",
        "Facts",
        "RenderExtent",
        "ResolvedExtent",
        "RpcModel",
        "Wgs84Extent",
    };

    [ArchitectureTest]
    public void AsyncValueTaskMethods_ShouldNotIntroduceNewStructReturnTypes()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var (declaredStructs, asyncReturns) = ScanSourceTree(repositoryRoot);

        var violations = asyncReturns
            .Where(entry => entry.TaskKind == "ValueTask"
                && declaredStructs.ContainsKey(entry.ReturnType)
                && !AuditedAsyncValueTaskStructs.Contains(entry.ReturnType))
            .Select(entry => $"{entry.RelativePath}: async ValueTask<{entry.ReturnType}> {entry.MethodName}")
            .OrderBy(static line => line, StringComparer.Ordinal)
            .ToList();

        violations.Should().BeEmpty(
            $"return a sealed record or class instead of a struct from async ValueTask methods on Native AOT paths. Violations:\n{string.Join('\n', violations)}");
    }

    [ArchitectureTest]
    public void AsyncTaskMethods_ShouldNotIntroduceNewNonPublicFloatingPointStructReturnTypes()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var (declaredStructs, asyncReturns) = ScanSourceTree(repositoryRoot);

        var violations = asyncReturns
            .Where(entry => entry.TaskKind == "Task"
                && declaredStructs.TryGetValue(entry.ReturnType, out var info)
                && !info.IsPublic
                && info.HasFloatingPointMember
                && !AuditedNonPublicFloatingPointTaskStructs.Contains(entry.ReturnType))
            .Select(entry => $"{entry.RelativePath}: async Task<{entry.ReturnType}> {entry.MethodName}")
            .OrderBy(static line => line, StringComparer.Ordinal)
            .ToList();

        violations.Should().BeEmpty(
            $"return a sealed record or class instead of a non-public floating-point struct from async Task methods on Native AOT paths. Violations:\n{string.Join('\n', violations)}");
    }

    private static (Dictionary<string, DeclaredStructInfo> Structs, List<AsyncReturnSite> AsyncReturns) ScanSourceTree(
        string repositoryRoot)
    {
        var srcRoot = Path.Join(repositoryRoot, "src");
        var structs = new Dictionary<string, DeclaredStructInfo>(StringComparer.Ordinal);
        var asyncReturns = new List<AsyncReturnSite>();

        foreach (var filePath in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsGeneratedOrBuildPath(filePath))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(repositoryRoot, filePath).Replace('\\', '/');
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(filePath)).GetCompilationUnitRoot();
            CollectStructs(root, structs);
            CollectAsyncReturns(root, relativePath, asyncReturns);
        }

        return (structs, asyncReturns);
    }

    private static void CollectStructs(
        CompilationUnitSyntax root,
        Dictionary<string, DeclaredStructInfo> structs)
    {
        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var isStruct = typeDecl is StructDeclarationSyntax
                || (typeDecl is RecordDeclarationSyntax recordDecl
                    && recordDecl.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword));
            if (!isStruct || typeDecl.Modifiers.Any(SyntaxKind.RefKeyword))
            {
                continue;
            }

            var name = typeDecl.Identifier.Text;
            var isPublic = typeDecl.Modifiers.Any(SyntaxKind.PublicKeyword);
            var hasFloat = ContainsFloatingPointMember(typeDecl);

            if (structs.TryGetValue(name, out var existing))
            {
                structs[name] = new DeclaredStructInfo
                {
                    IsPublic = existing.IsPublic || isPublic,
                    HasFloatingPointMember = existing.HasFloatingPointMember || hasFloat
                };
            }
            else
            {
                structs[name] = new DeclaredStructInfo
                {
                    IsPublic = isPublic,
                    HasFloatingPointMember = hasFloat
                };
            }
        }
    }

    private static bool ContainsFloatingPointMember(TypeDeclarationSyntax typeDecl)
    {
        if (typeDecl.ParameterList is { } parameters &&
            parameters.Parameters.Any(static p => IsFloatingPointType(p.Type)))
        {
            return true;
        }

        foreach (var member in typeDecl.Members)
        {
            switch (member)
            {
                case FieldDeclarationSyntax field when IsFloatingPointType(field.Declaration.Type):
                case PropertyDeclarationSyntax property when IsFloatingPointType(property.Type):
                    return true;
            }
        }

        return false;
    }

    private static bool IsFloatingPointType(TypeSyntax? type) => type switch
    {
        NullableTypeSyntax nullable => IsFloatingPointType(nullable.ElementType),
        PredefinedTypeSyntax predefined => predefined.Keyword.Kind() is SyntaxKind.DoubleKeyword or SyntaxKind.FloatKeyword,
        IdentifierNameSyntax identifier => identifier.Identifier.Text is "Double" or "Single",
        _ => false
    };

    private static void CollectAsyncReturns(
        CompilationUnitSyntax root,
        string relativePath,
        List<AsyncReturnSite> results)
    {
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (!method.Modifiers.Any(SyntaxKind.AsyncKeyword))
            {
                continue;
            }

            if (TryExtractTaskReturn(method.ReturnType) is { } extracted)
            {
                results.Add(new AsyncReturnSite
                {
                    RelativePath = relativePath,
                    TaskKind = extracted.TaskKind,
                    ReturnType = extracted.ReturnType,
                    MethodName = method.Identifier.Text
                });
            }
        }
    }

    private static (string TaskKind, string ReturnType)? TryExtractTaskReturn(TypeSyntax returnType)
    {
        if (returnType is QualifiedNameSyntax qualified)
        {
            return TryExtractTaskReturn(qualified.Right);
        }

        if (returnType is not GenericNameSyntax generic || generic.TypeArgumentList.Arguments.Count != 1)
        {
            return null;
        }

        var taskKind = generic.Identifier.Text;
        if (taskKind is not ("Task" or "ValueTask"))
        {
            return null;
        }

        var unwrapped = UnwrapNullable(generic.TypeArgumentList.Arguments[0]);
        var typeName = unwrapped switch
        {
            IdentifierNameSyntax id => id.Identifier.Text,
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            _ => null
        };
        return typeName is null ? null : (taskKind, typeName);
    }

    private static TypeSyntax UnwrapNullable(TypeSyntax type)
        => type is NullableTypeSyntax nullable ? nullable.ElementType : type;

    private static bool IsGeneratedOrBuildPath(string filePath)
        => filePath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || filePath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private sealed record DeclaredStructInfo
    {
        public bool IsPublic { get; init; }
        public bool HasFloatingPointMember { get; init; }
    }

    private sealed record AsyncReturnSite
    {
        public required string RelativePath { get; init; }
        public required string TaskKind { get; init; }
        public required string ReturnType { get; init; }
        public required string MethodName { get; init; }
    }
}
