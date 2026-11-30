// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Server.Features.Routing;

internal sealed record RoutingDescriptionResponse
{
    public required string Provider { get; init; }

    public required string[] Capabilities { get; init; }

    public required TravelTimeAreasDescription TravelTimeAreas { get; init; }
}

internal sealed record TravelTimeAreasDescription
{
    public required bool Available { get; init; }

    public required string EntitlementKey { get; init; }

    public required string[] TravelModes { get; init; }

    public required string[] LimitKinds { get; init; }

    public required int MaxLimits { get; init; }

    public required double MaxMinutes { get; init; }

    public required double MaxMeters { get; init; }
}

internal sealed record TravelTimeAreasRequestBody
{
    public TravelTimeAreaOrigin? Origin { get; init; }

    public double[]? Minutes { get; init; }

    public double[]? Meters { get; init; }

    public string? TravelMode { get; init; }
}

internal sealed record TravelTimeAreaOrigin(double? Longitude, double? Latitude);

internal sealed record TravelTimeAreasResponse
{
    public string? TravelMode { get; init; }

    public required TravelTimeAreaResponseItem[] Areas { get; init; }
}

internal sealed record TravelTimeAreaResponseItem
{
    public double? Minutes { get; init; }

    public double? Meters { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public JsonElement? Geometry { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RoutingDescriptionResponse))]
[JsonSerializable(typeof(TravelTimeAreasRequestBody))]
[JsonSerializable(typeof(TravelTimeAreasResponse))]
internal sealed partial class TravelTimeAreaJsonContext : JsonSerializerContext
{
}
