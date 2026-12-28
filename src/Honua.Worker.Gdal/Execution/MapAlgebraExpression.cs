// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;

namespace Honua.Worker.Gdal.Execution;

internal static class MapAlgebraExpression
{
    public const int MaxLength = 2048;

    // Element-wise NumPy functions safe to expose in the calc namespace. No I/O,
    // attribute traversal, or object construction primitives are included.
    private static readonly FrozenSet<string> AllowedFunctions = new HashSet<string>(StringComparer.Ordinal)
    {
        "abs", "absolute", "minimum", "maximum", "sqrt", "exp", "log", "log10",
        "power", "where", "clip", "sign", "floor", "ceil", "mod", "fmod",
        "sin", "cos", "tan", "arctan", "nan_to_num",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsAllowed(string expression, int bandCount, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(expression))
        {
            error = "'expression' must not be empty";
            return false;
        }

        var expr = expression.Trim();
        if (expr.Length > MaxLength)
        {
            error = $"'expression' exceeds the maximum length of {MaxLength} characters";
            return false;
        }

        var i = 0;
        var parenDepth = 0;
        var referencedAny = false;
        while (i < expr.Length)
        {
            var c = expr[i];

            if (c == '*' && i + 1 < expr.Length && expr[i + 1] == '*')
            {
                error = "'expression' must not use exponentiation operator '**'; use power(x, y)";
                return false;
            }

            if (c == '<' && i + 1 < expr.Length && expr[i + 1] == '<')
            {
                error = "'expression' must not use bit-shift operator '<<'";
                return false;
            }

            if (c == '(')
            {
                parenDepth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                parenDepth--;
                if (parenDepth < 0)
                {
                    error = $"'expression' contains an unmatched ')' near position {i}";
                    return false;
                }

                i++;
                continue;
            }

            if (char.IsWhiteSpace(c) || IsAllowedSymbol(c))
            {
                i++;
                continue;
            }

            if (char.IsAsciiDigit(c) || c == '.')
            {
                var literal = ConsumeNumericLiteral(expr, i);
                if (literal.Error is not null)
                {
                    error = literal.Error;
                    return false;
                }

                i = literal.NextIndex;
                continue;
            }

            if (char.IsAsciiLetter(c))
            {
                var identifier = ConsumeIdentifier(expr, bandCount, i);
                if (identifier.Error is not null || identifier.Kind == IdentifierKind.Invalid)
                {
                    error = identifier.Error ?? "'expression' contains a disallowed identifier";
                    return false;
                }

                i = identifier.NextIndex;
                referencedAny |= identifier.Kind == IdentifierKind.BandVariable;
                continue;
            }

            error = $"'expression' contains a disallowed character '{c}'";
            return false;
        }

        if (parenDepth != 0)
        {
            error = "'expression' contains an unclosed '('";
            return false;
        }

        if (!referencedAny)
        {
            error = "'expression' must reference at least one source band variable (A, B, …)";
            return false;
        }

        return true;
    }

    private enum IdentifierKind
    {
        Invalid,
        Function,
        BandVariable,
    }

    private readonly record struct LiteralScan(int NextIndex, string? Error);

    private readonly record struct IdentifierScan(IdentifierKind Kind, int NextIndex, string? Error);

    private static LiteralScan ConsumeNumericLiteral(string expr, int start)
    {
        var index = start;
        while (index < expr.Length && (char.IsAsciiDigit(expr[index]) || expr[index] == '.'))
        {
            index++;
        }

        if (index < expr.Length && (expr[index] == 'e' || expr[index] == 'E'))
        {
            var exponentStart = index;
            index++;
            if (index < expr.Length && (expr[index] == '+' || expr[index] == '-'))
            {
                index++;
            }

            if (index >= expr.Length || !char.IsAsciiDigit(expr[index]))
            {
                return new(index, $"'expression' contains an incomplete numeric exponent near position {exponentStart}");
            }

            while (index < expr.Length && char.IsAsciiDigit(expr[index]))
            {
                index++;
            }
        }

        return new(index, null);
    }

    private static IdentifierScan ConsumeIdentifier(string expr, int bandCount, int start)
    {
        var index = start;
        while (index < expr.Length && (char.IsAsciiLetterOrDigit(expr[index]) || expr[index] == '_'))
        {
            index++;
        }

        var identifier = expr[start..index];
        if (identifier.Length == 1 && identifier[0] is >= 'A' and <= 'Z')
        {
            return identifier[0] - 'A' >= bandCount
                ? new(IdentifierKind.Invalid, index, $"'expression' references band variable '{identifier}' but only {bandCount} source raster(s) were supplied")
                : new(IdentifierKind.BandVariable, index, null);
        }

        return AllowedFunctions.Contains(identifier)
            ? new(IdentifierKind.Function, index, null)
            : new(IdentifierKind.Invalid, index, $"'expression' contains a disallowed identifier '{identifier}'");
    }

    private static bool IsAllowedSymbol(char c) => c switch
    {
        '+' or '-' or '*' or '/' or '%' or '(' or ')' or ',' or '.' => true,
        '<' or '>' or '=' or '!' or '&' or '|' or '^' or '~' => true,
        _ => false,
    };
}
