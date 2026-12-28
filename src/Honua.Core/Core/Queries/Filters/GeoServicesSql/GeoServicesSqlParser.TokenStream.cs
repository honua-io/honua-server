// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Queries.Filters.GeoServicesSql;

public sealed partial class GeoServicesSqlParser
{
    private static bool IsKeyword(string identifier, string keyword)
        => string.Equals(identifier, keyword, StringComparison.OrdinalIgnoreCase);

    private void ConsumeKeyword(string keyword, string message)
    {
        if (!TryMatchKeyword(keyword))
        {
            throw Error(message);
        }
    }

    private bool TryMatchKeyword(string keyword)
    {
        if (Check(TokenType.Identifier)
            && string.Equals(Current().Lexeme, keyword, StringComparison.OrdinalIgnoreCase))
        {
            Advance();
            return true;
        }

        return false;
    }

    private string ConsumeIdentifier(string message)
    {
        if (Match(TokenType.Identifier))
        {
            return Previous().Lexeme;
        }

        if (Match(TokenType.Date) || Match(TokenType.Time) || Match(TokenType.Timestamp))
        {
            return Previous().Lexeme;
        }

        throw Error(message);
    }

    private T ParseWithDepth<T>(Func<T> parse)
    {
        _expressionDepth++;
        try
        {
            FilterParserGuard.EnsureExpressionDepth(_expressionDepth);
            return parse();
        }
        finally
        {
            _expressionDepth--;
        }
    }

    private bool Match(params TokenType[] types)
    {
        var index = 0;
        while (index < types.Length)
        {
            if (Check(types[index]))
            {
                Advance();
                return true;
            }

            index++;
        }

        return false;
    }

    private bool Check(TokenType type)
        => Current().Type == type;

    private Token Consume(TokenType type, string message)
    {
        if (Check(type))
        {
            return Advance();
        }

        throw Error(message);
    }

    private Token Advance()
    {
        if (!IsAtEnd())
        {
            _current++;
        }

        return Previous();
    }

    private bool IsAtEnd() => Current().Type == TokenType.EndOfFile;

    private Token Current() => _tokens[_current];

    private Token Previous() => _tokens[_current - 1];

    private ArgumentException Error(string message)
        => new($"{message} (position {Current().Position}).");

    private enum TokenType
    {
        LeftParen,
        RightParen,
        Comma,
        Dot,
        Plus,
        Minus,
        Star,
        Slash,
        Percent,
        Concat,
        Equal,
        NotEqual,
        Less,
        LessEqual,
        Greater,
        GreaterEqual,
        Identifier,
        Number,
        String,
        DateLiteral,
        And,
        Or,
        Not,
        Like,
        In,
        Between,
        Is,
        Null,
        True,
        False,
        Date,
        Time,
        Timestamp,
        CurrentDate,
        CurrentTimestamp,
        CurrentTime,
        Interval,
        Case,
        When,
        Then,
        Else,
        End,
        EndOfFile
    }

    private readonly record struct Token(TokenType Type, string Lexeme, object? Literal, int Position);

    private ValueList ParseInList()
    {
        Consume(TokenType.LeftParen, "Expected '(' after IN.");
        var values = new List<FilterExpression>();

        if (!Check(TokenType.RightParen))
        {
            do
            {
                values.Add(ParseAdditive());
                FilterParserGuard.EnsureInListSize(values.Count, "GeoServicesSQL");
            }
            while (Match(TokenType.Comma));
        }

        Consume(TokenType.RightParen, "Expected ')' after value list.");
        return new ValueList(values);
    }

    private static Literal CreateDateLiteral(string? value, bool? dateOnly = null, bool explicitTimestampKeyword = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Invalid temporal literal.");
        }

        if (dateOnly == true)
        {
            if (DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return new Literal(date, LiteralType.Date);
            }

            throw new ArgumentException($"Invalid DATE literal '{value}'.");
        }

        // A bare date (e.g. `yyyy-MM-dd`) is unambiguous; a date+time without an offset
        // (e.g. `yyyy-MM-ddTHH:mm:ss`) is not, so AssumeUniversal folds it to UTC below
        // instead of requiring callers to supply an explicit offset.
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp))
        {
            // Mirror the reference GSR server behaviour: bare datetime literals without a timezone
            // offset (whether in #...# or quoted form, with or without the TIMESTAMP keyword)
            // are accepted and treated as UTC. AssumeUniversal above already applied this.
            // Callers
            // that need strict timezone enforcement should apply their own validation before
            // reaching the parser.

            if (dateOnly == null && timestamp.TimeOfDay == TimeSpan.Zero)
            {
                return new Literal(DateOnly.FromDateTime(timestamp.UtcDateTime), LiteralType.Date);
            }

            return new Literal(timestamp, LiteralType.DateTime);
        }

        if (dateOnly == null &&
            DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var inferredDate))
        {
            return new Literal(inferredDate, LiteralType.Date);
        }

        throw new ArgumentException($"Invalid temporal literal '{value}'.");
    }
}
