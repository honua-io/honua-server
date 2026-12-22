// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerBroadCatchAnalysis
{
    private const string MapsAttributeName = "MapsResourceAccessDenied";

    private static readonly SymbolDisplayFormat FullTypeNameFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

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
            || RefusedLayerCatchFilterAnalysis.FilterExcludesRefusal(scope.CatchClause, scope.Context))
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
        if (catchClause.Declaration is null)
        {
            return false;
        }

        var exceptionSymbol = context.SemanticModel.GetDeclaredSymbol(catchClause.Declaration, context.CancellationToken);
        if (exceptionSymbol is null)
        {
            return false;
        }

        foreach (var node in catchClause.Block.DescendantNodes(RefusedLayerSyntaxHelpers.IsUnconditionalCatchNode))
        {
            if (node is not InvocationExpressionSyntax invocation)
            {
                continue;
            }

            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            if (!IsCanonicalMapperCall(method, out var isExceptionMapperMap)
                || !InvocationPassesSymbol(invocation, exceptionSymbol, context))
            {
                continue;
            }

            if (MapperResultIsReturned(invocation, catchClause, isExceptionMapperMap, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCanonicalMapperCall(IMethodSymbol? method, out bool isExceptionMapperMap)
    {
        isExceptionMapperMap = false;
        if (method is null)
        {
            return false;
        }

        if (RefusedLayerSyntaxHelpers.HasAttributeNamed(method, MapsAttributeName))
        {
            return true;
        }

        var fullTypeName = method.ContainingType?.ToDisplayString(FullTypeNameFormat);
        if (string.Equals(fullTypeName, "Honua.Infrastructure.Models.ExceptionMapper", StringComparison.Ordinal)
            && string.Equals(method.Name, "Map", StringComparison.Ordinal))
        {
            isExceptionMapperMap = true;
            return true;
        }

        return (string.Equals(fullTypeName, "Honua.Infrastructure.Models.StandardErrorHelpers", StringComparison.Ordinal)
                && (string.Equals(method.Name, "CreateFromException", StringComparison.Ordinal)
                    || string.Equals(method.Name, "CreateQueryFailure", StringComparison.Ordinal)))
            || (string.Equals(fullTypeName, "Honua.Protocols.OData.Services.ODataUtilityService", StringComparison.Ordinal)
                && string.Equals(method.Name, "CreateODataFailure", StringComparison.Ordinal));
    }

    private static bool MapperResultIsReturned(
        InvocationExpressionSyntax invocation,
        CatchClauseSyntax catchClause,
        bool isExceptionMapperMap,
        SyntaxNodeAnalysisContext context)
    {
        var unwrappedParent = GetParentSkippingParensAndAwait(invocation);
        if (!isExceptionMapperMap)
        {
            if (unwrappedParent is ReturnStatementSyntax returnStmt)
            {
                return !HasBypassErrorReturn(catchClause, returnStmt, null, false, context);
            }

            if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
                && context.SemanticModel.GetDeclaredSymbol(declarator, context.CancellationToken) is ILocalSymbol local
                && !IsLocalReassignedOrPassedByRef(catchClause.Block, local, context))
            {
                var consumer = FindUnconditionalResultConsumer(catchClause.Block, local, context);
                return consumer is not null && !HasBypassErrorReturn(catchClause, consumer, local, false, context);
            }

            return false;
        }

        if (IsDirectStatusCodeAccessInReturnOrThrow(invocation, out var directConsumer))
        {
            return !HasBypassErrorReturn(catchClause, directConsumer, null, true, context);
        }

        if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax mappedDeclarator }
            && context.SemanticModel.GetDeclaredSymbol(mappedDeclarator, context.CancellationToken) is ILocalSymbol mappedLocal
            && !IsLocalReassignedOrPassedByRef(catchClause.Block, mappedLocal, context))
        {
            var consumer = FindUnconditionalStatusCodeConsumer(catchClause.Block, mappedLocal, context);
            return consumer is not null && !HasBypassErrorReturn(catchClause, consumer, mappedLocal, true, context);
        }

        return false;
    }

    private static SyntaxNode? GetParentSkippingParensAndAwait(SyntaxNode node)
    {
        var parent = node.Parent;
        while (parent is ParenthesizedExpressionSyntax or AwaitExpressionSyntax)
        {
            parent = parent.Parent;
        }

        return parent;
    }

    private static bool IsDirectStatusCodeAccessInReturnOrThrow(
        InvocationExpressionSyntax invocation,
        out StatementSyntax consumer)
    {
        consumer = null!;
        var parent = invocation.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            parent = parent.Parent;
        }

        if (parent is not MemberAccessExpressionSyntax memberAccess
            || !string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal))
        {
            return false;
        }

        var statement = memberAccess.FirstAncestorOrSelf<StatementSyntax>();
        if (statement is ReturnStatementSyntax or ThrowStatementSyntax)
        {
            consumer = statement;
            return true;
        }

        return false;
    }

    private static StatementSyntax? FindUnconditionalResultConsumer(
        BlockSyntax block,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in block.DescendantNodes(RefusedLayerSyntaxHelpers.IsUnconditionalCatchNode))
        {
            if (node is ReturnStatementSyntax { Expression: { } expr } returnStmt
                && IsIdentifierForSymbol(UnwrapParensAndAwait(expr), local, context))
            {
                return returnStmt;
            }

            if (node is InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax memberAccess
                } call
                && string.Equals(memberAccess.Name.Identifier.Text, "ExecuteAsync", StringComparison.Ordinal)
                && IsIdentifierForSymbol(RefusedLayerSyntaxHelpers.UnwrapParentheses(memberAccess.Expression), local, context))
            {
                return call.FirstAncestorOrSelf<StatementSyntax>();
            }
        }

        return null;
    }

    private static StatementSyntax? FindUnconditionalStatusCodeConsumer(
        BlockSyntax block,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in block.DescendantNodes(RefusedLayerSyntaxHelpers.IsUnconditionalCatchNode))
        {
            if (node is ReturnStatementSyntax { Expression: { } returnExpr } returnStmt
                && ExpressionReadsStatusCode(returnExpr, local, context))
            {
                return returnStmt;
            }

            if (node is ThrowStatementSyntax { Expression: { } thrownExpr } throwStmt
                && IsRpcExceptionExpression(thrownExpr, context)
                && ExpressionReadsStatusCode(thrownExpr, local, context))
            {
                return throwStmt;
            }
        }

        return null;
    }

    private static bool ExpressionReadsStatusCode(
        ExpressionSyntax expression,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var memberAccess in expression.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>())
        {
            if (string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal)
                && IsIdentifierForSymbol(RefusedLayerSyntaxHelpers.UnwrapParentheses(memberAccess.Expression), local, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLocalReassignedOrPassedByRef(
        BlockSyntax block,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in block.DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody))
        {
            if (node is AssignmentExpressionSyntax assignment
                && SymbolEqualityComparer.Default.Equals(
                    context.SemanticModel.GetSymbolInfo(assignment.Left, context.CancellationToken).Symbol,
                    local))
            {
                return true;
            }

            if (node is ArgumentSyntax argument
                && !argument.RefKindKeyword.IsKind(SyntaxKind.None)
                && !argument.RefKindKeyword.IsKind(SyntaxKind.InKeyword)
                && SymbolEqualityComparer.Default.Equals(
                    context.SemanticModel.GetSymbolInfo(argument.Expression, context.CancellationToken).Symbol,
                    local))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasBypassErrorReturn(
        CatchClauseSyntax catchClause,
        StatementSyntax allowedConsumer,
        ILocalSymbol? local,
        bool isExceptionMapperMap,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in catchClause.Block.DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody))
        {
            if (node is not ReturnStatementSyntax { Expression: { } expr } ret
                || ret == allowedConsumer
                || !IsErrorReturnExpression(expr, context))
            {
                continue;
            }

            if (local is null)
            {
                return true;
            }

            var usesMapper = isExceptionMapperMap
                ? ExpressionReadsStatusCode(expr, local, context)
                : IsIdentifierForSymbol(UnwrapParensAndAwait(expr), local, context);
            if (!usesMapper)
            {
                return true;
            }
        }

        return false;
    }

    private static ExpressionSyntax UnwrapParensAndAwait(ExpressionSyntax expression)
    {
        expression = RefusedLayerSyntaxHelpers.UnwrapParentheses(expression);
        while (expression is AwaitExpressionSyntax awaitExpr)
        {
            expression = RefusedLayerSyntaxHelpers.UnwrapParentheses(awaitExpr.Expression);
        }

        return expression;
    }

    private static bool IsIdentifierForSymbol(
        ExpressionSyntax expression,
        ISymbol target,
        SyntaxNodeAnalysisContext context)
        => expression is IdentifierNameSyntax
            && SymbolEqualityComparer.Default.Equals(
                context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol,
                target);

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
