// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class FromUnixTimeExceptionGuard
{
    public static bool IsProtectedByCatchClause(SyntaxNode node, SyntaxNodeAnalysisContext context)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is LambdaExpressionSyntax
                or AnonymousMethodExpressionSyntax
                or LocalFunctionStatementSyntax
                or MethodDeclarationSyntax)
            {
                return false;
            }

            if (current is TryStatementSyntax tryStatement
                && tryStatement.Block.Span.Contains(node.Span)
                && tryStatement.Catches.Any(clause => CatchCoversArgumentOutOfRange(clause, context)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CatchCoversArgumentOutOfRange(CatchClauseSyntax clause, SyntaxNodeAnalysisContext context)
    {
        if (clause.Declaration is null)
        {
            return true;
        }

        var caughtType = ResolveTypeSymbol(clause.Declaration.Type, context);
        if (!IsCoveringExceptionType(caughtType))
        {
            return false;
        }

        if (clause.Filter is null)
        {
            return true;
        }

        var catchVariable = clause.Declaration.Identifier.ValueText;
        if (string.IsNullOrEmpty(catchVariable))
        {
            return false;
        }

        var filterContext = new CatchFilterContext(catchVariable, context);
        return FilterCoversArgumentOutOfRange(clause.Filter.FilterExpression, filterContext);
    }

    private static ITypeSymbol? ResolveTypeSymbol(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
        => context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol as ITypeSymbol
            ?? context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type;

    private static bool IsCoveringExceptionType(ITypeSymbol? type)
        => type?.ToDisplayString() is "System.ArgumentOutOfRangeException"
            or "System.ArgumentException"
            or "System.SystemException"
            or "System.Exception";

    private static bool FilterCoversArgumentOutOfRange(ExpressionSyntax filter, CatchFilterContext filterContext)
    {
        var unwrapped = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(filter);
        switch (unwrapped)
        {
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression):
                return FilterCoversArgumentOutOfRange(binary.Left, filterContext)
                    || FilterCoversArgumentOutOfRange(binary.Right, filterContext);

            case IsPatternExpressionSyntax isPattern:
                return IsCatchVariable(isPattern.Expression, filterContext.VariableName)
                    && PatternCoversArgumentOutOfRange(isPattern.Pattern, filterContext.AnalysisContext);

            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.IsExpression):
                return IsCatchVariable(binary.Left, filterContext.VariableName)
                    && IsCoveringExceptionType(ResolveTypeSymbol(binary.Right, filterContext.AnalysisContext));

            default:
                return false;
        }
    }

    private static bool IsCatchVariable(ExpressionSyntax expression, string catchVariable)
        => string.Equals(
            UncheckedFromUnixTimeAnalyzer.ExtractIdentifierName(expression),
            catchVariable,
            StringComparison.Ordinal);

    private static bool PatternCoversArgumentOutOfRange(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        switch (pattern)
        {
            case ParenthesizedPatternSyntax paren:
                return PatternCoversArgumentOutOfRange(paren.Pattern, context);

            case BinaryPatternSyntax binary when binary.IsKind(SyntaxKind.OrPattern):
                return PatternCoversArgumentOutOfRange(binary.Left, context)
                    || PatternCoversArgumentOutOfRange(binary.Right, context);

            case TypePatternSyntax typePattern:
                return IsCoveringExceptionType(ResolveTypeSymbol(typePattern.Type, context));

            case DeclarationPatternSyntax declPattern:
                return IsCoveringExceptionType(ResolveTypeSymbol(declPattern.Type, context));

            case ConstantPatternSyntax constantPattern:
                return IsCoveringExceptionType(ResolveTypeSymbol(constantPattern.Expression, context));

            default:
                return false;
        }
    }

    private sealed class CatchFilterContext
    {
        public CatchFilterContext(string variableName, SyntaxNodeAnalysisContext analysisContext)
        {
            VariableName = variableName;
            AnalysisContext = analysisContext;
        }

        public string VariableName { get; }
        public SyntaxNodeAnalysisContext AnalysisContext { get; }
    }
}
