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
    public static bool IsDirectStatusCodeAccessInReturnOrThrow(
        InvocationExpressionSyntax invocation,
        SyntaxNodeAnalysisContext context,
        out StatementSyntax consumer)
    {
        consumer = null!;
        var parent = invocation.Parent;
        while (parent is ParenthesizedExpressionSyntax
               || (parent is PostfixUnaryExpressionSyntax postfix
                   && postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression)))
        {
            parent = parent.Parent;
        }

        if (parent is not MemberAccessExpressionSyntax memberAccess
            || !string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal))
        {
            return false;
        }

        var current = memberAccess.Parent;
        while (current is not null and not StatementSyntax)
        {
            if (!RefusedLayerMapperPropagationAnalysis.IsStrictUnconditionalNode(current))
            {
                return false;
            }

            current = current.Parent;
        }

        if (current is ReturnStatementSyntax { Expression: { } returnExpr } returnStmt
            && IsStatusCodePropagatedToResponse(returnExpr, memberAccess, context))
        {
            consumer = returnStmt;
            return true;
        }

        if (current is ThrowStatementSyntax { Expression: { } thrown } throwStmt
            && RefusedLayerBroadCatchAnalysis.IsRpcExceptionExpression(thrown, context)
            && IsStatusCodePropagatedToRpcException(thrown, memberAccess, context))
        {
            consumer = throwStmt;
            return true;
        }

        return false;
    }

    public static bool ExpressionPropagatesStatusCode(
        ExpressionSyntax expression,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        var statement = expression.FirstAncestorOrSelf<StatementSyntax>();
        foreach (var statusAccess in FindUnconditionalStatusCodeAccesses(expression, local, statement, context))
        {
            if (IsStatusCodePropagatedToResponse(expression, statusAccess, context))
            {
                return true;
            }
        }

        return false;
    }

    public static bool ExpressionPropagatesStatusCodeToRpcException(
        ExpressionSyntax thrownExpression,
        ILocalSymbol local,
        StatementSyntax consumerStatement,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var statusAccess in FindUnconditionalStatusCodeAccesses(thrownExpression, local, consumerStatement, context))
        {
            if (IsStatusCodePropagatedToRpcException(thrownExpression, statusAccess, context))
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
        ExpressionSyntax expression,
        ILocalSymbol local,
        StatementSyntax? consumerStatement,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var memberAccess in expression
                     .DescendantNodesAndSelf(RefusedLayerMapperPropagationAnalysis.IsStrictUnconditionalNode)
                     .OfType<MemberAccessExpressionSyntax>())
        {
            if (!string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal)
                || !RefusedLayerMapperPropagationAnalysis.IsIdentifierForSymbol(
                    RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(memberAccess.Expression),
                    local,
                    context))
            {
                continue;
            }

            var current = memberAccess.Parent;
            var unconditional = true;
            while (current is not null && current != consumerStatement)
            {
                if (!RefusedLayerMapperPropagationAnalysis.IsStrictUnconditionalNode(current))
                {
                    unconditional = false;
                    break;
                }

                current = current.Parent;
            }

            if (unconditional)
            {
                yield return memberAccess;
            }
        }
    }

    private static bool IsStatusCodePropagatedToResponse(
        ExpressionSyntax rootExpression,
        MemberAccessExpressionSyntax statusAccess,
        SyntaxNodeAnalysisContext context)
    {
        var invocation = RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(rootExpression) as InvocationExpressionSyntax;
        if (invocation is null)
        {
            return false;
        }

        if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method)
        {
            return false;
        }

        var hasStatusCodeArg = false;
        for (var i = 0; i < invocation.ArgumentList.Arguments.Count; i++)
        {
            var arg = invocation.ArgumentList.Arguments[i];
            IParameterSymbol? param = arg.NameColon is not null
                ? method.Parameters.FirstOrDefault(p => string.Equals(p.Name, arg.NameColon.Name.Identifier.Text, StringComparison.Ordinal))
                : (i < method.Parameters.Length ? method.Parameters[i] : null);
            if (param is null)
            {
                continue;
            }

            var isStatusParam = string.Equals(param.Name, "statusCode", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(method.Name, "StatusCode", StringComparison.Ordinal) && param.Ordinal == 0);
            if (!isStatusParam)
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
}
