// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

using System.Text;

namespace Honua.Core.Queries.Filters.GeoServicesSql;

public sealed partial class GeoServicesSqlParser
{
    private void EnsureSqlBooleanExpression(FilterExpression expression, string context)
    {
        if (!FilterPredicateValidation.IsGeoServicesSqlBooleanExpression(expression))
        {
            throw Error($"{context} requires a boolean expression.");
        }
    }

    private const decimal MinInt64Magnitude = 9223372036854775808m;

    private FilterExpression ParseUnary()
        => ParseWithDepth(() =>
        {
            if (Match(TokenType.Minus))
            {
                if (Check(TokenType.Number) && Current().Literal is decimal decimalValue && decimalValue == MinInt64Magnitude)
                {
                    Advance();
                    return new Literal(long.MinValue, LiteralType.Number);
                }

                return new UnaryExpression(UnaryOperator.Negate, ParseUnary());
            }

            if (Match(TokenType.Plus))
            {
                return ParseUnary();
            }

            return ParsePrimary();
        });

    private FilterExpression ParsePrimary()
    {
        if (Match(TokenType.LeftParen))
        {
            var expression = ParseExpression();
            Consume(TokenType.RightParen, "Expected ')' after expression.");
            return expression;
        }

        if (Match(TokenType.Case))
        {
            return ParseCaseExpression();
        }

        if (Match(TokenType.Number))
        {
            return new Literal(Previous().Literal, LiteralType.Number);
        }

        if (Match(TokenType.String))
        {
            return new Literal(Previous().Literal, LiteralType.Text);
        }

        if (Match(TokenType.Null))
        {
            return new Literal(null, LiteralType.Null);
        }

        if (Match(TokenType.True))
        {
            return new Literal(true, LiteralType.Boolean);
        }

        if (Match(TokenType.False))
        {
            return new Literal(false, LiteralType.Boolean);
        }

        if (Match(TokenType.Interval))
        {
            var value = Match(TokenType.String)
                ? new Literal(Previous().Literal, LiteralType.Text)
                : Match(TokenType.Number)
                    ? new Literal(Previous().Literal, LiteralType.Number)
                    : throw Error("Expected an interval value after INTERVAL.");
            var unit = Consume(TokenType.Identifier, "Expected an interval unit after the interval value.").Lexeme;
            if (!_intervalUnits.Contains(unit))
            {
                throw Error($"Unsupported INTERVAL unit '{unit}'.");
            }

            return new FunctionCall("INTERVAL", [value, new Literal(unit.ToUpperInvariant(), LiteralType.Text)]);
        }

        if (Match(TokenType.DateLiteral))
        {
            return CreateDateLiteral(Previous().Literal?.ToString());
        }

        if (Match(TokenType.Date))
        {
            if (Check(TokenType.String))
            {
                var value = Consume(TokenType.String, "Expected date literal string after DATE.").Literal?.ToString();
                return CreateDateLiteral(value, dateOnly: true);
            }

            return ParseIdentifierOrFunction(Previous().Lexeme);
        }

        if (Match(TokenType.Timestamp))
        {
            if (Check(TokenType.String))
            {
                var value = Consume(TokenType.String, "Expected timestamp literal string after TIMESTAMP.").Literal?.ToString();
                return CreateDateLiteral(value, dateOnly: false, explicitTimestampKeyword: true);
            }

            return ParseIdentifierOrFunction(Previous().Lexeme);
        }

        if (Match(TokenType.CurrentDate))
        {
            return new FunctionCall("CURRENT_DATE", Array.Empty<FilterExpression>());
        }

        if (Match(TokenType.CurrentTimestamp))
        {
            return new FunctionCall("CURRENT_TIMESTAMP", Array.Empty<FilterExpression>());
        }

        if (Match(TokenType.CurrentTime))
        {
            return new FunctionCall("CURRENT_TIME", Array.Empty<FilterExpression>());
        }

        if (Match(TokenType.Identifier))
        {
            return ParseIdentifierOrFunction(Previous().Lexeme);
        }

        throw Error("Expected expression.");
    }

