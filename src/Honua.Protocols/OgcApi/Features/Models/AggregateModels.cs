// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.Ogc.Api.Features.Models;

internal sealed record AggregateRequest
{
    public Dictionary<string, AggregateFigureSpec?>? Figures { get; init; }
}

internal sealed record AggregateFigureSpec
{
    public string? Kind { get; init; }

    public string? Field { get; init; }

    public int? Limit { get; init; }

    public string? OrderBy { get; init; }

    public int? Bins { get; init; }

    public double? Min { get; init; }

    public double? Max { get; init; }
}

internal sealed record AggregateResponse
{
    public required Dictionary<string, AggregateFigureResult> Figures { get; init; }
}

internal sealed record AggregateFigureResult
{
    public required string Kind { get; init; }

    public required string Status { get; init; }

    public object? Value { get; init; }

    public AggregateGroup[]? Groups { get; init; }

    public object?[]? Values { get; init; }

    public bool? Truncated { get; init; }

    public long? OtherCount { get; init; }

    public AggregateBin[]? Bins { get; init; }

    public AggregateFigureError? Error { get; init; }
}

internal sealed record AggregateGroup(object? Value, long Count);

internal sealed record AggregateBin(double Min, double Max, long Count);

internal sealed record AggregateFigureError(string Code, string Message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AggregateRequest))]
[JsonSerializable(typeof(AggregateResponse))]
[JsonSerializable(typeof(AotFeatureAttributeTypes))]
internal sealed partial class AggregateJsonContext : JsonSerializerContext
{
}
