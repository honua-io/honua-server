// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Honua.Architecture.Tests;

internal sealed class MeterConstantResolver
{
    private readonly Dictionary<(string TypeName, string FieldName), string> _constantsByType;

    private MeterConstantResolver(Dictionary<(string TypeName, string FieldName), string> constantsByType)
    {
        _constantsByType = constantsByType;
    }

    public static MeterConstantResolver Create(IReadOnlyList<ParsedSourceFile> files)
    {
        var raw = CollectRawStringConstants(files);
        return new MeterConstantResolver(ResolveConstants(raw));
    }

    public string? Resolve(ExpressionSyntax expression, SyntaxNode context)
        => Resolve(expression, context, _constantsByType);

    internal static bool IsSimpleTypeName(TypeSyntax type, string expectedName)
    {
        var unwrapped = type is NullableTypeSyntax nullable ? nullable.ElementType : type;
        return unwrapped switch
        {
            IdentifierNameSyntax id => string.Equals(id.Identifier.ValueText, expectedName, StringComparison.Ordinal),
            QualifiedNameSyntax qualified => string.Equals(qualified.Right.Identifier.ValueText, expectedName, StringComparison.Ordinal),
            _ => false
        };
    }

    private static List<RawConstant> CollectRawStringConstants(IReadOnlyList<ParsedSourceFile> files)
    {
        var raw = new List<RawConstant>();

        foreach (var file in files)
        {
            CollectFileConstants(file, raw);
        }

        return raw;
    }

    private static void CollectFileConstants(ParsedSourceFile file, List<RawConstant> raw)
    {
        var root = file.Tree.GetCompilationUnitRoot();
        foreach (var field in root.DescendantNodes().OfType<FieldDeclarationSyntax>())
        {
            CollectFieldConstants(field, raw);
        }
    }

    private static void CollectFieldConstants(FieldDeclarationSyntax field, List<RawConstant> raw)
    {
        if (!field.Modifiers.Any(SyntaxKind.ConstKeyword) || !IsStringType(field.Declaration.Type))
        {
            return;
        }

        var enclosingType = field.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        if (enclosingType is null)
        {
            return;
        }

        var typeName = enclosingType.Identifier.ValueText;
        foreach (var variable in field.Declaration.Variables)
        {
            if (variable.Initializer is { Value: { } value })
            {
                raw.Add(new RawConstant((typeName, variable.Identifier.ValueText), value, field));
            }
        }
    }

    private static Dictionary<(string TypeName, string FieldName), string> ResolveConstants(List<RawConstant> raw)
    {
        var resolved = new Dictionary<(string TypeName, string FieldName), string>();

        for (var pass = 0; pass < 4; pass++)
        {
            if (!TryResolvePass(raw, resolved))
            {
                break;
            }
        }

        return resolved;
    }

    private static bool TryResolvePass(
        List<RawConstant> raw,
        Dictionary<(string TypeName, string FieldName), string> resolved)
    {
        var progressed = false;
        foreach (var entry in raw)
        {
            if (TryResolveEntry(entry, resolved))
            {
                progressed = true;
            }
        }

        return progressed;
    }

    private static bool TryResolveEntry(
        RawConstant entry,
        Dictionary<(string TypeName, string FieldName), string> resolved)
    {
        if (resolved.ContainsKey(entry.Key))
        {
            return false;
        }

        var text = Resolve(entry.Value, entry.Context, resolved);
        if (text is null)
        {
            return false;
        }

        resolved[entry.Key] = text;
        return true;
    }

    private static string? Resolve(
        ExpressionSyntax expression,
        SyntaxNode context,
        Dictionary<(string TypeName, string FieldName), string> constantsByType)
        => expression switch
        {
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
            ParenthesizedExpressionSyntax parenthesized => Resolve(parenthesized.Expression, context, constantsByType),
            IdentifierNameSyntax identifier => ResolveIdentifier(identifier, context, constantsByType),
            MemberAccessExpressionSyntax memberAccess => ResolveMember(memberAccess, constantsByType),
            _ => null
        };

    private static string? ResolveIdentifier(
        IdentifierNameSyntax identifier,
        SyntaxNode context,
        Dictionary<(string TypeName, string FieldName), string> constantsByType)
    {
        foreach (var enclosingType in context.AncestorsAndSelf().OfType<TypeDeclarationSyntax>())
        {
            if (constantsByType.TryGetValue(
                (enclosingType.Identifier.ValueText, identifier.Identifier.ValueText),
                out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? ResolveMember(
        MemberAccessExpressionSyntax memberAccess,
        Dictionary<(string TypeName, string FieldName), string> constantsByType)
    {
        var targetType = memberAccess.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax nested => nested.Name.Identifier.ValueText,
            _ => null
        };

        return targetType is not null
            && constantsByType.TryGetValue((targetType, memberAccess.Name.Identifier.ValueText), out var value)
                ? value
                : null;
    }

    private static bool IsStringType(TypeSyntax type)
        => (type is PredefinedTypeSyntax predefined && predefined.Keyword.IsKind(SyntaxKind.StringKeyword))
            || IsSimpleTypeName(type, "String");

    private sealed record RawConstant((string TypeName, string FieldName) Key, ExpressionSyntax Value, SyntaxNode Context);
}