    private FilterExpression ParseIdentifierOrFunction(string identifier)
    {
        if (Match(TokenType.LeftParen))
        {
            // GSR / SQL-92 standard functions accept keyword-delimited argument
            // syntax (e.g. CAST(x AS INTEGER), EXTRACT(YEAR FROM d)) rather than the
            // comma-delimited form. These are translated into the canonical FunctionCall
            // shape the shared SQL translator already understands, so no client SQL is
            // interpolated into a query string.
            if (IsKeyword(identifier, "CAST"))
            {
                return ParseCastFunction();
            }

            if (IsKeyword(identifier, "EXTRACT"))
            {
                return ParseExtractFunction();
            }

            if (IsKeyword(identifier, "SUBSTRING") && LooksLikeSqlStandardSubstring())
            {
                return ParseSqlStandardSubstring();
            }

            if (IsKeyword(identifier, "POSITION") && LooksLikeSqlStandardPosition())
            {
                return ParseSqlStandardPosition();
            }

            // Enforce a function-name allowlist so unknown identifiers are rejected at parse
            // time before any AST node is created. This provides defense-in-depth: even if
            // a future provider's ISqlFilterTranslator omits its own allowlist check, the
            // unknown function will never reach it.
            if (!_allowedFunctions.Contains(identifier))
            {
                throw new ArgumentException($"Unknown or unsupported function: '{identifier}'.");
            }

            var args = new List<FilterExpression>();
            if (!Check(TokenType.RightParen))
            {
                do
                {
                    args.Add(ParseExpression());
                    FilterParserGuard.EnsureInListSize(args.Count, "GeoServicesSQL function argument");
                }
                while (Match(TokenType.Comma));
            }

            Consume(TokenType.RightParen, "Expected ')' after function arguments.");
            return new FunctionCall(identifier, args);
        }

        if (Match(TokenType.Dot))
        {
            var builder = new StringBuilder(identifier);
            do
            {
                var next = ConsumeIdentifier("Expected identifier after '.'.");
                FilterParserGuard.EnsureIdentifierLength(builder.Length + 1 + next.Length, "GeoServicesSQL identifier");
                builder.Append('.').Append(next);
            }
            while (Match(TokenType.Dot));

            identifier = builder.ToString();
        }

        return new PropertyReference(identifier);
    }

    // CAST(value AS type) -> FunctionCall("CAST", [value, Literal(type)]) which the shared
    // SQL translator maps to a parameter-safe `(value)::type` cast over an allowlisted type set.
    private FunctionCall ParseCastFunction()
    {
        var value = ParseExpression();
        ConsumeKeyword("AS", "Expected 'AS' in CAST expression.");
        var typeName = ParseTypeName();
        Consume(TokenType.RightParen, "Expected ')' after CAST type.");
        return new FunctionCall("CAST", new FilterExpression[] { value, new Literal(typeName, LiteralType.Text) });
    }

    // EXTRACT(field FROM source) -> FunctionCall("<FIELD>", [source]). Only the ANSI date/time
    // fields the translator already supports as EXTRACT(... FROM ...) are accepted; anything
    // else is rejected so unknown fields never reach the SQL layer.
    private FunctionCall ParseExtractFunction()
    {
        var field = ConsumeIdentifier("Expected a date/time field in EXTRACT expression.")
            .ToUpperInvariant();

        var isCanonical = _extractFields.Contains(field);
        var isExtended = _extendedExtractFields.Contains(field);
        if (!isCanonical && !isExtended)
        {
            throw Error(
                $"Unsupported EXTRACT field '{field}'. Supported fields: "
                + $"{string.Join(", ", _extractFields.Concat(_extendedExtractFields))}.");
        }

        ConsumeKeyword("FROM", "Expected 'FROM' in EXTRACT expression.");
        var source = ParseExpression();
        Consume(TokenType.RightParen, "Expected ')' after EXTRACT source.");

        // Canonical fields reuse the existing single-arg date/time functions (YEAR(x), ...);
        // extended fields carry an EXTRACT_ prefix the translator maps to EXTRACT(field FROM x).
        var functionName = isCanonical ? field : $"EXTRACT_{field}";
        return new FunctionCall(functionName, new[] { source });
    }

