// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Domain;

public readonly record struct StatisticDefinition
{
    public required StatisticType StatisticType { get; init; }

    public required string OnStatisticField { get; init; }

    public required string OutStatisticFieldName { get; init; }

    [JsonIgnore]
    public MetadataV2FieldType? FieldType { get; init; }
}

public enum StatisticType
{
    Count,

    Sum,

    Min,

    Max,

    Avg,

    Stddev,

    Var
}

public static class StatisticTypeParser
{
    public static StatisticType? Parse(string? type)
        => type switch
        {
            { } value when value.Equals("count", StringComparison.OrdinalIgnoreCase) => StatisticType.Count,
            { } value when value.Equals("sum", StringComparison.OrdinalIgnoreCase) => StatisticType.Sum,
            { } value when value.Equals("min", StringComparison.OrdinalIgnoreCase) => StatisticType.Min,
            { } value when value.Equals("max", StringComparison.OrdinalIgnoreCase) => StatisticType.Max,
            { } value when value.Equals("avg", StringComparison.OrdinalIgnoreCase) => StatisticType.Avg,
            { } value when value.Equals("stddev", StringComparison.OrdinalIgnoreCase) => StatisticType.Stddev,
            { } value when value.Equals("var", StringComparison.OrdinalIgnoreCase) => StatisticType.Var,
            _ => null
        };
}
