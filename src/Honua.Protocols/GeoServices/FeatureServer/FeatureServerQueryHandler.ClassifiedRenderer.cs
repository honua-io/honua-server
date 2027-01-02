// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Shared.Services;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerQueryHandler
{
    private const int MaxClassBreakCount = 32;
    private const int MaxUniqueValueCount = 256;
    private const int MaxUniqueValueFields = 3;

    // Quantile/natural-breaks classification materializes the field values in
    // memory; bound the scan so a single generateRenderer request cannot pull an
    // arbitrarily large layer into memory.
    private const int MaxClassificationValueCount = 100_000;

    // Fisher-Jenks dynamic programming is O(n^2 * breakCount); evenly downsample
    // the sorted values above this size so the CPU cost stays bounded while the
    // break boundaries remain a close approximation.
    private const int MaxNaturalBreaksInputCount = 2_500;

    // Categorical color ramp (GSR-style RGBA, alpha 255). The renderer varies
    // the symbol color across this ramp; fills are emitted with a reduced alpha
    // so polygon outlines remain visible.
    private static readonly int[][] RendererColorRamp =
    [
        [ 31, 119, 180 ],
        [ 255, 127, 14 ],
        [ 44, 160, 44 ],
        [ 214, 39, 40 ],
        [ 148, 103, 189 ],
        [ 140, 86, 75 ],
        [ 227, 119, 194 ],
        [ 127, 127, 127 ],
        [ 188, 189, 34 ],
        [ 23, 190, 207 ],
    ];

    public async Task<IResult> HandleGenerateClassifiedRendererAsync(
        string serviceId,
        int layerId,
        RendererClassification classification,
        MetadataV2GeometryType geometryType,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var (classificationDef, where) = classification;
        var requiredProtocol = string.IsNullOrWhiteSpace(classification.RequiredProtocol)
            ? FeatureServerProtocol
            : classification.RequiredProtocol;
        var (layerContext, validationError) = await ResolveQueryLayerContextV2Async(
            serviceId,
            layerId,
            context,
            requiredProtocol,
            cancellationToken).ConfigureAwait(false);
        if (validationError != null)
        {
            return validationError;
        }

        var queryLayer = layerContext!;
        using var layerScope = LayerDefinitionFilterScope.Push(queryLayer.Publication);

        var (filter, whereError) = TranslateRendererWhere(where, queryLayer.Resource, context);
        if (whereError != null)
        {
            return whereError;
        }

        if (classificationDef.ValueKind != JsonValueKind.Object
            || !classificationDef.TryGetProperty("type", out var typeElement)
            || typeElement.ValueKind != JsonValueKind.String)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid classificationDef",
                ["classificationDef.type must be 'classBreaksDef' or 'uniqueValueDef'."]);
        }

        var classificationType = typeElement.GetString();
        if (string.Equals(classificationType, "classBreaksDef", StringComparison.OrdinalIgnoreCase))
        {
            return await BuildClassBreaksRendererAsync(
                new FilteredLayer(queryLayer, filter), classificationDef, geometryType, context, serviceId, layerId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.Equals(classificationType, "uniqueValueDef", StringComparison.OrdinalIgnoreCase))
        {
            return await BuildUniqueValueRendererAsync(
                new FilteredLayer(queryLayer, filter), classificationDef, geometryType, context, serviceId, layerId, cancellationToken)
                .ConfigureAwait(false);
        }

        return StandardErrorHelpers.CreateBadRequest(context,
            "Unsupported classificationDef type",
            [$"Unsupported classificationDef.type '{classificationType}'. Supported: classBreaksDef, uniqueValueDef."]);
    }

    [RequiresPublishedLayerScope]
    private async Task<IResult> BuildClassBreaksRendererAsync(
        FilteredLayer layer,
        JsonElement classificationDef,
        MetadataV2GeometryType geometryType,
        HttpContext context,
        string serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        if (!TryGetStringProperty(classificationDef, "classificationField", out var classificationField))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid classificationDef",
                ["classBreaksDef requires a 'classificationField'."]);
        }

        if (!TryResolveNumericField(layer.Context.Resource, classificationField, out var resolvedField))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid classificationField",
                [$"Field '{classificationField}' does not exist or is not numeric on the layer."]);
        }

        classificationField = resolvedField.Name;
        var fieldType = resolvedField.Type;

        string? normalizationField = null;
        if (TryGetStringProperty(classificationDef, "normalizationField", out var normField))
        {
            if (!TryResolveNumericField(layer.Context.Resource, normField, out var resolvedNormField))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid normalizationField",
                    [$"Field '{normField}' does not exist or is not numeric on the layer."]);
            }

            normalizationField = resolvedNormField.Name;
        }

        var breakCount = 5;
        if (classificationDef.TryGetProperty("breakCount", out var breakCountElement)
            && breakCountElement.ValueKind == JsonValueKind.Number
            && breakCountElement.TryGetInt32(out var parsedBreakCount))
        {
            breakCount = parsedBreakCount;
        }

        if (breakCount < 1 || breakCount > MaxClassBreakCount)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid breakCount",
                [$"breakCount must be between 1 and {MaxClassBreakCount}."]);
        }

        var method = ClassificationMethod.EqualInterval;
        if (TryGetStringProperty(classificationDef, "classificationMethod", out var methodName)
            && !TryParseClassificationMethod(methodName, out method))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Unsupported classificationMethod",
                [$"Unsupported classificationMethod '{methodName}'. Supported: esriClassifyEqualInterval, esriClassifyQuantile, esriClassifyNaturalBreaks, esriClassifyStandardDeviation."]);
        }

        double[] breaks;
        double minValue;
        try
        {
            (minValue, breaks) = normalizationField is not null
                ? await ComputeNormalizedClassBreaksAsync(
                    layer,
                    new NormalizedClassBreakSpec
                    {
                        ClassificationField = classificationField,
                        NormalizationField = normalizationField,
                        FieldType = fieldType,
                        Method = method,
                        BreakCount = breakCount
                    },
                    cancellationToken)
                    .ConfigureAwait(false)
                : await ComputeClassBreaksAsync(
                    layer, classificationField, fieldType, method, breakCount, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (IsClientSafeInvalidOperation(ex))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid classification", [ex.Message]);
        }

        if (breaks.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Insufficient data",
                ["The layer has no non-null values for the classification field; cannot generate class breaks."]);
        }

        var classBreakInfos = new Dictionary<string, object?>[breaks.Length];
        var previous = minValue;
        for (var i = 0; i < breaks.Length; i++)
        {
            var max = breaks[i];
            var color = RampColor(i, breaks.Length);
            classBreakInfos[i] = new Dictionary<string, object?>
            {
                ["classMinValue"] = previous,
                ["classMaxValue"] = max,
                ["label"] = FormatRangeLabel(previous, max),
                ["symbol"] = RendererSymbols.Build(geometryType, color, fillAlpha: 130)
            };
            previous = max;
        }

        var renderer = new Dictionary<string, object?>
        {
            ["type"] = "classBreaks",
            ["field"] = classificationField,
            ["classificationMethod"] = ToEsriMethodName(method),
            ["minValue"] = minValue,
            ["classBreakInfos"] = classBreakInfos
        };

        if (normalizationField is not null)
        {
            renderer["normalizationType"] = "esriNormalizeByField";
            renderer["normalizationField"] = normalizationField;
        }

        FeatureServerLog.QueryExecuted(_logger, "generateRenderer.classBreaks", serviceId, layerId, 0);
        return Results.Json(renderer, FeatureServerJsonContext.Default.DictionaryStringObject, contentType: "application/json");
    }

    [RequiresPublishedLayerScope]
    private async Task<IResult> BuildUniqueValueRendererAsync(
        FilteredLayer layer,
        JsonElement classificationDef,
        MetadataV2GeometryType geometryType,
        HttpContext context,
        string serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        if (!classificationDef.TryGetProperty("uniqueValueFields", out var fieldsElement)
            || fieldsElement.ValueKind != JsonValueKind.Array)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid classificationDef",
                ["uniqueValueDef requires a 'uniqueValueFields' array with 1 to 3 fields."]);
        }

        var fields = new List<string>();
        var typedFields = new List<(string Name, MetadataV2FieldType Type)>();
        foreach (var element in fieldsElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid uniqueValueFields",
                    ["uniqueValueFields must contain field-name strings."]);
            }

            var fieldName = element.GetString();
            if (string.IsNullOrWhiteSpace(fieldName) || !TryResolveField(layer.Context.Resource, fieldName, out var resolvedField))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid uniqueValueFields",
                    [$"Field '{fieldName}' does not exist on the layer."]);
            }

            fields.Add(resolvedField.Name);
            typedFields.Add((resolvedField.Name, resolvedField.Type));
        }

        if (fields.Count == 0 || fields.Count > MaxUniqueValueFields)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid uniqueValueFields",
                ["uniqueValueFields must contain between 1 and 3 fields."]);
        }

        var (delimiter, delimiterError) = ResolveFieldDelimiter(classificationDef);
        if (delimiterError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid fieldDelimiter", [delimiterError]);
        }

        ImmutableArray<ImmutableArray<string?>> distinctRows;
        try
        {
            distinctRows = await ComputeDistinctValuesAsync(layer, typedFields, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (IsClientSafeInvalidOperation(ex))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid classification", [ex.Message]);
        }

        var uniqueValueInfos = new Dictionary<string, object?>[distinctRows.Length];
        for (var i = 0; i < distinctRows.Length; i++)
        {
            var row = distinctRows[i];
            var value = string.Join(delimiter, row.Select(static v => v ?? string.Empty));
            var color = RampColor(i, distinctRows.Length);
            uniqueValueInfos[i] = new Dictionary<string, object?>
            {
                ["value"] = value,
                ["label"] = value,
                ["symbol"] = RendererSymbols.Build(geometryType, color, fillAlpha: 130)
            };
        }

        var renderer = new Dictionary<string, object?>
        {
            ["type"] = "uniqueValue",
            ["field1"] = fields[0],
            ["field2"] = fields.Count > 1 ? fields[1] : null,
            ["field3"] = fields.Count > 2 ? fields[2] : null,
            ["fieldDelimiter"] = delimiter,
            ["uniqueValueInfos"] = uniqueValueInfos
        };

        FeatureServerLog.QueryExecuted(_logger, "generateRenderer.uniqueValue", serviceId, layerId, 0);
        return Results.Json(renderer, FeatureServerJsonContext.Default.DictionaryStringObject, contentType: "application/json");
    }

    internal const int MaxFieldDelimiterLength = 16;

    internal static (string Delimiter, string? Error) ResolveFieldDelimiter(JsonElement classificationDef)
    {
        if (!TryGetStringProperty(classificationDef, "fieldDelimiter", out var parsed) || parsed.Length == 0)
        {
            return (",", null);
        }

        return parsed.Length <= MaxFieldDelimiterLength
            ? (parsed, null)
            : (string.Empty, $"fieldDelimiter must be at most {MaxFieldDelimiterLength} characters.");
    }

    [RequiresPublishedLayerScope]
    private async Task<(double MinValue, double[] Breaks)> ComputeClassBreaksAsync(
        FilteredLayer layer,
        string classificationField,
        MetadataV2FieldType fieldType,
        ClassificationMethod method,
        int breakCount,
        CancellationToken cancellationToken)
    {
        var statisticsQuery = new FeatureQuery
        {
            Where = layer.Filter.Where,
            SqlFilter = layer.Filter.SqlFilter,
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Min, OnStatisticField = classificationField, OutStatisticFieldName = "min_value", FieldType = fieldType },
                new StatisticDefinition { StatisticType = StatisticType.Max, OnStatisticField = classificationField, OutStatisticFieldName = "max_value", FieldType = fieldType },
                new StatisticDefinition { StatisticType = StatisticType.Avg, OnStatisticField = classificationField, OutStatisticFieldName = "avg_value", FieldType = fieldType },
                new StatisticDefinition { StatisticType = StatisticType.Stddev, OnStatisticField = classificationField, OutStatisticFieldName = "stddev_value", FieldType = fieldType },
                new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = classificationField, OutStatisticFieldName = "count_value", FieldType = fieldType }
            ]
        };

        var statisticsRows = await _queryExecutor.QueryStatisticsAsync(
            layer.Context.Service,
            layer.Context.Resource,
            layer.Context.Publication,
            layer.Context.StorageLayerId,
            statisticsQuery,
            cancellationToken).ConfigureAwait(false);

        if (statisticsRows.IsDefaultOrEmpty)
        {
            return (0d, []);
        }

        var stats = statisticsRows[0];
        var count = (long)(ToDouble(GetStat(stats, "count_value")) ?? 0d);
        if (count <= 0)
        {
            return (0d, []);
        }

        var min = ToDouble(GetStat(stats, "min_value"));
        var max = ToDouble(GetStat(stats, "max_value"));
        if (!min.HasValue || !max.HasValue)
        {
            return (0d, []);
        }

        if (max.Value <= min.Value)
        {
            // Degenerate range: a single class covering the only value.
            return (min.Value, [max.Value]);
        }

        switch (method)
        {
            case ClassificationMethod.EqualInterval:
                return (min.Value, BuildEqualIntervalBreaks(min.Value, max.Value, breakCount));

            case ClassificationMethod.StandardDeviation:
                {
                    var avg = ToDouble(GetStat(stats, "avg_value"));
                    var stddev = ToDouble(GetStat(stats, "stddev_value"));
                    if (!avg.HasValue || !stddev.HasValue || stddev.Value <= 0)
                    {
                        // Fall back to equal interval when stddev is unavailable/zero.
                        return (min.Value, BuildEqualIntervalBreaks(min.Value, max.Value, breakCount));
                    }

                    return (min.Value, BuildStandardDeviationBreaks(min.Value, max.Value, avg.Value, stddev.Value));
                }

            case ClassificationMethod.Quantile:
            case ClassificationMethod.NaturalBreaks:
                {
                    // These methods materialize every non-null field value in memory;
                    // reject oversized layers up front (message is client-safe via
                    // IsClientSafeInvalidOperation and maps to a 400).
                    if (count > MaxClassificationValueCount)
                    {
                        throw new InvalidOperationException(
                            $"Quantile and natural-breaks classification does not support layers with more than {MaxClassificationValueCount} features; use esriClassifyEqualInterval or esriClassifyStandardDeviation instead.");
                    }

                    var values = await MaterializeOrderedValuesAsync(layer, classificationField, cancellationToken)
                        .ConfigureAwait(false);
                    if (values.Length == 0)
                    {
                        return (min.Value, []);
                    }

                    var breaks = method == ClassificationMethod.Quantile
                        ? BuildQuantileBreaks(values, breakCount)
                        : BuildNaturalBreaks(values, breakCount);
                    return (values[0], breaks);
                }

            default:
                return (min.Value, BuildEqualIntervalBreaks(min.Value, max.Value, breakCount));
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<double[]> MaterializeOrderedValuesAsync(
        FilteredLayer layer,
        string classificationField,
        CancellationToken cancellationToken)
    {
        var query = new FeatureQuery
        {
            Where = layer.Filter.Where,
            SqlFilter = WithNonNullSqlFilter(layer, classificationField),
            OutFields = [classificationField],
            ExcludeAttributes = false,
            OrderBy = [new OrderByClause(classificationField, ascending: true)],
            Limit = MaxClassificationValueCount
        };

        var result = await _queryExecutor.QueryWithValidationAsync(
            layer.Context.Service,
            layer.Context.Resource,
            layer.Context.Publication,
            layer.Context.StorageLayerId,
            query,
            cancellationToken).ConfigureAwait(false);

        if (result.HasMoreResults)
        {
            throw new InvalidOperationException(
                $"Quantile and natural-breaks classification does not support layers with more than {MaxClassificationValueCount} features; use esriClassifyEqualInterval or esriClassifyStandardDeviation instead.");
        }

        return result.Items.IsDefaultOrEmpty
            ? []
            : ExtractSortedClassificationValues(result.Items, classificationField);
    }

    private static double[] ExtractSortedClassificationValues(
        ImmutableArray<Feature> items,
        string classificationField)
    {
        var values = items
            .Select(feature => feature.Attributes.TryGetValue(classificationField, out var raw) ? ToDouble(raw) : null)
            .Where(static value => value.HasValue)
            .Select(static value => value!.Value)
            .ToList();

        values.Sort();
        return [.. values];
    }

    [RequiresPublishedLayerScope]
    private async Task<ImmutableArray<ImmutableArray<string?>>> ComputeDistinctValuesAsync(
        FilteredLayer layer,
        List<(string Name, MetadataV2FieldType Type)> fields,
        CancellationToken cancellationToken)
    {
        var query = new FeatureQuery
        {
            Where = layer.Filter.Where,
            SqlFilter = layer.Filter.SqlFilter,
            OutFields = [.. fields.Select(static f => f.Name)],
            Distinct = true,
            OrderBy = [.. fields.Select(static f => new OrderByClause(f.Name, ascending: true))],
            // Providers that ignore Distinct return raw rows that are deduplicated
            // below; bound the scan so the request cannot materialize an
            // arbitrarily large layer in memory.
            Limit = MaxClassificationValueCount
        };

        var result = await _queryExecutor.QueryWithValidationAsync(
            layer.Context.Service,
            layer.Context.Resource,
            layer.Context.Publication,
            layer.Context.StorageLayerId,
            query,
            cancellationToken).ConfigureAwait(false);

        if (result.Items.IsDefaultOrEmpty)
        {
            return [];
        }

        var seen = new HashSet<ImmutableArray<string?>>(UniqueValueRowComparer.Instance);
        var rows = ImmutableArray.CreateBuilder<ImmutableArray<string?>>();
        foreach (var feature in result.Items)
        {
            var rowValues = ExtractDistinctRow(feature, fields);
            if (!seen.Add(rowValues))
            {
                continue;
            }

            if (rows.Count >= MaxUniqueValueCount)
            {
                throw new InvalidOperationException(
                    $"Unique-value classification does not support more than {MaxUniqueValueCount} distinct values.");
            }

            rows.Add(rowValues);
        }

        if (result.HasMoreResults)
        {
            throw new InvalidOperationException(
                $"Unique-value classification does not support layers exceeding the {MaxClassificationValueCount}-row scan limit.");
        }

        return rows.ToImmutable();
    }

    private static ImmutableArray<string?> ExtractDistinctRow(
        Feature feature,
        List<(string Name, MetadataV2FieldType Type)> fields)
    {
        var row = ImmutableArray.CreateBuilder<string?>(fields.Count);
        foreach (var (fieldName, fieldType) in fields)
        {
            row.Add(feature.Attributes.TryGetValue(fieldName, out var raw)
                ? FormatValueForField(raw, fieldType)
                : null);
        }

        return row.ToImmutable();
    }

    internal static string? FormatValueForField(object? value, MetadataV2FieldType fieldType)
    {
        if (value is null)
        {
            return null;
        }

        var wireValue = GeoServicesAttributeProjection.ToWireValue(value);
        if (wireValue is null)
        {
            return null;
        }

        if (fieldType == MetadataV2FieldType.Boolean &&
            GeoServicesFieldConventions.ConvertBooleanToSmallInteger(wireValue) is { } booleanSmallInt)
        {
            return booleanSmallInt.ToString(CultureInfo.InvariantCulture);
        }

        if (GeoServicesFieldConventions.TryConvertTemporalValue(wireValue, fieldType, out var temporalValue))
        {
            return FormatValue(temporalValue);
        }

        return FormatValue(wireValue);
    }

    internal static double[] BuildEqualIntervalBreaks(double min, double max, int breakCount)
    {
        var breaks = new double[breakCount];
        var step = (max - min) / breakCount;
        for (var i = 0; i < breakCount; i++)
        {
            // A range too wide for max - min interpolates between the bounds, which cannot overflow.
            var fraction = (double)(i + 1) / breakCount;
            breaks[i] = i == breakCount - 1 ? max
                : double.IsFinite(step) ? min + (step * (i + 1))
                : (min * (1 - fraction)) + (max * fraction);
        }

        return breaks;
    }

    private static double[] BuildStandardDeviationBreaks(double min, double max, double avg, double stddev)
    {
        // Classic 1-stddev interval breaks clamped to the observed range.
        var raw = new List<double>();
        for (var k = -3; k <= 3; k++)
        {
            var boundary = avg + (k * stddev);
            if (boundary > min && boundary < max)
            {
                raw.Add(boundary);
            }
        }

        raw.Add(max);
        raw.Sort();

        // Not a Where(): the predicate compares each value against the last
        // *accumulated* break (breaks[^1]), not a fixed condition over `raw`, so
        // this is a stateful consecutive-dedup rather than a plain filter.
        var breaks = new List<double>(raw.Count);
        foreach (var value in (raw).Where(value => breaks.Count == 0 || value > breaks[^1]))
        {
            breaks.Add(value);
        }

        return [.. breaks];
    }

    private static double[] BuildQuantileBreaks(double[] sortedValues, int breakCount)
    {
        var breaks = new List<double>(breakCount);
        var n = sortedValues.Length;
        for (var i = 1; i <= breakCount; i++)
        {
            double boundary;
            if (i == breakCount)
            {
                boundary = sortedValues[n - 1];
            }
            else
            {
                var rank = (double)i / breakCount * (n - 1);
                var lower = (int)Math.Floor(rank);
                var upper = (int)Math.Ceiling(rank);
                var fraction = rank - lower;
                boundary = sortedValues[lower] + ((sortedValues[upper] - sortedValues[lower]) * fraction);
            }

            if (breaks.Count == 0 || boundary > breaks[^1])
            {
                breaks.Add(boundary);
            }
        }

        if (breaks.Count == 0)
        {
            breaks.Add(sortedValues[n - 1]);
        }

        return [.. breaks];
    }

    internal static double[] BuildNaturalBreaks(double[] sortedValues, int breakCount)
    {
        if (CollectDistinctIfAtMost(sortedValues, breakCount) is { } distinctValues)
        {
            return distinctValues;
        }

        if (sortedValues.Length > MaxNaturalBreaksInputCount)
        {
            sortedValues = DownsampleSortedValues(sortedValues, MaxNaturalBreaksInputCount);
            if (CollectDistinctIfAtMost(sortedValues, breakCount) is { } sampledDistinct)
            {
                return sampledDistinct;
            }
        }

        var n = sortedValues.Length;

        // Variance only ranks candidate classes, so dividing every value by one scale keeps the breaks
        // while the squared sums of very large values stay finite.
        var magnitude = Math.Max(Math.Abs(sortedValues[0]), Math.Abs(sortedValues[n - 1]));
        var scale = double.IsFinite(magnitude * magnitude * n) ? 1d : magnitude;

        // Jenks natural breaks (Fisher-Jenks dynamic programming).
        var mat1 = new int[n + 1, breakCount + 1];
        var mat2 = new double[n + 1, breakCount + 1];

        for (var i = 1; i <= breakCount; i++)
        {
            mat1[1, i] = 1;
            mat2[1, i] = 0;
            for (var j = 2; j <= n; j++)
            {
                mat2[j, i] = double.PositiveInfinity;
            }
        }

        for (var l = 2; l <= n; l++)
        {
            var sum = 0d;
            var sumSquares = 0d;
            var count = 0d;
            for (var m = 1; m <= l; m++)
            {
                var lowerClassLimit = l - m + 1;
                var value = sortedValues[lowerClassLimit - 1] / scale;
                count++;
                sum += value;
                sumSquares += value * value;
                var variance = sumSquares - ((sum * sum) / count);
                var i4 = lowerClassLimit - 1;
                if (i4 != 0)
                {
                    for (var j = 2; j <= breakCount; j++)
                    {
                        if (mat2[l, j] >= variance + mat2[i4, j - 1])
                        {
                            mat1[l, j] = lowerClassLimit;
                            mat2[l, j] = variance + mat2[i4, j - 1];
                        }
                    }
                }
            }

            mat1[l, 1] = 1;
            mat2[l, 1] = sumSquares - ((sum * sum) / count);
        }

        return BacktrackNaturalBreaks(sortedValues, mat1, breakCount);
    }

    private static double[]? CollectDistinctIfAtMost(double[] sortedValues, int maxCount)
    {
        var distinct = new List<double>(Math.Min(sortedValues.Length, maxCount));
        for (var i = 0; i < sortedValues.Length; i++)
        {
            var value = sortedValues[i];
            if (distinct.Count > 0 && value <= distinct[^1])
            {
                continue;
            }

            if (distinct.Count >= maxCount)
            {
                return null;
            }

            distinct.Add(value);
        }

        return [.. distinct];
    }

    private static double[] BacktrackNaturalBreaks(double[] sortedValues, int[,] lowerClassLimits, int breakCount)
    {
        var n = sortedValues.Length;
        var reversedBreaks = new List<double>(breakCount);
        var k = n;
        for (var j = breakCount; j >= 1 && k > 0; j--)
        {
            var id = lowerClassLimits[k, j] - 1;
            reversedBreaks.Add(j == breakCount ? sortedValues[n - 1] : sortedValues[k - 1]);
            k = id;
        }

        var result = new List<double>(reversedBreaks.Count);
        for (var i = reversedBreaks.Count - 1; i >= 0; i--)
        {
            var value = reversedBreaks[i];
            if (result.Count == 0 || value > result[^1])
            {
                result.Add(value);
            }
        }

        if (result.Count == 0 || result[^1] < sortedValues[n - 1])
        {
            result.Add(sortedValues[n - 1]);
        }

        return [.. result];
    }

    private static double[] DownsampleSortedValues(double[] sortedValues, int targetCount)
    {
        var n = sortedValues.Length;
        var sampled = new double[targetCount];
        for (var i = 0; i < targetCount; i++)
        {
            // Evenly spaced indices across the sorted range, pinning the first
            // and last elements so the min/max boundaries are preserved.
            var index = (long)i * (n - 1) / (targetCount - 1);
            sampled[i] = sortedValues[index];
        }

        return sampled;
    }

    private static int[] RampColor(int index, int total)
    {
        if (total <= 1)
        {
            return RendererColorRamp[0];
        }

        // Sample evenly across the categorical ramp so adjacent classes differ.
        var position = (double)index / Math.Max(total - 1, 1);
        var rampIndex = (int)Math.Round(position * (RendererColorRamp.Length - 1));
        rampIndex = Math.Clamp(rampIndex, 0, RendererColorRamp.Length - 1);
        return RendererColorRamp[rampIndex];
    }

    private static bool TryGetStringProperty(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String)
        {
            var text = property.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                value = text;
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveField(
        MetadataV2Object resource,
        string fieldName,
        [NotNullWhen(true)] out MetadataV2Field? resolvedField)
    {
        // Publisher-hidden fields resolve exactly like unknown fields, matching /query
        // outStatistics: classifying or listing distinct values of a hidden column would
        // otherwise disclose it.
        resolvedField = resource.FindVisibleSchemaField(fieldName);
        return resolvedField is not null;
    }

    private static bool TryResolveNumericField(
        MetadataV2Object resource,
        string fieldName,
        [NotNullWhen(true)] out MetadataV2Field? resolvedField)
    {
        if (!TryResolveField(resource, fieldName, out resolvedField))
        {
            return false;
        }

        return resolvedField.Type is MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double
            or MetadataV2FieldType.Float
            or MetadataV2FieldType.Decimal;
    }

    private static bool TryParseClassificationMethod(string value, out ClassificationMethod method)
    {
        switch (value)
        {
            case var _ when string.Equals(value, "esriClassifyEqualInterval", StringComparison.OrdinalIgnoreCase):
                method = ClassificationMethod.EqualInterval;
                return true;
            case var _ when string.Equals(value, "esriClassifyQuantile", StringComparison.OrdinalIgnoreCase):
                method = ClassificationMethod.Quantile;
                return true;
            case var _ when string.Equals(value, "esriClassifyNaturalBreaks", StringComparison.OrdinalIgnoreCase):
                method = ClassificationMethod.NaturalBreaks;
                return true;
            case var _ when string.Equals(value, "esriClassifyStandardDeviation", StringComparison.OrdinalIgnoreCase):
                method = ClassificationMethod.StandardDeviation;
                return true;
            default:
                method = ClassificationMethod.EqualInterval;
                return false;
        }
    }

    private static string ToEsriMethodName(ClassificationMethod method) => method switch
    {
        ClassificationMethod.Quantile => "esriClassifyQuantile",
        ClassificationMethod.NaturalBreaks => "esriClassifyNaturalBreaks",
        ClassificationMethod.StandardDeviation => "esriClassifyStandardDeviation",
        _ => "esriClassifyEqualInterval"
    };

    private static object? GetStat(IReadOnlyDictionary<string, object?> stats, string alias)
        => stats.TryGetValue(alias, out var value) ? value : null;

    internal static double? ToDouble(object? value) => value switch
    {
        double d when double.IsFinite(d) => d,
        float f when float.IsFinite(f) => f,
        decimal m => (double)m,
        long l => l,
        int i => i,
        short s => s,
        byte b => b,
        string str when double.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) => parsed,
        _ => null
    };

    internal static string? FormatValue(object? value) => value switch
    {
        null => null,
        string s => s,
        decimal number when decimal.IsInteger(number) =>
            number == 0m ? "0" : decimal.Truncate(number).ToString("0", CultureInfo.InvariantCulture),
        decimal number => EcmaScriptNumberFormatter.Format((double)number),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    private static string FormatRangeLabel(double min, double max)
        => $"{FormatNumber(min)} - {FormatNumber(max)}";

    private static string FormatNumber(double value)
    {
        if (NumericTolerance.IsWholeNumber(value) && Math.Abs(value) < 1e15)
        {
            return ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        }

        return Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);
    }

    internal enum ClassificationMethod
    {
        EqualInterval,
        Quantile,
        NaturalBreaks,
        StandardDeviation
    }
}
