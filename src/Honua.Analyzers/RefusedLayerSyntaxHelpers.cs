// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Honua.Analyzers;

internal static class RefusedLayerSyntaxHelpers
{
    public static bool HasAttributeNamed(ISymbol symbol, string attributeName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            var name = attribute.AttributeClass?.Name;
            if (string.Equals(name, attributeName, StringComparison.Ordinal)
                || string.Equals(name, attributeName + "Attribute", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasAllowCommentOnNodeOrStatement(SyntaxNode node, string diagnosticId)
    {
        if (HasAllowComment(node, diagnosticId))
        {
            return true;
        }

        var statement = node.FirstAncestorOrSelf<StatementSyntax>();
        if (statement is not null && HasAllowComment(statement, diagnosticId))
        {
            return true;
        }

        var member = node.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        return member is not null && HasAllowComment(member, diagnosticId);
    }

    public static bool HasAllowComment(SyntaxNode node, string diagnosticId)
    {
        var marker = "honua-allow: " + diagnosticId;
        foreach (var trivia in node.GetLeadingTrivia())
        {
            if (TriviaHasAllowReason(trivia, marker))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsSameFunctionBody(SyntaxNode node)
        => node is not AnonymousFunctionExpressionSyntax
            and not LocalFunctionStatementSyntax;

    public static bool IsUnconditionalCatchNode(SyntaxNode node)
        => node is not IfStatementSyntax
            and not ElseClauseSyntax
            and not SwitchStatementSyntax
            and not SwitchExpressionSyntax
            and not ConditionalExpressionSyntax
            and not AnonymousFunctionExpressionSyntax
            and not LocalFunctionStatementSyntax;

    public static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax paren)
        {
            expression = paren.Expression;
        }

        return expression;
    }

    public static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.Text,
            SimpleNameSyntax simpleName => simpleName.Identifier.Text,
            _ => null,
        };

    public static string? GetReceiverTypeOrIdentifierName(InvocationExpressionSyntax invocation)
        => invocation.Expression is MemberAccessExpressionSyntax memberAccess
            ? memberAccess.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.Text,
                MemberAccessExpressionSyntax inner => inner.Name.Identifier.Text,
                _ => null,
            }
            : null;

    private static bool TriviaHasAllowReason(SyntaxTrivia trivia, string marker)
    {
        if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
            && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
        {
            return false;
        }

        var text = trivia.ToString();
        var index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var remainder = text.Substring(index + marker.Length).Trim();
        return remainder.Length > 0 && !string.Equals(remainder, "*/", StringComparison.Ordinal);
    }
}
