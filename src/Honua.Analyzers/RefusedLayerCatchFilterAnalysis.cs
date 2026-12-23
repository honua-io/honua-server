// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class RefusedLayerCatchFilterAnalysis
{
    private const string ResourceAccessDeniedName = "ResourceAccessDeniedException";
    private const string ResourceAccessDeniedNamespace = "Honua.Core.Exceptions";
    private const string ResourceAccessDeniedFullName = "Honua.Core.Exceptions.ResourceAccessDeniedException";

    public static bool FilterExcludesRefusal(CatchClauseSyntax catchClause, SyntaxNodeAnalysisContext context)
    {
        if (catchClause.Filter is null || catchClause.Declaration is null)
        {
            return false;
        }

        var exceptionSymbol = context.SemanticModel.GetDeclaredSymbol(catchClause.Declaration, context.CancellationToken);
        return exceptionSymbol is not null
            && ExpressionExcludesRefusal(catchClause.Filter.FilterExpression, exceptionSymbol, context);
    }

    public static ITypeSymbol? ResolveTypeSyntax(ExpressionSyntax syntax, SyntaxNodeAnalysisContext context)
        => context.SemanticModel.GetSymbolInfo(syntax, context.CancellationToken).Symbol as ITypeSymbol
            ?? context.SemanticModel.GetTypeInfo(syntax, context.CancellationToken).Type;

    public static bool IsExactResourceAccessDeniedType(ITypeSymbol? type)
        => type is INamedTypeSymbol { ContainingType: null, TypeKind: TypeKind.Class } named
            && string.Equals(named.MetadataName, ResourceAccessDeniedName, StringComparison.Ordinal)
            && string.Equals(named.ContainingNamespace?.ToDisplayString(), ResourceAccessDeniedNamespace, StringComparison.Ordinal);

    private static bool ExpressionExcludesRefusal(
        ExpressionSyntax expression,
        ILocalSymbol exceptionSymbol,
        SyntaxNodeAnalysisContext context)
    {
        expression = RefusedLayerSyntaxHelpers.UnwrapParentheses(expression);
        if (expression is BinaryExpressionSyntax binary)
        {
            return binary.Kind() switch
            {
                SyntaxKind.LogicalAndExpression =>
                    ExpressionExcludesRefusal(binary.Left, exceptionSymbol, context)
                    || ExpressionExcludesRefusal(binary.Right, exceptionSymbol, context),
                SyntaxKind.LogicalOrExpression =>
                    ExpressionExcludesRefusal(binary.Left, exceptionSymbol, context)
                    && ExpressionExcludesRefusal(binary.Right, exceptionSymbol, context),
                SyntaxKind.IsExpression =>
                    IsCaughtException(binary.Left, exceptionSymbol, context)
                    && IsSafePositiveAllowlistType(ResolveTypeSyntax(binary.Right, context), context.Compilation),
                _ => false,
            };
        }

        if (expression is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.LogicalNotExpression))
        {
            return NegatedExpressionMatchesRefusal(unary.Operand, exceptionSymbol, context);
        }

        return expression is IsPatternExpressionSyntax isPattern
            && IsCaughtException(isPattern.Expression, exceptionSymbol, context)
            && PatternExcludesRefusal(isPattern.Pattern, context);
    }

    private static bool NegatedExpressionMatchesRefusal(
        ExpressionSyntax operand,
        ILocalSymbol exceptionSymbol,
        SyntaxNodeAnalysisContext context)
    {
        operand = RefusedLayerSyntaxHelpers.UnwrapParentheses(operand);
        if (operand is IsPatternExpressionSyntax isPattern)
        {
            return IsCaughtException(isPattern.Expression, exceptionSymbol, context)
                && PatternMatchesRefusal(isPattern.Pattern, context);
        }

        if (operand is BinaryExpressionSyntax isExpr && isExpr.IsKind(SyntaxKind.IsExpression))
        {
            if (!IsCaughtException(isExpr.Left, exceptionSymbol, context))
            {
                return false;
            }

            var type = ResolveTypeSyntax(isExpr.Right, context);
            return IsExactResourceAccessDeniedType(type) || IsBaseOrInterfaceOfRefusal(type, context.Compilation);
        }

        return false;
    }

    private static bool IsCaughtException(
        ExpressionSyntax expression,
        ILocalSymbol exceptionSymbol,
        SyntaxNodeAnalysisContext context)
    {
        expression = RefusedLayerSyntaxHelpers.UnwrapParentheses(expression);
        var symbol = context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol;
        return SymbolEqualityComparer.Default.Equals(symbol, exceptionSymbol);
    }

    private static bool PatternExcludesRefusal(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        if (pattern is ParenthesizedPatternSyntax parenthesized)
        {
            return PatternExcludesRefusal(parenthesized.Pattern, context);
        }

        if (pattern is UnaryPatternSyntax unary && unary.IsKind(SyntaxKind.NotPattern))
        {
            return PatternMatchesRefusal(unary.Pattern, context);
        }

        if (pattern is BinaryPatternSyntax binary)
        {
            return binary.Kind() switch
            {
                SyntaxKind.AndPattern =>
                    PatternExcludesRefusal(binary.Left, context) || PatternExcludesRefusal(binary.Right, context),
                SyntaxKind.OrPattern =>
                    PatternExcludesRefusal(binary.Left, context) && PatternExcludesRefusal(binary.Right, context),
                _ => false,
            };
        }

        return IsSafePositiveAllowlistType(TryResolvePatternType(pattern, context), context.Compilation);
    }

    private static bool PatternMatchesRefusal(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        if (pattern is ParenthesizedPatternSyntax parenthesized)
        {
            return PatternMatchesRefusal(parenthesized.Pattern, context);
        }

        if (pattern is BinaryPatternSyntax binary)
        {
            return binary.Kind() switch
            {
                SyntaxKind.OrPattern =>
                    PatternMatchesRefusal(binary.Left, context) || PatternMatchesRefusal(binary.Right, context),
                SyntaxKind.AndPattern =>
                    PatternMatchesRefusal(binary.Left, context) && PatternMatchesRefusal(binary.Right, context),
                _ => false,
            };
        }

        var type = TryResolvePatternType(pattern, context);
        return IsExactResourceAccessDeniedType(type) || IsBaseOrInterfaceOfRefusal(type, context.Compilation);
    }

    private static ITypeSymbol? TryResolvePatternType(PatternSyntax pattern, SyntaxNodeAnalysisContext context)
    {
        var syntax = pattern switch
        {
            TypePatternSyntax typePattern => typePattern.Type,
            DeclarationPatternSyntax declPattern => declPattern.Type,
            ConstantPatternSyntax constPattern => constPattern.Expression,
            _ => null,
        };

        return syntax is null
            ? null
            : context.SemanticModel.GetSymbolInfo(syntax, context.CancellationToken).Symbol as ITypeSymbol;
    }

    private static bool IsSafePositiveAllowlistType(ITypeSymbol? type, Compilation compilation)
        => type is not null
            && type.TypeKind is not (TypeKind.Error or TypeKind.Interface or TypeKind.TypeParameter or TypeKind.Dynamic)
            && !IsRefusalOrDerivedType(type)
            && !IsBaseOrInterfaceOfRefusal(type, compilation);

    private static bool IsBaseOrInterfaceOfRefusal(ITypeSymbol? type, Compilation compilation)
    {
        if (type is null)
        {
            return false;
        }

        var name = type.ToDisplayString();
        if (string.Equals(name, "System.Exception", StringComparison.Ordinal)
            || string.Equals(name, "object", StringComparison.Ordinal)
            || string.Equals(name, "System.Object", StringComparison.Ordinal))
        {
            return true;
        }

        var refusalType = compilation.GetTypeByMetadataName(ResourceAccessDeniedFullName);
        if (refusalType is null)
        {
            return false;
        }

        for (var current = refusalType.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, type))
            {
                return true;
            }
        }

        foreach (var iface in refusalType.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(iface, type))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRefusalOrDerivedType(ITypeSymbol? type)
    {
        var current = type;
        while (current is not null)
        {
            if (IsExactResourceAccessDeniedType(current))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }
}
