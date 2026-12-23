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

internal static class RefusedLayerMapperPropagationAnalysis
{
    private const string MapsAttributeName = "MapsResourceAccessDenied";

    private static readonly SymbolDisplayFormat FullTypeNameFormat = new(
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
            if (node is not InvocationExpressionSyntax invocation)
            {
                continue;
            }

            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            var isExceptionMapperMap = IsExceptionMapperMapMethod(method);
            if (!isExceptionMapperMap && !IsDirectCanonicalMapperMethod(method))
            {
                continue;
            }

            if (!InvocationPassesSymbol(invocation, exceptionSymbol, context))
            {
                continue;
            }

            var propagated = isExceptionMapperMap
                ? ExceptionMapperStatusCodeIsPropagated(in scope, invocation)
                : DirectMapperResultIsReturned(in scope, invocation);
            if (propagated)
            {
                return true;
            }
        }

        return false;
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

    private static bool IsStrictUnconditionalNode(SyntaxNode node)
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

    private static bool IsExceptionMapperMapMethod(IMethodSymbol? method)
        => method is not null
            && string.Equals(
                method.ContainingType?.ToDisplayString(FullTypeNameFormat),
                "Honua.Infrastructure.Models.ExceptionMapper",
                StringComparison.Ordinal)
            && string.Equals(method.Name, "Map", StringComparison.Ordinal);

    private static bool IsDirectCanonicalMapperMethod(IMethodSymbol? method)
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

    private static bool DirectMapperResultIsReturned(
        in MapperPropagationScope scope,
        InvocationExpressionSyntax invocation)
    {
        var unwrappedParent = GetParentSkippingTransparentWrappers(invocation);
        if (unwrappedParent is ReturnStatementSyntax returnStmt)
        {
            var bypass = new BypassCheckScope(scope, returnStmt, null, MapperReturnKind.Direct);
            return !HasBypassErrorResponse(in bypass);
        }

        if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
            && scope.Context.SemanticModel.GetDeclaredSymbol(declarator, scope.Context.CancellationToken) is ILocalSymbol local
            && !IsLocalMutatedOrAliased(scope.CatchClause.Block, local, scope.Context))
        {
            var consumer = FindUnconditionalResultConsumer(scope.CatchClause.Block, local, scope.Context);
            if (consumer is null)
            {
                return false;
            }

            var bypass = new BypassCheckScope(scope, consumer, local, MapperReturnKind.Direct);
            return !HasBypassErrorResponse(in bypass);
        }

