// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Queries.Filters;
using Honua.Core.Serialization;

namespace Honua.Core.Features.FeatureStore.Services;

public static class OutStatisticsJsonParser
{
    public const string InvalidJsonMessage = "outStatistics must be a valid JSON array.";

    public static bool TryParse(
        string json,
        out ImmutableArray<StatisticDefinition> definitions,
        out string? error,
        bool requireNonEmpty = false,
        Func<string, bool>? validateOnStatisticField = null,
        Func<string, bool>? validateOutStatisticFieldName = null)
    {
        definitions = ImmutableArray<StatisticDefinition>.Empty;
        error = null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                error = "outStatistics must be a JSON array.";
                return false;
            }

            var builder = ImmutableArray.CreateBuilder<StatisticDefinition>();
            foreach (var element in root.EnumerateArray())
            {
                if (!TryParseEntry(
                        element,
                        validateOnStatisticField,
                        validateOutStatisticFieldName,
                        out var definition,
                        out error))
                {
                    return false;
                }

                builder.Add(definition);
            }

            if (requireNonEmpty && builder.Count == 0)
            {
                error = "outStatistics array must not be empty.";
                return false;
            }

            definitions = builder.ToImmutable();
            return true;
        }
        catch (JsonException)
        {
            error = InvalidJsonMessage;
            return false;
        }
    }

    private static bool TryParseEntry(
        JsonElement element,
        Func<string, bool>? validateOnStatisticField,
        Func<string, bool>? validateOutStatisticFieldName,
        out StatisticDefinition definition,
        out string? error)
    {
        definition = default;
        error = null;

        if (element.ValueKind != JsonValueKind.Object)
        {
            error = "Each outStatistics entry must be a JSON object.";
            return false;
        }

        // Fields must be JSON strings — JsonElement.GetString() throws
        // InvalidOperationException for numeric/boolean/object tokens, so
        // read through JsonElementHelpers to report a client error instead.
        var statisticTypeProp = JsonElementHelpers.ReadStringProperty(element, "statisticType");
        var onFieldProp = JsonElementHelpers.ReadStringProperty(element, "onStatisticField");
        var outFieldNameProp = JsonElementHelpers.ReadStringProperty(element, "outStatisticFieldName");
        if (!statisticTypeProp.IsValid || !onFieldProp.IsValid || !outFieldNameProp.IsValid)
        {
            error = "Each outStatistics entry requires statisticType, onStatisticField, and outStatisticFieldName.";
            return false;
        }

        var statisticType = statisticTypeProp.Value;
        var onField = onFieldProp.Value;
        var outFieldName = outFieldNameProp.Value;
        if (string.IsNullOrWhiteSpace(statisticType) ||
            string.IsNullOrWhiteSpace(onField) ||
            string.IsNullOrWhiteSpace(outFieldName))
        {
            error = "Each outStatistics entry requires statisticType, onStatisticField, and outStatisticFieldName.";
            return false;
        }

        if (!SqlIdentifier.IsUnicodeIdentifier(outFieldName))
        {
            error = "outStatisticFieldName must start with a letter or underscore and contain only letters, combining marks, digits and underscores, at most 63 bytes.";
            return false;
        }

        if (validateOutStatisticFieldName is not null && !validateOutStatisticFieldName(outFieldName))
        {
            error = "outStatisticFieldName must be a valid identifier.";
            return false;
        }

        if (validateOnStatisticField is not null && !validateOnStatisticField(onField))
        {
            error = "Each outStatistics field name must be a valid identifier.";
            return false;
        }

        if (StatisticTypeParser.TryParse(statisticType) is not { } parsedType)
        {
            error = $"Unsupported statisticType: '{LogValueRedactor.SanitizeForLog(statisticType, 64)}'. Supported types: count, sum, min, max, avg, stddev, var.";
            return false;
        }

        definition = new StatisticDefinition
        {
            StatisticType = parsedType,
            OnStatisticField = onField,
            OutStatisticFieldName = outFieldName
        };
        return true;
    }
}
