// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerMapperPropagationAnalysis
{
    private const string MapsAttributeName = "MapsResourceAccessDenied";

    internal static readonly SymbolDisplayFormat FullTypeNameFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    public static bool DelegatesToCanonicalMapper(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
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

        var scope = new MapperPropagationScope(catchClause, exceptionSymbol, context);
        foreach (var node in catchClause.Block.DescendantNodes(IsStrictUnconditionalNode))
        {
            if (node is InvocationExpressionSyntax invocation
                && InvocationPropagatesCanonicalMapper(in scope, invocation))
            {
                return true;
            }
        }

        return false;
    }

    private static bool InvocationPropagatesCanonicalMapper(
        in MapperPropagationScope scope,
        InvocationExpressionSyntax invocation)
    {
        var method = scope.Context.SemanticModel.GetSymbolInfo(invocation, scope.Context.CancellationToken).Symbol as IMethodSymbol;
        var isExceptionMapperMap = IsExceptionMapperMapMethod(method);
        if (!isExceptionMapperMap && !IsDirectCanonicalMapperMethod(method))
        {
            return false;
        }

        if (!InvocationPassesSymbol(invocation, scope.ExceptionSymbol, scope.Context))
        {
            return false;
        }

        return isExceptionMapperMap
            ? ExceptionMapperStatusCodeIsPropagated(in scope, invocation)
            : DirectMapperResultIsReturned(in scope, invocation);
    }

    public static bool IsIResultExecuteAsync(InvocationExpressionSyntax call, SyntaxNodeAnalysisContext context)
    {
        if (context.SemanticModel.GetSymbolInfo(call, context.CancellationToken).Symbol is not IMethodSymbol method
            || method.MethodKind == MethodKind.ReducedExtension
            || !string.Equals(method.Name, "ExecuteAsync", StringComparison.Ordinal)
            || method.Parameters.Length != 1)
        {
            return false;
        }

        var containing = method.ContainingType;
        if (containing is null)
        {
            return false;
        }

        if (IsIResultType(containing))
        {
            return true;
        }

        foreach (var iface in containing.AllInterfaces)
        {
            if (!IsIResultType(iface))
            {
                continue;
            }

            foreach (var member in iface.GetMembers("ExecuteAsync"))
            {
                if (member is IMethodSymbol ifaceMethod
                    && SymbolEqualityComparer.Default.Equals(containing.FindImplementationForInterfaceMember(ifaceMethod), method))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsStrictUnconditionalNode(SyntaxNode node)
        => RefusedLayerSyntaxHelpers.IsUnconditionalCatchNode(node)
            && node is not ForStatementSyntax
            and not ForEachStatementSyntax
            and not ForEachVariableStatementSyntax
            and not WhileStatementSyntax
            and not DoStatementSyntax
            and not TryStatementSyntax
            and not CatchClauseSyntax
            && !(node is BinaryExpressionSyntax binary
                && (binary.IsKind(SyntaxKind.CoalesceExpression)
                    || binary.IsKind(SyntaxKind.LogicalAndExpression)
                    || binary.IsKind(SyntaxKind.LogicalOrExpression)));

    internal static bool IsDirectCanonicalMapperMethod(IMethodSymbol? method)
    {
        if (method is null)
        {
            return false;
        }

        if (RefusedLayerSyntaxHelpers.HasAttributeNamed(method, MapsAttributeName))
        {
            return true;
        }

        var fullTypeName = method.ContainingType?.ToDisplayString(FullTypeNameFormat);
        return (string.Equals(fullTypeName, "Honua.Infrastructure.Models.StandardErrorHelpers", StringComparison.Ordinal)
                && (string.Equals(method.Name, "CreateFromException", StringComparison.Ordinal)
                    || string.Equals(method.Name, "CreateQueryFailure", StringComparison.Ordinal)))
            || (string.Equals(fullTypeName, "Honua.Protocols.OData.Services.ODataUtilityService", StringComparison.Ordinal)
                && string.Equals(method.Name, "CreateODataFailure", StringComparison.Ordinal));
    }

    internal static ExpressionSyntax UnwrapTransparentWrappers(ExpressionSyntax expression)
    {
        while (true)
        {
            expression = RefusedLayerSyntaxHelpers.UnwrapParentheses(expression);
            switch (expression)
            {
                case AwaitExpressionSyntax awaitExpr:
                    expression = awaitExpr.Expression;
                    break;
                case CastExpressionSyntax castExpr:
                    expression = castExpr.Expression;
                    break;
                case PostfixUnaryExpressionSyntax postfix
                    when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    expression = postfix.Operand;
                    break;
                default:
                    return expression;
            }
        }
    }

    internal static bool IsIdentifierForSymbol(
        ExpressionSyntax expression,
        ISymbol target,
        SyntaxNodeAnalysisContext context)
        => expression is IdentifierNameSyntax
            && SymbolEqualityComparer.Default.Equals(
                context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol,
                target);

    internal static bool InvocationPassesSymbol(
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

    private static bool IsExceptionMapperMapMethod(IMethodSymbol? method)
        => method is not null
            && string.Equals(
                method.ContainingType?.ToDisplayString(FullTypeNameFormat),
                "Honua.Infrastructure.Models.ExceptionMapper",
                StringComparison.Ordinal)
            && string.Equals(method.Name, "Map", StringComparison.Ordinal);

    private static bool DirectMapperResultIsReturned(
        in MapperPropagationScope scope,
        InvocationExpressionSyntax invocation)
    {
        var unwrappedParent = GetParentSkippingTransparentWrappers(invocation);
        if (unwrappedParent is ReturnStatementSyntax returnStmt)
        {
            var target = new BypassTarget(returnStmt, null, MapperReturnKind.Direct);
            var bypass = new BypassCheckScope(in scope, in target);
            return !RefusedLayerMapperBypassAnalysis.HasBypassErrorResponse(in bypass);
        }

        if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
            && scope.Context.SemanticModel.GetDeclaredSymbol(declarator, scope.Context.CancellationToken) is ILocalSymbol local
            && !RefusedLayerMapperBypassAnalysis.IsLocalMutatedOrAliased(scope.CatchClause.Block, local, scope.Context))
        {
            var consumer = FindUnconditionalResultConsumer(scope.CatchClause.Block, local, scope.Context);
            if (consumer is null)
            {
                return false;
            }

            var target = new BypassTarget(consumer, local, MapperReturnKind.Direct);
            var bypass = new BypassCheckScope(in scope, in target);
            return !RefusedLayerMapperBypassAnalysis.HasBypassErrorResponse(in bypass);
        }

        return false;
    }

    private static bool ExceptionMapperStatusCodeIsPropagated(
        in MapperPropagationScope scope,
        InvocationExpressionSyntax invocation)
    {
        var directConsumer = RefusedLayerMapperStatusAnalysis.FindDirectStatusCodeConsumer(invocation, scope.Context);
        if (directConsumer is not null)
        {
            var target = new BypassTarget(directConsumer, null, MapperReturnKind.MappedStatusCode);
            var bypass = new BypassCheckScope(in scope, in target);
            return !RefusedLayerMapperBypassAnalysis.HasBypassErrorResponse(in bypass);
        }

        var unwrappedParent = GetParentSkippingTransparentWrappers(invocation);
        if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax mappedDeclarator }
            && scope.Context.SemanticModel.GetDeclaredSymbol(mappedDeclarator, scope.Context.CancellationToken) is ILocalSymbol mappedLocal
            && !RefusedLayerMapperBypassAnalysis.IsLocalMutatedOrAliased(scope.CatchClause.Block, mappedLocal, scope.Context))
        {
            var consumer = FindUnconditionalStatusCodeConsumer(scope.CatchClause.Block, mappedLocal, scope.Context);
            if (consumer is null)
            {
                return false;
            }

            var target = new BypassTarget(consumer, mappedLocal, MapperReturnKind.MappedStatusCode);
            var bypass = new BypassCheckScope(in scope, in target);
            return !RefusedLayerMapperBypassAnalysis.HasBypassErrorResponse(in bypass);
        }

        return false;
    }

    private static SyntaxNode? GetParentSkippingTransparentWrappers(SyntaxNode node)
    {
        var parent = node.Parent;
        while (parent is ParenthesizedExpressionSyntax
               or AwaitExpressionSyntax
               or CastExpressionSyntax
               || (parent is PostfixUnaryExpressionSyntax postfix
                   && postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression)))
        {
            parent = parent.Parent;
        }

        return parent;
    }

    private static StatementSyntax? FindUnconditionalResultConsumer(
        BlockSyntax block,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in block.DescendantNodes(IsStrictUnconditionalNode))
        {
            if (node is ReturnStatementSyntax { Expression: { } expr } returnStmt
                && IsIdentifierForSymbol(UnwrapTransparentWrappers(expr), local, context))
            {
                return returnStmt;
            }

            if (node is InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax memberAccess
                } call
                && IsIResultExecuteAsync(call, context)
                && IsIdentifierForSymbol(UnwrapTransparentWrappers(memberAccess.Expression), local, context))
            {
                return call.FirstAncestorOrSelf<StatementSyntax>();
            }
        }

        return null;
    }

    private static bool IsIResultType(ITypeSymbol type)
        => string.Equals(type.ToDisplayString(FullTypeNameFormat), "Microsoft.AspNetCore.Http.IResult", StringComparison.Ordinal);

    private static StatementSyntax? FindUnconditionalStatusCodeConsumer(
        BlockSyntax block,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in block.DescendantNodes(IsStrictUnconditionalNode))
        {
            if (node is ReturnStatementSyntax { Expression: { } returnExpr } returnStmt
                && RefusedLayerMapperStatusAnalysis.ExpressionPropagatesStatusCode(returnExpr, local, context))
            {
                return returnStmt;
            }

            if (node is ThrowStatementSyntax { Expression: { } thrownExpr } throwStmt
                && RefusedLayerBroadCatchAnalysis.IsRpcExceptionExpression(thrownExpr, context))
            {
                var check = new RefusedLayerMapperStatusAnalysis.RpcStatusCodeCheck(thrownExpr, local, throwStmt);
                if (RefusedLayerMapperStatusAnalysis.ExpressionPropagatesStatusCodeToRpcException(in check, context))
                {
                    return throwStmt;
                }
            }
        }

        return null;
    }

    internal enum MapperReturnKind
    {
        Direct,
        MappedStatusCode,
    }

    internal readonly struct MapperPropagationScope
    {
        public MapperPropagationScope(
            CatchClauseSyntax catchClause,
            ISymbol exceptionSymbol,
            SyntaxNodeAnalysisContext context)
        {
            CatchClause = catchClause;
            ExceptionSymbol = exceptionSymbol;
            Context = context;
        }

        public CatchClauseSyntax CatchClause { get; }
        public ISymbol ExceptionSymbol { get; }
        public SyntaxNodeAnalysisContext Context { get; }
    }

    internal readonly struct BypassTarget
    {
        public BypassTarget(
            StatementSyntax allowedConsumer,
            ILocalSymbol? local,
            MapperReturnKind returnKind)
        {
            AllowedConsumer = allowedConsumer;
            Local = local;
            ReturnKind = returnKind;
        }

        public StatementSyntax AllowedConsumer { get; }
        public ILocalSymbol? Local { get; }
        public MapperReturnKind ReturnKind { get; }
    }

    internal readonly struct BypassCheckScope
    {
        public BypassCheckScope(in MapperPropagationScope propagation, in BypassTarget target)
        {
            CatchClause = propagation.CatchClause;
            AllowedConsumer = target.AllowedConsumer;
            Local = target.Local;
            ExceptionSymbol = propagation.ExceptionSymbol;
            Context = propagation.Context;
            ReturnKind = target.ReturnKind;
        }

        public CatchClauseSyntax CatchClause { get; }
        public StatementSyntax AllowedConsumer { get; }
        public ILocalSymbol? Local { get; }
        public ISymbol ExceptionSymbol { get; }
        public SyntaxNodeAnalysisContext Context { get; }
        public MapperReturnKind ReturnKind { get; }
    }
}