        return false;
    }

    private static bool ExceptionMapperStatusCodeIsPropagated(
        in MapperPropagationScope scope,
        InvocationExpressionSyntax invocation)
    {
        if (IsDirectStatusCodeAccessInReturnOrThrow(invocation, scope.Context, out var directConsumer))
        {
            var bypass = new BypassCheckScope(scope, directConsumer, null, MapperReturnKind.MappedStatusCode);
            return !HasBypassErrorResponse(in bypass);
        }

        var unwrappedParent = GetParentSkippingTransparentWrappers(invocation);
        if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax mappedDeclarator }
            && scope.Context.SemanticModel.GetDeclaredSymbol(mappedDeclarator, scope.Context.CancellationToken) is ILocalSymbol mappedLocal
            && !IsLocalMutatedOrAliased(scope.CatchClause.Block, mappedLocal, scope.Context))
        {
            var consumer = FindUnconditionalStatusCodeConsumer(scope.CatchClause.Block, mappedLocal, scope.Context);
            if (consumer is null)
            {
                return false;
            }

            var bypass = new BypassCheckScope(scope, consumer, mappedLocal, MapperReturnKind.MappedStatusCode);
            return !HasBypassErrorResponse(in bypass);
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

    private static bool IsDirectStatusCodeAccessInReturnOrThrow(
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
            if (!IsStrictUnconditionalNode(current))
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
                && ExpressionPropagatesStatusCode(returnExpr, local, context))
            {
                return returnStmt;
            }

            if (node is ThrowStatementSyntax { Expression: { } thrownExpr } throwStmt
                && RefusedLayerBroadCatchAnalysis.IsRpcExceptionExpression(thrownExpr, context)
                && ExpressionPropagatesStatusCodeToRpcException(thrownExpr, local, throwStmt, context))
            {
                return throwStmt;
            }
        }

        return null;
    }

    private static bool ExpressionPropagatesStatusCode(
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

    private static bool ExpressionPropagatesStatusCodeToRpcException(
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
        if (UnwrapTransparentWrappers(thrownExpression) is not BaseObjectCreationExpressionSyntax
            {
                ArgumentList: { Arguments.Count: > 0 } rpcArgs
            })
        {
            return false;
        }

        var statusArgExpr = FindArgumentByOrdinalOrName(rpcArgs, ordinal: 0, name: "status");
        if (statusArgExpr is null
            || UnwrapTransparentWrappers(statusArgExpr) is not BaseObjectCreationExpressionSyntax
            {
                ArgumentList: { Arguments.Count: > 0 } statusArgs
            } statusCreation)
        {
            return false;
        }

        var statusType = context.SemanticModel.GetTypeInfo(statusCreation, context.CancellationToken).Type;
        if (!string.Equals(statusType?.ToDisplayString(FullTypeNameFormat), "Grpc.Core.Status", StringComparison.Ordinal))
        {
            return false;
        }

        var statusCodeArgExpr = FindArgumentByOrdinalOrName(statusArgs, ordinal: 0, name: "statusCode");
        return statusCodeArgExpr is not null
            && UnwrapTransparentWrappers(statusCodeArgExpr) == statusAccess;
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
        foreach (var memberAccess in expression.DescendantNodesAndSelf(IsStrictUnconditionalNode).OfType<MemberAccessExpressionSyntax>())
        {
            if (!string.Equals(memberAccess.Name.Identifier.Text, "StatusCode", StringComparison.Ordinal)
                || !IsIdentifierForSymbol(UnwrapTransparentWrappers(memberAccess.Expression), local, context))
            {
                continue;
            }

            var current = memberAccess.Parent;
            var unconditional = true;
            while (current is not null && current != consumerStatement)
            {
                if (!IsStrictUnconditionalNode(current))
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
        var invocation = UnwrapTransparentWrappers(rootExpression) as InvocationExpressionSyntax;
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
            if (!arg.Expression.DescendantNodesAndSelf(IsStrictUnconditionalNode).Contains(statusAccess))
            {
                return false;
            }
        }

        return hasStatusCodeArg;
    }

    private static bool IsLocalMutatedOrAliased(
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

    private static bool TargetReferencesSymbol(
        ExpressionSyntax target,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        target = UnwrapTransparentWrappers(target);
        if (IsIdentifierForSymbol(target, local, context))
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

    private static bool HasBypassErrorResponse(in BypassCheckScope scope)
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

            if (IsBypassJumpOrStatusWrite(node, scope.CatchClause.Block, scope.Context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBypassReturnStatement(in BypassCheckScope scope, ReturnStatementSyntax returnStmt)
    {
        if (returnStmt.Expression is null)
        {
            return !IsPrecededByAllowedConsumer(returnStmt, scope.AllowedConsumer);
        }

        return RefusedLayerBroadCatchAnalysis.IsErrorReturnExpression(returnStmt.Expression, scope.Context)
            && !IsAllowedMapperReturnExpression(in scope, returnStmt.Expression);
    }

    private static bool IsBypassThrowStatement(in BypassCheckScope scope, ThrowStatementSyntax throwStmt)
    {
        if (throwStmt.Expression is null
            || !RefusedLayerBroadCatchAnalysis.IsRpcExceptionExpression(throwStmt.Expression, scope.Context))
        {
            return false;
        }

        return !(scope.ReturnKind == MapperReturnKind.MappedStatusCode
            && scope.Local is not null
            && ExpressionPropagatesStatusCodeToRpcException(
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
        in BypassCheckScope scope,
        ExpressionSyntax expr)
    {
        if (scope.Local is not null)
        {
            var usesLocal = scope.ReturnKind == MapperReturnKind.MappedStatusCode
                ? ExpressionPropagatesStatusCode(expr, scope.Local, scope.Context)
                : IsIdentifierForSymbol(UnwrapTransparentWrappers(expr), scope.Local, scope.Context);
            if (usesLocal)
            {
                return true;
            }
        }

        var unwrapped = UnwrapTransparentWrappers(expr);
        if (unwrapped is InvocationExpressionSyntax invocation)
        {
            var method = scope.Context.SemanticModel.GetSymbolInfo(invocation, scope.Context.CancellationToken).Symbol as IMethodSymbol;
            return IsDirectCanonicalMapperMethod(method)
                && InvocationPassesSymbol(invocation, scope.ExceptionSymbol, scope.Context);
        }

        return false;
    }

    private static ExpressionSyntax UnwrapTransparentWrappers(ExpressionSyntax expression)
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

    private enum MapperReturnKind
    {
        Direct,
        MappedStatusCode,
    }

    private readonly struct MapperPropagationScope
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

    private readonly struct BypassCheckScope
    {
        public BypassCheckScope(
            in MapperPropagationScope propagation,
            StatementSyntax allowedConsumer,
            ILocalSymbol? local,
            MapperReturnKind returnKind)
        {
            CatchClause = propagation.CatchClause;
            AllowedConsumer = allowedConsumer;
            Local = local;
            ExceptionSymbol = propagation.ExceptionSymbol;
            Context = propagation.Context;
            ReturnKind = returnKind;
        }

        public CatchClauseSyntax CatchClause { get; }
        public StatementSyntax AllowedConsumer { get; }
        public ILocalSymbol? Local { get; }
        public ISymbol ExceptionSymbol { get; }
        public SyntaxNodeAnalysisContext Context { get; }
        public MapperReturnKind ReturnKind { get; }
    }
}
