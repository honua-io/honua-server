// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Honua.Analyzers;

internal static class FromUnixTimeThresholdResolver
{
    public static long? TryResolve(ExpressionSyntax expression, EpochUnit unit, SyntaxNodeAnalysisContext context)
    {
        var unwrapped = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(expression);
        if (TryResolveConstant(unwrapped, context) is { } constant)
        {
            return constant;
        }

        if (TryResolveDateTimeOffsetExtreme(unwrapped, unit, context) is { } extreme)
        {
            return extreme;
        }

        return TryResolveLocalInitializer(unwrapped, unit, context);
    }

    public static long? TryResolveConstant(ExpressionSyntax expression, SyntaxNodeAnalysisContext context)
    {
        var constant = context.SemanticModel.GetConstantValue(expression, context.CancellationToken);
        if (!constant.HasValue || constant.Value is null)
        {
            return null;
        }

        try
        {
            return Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
        catch (InvalidCastException)
        {
            return null;
        }
    }

    private static long? TryResolveDateTimeOffsetExtreme(
        ExpressionSyntax expression,
        EpochUnit unit,
        SyntaxNodeAnalysisContext context)
    {
        if (expression is not InvocationExpressionSyntax invocation
            || invocation.ArgumentList.Arguments.Count != 0
            || invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return null;
        }

        if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method
            || !string.Equals(method.ContainingType?.ToDisplayString(), "System.DateTimeOffset", StringComparison.Ordinal))
        {
            return null;
        }

        var expectedMethod = unit == EpochUnit.Milliseconds ? "ToUnixTimeMilliseconds" : "ToUnixTimeSeconds";
        if (!string.Equals(method.Name, expectedMethod, StringComparison.Ordinal))
        {
            return null;
        }

        var target = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(memberAccess.Expression);
        if (context.SemanticModel.GetSymbolInfo(target, context.CancellationToken).Symbol is not IFieldSymbol field
            || !field.IsStatic
            || !string.Equals(field.ContainingType?.ToDisplayString(), "System.DateTimeOffset", StringComparison.Ordinal))
        {
            return null;
        }

        var (min, max) = UncheckedFromUnixTimeAnalyzer.GetRange(unit);
        return field.Name switch
        {
            "MinValue" => min,
            "MaxValue" => max,
            _ => null,
        };
    }

    private static long? TryResolveLocalInitializer(
        ExpressionSyntax expression,
        EpochUnit unit,
        SyntaxNodeAnalysisContext context)
    {
        if (expression is not IdentifierNameSyntax identifier)
        {
            return null;
        }

        if (context.SemanticModel.GetSymbolInfo(identifier, context.CancellationToken).Symbol is not ILocalSymbol local
            || local.DeclaringSyntaxReferences.Length != 1)
        {
            return null;
        }

        if (local.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken) is not VariableDeclaratorSyntax declarator
            || declarator.Initializer is null)
        {
            return null;
        }

        if (FindDeclaringScope(declarator) is { } scope && HasAnyWriteToLocal(scope, local, context))
        {
            return null;
        }

        var initExpr = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(declarator.Initializer.Value);
        return TryResolveConstant(initExpr, context) ?? TryResolveDateTimeOffsetExtreme(initExpr, unit, context);
    }

    private static SyntaxNode? FindDeclaringScope(VariableDeclaratorSyntax declarator)
    {
        for (var current = declarator.Parent; current is not null; current = current.Parent)
        {
            if (current is BaseMethodDeclarationSyntax
                or LocalFunctionStatementSyntax
                or LambdaExpressionSyntax
                or AnonymousMethodExpressionSyntax
                or CompilationUnitSyntax)
            {
                return current;
            }
        }

        return null;
    }

    private static bool HasAnyWriteToLocal(SyntaxNode scope, ILocalSymbol local, SyntaxNodeAnalysisContext context)
    {
        foreach (var node in scope.DescendantNodes())
        {
            if (node is AssignmentExpressionSyntax assignment
                && AssignmentTargetWritesToLocal(assignment.Left, local, context))
            {
                return true;
            }

            if (node is PrefixUnaryExpressionSyntax prefix
                && (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                && IsSameLocal(prefix.Operand, local, context))
            {
                return true;
            }

            if (node is PostfixUnaryExpressionSyntax postfix
                && (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                && IsSameLocal(postfix.Operand, local, context))
            {
                return true;
            }

            if (node is ArgumentSyntax argument
                && (argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword))
                && IsSameLocal(argument.Expression, local, context))
            {
                return true;
            }

            if (node is RefExpressionSyntax refExpression && IsSameLocal(refExpression.Expression, local, context))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AssignmentTargetWritesToLocal(
        ExpressionSyntax target,
        ILocalSymbol local,
        SyntaxNodeAnalysisContext context)
    {
        var unwrapped = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(target);
        if (IsSameLocal(unwrapped, local, context))
        {
            return true;
        }

        if (unwrapped is TupleExpressionSyntax tuple)
        {
            foreach (var argument in tuple.Arguments)
            {
                if (AssignmentTargetWritesToLocal(argument.Expression, local, context))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsSameLocal(ExpressionSyntax expression, ILocalSymbol local, SyntaxNodeAnalysisContext context)
    {
        var unwrapped = UncheckedFromUnixTimeAnalyzer.UnwrapParentheses(expression);
        if (unwrapped is not IdentifierNameSyntax identifier
            || !string.Equals(identifier.Identifier.ValueText, local.Name, StringComparison.Ordinal))
        {
            return false;
        }

        var symbol = context.SemanticModel.GetSymbolInfo(identifier, context.CancellationToken).Symbol;
        return SymbolEqualityComparer.Default.Equals(symbol, local);
    }
}
