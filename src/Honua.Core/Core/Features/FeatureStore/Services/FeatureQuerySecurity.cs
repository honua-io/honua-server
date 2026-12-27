// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;

namespace Honua.Core.Features.FeatureStore.Services;

public static class FeatureQuerySecurity
{
    public static void Validate(FeatureQuery query)
    {
        if (query.EnforcedMaskedFields is not { IsDefaultOrEmpty: false } maskedFields)
        {
            return;
        }

        var masked = maskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (query.OutStatistics is { IsDefaultOrEmpty: false } statistics)
        {
            foreach (var statistic in statistics)
            {
                ThrowIfMasked(masked, statistic.OnStatisticField, "outStatistics");
            }
        }

        if (query.GroupByFields is { IsDefaultOrEmpty: false } groupByFields)
        {
            foreach (var field in groupByFields)
            {
                ThrowIfMasked(masked, field, "groupByFieldsForStatistics");
            }
        }

        if (query.Having is { IsDefaultOrEmpty: false } having)
        {
            foreach (var condition in having)
            {
                ThrowIfMasked(masked, condition.OnStatisticField, "having");
            }
        }

        if (query.OrderBy is { IsDefaultOrEmpty: false } orderBy)
        {
            foreach (var clause in orderBy)
            {
                ThrowIfMasked(masked, clause.Field, "orderByFields");
            }

            // Aggregate order-by clauses may use an alias rather than the source field.
            // Resolve those aliases back to their statistic/group declaration here.
            if (query.OutStatistics is { IsDefaultOrEmpty: false } orderedStatistics)
            {
                foreach (var clause in orderBy)
                {
                    var statistic = orderedStatistics.FirstOrDefault(candidate =>
                        candidate.OutStatisticFieldName.Equals(clause.Field, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(statistic.OnStatisticField))
                    {
                        ThrowIfMasked(masked, statistic.OnStatisticField, "orderByFields");
                    }

                    if (query.GroupByFields is { IsDefaultOrEmpty: false } orderedGroups &&
                        orderedGroups.Any(field => field.Equals(clause.Field, StringComparison.OrdinalIgnoreCase)))
                    {
                        ThrowIfMasked(masked, clause.Field, "orderByFields");
                    }
                }
            }
        }

        if (query.TopFilter is { } topFilter)
        {
            foreach (var field in topFilter.GroupByFields)
            {
                ThrowIfMasked(masked, field, "queryTopFeatures groupByFields");
            }

            foreach (var clause in topFilter.OrderByFields)
            {
                ThrowIfMasked(masked, clause.Field, "queryTopFeatures orderByFields");
            }
        }

        if (!string.IsNullOrWhiteSpace(query.Where))
        {
            ThrowIfWhereReferencesMaskedField(masked, query.Where, "where");
        }

        if (query.TextSearch is { } textSearch)
        {
            foreach (var field in textSearch.Fields)
            {
                ThrowIfMasked(masked, field, "text search");
            }
        }

        if (query.SqlFilter is { } sqlFilter)
        {
            ThrowIfFilterReferencesMaskedField(masked, sqlFilter.Sql, "sqlFilter");
        }

        if (query.TemporalFilter is { } temporalFilter)
        {
            ThrowIfMasked(masked, temporalFilter.PropertyName, "temporal filter");
            if (!string.IsNullOrWhiteSpace(temporalFilter.EndPropertyName))
            {
                ThrowIfMasked(masked, temporalFilter.EndPropertyName, "temporal filter");
            }
        }

        if (!string.IsNullOrWhiteSpace(query.PublicIdAttributeName))
        {
            ThrowIfMasked(masked, query.PublicIdAttributeName, "public feature id");
        }
    }

    public static void ValidateFilterExpression(
        FilterExpression? expression,
        IEnumerable<string>? maskedFields,
        string surface)
    {
        if (expression is null || maskedFields is null)
        {
            return;
        }

        var masked = maskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (masked.Count > 0)
        {
            ThrowIfExpressionReferencesMaskedField(masked, expression, surface);
        }
    }

    // Every field a parsed filter reads, whichever operator, negation or function consumes it.
    public static IReadOnlyList<string> CollectFieldReferences(FilterExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        // Iterative: parsed trees are bounded by FilterParserGuard, but callers may also pass
        // server-built trees, so the walk must not depend on recursion depth.
        var fields = new List<string>();
        var pending = new Stack<FilterExpression>();
        pending.Push(expression);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current is PropertyReference property)
            {
                fields.Add(property.PropertyName);
                continue;
            }

            foreach (var child in EnumerateChildren(current))
            {
                pending.Push(child);
            }
        }

