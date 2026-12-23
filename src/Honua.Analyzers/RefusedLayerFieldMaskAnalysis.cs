// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerFieldMaskAnalysis
{
    private const string ChecksFieldMaskAttributeName = "ChecksFieldMaskAtCaller";

    private static readonly ImmutableHashSet<string> RasterOnlyTypeAllowlist =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "Wcs20Handler");

    public static void AnalyzeAccessInvocation(SyntaxNodeAnalysisContext context)
    {
        var filePath = context.Node.SyntaxTree.FilePath;
        if (ReflectionJsonSerializerAnalyzer.IsExcludedFilePath(filePath) || IsExcludedAccessFile(filePath))
        {
            return;
        }

        var invocation = (InvocationExpressionSyntax)context.Node;
        var invokedName = RefusedLayerSyntaxHelpers.GetInvokedMethodName(invocation);
        if (!string.Equals(invokedName, "EvaluateResourceAccessAsync", StringComparison.Ordinal)
            && !string.Equals(invokedName, "IsResourceAccessibleAsync", StringComparison.Ordinal))
        {
            return;
        }

        var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
        if (!IsAccessPolicyHelperMethod(invocation, method) || IsAllowedAccessCheckSite(invocation, context))
        {
            return;
        }

        var memberName = context.ContainingSymbol?.Name ?? "(unknown)";
        var targetName = method?.Name ?? invokedName!;
        context.ReportDiagnostic(
            Diagnostic.Create(
                RefusedLayerInvariantAnalyzer.MissingFieldMaskRule,
                invocation.GetLocation(),
                memberName,
                targetName));
    }

    private static bool IsExcludedAccessFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalized = filePath!.Replace('\\', '/');
        return normalized.EndsWith("/AccessPolicyHelpers.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/CallerVisibleSchema.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAccessPolicyHelperMethod(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        var typeName = method?.ContainingType?.Name ?? RefusedLayerSyntaxHelpers.GetReceiverTypeOrIdentifierName(invocation);
        return string.Equals(typeName, "AccessPolicyHelpers", StringComparison.Ordinal);
    }

    private static bool IsAllowedAccessCheckSite(InvocationExpressionSyntax invocation, SyntaxNodeAnalysisContext context)
    {
        var containingType = context.ContainingSymbol?.ContainingType;
        if (containingType is not null
            && (string.Equals(containingType.Name, "AccessPolicyHelpers", StringComparison.Ordinal)
                || string.Equals(containingType.Name, "CallerVisibleSchema", StringComparison.Ordinal)
                || RasterOnlyTypeAllowlist.Contains(containingType.Name)
                || RefusedLayerSyntaxHelpers.HasAttributeNamed(containingType, ChecksFieldMaskAttributeName)))
        {
            return true;
        }

        if (context.ContainingSymbol is not null
            && RefusedLayerSyntaxHelpers.HasAttributeNamed(context.ContainingSymbol, ChecksFieldMaskAttributeName))
        {
            return true;
        }

        if (RefusedLayerSyntaxHelpers.HasAllowCommentOnNodeOrStatement(
                invocation,
                RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId))
        {
            return true;
        }

        var scope = FindEnclosingMethodBody(invocation);
        return scope is not null && MethodChecksFieldMask(scope, context);
    }

    private static SyntaxNode? FindEnclosingMethodBody(SyntaxNode node)
    {
        var current = node.Parent;
        while (current is not null)
        {
            switch (current)
            {
                case AnonymousFunctionExpressionSyntax anonymous:
                    return anonymous.Body;
                case BaseMethodDeclarationSyntax method:
                    return (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression;
                case LocalFunctionStatementSyntax localFn:
                    return (SyntaxNode?)localFn.Body ?? localFn.ExpressionBody?.Expression;
                case AccessorDeclarationSyntax accessor:
                    return (SyntaxNode?)accessor.Body ?? accessor.ExpressionBody?.Expression;
                case GlobalStatementSyntax globalStatement:
                    return globalStatement.Parent as CompilationUnitSyntax;
                case CompilationUnitSyntax:
                    return null;
            }

            current = current.Parent;
        }

        return null;
    }

    private static bool MethodChecksFieldMask(SyntaxNode body, SyntaxNodeAnalysisContext context)
    {
        if (body is CompilationUnitSyntax compilationUnit)
        {
            foreach (var globalStatement in compilationUnit.Members.OfType<GlobalStatementSyntax>())
            {
                if (BodyChecksFieldMask(globalStatement.Statement, context))
                {
                    return true;
                }
            }

            return false;
        }

        return BodyChecksFieldMask(body, context);
    }

    private static bool BodyChecksFieldMask(SyntaxNode body, SyntaxNodeAnalysisContext context)
    {
        foreach (var invocation in body.DescendantNodesAndSelf(RefusedLayerSyntaxHelpers.IsSameFunctionBody).OfType<InvocationExpressionSyntax>())
        {
            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (IsFieldMaskCheckCall(invocation, method))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFieldMaskCheckCall(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        var methodName = method?.Name ?? RefusedLayerSyntaxHelpers.GetInvokedMethodName(invocation);
        var typeName = method?.ContainingType?.Name ?? RefusedLayerSyntaxHelpers.GetReceiverTypeOrIdentifierName(invocation);

        if (string.Equals(typeName, "CallerVisibleSchema", StringComparison.Ordinal))
        {
            return string.Equals(methodName, "HideMaskedFieldsUnlessRefusedAsync", StringComparison.Ordinal)
                || string.Equals(methodName, "HideMaskedFieldsAsync", StringComparison.Ordinal);
        }

        if (string.Equals(typeName, "GeoServicesWithheldFields", StringComparison.Ordinal))
        {
            return string.Equals(methodName, "HideMaskedFieldsAsync", StringComparison.Ordinal);
        }

        return string.Equals(typeName, "IFieldMaskSource", StringComparison.Ordinal)
            && string.Equals(methodName, "ResolveAsync", StringComparison.Ordinal);
    }
}
