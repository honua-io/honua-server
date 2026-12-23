// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerMapperStatusAnalysis
{
    public static StatementSyntax? FindDirectStatusCodeConsumer(
        InvocationExpressionSyntax invocation,
        SyntaxNodeAnalysisContext context)
    {
        var memberAccess = GetDirectStatusCodeMemberAccess(invocation);
        if (memberAccess is null)
        {
            return null;
        }

        var statement = FindEnclosingStatementIfUnconditional(memberAccess.Parent);
        if (statement is ReturnStatementSyntax { Expression: { } returnExpr } returnStmt
            && IsStatusCodePropagatedToResponse(returnExpr, memberAccess, context))
        {
            return returnStmt;
        }

        if (statement is ThrowStatementSyntax { Expression: { } thrown } throwStmt
            && RefusedLayerBroadCatchAnalysis.IsRpcExceptionExpression(thrown, context)
            && IsStatusCodePropagatedToRpcException(thrown, memberAccess, context))
        {
            return throwStmt;
        }

        return null;
    }

    private static MemberAccessExpressionSyntax? GetDirectStatusCodeMemberAccess(InvocationExpressionSyntax invocation)
    {
        var parent = invocation.Parent;
        while (parent is ParenthesizedExpressionSyntax
               || (parent is PostfixUnaryExpressionSyntax postfix
                   && postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression)))
        {
            parent = parent.Parent;
        }

        return parent is MemberAccessExpressionSyntax memberAccess
               && string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal)
            ? memberAccess
            : null;
    }

    private static StatementSyntax? FindEnclosingStatementIfUnconditional(SyntaxNode? node)
    {
        var current = node;
        while (current is not null and not StatementSyntax)
        {
            if (!RefusedLayerMapperPropagationAnalysis.IsStrictUnconditionalNode(current))
            {
                return null;
            }

            current = current.Parent;
        }

        return current as StatementSyntax;
    }

    public static bool ExpressionPropagatesStatusCode(
        ExpressionSyntax expression,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        var statement = expression.FirstAncestorOrSelf<StatementSyntax>();
        var query = new StatusCodeQuery(expression, local, statement);
        foreach (var statusAccess in FindUnconditionalStatusCodeAccesses(in query, context))
        {
            if (IsStatusCodePropagatedToResponse(expression, statusAccess, context))
            {
                return true;
            }
        }

        return false;
    }

    public static bool ExpressionPropagatesStatusCodeToRpcException(
        in RpcStatusCodeCheck check,
        SyntaxNodeAnalysisContext context)
    {
        var query = new StatusCodeQuery(check.ThrownExpression, check.Local, check.ConsumerStatement);
        foreach (var statusAccess in FindUnconditionalStatusCodeAccesses(in query, context))
        {
            if (IsStatusCodePropagatedToRpcException(check.ThrownExpression, statusAccess, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsStatusCodePropagatedToRpcException(
        ExpressionSyntax thrownExpression,
        MemberAccessExpressionSyntax statusAccess,
        SyntaxNodeAnalysisContext context)
    {
        if (RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(thrownExpression) is not BaseObjectCreationExpressionSyntax
            {
                ArgumentList: { Arguments.Count: > 0 } rpcArgs
            })
        {
            return false;
        }

        var statusArgExpr = FindArgumentByOrdinalOrName(rpcArgs, ordinal: 0, name: "status");
        if (statusArgExpr is null
            || RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(statusArgExpr) is not BaseObjectCreationExpressionSyntax
            {
                ArgumentList: { Arguments.Count: > 0 } statusArgs
            } statusCreation)
        {
            return false;
        }

        var statusType = context.SemanticModel.GetTypeInfo(statusCreation, context.CancellationToken).Type;
        if (!string.Equals(
                statusType?.ToDisplayString(RefusedLayerMapperPropagationAnalysis.FullTypeNameFormat),
                "Grpc.Core.Status",
                StringComparison.Ordinal))
        {
            return false;
        }

        var statusCodeArgExpr = FindArgumentByOrdinalOrName(statusArgs, ordinal: 0, name: "statusCode");
        return statusCodeArgExpr is not null
            && RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(statusCodeArgExpr) == statusAccess;
    }

    private static ExpressionSyntax? FindArgumentByOrdinalOrName(
        ArgumentListSyntax arguments,
        int ordinal,
        string name)
    {
        for (var i = 0; i < arguments.Arguments.Count; i++)
        {
            var arg = arguments.Arguments[i];
            if (arg.NameColon is not null)
            {
                if (string.Equals(arg.NameColon.Name.Identifier.Text, name, StringComparison.OrdinalIgnoreCase))
                {
                    return arg.Expression;
                }
            }
            else if (i == ordinal)
            {
                return arg.Expression;
            }
        }

        return null;
    }

    private static IEnumerable<MemberAccessExpressionSyntax> FindUnconditionalStatusCodeAccesses(
        in StatusCodeQuery query,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var memberAccess in query.Expression
                     .DescendantNodesAndSelf(RefusedLayerMapperPropagationAnalysis.IsStrictUnconditionalNode)
                     .OfType<MemberAccessExpressionSyntax>())
        {
            if (!string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal)
                || !RefusedLayerMapperPropagationAnalysis.IsIdentifierForSymbol(
                    RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(memberAccess.Expression),
                    query.Local,
                    context))
            {
                continue;
            }

            if (IsUnconditionalWithinStatement(memberAccess.Parent, query.ConsumerStatement))
            {
                yield return memberAccess;
            }
        }
    }

    private static bool IsUnconditionalWithinStatement(SyntaxNode? start, StatementSyntax? consumerStatement)
    {
        var current = start;
        while (current is not null && current != consumerStatement)
        {
            if (!RefusedLayerMapperPropagationAnalysis.IsStrictUnconditionalNode(current))
            {
                return false;
            }

            current = current.Parent;
        }

        return true;
    }

    private static bool IsStatusCodePropagatedToResponse(
        ExpressionSyntax rootExpression,
        MemberAccessExpressionSyntax statusAccess,
        SyntaxNodeAnalysisContext context)
    {
        if (RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(rootExpression) is not InvocationExpressionSyntax invocation
            || context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method)
        {
            return false;
        }

        var hasStatusCodeArg = false;
        for (var i = 0; i < invocation.ArgumentList.Arguments.Count; i++)
        {
            var arg = invocation.ArgumentList.Arguments[i];
            if (!IsStatusCodeParameter(method, arg, i))
            {
                continue;
            }

            hasStatusCodeArg = true;
            if (!arg.Expression
                    .DescendantNodesAndSelf(RefusedLayerMapperPropagationAnalysis.IsStrictUnconditionalNode)
                    .Contains(statusAccess))
            {
                return false;
            }
        }

        return hasStatusCodeArg;
    }

    private static bool IsStatusCodeParameter(IMethodSymbol method, ArgumentSyntax arg, int index)
    {
        var param = arg.NameColon is not null
            ? method.Parameters.FirstOrDefault(p => string.Equals(p.Name, arg.NameColon.Name.Identifier.Text, StringComparison.Ordinal))
            : (index < method.Parameters.Length ? method.Parameters[index] : null);
        return param is not null
            && (string.Equals(param.Name, "statusCode", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(method.Name, "StatusCode", StringComparison.Ordinal) && param.Ordinal == 0));
    }

    internal readonly struct RpcStatusCodeCheck
    {
        public RpcStatusCodeCheck(
            ExpressionSyntax thrownExpression,
            ILocalSymbol local,
            StatementSyntax consumerStatement)
        {
            ThrownExpression = thrownExpression;
            Local = local;
            ConsumerStatement = consumerStatement;
        }

        public ExpressionSyntax ThrownExpression { get; }
        public ILocalSymbol Local { get; }
        public StatementSyntax ConsumerStatement { get; }
    }

    private readonly struct StatusCodeQuery
    {
        public StatusCodeQuery(
            ExpressionSyntax expression,
            ILocalSymbol local,
            StatementSyntax? consumerStatement)
        {
            Expression = expression;
            Local = local;
            ConsumerStatement = consumerStatement;
        }

        public ExpressionSyntax Expression { get; }
        public ILocalSymbol Local { get; }
        public StatementSyntax? ConsumerStatement { get; }
    }
}
