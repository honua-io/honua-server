// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Routing.Features.Routing.Domain;

// Limits are minutes for ServiceAreaImpedance.TravelTime and meters for Distance; the origin is WGS84.
public sealed record TravelTimeAreaRequest(RoutePoint Origin, IReadOnlyList<double> Limits, ServiceAreaImpedance Impedance)
{
    public string? TravelMode { get; init; }
}

// The geometry is WGS84 GeoJSON, or null when fewer than three network vertices are reachable within the limit.
public sealed record TravelTimeArea(double Limit, string? GeometryGeoJson);

public sealed record TravelTimeAreaResult(string? TravelMode, IReadOnlyList<TravelTimeArea> Areas);

public sealed record TravelTimeAreaLimits(int MaxLimits, double MaxMinutes, double MaxMeters);

public sealed record TravelTimeAreaDescription(string Provider, RoutingProviderCapabilities Capabilities, TravelTimeAreaLimits Limits)
{
    public required bool Available { get; init; }
}

public sealed class TravelTimeAreaRequestException(string message) : Exception(message);

public sealed class TravelTimeAreasUnavailableException(string message) : Exception(message);
