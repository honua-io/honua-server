// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Queries.Filters;
using Honua.Core.Serialization;

namespace Honua.Core.Features.FeatureStore.Services;

public sealed record OutStatisticsParse
{
    public ImmutableArray<StatisticDefinition> Definitions { get; init; } = [];

    public string? Error { get; init; }

    public bool Succeeded => Error is null;
}

public static class OutStatisticsJsonParser
{
    public const int MaxOutStatistics = 100;
    public const string InvalidJsonMessage = "outStatistics must be a valid JSON array.";

    private const string RequiredMembersMessage =
        "Each outStatistics entry requires statisticType, onStatisticField, and outStatisticFieldName.";

    public static OutStatisticsParse Parse(string json, Func<string, bool>? isAllowedFieldName = null)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? ParseEntries(document.RootElement, isAllowedFieldName ?? (static _ => true))
                : Failure("outStatistics must be a JSON array.");
        }
        catch (JsonException)
        {
            return Failure(InvalidJsonMessage);
        }
    }

    private static OutStatisticsParse Failure(string error) => new() { Error = error };

    private static OutStatisticsParse ParseEntries(JsonElement entries, Func<string, bool> isAllowedFieldName)
    {
        var count = entries.GetArrayLength();
        if (count > MaxOutStatistics)
        {
            return Failure($"outStatistics supports at most {MaxOutStatistics} entries.");
        }

        var definitions = ImmutableArray.CreateBuilder<StatisticDefinition>(count);
        var seenOutputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.EnumerateArray())
        {
            var (definition, error) = ParseEntry(entry, isAllowedFieldName);
            if (error is not null)
            {
                return Failure(error);
            }

            if (!seenOutputNames.Add(definition.OutStatisticFieldName))
            {
                return Failure($"Duplicate outStatisticFieldName: '{LogValueRedactor.SanitizeForLog(definition.OutStatisticFieldName, 64)}'.");
            }

            definitions.Add(definition);
        }

        return new OutStatisticsParse { Definitions = definitions.ToImmutable() };
    }

    private static (StatisticDefinition Definition, string? Error) ParseEntry(
        JsonElement entry,
        Func<string, bool> isAllowedFieldName)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return (default, "Each outStatistics entry must be a JSON object.");
        }

        if (ReadRequiredString(entry, "statisticType") is not { } statisticType ||
            ReadRequiredString(entry, "onStatisticField") is not { } onField ||
            ReadRequiredString(entry, "outStatisticFieldName") is not { } outFieldName)
        {
            return (default, RequiredMembersMessage);
        }

        if (!SqlIdentifier.IsUnicodeIdentifier(outFieldName))
        {
            return (default, "outStatisticFieldName must start with a letter or underscore and contain only letters, combining marks, digits and underscores, at most 63 bytes.");
        }

        if (!isAllowedFieldName(onField) || !isAllowedFieldName(outFieldName))
        {
            return (default, "Each outStatistics field name must be a valid identifier.");
        }

        return StatisticTypeParser.TryParse(statisticType) is { } parsedType
            ? (new StatisticDefinition
            {
                StatisticType = parsedType,
                OnStatisticField = onField,
                OutStatisticFieldName = outFieldName
            }, null)
            : (default, $"Unsupported statisticType: '{LogValueRedactor.SanitizeForLog(statisticType, 64)}'. Supported types: count, sum, min, max, avg, stddev, var.");
    }

    private static string? ReadRequiredString(JsonElement entry, string member)
    {
        var property = JsonElementHelpers.ReadStringProperty(entry, member);
        return property.IsValid && !string.IsNullOrWhiteSpace(property.Value) ? property.Value : null;
    }
}
