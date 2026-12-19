// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerBroadCatchAnalysis
{
    private const string MapsAttributeName = "MapsResourceAccessDenied";

    public static void AnalyzeCatchClause(SyntaxNodeAnalysisContext context)
    {
        if (ReflectionJsonSerializerAnalyzer.IsExcludedFilePath(context.Node.SyntaxTree.FilePath))
        {
            return;
        }

        var catchClause = (CatchClauseSyntax)context.Node;
        if (catchClause.Parent is not TryStatementSyntax tryStatement)
        {
            return;
        }

        var scope = new CatchAnalysisScope(catchClause, tryStatement, context);
        if (!ShouldReportBroadCatch(in scope))
        {
            return;
        }

        var memberName = context.ContainingSymbol?.Name ?? "(unknown)";
        context.ReportDiagnostic(
            Diagnostic.Create(
                RefusedLayerInvariantAnalyzer.BroadCatchRule,
                catchClause.CatchKeyword.GetLocation(),
                memberName));
    }

    private static bool ShouldReportBroadCatch(in CatchAnalysisScope scope)
    {
        if (!IsBroadExceptionCatch(scope.CatchClause, scope.Context))
        {
            return false;
        }

        if (RefusedLayerSyntaxHelpers.HasAllowComment(scope.CatchClause, RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId)
            || RefusedLayerSyntaxHelpers.HasAllowComment(scope.TryStatement, RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId))
        {
            return false;
        }

        if (HasPrecedingRefusalCatch(scope.TryStatement, scope.CatchClause, scope.Context)
            || RefusedLayerCatchFilterAnalysis.FilterExcludesRefusal(scope.CatchClause.Filter, scope.Context))
        {
            return false;
        }

        if (!ReturnsErrorResponse(scope.CatchClause, scope.Context)
            || DelegatesToCanonicalMapper(scope.CatchClause, scope.Context))
        {
            return false;
        }

        return RefusedLayerBoundaryAnalysis.TryCallsRefusalBoundary(scope.TryStatement.Block, scope.Context);
    }

    private static bool IsBroadExceptionCatch(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
    {
        if (catchClause.Declaration is null)
        {
            return true;
        }

        var caughtType = RefusedLayerCatchFilterAnalysis.ResolveTypeSyntax(catchClause.Declaration.Type, context);
        return string.Equals(caughtType?.ToDisplayString(), "System.Exception", StringComparison.Ordinal);
    }

    private static bool HasPrecedingRefusalCatch(
        TryStatementSyntax tryStatement,
        CatchClauseSyntax currentCatch,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var sibling in tryStatement.Catches)
        {
            if (sibling == currentCatch)
            {
                return false;
            }

            if (sibling.Filter is not null || sibling.Declaration is null)
            {
                continue;
            }

            var caughtType = RefusedLayerCatchFilterAnalysis.ResolveTypeSyntax(sibling.Declaration.Type, context);
            if (RefusedLayerCatchFilterAnalysis.IsExactResourceAccessDeniedType(caughtType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ReturnsErrorResponse(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
    {
        foreach (var node in catchClause.Block.DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody))
        {
            if (node is ReturnStatementSyntax { Expression: { } expr } && IsErrorReturnExpression(expr, context))
            {
                return true;
            }

            if (node is ThrowStatementSyntax { Expression: { } thrown } && IsRpcExceptionExpression(thrown, context))
            {
                return true;
            }

            if (node is AssignmentExpressionSyntax assignment && IsStatusCodeWrite(assignment, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsErrorReturnExpression(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        var type = context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type;
        if (IsErrorResponseType(type))
        {
            return true;
        }

        if (expression is not InvocationExpressionSyntax invocation)
        {
            return false;
        }

        var receiverName = RefusedLayerSyntaxHelpers.GetReceiverTypeOrIdentifierName(invocation);
        var methodName = RefusedLayerSyntaxHelpers.GetInvokedMethodName(invocation);
        return string.Equals(receiverName, "Results", StringComparison.Ordinal)
            || string.Equals(receiverName, "TypedResults", StringComparison.Ordinal)
            || string.Equals(methodName, "CreateErrorResponse", StringComparison.Ordinal)
            || string.Equals(methodName, "CreateInternalServerError", StringComparison.Ordinal);
    }

    private static bool IsErrorResponseType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        return IsNamedErrorResponseType(type)
            || type.AllInterfaces.Any(IsNamedErrorResponseType)
            || (type.BaseType is not null && IsErrorResponseType(type.BaseType));
    }

    private static bool IsNamedErrorResponseType(ITypeSymbol type)
        => string.Equals(type.ToDisplayString(), "Microsoft.AspNetCore.Http.IResult", StringComparison.Ordinal)
            || string.Equals(type.Name, "IResult", StringComparison.Ordinal)
            || string.Equals(type.Name, "ODataBatchResponseItem", StringComparison.Ordinal);

    private static bool IsRpcExceptionExpression(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        var type = context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type;
        while (type is not null)
        {
            if (string.Equals(type.Name, "RpcException", StringComparison.Ordinal))
            {
                return true;
            }

            type = type.BaseType;
        }

        return false;
    }

    private static bool IsStatusCodeWrite(AssignmentExpressionSyntax assignment, SyntaxNodeAnalysisContext context)
    {
        if (assignment.Left is not MemberAccessExpressionSyntax memberAccess
            || !string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal))
        {
            return false;
        }

        var receiverType = context.SemanticModel.GetTypeInfo(memberAccess.Expression, context.CancellationToken).Type;
        if (string.Equals(receiverType?.ToDisplayString(), "Microsoft.AspNetCore.Http.HttpResponse", StringComparison.Ordinal)
            || string.Equals(receiverType?.Name, "HttpResponse", StringComparison.Ordinal))
        {
            return true;
        }

        return memberAccess.Expression is MemberAccessExpressionSyntax inner
            && string.Equals(inner.Name.Identifier.Text, "Response", StringComparison.Ordinal);
    }

    private static bool DelegatesToCanonicalMapper(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
    {
        var exceptionSymbol = catchClause.Declaration is null
            ? null
            : context.SemanticModel.GetDeclaredSymbol(catchClause.Declaration, context.CancellationToken);

        foreach (var node in catchClause.Block.DescendantNodes(RefusedLayerSyntaxHelpers.IsUnconditionalCatchNode))
        {
            if (node is not InvocationExpressionSyntax invocation)
            {
                continue;
            }

            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (!IsCanonicalMapperCall(invocation, method))
            {
                continue;
            }

            if (exceptionSymbol is null || InvocationPassesSymbol(invocation, exceptionSymbol, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCanonicalMapperCall(InvocationExpressionSyntax invocation, IMethodSymbol? method)
    {
        if (method is not null && RefusedLayerSyntaxHelpers.HasAttributeNamed(method, MapsAttributeName))
        {
            return true;
        }

        var methodName = method?.Name ?? RefusedLayerSyntaxHelpers.GetInvokedMethodName(invocation);
        var typeName = method?.ContainingType?.Name ?? RefusedLayerSyntaxHelpers.GetReceiverTypeOrIdentifierName(invocation);
        return methodName is not null && IsCanonicalTypeAndMethod(typeName, methodName);
    }

    private static bool IsCanonicalTypeAndMethod(string? typeName, string methodName)
        => (string.Equals(typeName, "StandardErrorHelpers", StringComparison.Ordinal)
                && (string.Equals(methodName, "CreateFromException", StringComparison.Ordinal)
                    || string.Equals(methodName, "CreateQueryFailure", StringComparison.Ordinal)))
            || (string.Equals(typeName, "ODataUtilityService", StringComparison.Ordinal)
                && string.Equals(methodName, "CreateODataFailure", StringComparison.Ordinal))
            || (string.Equals(typeName, "ExceptionMapper", StringComparison.Ordinal)
                && string.Equals(methodName, "Map", StringComparison.Ordinal));

    private static bool InvocationPassesSymbol(
        InvocationExpressionSyntax invocation,
        ISymbol targetSymbol,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var argSymbol = context.SemanticModel.GetSymbolInfo(argument.Expression, context.CancellationToken).Symbol;
            if (SymbolEqualityComparer.Default.Equals(argSymbol, targetSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private readonly struct CatchAnalysisScope
    {
        public CatchAnalysisScope(
            CatchClauseSyntax catchClause,
            TryStatementSyntax tryStatement,
            SyntaxNodeAnalysisContext context)
        {
            CatchClause = catchClause;
            TryStatement = tryStatement;
            Context = context;
        }

        public CatchClauseSyntax CatchClause { get; }
        public TryStatementSyntax TryStatement { get; }
        public SyntaxNodeAnalysisContext Context { get; }
    }
}
