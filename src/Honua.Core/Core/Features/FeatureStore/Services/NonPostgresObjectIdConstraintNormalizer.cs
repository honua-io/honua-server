// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Core.Features.FeatureStore.Services;

internal static partial class NonPostgresObjectIdConstraintNormalizer
{
    public static FeatureQuery Prepare(
        FeatureQuery query,
        string providerLabel,
        string? primaryKeyColumn,
        IFilterExpressionService? filterExpressions,
        MetadataV2Object? resource)
    {
        if (query.SqlFilter is null)
        {
            return query;
        }

        SqlFragment? translation = null;
        var proved = false;
        if (!string.IsNullOrWhiteSpace(query.Where)
            && filterExpressions is not null
            && resource is not null)
        {
            var parsed = filterExpressions.Parse(FilterLanguage.GeoServicesSql, query.Where);
            if (parsed.IsSuccess)
            {
                var translated = filterExpressions.Translate(parsed.Expression, resource);
                if (translated.IsSuccess)
                {
                    translation = translated.SqlFilter;
                    proved = true;
                }
            }
        }

        return Normalize(query, translation, proved, providerLabel, primaryKeyColumn);
    }

    // FeatureServer sends requested object ids as a translated SqlFilter that supplements Where.
    // Lifting that id list into ObjectIds lets a provider that re-parses Where serve the request;
    // any other supplemental predicate is left in place for the provider to refuse.
    public static FeatureQuery LiftSupplementalObjectIds(FeatureQuery query, string providerLabel, string primaryKeyColumn)
        => query.SqlFilterSupplementsWhere && LiftObjectIdList(query, providerLabel, primaryKeyColumn) is { } lifted
            ? lifted with { SqlFilterSupplementsWhere = false }
            : query;

    public static FeatureQuery Normalize(
        FeatureQuery query,
        SqlFragment? translationOfWhere,
        bool translationProved,
        string providerLabel,
        string? primaryKeyColumn)
    {
        if (query.SqlFilter is not { } sqlFilter)
        {
            return query;
        }

        if (translationProved && SqlEquals(sqlFilter, translationOfWhere))
        {
            return query with { SqlFilter = null };
        }

        if (LiftObjectIdList(query, providerLabel, primaryKeyColumn) is { } lifted)
        {
            return lifted;
        }

        var whereIsBlank = string.IsNullOrWhiteSpace(query.Where);

        if (translationProved
            && translationOfWhere is not null
            && !whereIsBlank
            && TrySplitTranslatedWhereAndObjectIds(
                sqlFilter.Sql, translationOfWhere, sqlFilter.Parameters, primaryKeyColumn, out var andIds))
        {
            return ApplyObjectIds(query, andIds, providerLabel);
        }

        if (!whereIsBlank)
        {
            throw CannotCombine(providerLabel);
        }

        return query;
    }

    private static FeatureQuery? LiftObjectIdList(FeatureQuery query, string providerLabel, string? primaryKeyColumn)
    {
        var whereIsBlank = string.IsNullOrWhiteSpace(query.Where);
        var whereIsNoOp = !whereIsBlank && IsNoOpWhere(query.Where!);
        if (query.SqlFilter is not { } sqlFilter
            || !(whereIsBlank || whereIsNoOp)
            || !TryReadObjectIdInList(sqlFilter.Sql, sqlFilter.Parameters, startIndex: 0, primaryKeyColumn, out var objectIds))
        {
            return null;
        }

        var lifted = ApplyObjectIds(query, objectIds, providerLabel);
        return whereIsNoOp ? lifted with { Where = null } : lifted;
    }

    private static FeatureQuery ApplyObjectIds(FeatureQuery query, ImmutableArray<long> objectIds, string providerLabel)
    {
        if (query.ObjectIds is { IsDefaultOrEmpty: false } existing && !existing.SequenceEqual(objectIds))
        {
            throw CannotCombine(providerLabel);
        }

        return query with { SqlFilter = null, ObjectIds = objectIds };
    }

    private static NotSupportedException CannotCombine(string providerLabel)
        => new(
            $"{providerLabel} cannot safely combine canonical Where text with a translated SqlFilter. " +
            "Submit the additional constraints through provider-neutral FeatureQuery properties.");

    private static bool SqlEquals(SqlFragment left, SqlFragment? right)
    {
        if (right is null || !string.Equals(left.Sql, right.Sql, StringComparison.Ordinal))
        {
            return false;
        }

        return left.Parameters.SequenceEqual(right.Parameters);
    }

    private static bool TrySplitTranslatedWhereAndObjectIds(
        string sql,
        SqlFragment translation,
        IReadOnlyList<object?> parameters,
        string? primaryKeyColumn,
        out ImmutableArray<long> ids)
    {
        ids = default;
        var trimmed = sql.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '(' || trimmed[^1] != ')')
        {
            return false;
        }

        var inner = trimmed[1..^1];
        const string marker = " AND ";
        var splitAt = inner.LastIndexOf(marker, StringComparison.Ordinal);
        if (splitAt <= 0)
        {
            return false;
        }

        var wherePart = inner[..splitAt];
        if (!string.Equals(wherePart, translation.Sql, StringComparison.Ordinal))
        {
            return false;
        }

        var whereCount = translation.Parameters.Count;
        if (whereCount > parameters.Count)
        {
            return false;
        }

        for (var i = 0; i < whereCount; i++)
        {
            if (!Equals(parameters[i], translation.Parameters[i]))
            {
                return false;
            }
        }

