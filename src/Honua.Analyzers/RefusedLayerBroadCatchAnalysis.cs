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

            if (node is InvocationExpressionSyntax call && IsIResultExecuteAsync(call, context))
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
            if (string.Equals(type.ToDisplayString(FullTypeNameFormat), "Grpc.Core.RpcException", StringComparison.Ordinal))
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

        foreach (var node in catchClause.Block.DescendantNodes(IsStrictUnconditionalNode))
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

            if (MapperResultIsReturned(invocation, catchClause, isExceptionMapperMap, exceptionSymbol, context))
            {
                return true;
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
        ISymbol exceptionSymbol,
        SyntaxNodeAnalysisContext context)
    {
        var unwrappedParent = GetParentSkippingTransparentWrappers(invocation);
        if (!isExceptionMapperMap)
        {
            if (unwrappedParent is ReturnStatementSyntax returnStmt)
            {
                return !HasBypassErrorResponse(catchClause, returnStmt, null, false, exceptionSymbol, context);
            }

            if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
                && context.SemanticModel.GetDeclaredSymbol(declarator, context.CancellationToken) is ILocalSymbol local
                && !IsLocalMutatedOrAliased(catchClause.Block, local, context))
            {
                var consumer = FindUnconditionalResultConsumer(catchClause.Block, local, context);
                return consumer is not null
                    && !HasBypassErrorResponse(catchClause, consumer, local, false, exceptionSymbol, context);
            }

            return false;
        }

        if (IsDirectStatusCodeAccessInReturnOrThrow(invocation, context, out var directConsumer))
        {
            return !HasBypassErrorResponse(catchClause, directConsumer, null, true, exceptionSymbol, context);
        }

        if (unwrappedParent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax mappedDeclarator }
            && context.SemanticModel.GetDeclaredSymbol(mappedDeclarator, context.CancellationToken) is ILocalSymbol mappedLocal
            && !IsLocalMutatedOrAliased(catchClause.Block, mappedLocal, context))
        {
            var consumer = FindUnconditionalStatusCodeConsumer(catchClause.Block, mappedLocal, context);
            return consumer is not null
                && !HasBypassErrorResponse(catchClause, consumer, mappedLocal, true, exceptionSymbol, context);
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
            && IsRpcExceptionExpression(thrown, context)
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

    private static bool IsIResultExecuteAsync(InvocationExpressionSyntax call, SyntaxNodeAnalysisContext context)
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
                && IsRpcExceptionExpression(thrownExpr, context)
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
            } rpcCreation)
        {
            return false;
        }

        var rpcCtor = context.SemanticModel.GetSymbolInfo(rpcCreation, context.CancellationToken).Symbol as IMethodSymbol;
        var statusArgExpr = FindArgumentByOrdinalOrName(rpcArgs, rpcCtor, ordinal: 0, name: "status");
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

        var statusCtor = context.SemanticModel.GetSymbolInfo(statusCreation, context.CancellationToken).Symbol as IMethodSymbol;
        var statusCodeArgExpr = FindArgumentByOrdinalOrName(statusArgs, statusCtor, ordinal: 0, name: "statusCode");
        return statusCodeArgExpr is not null
            && UnwrapTransparentWrappers(statusCodeArgExpr) == statusAccess;
    }

    private static ExpressionSyntax? FindArgumentByOrdinalOrName(
        ArgumentListSyntax arguments,
        IMethodSymbol? method,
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

        _ = method;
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

    private static bool HasBypassErrorResponse(
        CatchClauseSyntax catchClause,
        StatementSyntax allowedConsumer,
        ILocalSymbol? local,
        bool isExceptionMapperMap,
        ISymbol exceptionSymbol,
        SyntaxNodeAnalysisContext context)
    {
        foreach (var node in catchClause.Block.DescendantNodes(RefusedLayerSyntaxHelpers.IsSameFunctionBody))
        {
            if (node == allowedConsumer)
            {
                continue;
            }

            if (node is ReturnStatementSyntax returnStmt)
            {
                if (returnStmt.Expression is null)
                {
                    if (!IsPrecededByAllowedConsumer(returnStmt, allowedConsumer))
                    {
                        return true;
                    }

                    continue;
                }

                if (IsErrorReturnExpression(returnStmt.Expression, context))
                {
                    if (IsAllowedMapperReturnExpression(returnStmt.Expression, local, isExceptionMapperMap, exceptionSymbol, context))
                    {
                        continue;
                    }

                    return true;
                }
            }

            if (node is GotoStatementSyntax or YieldStatementSyntax { ReturnOrBreakKeyword.RawKind: (int)SyntaxKind.BreakKeyword })
            {
                return true;
            }

            if (node is ContinueStatementSyntax continueStmt
                && !HasEnclosingLoopInsideCatch(continueStmt, catchClause.Block))
            {
                return true;
            }

            if (node is BreakStatementSyntax breakStmt
                && !HasEnclosingLoopOrSwitchInsideCatch(breakStmt, catchClause.Block))
            {
                return true;
            }

            if (node is ThrowStatementSyntax { Expression: { } thrown } throwStmt
                && IsRpcExceptionExpression(thrown, context))
            {
                if (isExceptionMapperMap
                    && local is not null
                    && ExpressionPropagatesStatusCodeToRpcException(thrown, local, throwStmt, context))
                {
                    continue;
                }

                return true;
            }

            if (node is AssignmentExpressionSyntax assignment && IsStatusCodeWrite(assignment, context))
            {
                return true;
            }
        }

        return false;
    }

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
        ExpressionSyntax expr,
        ILocalSymbol? local,
        bool isExceptionMapperMap,
        ISymbol exceptionSymbol,
        SyntaxNodeAnalysisContext context)
    {
        if (local is not null)
        {
            var usesLocal = isExceptionMapperMap
                ? ExpressionPropagatesStatusCode(expr, local, context)
                : IsIdentifierForSymbol(UnwrapTransparentWrappers(expr), local, context);
            if (usesLocal)
            {
                return true;
            }
        }

        var unwrapped = UnwrapTransparentWrappers(expr);
        if (unwrapped is InvocationExpressionSyntax invocation)
        {
            var method = context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;
            return IsCanonicalMapperCall(method, out var isMap)
                && !isMap
                && InvocationPassesSymbol(invocation, exceptionSymbol, context);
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