        return fields;
    }

    public static void ValidateH3(FeatureQuery query, H3AggregationQuery h3Query)
    {
        Validate(query);
        if (query.EnforcedMaskedFields is not { IsDefaultOrEmpty: false } maskedFields)
        {
            return;
        }

        var masked = maskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (h3Query.OutStatistics is { IsDefaultOrEmpty: false } statistics)
        {
            foreach (var statistic in statistics)
            {
                ThrowIfMasked(masked, statistic.OnStatisticField, "queryH3 outStatistics");
            }
        }

        if (h3Query.SummaryDefinitions is { IsDefaultOrEmpty: false } summaries)
        {
            foreach (var summary in summaries)
            {
                if (!string.IsNullOrWhiteSpace(summary.Field))
                {
                    ThrowIfMasked(masked, summary.Field, "queryH3 summary");
                }

                if (!string.IsNullOrWhiteSpace(summary.CategoryOrderBy))
                {
                    ThrowIfFilterReferencesMaskedField(masked, summary.CategoryOrderBy, "queryH3 category order");
                }
            }
        }
    }

    public static void ValidateBins(FeatureQuery query, BinDefinition binDefinition)
    {
        Validate(query);
        ValidateBinFields(query.EnforcedMaskedFields, binDefinition.Field, binDefinition.OutStatistics, "queryBins");
        if (binDefinition.DateBin is { } dateBin)
        {
            ValidateBinFields(query.EnforcedMaskedFields, dateBin.BinField, dateBin.OutStatistics, "queryBins date bin");
        }
    }

    public static void ValidateDateBins(FeatureQuery query, DateBinDefinition dateBin)
    {
        Validate(query);
        ValidateBinFields(query.EnforcedMaskedFields, dateBin.BinField, dateBin.OutStatistics, "queryDateBins");
    }

    public static void ValidateClusters(FeatureQuery query, ClusterQuery clusterQuery)
    {
        Validate(query);
        ValidateAnalyticsFields(query.EnforcedMaskedFields, clusterQuery.OutStatistics, fields: null, "queryClusters");
    }

    public static void ValidateBufferAggregate(FeatureQuery query, BufferAggregateQuery bufferQuery)
    {
        Validate(query);
        ValidateAnalyticsFields(
            query.EnforcedMaskedFields, bufferQuery.OutStatistics, bufferQuery.GroupByFields, "buffer aggregate");
    }

    public static void ValidateDensity(FeatureQuery query, DensityQuery densityQuery)
    {
        Validate(query);
        if (!string.IsNullOrWhiteSpace(densityQuery.WeightField))
        {
            ValidateAnalyticsFields(
                query.EnforcedMaskedFields, statistics: null, [densityQuery.WeightField], "density weight");
        }
    }

    public static void ValidateSpatialJoin(
        FeatureQuery targetQuery,
        SpatialJoinQuery joinQuery,
        ImmutableArray<string> joinLayerMaskedFields)
    {
        Validate(targetQuery);
        ValidateAnalyticsFields(
            joinLayerMaskedFields, joinQuery.OutStatistics, joinQuery.CarryFields, "spatial join");
    }

    private static void ValidateAnalyticsFields(
        ImmutableArray<string>? enforcedMaskedFields,
        ImmutableArray<StatisticDefinition>? statistics,
        ImmutableArray<string>? fields,
        string surface)
    {
        if (enforcedMaskedFields is not { IsDefaultOrEmpty: false } maskedFields)
        {
            return;
        }

        var masked = maskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (fields is { IsDefaultOrEmpty: false } namedFields)
        {
            foreach (var field in namedFields)
            {
                ThrowIfMasked(masked, field, $"{surface} fields");
            }
        }

        if (statistics is { IsDefaultOrEmpty: false } statisticDefinitions)
        {
            foreach (var statistic in statisticDefinitions)
            {
                ThrowIfMasked(masked, statistic.OnStatisticField, $"{surface} outStatistics");
            }
        }
    }

    private static void ValidateBinFields(
        ImmutableArray<string>? enforcedMaskedFields,
        string binField,
        ImmutableArray<StatisticDefinition>? statistics,
        string surface)
    {
        if (enforcedMaskedFields is not { IsDefaultOrEmpty: false } maskedFields)
        {
            return;
        }

        var masked = maskedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        ThrowIfMasked(masked, binField, $"{surface} bin field");
        if (statistics is { IsDefaultOrEmpty: false })
        {
            foreach (var statistic in statistics)
            {
                ThrowIfMasked(masked, statistic.OnStatisticField, $"{surface} outStatistics");
            }
        }
    }

    private static void ThrowIfMasked(HashSet<string> masked, string field, string surface)
    {
        if (masked.Contains(field))
        {
            throw new MaskedFieldReferenceException(UnknownFilterFieldException.ForProperty(field).Message) { Surface = surface };
        }
    }

    private static void ThrowIfFilterReferencesMaskedField(HashSet<string> masked, string expression, string surface)
    {
        foreach (var reference in EnumerateFieldTokens(expression))
        {
            ThrowIfMasked(masked, reference, surface);
        }
    }

    // Field references are read from the shared filter AST, so the operator that consumes a
    // field (negated LIKE/IN/BETWEEN included) cannot hide it. Raw WHERE text that the shared
    // grammar does not parse can still reach a provider's own WHERE parser; for that text every
    // identifier token, and every attribute key addressed through a JSON accessor, is treated
    // as a field reference.
    private static void ThrowIfWhereReferencesMaskedField(HashSet<string> masked, string where, string surface)
    {
        FilterParserGuard.EnsureFilterTextLength(where);

        FilterExpression? expression;
        try
        {
            expression = new GeoServicesSqlParser().Parse(where);
        }
        catch (ArgumentException)
        {
            expression = null;
        }
        catch (NotSupportedException)
        {
            expression = null;
        }

        if (expression is not null)
        {
            ThrowIfExpressionReferencesMaskedField(masked, expression, surface);
            return;
        }

        foreach (var reference in EnumerateFieldTokens(where))
        {
            ThrowIfMasked(masked, reference, surface);
        }
    }

    private static void ThrowIfExpressionReferencesMaskedField(
        HashSet<string> masked,
        FilterExpression expression,
        string surface)
    {
        foreach (var field in CollectFieldReferences(expression))
        {
            ThrowIfMasked(masked, field, surface);
        }
    }

    private static IEnumerable<FilterExpression> EnumerateChildren(FilterExpression expression)
    {
        switch (expression)
        {
            case BinaryExpression binary:
                return [binary.Left, binary.Right];
            case UnaryExpression unary:
                return [unary.Operand];
            case SpatialPredicate spatial:
                return [spatial.Left, spatial.Right];
            case SpatialDistancePredicate spatialDistance:
                return [spatialDistance.Left, spatialDistance.Right, spatialDistance.Distance];
            case TemporalPredicate temporal:
                return [temporal.Left, temporal.Right];
            case ArrayPredicate array:
                return [array.Left, array.Right];
            case FunctionCall function:
                return function.Arguments;
            case ArrayLiteral arrayLiteral:
                return arrayLiteral.Elements;
            case ValueList valueList:
                return valueList.Values;
            default:
                return [];
        }
    }

    // Lexical field references in SQL/WHERE text: bare identifiers, "quoted", `quoted` and
    // [bracketed] identifiers, the key of a ->> / -> accessor, and path elements of a #> / #>>
    // JSONB path operator. Parameter placeholders (@p0) and ordinary string literals are values,
    // not field references.
    private static IEnumerable<string> EnumerateFieldTokens(string text)
    {
        var index = 0;
        var afterAccessor = false;
        var afterJsonPath = false;
        var afterCast = false;
        while (index < text.Length)
        {
            var current = text[index];
            if (current == '\'')
            {
                var literal = ReadDelimited(text, ref index, '\'');
                if (afterJsonPath)
                {
                    foreach (var segment in ParsePostgresJsonPathElements(literal))
                    {
                        yield return segment;
                    }
                }
                else if (afterAccessor)
                {
                    yield return literal;
                }

                afterAccessor = false;
                afterJsonPath = false;
                afterCast = false;
                continue;
            }

            if (current is '"' or '`' or '[')
            {
                yield return ReadDelimited(text, ref index, current == '[' ? ']' : current);
                afterAccessor = false;
                afterJsonPath = false;
                afterCast = false;
                continue;
            }

            // Skip SQL parameter placeholders such as @p0 so parameter names are never mistaken
            // for column identifiers.
            if (current == '@' && index + 1 < text.Length && (char.IsLetter(text[index + 1]) || text[index + 1] == '_'))
            {
                index++;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                {
                    index++;
                }

                afterAccessor = false;
                afterJsonPath = false;
                afterCast = false;
                continue;
            }

            if (current == ':' && index + 1 < text.Length && text[index + 1] == ':')
            {
                index += 2;
                afterAccessor = false;
                afterJsonPath = false;
                afterCast = true;
                continue;
            }

            if (char.IsLetter(current) || current == '_')
            {
                var start = index;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                {
                    index++;
                }

                var lookahead = index;
                while (lookahead < text.Length && char.IsWhiteSpace(text[lookahead]))
                {
                    lookahead++;
                }

                var isFunctionCall = lookahead < text.Length && text[lookahead] == '(';
                if (!afterCast && !isFunctionCall)
                {
                    yield return text[start..index];
                }

                afterAccessor = false;
                afterJsonPath = false;
                afterCast = false;
                continue;
            }

            if (char.IsDigit(current))
            {
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '.'))
                {
                    index++;
                }

                afterAccessor = false;
                afterJsonPath = false;
                afterCast = false;
                continue;
            }

            if (current == '-' && index + 1 < text.Length && text[index + 1] == '>')
            {
                index += index + 2 < text.Length && text[index + 2] == '>' ? 3 : 2;
                afterAccessor = true;
                afterJsonPath = false;
                afterCast = false;
                continue;
            }

            if (current == '#' && index + 1 < text.Length && text[index + 1] == '>')
            {
                index += index + 2 < text.Length && text[index + 2] == '>' ? 3 : 2;
                afterAccessor = false;
                afterJsonPath = true;
                afterCast = false;
                continue;
            }

            if (!char.IsWhiteSpace(current))
            {
                afterAccessor = false;
                afterJsonPath = false;
                afterCast = false;
            }

            index++;
        }
    }

    private static IEnumerable<string> ParsePostgresJsonPathElements(string literal)
    {
        var trimmed = literal.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '{' && trimmed[^1] == '}')
        {
            trimmed = trimmed[1..^1];
        }

        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (inQuotes)
            {
                if (c == '\\' && i + 1 < trimmed.Length)
                {
                    current.Append(trimmed[++i]);
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                var segment = current.ToString().Trim();
                if (segment.Length > 0)
                {
                    yield return segment;
                }

                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        var last = current.ToString().Trim();
        if (last.Length > 0)
        {
            yield return last;
        }
    }

    // Reads a delimited token starting at text[index] (the opening delimiter); a doubled
    // closing delimiter is an escaped character. Advances past the closing delimiter, or to the
    // end of the text when the token is unterminated.
    private static string ReadDelimited(string text, ref int index, char close)
    {
        var value = new StringBuilder();
        index++;
        while (index < text.Length)
        {
            var current = text[index];
            if (current == close)
            {
                if (index + 1 < text.Length && text[index + 1] == close && close != ']')
                {
                    value.Append(current);
                    index += 2;
                    continue;
                }

                index++;
                return value.ToString();
            }

            value.Append(current);
            index++;
        }

        return value.ToString();
    }
}
