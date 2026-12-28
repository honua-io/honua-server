// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Sql;

// Callers that interpolate a predicate must validate the finished statement before execution.
internal static class ReadOnlyDynamicSql
{
    private static readonly HashSet<string> MutatingTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "alter",
        "call",
        "copy",
        "create",
        "delete",
        "drop",
        "execute",
        "grant",
        "insert",
        "into",
        "merge",
        "revoke",
        "truncate",
        "update",
        "vacuum"
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> MutatingTokenLookup =
        MutatingTokens.GetAlternateLookup<ReadOnlySpan<char>>();

    public static void ValidateReadOnlySingleStatement(ReadOnlySpan<char> sql)
    {
        if (sql.IsWhiteSpace())
        {
            throw new ArgumentException("SQL command text is required.", nameof(sql));
        }

        var firstToken = GetFirstToken(sql);
        if (!firstToken.Equals("select", StringComparison.OrdinalIgnoreCase) &&
            !firstToken.Equals("with", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only read-only SELECT statements are eligible for dynamic execution.", nameof(sql));
        }

        var tokens = new SqlTokenizer(sql);
        for (var token = tokens.Next(); token.Kind != SqlTokenKind.End; token = tokens.Next())
        {
            if (token.Kind == SqlTokenKind.StatementSeparator)
            {
                throw new ArgumentException("SQL command text must contain exactly one statement.", nameof(sql));
            }

            if (token.Kind == SqlTokenKind.Comment)
            {
                throw new ArgumentException("SQL comments are not allowed in dynamic command text.", nameof(sql));
            }

            if (token.Kind == SqlTokenKind.Word && MutatingTokenLookup.Contains(sql.Slice(token.Start, token.Length)))
            {
                throw new ArgumentException("Mutating SQL statements are not allowed in dynamic read command text.", nameof(sql));
            }
        }
    }

    // The first word, scanning (and validating literals) only up to it.
    private static ReadOnlySpan<char> GetFirstToken(ReadOnlySpan<char> sql)
    {
        var tokens = new SqlTokenizer(sql);
        for (var token = tokens.Next(); token.Kind != SqlTokenKind.End; token = tokens.Next())
        {
            if (token.Kind == SqlTokenKind.Word)
            {
                return sql.Slice(token.Start, token.Length);
            }
        }

        throw new ArgumentException("SQL command text does not contain an executable statement.", nameof(sql));
    }

    // Tokens outside quoted literals and identifiers, as offsets into the statement, so a scan allocates nothing.
    private ref struct SqlTokenizer(ReadOnlySpan<char> sql)
    {
        private readonly ReadOnlySpan<char> _sql = sql;
        private int _index;

        public SqlToken Next()
        {
            while (_index < _sql.Length)
            {
                var current = _sql[_index];
                if (current == '\'')
                {
                    _index = IsEscapeStringPrefix(_sql, _index)
                        ? SkipEscapeQuotedLiteral(_sql, _index + 1)
                        : SkipSingleQuotedLiteral(_sql, _index + 1);
                }
                else if (current == '$')
                {
                    var afterDollar = TrySkipDollarQuotedLiteral(_sql, _index);
                    _index = afterDollar >= 0 ? afterDollar : _index + 1;
                }
                else if (current == '"')
                {
                    _index = SkipDoubleQuotedIdentifier(_sql, _index + 1);
                }
                else if (ReadPunctuation(current) is { } punctuation)
                {
                    return punctuation;
                }
                else if (char.IsLetter(current) || current == '_')
                {
                    return ReadWord();
                }
                else
                {
                    _index++;
                }
            }

            return new SqlToken(SqlTokenKind.End, _index, 0);
        }

        private SqlToken? ReadPunctuation(char current)
        {
            var start = _index;
            var next = _index + 1 < _sql.Length ? _sql[_index + 1] : '\0';
            if (current == ';')
            {
                _index++;
                return new SqlToken(SqlTokenKind.StatementSeparator, start, 1);
            }

            if ((current == '-' && next == '-') || (current == '/' && next == '*'))
            {
                _index += 2;
                return new SqlToken(SqlTokenKind.Comment, start, 2);
            }

            return null;
        }

        private SqlToken ReadWord()
        {
            var start = _index++;
            while (_index < _sql.Length && (char.IsLetterOrDigit(_sql[_index]) || _sql[_index] == '_'))
            {
                _index++;
            }

            return new SqlToken(SqlTokenKind.Word, start, _index - start);
        }
    }

    private static int SkipSingleQuotedLiteral(ReadOnlySpan<char> sql, int index)
    {
        while (index < sql.Length)
        {
            if (sql[index] == '\'')
            {
                if (index + 1 < sql.Length && sql[index + 1] == '\'')
                {
                    index += 2;
                    continue;
                }

                // PostgreSQL joins adjacent quoted literals separated by whitespace containing a newline.
                var continuation = FindStringContinuation(sql, index + 1);
                if (continuation >= 0)
                {
                    index = continuation + 1;
                    continue;
                }

                return index + 1;
            }

            index++;
        }

        throw new ArgumentException("SQL command text contains an unterminated string literal.", nameof(sql));
    }

    private static bool IsEscapeStringPrefix(ReadOnlySpan<char> sql, int quoteIndex)
        => quoteIndex >= 1
           && (sql[quoteIndex - 1] is 'E' or 'e')
           && (quoteIndex == 1 || !IsIdentifierPart(sql[quoteIndex - 2]));

    private static bool IsIdentifierPart(char c)
        => char.IsLetterOrDigit(c) || c is '_' or '$';

    private static int SkipEscapeQuotedLiteral(ReadOnlySpan<char> sql, int index)
    {
        while (index < sql.Length)
        {
            if (sql[index] == '\\')
            {
                if (index + 1 >= sql.Length)
                {
                    break;
                }

                index += 2;
                continue;
            }

            if (sql[index] == '\'')
            {
                if (index + 1 < sql.Length && sql[index + 1] == '\'')
                {
                    index += 2;
                    continue;
                }

                // PostgreSQL keeps escape-string mode active across newline-separated literal continuations.
                var continuation = FindStringContinuation(sql, index + 1);
                if (continuation >= 0)
                {
                    index = continuation + 1;
                    continue;
                }

                return index + 1;
            }

            index++;
        }

        throw new ArgumentException("SQL command text contains an unterminated string literal.", nameof(sql));
    }

    private static int FindStringContinuation(ReadOnlySpan<char> sql, int index)
    {
        var sawNewline = false;
        while (index < sql.Length && IsSqlWhitespace(sql[index]))
        {
            sawNewline |= sql[index] is '\n' or '\r';
            index++;
        }

        return sawNewline && index < sql.Length && sql[index] == '\'' ? index : -1;
    }

    private static bool IsSqlWhitespace(char c)
        => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

    private static int TrySkipDollarQuotedLiteral(ReadOnlySpan<char> sql, int start)
    {
        if (start > 0 && IsIdentifierPart(sql[start - 1]))
        {
            return -1;
        }

        var tagEnd = FindDollarQuoteTagEnd(sql, start);
        if (tagEnd < 0)
        {
            return -1;
        }

        var tag = sql.Slice(start, tagEnd - start + 1);
        var closingOffset = sql[(tagEnd + 1)..].IndexOf(tag, StringComparison.Ordinal);
        if (closingOffset < 0)
        {
            throw new ArgumentException("SQL command text contains an unterminated string literal.", nameof(sql));
        }

        return tagEnd + 1 + closingOffset + tag.Length;
    }

    private static int FindDollarQuoteTagEnd(ReadOnlySpan<char> sql, int start)
    {
        var index = start + 1;
        if (index < sql.Length && sql[index] == '$')
        {
            return index;
        }

        if (index >= sql.Length || !IsDollarTagStart(sql[index]))
        {
            return -1;
        }

        index++;
        while (index < sql.Length && IsDollarTagPart(sql[index]))
        {
            index++;
        }

        return index < sql.Length && sql[index] == '$' ? index : -1;
    }

    private static bool IsDollarTagStart(char c) => char.IsLetter(c) || c is '_' || c >= 0x80;

    private static bool IsDollarTagPart(char c) => char.IsLetterOrDigit(c) || c is '_' || c >= 0x80;

    private static int SkipDoubleQuotedIdentifier(ReadOnlySpan<char> sql, int index)
    {
        while (index < sql.Length)
        {
            if (sql[index] == '"')
            {
                if (index + 1 < sql.Length && sql[index + 1] == '"')
                {
                    index += 2;
                    continue;
                }

                return index + 1;
            }

            index++;
        }

        throw new ArgumentException("SQL command text contains an unterminated quoted identifier.", nameof(sql));
    }

    private enum SqlTokenKind
    {
        End,
        Word,
        StatementSeparator,
        Comment
    }

    private readonly record struct SqlToken(SqlTokenKind Kind, int Start, int Length);
}
