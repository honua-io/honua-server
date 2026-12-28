// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Honua.Core.Queries.Filters.GeoServicesSql;

public sealed partial class GeoServicesSqlParser
{
    private sealed partial class Lexer
    {
        private readonly string _source;
        private readonly Func<string, object>? _parseNumber;
        private readonly List<Token> _tokens = [];
        private int _start;
        private int _current;

        private static readonly FrozenDictionary<string, TokenType> _keywords =
            new Dictionary<string, TokenType>(StringComparer.OrdinalIgnoreCase)
            {
                ["AND"] = TokenType.And,
                ["OR"] = TokenType.Or,
                ["NOT"] = TokenType.Not,
                ["LIKE"] = TokenType.Like,
                ["IN"] = TokenType.In,
                ["BETWEEN"] = TokenType.Between,
                ["IS"] = TokenType.Is,
                ["NULL"] = TokenType.Null,
                ["TRUE"] = TokenType.True,
                ["FALSE"] = TokenType.False,
                ["DATE"] = TokenType.Date,
                ["TIME"] = TokenType.Time,
                ["TIMESTAMP"] = TokenType.Timestamp,
                ["CURRENT_DATE"] = TokenType.CurrentDate,
                ["CURRENT_TIMESTAMP"] = TokenType.CurrentTimestamp,
                ["CURRENT_TIME"] = TokenType.CurrentTime,
                ["INTERVAL"] = TokenType.Interval,
                ["CASE"] = TokenType.Case,
                ["WHEN"] = TokenType.When,
                ["THEN"] = TokenType.Then,
                ["ELSE"] = TokenType.Else,
                ["END"] = TokenType.End
            }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        public Lexer(string source, Func<string, object>? parseNumber)
        {
            _source = source ?? string.Empty;
            _parseNumber = parseNumber;
        }

        public List<Token> Tokenize()
        {
            while (!IsAtEnd())
            {
                _start = _current;
                ScanToken();
            }

            _tokens.Add(new Token(TokenType.EndOfFile, string.Empty, null, _current));
            return _tokens;
        }

        private void ScanToken()
        {
            var c = Advance();
            switch (c)
            {
                case '(':
                    AddToken(TokenType.LeftParen);
                    return;
                case ')':
                    AddToken(TokenType.RightParen);
                    return;
                case ',':
                    AddToken(TokenType.Comma);
                    return;
                case '.':
                    if (IsDigit(Peek()))
                    {
                        ScanNumber(startedWithDot: true);
                        return;
                    }
                    AddToken(TokenType.Dot);
                    return;
                case '+':
                    AddToken(TokenType.Plus);
                    return;
                case '-':
                    AddToken(TokenType.Minus);
                    return;
                case '*':
                    AddToken(TokenType.Star);
                    return;
                case '/':
                    AddToken(TokenType.Slash);
                    return;
                case '%':
                    AddToken(TokenType.Percent);
                    return;
                case '|':
                    if (Match('|'))
                    {
                        AddToken(TokenType.Concat);
                        return;
                    }
                    throw new ArgumentException("Unexpected '|'.");
                case '=':
                    AddToken(TokenType.Equal);
                    return;
                case '<':
                    AddToken(Match('=') ? TokenType.LessEqual : Match('>') ? TokenType.NotEqual : TokenType.Less);
                    return;
                case '>':
                    AddToken(Match('=') ? TokenType.GreaterEqual : TokenType.Greater);
                    return;
                case '!':
                    if (Match('='))
                    {
                        AddToken(TokenType.NotEqual);
                        return;
                    }
                    throw new ArgumentException("Unexpected '!'.");
                case '\'':
                    ScanString();
                    return;
                case '"':
                    ScanQuotedIdentifier();
                    return;
                case '[':
                    ScanBracketIdentifier();
                    return;
                case '#':
                    ScanDateLiteral();
                    return;
                default:
                    if (IsWhitespace(c))
                    {
                        return;
                    }

                    if (IsDigit(c))
                    {
                        ScanNumber(startedWithDot: false);
                        return;
                    }

                    if (c is 'N' or 'n' && Peek() == '\'')
                    {
                        Advance();
                        ScanString();
                        return;
                    }

                    var startWidth = IdentifierStartRuneWidth(_start);
                    if (startWidth > 0)
                    {
                        _current = _start + startWidth;
                        ScanIdentifier();
                        return;
                    }

                    throw new ArgumentException($"Unexpected character '{c}'.");
            }
        }