        return TryReadObjectIdInList(inner[(splitAt + marker.Length)..], parameters, whereCount, primaryKeyColumn, out ids);
    }

    private static bool TryReadObjectIdInList(
        string sql,
        IReadOnlyList<object?> parameters,
        int startIndex,
        string? primaryKeyColumn,
        out ImmutableArray<long> ids)
    {
        ids = default;
        var match = ObjectIdInRegex().Match(sql.Trim());
        if (!match.Success || match.Groups["negated"].Success)
        {
            return false;
        }

        var left = match.Groups["left"].Value;
        if (left.Length == 0 || AndTokenRegex().IsMatch(left) || !IsObjectIdTarget(left, primaryKeyColumn))
        {
            return false;
        }

        var placeholders = match.Groups["ph"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (placeholders.Length == 0 || startIndex + placeholders.Length != parameters.Count)
        {
            return false;
        }

        var parsed = new long[placeholders.Length];
        for (var i = 0; i < placeholders.Length; i++)
        {
            var expected = "@p" + (startIndex + i).ToString(CultureInfo.InvariantCulture);
            if (!placeholders[i].Equals(expected, StringComparison.OrdinalIgnoreCase)
                || !TryReadLong(parameters[startIndex + i], out parsed[i]))
            {
                return false;
            }
        }

        ids = ImmutableArray.Create(parsed);
        return true;
    }

    private static bool IsObjectIdTarget(string left, string? primaryKeyColumn)
    {
        var trimmed = left.Trim();
        if (IsIdentifier(trimmed, "objectid")
            || (!string.IsNullOrWhiteSpace(primaryKeyColumn) && IsIdentifier(trimmed, primaryKeyColumn)))
        {
            return true;
        }

        var extracted = JsonAttributeRegex().Match(trimmed);
        if (!extracted.Success)
        {
            return false;
        }

        var field = extracted.Groups["field"].Value;
        return field.Equals("objectid", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(primaryKeyColumn)
                && field.Equals(primaryKeyColumn, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsIdentifier(string text, string name)
    {
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1];
        }

        return text.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadLong(object? value, out long id)
    {
        switch (value)
        {
            case long integral:
                id = integral;
                return true;
            case int integral:
                id = integral;
                return true;
            case short integral:
                id = integral;
                return true;
            case byte integral:
                id = integral;
                return true;
            default:
                id = 0;
                return false;
        }
    }

    internal static bool IsNoOpWhere(string where)
    {
        var span = where.AsSpan();
        var pos = 0;
        var depth = 0;
        while (true)
        {
            (pos, depth) = ConsumeOpeningParens(span, pos, depth);
            pos = ConsumeNoOpAtom(span, pos);
            if (pos < 0)
            {
                return false;
            }

            (pos, depth) = ConsumeClosingParens(span, pos, depth);
            if (depth < 0)
            {
                return false;
            }

            pos = SkipWhitespace(span, pos);
            if (pos == span.Length)
            {
                return depth == 0;
            }

            pos = ConsumeKeyword(span, pos, "AND");
            if (pos < 0)
            {
                return false;
            }
        }
    }

    private static (int Pos, int Depth) ConsumeOpeningParens(ReadOnlySpan<char> span, int pos, int depth)
    {
        pos = SkipWhitespace(span, pos);
        while (pos < span.Length && span[pos] == '(')
        {
            depth++;
            pos = SkipWhitespace(span, pos + 1);
        }

        return (pos, depth);
    }

    private static (int Pos, int Depth) ConsumeClosingParens(ReadOnlySpan<char> span, int pos, int depth)
    {
        pos = SkipWhitespace(span, pos);
        while (pos < span.Length && span[pos] == ')')
        {
            depth--;
            if (depth < 0)
            {
                return (pos, depth);
            }

            pos = SkipWhitespace(span, pos + 1);
        }

        return (pos, depth);
    }

    private static int ConsumeNoOpAtom(ReadOnlySpan<char> span, int pos)
    {
        var afterTrue = ConsumeKeyword(span, pos, "TRUE");
        return afterTrue >= 0 ? afterTrue : ConsumeOneEqualsOne(span, pos);
    }

    private static int ConsumeOneEqualsOne(ReadOnlySpan<char> span, int pos)
    {
        pos = SkipWhitespace(span, pos);
        if (pos >= span.Length || span[pos] != '1')
        {
            return -1;
        }

        pos = SkipWhitespace(span, pos + 1);
        if (pos >= span.Length || span[pos] != '=')
        {
            return -1;
        }

        pos = SkipWhitespace(span, pos + 1);
        if (pos >= span.Length || span[pos] != '1')
        {
            return -1;
        }

        pos++;
        return pos >= span.Length || (!char.IsLetterOrDigit(span[pos]) && span[pos] != '_') ? pos : -1;
    }

    private static int ConsumeKeyword(ReadOnlySpan<char> span, int pos, string keyword)
    {
        pos = SkipWhitespace(span, pos);
        if (span.Length - pos < keyword.Length ||
            !span.Slice(pos, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }

        var end = pos + keyword.Length;
        return end >= span.Length || (!char.IsLetterOrDigit(span[end]) && span[end] != '_') ? end : -1;
    }

    private static int SkipWhitespace(ReadOnlySpan<char> span, int pos)
    {
        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
        {
            pos++;
        }

        return pos;
    }

    [GeneratedRegex(
        @"^(?<left>.+?)\s+(?<negated>NOT\s+)?IN\s*\(\s*(?<ph>@p\d+(?:\s*,\s*@p\d+)*)\s*\)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ObjectIdInRegex();

    [GeneratedRegex(@"\bAND\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AndTokenRegex();

    [GeneratedRegex(
        @"^(?:NULLIF\(\s*(?:""attributes""|attributes)\s*->>\s*'(?<field>[^']+)'\s*,\s*''\s*\)::(?:bigint|integer|smallint)|\(?\s*(?:""attributes""|attributes)\s*->>\s*'(?<field>[^']+)'\s*\)?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonAttributeRegex();
}
