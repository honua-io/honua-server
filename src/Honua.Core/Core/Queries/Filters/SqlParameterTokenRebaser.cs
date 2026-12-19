// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Core.Queries.Filters;

/// <summary>
/// Supported source parameter token syntaxes when rebasing SQL placeholders.
/// </summary>
internal enum SqlParameterSyntax
{
    /// <summary>Positional <c>$N</c> placeholder syntax.</summary>
    Positional,

    /// <summary>Named <c>@pN</c> placeholder syntax.</summary>
    Named,
}

/// <summary>
/// Dialect configuration for scanning and rewriting SQL parameter tokens outside quoted literals and identifiers.
/// </summary>
internal readonly record struct SqlParameterDialect(
    char IdentifierQuote,
    SqlParameterSyntax Syntax,
    string OutputPrefix);

/// <summary>
/// Result of rebasing SQL parameter tokens to a contiguous index range.
/// </summary>
internal readonly record struct SqlParameterRebaseResult(string Sql, int NextParamIndex);

/// <summary>
/// Densely rebases SQL parameter placeholders while leaving tokens inside single-quoted literals
/// and dialect-quoted identifiers untouched.
/// </summary>
internal static class SqlParameterTokenRebaser
{
    private readonly record struct ParameterToken(int Number, int EndIndex);

    /// <summary>
    /// Collects unique parameter indices matching <paramref name="dialect"/> outside quoted tokens
    /// and rewrites them densely starting at <paramref name="startIndex"/>.
    /// </summary>
    internal static SqlParameterRebaseResult Rebase(string sql, int startIndex, SqlParameterDialect dialect)
    {
        var sortedIndices = CollectIndices(sql, dialect);
        if (sortedIndices.Count == 0)
        {
            return new SqlParameterRebaseResult(sql, startIndex);
        }

        var indexMap = new Dictionary<int, int>(sortedIndices.Count);
        var rank = 0;
        foreach (var sourceIndex in sortedIndices)
        {
            indexMap[sourceIndex] = startIndex + rank++;
        }

        var rewritten = RewriteOutsideQuotes(sql, indexMap, dialect);
        return new SqlParameterRebaseResult(rewritten, startIndex + sortedIndices.Count);
    }

    private static SortedSet<int> CollectIndices(string sql, SqlParameterDialect dialect)
    {
        var indices = new SortedSet<int>();
        for (var i = 0; i < sql.Length; i++)
        {
            var skippedEnd = SkipQuotedToken(sql, i, dialect.IdentifierQuote);
            if (skippedEnd >= 0)
            {
                i = skippedEnd;
                continue;
            }

            if (TryParseToken(sql, i, dialect.Syntax) is { } token)
            {
                indices.Add(token.Number);
                i = token.EndIndex - 1;
            }
        }

        return indices;
    }

    private static string RewriteOutsideQuotes(string sql, Dictionary<int, int> indexMap, SqlParameterDialect dialect)
    {
        var sb = new StringBuilder(sql.Length + 16);
        for (var i = 0; i < sql.Length; i++)
        {
            var skippedEnd = SkipQuotedToken(sql, i, dialect.IdentifierQuote);
            if (skippedEnd >= 0)
            {
                sb.Append(sql, i, skippedEnd - i + 1);
                i = skippedEnd;
                continue;
            }

            if (TryParseToken(sql, i, dialect.Syntax) is { } token && indexMap.TryGetValue(token.Number, out var mapped))
            {
                sb.Append(dialect.OutputPrefix).Append(mapped.ToString(CultureInfo.InvariantCulture));
                i = token.EndIndex - 1;
                continue;
            }

            sb.Append(sql[i]);
        }

        return sb.ToString();
    }

    private static int SkipQuotedToken(string sql, int start, char identifierQuote)
    {
        var quote = sql[start];
        if (quote != '\'' && quote != identifierQuote)
        {
            return -1;
        }

        for (var index = start + 1; index < sql.Length; index++)
        {
            if (sql[index] != quote)
            {
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == quote)
            {
                index++;
                continue;
            }

            return index;
        }

        return sql.Length - 1;
    }

    private static ParameterToken? TryParseToken(string sql, int start, SqlParameterSyntax syntax)
    {
        var digitStart = GetDigitStart(sql, start, syntax);
        if (digitStart < 0)
        {
            return null;
        }

        var cursor = digitStart;
        while (cursor < sql.Length && char.IsAsciiDigit(sql[cursor]))
        {
            cursor++;
        }

        if (cursor < sql.Length && (char.IsLetterOrDigit(sql[cursor]) || sql[cursor] == '_'))
        {
            return null;
        }

        return int.TryParse(sql.AsSpan(digitStart, cursor - digitStart), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? new ParameterToken(number, cursor)
            : null;
    }

    private static int GetDigitStart(string sql, int start, SqlParameterSyntax syntax)
    {
        if (syntax == SqlParameterSyntax.Positional)
        {
            return sql[start] == '$' && start + 1 < sql.Length && char.IsAsciiDigit(sql[start + 1])
                ? start + 1
                : -1;
        }

        return sql[start] == '@' && start + 2 < sql.Length && sql[start + 1] == 'p' && char.IsAsciiDigit(sql[start + 2])
            ? start + 2
            : -1;
    }
}