        private void ScanIdentifier()
        {
            int width;
            while ((width = IdentifierPartRuneWidth(_current)) > 0)
            {
                _current += width;
            }

            var text = _source[_start.._current];
            if (_keywords.TryGetValue(text, out var type))
            {
                AddToken(type, text);
                return;
            }

            FilterParserGuard.EnsureIdentifierLength(text.Length, "GeoServicesSQL identifier");
            AddToken(TokenType.Identifier, text);
        }

        private void ScanQuotedIdentifier()
        {
            while (!IsAtEnd() && Peek() != '"')
            {
                Advance();
            }

            if (IsAtEnd())
            {
                throw new ArgumentException("Unterminated quoted identifier.");
            }

            Advance(); // closing quote
            var value = _source[(_start + 1)..(_current - 1)];
            FilterParserGuard.EnsureIdentifierLength(value.Length, "GeoServicesSQL quoted identifier");
            AddToken(TokenType.Identifier, value);
        }

        private void ScanBracketIdentifier()
        {
            while (!IsAtEnd() && Peek() != ']')
            {
                Advance();
            }

            if (IsAtEnd())
            {
                throw new ArgumentException("Unterminated bracket identifier.");
            }

            Advance(); // closing bracket
            var value = _source[(_start + 1)..(_current - 1)];
            FilterParserGuard.EnsureIdentifierLength(value.Length, "GeoServicesSQL bracket identifier");
            AddToken(TokenType.Identifier, value);
        }

        private void ScanString()
        {
            var builder = new StringBuilder();

            while (!IsAtEnd())
            {
                if (Peek() == '\'')
                {
                    Advance();
                    if (Peek() != '\'')
                    {
                        AddToken(TokenType.String, builder.ToString());
                        return;
                    }
                }

                // Bound every decoded character, escaped quotes included, so a single-quoted
                // payload cannot grow past the literal cap before the closing quote arrives.
                FilterParserGuard.EnsureStringLiteralLength(builder.Length + 1, "GeoServicesSQL string literal");
                builder.Append(Advance());
            }

            throw new ArgumentException("Unterminated string literal.");
        }

        private void ScanDateLiteral()
        {
            while (!IsAtEnd() && Peek() != '#')
            {
                FilterParserGuard.EnsureStringLiteralLength(_current - _start, "GeoServicesSQL date literal");
                Advance();
            }

            if (IsAtEnd())
            {
                throw new ArgumentException("Unterminated date literal.");
            }

            Advance(); // closing #
            var value = _source[(_start + 1)..(_current - 1)];
            AddToken(TokenType.DateLiteral, value);
        }

        private void ScanNumber(bool startedWithDot)
        {
            while (IsDigit(Peek()))
            {
                Advance();
            }

            if (!startedWithDot && Peek() == '.' && IsDigit(PeekNext()))
            {
                Advance();
                while (IsDigit(Peek()))
                {
                    Advance();
                }
            }

            if (Peek() is 'e' or 'E')
            {
                var next = PeekNext();
                if (IsDigit(next) || next is '+' or '-')
                {
                    Advance();
                    if (next is '+' or '-')
                    {
                        Advance();
                    }

                    while (IsDigit(Peek()))
                    {
                        Advance();
                    }
                }
            }

            var text = _source[_start.._current];
            if (TryAddIntegerToken(text))
            {
                return;
            }

            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue))
            {
                // Reject exponent overflow (parses into ±Infinity) and "NaN"/"Infinity"
                // literals that NumberStyles.Float accepts by default.
                if (!double.IsFinite(doubleValue))
                {
                    throw new ArgumentException($"Numeric literal '{text}' is not a finite number.");
                }
                AddToken(TokenType.Number, _parseNumber?.Invoke(text) ?? doubleValue);
                return;
            }

            throw new ArgumentException($"Invalid numeric literal '{text}'.");
        }
    }
}
