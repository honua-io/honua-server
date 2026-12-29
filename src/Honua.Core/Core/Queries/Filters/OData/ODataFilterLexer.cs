// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Honua.Core.Queries.Filters.OData;

internal sealed class ODataFilterLexer
{
    private static readonly FrozenDictionary<string, ODataFilterTokenType> Keywords =
        new Dictionary<string, ODataFilterTokenType>(StringComparer.OrdinalIgnoreCase)
        {
            ["and"] = ODataFilterTokenType.And,
            ["or"] = ODataFilterTokenType.Or,
            ["not"] = ODataFilterTokenType.Not,
            ["eq"] = ODataFilterTokenType.Eq,
            ["ne"] = ODataFilterTokenType.Ne,
            ["gt"] = ODataFilterTokenType.Gt,
            ["ge"] = ODataFilterTokenType.Ge,
            ["lt"] = ODataFilterTokenType.Lt,
            ["le"] = ODataFilterTokenType.Le,
            ["in"] = ODataFilterTokenType.In,
            ["add"] = ODataFilterTokenType.Add,
            ["sub"] = ODataFilterTokenType.Sub,
            ["mul"] = ODataFilterTokenType.Mul,
            ["div"] = ODataFilterTokenType.Div,
            ["divby"] = ODataFilterTokenType.DivBy,
            ["mod"] = ODataFilterTokenType.Mod,
            ["true"] = ODataFilterTokenType.BooleanLiteral,
            ["false"] = ODataFilterTokenType.BooleanLiteral,
            ["null"] = ODataFilterTokenType.NullLiteral,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly string _input;
    private int _position;

    public ODataFilterLexer(string input)
    {
        _input = input ?? string.Empty;
    }

    public IReadOnlyList<ODataFilterToken> Tokenize()
    {
        var tokens = new List<ODataFilterToken>();

        while (!IsAtEnd())
        {
            var c = Current();

            if (char.IsWhiteSpace(c))
            {
                _position++;
                continue;
            }

            if (c == '(')
            {
                tokens.Add(new ODataFilterToken(ODataFilterTokenType.LeftParen, "(", _position++));
                continue;
            }

            if (c == ')')
            {
                tokens.Add(new ODataFilterToken(ODataFilterTokenType.RightParen, ")", _position++));
                continue;
            }

            if (c == ',')
            {
                tokens.Add(new ODataFilterToken(ODataFilterTokenType.Comma, ",", _position++));
                continue;
            }

            if (c == '\'')
            {
                tokens.Add(ReadStringLiteral());
                continue;
            }

            if (char.IsDigit(c))
            {
                if (TryReadIsoDateLiteral(out var dateToken))
                {
                    tokens.Add(dateToken);
                    continue;
                }

                tokens.Add(ReadNumberLiteral());
                continue;
            }

            if (IsNumberStart(c))
            {
                if (c == '-' && IsOperatorContext(tokens))
                {
                    tokens.Add(new ODataFilterToken(ODataFilterTokenType.Minus, "-", _position++));
                    continue;
                }

                tokens.Add(ReadNumberLiteral());
                continue;
            }

            if (c == '-')
            {
                tokens.Add(new ODataFilterToken(ODataFilterTokenType.Minus, "-", _position++));
                continue;
            }

            if (Rune.TryGetRuneAt(_input, _position, out var rune) && IsIdentifierStart(rune))
            {
                tokens.Add(ReadIdentifierOrKeyword());
                continue;
            }

            throw new ODataFilterParseException($"Unexpected character '{c}'", _position);
        }

        tokens.Add(new ODataFilterToken(ODataFilterTokenType.EndOfInput, string.Empty, _position));
        return tokens;
    }

    private ODataFilterToken ReadStringLiteral()
    {
        var start = _position;
        _position++; // skip opening quote
        var builder = new StringBuilder();

        while (!IsAtEnd())
        {
            var c = Current();
            _position++;

            if (c == '\'')
            {
                if (!IsAtEnd() && Current() == '\'')
                {
                    builder.Append('\'');
                    _position++;
                    EnsureQuotedLiteralLength(builder, start);
                    continue;
                }

                return new ODataFilterToken(ODataFilterTokenType.StringLiteral, builder.ToString(), start);
            }

            builder.Append(c);
            EnsureQuotedLiteralLength(builder, start);
        }

        throw new ODataFilterParseException("Unclosed string literal", start);
    }

    // Outer bound for every quoted token, checked while it is read. Typed literals such as
    // geography'...' share this token and are allowed up to the geometry text limit; the
    // parser applies the tighter string-literal limit once a token is known to be text.
    private static void EnsureQuotedLiteralLength(StringBuilder builder, int start)
    {
        if (builder.Length > FilterParserGuard.MaxGeometryTextBytes)
        {
            throw new ODataFilterParseException(
                $"Quoted literal exceeds the maximum length of {FilterParserGuard.MaxGeometryTextBytes} characters.",
                start);
        }
    }

    private ODataFilterToken ReadNumberLiteral()
    {
        var start = _position;
        var hasDecimal = false;
        var hasExponent = false;

        if (Current() is '+' or '-')
        {
            _position++;
        }

        while (!IsAtEnd())
        {
            var c = Current();

            if (char.IsDigit(c))
            {
                _position++;
                continue;
            }

            if (c == '.' && !hasDecimal && !hasExponent)
            {
                hasDecimal = true;
                _position++;
                continue;
            }

            if ((c == 'e' || c == 'E') && !hasExponent)
            {
                hasExponent = true;
                _position++;
                if (!IsAtEnd() && (Current() == '+' || Current() == '-'))
                {
                    _position++;
                }
                continue;
            }

            break;
        }

        var value = _input[start.._position];
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new ODataFilterParseException($"Invalid numeric literal '{value}'", start);
        }

        // `1e999` parses successfully into +Infinity under NumberStyles.Float; reject it
        // so out-of-range exponents do not flow through comparison operators as a weird
        // "always greater-than" marker.
        if (!double.IsFinite(parsed))
        {
            throw new ODataFilterParseException($"Numeric literal '{value}' is not a finite number.", start);
        }

        return new ODataFilterToken(ODataFilterTokenType.NumberLiteral, value, start);
    }

