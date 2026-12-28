// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;

namespace Honua.Core.Queries.Filters.GeoServicesSql;

public sealed partial class GeoServicesSqlParser
{
    private readonly List<Token> _tokens = [];
    private int _current;
    private int _expressionDepth;

    // ANSI date/time fields the shared SQL translator already exposes as single-argument
    // functions (EXTRACT(YEAR FROM d) -> YEAR(d), etc.). Restricting to this allowlist keeps
    // unknown EXTRACT fields from ever reaching the SQL layer.
    //
    // The first group are the canonical ANSI fields mapped 1:1 to existing single-argument
    // functions (YEAR(d), MONTH(d), ...). The second group are additional Postgres-supported
    // fields that have no equivalent single-arg function, so they are emitted as a
    // distinct EXTRACT_<FIELD> FunctionCall the translator re-emits as EXTRACT(<FIELD> FROM x).
    // Every entry here is a fixed SQL keyword chosen by the parser, never user text, so the
    // field token can be interpolated by the translator while operands stay parameterized.
    private static readonly FrozenSet<string> _extractFields = new[]
    {
        "YEAR",
        "MONTH",
        "DAY",
        "HOUR",
        "MINUTE",
        "SECOND"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Additional EXTRACT fields (beyond YEAR..SECOND) that Postgres supports and that we accept.
    // Each is emitted as FunctionCall("EXTRACT_<FIELD>", [source]); the translator owns the
    // (allowlisted) field -> SQL mapping.
    private static readonly FrozenSet<string> _extendedExtractFields = new[]
    {
        "DOW",
        "DOY",
        "QUARTER",
        "WEEK",
        "EPOCH"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> _intervalUnits = new[]
    {
        "YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Allowlist of function names accepted by ParseIdentifierOrFunction for arbitrary
    // call-syntax (i.e. not already handled as a dedicated keyword: CAST, EXTRACT,
    // SUBSTRING, POSITION). Only names that every active ISqlFilterTranslator understands
    // are listed here so that an unknown function name is rejected at parse time rather than
    // silently producing an AST node that a future provider might execute without vetting.
    // CURRENT_DATE / CURRENT_TIMESTAMP / CURRENT_TIME are handled as dedicated keywords
    // (TokenType) and do not reach this path.
    private static readonly FrozenSet<string> _allowedFunctions = new[]
    {
        // String functions
        "UPPER", "LOWER", "TRIM", "LTRIM", "RTRIM", "LENGTH", "LEN",
        "CHAR_LENGTH", "CHARACTER_LENGTH",
        "CONCAT", "REPLACE", "LEFT", "RIGHT",
        "CONTAINS", "STARTSWITH", "ENDSWITH",
        // SUBSTRING and POSITION are handled via dedicated SQL-standard keyword forms above,
        // but GSR clients also emit the comma-delimited form SUBSTRING(field, start, len)
        // and POSITION(needle IN haystack) — the comma form doesn't match the keyword-path
        // guard so it falls through here.  Both are safe, well-understood string functions.
        "SUBSTRING", "POSITION",
        // CQL2 case-insensitive / accent-insensitive comparison functions. The FeatureServer
        // where parameter accepts CQL2-Text, so CASEI(...) / ACCENTI(...) reach this parser as
        // generic function calls; every ISqlFilterTranslator understands them (e.g. Postgres
        // maps CASEI -> LOWER and ACCENTI -> UNACCENT(LOWER(...))).
        "CASEI", "ACCENTI",
        // Null / conditional
        "COALESCE", "NULLIF", "IIF",
        // Numeric / math
        "ABS", "CEILING", "FLOOR", "ROUND", "SIGN",
        "POWER", "SQRT", "LOG", "EXP", "MOD",
        // Date / time helpers (single-arg forms; multi-arg EXTRACT handled separately)
        "YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND",
        // Spatial predicates
        "ST_CONTAINS", "ST_WITHIN", "ST_INTERSECTS", "ST_DISJOINT",
        "ST_TOUCHES", "ST_CROSSES", "ST_OVERLAPS", "ST_EQUALS",
        "ST_DISTANCE", "ST_LENGTH", "ST_AREA", "ST_X", "ST_Y",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public FilterExpression Parse(string whereClause) => Parse(whereClause, null);

    public FilterExpression Parse(string whereClause, Func<string, object>? parseNumber)
    {
        if (string.IsNullOrWhiteSpace(whereClause))
        {
            throw new ArgumentException("WHERE clause is empty.");
        }

        FilterParserGuard.EnsureFilterTextLength(whereClause);

        _tokens.Clear();
        _tokens.AddRange(new Lexer(whereClause, parseNumber).Tokenize());
        _current = 0;
        _expressionDepth = 0;

        var expression = ParseExpression();
        Consume(TokenType.EndOfFile, "Unexpected trailing tokens.");
        EnsureSqlBooleanExpression(expression, "WHERE clause");
        FilterParserGuard.EnsureExpressionTree(expression);
        return expression;
    }

    private FilterExpression ParseExpression() => ParseOr();

    private FilterExpression ParseOr()
    {
        var expression = ParseAnd();
        var operands = 1;
        while (Match(TokenType.Or))
        {
            EnsureSqlBooleanExpression(expression, "OR");
            FilterParserGuard.EnsureLogicalOperandCount(++operands);
            var right = ParseAnd();
            EnsureSqlBooleanExpression(right, "OR");
            expression = new BinaryExpression(expression, BinaryOperator.Or, right);
        }

        return expression;
    }

    private FilterExpression ParseAnd()
    {
        var expression = ParseNot();
        var operands = 1;
        while (Match(TokenType.And))
        {
            EnsureSqlBooleanExpression(expression, "AND");
            FilterParserGuard.EnsureLogicalOperandCount(++operands);
            var right = ParseNot();
            EnsureSqlBooleanExpression(right, "AND");
            expression = new BinaryExpression(expression, BinaryOperator.And, right);
        }

        return expression;
    }

    private FilterExpression ParseNot()
        => ParseWithDepth(() =>
        {
            if (Match(TokenType.Not))
            {
                var operand = ParseNot();
                EnsureSqlBooleanExpression(operand, "NOT");
                return new UnaryExpression(UnaryOperator.Not, operand);
            }

            return ParseComparison();
        });

    private FilterExpression ParseComparison()
    {
        var left = ParseConcat();

        if (Match(TokenType.Is))
        {
            var isNot = Match(TokenType.Not);
            Consume(TokenType.Null, "Expected NULL after IS.");
            return new UnaryExpression(isNot ? UnaryOperator.IsNotNull : UnaryOperator.IsNull, left);
        }

        if (Match(TokenType.Not))
        {
            if (Match(TokenType.Like))
            {
                return ParseLikeRemainder(left, negate: true);
            }

            if (Match(TokenType.In))
            {
                return new BinaryExpression(left, BinaryOperator.NotIn, ParseInList());
            }

            if (Match(TokenType.Between))
            {
                var lower = ParseConcat();
                Consume(TokenType.And, "Expected AND in BETWEEN expression.");
                var upper = ParseConcat();
                return FilterExpressionHelpers.BuildBetweenExpression(left, lower, upper, negate: true);
            }

            throw Error("Expected LIKE, IN, or BETWEEN after NOT.");
        }

        if (Match(TokenType.Like))
        {
            return ParseLikeRemainder(left, negate: false);
        }

        if (Match(TokenType.In))
        {
            return new BinaryExpression(left, BinaryOperator.In, ParseInList());
        }

        if (Match(TokenType.Between))
        {
            var lower = ParseConcat();
            Consume(TokenType.And, "Expected AND in BETWEEN expression.");
            var upper = ParseConcat();
            return FilterExpressionHelpers.BuildBetweenExpression(left, lower, upper, negate: false);
        }

        if (Match(TokenType.Equal))
        {
            return new BinaryExpression(left, BinaryOperator.Equal, ParseConcat());
        }

        if (Match(TokenType.NotEqual))
        {
            return new BinaryExpression(left, BinaryOperator.NotEqual, ParseConcat());
        }

        if (Match(TokenType.GreaterEqual))
        {
            return new BinaryExpression(left, BinaryOperator.GreaterThanOrEqual, ParseConcat());
        }

        if (Match(TokenType.Greater))
        {
            return new BinaryExpression(left, BinaryOperator.GreaterThan, ParseConcat());
        }

        if (Match(TokenType.LessEqual))
        {
            return new BinaryExpression(left, BinaryOperator.LessThanOrEqual, ParseConcat());
        }

        if (Match(TokenType.Less))
        {
            return new BinaryExpression(left, BinaryOperator.LessThan, ParseConcat());
        }

        return left;
    }

    // Parses the right-hand side of a `[NOT] LIKE pattern [ESCAPE 'c']` predicate.
    // Without an ESCAPE clause this is the existing BinaryExpression(Like/NotLike). With one,
    // the escape character is captured as a single-character string Literal and the whole
    // predicate is emitted as FunctionCall("LIKE_ESCAPE"/"NOT_LIKE_ESCAPE", [left, pattern,
    // escape]). The escape character stays a bound parameter at translation time, so no user
    // text is interpolated into SQL.
    private FilterExpression ParseLikeRemainder(FilterExpression left, bool negate)
    {
        var pattern = ParseConcat();
        if (left is Literal { Type: not LiteralType.Text and not LiteralType.Null }
            || pattern is Literal { Type: not LiteralType.Text and not LiteralType.Null })
        {
            throw Error("LIKE requires string operands.");
        }

        if (!TryMatchKeyword("ESCAPE"))
        {
            return new BinaryExpression(left, negate ? BinaryOperator.NotLike : BinaryOperator.Like, pattern);
        }

        if (!Match(TokenType.String))
        {
            throw Error("Expected a single-character string literal after ESCAPE.");
        }

        var escapeValue = Previous().Literal as string;
        if (escapeValue is not { Length: 1 })
        {
            throw Error("ESCAPE requires a single-character string literal.");
        }

        var escapeLiteral = new Literal(escapeValue, LiteralType.Text);
        return new FunctionCall(
            negate ? "NOT_LIKE_ESCAPE" : "LIKE_ESCAPE",
            new[] { left, pattern, escapeLiteral });
    }

    // CASE WHEN <cond> THEN <result> [WHEN ...] [ELSE <result>] END  (searched CASE), and
    // CASE <operand> WHEN <value> THEN <result> ... [ELSE <result>] END (simple CASE).
    //
    // Both are desugared to a single searched-CASE shape encoded as
    // FunctionCall("CASE", [cond1, result1, cond2, result2, ..., (else)]): an even argument
    // count carries no ELSE branch, an odd count's trailing argument is the ELSE result. A
    // simple CASE rewrites each `WHEN value` into the equality predicate `<operand> = value`
    // at parse time, so the translator only ever handles the searched form and every operand
    // (including the simple-CASE selector and branch values) is parameterized as usual.
    private FilterExpression ParseCaseExpression()
        => ParseWithDepth<FilterExpression>(() =>
        {
            // A simple CASE has an operand expression between CASE and the first WHEN.
            FilterExpression? selector = null;
            if (!Check(TokenType.When))
            {
                selector = ParseExpression();
            }

            var args = new List<FilterExpression>();
            var branchCount = 0;
            while (Match(TokenType.When))
            {
                var condition = ParseExpression();
                if (selector is not null)
                {
                    // Simple CASE: `WHEN value` means `selector = value`.
                    condition = new BinaryExpression(selector, BinaryOperator.Equal, condition);
                }

                Consume(TokenType.Then, "Expected 'THEN' in CASE expression.");
                var result = ParseExpression();

                args.Add(condition);
                args.Add(result);

                branchCount++;
                FilterParserGuard.EnsureInListSize(branchCount, "GeoServicesSQL CASE branch");
            }

            if (branchCount == 0)
            {
                throw Error("CASE expression requires at least one WHEN ... THEN branch.");
            }

            if (Match(TokenType.Else))
            {
                args.Add(ParseExpression());
            }

            Consume(TokenType.End, "Expected 'END' to close CASE expression.");
            return new FunctionCall("CASE", args);
        });

    // SQL string concatenation (a || b || c). Chained operands are flattened into a single
    // CONCAT(...) FunctionCall, which the shared SQL translator already emits with each literal
    // operand bound as a parameter. Concatenation binds tighter than comparison but looser than
    // additive arithmetic, matching ANSI SQL precedence.
    private FilterExpression ParseConcat()
    {
        var expression = ParseAdditive();
        if (!Check(TokenType.Concat))
        {
            return expression;
        }

        var operands = new List<FilterExpression> { expression };
        while (Match(TokenType.Concat))
        {
            operands.Add(ParseAdditive());
            FilterParserGuard.EnsureInListSize(operands.Count, "GeoServicesSQL concatenation");
        }

        return new FunctionCall("CONCAT", operands);
    }

    private FilterExpression ParseAdditive()
    {
        var expression = ParseMultiplicative();
        while (Match(TokenType.Plus, TokenType.Minus))
        {
            var op = Previous().Type == TokenType.Plus ? BinaryOperator.Add : BinaryOperator.Subtract;
            var right = ParseMultiplicative();
            expression = new BinaryExpression(expression, op, right);
        }

        return expression;
    }

    private FilterExpression ParseMultiplicative()
    {
        var expression = ParseUnary();
        while (Match(TokenType.Star, TokenType.Slash, TokenType.Percent))
        {
            var op = Previous().Type switch
            {
                TokenType.Star => BinaryOperator.Multiply,
                TokenType.Slash => BinaryOperator.Divide,
                _ => BinaryOperator.Modulo
            };
            var right = ParseUnary();
            if (op is BinaryOperator.Divide or BinaryOperator.Modulo && FilterPredicateValidation.IsZeroNumericLiteral(right))
            {
                throw Error("Division or modulo by zero is not allowed.");
            }

            expression = new BinaryExpression(expression, op, right);
        }

        return expression;
    }
}
