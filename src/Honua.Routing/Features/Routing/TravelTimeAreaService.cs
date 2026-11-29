// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Routing.Features.Routing;

// Drive-time areas from one origin: one network service area per limit, solved by the configured
// routing provider over its road network.
public sealed class TravelTimeAreaService(IRoutingProvider provider, IOptions<RoutingConfiguration> options)
{
    private const string PreferredTravelMode = "driving";
    private const int Wgs84Srid = 4326;

    private readonly RoutingConfiguration _configuration = options.Value;

    public async Task<TravelTimeAreaDescription> DescribeAsync(CancellationToken cancellationToken)
    {
        var limits = new TravelTimeAreaLimits(
            _configuration.MaxTravelTimeAreaLimits,
            _configuration.MaxTravelTimeAreaMinutes,
            _configuration.MaxTravelTimeAreaMeters);
        var capabilities = await AvailableCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        return new TravelTimeAreaDescription(provider.Name, capabilities ?? provider.Capabilities, limits)
        {
            Available = capabilities is not null,
        };
    }

    public async Task<TravelTimeAreaResult> SolveAsync(TravelTimeAreaRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var capabilities = await AvailableCapabilitiesAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new TravelTimeAreasUnavailableException(
                "Travel-time areas are not available: the routing provider has no solvable road network.");
        Validate(request, capabilities);

        var travelMode = request.TravelMode ?? DefaultTravelMode(capabilities);
        var solved = await provider.SolveServiceAreaAsync(
            new ServiceAreaSolveRequest([request.Origin], request.Limits, ServiceAreaTravelDirection.FromFacility, Wgs84Srid)
            {
                TravelMode = travelMode,
                Impedance = request.Impedance,
            },
            cancellationToken).ConfigureAwait(false);

        var geometryByLimit = solved.Polygons.ToDictionary(polygon => polygon.ToBreak, polygon => polygon.GeometryGeoJson);
        return new TravelTimeAreaResult(
            travelMode,
            request.Limits.Select(limit => new TravelTimeArea(limit, geometryByLimit.GetValueOrDefault(limit))).ToArray());
    }

    // The network is probed before the provider resolves its dataset, which fails when there is no network.
    private async Task<RoutingProviderCapabilities?> AvailableCapabilitiesAsync(CancellationToken cancellationToken)
    {
        if (!ComputesAreas(provider.Capabilities)
            || !await provider.IsNetworkAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var capabilities = await provider.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        return ComputesAreas(capabilities) ? capabilities : null;
    }

    private static bool ComputesAreas(RoutingProviderCapabilities capabilities)
        => capabilities is { SupportsServiceArea: true, SupportedServiceAreaImpedances.Count: > 0 }
            && capabilities.SupportedTravelDirections.Contains(ServiceAreaTravelDirection.FromFacility);

    private static string? DefaultTravelMode(RoutingProviderCapabilities capabilities)
        => capabilities.SupportedTravelModes.Contains(PreferredTravelMode, StringComparer.OrdinalIgnoreCase)
            ? PreferredTravelMode
            : capabilities.SupportedTravelModes is [var first, ..] ? first : null;

    private void Validate(TravelTimeAreaRequest request, RoutingProviderCapabilities capabilities)
    {
        var (longitude, latitude) = (request.Origin.Lon, request.Origin.Lat);
        if (!double.IsFinite(longitude) || Math.Abs(longitude) > 180 || !double.IsFinite(latitude) || Math.Abs(latitude) > 90)
        {
            throw new TravelTimeAreaRequestException("origin must be a WGS84 longitude and latitude.");
        }

        ValidateLimits(request);

        if (!capabilities.SupportedServiceAreaImpedances.Contains(request.Impedance))
        {
            throw new TravelTimeAreaRequestException($"The routing provider does not compute {request.Impedance} areas.");
        }

        if (request.TravelMode is { } travelMode && capabilities.SupportsTravelModes
            && !capabilities.SupportedTravelModes.Contains(travelMode, StringComparer.OrdinalIgnoreCase))
        {
            throw new TravelTimeAreaRequestException(
                $"travelMode must be one of: {string.Join(", ", capabilities.SupportedTravelModes)}.");
        }
    }

    private void ValidateLimits(TravelTimeAreaRequest request)
    {
        var maximum = request.Impedance == ServiceAreaImpedance.Distance
            ? _configuration.MaxTravelTimeAreaMeters
            : _configuration.MaxTravelTimeAreaMinutes;
        var limits = request.Limits;
        if (limits.Count == 0 || limits.Count > _configuration.MaxTravelTimeAreaLimits)
        {
            throw new TravelTimeAreaRequestException(
                $"A request takes between 1 and {_configuration.MaxTravelTimeAreaLimits} limits.");
        }

        if (limits.Distinct().Count() != limits.Count
            || limits.Any(limit => !double.IsFinite(limit) || limit <= 0 || limit > maximum))
        {
            throw new TravelTimeAreaRequestException(
                $"Limits must be distinct numbers above 0 and at most {maximum}.");
        }
    }
}
