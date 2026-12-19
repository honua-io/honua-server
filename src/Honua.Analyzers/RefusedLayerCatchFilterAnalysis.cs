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
    private const string ResourceAccessDeniedFullName = "Honua.Core.Exceptions.ResourceAccessDeniedException";

    public static bool FilterExcludesRefusal(CatchFilterClauseSyntax? filter, SyntaxNodeAnalysisContext context)
        => filter is not null && ExpressionExcludesRefusal(filter.FilterExpression, context);

    public static ITypeSymbol? ResolveTypeSyntax(ExpressionSyntax syntax, SyntaxNodeAnalysisContext context)
        => context.SemanticModel.GetSymbolInfo(syntax, context.CancellationToken).Symbol as ITypeSymbol
            ?? context.SemanticModel.GetTypeInfo(syntax, context.CancellationToken).Type;

    public static bool IsExactResourceAccessDeniedType(ITypeSymbol? type)
        => type is not null
            && (string.Equals(type.Name, ResourceAccessDeniedName, StringComparison.Ordinal)
                || string.Equals(type.ToDisplayString(), ResourceAccessDeniedFullName, StringComparison.Ordinal));

    private static bool ExpressionExcludesRefusal(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        expression = RefusedLayerSyntaxHelpers.UnwrapParentheses(expression);
        if (expression is BinaryExpressionSyntax binary)
        {
            return binary.Kind() switch
            {
                SyntaxKind.LogicalAndExpression =>
                    ExpressionExcludesRefusal(binary.Left, context) || ExpressionExcludesRefusal(binary.Right, context),
                SyntaxKind.LogicalOrExpression =>
                    ExpressionExcludesRefusal(binary.Left, context) && ExpressionExcludesRefusal(binary.Right, context),
                SyntaxKind.IsExpression => IsSafePositiveAllowlistType(ResolveTypeSyntax(binary.Right, context)),
                _ => false,
            };
        }

        if (expression is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.LogicalNotExpression))
        {
            return NegatedExpressionMatchesRefusal(unary.Operand, context);
        }

        return expression is IsPatternExpressionSyntax isPattern
            && PatternExcludesRefusal(isPattern.Pattern, context);
    }

    private static bool NegatedExpressionMatchesRefusal(ExpressionSyntax operand, SyntaxNodeAnalysisContext context)
    {
        operand = RefusedLayerSyntaxHelpers.UnwrapParentheses(operand);
        if (operand is IsPatternExpressionSyntax isPattern)
        {
            return PatternMatchesRefusal(isPattern.Pattern, context);
        }

        if (operand is BinaryExpressionSyntax isExpr && isExpr.IsKind(SyntaxKind.IsExpression))
        {
            var type = ResolveTypeSyntax(isExpr.Right, context);
            return IsExactResourceAccessDeniedType(type) || IsBaseOfRefusal(type);
        }

        return false;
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

        return IsSafePositiveAllowlistType(TryResolvePatternType(pattern, context));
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
        return IsExactResourceAccessDeniedType(type) || IsBaseOfRefusal(type);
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

    private static bool IsSafePositiveAllowlistType(ITypeSymbol? type)
        => type is not null
            && type.TypeKind != TypeKind.Error
            && !IsRefusalOrDerivedType(type)
            && !IsBaseOfRefusal(type);

    private static bool IsBaseOfRefusal(ITypeSymbol? type)
    {
        var name = type?.ToDisplayString();
        return string.Equals(name, "System.Exception", StringComparison.Ordinal)
            || string.Equals(name, "object", StringComparison.Ordinal)
            || string.Equals(name, "System.Object", StringComparison.Ordinal);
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
