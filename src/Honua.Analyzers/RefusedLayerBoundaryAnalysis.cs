// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerBoundaryAnalysis
{
    private static readonly ImmutableHashSet<string> RefusalBoundaryTypes =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "IFeatureReader",
            "ISpatialAnalyticsReader",
            "ProtocolEditGate",
            "OgcFeatureEditGate",
            "PrintingToolsRequestHandlers");

    public static bool TryCallsRefusalBoundary(BlockSyntax tryBlock, SyntaxNodeAnalysisContext context)
    {
        foreach (var invocation in tryBlock.DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody).OfType<InvocationExpressionSyntax>())
        {
            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (IsRefusalBoundaryCall(invocation, method))
            {
                return true;
            }

            if (method is not null && LocalHelperCallsRefusalBoundary(method, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LocalHelperCallsRefusalBoundary(IMethodSymbol method, SyntaxNodeAnalysisContext context)
    {
        var containingType = context.ContainingSymbol?.ContainingType;
        if (containingType is null || !SymbolEqualityComparer.Default.Equals(method.ContainingType, containingType))
        {
            return false;
        }

        foreach (var syntaxRef in method.DeclaringSyntaxReferences)
        {
            var decl = syntaxRef.GetSyntax(context.CancellationToken);
            if (decl is not MethodDeclarationSyntax methodDecl
                || (methodDecl.Body is null && methodDecl.ExpressionBody is null))
            {
                continue;
            }

            var semanticModel = syntaxRef.SyntaxTree == context.Node.SyntaxTree
                ? context.SemanticModel
                : context.Compilation.GetSemanticModel(syntaxRef.SyntaxTree);
            var body = (SyntaxNode?)methodDecl.Body ?? methodDecl.ExpressionBody!.Expression;
            if (BodyDirectlyCallsRefusalBoundary(body, semanticModel, context.CancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool BodyDirectlyCallsRefusalBoundary(
        SyntaxNode body,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            var method = semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol as IMethodSymbol;
            if (IsRefusalBoundaryCall(invocation, method))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRefusalBoundaryCall(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        var methodName = method?.Name ?? RefusedLayerSyntaxHelpers.GetInvokedMethodName(invocation);
        var typeName = method?.ContainingType?.Name ?? RefusedLayerSyntaxHelpers.GetReceiverTypeOrIdentifierName(invocation);
        var receiverType = method?.ReceiverType?.Name;

        if (string.Equals(typeName, "IFieldMaskSource", StringComparison.Ordinal)
            && string.Equals(methodName, "ResolveAsync", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(typeName, "CallerVisibleSchema", StringComparison.Ordinal)
            && (string.Equals(methodName, "HideMaskedFieldsAsync", StringComparison.Ordinal)
                || string.Equals(methodName, "HideMaskedFieldsUnlessRefusedAsync", StringComparison.Ordinal)))
        {
            return true;
        }

        return (typeName is not null && RefusalBoundaryTypes.Contains(typeName))
            || (receiverType is not null && RefusalBoundaryTypes.Contains(receiverType))
            || (method?.ContainingType is { } ct && ImplementsRefusalBoundaryInterface(ct));
    }

    private static bool ImplementsRefusalBoundaryInterface(INamedTypeSymbol type)
        => type.AllInterfaces.Any(iface => RefusalBoundaryTypes.Contains(iface.Name));
}
