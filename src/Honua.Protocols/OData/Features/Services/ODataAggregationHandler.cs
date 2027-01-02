// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataAggregationHandler
{
    private static readonly object _everyRow = new();

    private readonly IFeatureReader _featureReader;
    private readonly IStreamingFeatureStore? _streamingFeatureStore;
    private readonly ODataQueryService _queryService;
    private readonly int _maxInputRows;

    public ODataAggregationHandler(
        IFeatureReader featureReader,
        IStreamingFeatureStore? streamingFeatureStore,
        ODataQueryService queryService,
        int maxInputRows = 10000)
    {
        _featureReader = featureReader;
        _streamingFeatureStore = streamingFeatureStore;
        _queryService = queryService;
        _maxInputRows = Math.Clamp(maxInputRows, 1, 100000);
    }

    [RequiresPublishedLayerScope]
    private async Task<ODataAggregationResult> ExecuteAggregationAsync(
        ODataAggregationRequest request,
        CancellationToken cancellationToken)
    {
        var layerId = request.LayerId;
        var resource = request.Resource;
        var applyExpression = request.ApplyExpression;
        var filter = request.Filter;
        var baseUrl = request.BaseUrl;
        var publicLayerId = request.PublicLayerId;
        var bbox = request.Bbox;
        ArgumentNullException.ThrowIfNull(resource);

        var segments = SplitApplyTransforms(applyExpression);
        var query = ApplyBboxFilter(ApplyODataFilter(new FeatureQuery { Limit = _maxInputRows + 1 }, filter, resource, publicLayerId), bbox, resource);

        var hiddenFields = resource.HiddenSchemaFieldNames();

        // The terminal (last) transform decides whether the result is an aggregation or features.
        // Only leading filter(...) transforms are supported before the terminal transform;
        // rejecting other non-terminal transforms avoids silently dropping groupby/compute/aggregate stages.
        var parsedSegments = segments.Select(ParseApplyExpression).ToArray();
        for (var i = 0; i < parsedSegments.Length - 1; i++)
        {
            if (parsedSegments[i].Type != AggregationType.Filter)
            {
                throw new ArgumentException(
                    $"Unsupported $apply transformation pipeline: only leading filter(...) transforms may precede '{segments[^1]}'.");
            }
        }

        var terminal = parsedSegments[^1];
        foreach (var parsed in parsedSegments)
        {
            ValidateNoHiddenFields(parsed, hiddenFields);
        }

        foreach (var parsed in parsedSegments.Where(parsed => parsed.Type == AggregationType.Filter && !string.IsNullOrWhiteSpace(parsed.FilterExpression)))
        {
            // filter() narrows rows before aggregation; apply every filter segment to the query
            // (a trailing filter-only pipeline then simply returns the filtered features).
            query = ApplyODataFilter(query, parsed.FilterExpression, resource, publicLayerId);
        }

        var decimalInputs = DecimalInputFields(terminal, resource);
        var resolvedPublicLayerId = publicLayerId ?? layerId;
        object[] aggregatedValues;
        if (await TryExecuteStatisticsAsync(BuildStatisticsRequest((layerId, query), (terminal, resource)), cancellationToken).ConfigureAwait(false) is { } pushedDown)
        {
            aggregatedValues = pushedDown;
        }
        else if (_streamingFeatureStore != null && terminal.Type is AggregationType.Aggregate or AggregationType.GroupBy)
        {
            var stream = BoundInputAsync(_streamingFeatureStore.StreamFeaturesAsync(layerId, query, cancellationToken), cancellationToken);
            aggregatedValues = await ApplyAggregationStreamingAsync(WithCanonicalDecimalsAsync(stream, decimalInputs), terminal, resolvedPublicLayerId);
        }
        else
        {
            // Fallback to in-memory aggregation for non-aggregate/groupby operations
            var result = await _featureReader.QueryAsync(layerId, query, cancellationToken);
            if (result.Items.Length > _maxInputRows || result.HasMoreResults)
            {
                throw InputLimitExceeded();
            }
            aggregatedValues = ApplyAggregation(
                result.Items.Select(feature => WithCanonicalDecimals(feature, decimalInputs)),
                terminal,
                (hiddenFields, resolvedPublicLayerId, resource));
        }

        return new ODataAggregationResult
        {
            Context = $"{baseUrl}/odata/$metadata#Features",
            Value = WithDeclaredTypes(aggregatedValues, (terminal, resource))
        };
    }

    private static FeatureQuery ApplyBboxFilter(FeatureQuery query, BoundingBox? bbox, MetadataV2Object resource)
        => bbox is { } box
            ? query with
            {
                SpatialFilter = SpatialFilterHelpers.CreateBboxSpatialFilter(
                    box.MinX,
                    box.MinY,
                    box.MaxX,
                    box.MaxY,
                    box.SpatialReferenceId ?? resource.ReadSrid() ?? 4326)
            }
            : query;

    // Grouping and countdistinct compare values by key, so equal exact decimals spelled with different
    // scales, such as 1.0 and 1.00, are given one spelling before they are aggregated.
    internal static Feature WithCanonicalDecimals(Feature feature, IReadOnlyCollection<string> decimalFields)
    {
        var attributes = feature.Attributes;
        foreach (var field in decimalFields)
        {
            var matchKey = FindAttributeKey(attributes, field);
            if (matchKey is not null && attributes[matchKey] is string text && ODataDecimalText.Parse(text) is { } exact)
            {
                attributes = attributes.SetItem(matchKey, exact.ToString());
            }
        }

        return decimalFields.Count == 0 ? feature : feature with { Attributes = attributes };
    }

    private static async IAsyncEnumerable<Feature> WithCanonicalDecimalsAsync(
        IAsyncEnumerable<Feature> features,
        IReadOnlyCollection<string> decimalFields)
    {
        await foreach (var feature in features.ConfigureAwait(false))
        {
            yield return WithCanonicalDecimals(feature, decimalFields);
        }
    }

    private static string[] DecimalInputFields(ParsedAggregation terminal, MetadataV2Object resource)
    {
        var decimalFields = ODataDecimalText.FieldsOf(resource);
        return (terminal.GroupByFields ?? [])
            .Concat((terminal.Aggregates ?? []).Select(aggregate => aggregate.Field))
            .Select(field => resource.FindVisibleSchemaField(field)?.Name ?? field)
            .Where(decimalFields.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async IAsyncEnumerable<Feature> BoundInputAsync(
        IAsyncEnumerable<Feature> features,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var count = 0;
        await foreach (var feature in features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > _maxInputRows)
            {
                throw InputLimitExceeded();
            }

            yield return feature;
        }
    }

    private Honua.Core.Exceptions.ValidationException InputLimitExceeded() => new(
        $"$apply exceeds the maximum input row count of {_maxInputRows}. Narrow the input with a leading filter() transformation.");

    public static IReadOnlyList<string> SplitApplyTransforms(string applyExpression)
    {
        ArgumentNullException.ThrowIfNull(applyExpression);
        if (applyExpression.Length > MaxApplyExpressionLength)
        {
            throw new ArgumentException($"$apply expression exceeds the maximum length of {MaxApplyExpressionLength} characters.");
        }

        var segments = new List<string>();
        var depth = 0;
        var inQuote = false;
        var start = 0;
        for (var i = 0; i < applyExpression.Length; i++)
        {
            var c = applyExpression[i];
            if (c == '\'')
            {
                inQuote = !inQuote;
            }
            else if (!inQuote && c == '(')
            {
                depth++;
            }
            else if (!inQuote && c == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (!inQuote && c == '/' && depth == 0)
            {
                segments.Add(applyExpression[start..i]);
                start = i + 1;
            }
        }

        segments.Add(applyExpression[start..]);

        var trimmed = segments
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

        // A blank or all-slash expression still yields one (empty-after-trim) segment for the
        // parser to reject with a clear "Unsupported $apply expression" rather than crashing here.
        return trimmed.Count > 0 ? trimmed : new List<string> { applyExpression.Trim() };
    }

    public static ParsedAggregation ParseApplyExpression(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression.Length > MaxApplyExpressionLength)
        {
            throw new ArgumentException($"$apply expression exceeds the maximum length of {MaxApplyExpressionLength} characters.");
        }

        var trimmed = expression.Trim();
        try
        {
            if (TryParseAggregateOrGroupBy(trimmed) is { } aggregated)
            {
                return aggregated;
            }

            if (TryParseFilterOrCompute(trimmed) is { } transformed)
            {
                return transformed;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            throw new ArgumentException("The $apply expression is too complex to evaluate.");
        }

        throw new ArgumentException($"Unsupported $apply expression: {expression}");
    }

    private static List<AggregateExpression> ParseAggregateExpressions(string aggregatesString)
    {
        var aggregates = new List<AggregateExpression>();

        // Split by comma, but be careful about nested parentheses
        var parts = SplitAggregateExpressions(aggregatesString);

        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0)
            {
                throw new ArgumentException("aggregate contains an empty expression segment.");
            }

            try
            {
                // Pattern: field with function as alias
                // Example: population with sum as TotalPop
                var withAsMatch = AggregateWithAsRegex().Match(trimmed);
                if (withAsMatch.Success
                    && HasOnlyIdentifierCharacters(withAsMatch.Groups[1].Value)
                    && HasOnlyIdentifierCharacters(withAsMatch.Groups[3].Value))
                {
                    aggregates.Add(new AggregateExpression
                    {
                        Field = withAsMatch.Groups[1].Value,
                        Function = withAsMatch.Groups[2].Value.ToLowerInvariant(),
                        Alias = withAsMatch.Groups[3].Value
                    });
                    continue;
                }

                // Pattern: $count as alias
                // Example: $count as TotalCount
                var countMatch = AggregateCountAsRegex().Match(trimmed);
                if (countMatch.Success && HasOnlyIdentifierCharacters(countMatch.Groups[1].Value))
                {
                    aggregates.Add(new AggregateExpression
                    {
                        Field = "*",
                        Function = "count",
                        Alias = countMatch.Groups[1].Value
                    });
                    continue;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                throw new ArgumentException("The $apply expression is too complex to evaluate.");
            }

            throw new ArgumentException($"Unsupported aggregate expression: {part}");
        }

        return aggregates;
    }

    private static List<string> SplitAggregateExpressions(string input)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var depth = 0;
        var trimmedInput = input.Trim();

        foreach (var c in input)
        {
            if (c == '(')
            {
                depth++;
                current.Append(c);
            }
            else if (c == ')')
            {
                depth--;
                current.Append(c);
            }
            else if (c == ',' && depth == 0)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        if (trimmedInput.EndsWith(','))
        {
            result.Add(string.Empty);
        }

        return result;
    }

    private static object[] ApplyAggregation(
        IEnumerable<Feature> features,
        ParsedAggregation aggregation,
        (IReadOnlySet<string> HiddenFields, int PublicLayerId, MetadataV2Object Resource) options)
    {
        var (hiddenFields, publicLayerId, resource) = options;
        var aggregates = aggregation.Aggregates ?? ImmutableArray<AggregateExpression>.Empty;
        switch (aggregation.Type)
        {
            case AggregationType.Aggregate:
                var accumulators = CreateAccumulators(aggregates);
                foreach (var feature in features)
                {
                    UpdateAccumulators(accumulators, feature, publicLayerId);
                }

                return new object[] { AccumulatorResults(accumulators) };

            case AggregationType.GroupBy:
                var groups = new GroupAggregation(aggregation.GroupByFields ?? ImmutableArray<string>.Empty, aggregates, publicLayerId);
                foreach (var feature in features)
                {
                    groups.Add(feature);
                }

                return groups.ToResults();

            case AggregationType.Filter:
                return features.Select(f => (object)FeatureToDictionary(f, publicLayerId, hiddenFields)).ToArray();

            case AggregationType.Compute:
                return ApplyCompute(features.ToList(), aggregation.FilterExpression ?? "", (hiddenFields, publicLayerId, resource));

            default:
                throw new ArgumentException($"Unsupported aggregation type: {aggregation.Type}");
        }
    }

    private static async Task<object[]> ApplyAggregationStreamingAsync(
        IAsyncEnumerable<Feature> features,
        ParsedAggregation aggregation,
        int publicLayerId)
    {
        var aggregates = aggregation.Aggregates ?? ImmutableArray<AggregateExpression>.Empty;
        switch (aggregation.Type)
        {
            case AggregationType.Aggregate:
                var accumulators = CreateAccumulators(aggregates);
                await foreach (var feature in features)
                {
                    UpdateAccumulators(accumulators, feature, publicLayerId);
                }

                return new object[] { AccumulatorResults(accumulators) };

            case AggregationType.GroupBy:
                var groups = new GroupAggregation(aggregation.GroupByFields ?? ImmutableArray<string>.Empty, aggregates, publicLayerId);
                await foreach (var feature in features)
                {
                    groups.Add(feature);
                }

                return groups.ToResults();

            default:
                throw new ArgumentException($"Unsupported aggregation type: {aggregation.Type}");
        }
    }

    private static List<AggregateAccumulator> CreateAccumulators(ImmutableArray<AggregateExpression> aggregates)
        => aggregates.Select(aggregate => new AggregateAccumulator(aggregate)).ToList();

    private static void UpdateAccumulators(List<AggregateAccumulator> accumulators, Feature feature, int publicLayerId)
    {
        foreach (var accumulator in accumulators)
        {
            accumulator.Add(accumulator.Field == "*" ? _everyRow : GetFieldValue(feature, accumulator.Field, publicLayerId));
        }
    }

    private static Dictionary<string, object?> AccumulatorResults(List<AggregateAccumulator> accumulators)
        => WriteResults(new Dictionary<string, object?>(), accumulators);

    private static Dictionary<string, object?> WriteResults(
        Dictionary<string, object?> row,
        List<AggregateAccumulator> accumulators)
    {
        foreach (var accumulator in accumulators)
        {
            row[accumulator.Alias] = accumulator.GetResult();
        }

        return row;
    }

    private static object[] ApplyCompute(
        List<Feature> features,
        string computeExpression,
        (IReadOnlySet<string> HiddenFields, int PublicLayerId, MetadataV2Object Resource) options)
    {
        var expressions = ODataApplyFieldRules.ValidateCompute(computeExpression, options.Resource);

        return features.Select(f =>
        {
            var dict = FeatureToDictionary(f, options.PublicLayerId, options.HiddenFields);
            ODataComputeService.ApplyCompute(dict, expressions);
            return (object)dict;
        }).ToArray();
    }

    private static string GetValueKey(object? value)
    {
        var builder = new StringBuilder(16);
        AppendKeyPart(builder, value);
        return builder.ToString();
    }

    private static string GetGroupKey(Feature feature, ImmutableArray<string> fields, int publicLayerId)
    {
        var builder = new StringBuilder(fields.Length * 16);
        foreach (var field in fields)
        {
            AppendKeyPart(builder, GetFieldValue(feature, field, publicLayerId));
        }

        return builder.ToString();
    }

    private static object? GetFieldValue(Feature feature, string field, int publicLayerId)
    {
        if (field.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            return feature.Id;
        }

        if (field.Equals(ODataApplyFieldRules.LayerIdPseudoField, StringComparison.OrdinalIgnoreCase))
        {
            return publicLayerId;
        }

        if (feature.Attributes.TryGetValue(field, out var value))
        {
            return value;
        }

        var matchKey = FindAttributeKey(feature.Attributes, field);
        return matchKey is not null ? feature.Attributes[matchKey] : null;
    }

    private static string? FindAttributeKey(ImmutableDictionary<string, object?> attributes, string field)
    {
        if (attributes.ContainsKey(field))
        {
            return field;
        }

        foreach (var key in attributes.Keys)
        {
            if (string.Equals(key, field, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    // Equal numbers count once whatever their CLR type, so a long 1 and a double 1.0 are one distinct value.
    internal static string GetDistinctKey(object value) => value switch
    {
        string => GetValueKey(value),
        int or long or short => WholeNumberKey(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } element
            when element.TryGetInt64(out var whole) => WholeNumberKey(whole),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } element
            when IsExactDecimalLiteral(element) && element.TryGetDecimal(out var exact) => DecimalKey(exact),
        decimal exact => DecimalKey(exact),
        _ when NumericValue(value) is { } number => NumberKey(number),
        _ => GetValueKey(value)
    };

    // A plain literal of at most 28 digits parses into System.Decimal without rounding.
    private static bool IsExactDecimalLiteral(System.Text.Json.JsonElement element)
    {
        var text = element.GetRawText();
        return text.Length <= 28 && !text.Contains('e', StringComparison.OrdinalIgnoreCase);
    }

    private static string NumberKey(double number)
        => double.IsInteger(number) && number >= long.MinValue && number < long.MaxValue
            ? WholeNumberKey((long)number)
            : "n:" + number.ToString("R", CultureInfo.InvariantCulture);

    private static string DecimalKey(decimal number)
        => number == decimal.Truncate(number) && number >= long.MinValue && number <= long.MaxValue
            ? WholeNumberKey((long)number)
            : "n:" + number.ToString("G29", CultureInfo.InvariantCulture);

    private static string WholeNumberKey(long number) => "n:" + number.ToString(CultureInfo.InvariantCulture);

    private static double? NumericValue(object value)
    {
        var number = value switch
        {
            int i => i,
            long l => l,
            short sh => sh,
            float f => f,
            double d => d,
            decimal dec => (double)dec,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number => je.GetDouble(),
            _ => double.NaN
        };
        return double.IsFinite(number) ? number : null;
    }

    private static void AppendKeyPart(StringBuilder builder, object? value)
    {
        if (value == null)
        {
            AppendKey(builder, "null", "");
            return;
        }

        switch (value)
        {
            case string s:
                AppendKey(builder, "s", s);
                return;
            case int i:
                AppendKey(builder, "i", i.ToString(CultureInfo.InvariantCulture));
                return;
            case long l:
                AppendKey(builder, "l", l.ToString(CultureInfo.InvariantCulture));
                return;
            case float f:
                AppendKey(builder, "f", f.ToString("R", CultureInfo.InvariantCulture));
                return;
            case double d:
                AppendKey(builder, "d", d.ToString("R", CultureInfo.InvariantCulture));
                return;
            case decimal dec:
                AppendKey(builder, "m", dec.ToString(CultureInfo.InvariantCulture));
                return;
            case bool b:
                AppendKey(builder, "b", b ? "1" : "0");
                return;
            case DateTime dt:
                AppendKey(builder, "dt", dt.ToString("O", CultureInfo.InvariantCulture));
                return;
            case DateTimeOffset dto:
                AppendKey(builder, "dto", dto.ToString("O", CultureInfo.InvariantCulture));
                return;
            case System.Text.Json.JsonElement je:
                AppendKey(builder, "j", je.GetRawText());
                return;
            default:
                AppendKey(builder, "o", value.ToString() ?? "");
                return;
        }
    }

    private static void AppendKey(StringBuilder builder, string type, string value)
    {
        builder.Append(type);
        builder.Append(':');
        builder.Append(value.Length.ToString(CultureInfo.InvariantCulture));
        builder.Append(':');
        builder.Append(value);
        builder.Append('|');
    }

    private sealed class GroupAggregation(
        ImmutableArray<string> groupByFields,
        ImmutableArray<AggregateExpression> aggregates,
        int publicLayerId)
    {
        private readonly Dictionary<string, (Dictionary<string, object?> Values, List<AggregateAccumulator> Accumulators)> _groups = new();

        public void Add(Feature feature)
        {
            var key = GetGroupKey(feature, groupByFields, publicLayerId);
            if (!_groups.TryGetValue(key, out var group))
            {
                var values = new Dictionary<string, object?>();
                foreach (var field in groupByFields)
                {
                    values[field] = GetFieldValue(feature, field, publicLayerId);
                }

                group = (values, CreateAccumulators(aggregates));
                _groups[key] = group;
            }

            UpdateAccumulators(group.Accumulators, feature, publicLayerId);
        }

        public object[] ToResults()
            => _groups.Values.Select(group => (object)WriteResults(group.Values, group.Accumulators)).ToArray();
    }

    private static Dictionary<string, object?> FeatureToDictionary(
        Feature feature,
        int publicLayerId,
        IReadOnlySet<string>? hiddenFields = null)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ObjectId"] = feature.Id,
            ["LayerId"] = publicLayerId
        };

        foreach (var kvp in feature.Attributes)
        {
            if (FeatureAttributeVisibility.IsInternalAttribute(kvp.Key) ||
                kvp.Key.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) ||
                kvp.Key.Equals(ODataApplyFieldRules.LayerIdPseudoField, StringComparison.OrdinalIgnoreCase) ||
                (hiddenFields is not null && hiddenFields.Contains(kvp.Key)))
            {
                continue;
            }

            dict[kvp.Key] = kvp.Value;
        }

        return dict;
    }

    private FeatureQuery ApplyODataFilter(FeatureQuery query, string? filterExpression, MetadataV2Object resource, int? publicLayerId)
    {
        if (string.IsNullOrWhiteSpace(filterExpression))
        {
            return query;
        }

        var sqlFragment = _queryService.ConvertODataFilterToSqlFragment(filterExpression, resource, publicLayerId);
        return ODataSqlFragmentMergeHelper.Merge(query, sqlFragment);
    }
}
