// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReflectionJsonSerializerAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "HN0005";

    private static readonly ImmutableHashSet<string> GuardedMethodNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "Serialize",
            "SerializeAsync",
            "SerializeToDocument",
            "SerializeToElement",
            "SerializeToNode",
            "SerializeToUtf8Bytes",
            "Deserialize",
            "DeserializeAsync",
            "DeserializeAsyncEnumerable");

    // Non-AOT tool/test assemblies explicitly marked <PublishAot>false</PublishAot> or outside src/.
    private static readonly ImmutableHashSet<string> ExcludedAssemblyNames =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "honua-gp",
            "Honua.Geoprocessing.Testing",
            "Honua.Worker.Gdal",
            "SummaryTool",
            "AnalyzerBaseline",
            "LambdaDeployDriver",
            "Honua.Cng.ArtifactGen",
            "Honua.Mcp.ManifestGen");

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Reflection-based JsonSerializer overload called in AOT-eligible assembly",
        messageFormat: "'{0}' uses reflection-based System.Text.Json serialization. Pass a source-generated JsonTypeInfo<T>, JsonTypeInfo, or JsonSerializerContext instead.",
        category: "Honua.Aot",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description:
            "Generic and System.Type System.Text.Json.JsonSerializer.(Serialize|Deserialize)* overloads that do not " +
            "accept JsonTypeInfo<T>, JsonTypeInfo, or JsonSerializerContext rely on runtime reflection and fail under " +
            "Native AOT trimming. Pass a source-generated JsonTypeInfo instead.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(compilationContext =>
        {
            if (IsExcludedAssembly(compilationContext.Compilation.AssemblyName))
            {
                return;
            }

            compilationContext.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
        });
    }

    private static bool IsExcludedAssembly(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return false;
        }

        if (ExcludedAssemblyNames.Contains(assemblyName!))
        {
            return true;
        }

        return assemblyName!.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || assemblyName.IndexOf(".TestKit", StringComparison.OrdinalIgnoreCase) >= 0
            || assemblyName.EndsWith(".TestHost", StringComparison.OrdinalIgnoreCase)
            || assemblyName.EndsWith(".Benchmarks", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsExcludedFilePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalized = filePath!.Replace('\\', '/');
        return normalized.IndexOf("/tests/", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf("/scripts/", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
    {
        if (IsExcludedFilePath(context.Node.SyntaxTree.FilePath))
        {
            return;
        }

        var invocation = (InvocationExpressionSyntax)context.Node;
        var invokedName = GetInvokedMethodName(invocation);
        if (invokedName is null || !GuardedMethodNames.Contains(invokedName))
        {
            return;
        }

        if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method
            || !IsReflectionJsonSerializerMethod(method, context.Compilation))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, invocation.GetLocation(), method.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
    }

    private static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.Text,
            SimpleNameSyntax simpleName => simpleName.Identifier.Text,
            _ => null,
        };

    private static bool IsReflectionJsonSerializerMethod(IMethodSymbol method, Compilation compilation)
        => (method.IsGenericMethod || HasTypeParameter(method, compilation))
            && string.Equals(
                method.ContainingType?.ToDisplayString(),
                "System.Text.Json.JsonSerializer",
                StringComparison.Ordinal)
            && !HasAotMetadataParameter(method);

    private static bool HasTypeParameter(IMethodSymbol method, Compilation compilation)
    {
        var systemType = compilation.GetTypeByMetadataName("System.Type");
        if (systemType is null)
        {
            return false;
        }

        foreach (var parameter in method.Parameters)
        {
            if (SymbolEqualityComparer.Default.Equals(
                parameter.Type.WithNullableAnnotation(NullableAnnotation.None),
                systemType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAotMetadataParameter(IMethodSymbol method)
    {
        foreach (var parameter in method.Parameters)
        {
            var typeName = parameter.Type.OriginalDefinition.ToDisplayString();
            if (string.Equals(typeName, "System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>", StringComparison.Ordinal)
                || string.Equals(typeName, "System.Text.Json.Serialization.Metadata.JsonTypeInfo", StringComparison.Ordinal)
                || string.Equals(typeName, "System.Text.Json.Serialization.JsonSerializerContext", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
