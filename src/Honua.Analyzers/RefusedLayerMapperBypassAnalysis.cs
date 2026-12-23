// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerMapperBypassAnalysis
{
    public static bool IsLocalMutatedOrAliased(
        BlockSyntax block,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in block.DescendantNodes())
        {
            if (node is AssignmentExpressionSyntax assignment
                && TargetReferencesSymbol(assignment.Left, local, context))
            {
                return true;
            }

            if (node is PrefixUnaryExpressionSyntax prefix
                && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                && TargetReferencesSymbol(prefix.Operand, local, context))
            {
                return true;
            }

            if (node is PostfixUnaryExpressionSyntax postfix
                && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                && TargetReferencesSymbol(postfix.Operand, local, context))
            {
                return true;
            }

            if (node is ArgumentSyntax argument
                && !argument.RefKindKeyword.IsKind(SyntaxKind.None)
                && !argument.RefKindKeyword.IsKind(SyntaxKind.InKeyword)
                && TargetReferencesSymbol(argument.Expression, local, context))
            {
                return true;
            }

            if (node is RefExpressionSyntax refExpr
                && TargetReferencesSymbol(refExpr.Expression, local, context))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasBypassErrorResponse(in RefusedLayerMapperPropagationAnalysis.BypassCheckScope scope)
    {
        foreach (var node in scope.CatchClause.Block.DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody))
        {
            if (node == scope.AllowedConsumer)
            {
                continue;
            }

            if (node is ReturnStatementSyntax returnStmt)
            {
                if (IsBypassReturnStatement(in scope, returnStmt))
                {
                    return true;
                }

                continue;
            }

            if (node is ThrowStatementSyntax throwStmt)
            {
                if (IsBypassThrowStatement(in scope, throwStmt))
                {
                    return true;
                }

                continue;
            }

            if (node is InvocationExpressionSyntax call
                && IsBypassExecuteAsyncInvocation(in scope, call))
            {
                return true;
            }

            if (IsBypassJumpOrStatusWrite(node, scope.CatchClause.Block, scope.Context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBypassExecuteAsyncInvocation(
        in RefusedLayerMapperPropagationAnalysis.BypassCheckScope scope,
        InvocationExpressionSyntax call)
    {
        if (!RefusedLayerMapperPropagationAnalysis.IsIResultExecuteAsync(call, scope.Context))
        {
            return false;
        }

        if (scope.ReturnKind == RefusedLayerMapperPropagationAnalysis.MapperReturnKind.Direct
            && call.Expression is MemberAccessExpressionSyntax memberAccess
            && IsAllowedMapperReturnExpression(in scope, memberAccess.Expression))
        {
            return false;
        }

        return true;
    }

    private static bool TargetReferencesSymbol(
        ExpressionSyntax target,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        target = RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(target);
        if (RefusedLayerMapperPropagationAnalysis.IsIdentifierForSymbol(target, local, context))
        {
            return true;
        }

        return target switch
        {
            MemberAccessExpressionSyntax memberAccess => TargetReferencesSymbol(memberAccess.Expression, local, context),
            TupleExpressionSyntax tuple => tuple.Arguments.Any(arg => TargetReferencesSymbol(arg.Expression, local, context)),
            _ => false,
        };
    }

    private static bool IsBypassReturnStatement(
        in RefusedLayerMapperPropagationAnalysis.BypassCheckScope scope,
        ReturnStatementSyntax returnStmt)
    {
        if (returnStmt.Expression is null)
        {
            return !IsPrecededByAllowedConsumer(returnStmt, scope.AllowedConsumer);
        }

        return RefusedLayerBroadCatchAnalysis.IsErrorReturnExpression(returnStmt.Expression, scope.Context)
            && !IsAllowedMapperReturnExpression(in scope, returnStmt.Expression);
    }

    private static bool IsBypassThrowStatement(
        in RefusedLayerMapperPropagationAnalysis.BypassCheckScope scope,
        ThrowStatementSyntax throwStmt)
    {
        if (throwStmt.Expression is null
            || !RefusedLayerBroadCatchAnalysis.IsRpcExceptionExpression(throwStmt.Expression, scope.Context))
        {
            return false;
        }

        return !(scope.ReturnKind == RefusedLayerMapperPropagationAnalysis.MapperReturnKind.MappedStatusCode
            && scope.Local is not null
            && RefusedLayerMapperStatusAnalysis.ExpressionPropagatesStatusCodeToRpcException(
                throwStmt.Expression,
                scope.Local,
                throwStmt,
                scope.Context));
    }

    private static bool IsBypassJumpOrStatusWrite(
        SyntaxNode node,
        BlockSyntax catchBlock,
        SyntaxNodeAnalysisContext context)
        => node switch
        {
            GotoStatementSyntax => true,
            YieldStatementSyntax { ReturnOrBreakKeyword.RawKind: (int)SyntaxKind.BreakKeyword } => true,
            ContinueStatementSyntax continueStmt => !HasEnclosingLoopInsideCatch(continueStmt, catchBlock),
            BreakStatementSyntax breakStmt => !HasEnclosingLoopOrSwitchInsideCatch(breakStmt, catchBlock),
            AssignmentExpressionSyntax assignment => RefusedLayerBroadCatchAnalysis.IsStatusCodeWrite(assignment, context),
            _ => false,
        };

    private static bool IsPrecededByAllowedConsumer(ReturnStatementSyntax bareReturn, StatementSyntax allowedConsumer)
    {
        if (allowedConsumer.Parent is not BlockSyntax block)
        {
            return false;
        }

        SyntaxNode? current = bareReturn;
        while (current is not null && current.Parent != block)
        {
            current = current.Parent;
        }

        if (current is not StatementSyntax ancestorStatement)
        {
            return false;
        }

        var consumerIndex = block.Statements.IndexOf(allowedConsumer);
        var returnIndex = block.Statements.IndexOf(ancestorStatement);
        return consumerIndex >= 0 && returnIndex > consumerIndex;
    }

    private static bool HasEnclosingLoopInsideCatch(SyntaxNode node, BlockSyntax catchBlock)
    {
        var current = node.Parent;
        while (current is not null && current != catchBlock)
        {
            if (current is ForStatementSyntax
                or ForEachStatementSyntax
                or ForEachVariableStatementSyntax
                or WhileStatementSyntax
                or DoStatementSyntax)
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static bool HasEnclosingLoopOrSwitchInsideCatch(SyntaxNode node, BlockSyntax catchBlock)
    {
        var current = node.Parent;
        while (current is not null && current != catchBlock)
        {
            if (current is ForStatementSyntax
                or ForEachStatementSyntax
                or ForEachVariableStatementSyntax
                or WhileStatementSyntax
                or DoStatementSyntax
                or SwitchStatementSyntax)
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static bool IsAllowedMapperReturnExpression(
        in RefusedLayerMapperPropagationAnalysis.BypassCheckScope scope,
        ExpressionSyntax expr)
    {
        if (scope.Local is not null)
        {
            var usesLocal = scope.ReturnKind == RefusedLayerMapperPropagationAnalysis.MapperReturnKind.MappedStatusCode
                ? RefusedLayerMapperStatusAnalysis.ExpressionPropagatesStatusCode(expr, scope.Local, scope.Context)
                : RefusedLayerMapperPropagationAnalysis.IsIdentifierForSymbol(
                    RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(expr),
                    scope.Local,
                    scope.Context);
            if (usesLocal)
            {
                return true;
            }
        }

        var unwrapped = RefusedLayerMapperPropagationAnalysis.UnwrapTransparentWrappers(expr);
        if (unwrapped is InvocationExpressionSyntax invocation)
        {
            var method = scope.Context.SemanticModel.GetSymbolInfo(invocation, scope.Context.CancellationToken).Symbol as IMethodSymbol;
            return RefusedLayerMapperPropagationAnalysis.IsDirectCanonicalMapperMethod(method)
                && RefusedLayerMapperPropagationAnalysis.InvocationPassesSymbol(invocation, scope.ExceptionSymbol, scope.Context);
        }

        return false;
    }
}
