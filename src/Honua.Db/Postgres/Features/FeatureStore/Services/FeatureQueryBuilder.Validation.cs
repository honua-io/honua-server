// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    private const int PostgreSqlMaxIdentifierBytes = 63;

    // `\z`, not `$`: in .NET `$` also matches immediately before a trailing newline, so
    // `"field\n"` satisfied `...$` and slipped past this guard. These names reach SQL as
    // quoted identifiers and result aliases, where an embedded newline is exactly the
    // shape an injection attempt takes.
    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidFieldNameRegex();

    internal static bool IsValidFieldName(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        return ValidFieldNameRegex().IsMatch(fieldName);
    }

    internal static bool IsValidJsonAttributeKey(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        // JSON attribute keys are always bound as parameters. Letters and digits of any
        // script are admitted, judged per Unicode scalar so a supplementary-plane name is
        // accepted or rejected exactly as SqlIdentifier.IsUnicodeIdentifier judges it;
        // quotes, whitespace and control characters are not.
        var first = true;
        foreach (var rune in fieldName.EnumerateRunes())
        {
            var allowed = first
                ? SqlIdentifier.IsIdentifierStart(rune) || Rune.IsDigit(rune)
                : SqlIdentifier.IsIdentifierPart(rune) || rune.Value is ':' or '.' or '-';
            if (!allowed)
            {
                return false;
            }

            first = false;
        }

        return true;
    }

    // Output aliases are always emitted through QuoteIdentifier, so any Unicode identifier
    // within the 63-byte limit is a valid result column name.
    internal static bool IsValidOutputAlias(string alias)
        => SqlIdentifier.IsUnicodeIdentifier(alias);

    internal static bool IsValidEncodedColumnAlias(string fieldName)
        => IsValidJsonAttributeKey(fieldName)
            && Encoding.UTF8.GetByteCount(fieldName) <= PostgreSqlMaxIdentifierBytes;
    internal static string ConvertNamedParametersToPositional(string sql, ref int paramIndex)
    {
        var startingParamIndex = paramIndex;

        // Collect unique @pN indices outside quoted literals/identifiers in ascending order.
        // SqlFragment.Parameters is always ordered by @pN index (CombineSqlFilters renumbers
        // right-side indices to follow the left count), so sorting unique indices gives the
        // correct Parameters[rank] <-> positional-$index alignment without corrupting quoted
        // JSONB keys or throwing on oversized digit runs.
        var sortedIndices = SqlFragmentHelpers.CollectNamedParameterIndices(sql);
        if (sortedIndices.Count == 0)
        {
            return sql;
        }

        // Build dense mapping: @pN -> startingParamIndex + rank(N)
        var indexMap = new Dictionary<int, int>(sortedIndices.Count);
        var rank = 0;
        foreach (var paramN in sortedIndices)
        {
            indexMap[paramN] = startingParamIndex + rank++;
        }

        var result = SqlFragmentHelpers.ReplaceNamedParameters(
            sql,
            paramNumber => $"${indexMap[paramNumber]}");

        paramIndex = startingParamIndex + sortedIndices.Count;
        return result;
    }
}
