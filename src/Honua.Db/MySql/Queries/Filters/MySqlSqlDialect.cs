// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql.Features.Infrastructure;

namespace Honua.Db.MySql.Queries.Filters;

internal sealed class MySqlSqlDialect : ISqlDialect
{
    private const string BackslashCharSql = "CHAR(92 USING utf8mb4)";

    public static readonly MySqlSqlDialect Instance = new();

    public string Name => "mysql";

    public string ParameterPrefix => "@";

    public string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier must not be empty or whitespace.", nameof(identifier));
        }

        return MySqlIdentifier.Quote(identifier);
    }

    public string QuoteLiteral(string literal)
    {
        ArgumentNullException.ThrowIfNull(literal);
        if (!literal.Contains('\\', StringComparison.Ordinal))
        {
            return QuotePlainSegment(literal);
        }

        // Backslashes change meaning under NO_BACKSLASH_ESCAPES: doubling turns a literal
        // backslash into two when that mode is enabled, while omitting escaping allows breakout
        // when disabled. Emit backslashes via CHAR(92 USING utf8mb4) so the value is identical
        // and safe under every session SQL mode.
        var parts = SplitBackslashParts(literal);
        return parts.Count == 1 ? parts[0] : "CONCAT(" + string.Join(", ", parts) + ")";
    }

    private static List<string> SplitBackslashParts(string literal)
    {
        var parts = new List<string>();
        var index = 0;
        while (index < literal.Length)
        {
            if (literal[index] == '\\')
            {
                var runLength = CountBackslashRun(literal, index);
                parts.Add(FormatBackslashRun(runLength));
                index += runLength;
                continue;
            }

            var nextBackslash = literal.IndexOf('\\', index);
            var end = nextBackslash < 0 ? literal.Length : nextBackslash;
            parts.Add(QuotePlainSegment(literal[index..end]));
            index = end;
        }

        return parts;
    }

    private static int CountBackslashRun(string literal, int startIndex)
    {
        var end = startIndex;
        while (end < literal.Length && literal[end] == '\\')
        {
            end++;
        }

        return end - startIndex;
    }

    private static string FormatBackslashRun(int count)
        => count == 1
            ? BackslashCharSql
            : string.Create(CultureInfo.InvariantCulture, $"REPEAT({BackslashCharSql}, {count})");

    private static string QuotePlainSegment(string segment)
        => "'" + segment.Replace("'", "''", StringComparison.Ordinal) + "'";
}