    // SUBSTRING(value FROM start [FOR length]) -> FunctionCall("SUBSTRING", [value, start (, length)])
    // matching the comma-delimited form the translator already supports.
    private FunctionCall ParseSqlStandardSubstring()
    {
        var value = ParseExpression();
        ConsumeKeyword("FROM", "Expected 'FROM' in SUBSTRING expression.");
        var start = ParseExpression();

        var args = new List<FilterExpression> { value, start };
        if (TryMatchKeyword("FOR"))
        {
            args.Add(ParseExpression());
        }

        Consume(TokenType.RightParen, "Expected ')' after SUBSTRING arguments.");
        return new FunctionCall("SUBSTRING", args);
    }

    // POSITION(substring IN value) -> FunctionCall("POSITION", [substring, value]) which the
    // translator already emits as POSITION(a IN b).
    private FunctionCall ParseSqlStandardPosition()
    {
        var needle = ParseAdditive();
        Consume(TokenType.In, "Expected 'IN' in POSITION expression.");
        var haystack = ParseExpression();
        Consume(TokenType.RightParen, "Expected ')' after POSITION arguments.");
        return new FunctionCall("POSITION", new[] { needle, haystack });
    }

    // SUBSTRING uses the SQL-standard form only when the keyword `FROM` appears before any comma.
    private bool LooksLikeSqlStandardSubstring()
        => ContainsKeywordBeforeComma("FROM");

    // POSITION uses the SQL-standard form only when the `IN` keyword appears before any comma.
    private bool LooksLikeSqlStandardPosition()
    {
        var depth = 0;
        for (var index = _current; index < _tokens.Count; index++)
        {
            var token = _tokens[index];
            switch (token.Type)
            {
                case TokenType.LeftParen:
                    depth++;
                    break;
                case TokenType.RightParen:
                    if (depth == 0)
                    {
                        return false;
                    }

                    depth--;
                    break;
                case TokenType.Comma when depth == 0:
                    return false;
                case TokenType.In when depth == 0:
                    return true;
                case TokenType.EndOfFile:
                    return false;
            }
        }

        return false;
    }

    private bool ContainsKeywordBeforeComma(string keyword)
    {
        var depth = 0;
        for (var index = _current; index < _tokens.Count; index++)
        {
            var token = _tokens[index];
            switch (token.Type)
            {
                case TokenType.LeftParen:
                    depth++;
                    break;
                case TokenType.RightParen:
                    if (depth == 0)
                    {
                        return false;
                    }

                    depth--;
                    break;
                case TokenType.Comma when depth == 0:
                    return false;
                case TokenType.Identifier when depth == 0
                    && string.Equals(token.Lexeme, keyword, StringComparison.OrdinalIgnoreCase):
                    return true;
                case TokenType.EndOfFile:
                    return false;
            }
        }

        return false;
    }

    private string ParseTypeName()
    {
        var name = ConsumeIdentifier("Expected a type name.");

        // Support two-word ANSI types (e.g. DOUBLE PRECISION) that the translator accepts.
        if (Check(TokenType.Identifier))
        {
            name = $"{name} {Advance().Lexeme}";
        }

        // Accept an optional length/precision argument list, e.g. VARCHAR(20),
        // CHAR(8), DECIMAL(10, 2). The arguments must be plain non-negative
        // integer literals (Number tokens that lexed to a long), so nothing other
        // than digits can ever reach the SQL layer. The arguments are appended to
        // the type-name string so the translator can re-emit a parameter-safe
        // cast such as `(value)::VARCHAR(20)`.
        if (Match(TokenType.LeftParen))
        {
            var first = ConsumeTypeArgument();
            if (Match(TokenType.Comma))
            {
                var second = ConsumeTypeArgument();
                Consume(TokenType.RightParen, "Expected ')' after CAST type arguments.");
                name = $"{name}({first},{second})";
            }
            else
            {
                Consume(TokenType.RightParen, "Expected ')' after CAST type argument.");
                name = $"{name}({first})";
            }
        }

        FilterParserGuard.EnsureIdentifierLength(name.Length, "GeoServicesSQL CAST type");
        return name;
    }

    // A CAST type length/precision argument must be a non-negative integer literal.
    private long ConsumeTypeArgument()
    {
        var token = Consume(TokenType.Number, "Expected an integer length/precision in CAST type.");
        if (token.Literal is not long value || value < 0)
        {
            throw Error("CAST type length/precision must be a non-negative integer.");
        }

        return value;
    }
}
