// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;

namespace Honua.Core.Queries.Filters.GeoServicesSql;

public sealed partial class GeoServicesSqlParser
{
    private sealed partial class Lexer
    {
        private bool TryAddIntegerToken(string text)
        {
            if (text.Contains('.') || text.Contains('e', StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
            {
                AddToken(TokenType.Number, longValue);
                return true;
            }

            // Preserve exact whole numbers outside Int64 range so comparisons against bigint do not round to double.
            if (_parseNumber is null
                && decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decimalValue))
            {
                AddToken(TokenType.Number, decimalValue);
                return true;
            }

            return false;
        }

        private char Advance() => _source[_current++];

        private bool Match(char expected)
        {
            if (IsAtEnd() || _source[_current] != expected)
            {
                return false;
            }

            _current++;
            return true;
        }

        private char Peek() => IsAtEnd() ? '\0' : _source[_current];

        private char PeekNext() => _current + 1 >= _source.Length ? '\0' : _source[_current + 1];

        private bool IsAtEnd() => _current >= _source.Length;

        private static bool IsWhitespace(char c) => c is ' ' or '\r' or '\t' or '\n';

        private static bool IsDigit(char c) => c is >= '0' and <= '9';

        // Bare identifiers accept letters of any script, as CQL2 does, so a column such as
        // 名前 or länge_straße can be named without quotes. Judged per Unicode scalar, so a
        // supplementary-plane letter (a surrogate pair) is one identifier character, exactly
        // as SqlIdentifier.IsUnicodeIdentifier judges the column name.
        // Returns the UTF-16 width of the accepted scalar at index, or 0 when none is accepted.
        private int IdentifierStartRuneWidth(int index)
        {
            if (index >= _source.Length)
            {
                return 0;
            }

            var c = _source[index];
            if (c <= 0x7F)
            {
                return c == '_' || char.IsAsciiLetter(c) ? 1 : 0;
            }

            return Rune.DecodeFromUtf16(_source.AsSpan(index), out var rune, out var consumed) == OperationStatus.Done &&
                SqlIdentifier.IsIdentifierStart(rune)
                ? consumed
                : 0;
        }

        private int IdentifierPartRuneWidth(int index)
        {
            if (index >= _source.Length)
            {
                return 0;
            }

            var c = _source[index];
            if (c <= 0x7F)
            {
                return c == '_' || char.IsAsciiLetterOrDigit(c) ? 1 : 0;
            }

            return Rune.DecodeFromUtf16(_source.AsSpan(index), out var rune, out var consumed) == OperationStatus.Done &&
                SqlIdentifier.IsIdentifierPart(rune)
                ? consumed
                : 0;
        }

        private void AddToken(TokenType type) => AddToken(type, null);

        private void AddToken(TokenType type, object? literal)
        {
            // Identifier readers consume Lexeme, so use the decoded name from
            // the lexer instead of retaining SQL quote/bracket delimiters.
            var text = type == TokenType.Identifier && literal is string identifier
                ? identifier
                : _source[_start.._current];
            _tokens.Add(new Token(type, text, literal, _start));
        }
    }
}