    private bool TryReadIsoDateLiteral(out ODataFilterToken token)
    {
        token = default;

        if (_position + 10 > _input.Length)
        {
            return false;
        }

        if (!char.IsDigit(_input[_position]) ||
            !char.IsDigit(_input[_position + 1]) ||
            !char.IsDigit(_input[_position + 2]) ||
            !char.IsDigit(_input[_position + 3]) ||
            _input[_position + 4] != '-' ||
            !char.IsDigit(_input[_position + 5]) ||
            !char.IsDigit(_input[_position + 6]) ||
            _input[_position + 7] != '-' ||
            !char.IsDigit(_input[_position + 8]) ||
            !char.IsDigit(_input[_position + 9]))
        {
            return false;
        }

        var start = _position;
        var end = _position + 10;

        while (end < _input.Length)
        {
            var c = _input[end];
            if (char.IsWhiteSpace(c) || c == ',' || c == ')' || c == '(')
            {
                break;
            }

            end++;
        }

        var value = _input[start..end];

        // Validate the date portion (YYYY-MM-DD) is a real calendar date
        var datePart = value.Length >= 10 ? value[..10] : value;
        if (!DateOnly.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            token = default;
            return false;
        }

        _position = end;

        var type = value.Contains('T') || value.Contains('t')
            ? ODataFilterTokenType.DateTimeLiteral
            : ODataFilterTokenType.DateLiteral;

        token = new ODataFilterToken(type, value, start);
        return true;
    }

    private ODataFilterToken ReadIdentifierOrKeyword()
    {
        var start = _position;
        if (Rune.TryGetRuneAt(_input, _position, out var firstRune))
        {
            _position += firstRune.Utf16SequenceLength;
        }

        while (!IsAtEnd() && Rune.TryGetRuneAt(_input, _position, out var rune) && IsIdentifierPart(rune))
        {
            _position += rune.Utf16SequenceLength;
        }

        var span = _input.AsSpan(start, _position - start);
        FilterParserGuard.EnsureIdentifierLength(span.Length, "OData identifier");
        ValidatePropertyPathSegments(span, start);

        var keywordLookup = Keywords.GetAlternateLookup<ReadOnlySpan<char>>();
        if (keywordLookup.TryGetValue(span, out var keywordType))
        {
            var tokenValue = keywordType switch
            {
                ODataFilterTokenType.BooleanLiteral => span.Length == 4 ? "true" : "false",
                ODataFilterTokenType.NullLiteral => "null",
                _ => _input[start.._position]
            };
            return new ODataFilterToken(keywordType, tokenValue, start);
        }

        return new ODataFilterToken(ODataFilterTokenType.Identifier, _input[start.._position], start);
    }

    private bool IsAtEnd() => _position >= _input.Length;

    private char Current() => _input[_position];

    private bool IsNumberStart(char c)
    {
        if (char.IsDigit(c))
        {
            return true;
        }

        if ((c == '+' || c == '-') && _position + 1 < _input.Length && char.IsDigit(_input[_position + 1]))
        {
            return true;
        }

        return false;
    }

    private static bool IsOperatorContext(List<ODataFilterToken> tokens)
    {
        if (tokens.Count == 0)
        {
            return false;
        }

        var lastType = tokens[^1].Type;
        return lastType is ODataFilterTokenType.Identifier
            or ODataFilterTokenType.NumberLiteral
            or ODataFilterTokenType.StringLiteral
            or ODataFilterTokenType.BooleanLiteral
            or ODataFilterTokenType.RightParen;
    }

    private static void ValidatePropertyPathSegments(ReadOnlySpan<char> span, int start)
    {
        if (!span.Contains('/'))
        {
            return;
        }

        foreach (var range in span.Split('/'))
        {
            var segment = span[range];
            if (segment.IsEmpty
                || Rune.DecodeFromUtf16(segment, out var segmentStart, out _) != OperationStatus.Done
                || !IsIdentifierStart(segmentStart))
            {
                throw new ODataFilterParseException("Property paths require non-empty identifier segments", start);
            }
        }
    }

    private static bool IsIdentifierStart(Rune rune)
        => SqlIdentifier.IsIdentifierStart(rune);

    private static bool IsIdentifierPart(Rune rune)
        => SqlIdentifier.IsIdentifierPart(rune) || rune.Value is '.' or '/';
}
