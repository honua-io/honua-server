// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Core.Queries.Filters;

public static class SqlFragmentHelpers
{
    public static SqlFragment? CombineSqlFilters(SqlFragment? left, SqlFragment? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        var rightSql = RenumberSqlFragmentParameters(right.Sql, left.Parameters.Count);
        return new SqlFragment(
            $"({left.Sql}) AND ({rightSql})",
            left.Parameters.Concat(right.Parameters).ToArray())
        {
            Dialect = left.Dialect == right.Dialect ? left.Dialect : null,
            SourceExpression = left.SourceExpression is { } leftExpression && right.SourceExpression is { } rightExpression
                ? new BinaryExpression(leftExpression, BinaryOperator.And, rightExpression)
                : null
        };
    }

    public static string RenumberSqlFragmentParameters(string sql, int offset)
    {
        var namedSql = ReplaceUnquotedParameters(sql, "@p", index => "@p" + (index + offset).ToString(CultureInfo.InvariantCulture));
        return ReplaceUnquotedParameters(namedSql, "$", index => "$" + (index + offset).ToString(CultureInfo.InvariantCulture));
    }

    public static string ReplaceNamedParameters(string sql, Func<int, string> replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        return ReplaceUnquotedParameters(sql, "@p", replacement);
    }

    public static SortedSet<int> CollectNamedParameterIndices(string sql)
    {
        var indices = new SortedSet<int>();
        _ = ReplaceUnquotedParameters(sql, "@p", index =>
        {
            indices.Add(index);
            return "@p" + index.ToString(CultureInfo.InvariantCulture);
        });
        return indices;
    }

    private static string ReplaceUnquotedParameters(string sql, string prefix, Func<int, string> replacement)
    {
        var builder = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var ch = sql[i];
            if (ch is '\'' or '"')
            {
                var next = CopyQuotedSegment(sql, i, builder);
                i = next;
                continue;
            }

            var matchedEnd = MatchParameterEnd(sql, i, prefix);
            if (matchedEnd > i)
            {
                var digits = sql.AsSpan(i + prefix.Length, matchedEnd - (i + prefix.Length));
                if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                {
                    builder.Append(replacement(index));
                    i = matchedEnd;
                    continue;
                }
            }

            builder.Append(ch);
            i++;
        }

        return builder.ToString();
    }

    private static int CopyQuotedSegment(string sql, int start, StringBuilder builder)
    {
        var quote = sql[start];
        builder.Append(quote);
        var i = start + 1;
        while (i < sql.Length)
        {
            var ch = sql[i];
            builder.Append(ch);
            i++;
            if (ch != quote)
            {
                continue;
            }

            if (i < sql.Length && sql[i] == quote)
            {
                builder.Append(sql[i]);
                i++;
                continue;
            }

            break;
        }

        return i;
    }

    private static int MatchParameterEnd(string sql, int start, string prefix)
    {
        if (!sql.AsSpan(start).StartsWith(prefix, StringComparison.Ordinal))
        {
            return start;
        }

        var cursor = start + prefix.Length;
        var digitStart = cursor;
        while (cursor < sql.Length && char.IsAsciiDigit(sql[cursor]))
        {
            cursor++;
        }

        return cursor > digitStart ? cursor : start;
    }
}
