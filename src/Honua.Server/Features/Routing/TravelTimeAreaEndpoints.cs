// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Routing.Features.Routing;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Routing;

// Anonymous by design, like the routing compatibility solves: a drive-time area is a stateless
// computation over the deployment's road network, not a read of a published dataset. The
// entitlement, the request bounds and the shared solve-capacity limiter bound what one caller can ask.
internal static class TravelTimeAreaEndpoints
{
    internal const string EntitlementKey = "routing.solve";
    private const string IsochroneCapability = "isochrone";
    private const string RouteCapability = "route";
    private const string PreferredTravelMode = "driving";
    private const int Wgs84Srid = 4326;
    private const string MinutesLimitKind = "minutes";
    private const string MetersLimitKind = "meters";

    public static IEndpointRouteBuilder MapTravelTimeAreaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/routing")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Routing")
            .AllowAnonymous();

        group.MapGet("/", HandleDescribe)
            .WithDisplayName("Describe Routing Service")
            .WithName("RoutingDescription")
            .WithSummary("Describes what the built-in routing service computes for this caller, with its request limits.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<RoutingDescriptionResponse>(StatusCodes.Status200OK, "application/json");

        MapRouteEndpoint(group);

        group.MapPost("/travel-time-areas", HandleSolve)
            .WithDisplayName("Solve Travel-Time Areas")
            .WithName("RoutingTravelTimeAreas")
            .WithSummary("Returns one polygon per time or distance limit: the area reachable over the road network from one origin.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Post]))
            .Accepts<TravelTimeAreasRequestBody>("application/json")
            .Produces<TravelTimeAreasResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return endpoints;
    }

    private static void MapRouteEndpoint(IEndpointRouteBuilder group)
        => group.MapPost("/route", HandleSolveRoute)
            .WithDisplayName("Solve Route")
            .WithName("RoutingRoute")
            .WithSummary("Solves a point-to-point or multi-stop route through ordered WGS84 stops over the road network.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Post]))
            .Accepts<RouteRequestBody>("application/json")
            .Produces<RouteResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> HandleDescribe(
        HttpContext context,
        [FromServices] TravelTimeAreaService travelTimeAreas,
        CancellationToken cancellationToken)
    {
        var description = await travelTimeAreas.DescribeAsync(cancellationToken).ConfigureAwait(false);
        var entitled = LicenseGate.IsEntitlementActive(context.RequestServices, EntitlementKey);
        var available = description.Available && entitled;
        var provider = context.RequestServices.GetRequiredService<IRoutingProvider>();
        var routeAvailable = entitled && await IsRouteAvailableAsync(provider, cancellationToken).ConfigureAwait(false) is not null;

        List<string> capabilities = [];
        if (available)
        {
            capabilities.Add(IsochroneCapability);
        }

        if (routeAvailable)
        {
            capabilities.Add(RouteCapability);
        }

        return Results.Json(
            new RoutingDescriptionResponse
            {
                Provider = description.Provider,
                Capabilities = [.. capabilities],
                TravelTimeAreas = new TravelTimeAreasDescription
                {
                    Available = available,
                    EntitlementKey = EntitlementKey,
                    TravelModes = [.. description.Capabilities.SupportedTravelModes],
                    LimitKinds = [.. description.Capabilities.SupportedServiceAreaImpedances.Select(LimitKind)],
                    MaxLimits = description.Limits.MaxLimits,
                    MaxMinutes = description.Limits.MaxMinutes,
                    MaxMeters = description.Limits.MaxMeters,
                },
            },
            TravelTimeAreaJsonContext.Default.RoutingDescriptionResponse);
    }

    private static async Task<IResult> HandleSolveRoute(
        HttpContext context,
        [FromServices] IRoutingProvider provider,
        CancellationToken cancellationToken)
    {
        if (LicenseGate.RequireEntitlement(context, EntitlementKey, "Point-to-point routing") is { } entitlementError)
        {
            return entitlementError;
        }

        var (body, readError) = await ReadRouteRequestAsync(context, cancellationToken).ConfigureAwait(false);
        if (readError is not null)
        {
            return readError;
        }

        var capabilities = await IsRouteAvailableAsync(provider, cancellationToken).ConfigureAwait(false);
        if (capabilities is null)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context, "Route solving is not available: the routing provider has no solvable road network.");
        }

        var configuration = context.RequestServices.GetRequiredService<IOptions<RoutingConfiguration>>().Value;
        var (request, validationError) = ValidateRouteRequest(context, body!, capabilities, configuration);
        if (validationError is not null)
        {
            return validationError;
        }

        return await ExecuteRouteSolveAsync(context, (provider, request!)).ConfigureAwait(false);
    }

    private static async Task<IResult> ExecuteRouteSolveAsync(
        HttpContext context,
        (IRoutingProvider Provider, RouteSolveRequest Request) solve)
    {
        try
        {
            var timeout = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var result = await solve.Provider.SolveRouteAsync(solve.Request, timeout).ConfigureAwait(false);
            return Results.Json(ToRouteResponse(solve.Request.TravelMode, result), TravelTimeAreaJsonContext.Default.RouteResponse);
        }
        catch (RoutingSolveCapacityExceededException capacity)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(
                context, capacity.Message, RoutingSolveCapacityLimiter.RetryAfterSeconds);
        }
    }

    private static async Task<IResult> HandleSolve(
        HttpContext context,
        [FromServices] TravelTimeAreaService travelTimeAreas,
        CancellationToken cancellationToken)
    {
        if (LicenseGate.RequireEntitlement(context, EntitlementKey, "Drive-time areas") is { } entitlementError)
        {
            return entitlementError;
        }

        var (request, requestError) = await ReadRequestAsync(context, cancellationToken).ConfigureAwait(false);
        if (requestError is not null)
        {
            return requestError;
        }

        try
        {
            var timeout = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var result = await travelTimeAreas.SolveAsync(request!, timeout).ConfigureAwait(false);
            return Results.Json(ToResponse(request!, result), TravelTimeAreaJsonContext.Default.TravelTimeAreasResponse);
        }
        catch (TravelTimeAreaRequestException invalid)
        {
            return StandardErrorHelpers.CreateBadRequest(context, invalid.Message);
        }
        catch (TravelTimeAreasUnavailableException unavailable)
        {
            return StandardErrorHelpers.CreateNotImplemented(context, unavailable.Message);
        }
        catch (RoutingSolveCapacityExceededException capacity)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(
                context, capacity.Message, RoutingSolveCapacityLimiter.RetryAfterSeconds);
        }
    }

    private static async Task<(TravelTimeAreaRequest? Request, IResult? Error)> ReadRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasJsonContentType())
        {
            return (null, StandardErrorHelpers.CreateUnsupportedMediaType(context, "The request body must be JSON."));
        }

        TravelTimeAreasRequestBody? body;
        try
        {
            body = await context.Request.ReadFromJsonAsync(
                TravelTimeAreaJsonContext.Default.TravelTimeAreasRequestBody, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "The request body is not valid JSON."));
        }

        if (body?.Origin is not { Longitude: not null, Latitude: not null } origin)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "origin with longitude and latitude is required."));
        }

        return (body.Minutes, body.Meters) switch
        {
            ({ } minutes, null) => (ToRequest(body, origin, (minutes, ServiceAreaImpedance.TravelTime)), null),
            (null, { } meters) => (ToRequest(body, origin, (meters, ServiceAreaImpedance.Distance)), null),
            _ => (null, StandardErrorHelpers.CreateBadRequest(context, "Give either minutes or meters.")),
        };
    }

    private static TravelTimeAreaRequest ToRequest(
        TravelTimeAreasRequestBody body,
        TravelTimeAreaOrigin origin,
        (double[] Values, ServiceAreaImpedance Impedance) limits)
        => new(new RoutePoint(origin.Longitude!.Value, origin.Latitude!.Value), limits.Values, limits.Impedance)
        {
            TravelMode = body.TravelMode,
        };

    private static TravelTimeAreasResponse ToResponse(TravelTimeAreaRequest request, TravelTimeAreaResult result)
    {
        var byDistance = request.Impedance == ServiceAreaImpedance.Distance;
        return new TravelTimeAreasResponse
        {
            TravelMode = result.TravelMode,
            Areas = result.Areas
                .Select(area => new TravelTimeAreaResponseItem
                {
                    Minutes = byDistance ? null : area.Limit,
                    Meters = byDistance ? area.Limit : null,
                    Geometry = ParseGeometry(area.GeometryGeoJson),
                })
                .ToArray(),
        };
    }

    private static async Task<RoutingProviderCapabilities?> IsRouteAvailableAsync(
        IRoutingProvider provider,
        CancellationToken cancellationToken)
    {
        if (!provider.Capabilities.SupportsRoute
            || !await provider.IsNetworkAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var capabilities = await provider.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        return capabilities.SupportsRoute ? capabilities : null;
    }

    private static async Task<(RouteRequestBody? Body, IResult? Error)> ReadRouteRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasJsonContentType())
        {
            return (null, StandardErrorHelpers.CreateUnsupportedMediaType(context, "The request body must be JSON."));
        }

        try
        {
            var body = await context.Request.ReadFromJsonAsync(
                TravelTimeAreaJsonContext.Default.RouteRequestBody, cancellationToken).ConfigureAwait(false);
            return body is null
                ? (null, StandardErrorHelpers.CreateBadRequest(context, "stops must contain at least 2 points."))
                : (body, null);
        }
        catch (JsonException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "The request body is not valid JSON."));
        }
    }

    private static (RouteSolveRequest? Request, IResult? Error) ValidateRouteRequest(
        HttpContext context,
        RouteRequestBody body,
        RoutingProviderCapabilities capabilities,
        RoutingConfiguration configuration)
    {
        if (body.Stops is null || body.Stops.Length < 2)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "stops must contain at least 2 points."));
        }

        if (body.Stops.Length > configuration.MaxStops)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, $"stops must contain at most {configuration.MaxStops} points."));
        }

        var stops = new RoutePoint[body.Stops.Length];
        for (var i = 0; i < body.Stops.Length; i++)
        {
            var stop = body.Stops[i];
            if (stop is not { Longitude: { } lon, Latitude: { } lat }
                || !double.IsFinite(lon) || Math.Abs(lon) > 180
                || !double.IsFinite(lat) || Math.Abs(lat) > 90)
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context, "Each stop must be a WGS84 longitude and latitude."));
            }

            stops[i] = new RoutePoint(lon, lat);
        }

        if (body.TravelMode is not null
            && RoutingRequestValidation.ValidateCapabilities(capabilities, [], body.TravelMode) is { } capabilityError)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, capabilityError));
        }

        var travelMode = body.TravelMode ?? DefaultTravelMode(capabilities);
        var request = new RouteSolveRequest(stops, travelMode ?? PreferredTravelMode, Wgs84Srid)
        {
            TravelMode = travelMode,
        };
        return (request, null);
    }

    private static string? DefaultTravelMode(RoutingProviderCapabilities capabilities)
        => capabilities.SupportedTravelModes.Contains(PreferredTravelMode, StringComparer.OrdinalIgnoreCase)
            ? PreferredTravelMode
            : capabilities.SupportedTravelModes is [var first, ..] ? first : null;

    private static RouteResponse ToRouteResponse(string? travelMode, RouteSolveResult result)
        => new()
        {
            Solved = result.Solved,
            TravelMode = travelMode,
            Geometry = result.Solved ? ParseGeometry(result.RouteGeometryGeoJson) : null,
            TotalLengthMeters = result.TotalLengthMeters,
            TotalTimeMinutes = result.TotalTimeMinutes,
            Directions = [.. result.Directions.Select(static step => new RouteDirectionStepResponse
            {
                Text = step.Text,
                LengthMeters = step.Length,
                TimeMinutes = step.Time,
                ManeuverType = step.ManeuverType,
            })],
        };

    private static JsonElement? ParseGeometry(string? geoJson)
    {
        if (string.IsNullOrEmpty(geoJson))
        {
            return null;
        }

        using var document = JsonDocument.Parse(geoJson);
        return document.RootElement.Clone();
    }

    private static string LimitKind(ServiceAreaImpedance impedance)
        => impedance == ServiceAreaImpedance.Distance ? MetersLimitKind : MinutesLimitKind;
}
